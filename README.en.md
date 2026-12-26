<h1 align="center">Redis</h1>

<p align="center">
  <img width="120" height="120" src="https://api.snet.cn/pic/nuget.png" alt="Snet Logo"/>
</p>

<p align="center">
  <b>Redis client for C#</b>
</p>

<p align="center">

  <img src="https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-purple.svg"/>
  <img src="https://img.shields.io/badge/license-MIT-green"/>
  <img src="https://img.shields.io/github/stars/shunnet/Redis?style=social"/>

</p>

<p align="center">
  Caching · Pub/Sub · Redis Streams
</p>

<p align="center">
  <a href="https://snet.cn"><b>🌐 Website</b></a> ·
  <a href="https://github.com/shunnet/Redis"><b>📦 GitHub</b></a>
</p>

[简体中文](README.md) · English

## Getting started

Snet.Redis wraps StackExchange.Redis for .NET 10 and 11. Use `RedisOperate` for strings, hashes, lists, sorted sets, key management and SNET IMq messaging. Each example is a separate console program with implicit usings enabled. Use a dedicated development database. For the features described here, use a build that includes these changes.

```sh
dotnet add package Snet.Redis
```

### Cache

This example stores a string for 60 seconds. `TAG` prefixes ordinary cache keys and `Expiry` is in milliseconds.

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

- Single string writes use `Expiry`. Batch `StringSet` uses MSET without a TTL. Batch writes and deletes capture `TAG` before enumeration. String and hash setters and generic list pushes reject null references. Use explicit deletion methods to remove values. Multi-field `HashGet` returns null for missing fields and preserves stored empty strings.
- Synchronous `KeyDelete("prefix:*")` scans and deletes cache keys in pages, skipping internal keys starting with `Snet:Streams:{`. Each page runs independently. There is no snapshot across pages. Use wildcard deletion only in a dedicated database. An empty `TAG` can match all ordinary keys. Async single-key deletes and explicit key lists still use literal keys. Leave internal Streams keys untouched.
- `Snet.Redis.Samples` defaults to localhost on port 6379. Set `SNET_REDIS_CONNECTION` to select a test server. The sample checks each XML round trip and cleans up only its own temporary key.

## Choosing a transport

| IMq mode | Delivery | Publish result |
|---|---|---|
| `PubSub` (default) | Live broadcast. Offline subscribers miss messages. | Number of subscribers reported by Redis |
| `Streams` (Redis 6.2+) | Messages stay in a stream. Consumers in a group share the work. Each group has its own position. | Message ID after Redis accepts the write or the local outbox stores it |

Set `TransportMode` before opening the instance. Use `ProduceAsync`, `ConsumeAsync` and `UnConsumeAsync` through IMq. Native `Publish` and `Subscribe` always use Pub/Sub. A successful publish does not confirm downstream processing.

The connection captures transport settings when opening. Close and reopen to change the database, response type or transport settings. During temporary disconnections `UnConsumeAsync` can cancel an existing subscription.

### Publish and consume on the same instance

Run against a local Redis server and press Ctrl+C to exit. The example prints one UTF-8 message and acknowledges it. In production, persist the ID with the business operation, commit, then call `Acknowledge` before returning. Acknowledge an already committed ID without repeating the operation.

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

### Delivery and recovery

- Use a stable, unique `SN` per worker. A new group starts at the oldest retained entry. `Acknowledge` records intent. The plugin sends XACK after successful handling. Unacknowledged, failed or malformed entries remain pending while valid entries in the batch can proceed. A malformed entry blocks trimming beyond it. Monitor `XPENDING` and check the producer.
- Acknowledge only after the business operation succeeds. SNET catches `OperationCanceledException` in async event handlers. Explicitly set `e.Status = false` on cancellation or timeout, especially when handlers share the same event. The old event cannot register an acknowledgement once the plugin detects loss of ownership or reaches its local deadline.
- Delivery is at least once. Retry `ProduceStreamAsync` with the same topic, nonempty ID and identical bytes. A conflicting payload is rejected within the deduplication window. A crash after a business commit, an expired lease or a server clock jump can cause redelivery. Keep business operations idempotent.
- An established session can persist pending writes while disconnected. Reopen with the same outbox path, endpoints, database and SN to replay them. A full or unwritable outbox can reject a publish. Protect the directory and monitor free space. Configure Redis persistence and capacity for your durability requirements. Avoid key eviction.
- Each session writes at most two outbox files at a time. Other offline publishes reserve outbox capacity and wait asynchronously, reducing contention with lease renewal and acknowledgement. Slow storage can increase publish latency. Await pending publishes and check their results before closing the instance.
- An offline success confirms local persistence only. If Redis detects different content for the same ID during replay, the original record is saved as a `.conflict` file and automatic retries stop. Monitor information events and review these files. If the rename fails, retries stop for this session. Inspect the remaining `.pending` file before reopening to prevent replay after the deduplication window expires.
- `ResponseType` defaults to UTF-8 `Content`. Use `Bytes` for binary data or `ContentWithTopic` for text with its topic. Stream keys are independent of the ordinary cache prefix.

### Long callbacks and takeover

A consumer must acquire ownership in Redis before starting a callback. Moving a pending entry to another consumer does not transfer the right to process it. Each successful acquisition or renewal starts the following periods.

