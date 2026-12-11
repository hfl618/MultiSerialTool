using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MultiSerialTool.Protocols.Serial;

/// <summary>回放文件中的一行：原始时间、方向与字节。</summary>
public sealed class ReplayEntry
{
    /// <summary>记录中的原始时间；无时间戳的文件为 null</summary>
    public DateTime? Time { get; init; }

    /// <summary>相对文件首行的时间偏移</summary>
    public TimeSpan Offset { get; init; }

    /// <summary>方向：true=发送(TX)，false=接收(RX)</summary>
    public bool IsTx { get; init; }

    /// <summary>原始字节</summary>
    public byte[] Bytes { get; init; } = Array.Empty<byte>();

    /// <summary>十六进制表示，如 "41 54 0D"</summary>
    public string HexText => BitConverter.ToString(Bytes).Replace('-', ' ');
}

/// <summary>解析后的回放文件。</summary>
public sealed class ReplayLog
{
    /// <summary>文件是否带时间戳；false 时各行按固定间隔排列</summary>
    public bool HasTimestamps { get; init; }

    /// <summary>可回放的记录（空行与无字节行已跳过）</summary>
    public IReadOnlyList<ReplayEntry> Entries { get; init; } = Array.Empty<ReplayEntry>();

    /// <summary>首行到最后一行的时长</summary>
    public TimeSpan Duration => Entries.Count == 0 ? TimeSpan.Zero : Entries[^1].Offset;
}

/// <summary>
/// 回放文件解析：读取实时写入产生的 CSV / TXT / HEX / JSON Lines 文件。
/// CSV 与 JSON 用 HEX 列还原原始字节与 TX/RX 方向；TXT 按文本重新 UTF-8 编码；
/// HEX 无方向与时间戳，全部按发送处理并按固定间隔排列。
/// </summary>
public static class ReplayLogReader
{
    /// <summary>无时间戳文件的回放间隔（毫秒）</summary>
    public const int FallbackIntervalMs = 200;

    private static readonly Regex TextLineRegex = new(
        @"^\[(?<time>[^\]]+)\]\s*(?<dir>TX|RX)?\s?(?<text>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>按扩展名解析文件；未知扩展名先嗅探首行内容。</summary>
    public static ReplayLog Read(string path)
    {
        string text = ReadAllTextShared(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".csv" => ReadCsv(text),
            ".jsonl" or ".json" => ReadJson(text),
            ".hex" => ReadHexLines(text),
            ".txt" => ReadTextLog(text),
            _ => ReadUnknown(text)
        };
    }

    /// <summary>
    /// 共享读取：记录文件可能正被其他程序追加写入，
    /// 按 FileShare.ReadWrite 打开，避免「文件正由另一进程使用」。
    /// </summary>
    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                          FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8,
                                            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>未知扩展名：按首行判断 JSON / CSV / TXT / HEX。</summary>
    private static ReplayLog ReadUnknown(string text)
    {
        string first = SplitLines(text)
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?
            .Trim().TrimStart('﻿') ?? string.Empty;

        if (first.StartsWith('{') || first.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(first);
                return ReadJson(text);
            }
            catch (JsonException)
            {
                // 形如 [2026-12-11 10:00:00.000] TX 文本：不是 JSON，继续按 TXT 解析
                return ReadTextLog(text);
            }
        }

        if (first.Contains(','))
        {
            string firstCell = first.Split(',')[0].Trim();
            bool csvLike = TryParseTime(firstCell, out _)
                           || first.Contains("时间")     // 导出表头
                           || first.Contains("方向")
                           || first.StartsWith("time", StringComparison.OrdinalIgnoreCase);
            if (csvLike)
                return ReadCsv(text);
        }

        return ReadHexLines(text);
    }

    /// <summary>CSV：时间,方向,HEX,ASCII（首行表头自动跳过）。</summary>
    private static ReplayLog ReadCsv(string text)
    {
        var raws = new List<RawEntry>();

        foreach (var row in ParseCsv(text))
        {
            if (row.Count == 0 || !TryParseTime(row[0], out var time))
                continue;

            bool isTx = true;
            int hexIndex;
            if (row.Count > 1 && TryParseDirection(row[1], out bool direction))
            {
                isTx = direction;
                hexIndex = 2;
            }
            else
            {
                // 没有方向列时把第二列当 HEX
                hexIndex = 1;
            }

            string? hex = row.Count > hexIndex ? row[hexIndex] : null;
            string ascii = row.Count > hexIndex + 1 ? row[hexIndex + 1] : string.Empty;
            byte[]? bytes = ToBytes(hex, ascii);
            if (bytes is null)
                continue;

            raws.Add(new RawEntry { Time = time, IsTx = isTx, Bytes = bytes });
        }

        return Build(raws);
    }

