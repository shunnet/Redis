<h1 align="center">Redis</h1>

<p align="center">
  <img width="120" height="120" src="https://api.snet.cn/pic/nuget.png" alt="Snet Logo"/>
</p>

<p align="center">
  <b>C# Redis连接库</b>
</p>

<p align="center">

  <img src="https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-purple.svg"/>
  <img src="https://img.shields.io/badge/license-MIT-green"/>
  <img src="https://img.shields.io/github/stars/shunnet/Redis?style=social"/>

</p>

<p align="center">
  高性能 · 内存数据库 · 缓存 & 消息队列
</p>

<p align="center">
  <a href="https://snet.cn"><b>🌐 官方网站</b></a> ·
  <a href="https://github.com/shunnet/Redis"><b>📦 GitHub</b></a>
</p>

简体中文 · [English](README.en.md)

## 快速开始

Snet.Redis 基于 StackExchange.Redis，面向 .NET 10 和 11。`RedisOperate` 提供字符串、哈希、列表、有序集合、键管理和 SNET IMq 消息传输。以下示例为两个独立的控制台程序，启用隐式 using，建议在独立测试库运行。使用本文所述功能时，请选择包含对应改动的版本。

```sh
dotnet add package Snet.Redis
```

### 缓存读写

示例保存一个有效期为 60 秒的字符串。`TAG` 是普通缓存键前缀，`Expiry` 单位为毫秒。

```csharp
using Snet.Redis;

await using var cache = new RedisOperate(new RedisData.Basics
{
    ConnectStr = "127.0.0.1:6379",
    DataBaseID = 0,
    TAG = "demo:",
    Expiry = 60_000
});
var opened = await cache.OnAsync();
if (!opened.Status) throw new InvalidOperationException(opened.Message);
if (!cache.StringSet("device:7", "ready")) throw new IOException();
Console.WriteLine(cache.StringGet("device:7"));
```

缓存操作的边界如下。

- 单条字符串写入使用 `Expiry`，批量 `StringSet` 使用 MSET，不设置过期时间。批量写入和删除在枚举前固定 `TAG`。字符串、哈希写入和泛型列表入队拒绝 null 引用，清除数据请显式调用删除方法。多字段 `HashGet` 用 null 表示缺失字段，用空字符串表示已存的空值。
- 同步 `KeyDelete("prefix:*")` 分页扫描并删除普通缓存键，跳过 `Snet:Streams:{` 开头的内部键。每页独立执行，无法提供跨页快照。仅在独立实例或业务专用库中使用通配删除，空 `TAG` 会匹配整个数据库的普通键。异步单键删除和批量按键删除仍按字面值执行。不要直接改动 Streams 内部键。
- `Snet.Redis.Samples` 默认连接本机 6379，可用环境变量 `SNET_REDIS_CONNECTION` 指向测试库。示例逐次核对 XML，结束时仅清理本次运行的临时键。

## 选择传输模式

| IMq 模式 | 投递行为 | 发布成功时的返回值 |
|---|---|---|
| `PubSub`（默认） | 在线广播，离线期间的消息不补发 | Redis 返回的订阅者数量 |
| `Streams`（Redis 6.2 及以上） | 消息写入流，同组消费者分担任务，各组独立维护进度 | Redis 已接受写入或本机待发记录已落盘时返回消息 ID |

打开实例前设置 `TransportMode`。连接开始时复制传输参数，修改数据库、响应类型或传输配置后需关闭并重新打开实例。临时断线时仍可调用 `UnConsumeAsync` 取消当前会话的订阅。IMq 使用 `ProduceAsync`、`ConsumeAsync` 和 `UnConsumeAsync`。原生 `Publish`、`Subscribe` 始终使用 Pub/Sub。发布成功不代表下游已处理完成。

### 同一实例收发消息

连接本地 Redis，运行后按 Ctrl+C 退出。示例将 UTF-8 消息打印后确认。实际业务中，将消息 ID 与业务变更放在同一事务中持久化，提交成功后、回调返回前调用 `Acknowledge`。遇到已提交的 ID，直接确认，避免重复执行业务。

