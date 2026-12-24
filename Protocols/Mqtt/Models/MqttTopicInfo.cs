using MultiSerialTool.Models.Localization;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 一个 MQTT 主题过滤器（订阅项）：左侧主题列表的一行，归属于某台服务器。
/// 支持 + / # 通配，可由默认主题规则生成，也可由用户在界面上添加和删除。
/// </summary>
public sealed class MqttTopicInfo : ViewModelBase
{
    public string Topic { get; init; } = string.Empty;

    public string ServerId { get; init; } = string.Empty;

    /// <summary>来源说明（如“设备上行”），自定义主题为空</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>是否由服务器默认主题规则生成</summary>
    public bool IsDefaultRule { get; init; }

    private int _qos;
    /// <summary>订阅 QoS</summary>
    public int QoS
    {
        get => _qos;
        set
        {
            if (SetProperty(ref _qos, value))
                RaisePropertyChanged(nameof(DetailText));
        }
    }

    private int _messageCount;
    /// <summary>命中该主题过滤器的消息数</summary>
    public int MessageCount
    {
        get => _messageCount;
        set
        {
            if (SetProperty(ref _messageCount, value))
            {
                RaisePropertyChanged(nameof(CountText));
                RaisePropertyChanged(nameof(DetailText));
            }
        }
    }

    public bool HasRetained { get; init; }

    /// <summary>列表右侧的消息数</summary>
    public string CountText => MessageCount.ToString();

    /// <summary>列表第二行：来源说明 + QoS + 消息数</summary>
    public string DetailText
    {
        get
        {
            string basic = $"{Loc.T("QoS {0}", QoS)} · {Loc.T("{0} 条", MessageCount)}";
            return string.IsNullOrWhiteSpace(Description) ? basic : $"{Description} · {basic}";
        }
    }
}
