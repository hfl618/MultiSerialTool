using System.Collections.ObjectModel;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Shared;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 图表数据源：一台连接设备及其按消息解析出的归组集合。
/// 图表界面复用串口 ChartView，数据源通过这一适配对象接入，与串口设备状态隔离。
/// </summary>
public sealed class MqttChartDevice : ViewModelBase
{
    /// <summary>全局唯一 key：mqtt:{serverId}:{deviceId}，用于隔离图表规则与隐藏页签配置</summary>
    public string ChartKey { get; init; } = string.Empty;

    /// <summary>所属服务器 Id（保存图表解析规则时定位规则文件）</summary>
    public string ServerId { get; init; } = string.Empty;

    /// <summary>设备 Id（保存图表解析规则时定位规则文件）</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>图表数据源下拉显示名</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>设备规则文件 charts 节生成的图表规则文本；为空时沿用配置/粘贴规则</summary>
    public string RuleText { get; init; } = string.Empty;

    /// <summary>单设备图表归组上限</summary>
    public const int MaxLogGroups = 5000;

    /// <summary>按 MQTT 消息生成的图表归组（超出上限丢弃最旧）</summary>
    public BoundedObservableCollection<ReportGroup> LogGroups { get; } = new(MaxLogGroups);
}