```csharp
using Snet.Redis;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
await using var mq = new RedisOperate(new RedisData.Basics
{
    ConnectStr = "127.0.0.1:6379",
    SN = "demo-worker-01",
    TransportMode = RedisData.RedisTransportMode.Streams,
    StreamGroup = "demo-monitor",
    StreamMaxLength = 100_000
});

mq.OnDataEventAsync += async (_, e) =>
{
    if (mq.GetStreamMessageId(e) is not Guid id) throw new InvalidDataException();
    var lease = mq.GetStreamLeaseToken(e);
    try
    {
        await Console.Out.WriteLineAsync($"{id} {e.ResultData}".AsMemory(), lease);
        if (!mq.Acknowledge(e)) e.Status = false;
    }
    catch (OperationCanceledException)
    {
        e.Status = false;
    }
};

var opened = await mq.OnAsync();
if (!opened.Status) throw new InvalidOperationException(opened.Message);
var subscription = await mq.ConsumeAsync("demo.telemetry");
if (!subscription.Status) throw new InvalidOperationException(subscription.Message);

Guid messageId = Guid.NewGuid();
var sent = await mq.ProduceStreamAsync("demo.telemetry", messageId, "online"u8.ToArray());
if (!sent.Status) throw new IOException(sent.Message);
try { await Task.Delay(Timeout.Infinite, stop.Token); }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
```

### 确认和断线恢复

- 每个工作实例设置稳定且唯一的 `SN`。新消费组从仍保留的最早条目开始。`Acknowledge` 登记确认意图，全部回调成功后才提交 XACK。未确认、处理失败或格式无效的条目保留在待确认列表中，同批正常条目可以继续处理。格式错误会阻止清理越过该条目，请监控 `XPENDING` 并排查写入端。
- 只在业务成功后登记确认。SNET 异步事件会捕获 `OperationCanceledException`，取消或超时时请显式设置 `e.Status = false`，尤其在多个处理器共用同一事件时。收到失权通知或超过本地保护期限后，旧事件不能再登记确认。
- Streams 提供至少一次投递。重试 `ProduceStreamAsync` 时沿用同一主题、非空 ID 和相同字节。去重窗口内同 ID 不同内容会被拒绝。业务提交后确认前崩溃、租约过期或服务器时钟前跳都可能引发重投，业务端需持久化幂等。
- 已建立的会话临时断线时可将消息写入本机待发目录。重启后使用相同目录、连接端点、数据库和 SN 才能恢复原记录。目录不可写或容量已满可能导致发布失败。限制目录访问权限并监控磁盘余量，根据可靠性要求配置 Redis 持久化、内存容量，并避免键被淘汰。
- 离线写入成功只代表文件已落盘。补发时若 Redis 判定相同 ID 的内容冲突，原记录会另存为 `.conflict`，不再自动重发。请监控信息事件并人工核对冲突文件。若磁盘异常导致隔离失败，当前会话停止重试该文件，重开前必须先核对残留的 `.pending`，防止去重窗口到期后误发。
- `ResponseType` 默认使用 UTF-8 文本 `Content`。二进制请选择 `Bytes`，需要主题及文本时选择 `ContentWithTopic`。流键与普通缓存前缀相互独立。

### 长回调与接管

首次领取就建立处理租约，每次成功续租后重新计时。租期取 `StreamClaimIdleMs` 和 `StreamLeaseProtectionMs` 的较大值，默认 60 秒。Redis 可以在租约有效时把待确认记录转给另一消费者，插件仍只允许持有有效租约的实例处理消息。临时断线时插件会在剩余期限内重试续租，回调已完成时用原令牌复核确认。旧令牌不能释放新租约。

长回调应将 `GetStreamLeaseToken(e)` 返回的令牌传给耗时操作，并在业务提交前检查取消。失权、退订或回调结束都会取消该令牌。持续无法续租时，插件按本地单调时钟预留租期的 10%（最多 1 秒）通知业务退出。取消是协作式的，无法中止忽略令牌的代码，也无法撤销已完成的外部操作。租约到期后其他实例可重新处理，必须按业务 ID 幂等。

