namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>右侧日志当前查看范围：服务器全部 / 某主题 / 某设备</summary>
public enum MqttScopeKind
{
    Server,
    Topic,
    Device
}
