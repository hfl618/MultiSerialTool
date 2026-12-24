using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MultiSerialTool.Protocols.Serial;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 图表载荷解析器：按设备规则文件里的 MqttChartRule 把一条 RX 消息解析为字段数值。
/// 字段规则分两种方式：
/// - direct（直接解析）：json 按路径取值（数字/布尔/字符串数值），text 按正则捕获组取值；
/// - hexOffset（十六进制偏移解析）：把载荷按 HEX 文本转字节，再按偏移/长度/数据类型/字节序/位掩码取值。
/// 两种方式最后都乘 Scale。解析失败返回空，不抛异常到收发链路。
/// </summary>
public static class MqttPayloadParser
{
    /// <summary>规则是否可用于解析（至少有一条带字段的图表规则）</summary>
    public static bool HasRules(IReadOnlyList<MqttChartRule>? rules)
        => rules is { Count: > 0 } && rules.Any(r => r.Fields is { Count: > 0 });

    /// <summary>
    /// 把规则转换成 MqttChartView 可用的粘贴规则文本（-----chartN n="名称" + 字段占位符）。
    /// 字段 Key 作为匹配键，Label 作为图例名，图例与数值匹配口径与串口图表规则一致。
    /// </summary>
    public static string BuildRuleText(IReadOnlyList<MqttChartRule> rules)
    {
        var sb = new StringBuilder();
        int index = 1;
        foreach (var rule in rules)
        {
            var fields = rule.Fields?.Where(f => !string.IsNullOrWhiteSpace(f.Key)).ToList();
            if (fields is not { Count: > 0 })
                continue;

            string chart = string.IsNullOrWhiteSpace(rule.Chart)
                ? $"图表{index}" : SanitizeLegend(rule.Chart);
            sb.Append("-----chart").Append(index).Append(" n=\"").Append(chart).Append("\"\n");

            var parts = fields.Select(field =>
            {
                string key = CleanKey(field.Key);
                string legend = string.IsNullOrWhiteSpace(field.Label) ? key : field.Label.Trim();
                string unit = field.Parse?.Unit?.Trim() ?? string.Empty;
                if (unit.Length > 0 && !legend.Contains(unit, StringComparison.OrdinalIgnoreCase))
                    legend = $"{legend} ({unit})";
                legend = SanitizeLegend(legend);
                return $"{key}: {{{legend}:%.2f}}";
            });
            sb.Append(string.Join(", ", parts)).Append('\n');
            index++;
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// 按规则解析一条消息，返回每个图表页签下命中的字段值（保持规则与字段顺序）。
    /// topicName 是主题模板拆出的主题名（如 uplink），fullTopic 是完整主题。
    /// </summary>
    public static List<(string Chart, string Key, double Value)> ParseValues(
        IReadOnlyList<MqttChartRule> rules, string topicName, string fullTopic, string payload,
        byte[]? payloadBytes = null)
    {
        var result = new List<(string, string, double)>();
        if (rules is not { Count: > 0 } ||
            (string.IsNullOrWhiteSpace(payload) && payloadBytes is not { Length: > 0 }))
            return result;

        foreach (var rule in rules)
        {
            if (rule.Fields is not { Count: > 0 } || !MatchesTopic(rule, topicName, fullTopic))
                continue;

            foreach (var (key, value) in ParseChartRule(rule, payload, payloadBytes))
                result.Add((rule.Chart, key, value));
        }

        return result;
    }

    /// <summary>
    /// 解析为图表视图使用的规范文本：每个命中的图表一行，形如 “key: 数值, key2: 数值”。
    /// 未命中任何字段的图表不产生行。
    /// </summary>
    public static string BuildChartText(
        IReadOnlyList<MqttChartRule> rules, string topicName, string fullTopic, string payload,
        byte[]? payloadBytes = null)
    {
        if (rules is not { Count: > 0 } ||
            (string.IsNullOrWhiteSpace(payload) && payloadBytes is not { Length: > 0 }))
            return string.Empty;

        var lines = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.Fields is not { Count: > 0 } || !MatchesTopic(rule, topicName, fullTopic))
                continue;

            var values = ParseChartRule(rule, payload, payloadBytes);
            if (values.Count == 0)
                continue;

            lines.Add(string.Join(", ",
                values.Select(v => $"{CleanKey(v.Key)}: {FormatNumber(v.Value)}")));
        }
        return string.Join("\n", lines);
    }

