using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using MultiSerialTool.Commands;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services.Storage;
using MultiSerialTool.Shared;
using MultiSerialTool.Shared.Find;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 右侧工作区 ViewModel：日志 + 发送区 + 规则页 + 图表。
/// 三个左侧列表的点击都只是改变过滤范围，日志始终来自当前选中服务器的消息池。
/// </summary>
public sealed class MqttWorkspaceViewModel : ViewModelBase
{
    private readonly MqttViewModel _owner;

    /// <summary>当前范围内可见的消息（与服务器消息池同上限，避免长期运行无限累积）</summary>
    public ObservableCollection<MqttLogEntry> LogEntries { get; } =
        new BoundedObservableCollection<MqttLogEntry>(MqttServerInfo.MaxMessages);

    /// <summary>当前设备的主题下拉选项；不在列表中的主题可直接在输入框手动填写</summary>
    public ObservableCollection<MqttDeviceTopicOption> DeviceTopicOptions { get; } = new();

    /// <summary>当前服务器的图表可选设备（与串口 ChartView 的数据源属性同名）</summary>
    public ObservableCollection<MqttChartDevice> AvailableDevices { get; } = new();

    // 设备 ChartKey → 规则文件 charts 节解析出的图表解析规则；无规则时不加入
    private readonly Dictionary<string, List<MqttChartRule>> _chartRulesByDevice =
        new(StringComparer.OrdinalIgnoreCase);

    private MqttChartDevice? _chartSelectedDevice;
    /// <summary>图表当前解析的设备；由左侧选中设备跟随，也可在图表页下拉临时切换</summary>
    public MqttChartDevice? ChartSelectedDevice
    {
        get => _chartSelectedDevice;
        set
        {
            if (SetProperty(ref _chartSelectedDevice, value))
                RaisePropertyChanged(nameof(ChartLogGroups));
        }
    }

    /// <summary>图表当前数据源的归组集合</summary>
    public ObservableCollection<ReportGroup>? ChartLogGroups => _chartSelectedDevice?.LogGroups;

    public System.Windows.Media.Brush TxColor { get; } = System.Windows.Media.Brushes.Black;

    public System.Windows.Media.Brush RxColor { get; } = new System.Windows.Media.SolidColorBrush(
        System.Windows.Media.Color.FromRgb(0x1A, 0x72, 0xBB));