    /// <summary>
    /// TXT：每行 "[时间] 方向 文本"；文本若是空格分隔的两位十六进制，
    /// 按字节还原（日志里存 HEX 文本的格式），否则按 UTF-8 文本写入。
    /// 无时间戳的纯 HEX 行按接收数据导入，避免多行日志的续行丢失。
    /// </summary>
    private static ReplayLog ReadTextLog(string text)
    {
        var raws = new List<RawEntry>();

        foreach (string line in SplitLines(text))
        {
            var match = TextLineRegex.Match(line);
            if (!match.Success)
            {
                string bare = line.Trim();
                if (LooksLikeHexDump(bare) && TryParseHex(bare, out var bareBytes))
                {
                    raws.Add(new RawEntry { Time = null, IsTx = false, Bytes = bareBytes });
                }
                continue;
            }

            if (!TryParseTime(match.Groups["time"].Value, out var time))
                continue;

            bool isTx = !string.Equals(match.Groups["dir"].Value, "RX",
                                       StringComparison.OrdinalIgnoreCase);
            string body = match.Groups["text"].Value.Trim();
            if (body.Length == 0)
                continue;

            byte[] bytes = LooksLikeHexDump(body) && TryParseHex(body, out var hexBytes)
                ? hexBytes
                : Encoding.UTF8.GetBytes(body);

            raws.Add(new RawEntry
            {
                Time = time,
                IsTx = isTx,
                Bytes = bytes
            });
        }

        return Build(raws);
    }

    /// <summary>判断是否为空格/逗号分隔的两位十六进制字节串，如 "32 30 32 36"。</summary>
    private static bool LooksLikeHexDump(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return false;

        foreach (string token in tokens)
        {
            string clean = token.Trim(',', ';');
            if (clean.Length != 2
                || !byte.TryParse(clean, NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out _))
                return false;
        }

        return true;
    }

    /// <summary>HEX：每行一段十六进制字节，无方向与时间戳。</summary>
    private static ReplayLog ReadHexLines(string text)
    {
        var raws = new List<RawEntry>();

        foreach (string line in SplitLines(text))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//"))
                continue;

            if (!TryParseHex(trimmed, out var bytes) || bytes.Length == 0)
                continue;

            raws.Add(new RawEntry { Time = null, IsTx = true, Bytes = bytes });
        }

