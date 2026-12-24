using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Shared;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 一台 MQTT 服务器（Broker 会话）：左侧服务器列表的一行。
/// 支持自定义地址、端口、主题模板和默认主题规则；主题、设备、消息都归属于服务器，服务器之间互不混用。
/// </summary>
public sealed class MqttServerInfo : ViewModelBase
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value ?? string.Empty);
    }

    private string _host = string.Empty;
    public string Host
    {
        get => _host;
        set
        {
            if (SetProperty(ref _host, value ?? string.Empty))
                RaisePropertyChanged(nameof(Address));
        }
    }

    private int _port = 1883;
    public int Port
    {
        get => _port;
        set
        {
            if (SetProperty(ref _port, value))
                RaisePropertyChanged(nameof(Address));
        }
    }

    private string _topicTemplate = MqttDefaultTopics.DefaultTemplate;
    /// <summary>设备主题模板，支持 {model}、{deviceId}、{topic} 占位符</summary>
    public string TopicTemplate
    {
        get => _topicTemplate;
        set => SetProperty(ref _topicTemplate,
            string.IsNullOrWhiteSpace(value) ? MqttDefaultTopics.DefaultTemplate : value);
    }

    private string _defaultModel = string.Empty;
    /// <summary>该服务器默认设备型号（如 scb），用于主题模板中 {model}；可为空</summary>
    public string DefaultModel
    {
        get => _defaultModel;
        set => SetProperty(ref _defaultModel, value ?? string.Empty);
    }

    private string _username = string.Empty;
    /// <summary>MQTT 连接用户名，空表示不使用用户名认证</summary>
    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value ?? string.Empty);
    }

    private string _password = string.Empty;
    /// <summary>MQTT 连接密码；落盘时由 MqttServerStore 用 DPAPI 当前用户加密</summary>
    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value ?? string.Empty);
    }

    private string _clientId = string.Empty;
    /// <summary>MQTT Client ID；留空时由连接层自动生成</summary>
    public string ClientId
    {
        get => _clientId;
        set => SetProperty(ref _clientId, value ?? string.Empty);
    }

    private string _lastSendTopic = string.Empty;
    /// <summary>该服务器最近一次成功下发的主题，用于发送区默认带出</summary>
    public string LastSendTopic
    {
        get => _lastSendTopic;
        set => SetProperty(ref _lastSendTopic, value ?? string.Empty);
    }

    private DeviceState _state = DeviceState.Disconnected;
    /// <summary>连接状态：决定左侧行颜色（绿/灰/红/黄）</summary>
    public DeviceState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                RaisePropertyChanged(nameof(StatusShortText));
                RaisePropertyChanged(nameof(StatusText));
            }
        }
    }

    private string? _errorMessage;
    /// <summary>最近一次连接错误，正常时为 null</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                RaisePropertyChanged(nameof(StatusShortText));
                RaisePropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>地址显示文本</summary>
    public string Address => string.IsNullOrWhiteSpace(Host) ? string.Empty : $"{Host}:{Port}";

    /// <summary>列表第二行用的短状态文本</summary>
    public string StatusShortText => State switch
    {
        DeviceState.Connected => Loc.T("已连接"),
        DeviceState.Connecting => Loc.T("连接中"),
        DeviceState.Error => Loc.T("异常"),
        _ => Loc.T("未连接")
    };

    /// <summary>完整状态文本，错误时带原因</summary>
    public string StatusText => State switch
    {
        DeviceState.Connected => Loc.T("已连接"),
        DeviceState.Connecting => Loc.T("连接中"),
        DeviceState.Error => Loc.T("异常：{0}", ErrorMessage ?? string.Empty),
        _ => Loc.T("未连接")
    };

    /// <summary>当前服务器下可读取的主题过滤器（默认规则生成 + 用户自定义）</summary>
    public ObservableCollection<MqttTopicInfo> Topics { get; } = new();

    /// <summary>当前服务器下自动发现或导入的设备</summary>
    public ObservableCollection<MqttDeviceInfo> Devices { get; } = new();

    /// <summary>默认主题规则（主题名 + 方向）</summary>
    public ObservableCollection<MqttTopicRule> TopicRules { get; } = new();

    /// <summary>单服务器内存消息池上限，超出后丢弃最旧消息</summary>
    public const int MaxMessages = 5000;

    /// <summary>当前服务器的消息池，服务器/主题/设备三个入口都从这里过滤</summary>
    public BoundedObservableCollection<MqttLogEntry> Messages { get; } = new(MaxMessages);

    /// <summary>按主题模板生成指定型号设备的某个主题</summary>
    public string BuildTopic(string? model, string deviceId, string topicName)
    {
        string resolvedModel = !string.IsNullOrWhiteSpace(model) ? model : DefaultModel;
        return TopicTemplate
            .Replace("{model}", resolvedModel)
            .Replace("{deviceId}", deviceId)
            .Replace("{topic}", topicName);
    }

    /// <summary>按设备自身型号与设备 ID 生成主题</summary>
    public string BuildTopic(MqttDeviceInfo device, string topicName)
        => BuildTopic(device.Model, device.DeviceId, topicName);

    /// <summary>按型号生成一条通配订阅过滤器，如 /scb/+/#；未设置默认型号时型号段用 + 通配</summary>
    public string BuildModelFilter()
    {
        string model = string.IsNullOrWhiteSpace(DefaultModel) ? "+" : DefaultModel;
        return TopicTemplate
            .Replace("{model}", model)
            .Replace("{deviceId}", "+")
            .Replace("{topic}", "#");
    }

    /// <summary>把实际主题按主题模板反向拆出型号、设备 ID 与主题名；不匹配返回 false</summary>
    public bool TryParseTopic(string topic, out string model, out string deviceId, out string topicName)
    {
        model = string.Empty;
        deviceId = string.Empty;
        topicName = string.Empty;

        if (string.IsNullOrEmpty(topic) || string.IsNullOrWhiteSpace(TopicTemplate))
            return false;

        string template = TopicTemplate.Trim();
        var pattern = new StringBuilder("^");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        while (index < template.Length)
        {
            int open = template.IndexOf('{', index);
            if (open < 0)
            {
                pattern.Append(Regex.Escape(template[index..]));
                break;
            }

            if (open > index)
                pattern.Append(Regex.Escape(template[index..open]));

            int close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                pattern.Append(Regex.Escape(template[open..]));
                break;
            }

            string placeholder = template[(open + 1)..close];
            string? group = placeholder is "model" or "deviceId" or "topic" ? placeholder : null;
            if (group is null || !seen.Add(group))
                pattern.Append(Regex.Escape(template[open..(close + 1)]));
            else
                pattern.Append($"(?<{group}>[^/]+)");

            index = close + 1;
        }

        pattern.Append('$');

        Match match = Regex.Match(topic, pattern.ToString());
        if (!match.Success || !match.Groups["deviceId"].Success)
            return false;

        model = match.Groups["model"].Success ? match.Groups["model"].Value : string.Empty;
        deviceId = match.Groups["deviceId"].Value;
        topicName = match.Groups["topic"].Success ? match.Groups["topic"].Value : string.Empty;
        return true;
    }
}
