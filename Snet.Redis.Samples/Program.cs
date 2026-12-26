using Snet.Redis;
using Snet.Utility;
using System.Xml.Serialization;

// 按运行实例隔离键空间，保留同一数据库中已有的示例和业务数据。
await using var redisOperate = new RedisOperate(new RedisData.Basics
{
    ConnectStr = Environment.GetEnvironmentVariable("SNET_REDIS_CONNECTION") ?? "127.0.0.1:6379",
    DataBaseID = 0,
    Expiry = 60_000,
    TAG = $"Samples:{Guid.NewGuid():N}:"
});

Console.WriteLine(redisOperate.Title());
var opened = await redisOperate.OnAsync();
if (!opened.Status)
{
    Console.Error.WriteLine("Redis 连接失败，请检查 SNET_REDIS_CONNECTION。");
    return 1;
}

// 只保留一个短时有效的示例键。即使读取或反序列化失败，也尝试删除本次写入的数据。
const string key = "sample";
const int count = 10_000;
try
{
    for (int i = 0; i < count; i++)
    {
        var source = new SampleData();
        string xml = source.ToXml() ?? throw new InvalidDataException("XML 序列化失败。");
        if (!await redisOperate.StringSetAsync(key, xml))
            throw new IOException($"第 {i + 1} 次写入失败。");
        var result = (await redisOperate.StringGetAsync(key))?.ToXmlEntity<SampleData>();
        if (source != result)
            throw new InvalidDataException($"第 {i + 1} 次读取结果与原始数据不一致。");
    }
}
finally
{
    await redisOperate.KeyDeleteAsync(key);
}

var closed = await redisOperate.OffAsync();
if (!closed.Status)
{
    Console.Error.WriteLine("Redis 连接关闭失败。");
    return 1;
}
Console.WriteLine($"已完成 {count} 次 XML 读写校验。");
return 0;

/// <summary>保留原示例的 XML 根节点和字段名，使用值相等性校验完整的读写结果。</summary>
[XmlRoot("data")]
public sealed record SampleData
{
    /// <summary>测量值 a。</summary>
    public double a { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 b。</summary>
    public double b { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 c。</summary>
    public double c { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 d。</summary>
    public double d { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 e。</summary>
    public double e { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 f。</summary>
    public double f { get; set; } = Random.Shared.NextDouble();
    /// <summary>测量值 g。</summary>
    public double g { get; set; } = Random.Shared.NextDouble();
}
