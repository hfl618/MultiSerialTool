using System.Text.RegularExpressions;

namespace MultiSerialTool.Services.Production;

/// <summary>
/// CSV 单元格格式化工具：统一 RFC 4180 转义，并把超过 8 位的纯数字
/// 写成 Excel 文本公式 ="123..."，避免 Excel 打开时被转成科学计数法。
/// </summary>
public static class CsvCell
{
    /// <summary>超过 8 位的纯数字（9 位及以上）</summary>
    private static readonly Regex LongDigits = new(@"^\d{9,}$", RegexOptions.Compiled);

    /// <summary>转义为 CSV 单元格文本</summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        // Excel 文本公式：字段内容 ="123..."，CSV 内需再包一层引号并双写内部引号
        if (LongDigits.IsMatch(value))
            return "\"=\"\"" + value + "\"\"\"";

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";

        return value;
    }

    /// <summary>读取单元格时还原 ="123..." 为原始数字文本</summary>
    public static string NormalizeTextCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value.Length >= 4
            && value.StartsWith("=\"", StringComparison.Ordinal)
            && value.EndsWith("\"", StringComparison.Ordinal))
        {
            return value[2..^1];
        }

        return value;
    }
}