        return Build(raws);
    }

    /// <summary>JSON Lines（也接受整个 JSON 数组）。</summary>
    private static ReplayLog ReadJson(string text)
    {
        var raws = new List<RawEntry>();
        string trimmed = text.TrimStart('﻿', ' ', '\t', '\r', '\n');

        if (trimmed.StartsWith('['))
        {
            using var doc = JsonDocument.Parse(trimmed);
            foreach (var element in doc.RootElement.EnumerateArray())
                AddJsonEntry(raws, element);
        }
        else
        {
            foreach (string line in SplitLines(text))
            {
                string current = line.Trim().TrimStart('﻿');
                if (current.Length == 0)
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(current);
                    AddJsonEntry(raws, doc.RootElement);
                }
                catch (JsonException)
                {
                    // 跳过损坏行，保证其余记录仍可回放
                }
            }
        }

        return Build(raws);
    }

    /// <summary>解析一行 JSON 记录（time/dir/hex/ascii）。</summary>
    private static void AddJsonEntry(List<RawEntry> raws, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;

        DateTime? time = null;
        if (element.TryGetProperty("time", out var timeElement)
            && timeElement.ValueKind == JsonValueKind.String
            && TryParseTime(timeElement.GetString(), out var parsed))
        {
            time = parsed;
        }

        bool isTx = true;
        if (element.TryGetProperty("dir", out var dirElement)
            && dirElement.ValueKind == JsonValueKind.String)
        {
            isTx = !string.Equals(dirElement.GetString(), "RX",
                                  StringComparison.OrdinalIgnoreCase);
        }

        string? hex = element.TryGetProperty("hex", out var hexElement)
                      && hexElement.ValueKind == JsonValueKind.String
            ? hexElement.GetString()
            : null;

        string ascii = element.TryGetProperty("ascii", out var asciiElement)
                       && asciiElement.ValueKind == JsonValueKind.String
            ? asciiElement.GetString() ?? string.Empty
            : string.Empty;

        byte[]? bytes = ToBytes(hex, ascii);
        if (bytes is null)
            return;

        raws.Add(new RawEntry { Time = time, IsTx = isTx, Bytes = bytes });
    }

    /// <summary>把解析出的行换算成相对偏移；无时间戳时按固定间隔排列。</summary>
    private static ReplayLog Build(IReadOnlyList<RawEntry> raws)
    {
        var entries = new List<ReplayEntry>(raws.Count);
        if (raws.Count == 0)
            return new ReplayLog { HasTimestamps = false };

        bool hasTimestamps = raws.Any(r => r.Time is not null);

        if (!hasTimestamps)
        {
            for (var i = 0; i < raws.Count; i++)
            {
                entries.Add(new ReplayEntry
                {
                    Offset = TimeSpan.FromMilliseconds(i * FallbackIntervalMs),
                    IsTx = raws[i].IsTx,
                    Bytes = raws[i].Bytes
                });
            }

            return new ReplayLog { HasTimestamps = false, Entries = entries };
        }

        DateTime first = raws.First(r => r.Time is not null).Time!.Value;
        TimeSpan previous = TimeSpan.Zero;
        DateTime? lastTime = null;

        foreach (var raw in raws)
        {
            TimeSpan offset;
            if (raw.Time is { } time)
            {
                lastTime = time;
                offset = time - first;
                if (offset < TimeSpan.Zero)
                    offset = TimeSpan.Zero;
                if (offset < previous)
                    offset = previous;
            }
            else
            {
                offset = previous + TimeSpan.FromMilliseconds(FallbackIntervalMs);
            }

            previous = offset;
            entries.Add(new ReplayEntry
            {
                // 无时间戳的续行沿用上一行时间，导入后仍显示在同一条记录附近
                Time = raw.Time ?? lastTime,
                Offset = offset,
                IsTx = raw.IsTx,
                Bytes = raw.Bytes
            });
        }

        return new ReplayLog { HasTimestamps = true, Entries = entries };
    }

    /// <summary>HEX 优先，空值或非法时回退到 ASCII 文本的 UTF-8 编码。</summary>
    private static byte[]? ToBytes(string? hex, string? ascii)
    {
        if (TryParseHex(hex, out var bytes) && bytes.Length > 0)
            return bytes;

        if (!string.IsNullOrEmpty(ascii))
            return Encoding.UTF8.GetBytes(ascii);

        return null;
    }

    /// <summary>宽松解析 HEX：容忍空格、逗号、换行、0x 前缀与紧凑写法。</summary>
    private static bool TryParseHex(string? input, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string cleaned = input.Replace("0x", " ", StringComparison.OrdinalIgnoreCase);
        var digits = new List<char>(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (Uri.IsHexDigit(c))
                digits.Add(c);
        }

        if (digits.Count == 0 || digits.Count % 2 != 0)
            return false;

        var result = new byte[digits.Count / 2];
        for (var i = 0; i < result.Length; i++)
            result[i] = Convert.ToByte(new string(new[] { digits[i * 2], digits[i * 2 + 1] }), 16);

        bytes = result;
        return true;
    }

    /// <summary>解析方向列：TX/RX；无法识别返回 false。</summary>
    private static bool TryParseDirection(string? value, out bool isTx)
    {
        isTx = true;
        string text = value?.Trim() ?? string.Empty;
        if (text.Equals("RX", StringComparison.OrdinalIgnoreCase))
        {
            isTx = false;
            return true;
        }

        return text.Equals("TX", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析导出格式的时间文本（支持 ISO 8601 等常见写法）。</summary>
    private static bool TryParseTime(string? value, out DateTime time)
    {
        time = default;
        return !string.IsNullOrWhiteSpace(value)
               && DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture,
                                    DateTimeStyles.None, out time);
    }

    /// <summary>按 LF/CRLF/CR 拆行。</summary>
    private static IEnumerable<string> SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>CSV 记录解析：支持引号包裹、双引号转义与字段内换行。</summary>
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        bool hasContent = false;

        for (var i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    hasContent = true;
                    break;

                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    hasContent = true;
                    break;

                case '\r':
                    break;

                case '\n':
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = new List<string>();
                    hasContent = false;
                    break;

                default:
                    field.Append(c);
                    hasContent = true;
                    break;
            }
        }

        if (hasContent || field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>解析中的中间行</summary>
    private sealed class RawEntry
    {
        public DateTime? Time { get; init; }
        public bool IsTx { get; init; }
        public byte[] Bytes { get; init; } = Array.Empty<byte>();
    }
}
