using System.IO;
using System.Text;
using System.Text.Json;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Shared;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>一次 MQTT 回放解析的结果统计与生成的图表归组。</summary>
public sealed class MqttReplayResult
{
    /// <summary>文件中的记录总行数</summary>
    public int TotalLines { get; init; }

    /// <summary>参与解析的接收消息数（TX 已跳过）</summary>
    public int RxLines { get; init; }

    /// <summary>生成的图表归组</summary>
    public List<ReportGroup> Groups { get; init; } = new();
}

/// <summary>
/// MQTT 回放文件解析：读取实时落盘产生的 CSV / TXT / HEX / JSON Lines 文件，
/// 复用 ReplayLogReader 还原时间、方向与原始载荷字节，再按回放设备的图表规则生成 ReportGroup。
/// 旧文件没有 Topic 时使用设备的 UplinkTopic 兜底；HEX 文件无方向统一按接收处理。
/// </summary>
public static class MqttReplayLoader
{
    public static MqttReplayResult Load(
        string path,
        IReadOnlyList<MqttChartRule> rules,
        string topicName,
        string fullTopic,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var log = ReplayLogReader.Read(path);
        bool isHexFile = string.Equals(Path.GetExtension(path), ".hex", StringComparison.OrdinalIgnoreCase);

        DateTime baseTime = File.GetLastWriteTime(path);
        if (baseTime == default)
            baseTime = DateTime.Now;

        var groups = new List<ReportGroup>();
        int rxLines = 0;
        int total = log.Entries.Count;

        for (int i = 0; i < total; i++)
        {
            if ((i & 0xFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var entry = log.Entries[i];
            if (entry.Bytes.Length == 0)
                continue;

            // MQTT 图表只吃接收方向；HEX 文件没有方向列，全部按接收处理
            if (!isHexFile && entry.IsTx)
                continue;

            rxLines++;
            DateTime time = entry.Time ?? baseTime + entry.Offset;
            byte[] payloadBytes = entry.Bytes;
            string payload = Encoding.UTF8.GetString(payloadBytes);

            string text = rules.Count > 0
                ? MqttPayloadParser.BuildChartText(rules, topicName, fullTopic, payload, payloadBytes)
                : FlattenPayload(payload);
            if (text.Length == 0)
                continue;

            var group = new ReportGroup { Time = time };
            group.Add(new SerialRawChunk
            {
                Time = time,
                Kind = RxUnitKind.TextLine,
                Bytes = Encoding.UTF8.GetBytes(text)
            });
            groups.Add(group);

            if (progress is not null && total > 0 && (i & 0xFF) == 0)
                progress.Report((double)i / total);
        }

        progress?.Report(1);
        return new MqttReplayResult
        {
            TotalLines = total,
            RxLines = rxLines,
            Groups = groups
        };
    }

    /// <summary>无规则时与实时兼容路径一致：JSON 平铺为 “字段: 值”，否则原样使用载荷文本</summary>
    private static string FlattenPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return string.Empty;

        string trimmed = payload.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var parts = new List<string>();
                FlattenJson(document.RootElement, string.Empty, parts);
                if (parts.Count > 0)
                    return string.Join("/", parts);
            }
            catch (JsonException)
            {
                // 非法 JSON 按原始文本处理
            }
        }

        return payload;
    }

    private static void FlattenJson(JsonElement element, string prefix, List<string> parts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    string name = prefix.Length == 0 ? property.Name : $"{prefix}_{property.Name}";
                    FlattenJson(property.Value, name, parts);
                }
                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (var item in element.EnumerateArray())
                    FlattenJson(item, $"{prefix}_{index++}", parts);
                break;

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                parts.Add($"{prefix}: {element.GetRawText()}");
                break;

            case JsonValueKind.String:
                parts.Add($"{prefix}: {element.GetString()}");
                break;
        }
    }
}
