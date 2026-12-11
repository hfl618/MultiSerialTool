namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 发送框追加的行尾序列：None 不追加，其余分别写入 LF(0A) / CR(0D) / CRLF(0D 0A)。
/// 只作用于手动发送框；规则命令的行尾由 CommandRule.Append 单独控制。
/// </summary>
public enum NewLineOption
{
    None,
    LF,
    CR,
    CRLF
}
