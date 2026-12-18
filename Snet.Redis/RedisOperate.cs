using Snet.Core.@abstract;
using Snet.Model.data;
using Snet.Model.@enum;
using Snet.Model.@interface;
using Snet.Utility;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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
    /// - 支持 String、List、Hash、SortedSet、Key 五大数据类型<br/>
    /// - 支持发布/订阅消息模式<br/>
    /// - 实现 IMq，频道按原名精确匹配，不附加 TAG，不受数据库编号隔离<br/>
    /// - 支持同步/异步双模式操作<br/>
    /// - 支持 TAG 前缀自动拼接、模糊查询批量删除
    /// </summary>
    public class RedisOperate : MqAbstract<RedisOperate, Basics>, IMq, IObject
    {
        /// <inheritdoc/>
        protected override string CN => "Redis";

        /// <inheritdoc/>
        protected override string CD => "通过 Redis Pub/Sub 发布与订阅实时消息";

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
                    if (basics == null || string.IsNullOrWhiteSpace(basics.SN) ||
                        string.IsNullOrWhiteSpace(basics.ConnectStr) || !Enum.IsDefined(basics.ResponseType))
                        return await EndOperateAsync(false, "Redis 实例标识、连接字符串或响应类型无效", token: token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    // SDK 不支持连接取消，等连接返回后再检查，避免遗留无人持有的连接。
                    var client = await ConnectionMultiplexer.ConnectAsync(basics.ConnectStr).ConfigureAwait(false);
                    if (token.IsCancellationRequested || disposed || !client.IsConnected)
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return await EndOperateAsync(false, "连接未就绪或实例已释放", token: token).ConfigureAwait(false);
                    }
                    // 先取得数据库再对外发布连接，数据库编号无效时也必须释放客户端。
                    try
                    {
                        var selected = client.GetDatabase(basics.DataBaseID);
                        lock (operationLock)
                        {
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

                    Task pending;
                    lock (operationLock)
                    {
                        closing = true;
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
                            // 限制等待时间，避免用户提供的惰性枚举或序列化代码阻塞释放。
                            await pending.WaitAsync(TimeSpan.FromMilliseconds(client.TimeoutMilliseconds)).ConfigureAwait(false);
                        }
                        finally
                        {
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

        /// <summary>
        /// 建立物理连接时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConnectionRestored(object? sender, ConnectionFailedEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_ConnectionRestored)}: {e.ConnectionType}"));
        }

        /// <summary>
        /// 重新配置广播时（通常意味着主从同步更改）
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConfigurationChangedBroadcast(object? sender, EndPointEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_ConfigurationChangedBroadcast)}: {e.EndPoint}"));
        }

        /// <summary>
        /// 发生内部错误时（主要用于调试）
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_InternalError(object? sender, InternalErrorEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_InternalError)}: {e.Exception}"));
        }

        /// <summary>
        /// 更改集群时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_HashSlotMoved(object? sender, HashSlotMovedEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_HashSlotMoved)}: {nameof(e.OldEndPoint)}-{e.OldEndPoint} To {nameof(e.NewEndPoint)}-{e.NewEndPoint}"));
        }

        /// <summary>
        /// 配置更改时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConfigurationChanged(object? sender, EndPointEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_ConfigurationChanged)}: {e.EndPoint}"));
        }

        /// <summary>
        /// 发生错误时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ErrorMessage(object? sender, RedisErrorEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(true, $"{nameof(Conn_ErrorMessage)}: {e.Message}"));
        }

        /// <summary>
        /// 物理连接失败时
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Conn_ConnectionFailed(object? sender, ConnectionFailedEventArgs e)
        {
            OnInfoEventHandler(sender, new EventInfoResult(false, $"{nameof(Conn_ConnectionFailed)}: {e.FailureType}"));
        }



        #endregion 注册事件

        /// <summary>不存在的键、字段或空列表返回默认值。已存在但格式错误的数据仍报告反序列化错误。</summary>
        /// <typeparam name="T">目标数据类型。</typeparam>
        /// <param name="value">Redis 返回的原始值。</param>
        /// <returns>反序列化后的对象或默认值。</returns>
        private static T? DeserializeValue<T>(RedisValue value)
            => value.IsNull ? default : JsonSerializer.Deserialize<T>(value.ToString());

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

                return db.StringSet(GTAG(key), value, new TimeSpan(0, 0, 0, 0, basics.Expiry));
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
                return db.StringSet(keyValuePairs.Select(x => new KeyValuePair<RedisKey, RedisValue>(GTAG(x.Key), x.Value)).ToArray());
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
                return db.StringSet(GTAG(key), value?.ToJson(), new TimeSpan(0, 0, 0, 0, basics.Expiry));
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
                return await db.StringSetAsync(GTAG(key), value, new TimeSpan(0, 0, 0, 0, basics.Expiry)).ConfigureAwait(false);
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
                return await db.StringSetAsync(keyValuePairs.Select(x => new KeyValuePair<RedisKey, RedisValue>(GTAG(x.Key), x.Value)).ToArray()).ConfigureAwait(false);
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
                return await db.StringSetAsync(GTAG(key), value?.ToJson(), new TimeSpan(0, 0, 0, 0, basics.Expiry)).ConfigureAwait(false);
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
                return db.ListRightPush(GTAG(key), value?.ToJson());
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
                return db.ListLeftPush(GTAG(key), value?.ToJson());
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
                return await db.ListRightPushAsync(GTAG(key), value?.ToJson()).ConfigureAwait(false);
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
                return await db.ListLeftPushAsync(GTAG(key), value.ToJson()).ConfigureAwait(false);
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
                return db.HashSet(GTAG(key), hashField, value);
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
                db.HashSet(GTAG(key), hashFields.Select(x => new HashEntry(x.Key, x.Value)).ToArray());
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
                return db.HashSet(GTAG(key), hashField, value?.ToJson());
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
                return await db.HashSetAsync(GTAG(key), hashField, value).ConfigureAwait(false);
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
                await db.HashSetAsync(GTAG(key), hashFields.Select(x => new HashEntry(x.Key, x.Value)).ToArray()).ConfigureAwait(false);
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
                return await db.HashSetAsync(GTAG(key), hashField, value?.ToJson()).ConfigureAwait(false);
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
        /// <param name="key">键(带*号支持模糊查询批量删除)</param>
        /// <returns>返回结果（true：表示成功）</returns>
        public bool KeyDelete(string key)
        {
            using var operation = BeginOperation();
            if (operation.Database is not { } db)
                return false;

            if (!key.Contains('*'))
                return db.KeyDelete(GTAG(key));

            // 前缀始终按字面值匹配，查询得到的物理键不再重复拼接 TAG。
            string prefix = GTAG(string.Empty).Replace("\\", "\\\\").Replace("*", "\\*")
                .Replace("?", "\\?").Replace("[", "\\[");
            var matches = (RedisKey[]?)FuzzyQuery(db, prefix + key).GetAwaiter().GetResult();
            // 保持原有批量语义，匹配结果为空也表示操作执行成功。
            return matches != null && (matches.Length == 0 || db.KeyDelete(matches) >= 0);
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
                return db.KeyDelete(keys.Select(x => (RedisKey)GTAG(x)).ToArray());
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
                return await db.KeyDeleteAsync(keys.Select(x => (RedisKey)GTAG(x)).ToArray()).ConfigureAwait(false);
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
        /// 成功时 ResultData 为 Redis 返回的订阅者数量（long）。零表示当前没有订阅者。
        /// 发布不持久化，返回值不代表消费端已完成业务处理。
        /// </remarks>
        public override async Task<OperateResult> ProduceAsync(string topic, byte[] content, CancellationToken token = default)
        {
            await BegOperateAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var client = conn;
                if (!(await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message) || client == null)
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(topic) || content == null)
                    return await EndOperateAsync(false, "主题无效或消息为 null", token: token).ConfigureAwait(false);

                // 不使用 FireAndForget。命令发出后等待实际结果，避免取消引发重复投递。
                using var operation = BeginOperation();
                if (operation.Database?.Multiplexer != client)
                    return await EndOperateAsync(false, "连接已变化", token: token).ConfigureAwait(false);
                long count = await client.GetSubscriber().PublishAsync(RedisChannel.Literal(topic), content).ConfigureAwait(false);
                return await EndOperateAsync(true, resultData: count, token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, DescribeFailure(ex), token: token).ConfigureAwait(false);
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
                            queue.OnMessage(item => DispatchAsync(topic, queue, item.Message));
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
                if (!(await GetStatusAsync(token).ConfigureAwait(false)).GetDetails(out string? message) || client == null)
                    return await EndOperateAsync(false, message, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(topic))
                    return await EndOperateAsync(false, "主题不能为空", token: token).ConfigureAwait(false);

                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (client != conn || disposed || !client.IsConnected)
                        return await EndOperateAsync(false, "连接已变化", token: token).ConfigureAwait(false);
                    if (!subscriptions.TryGetValue(topic, out var queue))
                        return await EndOperateAsync(false, "此主题不存在", token: token).ConfigureAwait(false);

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
        private async Task DispatchAsync(string topic, ChannelMessageQueue queue, RedisValue value)
        {
            if (disposed || closing || !subscriptions.TryGetValue(topic, out var active) || active != queue)
                return;

            try
            {
                object data = basics.ResponseType switch
                {
                    ResponseType.Bytes => (byte[]?)value ?? Array.Empty<byte>(),
                    ResponseType.Content => value.ToString(),
                    ResponseType.ContentWithTopic => new ResponseModel(topic, value.ToString()),
                    _ => throw new InvalidOperationException("不支持的响应类型")
                };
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
            return string.IsNullOrWhiteSpace(basics.TAG) ? key : $"{basics.TAG}{key}";
        }

        /// <summary>
        /// 转换为字符串
        /// </summary>
        /// <typeparam name="T">数据类型</typeparam>
        /// <param name="list">数据列表</param>
        /// <returns>返回转为字符串后的数据列表</returns>
        private static IEnumerable<string?> ConvertStrings<T>(IEnumerable<T> list) where T : struct
        {
            if (list == null) throw new ArgumentNullException(nameof(list));
            return list.Select(x => x.ToString());
        }

        /// <summary>
        /// 模糊查询
        /// </summary>
        /// <param name="db">本次删除使用的同一个数据库快照。</param>
        /// <param name="key">键</param>
        private static Task<RedisResult> FuzzyQuery(IDatabase db, string key) => db.ScriptEvaluateAsync(LuaScript.Prepare(
                " local res = redis.call('KEYS', @keypattern) " +
                " return res "), new { @keypattern = key });


    }
}
