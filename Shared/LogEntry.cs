namespace MultiSerialTool.Shared;

/// <summary>
/// 一条收发日志：所有协议通用。
/// </summary>
public class LogEntry
{
    /// <summary>时间戳</summary>
    public DateTime Time { get; set; }

    /// <summary>方向：true=发送(TX)，false=接收(RX)</summary>
    public bool IsTx { get; set; }

    /// <summary>日志文本内容（ASCII 视图）</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// 十六进制视图（RX 原始字节 / TX 写出字节均填充，如 "00 11 22"），
    /// 无原始字节时为 null。
    /// </summary>
    public string? HexText { get; set; }

    /// <summary>原始字节（HEX 视图与通篇切换依据），无原始字节时为 null</summary>
    public byte[]? Bytes { get; set; }

    /// <summary>
    /// 是否由记录文件回放导入。导入数据固定显示解码后的文本，
    /// 不随全局 HEX 开关切换；实时收发仍按 HEX 开关显示。
    /// </summary>
    public bool IsReplay { get; set; }

    /// <summary>按全局 HEX 开关取显示内容；回放导入的数据固定返回文本。</summary>
    public string DisplayContent(bool hex)
        => hex && !IsReplay && HexText is not null ? HexText : Text;

    /// <summary>
    /// 显示用前缀，TX 显示“TX”，RX 显示“RX”。
    /// </summary>
    public string Prefix => IsTx ? "TX" : "RX";
}
