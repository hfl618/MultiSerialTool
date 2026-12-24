using MultiSerialTool.Models.Localization;
using MultiSerialTool.Shared;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 一台连接设备（逻辑设备）：左侧连接设备列表的一行，归属于某台服务器。
/// 状态用于区分在线（绿）、离线（灰）、异常（红）。
/// </summary>
public sealed class MqttDeviceInfo : ViewModelBase
{
    public string DeviceId { get; init; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string ServerId { get; init; } = string.Empty;

    /// <summary>设备型号（如 scb、ctb501），用于主题模板中的 {model}；空则取服务器默认型号</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>设备上行主题（用于路由）</summary>
    public string UplinkTopic { get; set; } = string.Empty;

    /// <summary>设备下行主题（用于发送）</summary>
    public string DownlinkTopic { get; set; } = string.Empty;

    /// <summary>绑定的自定义解析规则名，空表示不解析</summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>来源：auto=自动发现，import=自定义导入</summary>
    public string Source { get; init; } = "auto";

    private DeviceState _state = DeviceState.Disconnected;
    /// <summary>设备状态：Connected=在线，Disconnected=离线，Error=异常</summary>
    public DeviceState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                RaisePropertyChanged(nameof(StateText));
                RaisePropertyChanged(nameof(StatusText));
            }
        }
    }

    private string? _errorMessage;
    /// <summary>异常原因；设备行提示使用</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
                RaisePropertyChanged(nameof(StatusText));
        }
    }

    private DateTime? _lastSeen;
    public DateTime? LastSeen
    {
        get => _lastSeen;
        set
        {
            if (SetProperty(ref _lastSeen, value))
                RaisePropertyChanged(nameof(LastSeenText));
        }
    }

    private int _messageCount;
    /// <summary>该设备的消息数</summary>
    public int MessageCount
    {
        get => _messageCount;
        set
        {
            if (SetProperty(ref _messageCount, value))
                RaisePropertyChanged(nameof(StatusText));
        }
    }

    public string StateText => State switch
    {
        DeviceState.Connected => Loc.T("在线"),
        DeviceState.Connecting => Loc.T("连接中"),
        DeviceState.Error => Loc.T("异常"),
        _ => Loc.T("离线")
    };

    public string SourceText => Source == "import" ? Loc.T("导入") : Loc.T("自动");

    public string RuleDisplay => string.IsNullOrWhiteSpace(RuleName) ? Loc.T("无规则") : RuleName;

    public string LastSeenText => LastSeen is { } time ? time.ToString("HH:mm:ss") : "--";

    /// <summary>行状态提示</summary>
    public string StatusText => State == DeviceState.Error && !string.IsNullOrWhiteSpace(ErrorMessage)
        ? $"{StateText}：{ErrorMessage}"
        : $"{StateText}，{MessageCount} 条消息";
}