    /// <summary>主题匹配：空或 * 匹配全部；以 / 开头按 MQTT 通配匹配完整主题；否则比对主题名</summary>
    public static bool MatchesTopic(MqttChartRule rule, string topicName, string fullTopic)
    {
        string filter = rule.Topic?.Trim() ?? string.Empty;
        if (filter.Length == 0 || filter == "*")
            return true;

        if (filter.StartsWith('/'))
            return MqttTopicFilter.Matches(filter, fullTopic);

        if (string.Equals(filter, topicName, StringComparison.Ordinal))
            return true;

        int lastSlash = fullTopic.LastIndexOf('/');
        string lastSegment = lastSlash >= 0 ? fullTopic[(lastSlash + 1)..] : fullTopic;
        return string.Equals(filter, lastSegment, StringComparison.Ordinal);
    }

    private static List<(string Key, double Value)> ParseChartRule(
        MqttChartRule rule, string payload, byte[]? payloadBytes)
    {
        var values = new List<(string, double)>();
        byte[] bytes = ResolveBytes(payload, payloadBytes);
        if (!MatchesFilter(rule, bytes))
            return values;

        JsonDocument? document = null;
        string trimmed = payload.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                document = JsonDocument.Parse(payload);
            }
            catch (JsonException)
            {
                document = null;
            }
        }

        try
        {
            foreach (var field in rule.Fields)
            {
                if (string.IsNullOrWhiteSpace(field.Key) || field.Parse is null)
                    continue;

                double? value = ParseField(field, document, bytes, payload);
                if (value is double v && !double.IsNaN(v) && !double.IsInfinity(v))
                    values.Add((field.Key, v));
            }
        }
        finally
        {
            document?.Dispose();
        }

        return values;
    }

    /// <summary>载荷字节解析：可解释为 HEX 文本时按 HEX 转字节，否则用收到的原始字节；都没有返回空</summary>
    private static byte[] ResolveBytes(string payload, byte[]? payloadBytes)
    {
        if (!string.IsNullOrWhiteSpace(payload) &&
            LooksLikeHex(payload) && TryHexToBytes(payload, out var decoded))
            return decoded;

        return payloadBytes is { Length: > 0 } ? payloadBytes : Array.Empty<byte>();
    }

    /// <summary>判断载荷是否满足图表规则的全部过滤条件</summary>
    public static bool MatchesFilter(MqttChartRule rule, byte[]? bytes)
    {
        if (rule.Filter is not { Count: > 0 })
            return true;
        if (bytes is not { Length: > 0 })
            return false;

        foreach (var condition in rule.Filter)
        {
            if (!MatchesCondition(condition, bytes))
                return false;
        }
        return true;
    }

    private static bool MatchesCondition(MqttPayloadCondition condition, byte[] bytes)
    {
        string type = string.IsNullOrWhiteSpace(condition.Type)
            ? "bytes" : condition.Type.Trim().ToLowerInvariant();

        int offset = condition.Offset;
        int length = condition.Length <= 0 ? 1 : condition.Length;
        if (offset < 0 || length <= 0 || offset + length > bytes.Length)
            return false;

        if (type == "sum8")
        {
            int sum = 0;
            for (int i = offset; i < offset + length; i++)
                sum = (sum + bytes[i]) & 0xFF;

            if (!string.IsNullOrWhiteSpace(condition.Value))
            {
                if (!TryHexToBytes(condition.Value, out var fixedBytes) || fixedBytes.Length == 0)
                    return false;
                long expected = 0;
                foreach (byte b in fixedBytes)
                    expected = (expected << 8) | b;
                return expected == sum;
            }

            int compareOffset = condition.CompareOffset ?? (offset + length);
            int compareLength = condition.CompareLength <= 0 ? 1 : condition.CompareLength;
            if (compareOffset < 0 || compareOffset + compareLength > bytes.Length)
                return false;

            long actual = 0;
            for (int i = 0; i < compareLength; i++)
                actual = (actual << 8) | bytes[compareOffset + i];
            return actual == sum;
        }

        // bytes：按偏移比对期望字节（支持 ?? 通配）
        if (string.IsNullOrWhiteSpace(condition.Value))
            return true;

        var tokens = ParseValueTokens(condition.Value, length);
        if (tokens is null || tokens.Count != length)
            return false;

        for (int i = 0; i < length; i++)
        {
            if (tokens[i] is byte expected && bytes[offset + i] != expected)
                return false;
        }
        return true;
    }

    private static List<byte?>? ParseValueTokens(string value, int length)
    {
        string text = value.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (text.Length == 0)
            return null;

        string[] parts;
        if (text.Contains(' ') || text.Contains(',') || text.Contains('?'))
        {
            parts = text.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        }
        else if (text.Length == length * 2 && IsHexDigits(text))
        {
            parts = Enumerable.Range(0, length).Select(i => text.Substring(i * 2, 2)).ToArray();
        }
        else if (length == 1 && text.Length <= 2 && IsHexDigits(text))
        {
            parts = new[] { text };
        }
        else
        {
            return null;
        }

        if (parts.Length != length)
            return null;

        var tokens = new List<byte?>(length);
        foreach (string part in parts)
        {
            if (part == "??" || part == "?")
            {
                tokens.Add(null);
                continue;
            }
            try
            {
                tokens.Add(Convert.ToByte(part, 16));
            }
            catch (FormatException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }
        return tokens;
    }

    private static bool IsHexDigits(string text)
    {
        if (text.Length == 0)
            return false;
        foreach (char c in text)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    private static double? ParseField(
        MqttChartFieldRule field, JsonDocument? document, byte[] bytes, string payload)
    {
        var parse = field.Parse;
        string mode = parse.Mode?.Trim() ?? string.Empty;

        double? value;
        if (string.Equals(mode, "hexOffset", StringComparison.OrdinalIgnoreCase))
        {
            value = ParseHexOffset(parse, bytes);
        }
        else
        {
            string directFormat = parse.Format?.Trim().ToLowerInvariant() ?? "json";
            if (directFormat == "text" || directFormat == "regex")
            {
                value = ParseRegex(parse, payload);
            }
            else
            {
                if (document is null)
                    return null;
                string path = string.IsNullOrWhiteSpace(parse.Path) ? field.Key : parse.Path!;
                value = ReadJsonNumber(document.RootElement, path);
            }
        }

        if (value is not double v)
            return null;

        return parse.Scale is double scale ? v * scale : v;
    }

    // ===== direct：JSON 直接解析 =====

    private static double? ReadJsonNumber(JsonElement root, string path)
    {
        if (!TryNavigate(root, path, out var element))
            return null;

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDouble(out double d) ? d : null,
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.String => double.TryParse(element.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double d) ? d : null,
            _ => null
        };
    }

    private static bool TryNavigate(JsonElement root, string path, out JsonElement current)
    {
        current = root;
        string p = path.Trim();
        if (p.StartsWith('$'))
            p = p[1..];
        if (p.Length == 0)
            return true;

        int i = 0;
        while (i < p.Length)
        {
            char c = p[i];
            if (c == '.')
            {
                i++;
                continue;
            }

            if (c == '[')
            {
                int close = p.IndexOf(']', i + 1);
                if (close < 0)
                    return false;

                string token = p[(i + 1)..close].Trim().Trim('\'', '"');
                if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                {
                    if (current.ValueKind != JsonValueKind.Array ||
                        index < 0 || index >= current.GetArrayLength())
                        return false;
                    current = current[index];
                }
                else if (current.ValueKind == JsonValueKind.Object)
                {
                    if (!TryGetProperty(current, token, out var found))
                        return false;
                    current = found;
                }
                else
                {
                    return false;
                }

                i = close + 1;
                continue;
            }

            int start = i;
            while (i < p.Length && p[i] != '.' && p[i] != '[')
                i++;
            string name = p[start..i];
            if (name.Length == 0 || current.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(current, name, out var next))
                return false;
            current = next;
        }

        return true;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    // ===== direct：文本正则 =====

    private static double? ParseRegex(MqttFieldParseRule parse, string payload)
    {
        if (string.IsNullOrEmpty(parse.Pattern))
            return null;

        try
        {
            var match = Regex.Match(payload, parse.Pattern);
            if (!match.Success)
                return null;

            string token = match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
            return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? v : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ===== hexOffset：十六进制偏移解析 =====

    private static double? ParseHexOffset(MqttFieldParseRule parse, byte[]? bytes)
    {
        if (bytes is null || parse.Offset is not int offset || parse.Length is not int length)
            return null;
        if (offset < 0 || length <= 0 || offset + length > bytes.Length)
            return null;

        byte[] segment = bytes.AsSpan(offset, length).ToArray();
        string dataType = string.IsNullOrWhiteSpace(parse.DataType)
            ? InferDataType(length)
            : parse.DataType!.Trim().ToLowerInvariant();
        bool little = string.Equals(parse.Endian?.Trim(), "little", StringComparison.OrdinalIgnoreCase);

        double raw;
        try
        {
            raw = dataType switch
            {
                "u8" => segment[0],
                "i8" => (sbyte)segment[0],
                "u16" => ReadUInt16(segment, little),
                "i16" => (short)ReadUInt16(segment, little),
                "u32" => ReadUInt32(segment, little),
                "i32" => (int)ReadUInt32(segment, little),
                "u64" => ReadUInt64(segment, little),
                "i64" => (long)ReadUInt64(segment, little),
                "float32" => ReadFloat32(segment, little),
                "float64" or "double" => ReadFloat64(segment, little),
                _ => ReadUInt16(segment, little)
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(parse.BitMask))
        {
            try
            {
                long mask = Convert.ToInt64(parse.BitMask.Trim(), 16);
                raw = (long)raw & mask;
            }
            catch (FormatException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        return raw;
    }

    private static ushort ReadUInt16(byte[] b, bool little)
        => little
            ? (ushort)(b[0] | (b[1] << 8))
            : (ushort)((b[0] << 8) | b[1]);

    private static uint ReadUInt32(byte[] b, bool little)
    {
        if (b.Length < 4)
            return 0;

        return little
            ? (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24))
            : (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
    }

    private static ulong ReadUInt64(byte[] b, bool little)
    {
        if (b.Length < 8)
            return 0;

        ulong value = 0;
        if (little)
        {
            for (int i = 7; i >= 0; i--)
                value = (value << 8) | b[i];
        }
        else
        {
            for (int i = 0; i < 8; i++)
                value = (value << 8) | b[i];
        }
        return value;
    }

    private static float ReadFloat32(byte[] b, bool little)
    {
        if (b.Length < 4)
            return 0;

        byte[] ordered = little ? b : b.Reverse().ToArray();
        return BitConverter.ToSingle(ordered, 0);
    }

    private static double ReadFloat64(byte[] b, bool little)
    {
        if (b.Length < 8)
            return 0;

        byte[] ordered = little ? b : b.Reverse().ToArray();
        return BitConverter.ToDouble(ordered, 0);
    }

    private static string InferDataType(int length) => length switch
    {
        1 => "u8",
        4 => "u32",
        8 => "float64",
        _ => "u16"
    };

    // ===== 载荷与格式化辅助 =====

    private static bool LooksLikeHex(string payload)
    {
        string s = payload.Trim();
        if (s.Length == 0 || s.Length % 2 != 0 && !s.Contains(' '))
            return false;

        int digits = 0;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == ',' || c == ':')
                continue;
            if (!Uri.IsHexDigit(c))
                return false;
            digits++;
        }
        return digits > 0 && digits % 2 == 0;
    }

    /// <summary>HEX 文本转字节：兼容空格分隔（01 03 02）、连续（010302）与 0x 前缀</summary>
    public static bool TryHexToBytes(string payload, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var sb = new StringBuilder(payload.Length);
        string cleaned = payload.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        foreach (char c in cleaned)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == ',' || c == ':')
                continue;
            if (!Uri.IsHexDigit(c))
                return false;
            sb.Append(c);
        }

        if (sb.Length == 0 || sb.Length % 2 != 0)
            return false;

        try
        {
            bytes = Convert.FromHexString(sb.ToString());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string FormatNumber(double value)
        => value.ToString("0.############", CultureInfo.InvariantCulture);

    /// <summary>匹配键清洗：保留字母/数字/下划线与空格，其余字符变空格，与图表规则解析口径一致</summary>
    private static string CleanKey(string key)
    {
        var sb = new StringBuilder();
        foreach (char c in key.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || char.IsWhiteSpace(c) ? c : ' ');

        string cleaned = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return cleaned.Length > 0 ? cleaned : "v";
    }

    /// <summary>图例清洗：去掉会破坏占位符与分段标记的字符</summary>
    private static string SanitizeLegend(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text.Trim())
        {
            if (c is '{' or '}' or '"' or ':' or '\r' or '\n')
                continue;
            sb.Append(c);
        }
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "值";
    }
}
