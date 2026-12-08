namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 统一命令的待发送帧组装：HEX 帧替换校验占位符；
/// ASCII 帧按 Append 追加换行符，勾选多行时逐行追加后拼接。
/// </summary>
public static class CommandFrame
{
    /// <summary>组装一条命令实际写出的帧文本</summary>
    public static string Build(CommandRule cmd)
    {
        if (!string.Equals(cmd.Format, "ascii", StringComparison.OrdinalIgnoreCase))
            return Crc16.ReplacePlaceholder(FrameMatcher.NormalizeHex(cmd.TxFrame));

        // 后缀取值见 CommandRule.Append：none / crlf / lf / cr
        string ending = cmd.Append?.ToLowerInvariant() switch
        {
            "crlf" => "\r\n",
            "lf" => "\n",
            "cr" => "\r",
            _ => string.Empty
        };

        if (!cmd.MultiLine)
            return cmd.TxFrame + ending;

        var lines = cmd.TxFrame
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0);

        // 未选换行符时按 CRLF 分行，否则多行会粘成一行
        string separator = ending.Length == 0 ? "\r\n" : ending;
        return string.Concat(lines.Select(line => line + separator));
    }
}
