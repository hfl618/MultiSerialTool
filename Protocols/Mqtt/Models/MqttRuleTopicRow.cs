namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>规则页的默认主题规则展示行。</summary>
public sealed class MqttRuleTopicRow
{
    public string Name { get; init; } = string.Empty;

    public string DirectionText { get; init; } = string.Empty;

    public string Topic { get; init; } = string.Empty;
}
