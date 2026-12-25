using System.IO;
using MultiSerialTool.Services.Storage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>MQTT 设备规则文件存取：按服务器 + 设备落到 MqttRules/{key}.json。</summary>
public static class MqttRuleStore
{
    public static string MakeDeviceKey(MqttServerInfo server, MqttDeviceInfo device)
        => MakeDeviceKey(server.Id, device.DeviceId);

    public static string MakeDeviceKey(string serverId, string deviceId)
    {
        string raw = $"mqtt_{serverId}_{deviceId}";
        foreach (char invalid in Path.GetInvalidFileNameChars())
            raw = raw.Replace(invalid, '_');
        return raw;
    }

    public static string GetRulePath(string key)
        => Path.Combine(AppPaths.RootDirectory, "MqttRules", key + ".json");

    public static MqttRuleFile Load(MqttServerInfo server, MqttDeviceInfo device)
    {
        string key = MakeDeviceKey(server, device);
        return JsonFile.Load(GetRulePath(key), () => new MqttRuleFile
        {
            Name = string.IsNullOrWhiteSpace(device.RuleName) ? "default" : device.RuleName,
            Model = device.Model
        });
    }

    public static void Save(MqttServerInfo server, MqttDeviceInfo device, MqttRuleFile file)
        => JsonFile.Save(GetRulePath(MakeDeviceKey(server, device)), file);

    public static void Delete(MqttServerInfo server, MqttDeviceInfo device)
    {
        string path = GetRulePath(MakeDeviceKey(server, device));
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>深拷贝图表解析规则：编辑取消或保存时与原对象隔离</summary>
    public static MqttChartRule Clone(MqttChartRule source) => new()
    {
        Chart = source.Chart,
        Topic = source.Topic,
        Payload = source.Payload,
        Fields = (source.Fields ?? new List<MqttChartFieldRule>()).Select(CloneField).ToList(),
        Filter = (source.Filter ?? new List<MqttPayloadCondition>()).Select(condition => new MqttPayloadCondition
        {
            Type = condition.Type,
            Offset = condition.Offset,
            Length = condition.Length,
            Value = condition.Value,
            CompareOffset = condition.CompareOffset,
            CompareLength = condition.CompareLength
        }).ToList()
    };

    /// <summary>深拷贝单个字段规则</summary>
    public static MqttChartFieldRule CloneField(MqttChartFieldRule field) => new()
    {
        Key = field.Key,
        Label = field.Label,
        Parse = CloneParse(field.Parse)
    };

    private static MqttFieldParseRule CloneParse(MqttFieldParseRule? source) => new()
    {
        Mode = source?.Mode ?? "direct",
        Format = source?.Format ?? "json",
        Path = source?.Path,
        Pattern = source?.Pattern,
        Offset = source?.Offset,
        Length = source?.Length,
        DataType = source?.DataType,
        Endian = source?.Endian ?? "big",
        BitMask = source?.BitMask,
        Scale = source?.Scale,
        Unit = source?.Unit
    };
}
