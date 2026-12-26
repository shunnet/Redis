using Snet.Core.@abstract;
using Snet.Model.data;
using Snet.Model.@enum;
using Snet.Model.@interface;
using Snet.Utility;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Snet.Redis.RedisData;
namespace Snet.Redis
{
    /// <summary>
    /// Redis 操作类<br/>
    /// <br/>
    /// 功能：<br/>
    /// - 基于 StackExchange.Redis 实现 Redis 数据库操作<br/>
    /// - 支持 String、List、Hash、SortedSet 和键管理操作<br/>
    /// - 支持发布/订阅消息模式<br/>
    /// - 实现 IMq，Pub/Sub 频道不受数据库编号隔离，Streams 在选定数据库内持久化，两者均不附加 TAG<br/>
    /// - 支持同步/异步双模式操作<br/>
    /// - 支持 TAG 前缀自动拼接、模糊查询批量删除
    /// </summary>
    public class RedisOperate : MqAbstract<RedisOperate, Basics>, IMq, IObject
    {
        /// <inheritdoc/>
        protected override string CN => "Redis";

        /// <inheritdoc/>
        protected override string CD => "Redis Pub/Sub 实时广播与 Streams 可靠传输";

        /// <summary>供 SNET 扫描插件和读取参数定义使用。</summary>
        public RedisOperate() { }

        /// <summary>串行化连接和订阅变更。发送与用户回调均不占用此锁。</summary>
        private readonly SemaphoreSlim lifecycle = new(1, 1);

        /// <summary>以队列对象区分同一频道的新旧订阅，防止旧队列积压消息串入新订阅。</summary>
        private readonly ConcurrentDictionary<string, ChannelMessageQueue> subscriptions = new(StringComparer.Ordinal);

        /// <summary>保护连接失败后的强制清理，避免误关并发打开的新连接。</summary>
        private int opening;

        /// <summary>正在关闭时拒绝新的消息操作。</summary>
        private volatile bool closing;

        /// <summary>释放后不再允许重开。</summary>
        private volatile bool disposed;

        /// <summary>
        /// 有参构造函数
        /// </summary>
        /// <param name="basics">基础数据</param>
        public RedisOperate(Basics basics) : base(basics) { }

        /// <summary>
        /// 连接的Redis对象
        /// </summary>
        private volatile IConnectionMultiplexer? conn;
        /// <summary>
        /// 数据库
        /// </summary>
        private IDatabase? database;

        /// <summary>本次连接使用的 Pub/Sub 响应类型，订阅队列按值捕获，重开连接时才更新。</summary>
        private ResponseType responseType;

        /// <summary>仅保护连接快照和在途计数，不在锁内执行网络请求或用户回调。</summary>
        private readonly Lock operationLock = new();

        /// <summary>已经取得数据库或发布连接且尚未结束的操作数。</summary>
        private int activeOperations;

        /// <summary>仅在关闭时按需创建，最后一个操作退出后唤醒关闭流程。</summary>
        private TaskCompletionSource? drained;

        /// <summary>固定一次调用使用的数据库及其连接。值类型配合 using，避免逐次分配和异常路径漏计数。</summary>
        private readonly struct OperationScope(RedisOperate owner, IDatabase database) : IDisposable
        {
            /// <summary>未能进入操作时默认值为空。</summary>
            public IDatabase? Database { get; } = database;

            /// <summary>与数据库同时获取的传输配置，防止在途发布误用重开后的待发目录。</summary>
            public StreamSession? Session { get; } = owner.streams;

            /// <summary>旧发布订阅接口允许 SDK 在暂时断线期间处理命令，显式关闭后给出明确异常。</summary>
            public ISubscriber Subscriber => Database?.Multiplexer.GetSubscriber()
                ?? throw new InvalidOperationException("Redis 连接未打开或已关闭");

            /// <inheritdoc/>
            public void Dispose() => owner?.EndOperation(Database);
        }

        /// <summary>与关闭流程互斥地获取快照，避免先检查状态、后读取已清空或已替换的字段。</summary>
        /// <param name="requireConnected">存储操作沿用离线时的原返回值，原生发布订阅由 SDK 决定重连策略。</param>
        /// <returns>只供当前调用使用的操作作用域，默认值不持有连接。</returns>
        private OperationScope BeginOperation(bool requireConnected = true)
        {
            lock (operationLock)
            {
                if (disposed || closing || database == null || conn == null || (requireConnected && !conn.IsConnected))
                    return default;

                activeOperations++;
                return new OperationScope(this, database);
            }
        }

        /// <summary>操作结束后归还连接使用权，正常运行期间不触发任何等待。</summary>
        /// <param name="snapshot">用于识别关闭超时后才退出的旧连接操作。</param>
        private void EndOperation(IDatabase? snapshot)
        {
            lock (operationLock)
            {
                if (ReferenceEquals(snapshot, database) && --activeOperations == 0)
                    drained?.TrySetResult();
            }
        }

        /// <inheritdoc/>
        public override void Dispose()
        {
            // MqAbstract 负责强制关闭和注销实例。
            disposed = true;
            base.Dispose();
        }
        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            disposed = true;
            await base.DisposeAsync().ConfigureAwait(false);
        }
        /// <inheritdoc/>
        public OperateResult GetBaseObject() => GetBaseObjectAsync().GetAwaiter().GetResult();

