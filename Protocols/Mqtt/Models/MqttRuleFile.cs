namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>MQTT 设备规则文件：按服务器 + 设备落盘的快捷命令集合。</summary>
public sealed class MqttRuleFile
{
    public int Version { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public List<MqttCommandRule> Commands { get; set; } = new();

    /// <summary>图表解析规则：按主题从消息载荷取值，驱动图表与数据记录</summary>
    public List<MqttChartRule> Charts { get; set; } = new();
}