例如，空闲接管间隔为 1200 毫秒、需要覆盖 35 秒断网时，可将 `StreamLeaseProtectionMs` 设为 60000，另留重连和调度余量。租期越长，进程崩溃后其他实例等待接管的时间也可能越长。主动退订时，插件会在回调退出后尝试释放租约。

### Streams 配置

| 属性 | 默认值 | 说明 |
|---|---|---|
| `StreamGroup` | `snet` | 消费组名称 |
| `StreamClaimIdleMs` | 60000 | 待确认消息的空闲接管间隔，至少 1000 毫秒。正常续租间隔为该值的三分之一。 |
| `StreamLeaseProtectionMs` | 30000 | 首次领取和续租的最短保护时间，至少 1000 毫秒。按预计最长断线和重连时间配置。 |
| `StreamDedupSeconds` | 86400 | 去重窗口，正整数秒。应覆盖最长重试和断线补发周期。 |
| `StreamMaxLength` | 0 | 每个主题的目标保留条数，0 表示不限条数 |
| `StreamRetentionSeconds` | 0 | 消息保留秒数，0 表示不限时长 |
| `StreamCleanupIntervalSeconds` | 60 | 消费期间的清理间隔，正整数秒 |
| `StreamOutboxDirectory` | 空字符串 | 默认使用本地应用数据目录下的 `Snet.Redis/Outbox` |
| `StreamOutboxCapacity` | 10000 | 每实例本机待发容量，至少 1 条 |

超过任一已启用的保留限制时，只能从流头连续清理所有现有消费组都已投递、且均无待确认记录的条目。积压或停止工作的消费组可能使流长度超过目标，应监控积压与待确认数量。去重记录独立过期。

### 并发与性能

同一实例存在活动 Streams 订阅时，首条消息立即发送。窗口满 16 个请求或首条回执到达时提交后续请求，不使用定时器。最多 15 条同主题待发消息在正文合计不超过 64 KiB 时共用一次 Lua 调用，每个 ID 独立核对。跨主题或超出批量限制的请求逐条执行。单条正文超过 64 KiB、纯发布实例和本机补发直接提交。

每个主题按需使用最多 256 个去重 Hash 分片，使用完整 ID 和正文摘要判断重试。建议分别测量发布延迟和全部消费确认耗时。小批并发时，后续请求可能等待首条回执。窗口大小不限制调用方总并发数。

批量发布复用旧去重键末尾的完整 ID 文本，将 16 字节原始 ID 与 32 字节 SHA-256 摘要作为一个参数传给 Lua，正文单独传输。已有流条目、分片路由和去重记录的格式不变，无需迁移数据或调整配置。

领取、续租和确认时，脚本按流条目 ID 核对原业务 ID 和正文，防止同名流重建并复用条目 ID 后误确认。核对需要额外传输正文，使用大消息时应实测网络带宽和延迟。

同一订阅在一个读取批次中串行处理消息。业务确认上一条后，插件可通过一次脚本调用提交该条确认并领取下一条，确认失败时不会继续执行下一条回调。批次末尾单独确认。断线导致结果不明时，插件使用原租约令牌和完成标记复核上一条；未完成的消息仍可由消费组接管。

#### 如何对比性能

- 使用相同的消息大小、主题、去重窗口和 Redis 持久化策略。分别测试 32 路与 128 路并发，记录每次发布的 P95、每秒发布条数、消费组积压和待确认条数。
- 从首条发布计时到所有消息处理完且待确认清零，计算端到端吞吐。另行记录离线期间写入本机的条数，避免将待发记录计作已送达。
- 交替运行版本，区分独立运行与共享主机上的并行负载。增加发布并发时，如果积压持续增长，应先检查处理器耗时、Redis 执行时间和磁盘同步延迟。

[官方网站](https://snet.cn) · [StackExchange.Redis](https://stackexchange.github.io/StackExchange.Redis/) · [MIT 许可证](LICENSE)
