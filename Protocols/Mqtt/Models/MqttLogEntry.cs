using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 一条 MQTT 收发日志；同时带上设备 ID 与主题，供服务器/主题/设备三种范围过滤。
/// </summary>
public sealed class MqttLogEntry
{
    public DateTime Time { get; init; }

    /// <summary>true=发送(TX)，false=接收(RX)</summary>
    public bool IsTx { get; init; }

    /// <summary>归属设备 ID；无法识别时为空</summary>
    public string DeviceId { get; init; } = string.Empty;

    public string Topic { get; init; } = string.Empty;

    public string Payload { get; init; } = string.Empty;

    /// <summary>原始载荷字节；HEX 偏移解析优先用它，缺失时再从 Payload 文本推断</summary>
    public byte[] PayloadBytes { get; init; } = Array.Empty<byte>();

    public int QoS { get; init; }

    public bool Retain { get; init; }

    public string Prefix => IsTx ? "TX" : "RX";

    public string TimeText => Time.ToString("HH:mm:ss.fff");

    public string DeviceDisplay => string.IsNullOrWhiteSpace(DeviceId) ? Loc.T("未归属") : DeviceId;

    public string FlagText => Retain ? $"QoS {QoS} · R" : $"QoS {QoS}";

    private string? _hexText;

    /// <summary>原始载荷的 HEX 视图（如 "41 54"）；无原始字节时为 null</summary>
    public string? HexText
    {
        get
        {
            if (PayloadBytes.Length == 0)
                return null;

            return _hexText ??= BitConverter.ToString(PayloadBytes).Replace('-', ' ');
        }
    }

    /// <summary>按 HEX 显示开关取载荷内容，与日志列表和复制共用</summary>
    public string DisplayContent(bool hex)
        => hex && HexText is not null ? HexText : Payload;
}