    private string _scopeTitle = string.Empty;
    /// <summary>当前范围标题，如“产线 EMQX › 设备 07758E2B”</summary>
    public string ScopeTitle
    {
        get => _scopeTitle;
        private set
        {
            if (SetProperty(ref _scopeTitle, value))
                RaisePropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>底部状态栏文本</summary>
    public string StatusText => Loc.T("{0} · 共 {1} 条消息", ScopeTitle, LogEntries.Count);

    private string _sendError = string.Empty;
    /// <summary>最近一次发送失败原因，空表示无错误</summary>
    public string SendError
    {
        get => _sendError;
        private set => SetProperty(ref _sendError, value ?? string.Empty);
    }

    private string _sendTopic = string.Empty;
    /// <summary>发送主题；选中设备/主题时自动带出，也可手动修改</summary>
    public string SendTopic
    {
        get => _sendTopic;
        set => SetProperty(ref _sendTopic, value ?? string.Empty);
    }

    private string _sendPayload = string.Empty;
    /// <summary>发送载荷草稿</summary>
    public string SendPayload
    {
        get => _sendPayload;
        set => SetProperty(ref _sendPayload, value ?? string.Empty);
    }

    private int _sendQos = 1;
    /// <summary>发送 QoS（0/1/2）</summary>
    public int SendQos
    {
        get => _sendQos;
        set => SetProperty(ref _sendQos, Math.Clamp(value, 0, 2));
    }

    /// <summary>QoS 下拉选项</summary>
    public int[] QosOptions { get; } = { 0, 1, 2 };

    private bool _sendRetain;
    /// <summary>发送时是否设置 Retain 标志</summary>
    public bool SendRetain
    {
        get => _sendRetain;
        set => SetProperty(ref _sendRetain, value);
    }

    private bool _sendHex;
    /// <summary>发送载荷是否按 HEX 解析（空格/分隔符忽略）</summary>
    public bool SendHex
    {
        get => _sendHex;
        set => SetProperty(ref _sendHex, value);
    }

    private readonly WorkspaceState _workspaceState;

    private bool _isHexDisplay;
    /// <summary>日志载荷是否以 HEX 显示（复制与查找同样跟随此视图）</summary>
    public bool IsHexDisplay
    {
        get => _isHexDisplay;
        set
        {
            if (SetProperty(ref _isHexDisplay, value))
            {
                _workspaceState.MqttIsHexDisplay = value;
                _workspaceState.Save();
            }
        }
    }

    private string _findHighlightQuery = string.Empty;
    /// <summary>当前查找表达式原文，供日志高亮使用；为空表示不高亮</summary>
    public string FindHighlightQuery
    {
        get => _findHighlightQuery;
        set => SetProperty(ref _findHighlightQuery, value ?? string.Empty);
    }

    private FindMatchMode _findHighlightMode = FindMatchMode.Contains;
    /// <summary>当前查找的匹配方式，日志高亮与查找判定保持一致</summary>
    public FindMatchMode FindHighlightMode
    {
        get => _findHighlightMode;
        set => SetProperty(ref _findHighlightMode, value);
    }

    private bool _findHighlightMatchCase;
    /// <summary>当前查找是否区分大小写，影响高亮区间</summary>
    public bool FindHighlightMatchCase
    {
        get => _findHighlightMatchCase;
        set => SetProperty(ref _findHighlightMatchCase, value);
    }

    public RelayCommand SendCommand { get; }

    /// <summary>规则页 ViewModel：默认主题规则、快捷命令、文件规则</summary>
    public MqttRuleEditorViewModel Rules { get; }

    private bool _sidePaneOpen;
    /// <summary>日志页左侧快捷命令侧边栏是否展开（默认收起，只留把手）</summary>
    public bool SidePaneOpen
    {
        get => _sidePaneOpen;
        set => SetProperty(ref _sidePaneOpen, value);
    }

    private double _sidePaneWidth = 240;
    /// <summary>侧边栏展开宽度（180–360）</summary>
    public double SidePaneWidth
    {
        get => _sidePaneWidth;
        set
        {
            double clamped = Math.Clamp(value, 180, 360);
            SetProperty(ref _sidePaneWidth, clamped);
        }
    }

    /// <summary>切换快捷命令侧边栏开合</summary>
    public RelayCommand TogglePaneCommand { get; }

    /// <summary>清除主题/设备选择，回到当前服务器的全部消息</summary>
    public RelayCommand ShowAllCommand { get; }

    public MqttWorkspaceViewModel(MqttViewModel owner)
    {
        _owner = owner;
        _workspaceState = WorkspaceState.Load();
        _isHexDisplay = _workspaceState.MqttIsHexDisplay;
        Rules = new MqttRuleEditorViewModel(owner);
        SendCommand = new RelayCommand(Send);
        ShowAllCommand = new RelayCommand(owner.ShowAllMessages);
        TogglePaneCommand = new RelayCommand(() => SidePaneOpen = !SidePaneOpen);
    }

    private MqttServerInfo? _lastRefreshedServer;

    /// <summary>按当前选择范围重建可见日志；preserveSendTopic 用于自动刷新时保留正在编辑的主题</summary>
    public void Refresh(bool preserveSendTopic = false, string? preferredChartKey = null)
    {
        var server = _owner.SelectedServer;
        // 清空 DeviceTopicOptions 时绑定可能把可编辑下拉框的 Text 回写成空，先记下当前主题
        string previousSendTopic = SendTopic;
        LogEntries.Clear();
        DeviceTopicOptions.Clear();

        if (server is null)
        {
            ScopeTitle = Loc.T("未选择服务器");
            SendTopic = string.Empty;
            _lastRefreshedServer = null;
            RefreshChartDevices(null, preferredChartKey);
            Rules.RefreshContext();
            RaisePropertyChanged(nameof(StatusText));
            return;
        }

        IEnumerable<MqttLogEntry> source = server.Messages;
        string scopeTitle;
        string sendTopic = server.LastSendTopic;

        switch (_owner.ScopeKind)
        {
            case MqttScopeKind.Topic when _owner.SelectedTopic is { } topic:
                scopeTitle = Loc.T("{0} › 主题 {1}", server.Name, topic.Topic);
                source = source.Where(m => MqttTopicFilter.Matches(topic.Topic, m.Topic));
                // 通配过滤器不能作为发布主题，回落到最近一次发送的主题
                sendTopic = topic.Topic.Contains('+') || topic.Topic.Contains('#')
                    ? server.LastSendTopic
                    : topic.Topic;
                break;

            case MqttScopeKind.Device when _owner.SelectedDevice is { } device:
                scopeTitle = Loc.T("{0} › 设备 {1}", server.Name, device.DeviceId);
                source = source.Where(m => string.Equals(m.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
                sendTopic = device.DownlinkTopic;
                foreach (var rule in server.TopicRules)
                {
                    string deviceTopic = MqttViewModel.ResolveRuleTopic(server, device, rule);
                    DeviceTopicOptions.Add(new MqttDeviceTopicOption
                    {
                        Topic = deviceTopic,
                        // 下拉只显示“方向 · 主题名”，避免和完整路径里的同名后缀重复
                        Display = $"{rule.DirectionText} · {rule.Name}"
                    });
                }
                break;

            default:
                scopeTitle = Loc.T("{0} › 全部主题", server.Name);
                break;
        }

        foreach (var entry in source.OrderBy(e => e.Time))
            LogEntries.Add(entry);

        ScopeTitle = scopeTitle;
        if (preserveSendTopic)
        {
            if (string.IsNullOrWhiteSpace(previousSendTopic) && sendTopic.Length > 0)
                SendTopic = sendTopic;
            else
                SendTopic = previousSendTopic;
        }
        else if (string.IsNullOrEmpty(sendTopic) &&
                 ReferenceEquals(server, _lastRefreshedServer) &&
                 !string.IsNullOrWhiteSpace(previousSendTopic))
        {
            // 没有最近发送记录时保留当前主题，避免点“全部消息”后发送主题变空
            SendTopic = previousSendTopic;
        }
        else
        {
            SendTopic = sendTopic;
        }
        _lastRefreshedServer = server;
        RefreshChartDevices(server, preferredChartKey);
        Rules.RefreshContext();
        RaisePropertyChanged(nameof(StatusText));
    }

    /// <summary>
    /// 为当前服务器重新生成图表数据源：每台设备一组，优先按设备规则文件 charts 节的
    /// 解析规则取值；没有规则时沿用把载荷扁平化成“字段: 值”文本的兼容路径。
    /// </summary>
    private void RefreshChartDevices(MqttServerInfo? server, string? preferredChartKey = null)
    {
        string? previousKey = preferredChartKey ?? _chartSelectedDevice?.ChartKey;
        ChartSelectedDevice = null;
        AvailableDevices.Clear();
        _chartRulesByDevice.Clear();

        if (server is null)
            return;

        foreach (var device in server.Devices)
        {
            var rules = LoadChartRules(server, device);
            var chartDevice = CreateChartDevice(server, device, rules);
            AppendChartHistory(server, chartDevice, device.DeviceId, rules);
            AvailableDevices.Add(chartDevice);
        }

        string? wantedKey = preferredChartKey ??
            (_owner.SelectedDevice is { } selected
                ? BuildChartKey(server, selected.DeviceId)
                : previousKey);

        ChartSelectedDevice =
            AvailableDevices.FirstOrDefault(d => string.Equals(d.ChartKey, wantedKey, StringComparison.Ordinal))
            ?? AvailableDevices.FirstOrDefault();
    }

    /// <summary>
    /// 新发现设备时只增量补建该设备的图表数据源：仅读取该设备的规则文件并回放它的历史消息，
    /// 不在每条新设备消息到达时重建全部设备、重复读取所有规则文件。
    /// </summary>
    public void AddChartDevice(MqttServerInfo server, MqttDeviceInfo device)
    {
        if (!ReferenceEquals(server, _owner.SelectedServer))
            return;

        string chartKey = BuildChartKey(server, device.DeviceId);
        if (FindChartDevice(chartKey) is not null)
            return;

        var rules = LoadChartRules(server, device);
        var chartDevice = CreateChartDevice(server, device, rules);
        AppendChartHistory(server, chartDevice, device.DeviceId, rules);
        AvailableDevices.Add(chartDevice);

        if (ChartSelectedDevice is null)
            ChartSelectedDevice = AvailableDevices[0];
    }

    private static string BuildChartKey(MqttServerInfo server, string deviceId)
        => $"mqtt:{server.Id}:{deviceId}";

    /// <summary>
    /// 把回放文件解析出的归组写入回放设备的图表数据源。
    /// 替换模式先刷新数据源清掉旧曲线，再追加新归组；追加模式直接累加。
    /// </summary>
    public void ApplyReplayGroups(MqttServerInfo server, MqttDeviceInfo device,
                                  IReadOnlyList<ReportGroup> groups, bool replace)
    {
        if (!ReferenceEquals(server, _owner.SelectedServer))
            return;

        string key = BuildChartKey(server, device.DeviceId);
        if (replace || FindChartDevice(key) is null)
            Refresh(preserveSendTopic: true, preferredChartKey: key);

        var chartDevice = FindChartDevice(key);
        if (chartDevice is null)
            return;

        foreach (var group in groups)
            chartDevice.LogGroups.Add(group);

        if (!ReferenceEquals(ChartSelectedDevice, chartDevice))
            ChartSelectedDevice = chartDevice;
    }

    private MqttChartDevice? FindChartDevice(string chartKey)
        => AvailableDevices.FirstOrDefault(d =>
            string.Equals(d.ChartKey, chartKey, StringComparison.OrdinalIgnoreCase));

    private List<MqttChartRule> LoadChartRules(MqttServerInfo server, MqttDeviceInfo device)
    {
        var rules = MqttRuleStore.Load(server, device).Charts
            ?.Where(r => r.Fields is { Count: > 0 })
            .ToList() ?? new List<MqttChartRule>();
        if (rules.Count > 0)
            _chartRulesByDevice[BuildChartKey(server, device.DeviceId)] = rules;
        return rules;
    }

    private static MqttChartDevice CreateChartDevice(
        MqttServerInfo server, MqttDeviceInfo device, List<MqttChartRule> rules) => new()
    {
        ChartKey = BuildChartKey(server, device.DeviceId),
        ServerId = server.Id,
        DeviceId = device.DeviceId,
        DisplayName = device.DeviceId,
        RuleText = rules.Count > 0 ? MqttPayloadParser.BuildRuleText(rules) : string.Empty
    };

    private void AppendChartHistory(MqttServerInfo server, MqttChartDevice chartDevice,
                                    string deviceId, List<MqttChartRule> rules)
    {
        foreach (var entry in server.Messages
                     .Where(m => !m.IsTx &&
                                 string.Equals(m.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(m => m.Time))
        {
            var group = BuildChartGroup(server, entry, rules);
            if (group is not null)
                chartDevice.LogGroups.Add(group);
        }
    }

    /// <summary>
    /// 把粘贴模板解析出的图表规则写入设备规则文件并刷新图表数据源。
    /// append=true 时按图表名称合并（同名替换），否则整体替换 charts 节。
    /// </summary>
    public bool TrySaveChartRules(
        MqttChartDevice device, IReadOnlyList<MqttChartRule> rules, bool append, out string error)
    {
        error = string.Empty;
        if (rules is not { Count: > 0 })
        {
            error = Loc.T("没有可保存的图表解析规则");
            return false;
        }

        var server = _owner.SelectedServer;
        if (server is null || !string.Equals(server.Id, device.ServerId, StringComparison.Ordinal))
        {
            error = Loc.T("未选择服务器");
            return false;
        }

        var deviceInfo = server.Devices.FirstOrDefault(d =>
            string.Equals(d.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
        if (deviceInfo is null)
        {
            error = Loc.T("未找到图表数据源设备");
            return false;
        }

        var file = MqttRuleStore.Load(server, deviceInfo);
        file.Charts ??= new List<MqttChartRule>();
        if (append)
        {
            foreach (var rule in rules)
            {
                var copy = MqttRuleStore.Clone(rule);
                int index = file.Charts.FindIndex(c =>
                    string.Equals(c.Chart, copy.Chart, StringComparison.Ordinal));
                if (index >= 0)
                    file.Charts[index] = copy;
                else
                    file.Charts.Add(copy);
            }
        }
        else
        {
            file.Charts = rules.Select(MqttRuleStore.Clone).ToList();
        }

        MqttRuleStore.Save(server, deviceInfo, file);
        Rules.ReloadCharts(server, deviceInfo);
        Refresh(preserveSendTopic: true, preferredChartKey: device.ChartKey);
        return true;
    }

    private static ReportGroup? BuildChartGroup(
        MqttServerInfo? server, MqttLogEntry entry, IReadOnlyList<MqttChartRule>? rules)
    {
        string text;
        if (rules is { Count: > 0 })
        {
            string topicName = server is not null &&
                               server.TryParseTopic(entry.Topic, out _, out _, out string parsedTopic)
                ? parsedTopic : string.Empty;
            text = MqttPayloadParser.BuildChartText(
                rules, topicName, entry.Topic, entry.Payload, entry.PayloadBytes);
            if (text.Length == 0)
                return null;
        }
        else
        {
            text = FlattenPayload(entry.Payload);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var group = new ReportGroup { Time = entry.Time };
        group.Add(new SerialRawChunk
        {
            Time = entry.Time,
            Kind = RxUnitKind.TextLine,
            Bytes = bytes
        });
        return group;
    }

    /// <summary>JSON 载荷平铺为一行 “字段: 值/字段: 值”，与串口图表规则的字段正则口径一致</summary>
    private static string FlattenPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return string.Empty;

        string trimmed = payload.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var parts = new List<string>();
                FlattenJson(document.RootElement, string.Empty, parts);
                if (parts.Count > 0)
                    return string.Join("/", parts);
            }
            catch (JsonException)
            {
                // 非法 JSON 按原始文本处理
            }
        }

        return payload;
    }

    private static void FlattenJson(JsonElement element, string prefix, List<string> parts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    string name = prefix.Length == 0 ? property.Name : $"{prefix}_{property.Name}";
                    FlattenJson(property.Value, name, parts);
                }
                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (var item in element.EnumerateArray())
                    FlattenJson(item, $"{prefix}_{index++}", parts);
                break;

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                parts.Add($"{prefix}: {element.GetRawText()}");
                break;

            case JsonValueKind.String:
                parts.Add($"{prefix}: {element.GetString()}");
                break;
        }
    }

    /// <summary>
    /// 增量追加一条新消息：命中当前范围时插入日志，RX 消息同步追加到图表数据源；
    /// 首次出现的新设备需要重建数据源，此时退回整体刷新。
    /// </summary>
    public void AppendEntry(MqttServerInfo server, MqttLogEntry entry)
    {
        if (!ReferenceEquals(server, _owner.SelectedServer))
            return;

        if (!entry.IsTx)
        {
            string chartKey = BuildChartKey(server, entry.DeviceId);
            var chartDevice = FindChartDevice(chartKey);

            if (chartDevice is null && !string.IsNullOrWhiteSpace(entry.DeviceId))
            {
                var knownDevice = server.Devices.FirstOrDefault(d =>
                    string.Equals(d.DeviceId, entry.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (knownDevice is not null)
                {
                    // 兜底：新设备未在消息入口登记时补建；server.Messages 已含本条，不重复追加图表组
                    AddChartDevice(server, knownDevice);
                    if (MatchesScope(entry))
                    {
                        InsertLogEntry(entry);
                        RaisePropertyChanged(nameof(StatusText));
                    }
                    return;
                }
            }

            if (!MatchesScope(entry))
                return;

            InsertLogEntry(entry);
            _chartRulesByDevice.TryGetValue(chartKey, out var rules);
            var group = BuildChartGroup(server, entry, rules);
            if (group is not null)
                chartDevice?.LogGroups.Add(group);
            RaisePropertyChanged(nameof(StatusText));
            return;
        }

        if (!MatchesScope(entry))
            return;

        InsertLogEntry(entry);
        RaisePropertyChanged(nameof(StatusText));
    }

    private bool MatchesScope(MqttLogEntry entry) => _owner.ScopeKind switch
    {
        MqttScopeKind.Topic when _owner.SelectedTopic is { } topic
            => MqttTopicFilter.Matches(topic.Topic, entry.Topic),
        MqttScopeKind.Device when _owner.SelectedDevice is { } device
            => string.Equals(device.DeviceId, entry.DeviceId, StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    private void InsertLogEntry(MqttLogEntry entry)
    {
        int index = LogEntries.Count;
        while (index > 0 && LogEntries[index - 1].Time > entry.Time)
            index--;
        LogEntries.Insert(index, entry);
    }

    private async void Send()
    {
        var server = _owner.SelectedServer;
        if (server is null)
            return;

        string topic = SendTopic.Trim();
        string payload = SendPayload;
        if (topic.Length == 0 || payload.Length == 0)
            return;

        SendError = string.Empty;
        byte[] bytes;
        if (SendHex)
        {
            if (!MqttViewModel.TryParseHexPayload(payload, out bytes))
            {
                SendError = Loc.T("HEX 载荷格式无效");
                return;
            }
        }
        else
        {
            bytes = Encoding.UTF8.GetBytes(payload);
        }

        var (ok, error) = await _owner.PublishAsync(server, topic, bytes, SendQos, SendRetain,
            ResolveDeviceId(server, topic), payload);
        if (!ok)
        {
            SendError = error;
            return;
        }

        SendPayload = string.Empty;
    }

    private string ResolveDeviceId(MqttServerInfo server, string topic)
    {
        if (_owner.ScopeKind == MqttScopeKind.Device && _owner.SelectedDevice is { } selected)
            return selected.DeviceId;

        var device = server.Devices.FirstOrDefault(d =>
            string.Equals(d.DownlinkTopic, topic, StringComparison.Ordinal) ||
            string.Equals(d.UplinkTopic, topic, StringComparison.Ordinal));
        return device?.DeviceId ?? string.Empty;
    }
}
