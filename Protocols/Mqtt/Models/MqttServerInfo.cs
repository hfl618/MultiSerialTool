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

    /// <summary>主题模板自定义变量（名称不区分大小写），如 productKey=abc123</summary>
    public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);

    private string _deviceIdPlaceholder = "deviceId";
    /// <summary>主题模板中代表设备 ID 的占位符名称，默认 deviceId；可为任意占位符名如 deviceName</summary>
    public string DeviceIdPlaceholder
    {
        get => _deviceIdPlaceholder;
        set => SetProperty(ref _deviceIdPlaceholder,
            string.IsNullOrWhiteSpace(value) ? "deviceId" : value.Trim());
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

    private static readonly Regex PlaceholderRegex = new(@"\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

    /// <summary>校验占位符名称：字母或下划线开头，只含字母、数字、下划线</summary>
    public static bool IsValidPlaceholderName(string? name)
        => !string.IsNullOrEmpty(name) && Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$");

    /// <summary>
    /// 校验主题模板：非空、花括号配对、占位符名合法、字面量不含空白与 + / #。
    /// 不要求必须包含 deviceId 或 topic。
    /// </summary>
    public static bool TryValidateTemplate(string? template, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(template))
        {
            error = Loc.T("主题模板不能为空");
            return false;
        }

        string text = template.Trim();
        int index = 0;
        while (index < text.Length)
        {
            char c = text[index];
            if (c == '{')
            {
                int close = text.IndexOf('}', index + 1);
                if (close < 0)
                {
                    error = Loc.T("主题模板花括号未闭合");
                    return false;
                }

                string name = text[(index + 1)..close];
                if (!IsValidPlaceholderName(name))
                {
                    error = Loc.T("占位符名称只能包含字母、数字和下划线，且不能以数字开头：{0}", name);
                    return false;
                }

                index = close + 1;
            }
            else if (c == '}')
            {
                error = Loc.T("主题模板花括号未闭合");
                return false;
            }
            else
            {
                if (char.IsWhiteSpace(c))
                {
                    error = Loc.T("主题模板不能包含空格");
                    return false;
                }

                if (c is '+' or '#')
                {
                    error = Loc.T("主题模板字面量不能包含 + 或 #");
                    return false;
                }

                index++;
            }
        }

        return true;
    }

    /// <summary>按主题模板生成指定型号设备的某个主题；未解析的占位符替换为空</summary>
    public string BuildTopic(string? model, string deviceId, string topicName)
    {
        string resolvedModel = !string.IsNullOrWhiteSpace(model) ? model : DefaultModel;
        return PlaceholderRegex.Replace(TopicTemplate, match =>
            ResolvePlaceholder(match.Groups[1].Value, resolvedModel, deviceId, topicName));
    }

    private string ResolvePlaceholder(string name, string resolvedModel, string deviceId, string topicName)
    {
        if (string.Equals(name, "model", StringComparison.OrdinalIgnoreCase))
            return resolvedModel;
        if (string.Equals(name, "deviceId", StringComparison.OrdinalIgnoreCase))
            return deviceId;
        if (string.Equals(name, DeviceIdPlaceholder, StringComparison.OrdinalIgnoreCase))
            return deviceId;
        if (string.Equals(name, "topic", StringComparison.OrdinalIgnoreCase))
            return topicName;
        return Vars.TryGetValue(name, out string? value) ? value : string.Empty;
    }

    /// <summary>按设备自身型号与设备 ID 生成主题</summary>
    public string BuildTopic(MqttDeviceInfo device, string topicName)
        => BuildTopic(device.Model, device.DeviceId, topicName);

    /// <summary>把实际主题按主题模板反向拆成各占位符捕获值，同名占位符必须内容一致</summary>
    public bool TryParseTopic(string topic, out Dictionary<string, string> captures)
    {
        captures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(topic) || string.IsNullOrWhiteSpace(TopicTemplate))
            return false;

        string template = TopicTemplate.Trim();
        var pattern = new StringBuilder("^");
        var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int index = 0;

        while (index < template.Length)
        {
            int open = template.IndexOf('{', index);
            int strayClose = template.IndexOf('}', index);
            if (strayClose >= 0 && (open < 0 || strayClose < open))
            {
                pattern.Append(Regex.Escape(template[index..(strayClose + 1)]));
                index = strayClose + 1;
                continue;
            }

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
            if (!IsValidPlaceholderName(placeholder))
            {
                pattern.Append(Regex.Escape(template[open..(close + 1)]));
            }
            else if (groups.TryGetValue(placeholder, out int existing))
            {
                pattern.Append($@"\k<g{existing}>");
            }
            else
            {
                int id = groups.Count;
                groups[placeholder] = id;
                // topic 允许包含 /（规则名可以是多段路径），其余占位符只匹配单层
                string body = string.Equals(placeholder, "topic", StringComparison.OrdinalIgnoreCase)
                    ? ".+?"
                    : "[^/]+";
                pattern.Append($"(?<g{id}>{body})");
            }

            index = close + 1;
        }

        pattern.Append('$');

        Match match = Regex.Match(topic, pattern.ToString());
        if (!match.Success)
            return false;

        foreach (var (name, id) in groups)
            captures[name] = match.Groups[$"g{id}"].Value;
        return true;
    }

    /// <summary>从捕获结果取设备 ID：优先 DeviceIdPlaceholder 指定占位符，回退 deviceId</summary>
    public bool TryGetDeviceId(IReadOnlyDictionary<string, string> captures, out string deviceId)
    {
        deviceId = string.Empty;
        string key = string.IsNullOrWhiteSpace(DeviceIdPlaceholder) ? "deviceId" : DeviceIdPlaceholder;
        if (captures.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
        {
            deviceId = value;
            return true;
        }

        if (!string.Equals(key, "deviceId", StringComparison.OrdinalIgnoreCase) &&
            captures.TryGetValue("deviceId", out string? fallback) && !string.IsNullOrWhiteSpace(fallback))
        {
            deviceId = fallback;
            return true;
        }

        return false;
    }

    /// <summary>兼容旧调用：拆出型号、设备 ID 与主题名</summary>
    public bool TryParseTopic(string topic, out string model, out string deviceId, out string topicName)
    {
        model = string.Empty;
        deviceId = string.Empty;
        topicName = string.Empty;
        if (!TryParseTopic(topic, out Dictionary<string, string> captures))
            return false;

        if (captures.TryGetValue("model", out string? parsedModel))
            model = parsedModel;
        TryGetDeviceId(captures, out deviceId);
        if (deviceId.Length == 0 && captures.TryGetValue("deviceId", out string? fallbackId))
            deviceId = fallbackId;
        if (captures.TryGetValue("topic", out string? parsedTopic))
            topicName = parsedTopic;
        return true;
    }
}
