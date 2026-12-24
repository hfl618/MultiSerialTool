using System.Text.Json.Serialization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 图表解析规则：把指定主题的消息载荷解析成一个图表页签及其字段数值。
/// 规则存在设备规则文件 MqttRules/*.json 的 charts 节，代码只提供通用解析，不含设备特例。
/// </summary>
public sealed class MqttChartRule
{
    /// <summary>图表页签名称（空则按顺序命名为 图表N）</summary>
    public string Chart { get; set; } = string.Empty;

    /// <summary>主题匹配：默认主题规则名（如 uplink）或完整主题（以 / 开头，支持通配）；空或 * 匹配全部</summary>
    public string Topic { get; set; } = "uplink";

    /// <summary>载荷格式：json / hex / text；空则自动判断（JSON 括号按 json，能按 HEX 解析按 hex，其余按 text）</summary>
    public string Payload { get; set; } = "auto";

    /// <summary>字段列表；每个字段一个数值系列</summary>
    public List<MqttChartFieldRule> Fields { get; set; } = new();

    /// <summary>
    /// 载荷过滤条件（可选）：全部满足才解析本图表，用于按命令字、长度、校验等区分同一主题下的多种报文。
    /// </summary>
    public List<MqttPayloadCondition> Filter { get; set; } = new();

    /// <summary>规则页列表展示的字段摘要</summary>
    [JsonIgnore]
    public string FieldsSummary => Fields is { Count: > 0 }
        ? string.Join(", ", Fields.Select(f => string.IsNullOrWhiteSpace(f.Label)
            ? f.Key : $"{f.Label}({f.Key})"))
        : string.Empty;

    /// <summary>规则页列表展示的过滤条件摘要</summary>
    [JsonIgnore]
    public string FilterSummary => Filter is { Count: > 0 }
        ? string.Join("; ", Filter.Select(c => c.Summary))
        : string.Empty;
}

/// <summary>
/// 载荷过滤条件：
/// 1) bytes：按偏移比对字节，Value 为 HEX（支持 ?? 通配，如 "18"、"18 ?? 32"）；
/// 2) sum8：累加校验，Offset/Length 为数据区，累加和取低 8 位与校验区字节比较；
/// 校验区在 CompareOffset 处，默认紧随数据区之后。
/// </summary>
public sealed class MqttPayloadCondition
{
    /// <summary>条件类型：bytes（字节比对）/ sum8（累加校验）</summary>
    public string Type { get; set; } = "bytes";

    /// <summary>数据区起始字节偏移</summary>
    public int Offset { get; set; }

    /// <summary>数据区字节长度</summary>
    public int Length { get; set; } = 1;

    /// <summary>bytes 的期望 HEX（可含 ?? 通配）；sum8 可填固定期望校验值（留空则比对载荷中的校验字节）</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>sum8 校验区起始偏移；空则取 Offset + Length</summary>
    public int? CompareOffset { get; set; }

    /// <summary>sum8 校验区长度（默认 1 字节）</summary>
    public int CompareLength { get; set; } = 1;

    /// <summary>界面与日志展示用的条件摘要</summary>
    [JsonIgnore]
    public string Summary
    {
        get
        {
            if (string.Equals(Type, "sum8", StringComparison.OrdinalIgnoreCase))
            {
                int compare = CompareOffset ?? (Offset + Length);
                string target = string.IsNullOrWhiteSpace(Value)
                    ? $"@{compare}" : $"={Value}";
                return $"sum8({Offset},{Length}){target}";
            }
            string expected = string.IsNullOrWhiteSpace(Value) ? "??" : Value.Trim();
            return $"{Offset}:{Length}={expected}";
        }
    }
}

/// <summary>图表中的一个字段：Key 作为系列标识，Label 作为图例名，Parse 描述取值方式。</summary>
public sealed class MqttChartFieldRule
{
    /// <summary>字段唯一 Key（建议用字母/数字/下划线）</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>图例显示名；空则用 Key</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>取值规则：直接解析或十六进制偏移解析</summary>
    public MqttFieldParseRule Parse { get; set; } = new();
}

/// <summary>
/// MQTT 字段取值规则，与串口 ParseRule 独立：
/// 1) 直接解析 mode=direct：JSON 按 Path 取值，文本按 Pattern 正则取捕获组；
/// 2) 十六进制偏移解析 mode=hexOffset：把载荷按 HEX 字节解析，按 Offset/Length/DataType 取值。
/// </summary>
public sealed class MqttFieldParseRule
{
    /// <summary>解析方式：direct（直接解析）/ hexOffset（十六进制偏移解析）</summary>
    public string Mode { get; set; } = "direct";

    // ===== 直接解析 =====

    /// <summary>直接解析来源：json（默认，按 Path 取 JSON 值）/ text（按 Pattern 正则取值）</summary>
    public string Format { get; set; } = "json";

    /// <summary>JSON 路径：data.voltage、items[0].v；空则用字段 Key</summary>
    public string? Path { get; set; }

    /// <summary>文本正则：取第一个捕获组（无组取整个匹配）</summary>
    public string? Pattern { get; set; }

    // ===== 十六进制偏移解析 =====

    /// <summary>起始字节偏移（从 0 起）</summary>
    public int? Offset { get; set; }

    /// <summary>字节长度</summary>
    public int? Length { get; set; }

    /// <summary>数据类型：u8/i8/u16/i16/u32/i32/u64/i64/float32/float64；空按长度推断</summary>
    public string? DataType { get; set; }

    /// <summary>字节序：big（默认）/ little</summary>
    public string Endian { get; set; } = "big";

    /// <summary>位掩码（十六进制，如 0x000F）</summary>
    public string? BitMask { get; set; }

    // ===== 通用 =====

    /// <summary>数值缩放系数（在取到的原始值上相乘）</summary>
    public double? Scale { get; set; }

    /// <summary>单位（仅展示用）</summary>
    public string? Unit { get; set; }
}
