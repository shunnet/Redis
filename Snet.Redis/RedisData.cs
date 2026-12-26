using Snet.Model.attribute;
using Snet.Model.data;
using Snet.Model.@enum;
using Snet.Utility;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Snet.Redis
{
    /// <summary>
    /// Redis 数据配置类，封装 Redis 连接参数（连接字符串、数据库 ID、Key 前缀、过期时间等）。
    /// </summary>
    public class RedisData
    {
        /// <summary>IMq 传输方式。原生 Publish 和 Subscribe 始终使用 Pub/Sub。</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public enum RedisTransportMode
        {
            /// <summary>实时广播，不保留离线消息。</summary>
            [Description("实时发布订阅")]
            PubSub,

            /// <summary>持久化消息、消费组显式确认和断线补发，要求 Redis 6.2 或更高版本。</summary>
            [Description("Streams 可靠传输")]
            Streams
        }


        /// <summary>
        /// 基础数据
        /// </summary>
        public class Basics
        {
            /// <summary>复制本次连接的参数。配置仅含值类型和不可变字符串，避免等待网络期间混用两份配置。</summary>
            internal Basics Snapshot() => (Basics)MemberwiseClone();

            /// <summary>实例唯一标识，与宿主配置文件名中的标识保持一致。</summary>
            [Category("基础数据")]
            [Description("唯一标识符")]
            public string SN { get; set; } = Guid.NewGuid().ToUpperNString();

            /// <summary>
            /// 标识 前缀
            /// </summary>
            [Category("基础数据")]
            [Description("标识，前缀")]
            public string TAG { get; set; } = "S:";
            /// <summary>
            /// StackExchange.Redis 连接字符串，支持 ACL、TLS 和超时配置。含凭据时应限制配置文件的访问权限。
            /// </summary>
            [Description("连接字符串")]
            [Display(true, true, true, ParamModel.dataCate.text)]
            public string ConnectStr { get; set; } = string.Empty;
            /// <summary>
            /// 数据库ID
            /// </summary>
            [Description("数据库ID")]
            public int DataBaseID { get; set; } = 0;
            /// <summary>
            /// 有效时间 ms
            /// </summary>
            [Description("有效时间(ms)")]
            public int Expiry { get; set; } = 86400000;

            /// <summary>消费事件的数据格式。文本按 UTF-8 解码，其他编码请选 Bytes 自行处理。</summary>
            [Description("响应类型")]
            [JsonConverter(typeof(JsonStringEnumConverter))]
            [Display(true, true, true, ParamModel.dataCate.select)]
            public ResponseType ResponseType { get; set; } = ResponseType.Content;

            /// <summary>默认保留原有实时模式。传输参数变更须关闭并重新打开实例。</summary>
            [Description("IMq 传输方式")]
            [Display(true, true, true, ParamModel.dataCate.select)]
            public RedisTransportMode TransportMode { get; set; } = RedisTransportMode.PubSub;

            /// <summary>同组实例分摊消息，不同组独立接收。首次建组从最早保留的消息开始。</summary>
            [Description("Streams 消费组")]
            [Display(true, true, true, ParamModel.dataCate.text)]
            public string StreamGroup { get; set; } = "snet";

            /// <summary>未确认消息允许接管前的空闲时间（毫秒），至少 1000。应大于正常批次处理时间。处理中的消息还受独立租约保护。</summary>
            [Description("待确认消息接管间隔（毫秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamClaimIdleMs { get; set; } = 60000;

            /// <summary>
            /// 首次领取及每次续租的最短保护时间（毫秒），至少 1000。实际租期取此值和接管空闲间隔中的较大值。
            /// 应覆盖预期的断网、重连和调度延迟。退出宽限期不延长业务确认或续租资格。
            /// </summary>
            [Description("Streams 处理租约最短保护时间（毫秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamLeaseProtectionMs { get; set; } = 30000;

            /// <summary>
            /// 处理租约过期后为旧回调退出预留的毫秒数，0 表示不额外等待。宽限期内拒绝确认、续租和新回调。
            /// 旧回调退出后可提前释放。进程崩溃或持续断线时，保护自动到期，仍需按业务 ID 幂等。
            /// </summary>
            [Description("Streams 接管宽限时间（毫秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamTakeoverGraceMs { get; set; } = 15000;

            /// <summary>
            /// 在退出宽限期后对仍在运行的旧回调额外保护的最长毫秒数，0 表示禁用额外保护。
            /// 同机命名对象或 Redis 退出标记可证明旧回调未结束。不会延长处理租期或允许迟到确认。
            /// </summary>
            [Description("Streams 旧回调额外保护上限（毫秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamCallbackGuardMs { get; set; } = 30000;

            /// <summary>按主题和消息 ID 去重的有效秒数。应覆盖最长离线和重试时间，不控制流数据保留周期。</summary>
            [Description("Streams 去重窗口（秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamDedupSeconds { get; set; } = 86400;

            /// <summary>每个主题的目标保留条数，0 表示不限。仅裁剪所有现存消费组均已确认的连续前缀，积压时可超限。</summary>
            [Description("Streams 保留条数（0 不限）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamMaxLength { get; set; }

            /// <summary>按 Redis 流 ID 计算的保留秒数，0 表示不限。超过时长或条数任一条件即尝试安全清理。</summary>
            [Description("Streams 保留时长（秒，0 不限）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamRetentionSeconds { get; set; }

            /// <summary>
            /// 已订阅主题的清理周期（秒），至少 1。两项保留限制均为 0 时不执行清理。
            /// 同一流的各实例应采用一致策略。需要完整历史的消费组必须在开启清理前创建。
            /// </summary>
            [Description("Streams 清理间隔（秒）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamCleanupIntervalSeconds { get; set; } = 60;

            /// <summary>
            /// 本机待发消息根目录，留空使用当前用户本地应用数据目录。文件含原始业务数据，请限制访问权限。
            /// 每个实例需固定且唯一的 SN，重启沿用同一 SN、端点和数据库以恢复补发。
            /// </summary>
            [Description("Streams 待发目录")]
            [Display(true, true, true, ParamModel.dataCate.text)]
            public string StreamOutboxDirectory { get; set; } = string.Empty;

            /// <summary>本机待发消息数量上限。容量不足时发布返回失败，不覆盖原消息。</summary>
            [Description("本机待发容量（条）")]
            [Display(true, true, true, ParamModel.dataCate.unmber)]
            public int StreamOutboxCapacity { get; set; } = 10000;

        }
    }
}
