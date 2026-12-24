namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 服务器默认主题规则：主题模板 + 默认主题名与方向。
/// 模板中的 {deviceId} 替换为设备 ID，{topic} 替换为下面的主题名。
/// </summary>
public static class MqttDefaultTopics
{
    public const string DefaultTemplate = "/{model}/{deviceId}/{topic}";

    /// <summary>与现场设备约定一致的默认主题规则</summary>
    public static List<MqttTopicRule> CreateRules() => new()
    {
        new() { Name = "downlink", IsDeviceUplink = false },
        new() { Name = "uplink", IsDeviceUplink = true },
        new() { Name = "join", IsDeviceUplink = true },
        new() { Name = "mqttset", IsDeviceUplink = false },
        new() { Name = "mqttack", IsDeviceUplink = true },
        new() { Name = "deploymentset", IsDeviceUplink = false },
        new() { Name = "deploymentack", IsDeviceUplink = true },
        new() { Name = "ota", IsDeviceUplink = false },
        new() { Name = "otaack", IsDeviceUplink = true },
        new() { Name = "event", IsDeviceUplink = true }
    };
}
