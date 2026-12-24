namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 设备主题下拉选项：显示“主题名（方向） 完整主题”，选中后 ToString 返回完整主题，
/// 供可编辑 ComboBox 的 Text 绑定直接写入发送主题。
/// </summary>
public sealed class MqttDeviceTopicOption
{
    public string Topic { get; init; } = string.Empty;

    public string Display { get; init; } = string.Empty;

    public override string ToString() => Topic;
}
