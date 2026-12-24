using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 图表粘贴模板解析器：把定长 HEX 帧模板编译成 MqttChartRule（filter + fields）。
/// 语法：
///   -----chart1 n="能耗" topic=uplink endian=le
///   D60B{LED 能耗：u32le}{电池能耗：u32le}{校验:sum8}
/// - 字面 HEX 字节自动变成 bytes 过滤条件，?? 为通配；字段偏移按模板顺序自动推算；
/// - 占位符 {显示名:类型[:系数[:单位]]}，类型支持 u8/i8/u16/i16/u32/i32/f32/f64（加 le/be 指定大小端，
///   省略时取分段头 endian，默认大端），%2h/%4h/%8h/%16h 表示对应位数的十六进制无符号整数；
/// - {校验:sum8} 占用 1 字节，校验前面所有字节的累加和低 8 位。
/// </summary>
public static class MqttPasteTemplateParser
{
    private static readonly Regex HeaderRegex = new(
        @"^\s*-{2,}\s*chart\s*(\d+)\b(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NameOptionRegex = new(
        @"n\s*=\s*""([^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OptionRegex = new(
        @"(?<key>[a-zA-Z]+)\s*=\s*(?<value>[^\s""]+)",
        RegexOptions.Compiled);

    /// <summary>判断文本是否包含 HEX 模板占位符（类型为字节类型或 sum8）</summary>
    public static bool LooksLikeTemplate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('{'))
            return false;

        foreach (Match match in Regex.Matches(text, @"\{([^{}]*)\}"))
        {
            string inner = match.Groups[1].Value;
            var parts = inner.Split(new[] { ':', '：' }, StringSplitOptions.None);
            if (parts.Length < 2)
                continue;

            string type = parts[1].Trim();
            if (string.Equals(type, "sum8", StringComparison.OrdinalIgnoreCase) ||
                TryResolveType(type, out _, out _, out _, out _))
                return true;
        }
        return false;
    }

    /// <summary>把模板文本解析成图表解析规则；失败返回错误信息</summary>
    public static bool TryParse(string text, out List<MqttChartRule> rules, out string error)
    {
        rules = new List<MqttChartRule>();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = Loc.T("模板为空");
            return false;
        }

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool hasHeaders = lines.Any(line => HeaderRegex.IsMatch(line));

        if (!hasHeaders)
        {
            int index = 0;
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                index++;
                var segment = new Segment { Index = index, Body = line, Endian = "big", Topic = "*" };
                if (!TryParseSegment(segment, index, index, out var rule, out error))
                    return false;
                rules.Add(rule!);
            }
            if (rules.Count == 0)
            {
                error = Loc.T("模板为空");
                return false;
            }
            return true;
        }

        Segment? current = null;
        var segments = new List<Segment>();
        int headerIndex = 0;
        foreach (string line in lines)
        {
            Match header = HeaderRegex.Match(line);
            if (header.Success)
            {
                headerIndex++;
                current = ParseHeader(header, headerIndex);
                segments.Add(current);
                continue;
            }

            if (current is not null && !string.IsNullOrWhiteSpace(line))
                current.Body = current.Body.Length == 0 ? line : current.Body + "\n" + line;
        }

        if (headerIndex == 0)
        {
            error = Loc.T("模板为空");
            return false;
        }

        int fallback = 0;
        foreach (var segment in segments)
        {
            fallback++;
            if (!TryParseSegment(segment, segment.Index > 0 ? segment.Index : fallback, fallback,
                    out var rule, out error))
                return false;
            rules.Add(rule!);
        }

        if (rules.Count == 0)
        {
            error = Loc.T("模板为空");
            return false;
        }
        return true;
    }

    private static Segment ParseHeader(Match header, int fallbackIndex)
    {
        var segment = new Segment
        {
            Index = int.TryParse(header.Groups[1].Value, out int index) && index > 0 ? index : fallbackIndex,
            Endian = "big",
            Topic = "*"
        };

        string rest = header.Groups["rest"].Value;
        Match nameMatch = NameOptionRegex.Match(rest);
        if (nameMatch.Success)
            segment.Name = nameMatch.Groups[1].Value.Trim();

        string remaining = NameOptionRegex.Replace(rest, string.Empty);
        foreach (Match option in OptionRegex.Matches(remaining))
        {
            string key = option.Groups["key"].Value.ToLowerInvariant();
            string value = option.Groups["value"].Value;
            if (key == "endian")
                segment.Endian = value;
            else if (key == "topic")
                segment.Topic = value;
        }

        return segment;
    }

    private static bool TryParseSegment(
        Segment segment, int displayIndex, int keyPrefix, out MqttChartRule? rule, out string error)
    {
        rule = null;
        string segmentError = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(segment.Body))
        {
            error = Loc.T("第 {0} 个图表模板为空", displayIndex);
            return false;
        }

        string defaultEndian = NormalizeEndian(segment.Endian);
        if (defaultEndian.Length == 0)
        {
            error = Loc.T("第 {0} 个图表模板 endian 只能是 le 或 be", displayIndex);
            return false;
        }

        var target = new MqttChartRule
        {
            Chart = segment.Name ?? string.Empty,
            Topic = string.IsNullOrWhiteSpace(segment.Topic) ? "*" : segment.Topic.Trim(),
            Payload = "hex",
            Filter = new List<MqttPayloadCondition>(),
            Fields = new List<MqttChartFieldRule>()
        };

        int cursor = 0;
        int fieldCount = 0;
        var literal = new StringBuilder();
        string body = segment.Body;
        bool ok = true;

        void FlushLiteral()
        {
            if (!ok || literal.Length == 0)
                return;

            string text = literal.ToString();
            literal.Clear();
            if (!TryParseLiteralBytes(text, out var tokens, out string literalError))
            {
                segmentError = Loc.T("第 {0} 个图表模板固定字节无效：{1}", displayIndex, literalError);
                ok = false;
                return;
            }
            if (tokens.Count == 0)
                return;

            if (tokens.Any(t => t is not null))
            {
                target.Filter.Add(new MqttPayloadCondition
                {
                    Type = "bytes",
                    Offset = cursor,
                    Length = tokens.Count,
                    Value = string.Join(" ", tokens.Select(t => t is byte b ? b.ToString("X2") : "??"))
                });
            }
            cursor += tokens.Count;
        }

        for (int pos = 0; pos < body.Length && ok; pos++)
        {
            char c = body[pos];
            if (c == '{')
            {
                FlushLiteral();
                if (!ok)
                    break;

                int close = body.IndexOf('}', pos + 1);
                if (close < 0)
                {
                    segmentError = Loc.T("第 {0} 个图表模板缺少右花括号 }", displayIndex);
                    ok = false;
                    break;
                }

                string inner = body[(pos + 1)..close].Trim();
                pos = close;
                if (!TryParsePlaceholder(inner, ref cursor, ref fieldCount, keyPrefix, defaultEndian,
                        target, out string placeholderError))
                {
                    segmentError = Loc.T("第 {0} 个图表模板占位符有误：{1}", displayIndex, placeholderError);
                    ok = false;
                    break;
                }
            }
            else if (c == '}')
            {
                segmentError = Loc.T("第 {0} 个图表模板缺少左花括号 {", displayIndex);
                ok = false;
                break;
            }
            else
            {
                literal.Append(c);
            }
        }

        if (!ok)
        {
            error = segmentError;
            return false;
        }

        FlushLiteral();
        if (!ok)
        {
            error = segmentError;
            return false;
        }

        if (target.Fields.Count == 0)
        {
            error = Loc.T("第 {0} 个图表模板没有可解析的字段", displayIndex);
            return false;
        }

        if (string.IsNullOrWhiteSpace(target.Chart))
        {
            target.Chart = !string.IsNullOrWhiteSpace(target.Fields[0].Label)
                ? target.Fields[0].Label
                : $"图表{displayIndex}";
        }

        rule = target;
        return true;
    }

    private static bool TryParseLiteralBytes(string text, out List<byte?> tokens, out string error)
    {
        tokens = new List<byte?>();
        error = string.Empty;

        var normalized = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c is ',' or '-' or ':')
                continue;
            normalized.Append(c);
        }

        string s = normalized.ToString();
        if (s.Length == 0)
            return true;

        int i = 0;
        while (i < s.Length)
        {
            if (s[i] == '?')
            {
                tokens.Add(null);
                i++;
                if (i < s.Length && s[i] == '?')
                    i++;
                continue;
            }

            if (i + 1 >= s.Length || !Uri.IsHexDigit(s[i]) || !Uri.IsHexDigit(s[i + 1]))
            {
                error = text.Trim();
                return false;
            }

            tokens.Add(Convert.ToByte(s.Substring(i, 2), 16));
            i += 2;
        }
        return true;
    }

    private static bool TryParsePlaceholder(
        string inner, ref int cursor, ref int fieldCount, int keyPrefix, string defaultEndian,
        MqttChartRule target, out string error)
    {
        error = string.Empty;
        if (inner.Length == 0)
        {
            error = Loc.T("占位符内容为空");
            return false;
        }

        string[] parts = inner.Split(new[] { ':', '：' }, StringSplitOptions.None);
        string name = parts.Length > 0 ? parts[0].Trim() : string.Empty;
        if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            error = Loc.T("缺少类型：{0}", inner);
            return false;
        }

        string typeToken = parts[1].Trim();
        if (string.Equals(typeToken, "sum8", StringComparison.OrdinalIgnoreCase))
        {
            if (cursor <= 0)
            {
                error = Loc.T("校验占位符前必须有数据字节");
                return false;
            }

            target.Filter.Add(new MqttPayloadCondition
            {
                Type = "sum8",
                Offset = 0,
                Length = cursor,
                CompareOffset = cursor,
                CompareLength = 1
            });
            cursor += 1;
            return true;
        }

        if (!TryResolveType(typeToken, out string dataType, out int length,
                out string explicitEndian, out string typeError))
        {
            error = typeError;
            return false;
        }

        double? scale = null;
        if (parts.Length > 2 && !string.IsNullOrWhiteSpace(parts[2]))
        {
            if (!double.TryParse(parts[2].Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double parsedScale))
            {
                error = Loc.T("{0} 的缩放系数格式无效：{1}", name, parts[2]);
                return false;
            }
            scale = parsedScale;
        }

        string unit = parts.Length > 3 ? string.Join(":", parts[3..]).Trim() : string.Empty;

        fieldCount++;
        // 键带图表序号：各图表共用同一报文文本，键重复会让每个页签都匹配到第一条数据行
        string key = $"c{keyPrefix}_v{fieldCount}";
        target.Fields.Add(new MqttChartFieldRule
        {
            Key = key,
            Label = name.Length > 0 ? name : key,
            Parse = new MqttFieldParseRule
            {
                Mode = "hexOffset",
                Offset = cursor,
                Length = length,
                DataType = dataType,
                Endian = explicitEndian.Length > 0 ? explicitEndian : defaultEndian,
                Scale = scale,
                Unit = unit.Length > 0 ? unit : null
            }
        });
        cursor += length;
        return true;
    }

    private static bool TryResolveType(
        string token, out string dataType, out int length, out string explicitEndian, out string error)
    {
        dataType = string.Empty;
        length = 0;
        explicitEndian = string.Empty;
        error = string.Empty;

        string t = token.Trim().ToLowerInvariant();
        if (t.StartsWith('%') && t.EndsWith('h'))
        {
            string digitsPart = t[1..^1];
            int hexDigits = digitsPart.Length == 0 ? 2
                : int.TryParse(digitsPart, out int parsed) ? parsed : -1;
            int bytes = hexDigits > 0 && hexDigits % 2 == 0 ? hexDigits / 2 : -1;
            string mapped = bytes switch
            {
                1 => "u8",
                2 => "u16",
                4 => "u32",
                8 => "u64",
                _ => string.Empty
            };
            if (mapped.Length == 0)
            {
                error = Loc.T("不支持的类型：{0}", token);
                return false;
            }
            dataType = mapped;
            length = bytes;
            return true;
        }

        if (t.EndsWith("le") && t.Length > 2)
        {
            explicitEndian = "little";
            t = t[..^2];
        }
        else if (t.EndsWith("be") && t.Length > 2)
        {
            explicitEndian = "big";
            t = t[..^2];
        }

        (dataType, length) = t switch
        {
            "u8" => ("u8", 1),
            "i8" => ("i8", 1),
            "u16" => ("u16", 2),
            "i16" => ("i16", 2),
            "u32" => ("u32", 4),
            "i32" => ("i32", 4),
            "u64" => ("u64", 8),
            "i64" => ("i64", 8),
            "f32" or "float32" => ("float32", 4),
            "f64" or "float64" or "double" => ("float64", 8),
            _ => (string.Empty, 0)
        };
        if (length == 0)
        {
            error = Loc.T("不支持的类型：{0}", token);
            return false;
        }
        return true;
    }

    private static string NormalizeEndian(string? raw)
    {
        string value = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Length == 0 || value is "be" or "big")
            return "big";
        if (value is "le" or "little")
            return "little";
        return string.Empty;
    }

    private sealed class Segment
    {
        public int Index { get; set; }
        public string? Name { get; set; }
        public string Endian { get; set; } = "big";
        public string Topic { get; set; } = "*";
        public string Body { get; set; } = string.Empty;
    }
}
