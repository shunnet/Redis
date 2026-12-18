using System.ComponentModel;
using Snet.Model.attribute;
using Snet.Model.data;
using Snet.Model.@enum;
using Snet.Utility;
using System.Text.Json.Serialization;

namespace Snet.Redis
{
    /// <summary>
    /// Redis 数据配置类，封装 Redis 连接参数（连接字符串、数据库 ID、Key 前缀、过期时间等）。
    /// </summary>
    public class RedisData
    {
        /// <summary>
        /// 基础数据
        /// </summary>
        public class Basics
        {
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
            public string ConnectStr { get; set; }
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
        }
    }
}
