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

    /// <summary>来源：auto=自动发现，manual=用户指定，replay=回放设备；旧值 import 按指定处理</summary>
    public string Source { get; init; } = SourceAuto;

    public const string SourceAuto = "auto";
    public const string SourceManual = "manual";
    public const string SourceReplay = "replay";

    /// <summary>是否为回放设备：只消费导入文件，不参与实时消息匹配</summary>
    public bool IsReplay => string.Equals(Source, SourceReplay, StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为用户指定设备（含旧版 import 来源）</summary>
    public bool IsManual => string.Equals(Source, SourceManual, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(Source, "import", StringComparison.OrdinalIgnoreCase);

    private string? _ruleKey;
    /// <summary>文件规则存储键：按服务器 + 设备 ID 计算一次后缓存，避免每条消息重复清洗文件名</summary>
    public string RuleKey => _ruleKey ??= MqttRuleStore.MakeDeviceKey(ServerId, DeviceId);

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

    public string SourceText => IsReplay ? Loc.T("回放") : IsManual ? Loc.T("指定") : Loc.T("自动");

    /// <summary>设备列表小标记：指定 / 回放；自动发现为空</summary>
    public string SourceTag => IsReplay ? Loc.T("回放") : IsManual ? Loc.T("指定") : string.Empty;

    public string RuleDisplay => string.IsNullOrWhiteSpace(RuleName) ? Loc.T("无规则") : RuleName;

    public string LastSeenText => LastSeen is { } time ? time.ToString("HH:mm:ss") : "--";

    /// <summary>行状态提示</summary>
    public string StatusText => State == DeviceState.Error && !string.IsNullOrWhiteSpace(ErrorMessage)
        ? $"{StateText}：{ErrorMessage}"
        : $"{StateText}，{MessageCount} 条消息";
}