1. The **processing lease** lasts for the larger of `StreamClaimIdleMs` and `StreamLeaseProtectionMs`, 60 seconds by default. The plugin retries renewal during a brief outage. If renewal remains unavailable, the local monotonic clock reserves 10% of the lease (up to one second) to signal cancellation. The callback must finish successfully before the local deadline. Redis scripts independently check the original token, time remaining, pending status, business ID and original payload. They reject acknowledgement and renewal after the processing lease expires.
2. The **takeover grace period** defaults to 15 seconds. The plugin tries to release protection when the previous callback exits. With a shared outbox root, a contender can skip the rest of grace after lease expiry if it opens the original session’s `owner.lock` exclusively, verifies the random session identifier and finds no active callback. Normal shutdown clears that identifier. Different directories, an identifier mismatch or inability to verify the file preserve the grace period.
3. **Additional callback protection** is limited by `StreamCallbackGuardMs`, 30 seconds by default. When a revoked callback keeps running, the plugin marks its presence with a local named object and periodically reports its status while Redis is reachable. A contender waits longer only if it sees that marker, receives a report from the last three seconds or encounters restricted access to the marker. Reports cannot restore acknowledgement rights or extend the original expiry. Set this option to zero to disable the extra wait.

For example, with a 1200 ms idle threshold, a 30-second processing lease, 15 seconds of grace and 30 seconds of additional protection, a local handler that finishes at 54 seconds can hand off on exit. After a crash with a verifiable lock file, another instance can compete at about 30 seconds. Without local evidence or a status report, it can compete at about 45 seconds. A continuously visible callback is protected for at most 75 seconds. These times run from the last successful acquisition or renewal. Scanning, network conditions and backlog affect actual delivery.

`XAUTOCLAIM` resets idle time. Each subscription schedules rechecks for up to 256 blocked entries, keeping their entry IDs, business IDs, payload digests and recheck times. It reads and validates each entry again to avoid waiting another full idle interval. The normal group scan still recovers entries outside this queue. Upgrade and configure group members consistently. Older versions can wait for the entire ownership key to expire.

**Cancellation cannot stop uncooperative code.** A different host or OS session, a complete network partition or a paused process may hide a running callback. Overlap remains possible when observable protection expires. Pass `GetStreamLeaseToken(e)` to long operations and check cancellation before commit. Deduplicate by message ID in the same transaction as the business change and acknowledge only after commit.

### Streams configuration

| Property | Default | Meaning |
|---|---|---|
| `StreamGroup` | `snet` | Consumer group |
| `StreamClaimIdleMs` | 60000 | Idle threshold for reclaiming pending messages, at least 1000 ms. Normal renewal interval is one third of this value. |
| `StreamLeaseProtectionMs` | 30000 | Minimum lease duration in milliseconds from initial acquisition and each renewal. Set at least 1000 ms and allow for outages and reconnection. |
| `StreamTakeoverGraceMs` | 15000 | Nonnegative milliseconds to allow the previous handler to exit after lease expiry. Zero disables the extra wait. Grace never extends acknowledgement rights. |
| `StreamCallbackGuardMs` | 30000 | Maximum extra wait in milliseconds for a revoked callback that is still running. Use a nonnegative integer. Zero disables it. |
| `StreamDedupSeconds` | 86400 | Positive deduplication window. Cover the longest expected retry and replay interval. |
| `StreamMaxLength` | 0 | Retained entries per topic. Zero disables this limit. |
| `StreamRetentionSeconds` | 0 | Retention age in seconds. Zero disables this limit. |
| `StreamCleanupIntervalSeconds` | 60 | Positive cleanup interval while consuming |
| `StreamOutboxDirectory` | empty | Defaults to the local application data directory under `Snet.Redis/Outbox` |
| `StreamOutboxCapacity` | 10000 | Maximum local pending records per instance, at least 1 |

When either enabled retention limit is exceeded, cleanup removes only a contiguous prefix delivered to all existing groups with no pending entries. A slow or abandoned group can keep the stream above the target. Monitor backlog and pending counts. Deduplication expiry is independent of stream retention.

### Concurrency and performance

An instance with active Stream subscriptions sends the first message immediately. The window closes at 16 requests or when the first reply arrives. Up to 15 waiting messages for one topic share a Lua invocation if their combined payload fits in 64 KiB. Each ID is checked separately. Mixed topics and larger batches use individual commands. Messages over 64 KiB, outbox replay and publisher-only instances bypass the window. No batching timer is used.

Deduplication uses up to 256 hash shards per topic and compares complete IDs and payload digests. Measure publish latency and time to drain acknowledgements separately. Smaller bursts can wait for the first reply. The batch size does not limit total outstanding calls.

Batched writes reuse the full ID text at the end of the legacy deduplication key. The 16-byte binary ID and 32-byte SHA-256 digest travel in one Lua argument, separate from the payload. Stream entries, shard routing and stored deduplication records keep their existing formats. No migration or configuration change is required.

During acquisition, renewal and acknowledgement the script looks up the stream entry and compares the original business ID and payload. This prevents stale acknowledgements if a recreated stream reuses an entry ID. Verification transfers additional payload bytes. Measure bandwidth and latency with large messages.

Each subscription processes a read batch serially. After the handler accepts a message, one script can commit its acknowledgement and acquire the next message. The next handler runs only after the previous acknowledgement succeeds. The last acknowledgement is sent separately. If a disconnect obscures the result, the plugin checks the previous acknowledgement using the original lease token and completion record. The group can reclaim unfinished messages.

#### Comparing performance

- Keep payload size, topic, deduplication window and Redis persistence settings fixed. Test 32 and 128 concurrent publishers separately. Record per-call publish P95, messages published per second, group lag and pending entries.
- Measure end-to-end throughput from the first publish until all messages have been handled and the pending count reaches zero. Count offline outbox writes separately from delivered messages.
- Alternate versions and separate isolated runs from shared-host workloads. If increasing publish concurrency causes sustained backlog, check handler duration, Redis execution time and disk sync latency.

[Project website](https://snet.cn) · [StackExchange.Redis](https://stackexchange.github.io/StackExchange.Redis/) · [MIT license](LICENSE)