        /// <inheritdoc/>
        public override async Task<OperateResult> OnAsync(CancellationToken token = default)
        {
            await BegOperateAsync(token).ConfigureAwait(false);
            var options = basics?.Snapshot();
            if (Interlocked.CompareExchange(ref opening, 1, 0) != 0)
                return await EndOperateAsync(false, "正在连接", token: token).ConfigureAwait(false);

            try
            {
                if ((await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message))
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);

                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (disposed || conn != null)
                        return await EndOperateAsync(false, disposed ? "已释放" : "连接正在恢复", token: token).ConfigureAwait(false);
                    if (options == null || string.IsNullOrWhiteSpace(options.SN) ||
                        string.IsNullOrWhiteSpace(options.ConnectStr) || !Enum.IsDefined(options.ResponseType))
                        return await EndOperateAsync(false, "Redis 实例标识、连接字符串或响应类型无效", token: token).ConfigureAwait(false);

                    if (!Enum.IsDefined(options.TransportMode) || (options.TransportMode == RedisTransportMode.Streams &&
                        (string.IsNullOrWhiteSpace(options.StreamGroup) || options.StreamClaimIdleMs < 1000 ||
                         options.StreamLeaseProtectionMs < 1000 || options.StreamTakeoverGraceMs < 0 || options.StreamCallbackGuardMs < 0 ||
                         options.StreamDedupSeconds < 1 || options.StreamOutboxCapacity < 1 ||
                         options.StreamMaxLength < 0 || options.StreamRetentionSeconds < 0 || options.StreamCleanupIntervalSeconds < 1)))
                        return await EndOperateAsync(false, "Streams 消费组、接管间隔、租约、去重窗口、待发容量或保留策略无效", token: token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    // SDK 不支持连接取消，等连接返回后再检查，避免遗留无人持有的连接。
                    var client = await ConnectionMultiplexer.ConnectAsync(options.ConnectStr).ConfigureAwait(false);
                    if (token.IsCancellationRequested || disposed || !client.IsConnected)
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return await EndOperateAsync(false, "连接未就绪或实例已释放", token: token).ConfigureAwait(false);
                    }
                    // 先取得数据库再对外发布连接，数据库编号无效时也必须释放客户端。
                    try
                    {
                        var selected = client.GetDatabase(options.DataBaseID);
                        StreamSession? session = options.TransportMode == RedisTransportMode.Streams ? OpenStreams(selected, options) : null;
                        lock (operationLock)
                        {
                            responseType = options.ResponseType;
                            streams = session;
                            database = selected;
                            conn = client;
                        }
                    }
                    catch
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                    AddRegisterEvent();
                    if (streams is { } active)
                        replay = Task.Run(() => ReplayAsync(active));
                }
                finally
                {
                    lifecycle.Release();
                }
                return await EndOperateAsync(true, token: token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return await EndOperateAsync(false, "连接已取消", token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await OffAsync(true, token).ConfigureAwait(false);
                return await EndOperateAsync(false, DescribeFailure(ex), token: token).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref opening, 0);
            }
        }

        /// <inheritdoc/>
        public override async Task<OperateResult> OffAsync(bool hardClose = false, CancellationToken token = default)
        {
            await BegOperateAsync(token).ConfigureAwait(false);
            try
            {
                if (!hardClose && !(await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message))
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);

                // 强制关闭用于异常回滚和 Dispose，不能被已取消的令牌中断。
                await lifecycle.WaitAsync(hardClose ? CancellationToken.None : token).ConfigureAwait(false);
                try
                {
                    var client = conn;
                    if (client == null)
                        return await EndOperateAsync(hardClose, "未连接", token: token).ConfigureAwait(false);

                    StreamSession? session;
                    Task pending;
                    lock (operationLock)
                    {
                        closing = true;
                        session = streams;
                        streams = null;
                        conn = null;
                        drained = activeOperations == 0 ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
                        pending = drained?.Task ?? Task.CompletedTask;
                    }
                    subscriptions.Clear();
                    await using (client.ConfigureAwait(false))
                    {
                        RemoveRegisterEvent(client);
                        try
                        {
                            if (session.HasValue)
                                await StopStreamsAsync(session.Value).ConfigureAwait(false);
                            // 限制等待时间，避免用户提供的惰性枚举或序列化代码阻塞释放。
                            await pending.WaitAsync(TimeSpan.FromMilliseconds(client.TimeoutMilliseconds)).ConfigureAwait(false);
                        }
                        finally
                        {
                            // 释放前允许在途的离线写入完成；超时后禁止旧调用向新会话追加文件。
                            if (session is { } active)
                            {
                                CloseOutboxLease(active);
                            }
                            try
                            {
                                // 连接由本实例独占。完成 SDK 队列并移除原生回调，防止外部保留连接时引用插件。
                                await client.GetSubscriber().UnsubscribeAllAsync(CommandFlags.FireAndForget).ConfigureAwait(false);
                            }
                            finally
                            {
                                await client.CloseAsync(allowCommandsToComplete: !hardClose).ConfigureAwait(false);
                            }
                        }
                    }
                }
                finally
                {
                    lock (operationLock)
                    {
                        // 超时退出的旧调用持有独立快照，不能影响下一次打开后的计数。
                        database = null;
                        activeOperations = 0;
                        drained = null;
                        closing = false;
                    }
                    lifecycle.Release();
                }
                return await EndOperateAsync(true, token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, DescribeFailure(ex), token: token).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public override async Task<OperateResult> GetStatusAsync(CancellationToken token = default)
        {
            await BegOperateAsync(token);
            try
            {
                if (closing || disposed)
                    return await EndOperateAsync(false, closing ? "关闭中" : "已释放", logOutput: false, token: token).ConfigureAwait(false);
                if (conn?.IsConnected != true)
                {
                    return await EndOperateAsync(false, "未连接", logOutput: false, token: token);
                }
                return await EndOperateAsync(true, "已连接", logOutput: false, token: token);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, exception: ex, token: token);
            }
        }

        /// <inheritdoc/>
        public async Task<OperateResult> GetBaseObjectAsync(CancellationToken token = default)
        {
            await BegOperateAsync(token);
            var client = conn;
            if (!(await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message))
                return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);
            if (client == null || client != conn)
                return await EndOperateAsync(false, "连接已变化", token: token).ConfigureAwait(false);
            return await EndOperateAsync(true, resultData: client, token: token).ConfigureAwait(false);
        }

        #region 注册事件

        /// <summary>
        /// 添加注册事件
        /// </summary>
        private void AddRegisterEvent()
        {
            if (conn is not { } client)
                return;
            client.ConnectionRestored += Conn_ConnectionRestored;
            client.ConnectionFailed += Conn_ConnectionFailed;
            client.ErrorMessage += Conn_ErrorMessage;
            client.ConfigurationChanged += Conn_ConfigurationChanged;
            client.HashSlotMoved += Conn_HashSlotMoved;
            client.InternalError += Conn_InternalError;
            client.ConfigurationChangedBroadcast += Conn_ConfigurationChangedBroadcast;
        }

        /// <summary>解绑实际关闭的连接，防止外部保留的底层对象继续引用插件。</summary>
        /// <param name="client">已从当前实例摘除的连接。</param>
        private void RemoveRegisterEvent(IConnectionMultiplexer client)
        {
            client.ConnectionRestored -= Conn_ConnectionRestored;
            client.ConnectionFailed -= Conn_ConnectionFailed;
            client.ErrorMessage -= Conn_ErrorMessage;
            client.ConfigurationChanged -= Conn_ConfigurationChanged;
            client.HashSlotMoved -= Conn_HashSlotMoved;
            client.InternalError -= Conn_InternalError;
            client.ConfigurationChangedBroadcast -= Conn_ConfigurationChangedBroadcast;
        }

        /// <summary>忽略旧连接迟到的通知，隔离外部同步处理器异常，防止干扰 SDK 的重连和事件分发。</summary>
        private void ReportConnectionEvent(object? sender, EventInfoResult info)
        {
            if (sender == null || sender != conn || disposed || closing)
                return;
            try
            {
                OnInfoEventHandler(sender, info);
            }
            catch (Exception)
            {
                // 不向同一故障处理器递归报告异常。
            }
        }

        /// <summary>
        /// 建立物理连接时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConnectionRestored(object? sender, ConnectionFailedEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(true, $"{nameof(Conn_ConnectionRestored)}: {e.ConnectionType}"));
        }

        /// <summary>
        /// 重新配置广播时（通常意味着主从同步更改）
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConfigurationChangedBroadcast(object? sender, EndPointEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(true, $"{nameof(Conn_ConfigurationChangedBroadcast)}: {e.EndPoint}"));
        }

        /// <summary>
        /// 发生内部错误时（主要用于调试）
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_InternalError(object? sender, InternalErrorEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(false, $"{nameof(Conn_InternalError)}: {e.Exception?.GetType().Name}"));
        }

        /// <summary>
        /// 更改集群时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_HashSlotMoved(object? sender, HashSlotMovedEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(true, $"{nameof(Conn_HashSlotMoved)}: {nameof(e.OldEndPoint)}-{e.OldEndPoint} To {nameof(e.NewEndPoint)}-{e.NewEndPoint}"));
        }

        /// <summary>
        /// 配置更改时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConfigurationChanged(object? sender, EndPointEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(true, $"{nameof(Conn_ConfigurationChanged)}: {e.EndPoint}"));
        }

        /// <summary>
        /// 发生错误时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ErrorMessage(object? sender, RedisErrorEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(false, $"{nameof(Conn_ErrorMessage)}: Redis 服务端错误"));
        }

        /// <summary>
        /// 物理连接失败时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConnectionFailed(object? sender, ConnectionFailedEventArgs e)
        {
            ReportConnectionEvent(sender, new EventInfoResult(false, $"{nameof(Conn_ConnectionFailed)}: {e.FailureType}"));
        }



        #endregion 注册事件

        /// <summary>与 Snet.Utility.ToJson 保持一致，保留公共字段以及 NaN 和正负无穷值。</summary>
        private static readonly JsonSerializerOptions valueOptions = new()
        {
            IncludeFields = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        /// <summary>不存在的键、字段或空列表返回默认值。已存在但格式错误的数据仍报告反序列化错误。</summary>
        /// <typeparam name="T">目标数据类型。</typeparam>
        /// <param name="value">Redis 返回的原始值。</param>
        /// <returns>反序列化后的对象或默认值。</returns>
        private static T? DeserializeValue<T>(RedisValue value)
            => value.IsNull ? default : JsonSerializer.Deserialize<T>(value.ToString(), valueOptions);

        /// <summary>SDK 会把 null 转换成删除指令。写入前拒绝空引用，允许长度为零的字符串。</summary>
        private static string RequireValue(string value) => value ?? throw new ArgumentNullException(nameof(value));

        /// <summary>泛型写入拒绝空引用，避免把 RedisValue.Null 当作删除指令。</summary>
        private static string SerializeValue<T>(T value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return value.ToJson();
        }

        #region String 操作
        /// <summary>
        /// 保存单个键值对字符串（如果 key 已存在，则覆盖值）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true表示成功）</returns>
        public bool StringSet(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {

                return db.StringSet(GTAG(key), RequireValue(value), new TimeSpan(0, 0, 0, 0, basics.Expiry));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 获取键对应值字符串
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true表示成功）</returns>
        public string? StringGet(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.StringGet(GTAG(key));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 保存多个多个键值对字符串
        /// </summary>
        /// <param name="keyValuePairs">键值对容器</param>
        /// <returns>返回结果（true表示成功）</returns>
        public bool StringSet(IEnumerable<KeyValuePair<string, string>> keyValuePairs)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.StringSet(GetPairs(keyValuePairs));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 存储一个对象（该对象会被序列化保存）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值（会被序列化）</param>
        /// <returns>返回结果（true表示成功）</returns>
        public bool StringSet<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.StringSet(GTAG(key), SerializeValue(value), new TimeSpan(0, 0, 0, 0, basics.Expiry));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 获取一个对象（会进行反序列化）
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true表示成功）</returns>
        public T? StringGet<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(db.StringGet(GTAG(key)));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 保存一个键值对字符串（异步方式）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true表示成功）</returns>
        public async Task<bool> StringSetAsync(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.StringSetAsync(GTAG(key), RequireValue(value), new TimeSpan(0, 0, 0, 0, basics.Expiry)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 获取单个值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>键对应的字符串，键不存在或未连接时返回 null。</returns>
        public async Task<string?> StringGetAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.StringGetAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 保存一组字符串值
        /// </summary>
        /// <param name="keyValuePairs">键值对容器</param>
        /// <returns>返回结果（true表示成功）</returns>
        public async Task<bool> StringSetAsync(IEnumerable<KeyValuePair<string, string>> keyValuePairs)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.StringSetAsync(GetPairs(keyValuePairs)).ConfigureAwait(false);
            }
            return false;
        }

        /// <summary>
        /// 存储一个对象（该对象会被序列化保存）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true表示成功）</returns>
        public async Task<bool> StringSetAsync<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.StringSetAsync(GTAG(key), SerializeValue(value), new TimeSpan(0, 0, 0, 0, basics.Expiry)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 获取一个对象（会进行反序列化）
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true表示成功）</returns>
        public async Task<T?> StringGetAsync<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(await db.StringGetAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return default(T);
            }
        }

        #endregion String 操作

        #region List 操作

        /// <summary>
        /// 移除并返回存储在该键列表的第一个元素
        /// </summary>
        /// <param name="key">键</param>
        /// <returns></returns>
        public string? ListLeftPop(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListLeftPop(GTAG(key));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的最后一个元素
        /// </summary>
        /// <param name="key">键</param>
        /// <returns></returns>
        public string? ListRightPop(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListRightPop(GTAG(key));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除列表指定键上与该值相同的元素
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListRemove(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListRemove(GTAG(key), value);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表尾部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListRightPush(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListRightPush(GTAG(key), value);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表头部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListLeftPush(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListLeftPush(GTAG(key), value);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 返回列表上该键的长度，如果不存在，返回 0
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListLength(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListLength(GTAG(key));
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 返回在该列表上键所对应的元素
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="start">起始点</param>
        /// <param name="stop">停止点</param>
        /// <returns></returns>
        [return: MaybeNull]
        public IEnumerable<string?> ListRange(string key, long start = 0L, long stop = -1L)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(db.ListRange(GTAG(key), start, stop));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的第一个元素对象
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回反序列化后对象</returns>
        public T? ListLeftPop<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(db.ListLeftPop(GTAG(key)));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的最后一个元素对象
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回反序列化后的对象</returns>
        public T? ListRightPop<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(db.ListRightPop(GTAG(key)));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 在列表尾部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key"></param>
        /// <param name="value"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListRightPush<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListRightPush(GTAG(key), SerializeValue(value));
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表头部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key"></param>
        /// <param name="value"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long ListLeftPush<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.ListLeftPush(GTAG(key), SerializeValue(value));
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的第一个元素
        /// </summary>
        /// <param name="key"></param>
        /// <returns></returns>
        public async Task<string?> ListLeftPopAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListLeftPopAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的最后一个元素
        /// </summary>
        /// <param name="key">键</param>
        /// <returns></returns>
        public async Task<string?> ListRightPopAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListRightPopAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除列表指定键上与该值相同的元素
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListRemoveAsync(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListRemoveAsync(GTAG(key), value).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表尾部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListRightPushAsync(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListRightPushAsync(GTAG(key), value).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表头部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListLeftPushAsync(string key, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListLeftPushAsync(GTAG(key), value).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 返回列表上该键的长度，如果不存在，返回 0
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListLengthAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListLengthAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 返回在该列表上键所对应的元素（异步方式）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="start">起始索引</param>
        /// <param name="stop">结束索引（-1 表示最后一个）</param>
        /// <returns>元素集合</returns>
        public async Task<IEnumerable<string?>?> ListRangeAsync(string key, long start = 0L, long stop = -1L)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                var result = await db.ListRangeAsync(GTAG(key), start, stop).ConfigureAwait(false);
                return result.Select(x => x.ToString());
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的第一个元素对象
        /// </summary>
        /// <param name="key"></param>
        /// <returns>返回反序列化后的对象</returns>
        public async Task<T?> ListLeftPopAsync<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(await db.ListLeftPopAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 移除并返回存储在该键列表的最后一个元素对象
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回反序列化后的对象</returns>
        public async Task<T?> ListRightPopAsync<T>(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(await db.ListRightPopAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 在列表尾部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListRightPushAsync<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListRightPushAsync(GTAG(key), SerializeValue(value)).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在列表头部插入值。如果键不存在，先创建再插入值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> ListLeftPushAsync<T>(string key, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.ListLeftPushAsync(GTAG(key), SerializeValue(value)).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        #endregion List 操作

        #region Hash 操作

        /// <summary>
        /// 判断该字段是否存在hash中
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool HashExists(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashExists(GTAG(key), hashField);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 从 hash 中移除指定字段
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool HashDelete(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashDelete(GTAG(key), hashField);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 从 hash 中移除指定字段
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashFields">字段</param>
        /// <returns>返回结果（-1：表示失败）</returns>
        public long HashDelete(string key, IEnumerable<string> hashFields)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashDelete(GTAG(key), hashFields.Select(x => (RedisValue)x).ToArray());
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在 hash 设定值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool HashSet(string key, string hashField, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashSet(GTAG(key), hashField, RequireValue(value));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在 hash 中设定值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashFields">字段容器</param>
        public void HashSet(string key, IEnumerable<KeyValuePair<string, string>> hashFields)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                db.HashSet(GTAG(key), hashFields.Select(x => new HashEntry(x.Key, RequireValue(x.Value))).ToArray());
            }
        }

        /// <summary>
        /// 在 hash 中获取值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果</returns>
        public string? HashGet(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashGet(GTAG(key), hashField);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 在hash获取值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashFields">字段</param>
        /// <returns>返回结果</returns>
        [return: MaybeNull]
        public IEnumerable<string?> HashGet(string key, IEnumerable<string> hashFields)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(db.HashGet(GTAG(key), hashFields.Select(x => (RedisValue)x).ToArray()));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 从 hash 返回所有的字段值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果</returns>
        [return: MaybeNull]
        public IEnumerable<string?> HashKeys(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(db.HashKeys(GTAG(key)));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 根据键获取hash中的所有值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回hash结果</returns>
        [return: MaybeNull]
        public IEnumerable<string?> HashValues(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(db.HashValues(GTAG(key)));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 在 hash 设定值（序列化）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true:表示成功）</returns>
        public bool HashSet<T>(string key, string hashField, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.HashSet(GTAG(key), hashField, SerializeValue(value));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在 hash 中获取值（反序列化）
        /// </summary>
        /// <param name="key"></param>
        /// <param name="hashField"></param>
        /// <returns></returns>
        public T? HashGet<T>(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(db.HashGet(GTAG(key), hashField));
            }
            else
            {
                return default(T);
            }
        }

        /// <summary>
        /// 判断该字段是否存在hash中（异步方式）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果（true：表示存在）</returns>
        public async Task<bool> HashExistsAsync(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.HashExistsAsync(GTAG(key), hashField).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 从hash中移除指定字段
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public async Task<bool> HashDeleteAsync(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.HashDeleteAsync(GTAG(key), hashField).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 从hash中移除指定字段
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashFields">字段</param>
        /// <returns>返回删除结果（-1 表示失败）</returns>
        public async Task<long> HashDeleteAsync(string key, IEnumerable<string> hashFields)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                var fields = hashFields.Select(x => (RedisValue)x);

                return await db.HashDeleteAsync(GTAG(key), fields.ToArray()).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 在 hash 设定值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true:表示成功）</returns>
        public async Task<bool> HashSetAsync(string key, string hashField, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.HashSetAsync(GTAG(key), hashField, RequireValue(value)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在 hash 中设定值
        /// </summary>
        /// <param name="key"></param>
        /// <param name="hashFields"></param>
        public async Task HashSetAsync(string key, IEnumerable<KeyValuePair<string, string>> hashFields)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                await db.HashSetAsync(GTAG(key), hashFields.Select(x => new HashEntry(x.Key, RequireValue(x.Value))).ToArray()).ConfigureAwait(false);
            }
            else
            {
                return;
            }
        }

        /// <summary>
        /// 在 hash 中获取值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <returns>返回结果</returns>
        public async Task<string?> HashGetAsync(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.HashGetAsync(GTAG(key), hashField).ConfigureAwait(false);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 在 hash 中获取值
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashFields">字段</param>
        /// <param name="value">值</param>
        /// <returns>返回结果</returns>
        public async Task<IEnumerable<string?>?> HashGetAsync(string key, IEnumerable<string> hashFields, string value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(await db.HashGetAsync(GTAG(key), hashFields.Select(x => (RedisValue)x).ToArray()).ConfigureAwait(false));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 从 hash 返回所有的字段值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回对应的hash字段值</returns>
        public async Task<IEnumerable<string?>?> HashKeysAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(await db.HashKeysAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 返回 hash 中的所有值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回hash中的所有值</returns>
        public async Task<IEnumerable<string?>?> HashValuesAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(await db.HashValuesAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 在 hash 设定值（序列化）
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="hashField">字段</param>
        /// <param name="value">值</param>
        /// <returns>返回结果（true:表示成功）</returns>
        public async Task<bool> HashSetAsync<T>(string key, string hashField, T value)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.HashSetAsync(GTAG(key), hashField, SerializeValue(value)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在 hash 中获取值（反序列化）
        /// </summary>
        /// <param name="key"></param>
        /// <param name="hashField"></param>
        /// <returns></returns>
        public async Task<T?> HashGetAsync<T>(string key, string hashField)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return DeserializeValue<T>(await db.HashGetAsync(GTAG(key), hashField).ConfigureAwait(false));
            }
            else
            {
                return default(T);
            }
        }

        #endregion Hash 操作

        #region SortedSet 操作

        /// <summary>
        /// SortedSet 新增
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="member"></param>
        /// <param name="score"></param>
        /// <returns></returns>
        public bool SortedSetAdd(string key, string member, double score)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetAdd(GTAG(key), member, score);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在有序集合中返回指定范围的元素，默认情况下从低到高
        /// </summary>
        /// <param name="key"></param>
        /// <param name="start"></param>
        /// <param name="stop"></param>
        /// <param name="order"></param>
        /// <returns></returns>
        [return: MaybeNull]
        public IEnumerable<string> SortedSetRangeByRank(string key, long start = 0L, long stop = -1L, OrderType order = OrderType.Asc)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetRangeByRank(GTAG(key), start, stop, (Order)order).Select(x => x.ToString());
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 返回有序集合的元素个数
        /// </summary>
        /// <param name="key"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public long SortedSetLength(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetLength(GTAG(key));
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 从存储在键处的已排序集合中删除指定的成员。不存在的成员将被忽略
        /// </summary>
        /// <param name="key"></param>
        /// <param name="memebr"></param>
        /// <returns>返回结果（true:表示成功）</returns>
        public bool SortedSetRemove(string key, string memebr)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetRemove(GTAG(key), memebr);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// SortedSet 新增
        /// </summary>
        /// <param name="key"></param>
        /// <param name="member"></param>
        /// <param name="score"></param>
        /// <returns>返回结果（true:表示成功）</returns>
        public bool SortedSetAdd<T>(string key, T member, double score)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetAdd(GTAG(key), member?.ToJson(), score);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 增量的得分排序的集合中的成员存储键值键按增量
        /// </summary>
        /// <param name="key"></param>
        /// <param name="member"></param>
        /// <param name="value"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public double SortedSetIncrement(string key, string member, double value = 1)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.SortedSetIncrement(GTAG(key), member, value);
            }
            else
            {
                return -1;
            }
        }
        /// <summary>
        /// SortedSet 新增
        /// </summary>
        /// <param name="key"></param>
        /// <param name="member"></param>
        /// <param name="score"></param>
        /// <returns>返回结果（true:表示成功）</returns>
        public async Task<bool> SortedSetAddAsync(string key, string member, double score)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.SortedSetAddAsync(GTAG(key), member, score).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 在有序集合中返回指定范围的元素，默认情况下从低到高。
        /// </summary>
        /// <param name="key"></param>
        /// <returns></returns>
        public async Task<IEnumerable<string?>?> SortedSetRangeByRankAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return ConvertStrings(await db.SortedSetRangeByRankAsync(GTAG(key)).ConfigureAwait(false));
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 返回有序集合的元素个数
        /// </summary>
        /// <param name="key"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> SortedSetLengthAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.SortedSetLengthAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 返回有序集合的元素个数
        /// </summary>
        /// <param name="key"></param>
        /// <param name="memebr"></param>
        /// <returns>返回结果（true:表示成功）</returns>
        public async Task<bool> SortedSetRemoveAsync(string key, string memebr)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.SortedSetRemoveAsync(GTAG(key), memebr).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// SortedSet 新增
        /// </summary>
        /// <param name="key"></param>
        /// <param name="member"></param>
        /// <param name="score"></param>
        /// <returns></returns>
        public async Task<bool> SortedSetAddAsync<T>(string key, T member, double score)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.SortedSetAddAsync(GTAG(key), member?.ToJson(), score).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 增量的得分排序的集合中的成员存储键值键按增量
        /// </summary>
        /// <param name="key"></param>
        /// <param name="member"></param>
        /// <param name="value"></param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<double> SortedSetIncrementAsync(string key, string member, double value = 1)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.SortedSetIncrementAsync(GTAG(key), member, value).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// Redis 排序类型
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public enum OrderType
        {
            /// <summary>分数从低到高。</summary>
            Asc,
            /// <summary>分数从高到低。</summary>
            Desc
        }

        #endregion SortedSet 操作

        #region Key 操作

        /// <summary>
        /// 删除指定Key
        /// </summary>
        /// <param name="key">包含 * 时分批匹配并删除普通缓存键，跳过 Streams 保留前缀。并发写入时不提供全库快照。</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool KeyDelete(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is not { } db)
                return false;

            ArgumentNullException.ThrowIfNull(key);
            if (!key.Contains('*'))
                return db.KeyDelete(GTAG(key));

            // 前缀始终按字面值匹配，查询得到的物理键不再重复拼接 TAG。
            string prefix = GTAG(string.Empty).Replace("\\", "\\\\").Replace("*", "\\*")
                .Replace("?", "\\?").Replace("[", "\\[");
            // 每页在服务端原子筛选和删除。游标保持十进制文本，避免大于 Int64 的游标被截断。
            string pattern = prefix + key;
            string cursor = "0";
            do
            {
                cursor = (string?)db.ScriptEvaluate(DeletePageScript, values: [cursor, pattern, StreamPrefix])
                    ?? throw new InvalidDataException("Redis 未返回扫描游标");
            } while (cursor != "0");
            return true;
        }

        /// <summary>
        /// 删除指定Key列表
        /// </summary>
        /// <param name="keys">不含 TAG 的逻辑键集合，按精确键名删除。</param>
        /// <returns>移除指定键的数量(-1:表示失败)</returns>
        public long KeyDelete(IEnumerable<string> keys)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.KeyDelete(GetKeys(keys));
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 检查Key是否存在
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool KeyExists(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.KeyExists(GTAG(key));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 重命名Key
        /// </summary>
        /// <param name="key">原来的键</param>
        /// <param name="newKey">新的键名</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool KeyRename(string key, string newKey)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.KeyRename(GTAG(key), GTAG(newKey));
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 设置 Key 的时间
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="expiry">时间间隔</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool KeyExpire(string key, TimeSpan? expiry)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return db.KeyExpire(GTAG(key), expiry);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 移除指定 Key
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public async Task<bool> KeyDeleteAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.KeyDeleteAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 删除指定 Key 列表
        /// </summary>
        /// <param name="keys">键</param>
        /// <returns>返回结果（-1 表示失败）</returns>
        public async Task<long> KeyDeleteAsync(IEnumerable<string> keys)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.KeyDeleteAsync(GetKeys(keys)).ConfigureAwait(false);
            }
            else
            {
                return -1;
            }
        }

        /// <summary>
        /// 检查 Key 是否存在
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public async Task<bool> KeyExistsAsync(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.KeyExistsAsync(GTAG(key)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 重命名 Key
        /// </summary>
        /// <param name="key">旧的键名称</param>
        /// <param name="newKey">新的键名称</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public async Task<bool> KeyRenameAsync(string key, string newKey)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.KeyRenameAsync(GTAG(key), GTAG(newKey)).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 设置 Key 的时间
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="expiry">间隔时间</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public async Task<bool> KeyExpireAsync(string key, TimeSpan? expiry)
        {
            using var operation = BeginOperation();
            if (operation.Database is { } db)
            {
                return await db.KeyExpireAsync(GTAG(key), expiry).ConfigureAwait(false);
            }
            else
            {
                return false;
            }
        }

        #endregion Key 操作

        #region Redis Streams 可靠传输

        /// <summary>本地待发记录。重放时必须沿用原始消息 ID，不能按内容合并独立发布。</summary>
        private readonly record struct StreamRecord(string Topic, Guid Id, byte[] Payload);

        /// <summary>一次打开期间的不可变路由配置及专属资源，避免热更新或重开导致消息跨库。</summary>
        private readonly record struct StreamSession(
            IDatabase Db, string Group, string Consumer, int IdleMs, int LeaseMs, int GraceMs, int GuardMs, int DedupSeconds,
            ResponseType Response,
            int MaxLength, int RetentionSeconds, int CleanupSeconds,
            FileStream Lease, ConcurrentQueue<string> Pending, SemaphoreSlim Slots, CancellationTokenSource Stop,
            List<PendingWrite> Writes, string OwnerPrefix)
        {
            /// <summary>两个只允许退出的阶段均不赋予处理权。先转换为长整型，避免毫秒数相加溢出。</summary>
            public long ExitMs => (long)GraceMs + GuardMs;

            /// <summary>原令牌在 Redis 上的最长存活时间，额外保护不会重新计时。</summary>
            public long OwnerTtlMs => LeaseMs + ExitMs;

            /// <summary>仅归单个订阅循环所有。按条目 ID 保存复查时间、业务 ID 和原文摘要，不保存正文。</summary>
            public Dictionary<RedisValue, (long At, RedisValue Name, byte[] Digest)>? Rechecks { get; init; }

            /// <summary>
            /// 限制每个会话同时刷盘的数量。磁盘繁忙时让其余发布异步等待，避免同步刷盘和文件改名
            /// 占满线程池，拖延同进程消费回调的续租与确认。与待发总容量分别计数。
            /// </summary>
            public SemaphoreSlim OutboxWriters { get; } = new(2, 2);
        }

        /// <summary>与当前连接一起在 operationLock 保护下发布和摘除。</summary>
        private StreamSession? streams;

        /// <summary>全部 Streams 内部键的保留前缀，普通缓存通配删除不能越过此边界。</summary>
        private const string StreamPrefix = "Snet:Streams:{";

        /// <summary>允许对外报告的冲突原因，不能包含消息 ID 或正文。</summary>
        private const string ConflictMessage = "消息 ID 已用于其他内容";

        /// <summary>无效流条目的固定诊断，不输出原始数据。</summary>
        private const string InvalidEntryMessage = "流中存在不符合消息格式的条目";

        /// <summary>仅作为同实例收发的优化提示。订阅变更与发布交错时，两条路径使用相同的原子脚本。</summary>
        private volatile bool hasStreamReaders;

        /// <summary>仅在 lifecycle 内增删，每个主题最多有一个活动消费任务。</summary>
        private readonly Dictionary<string, (CancellationTokenSource Stop, Task Worker)> readers = new(StringComparer.Ordinal);

        /// <summary>本机待发文件补发任务，关闭时停止，未完成的记录由下次打开继续处理。</summary>
        private Task replay = Task.CompletedTask;

        /// <summary>仅保留正在回调的事件，确认关联事件实例，不能跨消息或跨实例确认。</summary>
        private readonly ConcurrentDictionary<EventDataResult, StreamDelivery> deliveries = new();

        /// <summary>以不可变快照同步登记和续租。只在业务主动索取取消令牌时分配取消源。</summary>
        private readonly record struct StreamDelivery(Guid Id, long Deadline, bool Accepted = false,
            CancellationTokenSource? Stop = null, CancellationToken Token = default);

        /// <summary>获取当前 Streams 消息的业务 ID，业务端可在同一事务中记录该 ID 并执行业务操作。</summary>
        /// <param name="data">当前 OnDataEvent 或 OnDataEventAsync 的事件参数。</param>
        /// <returns>非本实例的活动 Streams 消息返回 null。</returns>
        public Guid? GetStreamMessageId(EventDataResult data)
            => deliveries.TryGetValue(data, out var delivery) && Environment.TickCount64 < delivery.Deadline
                ? delivery.Id : null;

        /// <summary>
        /// 获取当前 Streams 回调的处理权令牌。长耗时业务应将它传给支持取消的异步操作。
        /// 租约失效、无法按期续租、退订或回调结束时取消。取消后不要再提交业务或登记确认。
        /// </summary>
        /// <param name="data">本实例当前的消费事件，不能使用事件副本。</param>
        /// <returns>事件无效或不属于本实例时返回已取消的令牌。取消是协作式的，业务仍需按消息 ID 幂等。</returns>
        public CancellationToken GetStreamLeaseToken(EventDataResult data)
        {
            while (deliveries.TryGetValue(data, out var value) && Environment.TickCount64 < value.Deadline)
            {
                if (value.Stop != null)
                    return value.Token;
                var stop = new CancellationTokenSource();
                var updated = value with { Stop = stop, Token = stop.Token };
                if (deliveries.TryUpdate(data, updated, value))
                    return updated.Token;
                stop.Dispose();
            }
            return new CancellationToken(canceled: true);
        }

        /// <summary>先撤销确认资格，再通知业务中止。取消回调可能反向调用退订，不能在消费循环中等待它。</summary>
        private void RevokeDelivery(EventDataResult data)
        {
            if (deliveries.TryRemove(data, out var delivery) && delivery.Stop is { } stop)
                _ = CancelDeliveryAsync(stop);
        }

        /// <summary>隔离业务取消处理器的异常，并在所有取消回调结束后释放本次取消源。</summary>
        private static async Task CancelDeliveryAsync(CancellationTokenSource stop)
        {
            try
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 外部注册的取消处理器不能中断消息接管和资源释放。
            }
            finally
            {
                stop.Dispose();
            }
        }

        /// <summary>
        /// 在业务处理成功后、事件返回前调用。所有回调正常结束且事件状态为成功时，插件才向 Redis 提交 XACK。
        /// 未确认、处理异常或状态为失败时保留待处理消息，超过空闲间隔后重试。
        /// </summary>
        /// <param name="data">本次消费事件。多个处理器共用一次确认，应由完成业务提交的处理器负责确认。</param>
        /// <returns>是否已为活动事件登记确认意图，不代表 Redis 已收到 XACK。</returns>
        public bool Acknowledge(EventDataResult data)
        {
            // 续租与登记可能并发。只更新确认位，不覆盖续租刚写入的期限，不允许复活已失效的事件。
            while (deliveries.TryGetValue(data, out var value) && Environment.TickCount64 < value.Deadline)
            {
                if (value.Accepted || deliveries.TryUpdate(data, value with { Accepted = true }, value))
                    return true;
            }
            return false;
        }

        /// <summary>生成流键。同一主题的流与去重键使用相同的 Redis 集群哈希标签，独立于普通存储 TAG。</summary>
        /// <param name="topic">逻辑主题。</param>
        /// <returns>Redis 中的物理流键。</returns>
        public static string GetStreamKey(string topic)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);
            return StreamPrefix + Uri.EscapeDataString(topic) + "}";
        }

        /// <summary>
        /// 在已有的独占锁文件中记录本次打开的随机标识。只有能独占打开相同目录中的同一标识，
        /// 才能证明旧会话已关闭。未知格式的锁文件保留原样，缺少证据时使用正常宽限时间。
        /// </summary>
        private static string CreateOwnerPrefix(FileStream lease, Basics options)
        {
            string directory = Path.GetFileName(Path.GetDirectoryName(lease.Name))!;
            string nonce = Guid.NewGuid().ToString("N");
            ReadOnlySpan<byte> header = "Snet.Redis/1 "u8;
            Span<byte> stamp = stackalloc byte[header.Length + 32];
            if (lease.Length == 0 || (lease.Length == stamp.Length && lease.Read(stamp) == stamp.Length &&
                stamp.StartsWith(header)))
            {
                header.CopyTo(stamp);
                Encoding.ASCII.GetBytes(nonce, stamp[header.Length..]);
                lease.Position = 0;
                lease.Write(stamp);
                lease.Flush();
            }
            else
            {
                directory = "-";
            }
            // 使用持有者自己的参数，避免同组滚动更新期间按竞争者的宽限期错误接管。
            return FormattableString.Invariant($"v1:{options.StreamTakeoverGraceMs}:{options.StreamCallbackGuardMs}:{directory}:{nonce}:");
        }

        /// <summary>
        /// 主动关闭时撤销会话戳，不能把仍可能有旧回调在执行的正常关闭当作进程崩溃。
        /// 锁文件由会话独占，必须在释放句柄前完成清理，不触碰无法识别的旧文件。
        /// </summary>
        private static void CloseOutboxLease(StreamSession session)
        {
            lock (session.Lease)
            {
                using var lease = session.Lease;
                if (!session.OwnerPrefix.Contains(":-:", StringComparison.Ordinal))
                    lease.SetLength(0);
            }
        }

        /// <summary>
        /// 路径只使用本地待发根目录和已验证的固定长度目录摘要。不存在、访问冲突、无权限或
        /// 会话已换代均不能证明原持有者已退出。只用于逻辑租期结束后的快速接管。
        /// </summary>
        private static bool HasClosedSession(StreamSession session, string directory, string nonce)
        {
            if (directory.Length != 64 || !directory.All(char.IsAsciiHexDigit) || !Guid.TryParseExact(nonce, "N", out _))
                return false;
            try
            {
                string root = Path.GetDirectoryName(Path.GetDirectoryName(session.Lease.Name)!)!;
                string path = Path.Combine(root, directory, "owner.lock");
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                Span<byte> stamp = stackalloc byte[45];
                return file.Length == stamp.Length && file.Read(stamp) == stamp.Length &&
                    stamp.SequenceEqual(Encoding.ASCII.GetBytes("Snet.Redis/1 " + nonce));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        /// <summary>打开实例独占的待发目录，恢复上次已提交但尚未收到服务器确认的记录。</summary>
        private static StreamSession OpenStreams(IDatabase db, Basics options)
        {
            string root = string.IsNullOrWhiteSpace(options.StreamOutboxDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snet.Redis", "Outbox")
                : Path.GetFullPath(options.StreamOutboxDirectory);
            string endpoints = string.Join(",", db.Multiplexer.GetEndPoints(true).Select(x => x.ToString()).Order(StringComparer.Ordinal));
            string identity = $"{endpoints}\n{db.Database}\n{options.SN}";
            string path = Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
            Directory.CreateDirectory(path);
            var lease = new FileStream(Path.Combine(path, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                var files = Directory.GetFiles(path, "*.pending");
                Array.Sort(files, StringComparer.Ordinal);
                if (files.Length > options.StreamOutboxCapacity)
                    throw new InvalidOperationException("待发消息数量超过当前容量");
                return new StreamSession(db, options.StreamGroup, options.SN, options.StreamClaimIdleMs,
                    Math.Max(options.StreamClaimIdleMs, options.StreamLeaseProtectionMs),
                    options.StreamTakeoverGraceMs, options.StreamCallbackGuardMs, options.StreamDedupSeconds,
                    options.ResponseType, options.StreamMaxLength,
                    options.StreamRetentionSeconds, options.StreamCleanupIntervalSeconds, lease, new(files),
                    new(options.StreamOutboxCapacity - files.Length, options.StreamOutboxCapacity), new(), new(),
                    CreateOwnerPrefix(lease, options));
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 同一主题固定使用 256 个分片。按完整业务 ID 的摘要分散顺序 ID，分片号只负责路由，不参与去重判定。
        /// 保留主题的 Redis 哈希标签，确保 Lua 涉及的键在同一槽。分片规则属于存储格式，不随配置改变。
        /// </summary>
        private static RedisKey GetDedupKey(string key, byte[] bytes)
            => GetDedupKey(key, bytes.AsSpan());

        /// <summary>按原始 16 字节 ID 计算分片，不把随消息变化的摘要纳入路由。</summary>
        private static RedisKey GetDedupKey(string key, ReadOnlySpan<byte> bytes)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(bytes, digest);
            return $"{key}:dedup:v1:{digest[0]:X2}";
        }

        /// <summary>
        /// 按 Redis 服务器毫秒时间判断逻辑过期。固定 16 字节业务 ID 对应发送期限（6 字节大端）及原始载荷摘要（32 字节）。
        /// 可附加首组的独立确认期限（6 字节）和组名。两个期限独立比较，不因合并存储延长或缩短窗口。
        /// </summary>
        private const string DedupReadScript = """
            redis.replicate_commands()
            local bucket = KEYS[#KEYS]
            -- 仅在校验已存在的记录或写入期限时读取一次服务器时间。
            local now
            local function milliseconds()
                if not now then
                    local clock = redis.call('TIME')
                    now = tonumber(clock[1]) * 1000 + math.floor(tonumber(clock[2]) / 1000)
                end
                return now
            end
            local function live(value, offset)
                return value and #value >= offset + 5 and struct.unpack('>I6', value, offset) > milliseconds()
            end

            """;

        /// <summary>
        /// 小组名与发送记录合并后不超过 64 字节。其他组或发送记录缺失时，按 ID、载荷摘要及组名单独存储。
        /// 长组名复用旧键的完整摘要，字段长度分别为 16、32 或至少 49 字节。兼容升级前尚在有效期内的完成键。
        /// </summary>
        private const string CompletionScript = """
            local group, id, digest = ARGV[1], ARGV[#ARGV-1], ARGV[#ARGV]
            local function separate()
                if #group > 20 then return string.sub(KEYS[3], -32) end
                return id .. digest .. group
            end
            local function matches(value)
                return value and string.sub(value, 7, 38) == digest
            end
            local function completed()
                local value = redis.call('HGET', bucket, id)
                if matches(value) and live(value, 39) and string.sub(value, 45) == group then return true end
                return live(redis.call('HGET', bucket, separate()), 1) or redis.call('GET', KEYS[3]) == '1'
            end

            """;

        /// <summary>
        /// 分片最晚期限控制整体过期。在最早可能过期前跳过扫描，此后每 32 次写入检查一页，最多回收 128 个字段。
        /// 仅回收全部期限均结束的字段。复用 n 保存最早期限或原有扫描计数，旧版遇到大值时会提前执行安全扫描。
        /// </summary>
        private const string DedupWriteScript = DedupReadScript + """
            local function remember(field, value, expires)
                local marker = tonumber(redis.call('HGET', bucket, 'n'))
                local previous = redis.call('PTTL', bucket)
                if previous == -2 then
                    redis.call('HSET', bucket, 'n', expires)
                    marker = expires
                end
                if previous < expires - now then redis.call('PEXPIREAT', bucket, expires) end
                -- n 为未来的最早期限时，分片内没有可回收记录。较短的窗口只前移扫描时间。
                if marker and marker > now then
                    if expires < marker then
                        redis.call('HSET', bucket, field, value, 'n', expires)
                    else
                        redis.call('HSET', bucket, field, value)
                    end
                    return
                end
                local counter = (marker or 0) + 1
                if counter >= 32 then
                    local cursor = redis.call('HGET', bucket, 'c') or '0'
                    local page = redis.call('HSCAN', bucket, cursor, 'COUNT', 128)
                    local expired = {}
                    for i = 1, #page[2], 2 do
                        local name, old = page[2][i], page[2][i+1]
                        if #name > 1 and not live(old, 1) and not live(old, 39) then
                            expired[#expired+1] = name
                            if #expired == 128 then break end
                        end
                    end
                    redis.call('HSET', bucket, 'c', page[1])
                    if #expired > 0 then redis.call('HDEL', bucket, unpack(expired)) end
                    counter = 0
                end
                redis.call('HSET', bucket, field, value, 'n', counter)
            end

            """;

        /// <summary>先核对新旧发送记录。复用 ID 时迁移仍有效的旧确认，追加失败仅撤销本次发送预留。</summary>
        private const string AppendBodyScript = """
            local function append(legacy, name, data, digest, seconds, id)
                local record = redis.call('HGET', bucket, id)
                local previous = live(record, 1) and string.sub(record, 7, 38) or redis.call('GET', legacy)
                if previous then
                    if previous ~= digest then return -1 end
                    return 0
                end
                if live(record, 39) then
                    local old = id .. string.sub(record, 7, 38) .. string.sub(record, 45)
                    redis.call('HSET', bucket, old, string.sub(record, 39, 44))
                end
                local expires = milliseconds() + tonumber(seconds) * 1000
                remember(id, struct.pack('>I6', expires) .. digest, expires)
                local added = redis.pcall('XADD', KEYS[1], '*', 'id', name, 'data', data)
                if type(added) == 'table' and added.err then
                    -- HSET 已成功；若 ACL 禁止 HDEL 则写入失效值，避免下次误判为已发布。
                    local undone = redis.pcall('HDEL', bucket, id)
                    if type(undone) == 'table' and undone.err then redis.call('HSET', bucket, id, '') end
                    return added
                end
                return 1
            end

            """;

        /// <summary>单条发布沿用原有参数顺序，包含旧发送键以兼容尚未过期的记录。</summary>
        private const string AppendScript = DedupWriteScript + AppendBodyScript + """
            return append(KEYS[2], ARGV[1], ARGV[2], ARGV[3], ARGV[4], ARGV[5])
            """;

        /// <summary>
        /// 同主题发布复用一次服务器时间和脚本上下文，分片键随当前消息切换。每条占一个位，
        /// 分别记录冲突和异常。每个窗口至多 15 条后续请求，掩码不超过 15 位。
        /// </summary>
        private const string AppendBatchScript = DedupWriteScript + AppendBodyScript + """
            local conflicts, failures = 0, 0
            for i = 2, #KEYS, 2 do
                -- 旧键末尾已有完整的十六进制 ID。固定长度头依次为原始 ID 和 SHA256，正文不参与切分。
                local header = ARGV[i+1]
                bucket = KEYS[i+1]
                local ok, value = pcall(append, KEYS[i], string.sub(KEYS[i], -32), ARGV[i],
                    string.sub(header, 17), ARGV[1], string.sub(header, 1, 16))
                if not ok or type(value) ~= 'number' then
                    failures = failures + 2^(i/2-1)
                elseif value < 0 then
                    conflicts = conflicts + 2^(i/2-1)
                end
            end
            if conflicts == 0 and failures == 0 then return 0 end
            return {conflicts, failures}
            """;

        /// <summary>Redis EVALSHA 协议指定的脚本标识，只用于查找脚本缓存。消息内容校验仍使用 SHA256。</summary>
        private static readonly byte[] appendScriptHash = SHA1.HashData(Encoding.UTF8.GetBytes(AppendScript));

        /// <summary>窗口包含一条直发请求，其余位置与脚本的非负整数位掩码一一对应。</summary>
        private const int StreamWriteWindow = 16;

        /// <summary>排队发布保留独立的消息 ID 和回执。连接故障交由各自调用执行原有本机持久化流程。</summary>
        private readonly record struct PendingWrite(StreamRecord Item, TaskCompletionSource Completion);

        /// <summary>
        /// 每个会话独立合并并发写入。第一条立即提交，其余在首条返回或窗口已满时提交，绝不等待定时器。
        /// 同一窗口仅队首已发出；满窗移交后，旧队首依靠回执实例识别自己的窗口，不能重复发送后续命令。
        /// </summary>
        private static Task AppendConcurrentAsync(StreamSession session, StreamRecord item)
        {
            var write = new PendingWrite(item, new(TaskCreationOptions.RunContinuationsAsynchronously));
            PendingWrite[]? batch = null;
            lock (session.Writes)
            {
                session.Writes.Add(write);
                if (session.Writes.Count == StreamWriteWindow)
                    batch = TakeWrites(session.Writes);
                else if (session.Writes.Count > 1)
                    return write.Completion.Task;
            }
            if (batch == null)
                _ = SendFirstAsync(session, write);
            else
                _ = SendBatchAsync(session, batch);
            return write.Completion.Task;
        }

        /// <summary>仅在会话写锁内转交尚未发出的命令。网络 I/O、等待和回执通知始终在锁外。</summary>
        private static PendingWrite[] TakeWrites(List<PendingWrite> writes)
        {
            if (writes.Count == 1)
            {
                writes.Clear();
                return [];
            }
            var batch = new PendingWrite[writes.Count - 1];
            writes.CopyTo(1, batch, 0, batch.Length);
            writes.Clear();
            return batch;
        }

        /// <summary>单条请求不等待其他发布。无论首条成功、冲突或失败，均移交已入队的后续请求。</summary>
        private static async Task SendFirstAsync(StreamSession session, PendingWrite first)
        {
            try
            {
                await AppendStreamAsync(session, first.Item).ConfigureAwait(false);
                first.Completion.TrySetResult();
            }
            catch (Exception ex)
            {
                first.Completion.TrySetException(ex);
            }
            finally
            {
                PendingWrite[]? batch = null;
                lock (session.Writes)
                {
                    if (session.Writes.Count > 0 && session.Writes[0].Completion == first.Completion)
                        batch = TakeWrites(session.Writes);
                }
                if (batch is { Length: > 0 })
                    await SendBatchAsync(session, batch).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 同主题小消息在同一哈希槽内执行，完整声明流键、旧去重键和分片键。
        /// 仅单项异常沿用原 ID 走普通命令，以保留原有错误分类和断线落盘语义。
        /// </summary>
        private static async Task AppendTopicBatchAsync(StreamSession session, PendingWrite[] writes)
        {
            string key = GetStreamKey(writes[0].Item.Topic);
            var keys = new RedisKey[1 + writes.Length * 2];
            var values = new RedisValue[keys.Length];
            keys[0] = key;
            values[0] = session.DedupSeconds;
            for (int i = 0; i < writes.Length; i++)
            {
                var item = writes[i].Item;
                // 减少重复的 ID 文本、参数和数组分配。Redis 的键、字段、消息正文格式保持不变。
                int offset = 1 + i * 2;
                var header = new byte[16 + SHA256.HashSizeInBytes];
                item.Id.TryWriteBytes(header);
                SHA256.HashData(item.Payload, header.AsSpan(16));
                keys[offset] = $"{key}:sent:{item.Id:N}";
                keys[offset + 1] = GetDedupKey(key, header.AsSpan(0, 16));
                values[offset] = item.Payload;
                values[offset + 1] = header;
            }

            var reply = await session.Db.ScriptEvaluateAsync(AppendBatchScript, keys, values).ConfigureAwait(false);
            if (reply.Resp2Type == ResultType.Integer && (long)reply == 0)
            {
                foreach (var write in writes)
                    write.Completion.TrySetResult();
                return;
            }

            var masks = (RedisResult[]?)reply;
            if (masks is not { Length: 2 })
                throw new InvalidDataException("流发布回执格式错误");
            int conflicts = (int)masks[0];
            int failures = (int)masks[1];
            for (int i = 0; i < writes.Length; i++)
            {
                var write = writes[i];
                if ((conflicts & (1 << i)) != 0)
                    write.Completion.TrySetException(new InvalidDataException(ConflictMessage));
                else if ((failures & (1 << i)) == 0)
                    write.Completion.TrySetResult();
                else
                {
                    try
                    {
                        await AppendStreamAsync(session, write.Item).ConfigureAwait(false);
                        write.Completion.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        write.Completion.TrySetException(ex);
                    }
                }
            }
        }

        /// <summary>只合并同槽且正文总量不超过 64 KiB 的小批量，避免长脚本占用 Redis。</summary>
        private static bool CanAppendTogether(PendingWrite[] writes)
        {
            if (writes.Length is < 2 or >= StreamWriteWindow)
                return false;
            int remaining = 65536;
            string topic = writes[0].Item.Topic;
            foreach (var write in writes)
            {
                remaining -= write.Item.Payload.Length;
                if (remaining < 0 || write.Item.Topic != topic)
                    return false;
            }
            return true;
        }

        /// <summary>合并网络提交。同主题小批量共用脚本，其他请求独立执行，逐条检查冲突并返回回执。</summary>
        private static async Task SendBatchAsync(StreamSession session, PendingWrite[] writes)
        {
            if (CanAppendTogether(writes))
            {
                try
                {
                    await AppendTopicBatchAsync(session, writes).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    foreach (var write in writes)
                        write.Completion.TrySetException(ex);
                }
                return;
            }

            var replies = new Task<RedisResult>?[writes.Length];
            try
            {
                var batch = writes.Length > 1 ? session.Db.CreateBatch() : null;
                for (int i = 0; i < writes.Length; i++)
                {
                    try
                    {
                        replies[i] = AppendCommand(batch ?? (IDatabaseAsync)session.Db, writes[i].Item, session.DedupSeconds);
                    }
                    catch (Exception ex)
                    {
                        writes[i].Completion.TrySetException(ex);
                    }
                }
                batch?.Execute();
            }
            catch (Exception ex)
            {
                // 提交中断时库可能已使部分命令失败。观察其异常，未知结果由原 ID 重放保护。
                foreach (var reply in replies)
                    _ = reply?.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                foreach (var write in writes)
                    write.Completion.TrySetException(ex);
                return;
            }
            for (int i = 0; i < replies.Length; i++)
            {
                if (replies[i] is not { } reply)
                    continue;
                try
                {
                    await CheckAppendAsync(session, writes[i].Item, reply).ConfigureAwait(false);
                    writes[i].Completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    writes[i].Completion.TrySetException(ex);
                }
            }
        }

        /// <summary>写入或相同内容重试均为成功，ID 与载荷冲突只向对应的发布方返回失败。</summary>
        private static async Task CheckAppendAsync(StreamSession session, StreamRecord item, Task<RedisResult> reply)
        {
            RedisResult result;
            try
            {
                result = await reply.ConfigureAwait(false);
            }
            catch (RedisServerException ex) when (ex.Message.StartsWith("NOSCRIPT", StringComparison.Ordinal))
            {
                // 服务重启或脚本缓存清空时，仅单独重试该命令一次，不重发其他已成功的命令。
                result = await AppendCommand(session.Db, item, session.DedupSeconds).ConfigureAwait(false);
            }
            if ((long)result < 0)
                throw new InvalidDataException(ConflictMessage);
        }

        /// <summary>纯发布、较大载荷、窗口首条及待发文件重放均直接执行。</summary>
        private static Task AppendStreamAsync(StreamSession session, StreamRecord item)
            => CheckAppendAsync(session, item, AppendCommand(session.Db, item, session.DedupSeconds));

        /// <summary>直接发送与网络批处理共用同一原子脚本和存储格式。</summary>
        private static Task<RedisResult> AppendCommand(IDatabaseAsync db, StreamRecord item, int seconds)
        {
            string key = GetStreamKey(item.Topic);
            string id = item.Id.ToString("N");
            byte[] field = item.Id.ToByteArray();
            RedisKey[] keys = [key, $"{key}:sent:{id}", GetDedupKey(key, field)];
            RedisValue[] values = [id, item.Payload, SHA256.HashData(item.Payload), seconds, field];
            // 字符串重载遇到 NOSCRIPT 会在原对象上自动重试，已执行的 IBatch 无法再次派发。
            // 批内显式使用 EVALSHA，让缓存未命中返回到 CheckAppendAsync，在普通连接上补发。
            return db is IBatch
                ? db.ScriptEvaluateAsync(appendScriptHash, keys, values)
                : db.ScriptEvaluateAsync(AppendScript, keys, values);
        }

        /// <summary>临时断线、超时、服务启动和切换主节点时，允许沿用同一消息 ID 重试。</summary>
        private static bool IsTransient(Exception error)
            => error is RedisConnectionException or TimeoutException ||
               error is RedisServerException server && (server.Message.StartsWith("LOADING", StringComparison.Ordinal) ||
                   server.Message.StartsWith("TRYAGAIN", StringComparison.Ordinal) ||
                   server.Message.StartsWith("READONLY", StringComparison.Ordinal));

        /// <summary>仅在连接中断或提交结果未知时本地持久化。临时文件刷盘后同目录改名，避免重放半条消息。</summary>
        private async Task<bool> SendStreamAsync(StreamSession session, StreamRecord item, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (session.Db.Multiplexer.IsConnected)
            {
                try
                {
                    // 限制每个窗口的消息体总量在 1 MiB 以内，避免大消息拖慢同批小消息。
                    if (hasStreamReaders && item.Payload.Length <= 65536)
                        await AppendConcurrentAsync(session, item).ConfigureAwait(false);
                    else
                        await AppendStreamAsync(session, item).ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex) when (IsTransient(ex))
                {
                    // 提交结果可能未知，此后不响应调用方取消，按原 ID 落盘并幂等重放。
                }
            }

            if (!session.Slots.Wait(0))
                throw new IOException("本地待发容量已满");
            string name = $"{DateTime.UtcNow.Ticks:D19}-{Guid.NewGuid():N}";
            string path = Path.Combine(Path.GetDirectoryName(session.Lease.Name)!, name);
            // Redis 可能已经执行了本次写入，排队时仍须保留容量并按原 ID 完成落盘。
            await session.OutboxWriters.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!session.Lease.CanWrite)
                    throw new IOException("待发目录已关闭");
                await using (var file = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(file, item).ConfigureAwait(false);
                    file.Flush(true);
                }
                lock (session.Lease)
                {
                    if (!session.Lease.CanWrite)
                        throw new IOException("待发目录已关闭");
                    File.Move(path + ".tmp", path + ".pending");
                }
                session.Pending.Enqueue(path + ".pending");
                return false;
            }
            catch
            {
                session.Slots.Release();
                File.Delete(path + ".tmp");
                throw;
            }
            finally
            {
                session.OutboxWriters.Release();
            }
        }

        /// <summary>有界并行补发，只有 Redis 确认写入或确认重复后才删除本机记录。坏文件保留并报告。</summary>
        private async Task ReplayAsync(StreamSession session)
        {
            var token = session.Stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (session.Pending.IsEmpty || !session.Db.Multiplexer.IsConnected)
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }

                    int count = Math.Min(16, session.Pending.Count);
                    var batch = new Task[count];
                    for (int i = 0; i < count; i++)
                        batch[i] = ReplayOneAsync(session);
                    try
                    {
                        await Task.WhenAll(batch).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await ReportStreamErrorAsync(ex, token).ConfigureAwait(false);
                        await Task.Delay(1000, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        /// <summary>一条待发消息失败后移至队尾，不阻塞其他主题。</summary>
        private static async Task ReplayOneAsync(StreamSession session)
        {
            if (!session.Pending.TryDequeue(out var file))
                return;
            bool conflict = false;
            try
            {
                StreamRecord item;
                await using (var input = File.OpenRead(file))
                    item = await JsonSerializer.DeserializeAsync<StreamRecord>(input, cancellationToken: session.Stop.Token).ConfigureAwait(false);
                if (item.Id == Guid.Empty || item.Payload == null || string.IsNullOrWhiteSpace(item.Topic))
                    throw new InvalidDataException("待发记录无效");
                try
                {
                    await AppendStreamAsync(session, item).ConfigureAwait(false);
                }
                catch (InvalidDataException ex) when (ex.Message == ConflictMessage)
                {
                    // Redis 已明确拒绝同 ID 的不同正文。保留现场供人工核对，禁止等去重窗口结束后再次写入。
                    conflict = true;
                    string destination = Path.ChangeExtension(file, ".conflict");
                    if (File.Exists(destination))
                        destination = Path.ChangeExtension(file, $"{Guid.NewGuid():N}.conflict");
                    File.Move(file, destination);
                    session.Slots.Release();
                    throw;
                }
                File.Delete(file);
                session.Slots.Release();
            }
            catch when (!conflict)
            {
                // 只有尚未判定冲突的记录才允许重试。隔离时磁盘报错也不能重新发布冲突正文。
                session.Pending.Enqueue(file);
                throw;
            }
        }


        /// <summary>消费组从保留的首条消息开始；组已存在时绝不重置消费位置。</summary>
        private static async Task EnsureGroupAsync(StreamSession session, string key)
        {
            try
            {
                await session.Db.StreamCreateConsumerGroupAsync(key, session.Group, "0-0", true).ConfigureAwait(false);
            }
            catch (RedisServerException ex) when (ex.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
        }

        /// <summary>
        /// 在 Redis 内原子核对所有现存消费组并精确裁剪。只删除各组均已投递且不在任何待确认列表中的连续前缀。
        /// 用十进制字符串逐段比较流 ID，避免 Lua 浮点数舍入导致同毫秒大序号误删。每次最多检查 64 条。
        /// </summary>
        private const string TrimStreamScript = """
            redis.replicate_commands()
            local key = KEYS[1]
            local maxLength = tonumber(ARGV[1])
            local lifetime = tonumber(ARGV[2])
            local length = redis.call('XLEN', key)
            local excess = maxLength > 0 and length - maxLength or 0
            if length == 0 or (excess <= 0 and lifetime == 0) then return 0 end

            local function before(a, b)
                local x, y = string.match(a, '^(%d+)%-(%d+)$')
                local u, v = string.match(b, '^(%d+)%-(%d+)$')
                if #x ~= #u then return #x < #u end
                if x ~= u then return x < u end
                if #y ~= #v then return #y < #v end
                return y < v
            end

            local delivered, pending
            for _, group in ipairs(redis.call('XINFO', 'GROUPS', key)) do
                local name, last, total
                for i = 1, #group, 2 do
                    if group[i] == 'pending' then total = group[i+1] end
                    if group[i] == 'name' then name = group[i+1] end
                    if group[i] == 'last-delivered-id' then last = group[i+1] end
                end
                if not name or not last or not total or last == '0-0' then return 0 end
                if not delivered or before(last, delivered) then delivered = last end
                local first = redis.call('XPENDING', key, name, '-', '+', 1)[1]
                if total > 0 and not first then return 0 end
                if first and (not pending or before(first[1], pending)) then pending = first[1] end
            end
            if not delivered then return 0 end

            local cutoff = 0
            if lifetime > 0 then
                local now = redis.call('TIME')
                cutoff = (tonumber(now[1]) - lifetime) * 1000 + math.floor(tonumber(now[2]) / 1000)
            end
            -- 排他上界使未确认、未到期的消息不会在每次轮询时重复载入脚本。
            local stop = pending
            if excess <= 0 then
                if cutoff <= 0 then return 0 end
                local expiry = string.format('%.0f-0', cutoff)
                if not stop or before(expiry, stop) then stop = expiry end
            end
            local upper = delivered
            if stop and not before(delivered, stop) then upper = '(' .. stop end
            local count = 0
            local limit = lifetime > 0 and 64 or math.min(excess, 64)
            for _, entry in ipairs(redis.call('XRANGE', key, '-', upper, 'COUNT', limit)) do
                if count >= excess and tonumber(string.match(entry[1], '^%d+')) >= cutoff then break end
                count = count + 1
            end
            if count == 0 then return 0 end
            return redis.call('XTRIM', key, 'MAXLEN', '=', length - count)
            """;

        /// <summary>在现有消费任务中调度清理。满批时加快追赶，清理异常单独报告，不中断正常收取和确认。</summary>
        private async Task<long> TrimStreamAsync(StreamSession session, string key, CancellationToken token)
        {
            long delay = session.CleanupSeconds * 1000L;
            try
            {
                var removed = await session.Db.ScriptEvaluateAsync(TrimStreamScript, [key],
                    [session.MaxLength, session.RetentionSeconds]).ConfigureAwait(false);
                if ((long)removed == 64)
                    delay = 10;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                await ReportStreamErrorAsync(ex, token).ConfigureAwait(false);
            }
            return Environment.TickCount64 + delay;
        }

        /// <summary>分批读取新消息，周期性扫描并接管超时未确认记录。断线后继续沿用原组及待确认列表。</summary>
        private async Task ReadStreamAsync(StreamSession session, string topic, CancellationToken token)
        {
            string key = GetStreamKey(topic);
            RedisValue cursor = "0-0";
            // XAUTOCLAIM 即使没有领取到处理权也会重置空闲计时。订阅间不共享复查队列。
            session = session with { Rechecks = new() };
            long scanAt = 0;
            long trimAt = session.MaxLength > 0 || session.RetentionSeconds > 0 ? 0 : long.MaxValue;
            bool ensureGroup = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!session.Db.Multiplexer.IsConnected)
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }
                    try
                    {
                        if (ensureGroup)
                        {
                            await EnsureGroupAsync(session, key).ConfigureAwait(false);
                            ensureGroup = false;
                        }
                        if (Environment.TickCount64 >= trimAt)
                            trimAt = await TrimStreamAsync(session, key, token).ConfigureAwait(false);
                        if (session.Rechecks.Count != 0)
                            await RecheckOwnersAsync(session, topic, key, token).ConfigureAwait(false);
                        if (Environment.TickCount64 >= scanAt)
                        {
                            var stale = await session.Db.StreamAutoClaimAsync(key, session.Group, session.Consumer,
                                session.IdleMs, cursor, 32).ConfigureAwait(false);
                            cursor = stale.NextStartId;
                            scanAt = Environment.TickCount64 + (cursor == "0-0" ? Math.Min(1000, session.IdleMs / 2) : 0);
                            if (stale.ClaimedEntries.Length > 0)
                                await DeliverBatchAsync(session, topic, key, stale.ClaimedEntries, token).ConfigureAwait(false);
                        }

                        token.ThrowIfCancellationRequested();
                        var entries = await session.Db.StreamReadGroupAsync(key, session.Group, session.Consumer, ">", 32).ConfigureAwait(false);
                        if (entries.Length > 0)
                            await DeliverBatchAsync(session with { Rechecks = null }, topic, key, entries, token).ConfigureAwait(false);
                        else
                            await Task.Delay(30, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        ensureGroup = ex is RedisServerException error && error.Message.StartsWith("NOGROUP", StringComparison.Ordinal);
                        await ReportStreamErrorAsync(ex, token).ConfigureAwait(false);
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
        }

        /// <summary>
        /// 完成标记绑定消费组、业务 ID 和原始载荷，避免长时间积压后同一 ID 的新内容被旧确认吞掉。
        /// 组名放在固定长度 ID 和载荷摘要之前，摘要字节与旧版完成键后缀保持一致。
        /// </summary>
        private static byte[] GetLegacyCompletionKey(string key, string group, byte[] id, byte[] digest)
        {
            byte[] identity = [.. Encoding.UTF8.GetBytes(group), .. id, .. digest];
            return [.. Encoding.UTF8.GetBytes(key + ":ack:"), .. SHA256.HashData(identity)];
        }

        /// <summary>
        /// 流重建后同一条目 ID 可能指向不同消息。仅看待确认列表或租约不足以证明消息身份。
        /// 在同一脚本中按流 ID 精确读取一条，逐字节核对原始业务 ID 和正文。
        /// XAUTOCLAIM 可以改变待确认列表中的消费者名称，不能把该名称当作处理权凭证。
        /// </summary>
        private const string CurrentEntryScript = """
            local function current()
                local key, entry = KEYS[1], ARGV[2]
                if not redis.call('XPENDING', key, ARGV[1], entry, entry, 1)[1] then return false end
                local row = redis.call('XRANGE', key, entry, entry)[1]
                if not row then return false end
                local fields = row[2]
                local name, data
                for i = 1, #fields, 2 do
                    if fields[i] == 'id' then
                        if name then return false end
                        name = fields[i+1]
                    elseif fields[i] == 'data' then
                        if data then return false end
                        data = fields[i+1]
                    end
                end
                return name == ARGV[#ARGV-3] and data == ARGV[#ARGV-2]
            end

            """;

        /// <summary>先核实消息身份，再使用完成标记或领取租约。旧版 done 缺少内容凭据，不能直接确认。</summary>
        private const string AcquireScript = DedupReadScript + CompletionScript + CurrentEntryScript + """
            if not current() then return 0 end
            if completed() then
                redis.call('XACK', KEYS[1], ARGV[1], ARGV[2])
                return 0
            end
            local owner = redis.call('GET', KEYS[2])
            if owner and owner ~= 'done' then
                local ttl = redis.call('PTTL', KEYS[2])
                if ttl < 0 or #owner > 192 then return 0 end
                if #ARGV == 8 then return {owner, ttl} end
                -- 接管决策在客户端完成，提交前必须再次核对原令牌和服务器剩余时间。
                if owner ~= ARGV[5] or ttl > tonumber(ARGV[6]) then return 0 end
            end
            redis.call('SET', KEYS[2], ARGV[3], 'PX', ARGV[4])
            return 1
            """;

        /// <summary>
        /// 所有权键在处理租约过期后继续阻挡竞争者，但不再授权确认或续租。以 Redis 剩余时间为准，
        /// 防止网络积压的命令在宽限期内生效。只有已退出的回调可以放弃保护，失效的续租不能提前解锁。
        /// 原令牌已消失时仅复核完成标记，不修改接管者的租约或待确认列表。
        /// </summary>
        private const string ConfirmScript = DedupWriteScript + CompletionScript + CurrentEntryScript + """
            local owner = redis.call('GET', KEYS[2])
            if owner and string.sub(owner, 1, 1) == '!' and (ARGV[4] == 'retry' or ARGV[4] == 'retire') then
                owner = string.match(owner, '^!%d+:(.+)$')
            end
            if owner ~= ARGV[3] then
                if ARGV[4] == 'ack' and completed() then return 1 end
                return 0
            end
            if ARGV[4] == 'retry' then
                redis.call('DEL', KEYS[2])
            elseif ARGV[4] == 'retire' then
                -- 只更新退出信号。剩余时间来自 Redis，保留原过期时间，不恢复处理权。
                local ttl = redis.call('PTTL', KEYS[2])
                if ttl < 0 or not current() then return 0 end
                redis.call('SET', KEYS[2], '!' .. ttl .. ':' .. owner, 'KEEPTTL')
            elseif redis.call('PTTL', KEYS[2]) <= tonumber(ARGV[6]) or not current() then
                if ARGV[4] == 'ack' then redis.call('DEL', KEYS[2]) end
                return 0
            elseif ARGV[4] == 'renew' then
                return redis.call('PEXPIRE', KEYS[2], ARGV[5])
            else
                local expires = milliseconds() + tonumber(ARGV[5]) * 1000
                local stamp = struct.pack('>I6', expires)
                local record = redis.call('HGET', bucket, id)
                if #group <= 20 and matches(record) and live(record, 1) and not live(record, 39) then
                    remember(id, string.sub(record, 1, 38) .. stamp .. group, expires)
                else
                    remember(separate(), stamp, expires)
                end
                redis.call('XACK', KEYS[1], ARGV[1], ARGV[2])
                redis.call('DEL', KEYS[2])
            end
            return 1
            """;

        /// <summary>
        /// 同主题确认和领取共用一次请求。两段逻辑使用各自的键、参数及所有权令牌，沿用单条脚本。
        /// 只有上一条确认成功才领取下一条。若后半段失败，已完成标记允许调用方安全复核前一条。
        /// </summary>
        private const string AdvanceScript = """
            local function confirm(KEYS, ARGV)
            """ + "\n" + ConfirmScript + "\n" + """
            end
            local function acquire(KEYS, ARGV)
            """ + "\n" + AcquireScript + "\n" + """
            end
            local result = confirm({KEYS[1], KEYS[2], KEYS[3], KEYS[4]},
                {ARGV[1], ARGV[2], ARGV[3], 'ack', ARGV[4], ARGV[16], ARGV[5], ARGV[6], ARGV[7], ARGV[8]})
            if result ~= 1 then return -1 end
            return acquire({KEYS[1], KEYS[5], KEYS[6], KEYS[7]},
                {ARGV[1], ARGV[9], ARGV[10], ARGV[11], ARGV[12], ARGV[13], ARGV[14], ARGV[15]})
            """;

        /// <summary>一次领取使用的令牌和原始条目快照。只有确认成功或放弃后才允许丢弃原始正文。</summary>
        private readonly record struct StreamReceipt(RedisKey[] Keys, RedisValue EntryId, string Owner,
            RedisValue Name, byte[] Payload, byte[] Field, byte[] Digest);

        /// <summary>确认、续租和放弃都携带原令牌。脚本核对原始条目，不信任客户端的连接状态或本地时间。</summary>
        private static Task<RedisResult> ConfirmCommandAsync(StreamSession session, StreamReceipt receipt, string action)
            => session.Db.ScriptEvaluateAsync(ConfirmScript, receipt.Keys,
                [session.Group, receipt.EntryId, receipt.Owner, action, action == "renew" ? session.OwnerTtlMs : session.DedupSeconds,
                    session.ExitMs,
                    receipt.Name, receipt.Payload, receipt.Field, receipt.Digest]);

        /// <summary>
        /// 仅复查已满足空闲条件且被其他令牌阻挡的条目。原文重新读取，领取时仍由脚本核对待确认状态。
        /// 每次最多复查八条，避免大量长回调阻塞读取新消息。断线或复查失败后仍由消费组扫描恢复。
        /// </summary>
        private async Task RecheckOwnersAsync(StreamSession session, string topic, string key, CancellationToken token)
        {
            var rechecks = session.Rechecks!;
            long now = Environment.TickCount64;
            List<RedisValue>? due = null;
            foreach (var pair in rechecks)
            {
                if (pair.Value.At > now)
                    continue;
                (due ??= new(8)).Add(pair.Key);
                if (due.Count == 8)
                    break;
            }
            if (due == null)
                return;
            foreach (var entry in due)
            {
                token.ThrowIfCancellationRequested();
                var expected = rechecks[entry];
                rechecks.Remove(entry);
                var row = await session.Db.StreamRangeAsync(key, entry, entry, 1).ConfigureAwait(false);
                // 同名流重建后可能复用条目 ID。新消息必须经过它自己的首次投递和空闲判定。
                if (row.Length == 0 || row[0]["id"] != expected.Name || row[0]["data"].IsNull ||
                    !SHA256.HashData((byte[])row[0]["data"]!).AsSpan().SequenceEqual(expected.Digest))
                    continue;
                await DeliverBatchAsync(session, topic, key, row, token).ConfigureAwait(false);
            }
        }

        /// <summary>命名对象仅表示本机存在活动回调。既不获取互斥锁所有权，也不跨异步线程释放互斥锁。</summary>
        private const string CallbackPrefix = "Snet.Redis.Callback.";

        /// <summary>仅接受本插件生成的随机标识。无法访问本机对象时保守等待保护上限。</summary>
        private static bool HasActiveCallback(string id)
        {
            try
            {
                if (!Mutex.TryOpenExisting(CallbackPrefix + id, out var marker))
                    return false;
                marker.Dispose();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                return true;
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
        }

        /// <summary>
        /// 竞争者不能通过本地时钟判定租约到期。原会话确已关闭且没有活动回调时，可在处理租期结束后
        /// 跳过剩余宽限。跨主机缺少本地证据时保留原有宽限，仍在执行的回调还可主动报告退出状态。
        /// 最终以同一脚本再次核实旧令牌、剩余时间和原始消息，新持有者不会被迟到的复查覆盖。
        /// </summary>
        private static async Task<bool> TryTakeOverAsync(StreamSession session, StreamReceipt receipt, string owner,
            long ttl, CancellationToken token)
        {
            // 最多保留 256 个条目 ID。复查丢失、进程退出或队列已满时由正常 XAUTOCLAIM 兜底。
            void Recheck(long remaining)
            {
                if (remaining < session.IdleMs && session.Rechecks is { Count: < 256 } pending)
                    pending[receipt.EntryId] = (Environment.TickCount64 + Math.Max(250, remaining), receipt.Name, receipt.Digest);
            }

            string original = owner;
            if (owner.StartsWith('!'))
            {
                int separator = owner.IndexOf(':');
                // 只信任最近三秒的退出信号。旧进程报告后崩溃时，不必再等完额外保护期。
                if (separator <= 1 || !long.TryParse(owner.AsSpan(1, separator - 1), out long reported) ||
                    reported < ttl || reported - ttl < 3000)
                {
                    Recheck(Math.Min(ttl, 750));
                    return false;
                }
                original = owner[(separator + 1)..];
            }
            string[] fields = original.Split(':');
            if (fields.Length != 6 || fields[0] != "v1" ||
                !int.TryParse(fields[1], out int grace) || grace < 0 ||
                !int.TryParse(fields[2], out int guard) || guard < 0 ||
                !Guid.TryParseExact(fields[5], "N", out _))
            {
                // 旧版本的令牌没有阶段信息，只能等待它本身到期。
                Recheck(ttl);
                return false;
            }
            long exitMs = (long)grace + guard;
            if (ttl > exitMs)
            {
                Recheck(ttl - exitMs);
                return false;
            }

            if (HasActiveCallback(fields[5]))
            {
                Recheck(Math.Min(ttl, 750));
                return false;
            }
            long allowed = guard;
            if (ttl > guard)
            {
                if (!HasClosedSession(session, fields[3], fields[4]) || HasActiveCallback(fields[5]))
                {
                    Recheck(Math.Min(ttl - guard, 1000));
                    return false;
                }
                allowed = exitMs;
            }
            token.ThrowIfCancellationRequested();
            var result = await session.Db.ScriptEvaluateAsync(AcquireScript, receipt.Keys,
                [session.Group, receipt.EntryId, receipt.Owner, session.OwnerTtlMs, owner, allowed,
                    receipt.Name, receipt.Payload, receipt.Field, receipt.Digest]).ConfigureAwait(false);
            return (long)result == 1;
        }

        /// <summary>
        /// 同一主题串行回调。正常情况下合并上一条确认和下一条领取，出错时使用原令牌独立复核。
        /// 遇到无效条目时先提交上一条，再调用可能长时间等待的外部诊断处理器。
        /// </summary>
        private async Task DeliverBatchAsync(StreamSession session, string topic, string key, StreamEntry[] entries,
            CancellationToken token)
        {
            StreamReceipt? pending = null;
            string encodedGroup = Uri.EscapeDataString(session.Group);
            try
            {
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    session.Rechecks?.Remove(entry.Id);
                    RedisValue name = entry["id"];
                    if (!Guid.TryParseExact(name, "N", out var id) || id == Guid.Empty || entry["data"].IsNull)
                    {
                        if (pending is { } valid)
                        {
                            await FinishDeliveryAsync(session, valid, true, token).ConfigureAwait(false);
                            pending = null;
                        }
                        // 保留坏记录的待确认状态，避免每次接管都在同一条中断。
                        await ReportStreamErrorAsync(new InvalidDataException(InvalidEntryMessage), token).ConfigureAwait(false);
                        continue;
                    }

                    byte[] field = id.ToByteArray();
                    byte[] payload = (byte[])entry["data"]!;
                    byte[] digest = SHA256.HashData(payload);
                    byte[] legacy = GetLegacyCompletionKey(key, session.Group, field, digest);
                    RedisKey[] keys = [key, $"{key}:group:{encodedGroup}:{id:N}", legacy, GetDedupKey(key, field)];
                    string owner = session.OwnerPrefix + Guid.NewGuid().ToString("N");
                    var receipt = new StreamReceipt(keys, entry.Id, owner, name, payload, field, digest);
                    long started = Environment.TickCount64;
                    RedisResult acquired;
                    if (pending is { } previous)
                    {
                        // 网络中断可能发生在确认之后、领取之前。保留 pending 到脚本返回，再决定是否继续。
                        acquired = await session.Db.ScriptEvaluateAsync(AdvanceScript,
                            [key, previous.Keys[1], previous.Keys[2], previous.Keys[3], keys[1], keys[2], keys[3]],
                            [session.Group, previous.EntryId, previous.Owner, session.DedupSeconds, previous.Name,
                                previous.Payload, previous.Field, previous.Digest, entry.Id, owner, session.OwnerTtlMs,
                                name, payload, field, digest, session.ExitMs]).ConfigureAwait(false);
                        pending = null;
                        if (acquired.Resp2Type == ResultType.Integer && (long)acquired < 0)
                            throw new InvalidOperationException("消息处理权已过期");
                    }
                    else
                    {
                        acquired = await session.Db.ScriptEvaluateAsync(AcquireScript, keys,
                            [session.Group, entry.Id, owner, session.OwnerTtlMs, name, payload, field, digest]).ConfigureAwait(false);
                    }
                    if (acquired.Resp2Type != ResultType.Integer)
                    {
                        var occupied = (RedisResult[])acquired!;
                        started = Environment.TickCount64;
                        if (!await TryTakeOverAsync(session, receipt, (string)occupied![0]!, (long)occupied[1], token)
                            .ConfigureAwait(false))
                            continue;
                    }
                    else if ((long)acquired != 1)
                        continue;

                    // 以发出命令的时间作为本地期限起点，不能把网络等待时间算作剩余租期。
                    if (!token.IsCancellationRequested && Environment.TickCount64 - started >= session.IdleMs / 3)
                    {
                        started = Environment.TickCount64;
                        var renewed = await ConfirmCommandAsync(session, receipt, "renew").ConfigureAwait(false);
                        if ((long)renewed != 1)
                        {
                            // 慢领取可能已进入退出宽限期。未启动回调时可按原令牌提前归还。
                            await ReleaseAfterCallbackAsync(Task.CompletedTask, session, receipt).ConfigureAwait(false);
                            continue;
                        }
                    }

                    long deadline = GetDeliveryDeadline(session, started);
                    if (token.IsCancellationRequested || Environment.TickCount64 >= deadline)
                    {
                        // 已取得处理权但尚未进入回调。退订或关闭须在客户端释放前归还本次令牌，不能等待整个租期。
                        await ReleaseAfterCallbackAsync(Task.CompletedTask, session, receipt).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        continue;
                    }
                    // 业务方可能原地修改字节数组，不能让它改变后续确认要核对的原文。
                    object body = session.Response == ResponseType.Bytes
                        ? payload.AsSpan().ToArray() : Decode(session.Response, topic, entry["data"]);
                    var data = new EventDataResult(true, "收到 Redis Streams 消息", body);
                    deliveries[data] = new StreamDelivery(id, deadline);
                    bool accepted = false;
                    try
                    {
                        accepted = await InvokeStreamHandlerAsync(session, data, receipt, deadline, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        RevokeDelivery(data);
                        if (accepted)
                            pending = receipt;
                        else if (!token.IsCancellationRequested)
                            await FinishDeliveryAsync(session, receipt, false, token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (pending is { } last)
                    await FinishDeliveryAsync(session, last, true, token).ConfigureAwait(false);
            }
        }

        /// <summary>按发送时的单调时钟保守估计有效时间，留出 10%（最多一秒）供业务在接管前响应取消。</summary>
        private static long GetDeliveryDeadline(StreamSession session, long started)
            => started + session.LeaseMs - Math.Min(1000, session.LeaseMs / 10);

        /// <summary>续租只更新期限，不覆盖与续租并发登记的确认，也不重新添加已撤销的事件。</summary>
        private void UpdateDeliveryDeadline(EventDataResult data, long deadline)
        {
            while (deliveries.TryGetValue(data, out var value))
            {
                if (deliveries.TryUpdate(data, value with { Deadline = deadline }, value))
                    return;
            }
        }

        /// <summary>
        /// 退订不等待用户回调，避免回调内关闭实例形成死锁。原处理器退出后仅释放本次租约，
        /// 不允许迟到的确认。若已关闭或执行失败，Redis 自行到期后可接管。
        /// </summary>
        private static async Task ReleaseAfterCallbackAsync(Task callback, StreamSession session, StreamReceipt receipt,
            long deadline = 0)
        {
            try
            {
                // 保护到期后不能让一直未返回的业务任务持有旧会话、连接与消息原文。
                if (!callback.IsCompleted)
                {
                    long until = deadline + session.ExitMs + Math.Min(1000, session.LeaseMs / 10);
                    while (!callback.IsCompleted)
                    {
                        long remaining = until - Environment.TickCount64;
                        if (remaining <= 0)
                        {
                            _ = callback.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                            return;
                        }
                        try
                        {
                            await callback.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, int.MaxValue))).ConfigureAwait(false);
                        }
                        catch (TimeoutException) when (!callback.IsCompleted) { }
                    }
                }
                await callback.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 已退订的业务异常只能观察，不能确认。
            }
            try
            {
                if (session.Db.Multiplexer.IsConnected)
                    await ConfirmCommandAsync(session, receipt, "retry").ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 关闭或断线期间无法及时释放，保留待确认记录和有限期租约。
            }
        }

        /// <summary>
        /// 仅在已撤销的回调尚未返回时登记本机标记，不给正常收发引入文件或内核对象操作。
        /// 标记跟随回调而非订阅存活。断线恢复后也可向 Redis 报告尚在退出，禁止恢复确认资格。
        /// 观察任务与原订阅解耦，退订不等待用户代码；Redis 原有绝对过期时间始终是接管上限。
        /// </summary>
        private static async Task GuardCallbackAsync(Task callback, StreamSession session, StreamReceipt receipt,
            long deadline, CancellationToken token)
        {
            Mutex? marker = null;
            try
            {
                try
                {
                    marker = new Mutex(false, CallbackPrefix + receipt.Owner[^32..]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
                {
                    // 平台不支持或无法访问命名对象时仍可使用 Redis 退出标记。
                }

                long until = deadline + session.ExitMs + Math.Min(1000, session.LeaseMs / 10);
                bool report = session.GuardMs > 0;
                while (!callback.IsCompleted)
                {
                    long remaining = until - Environment.TickCount64;
                    if (remaining <= 0)
                        return;
                    int delay = 250;
                    if (report)
                    {
                        try
                        {
                            if (session.Db.Multiplexer.IsConnected)
                            {
                                var result = await ConfirmCommandAsync(session, receipt, "retire").ConfigureAwait(false);
                                report = (long)result == 1;
                                delay = 1000;
                            }
                        }
                        catch (Exception ex)
                        {
                            // 上报失败不应撤销本机保护。仅在暂态错误后重试。
                            report = IsTransient(ex);
                        }
                        if (token.IsCancellationRequested)
                            report = false;
                    }
                    try
                    {
                        await callback.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, report ? delay : int.MaxValue)))
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException) when (!callback.IsCompleted) { }
                }
            }
            catch (Exception)
            {
                // 消费循环或退订收尾负责观察原回调。观察任务没有确认和释放租约的权限。
            }
            finally
            {
                marker?.Dispose();
            }
        }

        /// <summary>
        /// 临时断线不等于处理权丢失。期限内复用原令牌续租，已完成回调交给提交脚本最终核实。
        /// 一旦确认失权或本地保护期耗尽，先撤销登记资格，再等待原回调，禁止同一订阅重叠执行。
        /// </summary>
        private async Task<bool> InvokeStreamHandlerAsync(StreamSession session, EventDataResult data,
            StreamReceipt receipt, long initialDeadline, CancellationToken token)
        {
            Task callback = Task.Run(() => deliveries.TryGetValue(data, out var active) && Environment.TickCount64 < active.Deadline
                ? OnDataEventHandlerAsync(this, data) : Task.CompletedTask, token);
            long deadline = initialDeadline;
            int interval = session.IdleMs / 3;
            int delay = interval;
            bool accepted = false;
            bool guarded = false;
            // 取消、续租错误和业务异常可能先后触发，单个令牌只创建一个退出观察任务。
            void Retire()
            {
                RevokeDelivery(data);
                if (!guarded && !callback.IsCompleted && session.ExitMs > 0)
                {
                    guarded = true;
                    _ = GuardCallbackAsync(callback, session, receipt, deadline, token);
                }
            }

            try
            {
                while (!callback.IsCompleted)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        break;
                    try
                    {
                        await callback.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(delay, remaining)), token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // 业务代码也可能抛出 TimeoutException，由下方 await 观察真实结果。
                        if (callback.IsCompleted)
                            break;
                        long started = Environment.TickCount64;
                        if (started >= deadline)
                            break;
                        delay = 200;
                        if (!session.Db.Multiplexer.IsConnected)
                            continue;
                        try
                        {
                            // 半开连接上 SDK 的命令超时可能长于租约。不能等到命令超时才撤销本地处理权。
                            var renewal = ConfirmCommandAsync(session, receipt, "renew");
                            RedisResult renewed;
                            try
                            {
                                renewed = await renewal.WaitAsync(TimeSpan.FromMilliseconds(deadline - started), token)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                                // WaitAsync 只中止等待，底层请求仍可能迟到。仅观察结果，不据此恢复已过期的回调。
                                _ = renewal.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                    TaskScheduler.Default);
                                throw;
                            }
                            if ((long)renewed != 1 || Environment.TickCount64 >= deadline)
                            {
                                Retire();
                                break;
                            }
                            deadline = GetDeliveryDeadline(session, started);
                            UpdateDeliveryDeadline(data, deadline);
                            delay = interval;
                        }
                        catch (Exception ex) when (IsTransient(ex) && !token.IsCancellationRequested)
                        {
                            // 请求可能已执行，不能据此放弃业务确认，也不能在没有回执时推迟本地期限。
                        }
                    }
                }
                if (!callback.IsCompleted)
                {
                    Retire();
                    await callback.WaitAsync(token).ConfigureAwait(false);
                    return false;
                }
                await callback.ConfigureAwait(false);
                // 回调可能在超时和检查 IsCompleted 之间结束。提前登记的确认不能跨越本地处理期限。
                accepted = !token.IsCancellationRequested && data.Status &&
                    deliveries.TryGetValue(data, out var delivery) && delivery.Accepted &&
                    Environment.TickCount64 < delivery.Deadline;
                return accepted;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Retire();
                await ReportStreamErrorAsync(ex, token).ConfigureAwait(false);
                // 非暂态续租错误同样不允许丢下仍在执行的回调。
                try
                {
                    await callback.WaitAsync(token).ConfigureAwait(false);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // 当前消息已明确失败，观察业务异常，其他消息仍应继续。
                }
                return false;
            }
            finally
            {
                if (!accepted && token.IsCancellationRequested)
                {
                    Retire();
                    if (callback.IsCompleted)
                        await ReleaseAfterCallbackAsync(callback, session, receipt).ConfigureAwait(false);
                    else
                        _ = ReleaseAfterCallbackAsync(callback, session, receipt, deadline);
                }
            }
        }

        /// <summary>
        /// 已完成的回调只重试原令牌的提交，不重新执行业务。失权回调退出时若仍断线，在宽限期内
        /// 尝试于重连后提前释放，避免无谓等待。释放失败仍由 Redis 到期回收，不阻塞后续消费。
        /// </summary>
        private static async Task FinishDeliveryAsync(StreamSession session, StreamReceipt receipt,
            bool accepted, CancellationToken token)
        {
            long releaseUntil = Environment.TickCount64 + session.ExitMs;
            do
            {
                try
                {
                    if (!accepted && !session.Db.Multiplexer.IsConnected)
                    {
                        if (Environment.TickCount64 >= releaseUntil)
                            return;
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }
                    var confirmed = await ConfirmCommandAsync(session, receipt, accepted ? "ack" : "retry").ConfigureAwait(false);
                    if (accepted && (long)confirmed != 1)
                        throw new InvalidOperationException("消息处理权已过期");
                    return;
                }
                catch (Exception ex) when (IsTransient(ex))
                {
                    if (!accepted && Environment.TickCount64 >= releaseUntil)
                        return;
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
            } while (!token.IsCancellationRequested);
        }

        /// <summary>错误通过 IMq 信息事件传递，不记录载荷、连接字符串或待发文件内容。</summary>
        private async Task ReportStreamErrorAsync(Exception exception, CancellationToken token)
        {
            try
            {
                await Task.Run(() => OnInfoEventHandlerAsync(this, new EventInfoResult(false, DescribeFailure(exception))), token)
                    .WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 外部通知失败不能停止补发或消费循环。
            }
        }

        /// <summary>停止本实例消费与补发任务，保留服务器未确认列表和本机待发文件。</summary>
        private async Task StopStreamsAsync(StreamSession session)
        {
            session.Stop.Cancel();
            try
            {
                await Task.WhenAll(readers.Values.Select(x => x.Worker).Append(replay)).ConfigureAwait(false);
            }
            finally
            {
                foreach (var reader in readers.Values)
                    reader.Stop.Dispose();
                readers.Clear();
                hasStreamReaders = false;
                replay = Task.CompletedTask;
                session.Stop.Dispose();
            }
        }

        /// <summary>复用 SNET 三种消息响应格式，二进制载荷不经过字符编码转换。</summary>
        private static object Decode(ResponseType response, string topic, RedisValue value) => response switch
        {
            ResponseType.Bytes => (byte[]?)value ?? Array.Empty<byte>(),
            ResponseType.Content => value.ToString(),
            ResponseType.ContentWithTopic => new ResponseModel(topic, value.ToString()),
            _ => throw new InvalidOperationException("不支持的响应类型")
        };

        #endregion Redis Streams 可靠传输

        #region IMq 消息传输

        /// <inheritdoc/>
        /// <remarks>文本默认按 UTF-8 编码。编码失败或取消时仍返回统一操作结果。</remarks>
        public override Task<OperateResult> ProduceAsync(string topic, string content, Encoding? encoding = null, CancellationToken token = default)
        {
            byte[] payload;
            try
            {
                token.ThrowIfCancellationRequested();
                payload = (encoding ?? Encoding.UTF8).GetBytes(content);
            }
            catch (Exception ex)
            {
                BegOperate();
                return EndOperateAsync(false, DescribeFailure(ex), token: token);
            }
            return ProduceAsync(topic, payload, token);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Pub/Sub 返回 Redis 报告的订阅者数量（long）。Streams 返回消息 ID（Guid），成功表示
        /// Redis 已确认写入或本机已持久化待发记录。两种模式均不代表下游业务已经完成。
        /// </remarks>
        public override Task<OperateResult> ProduceAsync(string topic, byte[] content, CancellationToken token = default)
            => PublishCoreAsync(topic, content, null, token);

        /// <summary>以稳定业务消息 ID 可靠发布。调用方重试必须沿用原 ID 及相同消息内容。</summary>
        /// <param name="topic">逻辑主题。</param>
        /// <param name="messageId">非空业务标识，同一主题内在去重窗口内有效。</param>
        /// <param name="content">消息原始字节。</param>
        /// <param name="token">提交前可取消。提交结果不明确时保留原 ID 补发。</param>
        /// <returns>仅 Streams 模式可用，成功时 ResultData 为 messageId。</returns>
        public Task<OperateResult> ProduceStreamAsync(string topic, Guid messageId, byte[] content, CancellationToken token = default)
            => PublishCoreAsync(topic, content, messageId, token);

        /// <summary>按连接建立时的模式分发。只有 Streams 允许已建立的会话在临时离线时接受发布。</summary>
        private async Task<OperateResult> PublishCoreAsync(string topic, byte[] content, Guid? messageId,
            CancellationToken token, [System.Runtime.CompilerServices.CallerMemberName] string method = "")
        {
            await BegOperateAsync(token, method).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var client = conn;
                bool online = (await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message);
                using var operation = BeginOperation(requireConnected: false);
                if (client == null || operation.Database?.Multiplexer != client)
                    return await EndOperateAsync(false, message, token: token, methodName: method).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(topic) || content == null || messageId == Guid.Empty)
                    return await EndOperateAsync(false, "主题、消息或消息 ID 无效", token: token, methodName: method).ConfigureAwait(false);

                if (operation.Session is { } session)
                {
                    Guid id = messageId ?? Guid.NewGuid();
                    bool sent = await SendStreamAsync(session, new(topic, id, content), token).ConfigureAwait(false);
                    return await EndOperateAsync(true, sent ? "Redis 已确认" : "本机已持久化，等待补发", id,
                        token: token, methodName: method).ConfigureAwait(false);
                }
                if (!online || messageId.HasValue)
                    return await EndOperateAsync(false, online ? "当前未启用 Streams" : message, token: token, methodName: method).ConfigureAwait(false);

                long count = await client.GetSubscriber().PublishAsync(RedisChannel.Literal(topic), content).ConfigureAwait(false);
                return await EndOperateAsync(true, resultData: count, token: token, methodName: method).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, DescribeFailure(ex), token: token, methodName: method).ConfigureAwait(false);
            }
        }


        /// <inheritdoc/>
        /// <remarks>
        /// 每个频道独立排队，同一频道按接收顺序等待事件处理完成。重复订阅返回失败。
        /// 消费端应及时处理消息，避免积压。断线期间 Redis 不会补发消息。
        /// </remarks>
        public override async Task<OperateResult> ConsumeAsync(string topic, CancellationToken token = default)
        {
            await BegOperateAsync(token).ConfigureAwait(false);
            try
            {
                var client = conn;
                if (!(await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message) || client == null)
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(topic))
                    return await EndOperateAsync(false, "主题不能为空", token: token).ConfigureAwait(false);

                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (client != conn || disposed || !client.IsConnected)
                        return await EndOperateAsync(false, "连接已变化", token: token).ConfigureAwait(false);
                    if (streams is { } session)
                    {
                        if (readers.ContainsKey(topic))
                            return await EndOperateAsync(false, "此主题已订阅", token: token).ConfigureAwait(false);
                        await EnsureGroupAsync(session, GetStreamKey(topic)).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token);
                        readers.Add(topic, (stop, Task.Run(() => ReadStreamAsync(session, topic, stop.Token))));
                        hasStreamReaders = true;
                        return await EndOperateAsync(true, token: token).ConfigureAwait(false);
                    }
                    if (subscriptions.ContainsKey(topic))
                        return await EndOperateAsync(false, "此主题已订阅", token: token).ConfigureAwait(false);

                    var subscriber = client.GetSubscriber();
                    var channel = RedisChannel.Literal(topic);
                    // 原生回调仍在监听同一频道时，SDK 会复用订阅，不再发送 SUBSCRIBE。
                    // 在订阅连接上等待一次往返，先处理已在途的旧消息，避免交给新队列。
                    if (subscriber.SubscribedEndpoint(channel) != null)
                    {
                        await subscriber.PingAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                    }

                    // SDK 在收到 SUBSCRIBE 确认前就登记本地订阅。队列重载超时时拿不到队列句柄，
                    // 无法单独撤销它。先用可精确移除的临时处理器等待确认，再接入有序队列。
                    Action<RedisChannel, RedisValue> pending = static (_, _) => { };
                    try
                    {
                        await subscriber.SubscribeAsync(channel, pending).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        // 此时频道已订阅，添加队列只需本地登记，不再等待第二次网络确认。
                        var queue = subscriber.Subscribe(channel, CommandFlags.FireAndForget);
                        subscriptions[topic] = queue;
                        try
                        {
                            var response = responseType;
                        queue.OnMessage(item => DispatchAsync(topic, queue, item.Message, response));
                        }
                        catch
                        {
                            subscriptions.TryRemove(topic, out _);
                            queue.Unsubscribe(CommandFlags.FireAndForget);
                            throw;
                        }
                    }
                    finally
                    {
                        // 失败时也必须清除 SDK 本地登记，避免重连后恢复无人消费的频道。
                        // 始终指定处理器，保留同一频道上旧 Subscribe 接口注册的回调。
                        subscriber.Unsubscribe(channel, pending, CommandFlags.FireAndForget);
                    }
                }
                finally
                {
                    lifecycle.Release();
                }
                return await EndOperateAsync(true, token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, DescribeFailure(ex), token: token).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        /// <remarks>仅移除指定频道的 IMq 队列，不影响原 Subscribe 接口注册的回调。</remarks>
        public override async Task<OperateResult> UnConsumeAsync(string topic, CancellationToken token = default)
        {
            await BegOperateAsync(token).ConfigureAwait(false);
            try
            {
                var client = conn;
                bool online = (await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message);
                if (client == null)
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(topic))
                    return await EndOperateAsync(false, "主题不能为空", token: token).ConfigureAwait(false);

                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (client != conn || disposed)
                        return await EndOperateAsync(false, "连接已变化", token: token).ConfigureAwait(false);
                    if (streams.HasValue)
                    {
                        if (!readers.Remove(topic, out var reader))
                            return await EndOperateAsync(false, "此主题不存在", token: token).ConfigureAwait(false);
                        hasStreamReaders = readers.Count != 0;
                        using (reader.Stop)
                        {
                            reader.Stop.Cancel();
                            await reader.Worker.ConfigureAwait(false);
                        }
                        return await EndOperateAsync(true, token: token).ConfigureAwait(false);
                    }
                    if (!subscriptions.TryGetValue(topic, out var queue))
                        return await EndOperateAsync(false, "此主题不存在", token: token).ConfigureAwait(false);

                    if (!online || !client.IsConnected)
                    {
                        // 暂时离线时只移除此队列，避免 SDK 重连后恢复已取消的订阅，保留原生处理器。
                        queue.Unsubscribe(CommandFlags.FireAndForget);
                        subscriptions.TryRemove(topic, out _);
                        return await EndOperateAsync(true, token: token).ConfigureAwait(false);
                    }
                    try
                    {
                        await queue.UnsubscribeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // SDK 会先移除本地队列再等待服务端确认。确认超时后对同一队列补做本地清理，
                        // 清理成功才删除登记，允许重新订阅，同时向调用方报告原始失败。
                        queue.Unsubscribe(CommandFlags.FireAndForget);
                        subscriptions.TryRemove(topic, out _);
                        throw;
                    }
                    subscriptions.TryRemove(topic, out _);
                }
                finally
                {
                    lifecycle.Release();
                }
                return await EndOperateAsync(true, token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, DescribeFailure(ex), token: token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 在频道队列中顺序分发消息。已进入用户处理器的回调允许自行完成，退订后忽略排队消息。
        /// </summary>
        /// <param name="topic">原始频道名称。</param>
        /// <param name="queue">本次订阅对应的队列。</param>
        /// <param name="value">Redis 原始消息，不对二进制内容做文本转换。</param>
        /// <param name="response">订阅所属连接的响应类型。</param>
        private async Task DispatchAsync(string topic, ChannelMessageQueue queue, RedisValue value, ResponseType response)
        {
            if (disposed || closing || !subscriptions.TryGetValue(topic, out var active) || active != queue)
                return;

            try
            {
                object data = Decode(response, topic, value);
                await OnDataEventHandlerAsync(this, new EventDataResult(true, "收到 Redis 消息", data)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    await OnInfoEventHandlerAsync(this, new EventInfoResult(false, DescribeFailure(ex))).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 信息事件由外部注册，其异常不能中断后续消息处理。
                }
            }
        }

        /// <summary>仅输出错误类别，避免连接字符串、消息或服务器返回的敏感内容进入日志。</summary>
        /// <param name="exception">操作或事件处理异常。</param>
        /// <returns>可用于统一操作结果和信息事件的诊断文本。</returns>
        private static string DescribeFailure(Exception exception) => exception switch
        {
            OperationCanceledException => "操作已取消",
            InvalidDataException { Message: ConflictMessage or InvalidEntryMessage } => exception.Message,
            RedisConnectionException error => $"Redis 连接异常（{error.FailureType}）",
            TimeoutException => "Redis 操作超时",
            _ => $"Redis 操作异常（{exception.GetType().Name}）"
        };

        #endregion IMq 消息传输

        #region 发布订阅 操作
        /// <summary>
        /// 订阅
        /// </summary>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="handle">收到消息时调用的处理器。</param>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public void Subscribe(RedisChannel channel, Action<RedisChannel, RedisValue> handle)
        {
            using var operation = BeginOperation(requireConnected: false);
            operation.Subscriber.Subscribe(channel, handle);
        }

        /// <summary>
        /// 发布
        /// </summary>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="message">待发布的消息。</param>
        /// <returns>Redis 返回的订阅者数量。</returns>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public long Publish(RedisChannel channel, RedisValue message)
        {
            using var operation = BeginOperation(requireConnected: false);
            return operation.Subscriber.Publish(channel, message);
        }

        /// <summary>
        /// 发布（使用序列化）
        /// </summary>
        /// <typeparam name="T">序列化为 JSON 的消息类型。</typeparam>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="message">待发布的消息。</param>
        /// <returns>Redis 返回的订阅者数量。</returns>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public long Publish<T>(RedisChannel channel, T message)
        {
            using var operation = BeginOperation(requireConnected: false);
            return operation.Subscriber.Publish(channel, message?.ToJson());
        }

        /// <summary>
        /// 订阅
        /// </summary>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="handle">收到消息时调用的处理器。</param>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public async Task SubscribeAsync(RedisChannel channel, Action<RedisChannel, RedisValue> handle)
        {
            using var operation = BeginOperation(requireConnected: false);
            await operation.Subscriber.SubscribeAsync(channel, handle).ConfigureAwait(false);
        }

        /// <summary>
        /// 发布
        /// </summary>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="message">待发布的消息。</param>
        /// <returns>Redis 返回的订阅者数量。</returns>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public async Task<long> PublishAsync(RedisChannel channel, RedisValue message)
        {
            using var operation = BeginOperation(requireConnected: false);
            return await operation.Subscriber.PublishAsync(channel, message).ConfigureAwait(false);
        }

        /// <summary>
        /// 发布（使用序列化）
        /// </summary>
        /// <typeparam name="T">序列化为 JSON 的消息类型。</typeparam>
        /// <param name="channel">Redis 原生频道，不附加存储键前缀。</param>
        /// <param name="message">待发布的消息。</param>
        /// <returns>Redis 返回的订阅者数量。</returns>
        /// <exception cref="InvalidOperationException">实例尚未打开、正在关闭或已经释放。</exception>
        public async Task<long> PublishAsync<T>(RedisChannel channel, T message)
        {
            using var operation = BeginOperation(requireConnected: false);
            return await operation.Subscriber.PublishAsync(channel, message?.ToJson()).ConfigureAwait(false);
        }

        #endregion 发布订阅 操作

        /// <summary>
        /// 获取TAG 前缀
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>返回前缀 + 键</returns>
        private string GTAG(string key)
        {
            RequireKey(key);
            string tag = basics.TAG;
            return string.IsNullOrWhiteSpace(tag) ? key : $"{tag}{key}";
        }

        /// <summary>批量操作只读取一次 TAG，外部惰性序列在枚举中更改配置也不能切换到其他键空间。</summary>
        private RedisKey[] GetKeys(IEnumerable<string> keys)
        {
            string prefix = GTAG(string.Empty);
            return keys.Select(key => (RedisKey)(prefix + RequireKey(key))).ToArray();
        }

        /// <summary>构建一次 MSET 的参数，校验全部键值后再交给 Redis 执行。</summary>
        private KeyValuePair<RedisKey, RedisValue>[] GetPairs(IEnumerable<KeyValuePair<string, string>> pairs)
        {
            string prefix = GTAG(string.Empty);
            return pairs.Select(pair => new KeyValuePair<RedisKey, RedisValue>(
                prefix + RequireKey(pair.Key), RequireValue(pair.Value))).ToArray();
        }

        /// <summary>防止拼接前缀时将 null 静默转换为空键。</summary>
        private static string RequireKey(string key) => key ?? throw new ArgumentNullException(nameof(key));

        /// <summary>保留缺失字段的 null，区别于已存在的空字符串。</summary>
        /// <param name="list">数据列表</param>
        /// <returns>返回转为字符串后的数据列表</returns>
        private static IEnumerable<string?> ConvertStrings(IEnumerable<RedisValue> list)
        {
            ArgumentNullException.ThrowIfNull(list);
            return list.Select(static x => (string?)x);
        }

        /// <summary>分批删除普通缓存键，跳过所有主题的流、租约和去重记录。使用字节前缀兼容二进制确认键。</summary>
        private const string DeletePageScript = """
            redis.replicate_commands()
            local page = redis.call('SCAN', ARGV[1], 'MATCH', ARGV[2], 'COUNT', 256)
            local prefix = ARGV[3]
            for _, key in ipairs(page[2]) do
                if string.sub(key, 1, #prefix) ~= prefix then
                    redis.call('DEL', key)
                end
            end
            return page[1]
            """;
    }
}
