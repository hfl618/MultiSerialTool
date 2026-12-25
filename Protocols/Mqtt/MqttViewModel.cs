using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows.Data;
using MultiSerialTool.Commands;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Services;
using MultiSerialTool.Shared;
using MultiSerialTool.ViewModels;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 页面 ViewModel：左侧三列表（服务器 / 主题 / 连接设备）与右侧工作区。
/// 服务器可新建、编辑、删除并连接真实 Broker；主题列表是当前服务器的可编辑订阅过滤器集合
/// （支持 + / # 通配），连接后按列表订阅、发布命令并接收消息。
/// </summary>
public class MqttViewModel : ProtocolViewModelBase
{
    /// <summary>已建立的服务器连接，键为服务器 Id</summary>
    private readonly Dictionary<string, MqttConnection> _connections = new();

    /// <summary>断联后自动重连任务，键为服务器 Id</summary>
    private readonly Dictionary<string, CancellationTokenSource> _reconnectCts = new();

    /// <summary>连续“刚连上就被断开”的次数，键为服务器 Id；用于识别 Client ID 冲突导致的反复重连</summary>
    private readonly Dictionary<string, int> _rapidDrops = new();

    private const int ReconnectDelayMs = 3000;
    private const int MaxReconnectAttempts = 5;
    private const int RapidDropThresholdMs = 5000;
    private const int RapidDropLimit = 2;

    private MqttServerInfo? _stateSubscribedServer;
    /// <summary>服务器列表</summary>
    public ObservableCollection<MqttServerInfo> Servers { get; } = new();

    /// <summary>当前服务器的主题过滤器列表</summary>
    public ObservableCollection<MqttTopicInfo> Topics { get; } = new();

    /// <summary>当前服务器的连接设备列表</summary>
    public ObservableCollection<MqttDeviceInfo> Devices { get; } = new();

    /// <summary>右侧工作区 ViewModel</summary>
    public MqttWorkspaceViewModel WorkspaceVm { get; }

    /// <summary>快捷命令运行器：轮询定时下发与应答等待判定</summary>
    public MqttCommandRunner CommandRunner { get; }

    /// <summary>规则文件保存后通知工作区重载：图表解析规则来自规则文件，需重建图表设备数据</summary>
    public void NotifyRuleFileSaved(MqttServerInfo server, MqttDeviceInfo device)
    {
        if (ReferenceEquals(server, SelectedServer))
            WorkspaceVm.Refresh(preserveSendTopic: true);
    }

    /// <summary>当前右侧日志范围</summary>
    public MqttScopeKind ScopeKind { get; private set; } = MqttScopeKind.Server;

    /// <summary>切换服务器时批量清空选择，避免触发多次范围切换</summary>
    private bool _syncingSelection;

    private string _newTopicText = string.Empty;
    /// <summary>主题输入框内容：支持不带通配的具体主题，或带 + / # 的过滤器</summary>
    public string NewTopicText
    {
        get => _newTopicText;
        set
        {
            if (SetProperty(ref _newTopicText, value ?? string.Empty) && _topicInputError.Length > 0)
                TopicInputError = string.Empty;
        }
    }

    private string _topicInputError = string.Empty;
    /// <summary>主题输入校验错误，空表示无错误</summary>
    public string TopicInputError
    {
        get => _topicInputError;
        private set => SetProperty(ref _topicInputError, value ?? string.Empty);
    }

    public RelayCommand AddTopicCommand { get; }
    public RelayCommand DeleteTopicCommand { get; }
    public RelayCommand AddServerCommand { get; }
    public RelayCommand EditServerCommand { get; }
    public RelayCommand DeleteServerCommand { get; }
    public RelayCommand ToggleConnectCommand { get; }
    public RelayCommand ToggleDeviceSearchCommand { get; }
    public RelayCommand SelectFirstDeviceCommand { get; }

    /// <summary>连接设备列表的过滤视图（按设备 ID/名称/下行主题查找）</summary>
    public ICollectionView DevicesView { get; }

    private bool _deviceSearchOpen;
    /// <summary>连接设备查找框是否展开</summary>
    public bool DeviceSearchOpen
    {
        get => _deviceSearchOpen;
        set
        {
            if (!SetProperty(ref _deviceSearchOpen, value))
                return;

            if (!value)
                DeviceSearchText = string.Empty;
        }
    }

    private string _deviceSearchText = string.Empty;
    /// <summary>连接设备查找关键字，空表示不过滤</summary>
    public string DeviceSearchText
    {
        get => _deviceSearchText;
        set
        {
            if (!SetProperty(ref _deviceSearchText, value ?? string.Empty))
                return;

            DevicesView.Refresh();
        }
    }

    /// <summary>连接按钮文本：已连接或正在自动重连时显示断开，其余显示连接</summary>
    public string ConnectActionText
    {
        get
        {
            if (SelectedServer is { } server && _reconnectCts.ContainsKey(server.Id))
                return Loc.T("断开");

            return SelectedServer?.State switch
            {
                DeviceState.Connected => Loc.T("断开"),
                DeviceState.Connecting => Loc.T("连接中"),
                _ => Loc.T("连接")
            };
        }
    }

    /// <summary>服务器右键菜单文本，随当前服务器连接状态切换</summary>
    public string ConnectServerMenuText => SelectedServer is { } server &&
        (_reconnectCts.ContainsKey(server.Id) || server.State == DeviceState.Connected)
        ? Loc.T("断开服务器")
        : Loc.T("连接服务器");

    private MqttServerInfo? _selectedServer;
    /// <summary>选中的服务器；切换服务器只切换右侧视图，不改变连接状态</summary>
    public MqttServerInfo? SelectedServer
    {
        get => _selectedServer;
        set
        {
            if (!SetProperty(ref _selectedServer, value))
                return;

            HookSelectedServerState();
            OnSelectedServerChanged();
            SaveServers();
        }
    }

    private void HookSelectedServerState()
    {
        if (_stateSubscribedServer is not null)
            _stateSubscribedServer.PropertyChanged -= OnSelectedServerPropertyChanged;

        _stateSubscribedServer = _selectedServer;

        if (_stateSubscribedServer is not null)
            _stateSubscribedServer.PropertyChanged += OnSelectedServerPropertyChanged;

        RaisePropertyChanged(nameof(ConnectActionText));
        RaisePropertyChanged(nameof(ConnectServerMenuText));
    }

    private void OnSelectedServerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MqttServerInfo.State))
        {
            RaisePropertyChanged(nameof(ConnectActionText));
            RaisePropertyChanged(nameof(ConnectServerMenuText));
        }
    }

    private MqttTopicInfo? _selectedTopic;
    /// <summary>选中的主题过滤器；右侧显示命中该过滤器（含通配）的全部消息</summary>
    public MqttTopicInfo? SelectedTopic
    {
        get => _selectedTopic;
        set
        {
            if (!SetProperty(ref _selectedTopic, value))
                return;

            if (_syncingSelection)
                return;

            _deviceListTopic = value;
            _topicMatchedDeviceIds = null;
            DevicesView.Refresh();

            if (value is not null)
            {
                _syncingSelection = true;
                try
                {
                    SelectedDevice = null;
                }
                finally
                {
                    _syncingSelection = false;
                }

                ScopeKind = MqttScopeKind.Topic;
            }
            else if (ScopeKind == MqttScopeKind.Topic)
            {
                ScopeKind = MqttScopeKind.Server;
            }

            WorkspaceVm.Refresh();
        }
    }

    private MqttDeviceInfo? _selectedDevice;
    /// <summary>选中的连接设备；右侧只显示该设备的消息</summary>
    public MqttDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!SetProperty(ref _selectedDevice, value))
                return;

            if (_syncingSelection)
                return;

            if (value is not null)
            {
                _syncingSelection = true;
                try
                {
                    SelectedTopic = null;
                }
                finally
                {
                    _syncingSelection = false;
                }

                ScopeKind = MqttScopeKind.Device;
            }
            else if (ScopeKind == MqttScopeKind.Device)
            {
                ScopeKind = MqttScopeKind.Server;
            }

            WorkspaceVm.Refresh();
        }
    }

    public MqttViewModel(string? serversPath = null)
    {
        _serversPath = serversPath;
        Title = "MQTT";
        CommandRunner = new MqttCommandRunner(this);
        WorkspaceVm = new MqttWorkspaceViewModel(this);
        Workspace = WorkspaceVm;

        AddTopicCommand = new RelayCommand(AddTopic);
        DeleteTopicCommand = new RelayCommand(DeleteSelectedTopic);
        AddServerCommand = new RelayCommand(AddServer);
        EditServerCommand = new RelayCommand(EditServer);
        DeleteServerCommand = new RelayCommand(DeleteServer);
        ToggleConnectCommand = new RelayCommand(ToggleConnect);
        ToggleDeviceSearchCommand = new RelayCommand(() => DeviceSearchOpen = !DeviceSearchOpen);
        SelectFirstDeviceCommand = new RelayCommand(SelectFirstDevice);
        DevicesView = CollectionViewSource.GetDefaultView(Devices);
        DevicesView.Filter = o => o is MqttDeviceInfo device && MatchesDeviceVisible(device);

        var (savedServers, selectedId) = MqttServerStore.Load(serversPath);
        foreach (var server in savedServers)
            Servers.Add(server);

        SelectedServer = Servers.FirstOrDefault(s => s.Id == selectedId) ?? Servers.FirstOrDefault();
    }

    private readonly string? _serversPath;

    /// <summary>把服务器配置（地址、认证信息、主题规则与订阅过滤器）写入磁盘</summary>
    private void SaveServers()
        => MqttServerStore.Save(Servers, SelectedServer?.Id, _serversPath);

    private bool MatchesDeviceVisible(MqttDeviceInfo device)
        => MatchesDeviceTopic(device) && MatchesDeviceSearch(device);

    /// <summary>设备列表过滤所用主题：点设备清空 SelectedTopic 时保留，避免列表跳回全部设备</summary>
    private MqttTopicInfo? _deviceListTopic;
    /// <summary>设备列表主题下通过消息命中的设备 ID 集合；懒计算，主题/服务器变化时清空</summary>
    private HashSet<string>? _topicMatchedDeviceIds;

    /// <summary>设备是否归属于选中主题：其上下行主题或已收消息主题命中主题过滤器</summary>
    private bool MatchesDeviceTopic(MqttDeviceInfo device)
    {
        if (_deviceListTopic is not { } topic)
            return true;

        string filter = topic.Topic;
        if (MqttTopicFilter.Matches(filter, device.UplinkTopic) ||
            MqttTopicFilter.Matches(filter, device.DownlinkTopic))
            return true;

        var server = SelectedServer;
        if (server is null)
            return false;

        _topicMatchedDeviceIds ??= BuildTopicMatchedDeviceIds(server, filter);
        return _topicMatchedDeviceIds.Contains(device.DeviceId);
    }

    private static HashSet<string> BuildTopicMatchedDeviceIds(MqttServerInfo server, string filter)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in server.Messages)
        {
            if (!string.IsNullOrWhiteSpace(message.DeviceId) && MqttTopicFilter.Matches(filter, message.Topic))
                ids.Add(message.DeviceId);
        }

        return ids;
    }

    private bool MatchesDeviceSearch(MqttDeviceInfo device)
    {
        string query = DeviceSearchText.Trim();
        if (query.Length == 0)
            return true;

        return device.DeviceId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.DownlinkTopic.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SelectFirstDevice()
    {
        var first = Devices.FirstOrDefault(MatchesDeviceVisible);
        if (first is not null)
            SelectedDevice = first;
    }

    /// <summary>回到当前服务器的全部消息</summary>
    public void ShowAllMessages()
    {
        _syncingSelection = true;
        try
        {
            SelectedTopic = null;
            SelectedDevice = null;
        }
        finally
        {
            _syncingSelection = false;
        }

        ScopeKind = MqttScopeKind.Server;
        ClearDeviceListTopic();
        WorkspaceVm.Refresh();
    }

    /// <summary>清除设备列表的主题过滤，显示全部设备</summary>
    private void ClearDeviceListTopic()
    {
        if (_deviceListTopic is null)
            return;

        _deviceListTopic = null;
        _topicMatchedDeviceIds = null;
        DevicesView.Refresh();
    }

    /// <summary>
    /// 解析设备主题规则对应的实际主题：uplink/downlink 规则优先用设备显式填写的上下行主题，
    /// 其余规则（或显式值为空时）按服务器主题模板生成。
    /// </summary>
    public static string ResolveRuleTopic(MqttServerInfo server, MqttDeviceInfo device, MqttTopicRule rule)
    {
        if (string.Equals(rule.Name, "downlink", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(device.DownlinkTopic))
            return device.DownlinkTopic.Trim();
        if (string.Equals(rule.Name, "uplink", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(device.UplinkTopic))
            return device.UplinkTopic.Trim();
        return server.BuildTopic(device, rule.Name);
    }

    /// <summary>
    /// 把目标/应答主题（默认主题规则名或 / 开头的完整主题）解析为实际 MQTT 主题；无法解析返回 false。
    /// </summary>
    public static bool TryResolveTopic(
        MqttServerInfo server, MqttDeviceInfo device, string? topicOrRule, out string topic)
    {
        topic = string.Empty;
        string value = topicOrRule?.Trim() ?? string.Empty;
        if (value.Length == 0)
            return false;

        var topicRule = server.TopicRules.FirstOrDefault(r =>
            string.Equals(r.Name, value, StringComparison.OrdinalIgnoreCase));
        if (topicRule is not null)
        {
            topic = ResolveRuleTopic(server, device, topicRule);
            return true;
        }

        if (value.StartsWith('/'))
        {
            topic = value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 快捷命令下发：校验启用状态与主题、编码载荷并异步发布到 Broker。
    /// 成功后返回解析后的应答主题（未配置应答为空），供运行器启动等待判定。
    /// </summary>
    public async Task<(bool Ok, string ExpectTopic, string Error)> SendCommandAsync(MqttCommandRule rule)
    {
        if (!rule.Enabled)
            return (false, string.Empty, Loc.T("命令已禁用"));

        var server = SelectedServer;
        var device = SelectedDevice;
        if (server is null)
            return (false, string.Empty, Loc.T("请先选择服务器"));

        if (device is null)
            return (false, string.Empty, Loc.T("请先选择连接设备"));

        string target = rule.TargetTopic?.Trim() ?? string.Empty;
        if (target.Length == 0)
            return (false, string.Empty, Loc.T("目标主题不能为空"));

        if (!TryResolveTopic(server, device, target, out string topic))
            return (false, string.Empty, Loc.T("目标主题不存在：{0}", target));

        string expectRaw = rule.ExpectTopic?.Trim() ?? string.Empty;
        string expectTopic = string.Empty;
        if (expectRaw.Length > 0)
        {
            if (!TryResolveTopic(server, device, expectRaw, out string resolvedExpect))
                return (false, string.Empty, Loc.T("应答主题不存在：{0}", expectRaw));
            expectTopic = resolvedExpect;
        }

        string payload = rule.Payload ?? string.Empty;
        if (!TryEncodePayload(rule, out byte[] bytes, out string encodeError))
            return (false, string.Empty, encodeError);

        var (ok, error) = await PublishAsync(server, topic, bytes, rule.QoS, rule.Retain,
            device.DeviceId, payload);
        return (ok, ok ? expectTopic : string.Empty, error);
    }

    /// <summary>
    /// 按命令载荷格式把文本编码为线上字节：
    /// hex = HEX 文本（校验后按字符原样发送，如 "7B0468005A"）；
    /// hexbytes = 原始字节（把 HEX 解析成二进制字节）；其余按 UTF-8 文本发送。
    /// </summary>
    public static bool TryEncodePayload(MqttCommandRule rule, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = string.Empty;

        string payload = rule.Payload ?? string.Empty;
        if (payload.Length == 0)
        {
            error = Loc.T("载荷不能为空");
            return false;
        }

        string format = rule.Format?.Trim() ?? string.Empty;
        if (string.Equals(format, "hexbytes", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHexPayload(payload, out bytes))
            {
                error = Loc.T("HEX 载荷格式无效");
                return false;
            }
            return true;
        }

        if (string.Equals(format, "hex", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHexPayload(payload, out _))
            {
                error = Loc.T("HEX 载荷格式无效");
                return false;
            }
            bytes = Encoding.UTF8.GetBytes(payload);
            return true;
        }

        bytes = Encoding.UTF8.GetBytes(payload);
        return true;
    }

    /// <summary>向已连接的服务器异步发布一条消息，成功后写入发送日志；等待发布期间不阻塞 UI 线程</summary>
    public async Task<(bool Ok, string Error)> PublishAsync(MqttServerInfo server, string topic,
        byte[] payloadBytes, int qos, bool retain, string deviceId, string displayPayload)
    {
        if (!_connections.TryGetValue(server.Id, out var connection) || !connection.IsConnected)
            return (false, Loc.T("服务器未连接"));

        if (topic.Contains('+') || topic.Contains('#'))
            return (false, Loc.T("发布主题不能包含通配符"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await connection.PublishAsync(topic, payloadBytes, qos, retain, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return (false, Loc.T("发送超时"));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("发送失败：{0}", ex.GetBaseException().Message));
        }

        server.LastSendTopic = topic;
        SaveServers();

        var entry = new MqttLogEntry
        {
            Time = DateTime.Now,
            IsTx = true,
            DeviceId = deviceId,
            Topic = topic,
            Payload = displayPayload,
            PayloadBytes = payloadBytes,
            QoS = Math.Clamp(qos, 0, 2),
            Retain = retain
        };
        AppendMessage(server, entry);
        return (true, string.Empty);
    }

    public static bool TryParseHexPayload(string text, out byte[] bytes)
    {
        var hex = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c is ',' or '-' or ':')
                continue;
            hex.Append(c);
        }

        if (hex.Length == 0 || hex.Length % 2 != 0)
        {
            bytes = Array.Empty<byte>();
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex.ToString());
            return true;
        }
        catch (FormatException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    private void ToggleConnect()
        => _ = ToggleConnectAsync(SelectedServer);

    /// <summary>连接或断开当前服务器</summary>
    public async Task ToggleConnectAsync(MqttServerInfo? server)
    {
        if (server is null)
            return;

        if (_reconnectCts.ContainsKey(server.Id))
        {
            await DisconnectServerAsync(server);
            return;
        }

        if (server.State == DeviceState.Connecting)
            return;

        if (server.State == DeviceState.Connected)
        {
            await DisconnectServerAsync(server);
            return;
        }

        await ConnectManualAsync(server);
    }

    private async Task ConnectManualAsync(MqttServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.Host))
        {
            server.State = DeviceState.Error;
            server.ErrorMessage = Loc.T("Broker 地址不能为空");
            return;
        }

        server.ErrorMessage = null;
        server.State = DeviceState.Connecting;
        _rapidDrops.Remove(server.Id);

        var (connection, error) = await OpenConnectionAsync(server, CancellationToken.None);
        if (connection is not null)
        {
            _connections[server.Id] = connection;
            server.State = DeviceState.Connected;
            server.ErrorMessage = null;
            Services.LogService.Current.Info("Mqtt", "Connect",
                $"已连接 {server.Address}（ClientId={connection.ClientId}）");
            return;
        }

        if (!Servers.Contains(server))
            return;

        server.State = DeviceState.Error;
        server.ErrorMessage = error ?? Loc.T("连接已取消");
        Services.LogService.Current.Warn("Mqtt", "Connect",
            $"连接 {server.Address} 失败：{server.ErrorMessage}");
    }

    /// <summary>建立底层连接并按当前主题列表订阅；失败或取消时释放并返回原因</summary>
    private async Task<(MqttConnection? Connection, string? Error)> OpenConnectionAsync(
        MqttServerInfo server, CancellationToken cancellationToken)
    {
        var connection = new MqttConnection(server);
        connection.MessageReceived += message => OnMessageReceived(server, connection, message);
        connection.Disconnected += reason => OnConnectionLost(server, connection, reason);

        try
        {
            await connection.ConnectAsync(server.Topics.Select(t => (t.Topic, t.QoS)), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await connection.DisposeAsync();
            return (null, null);
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync();
            return (null, ex.GetBaseException().Message);
        }

        if (cancellationToken.IsCancellationRequested || !Servers.Contains(server))
        {
            await connection.DisposeAsync();
            return (null, null);
        }

        return (connection, null);
    }

    private void StartAutoReconnect(MqttServerInfo server, string reason)
    {
        if (!Servers.Contains(server))
            return;

        CancelReconnect(server.Id);
        var cts = new CancellationTokenSource();
        _reconnectCts[server.Id] = cts;
        RaisePropertyChanged(nameof(ConnectActionText));
        RaisePropertyChanged(nameof(ConnectServerMenuText));
        _ = AutoReconnectLoopAsync(server, reason, cts);
    }

    private async Task AutoReconnectLoopAsync(MqttServerInfo server, string reason, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        server.State = DeviceState.Error;
        server.ErrorMessage = reason;

        try
        {
            for (int attempt = 1; attempt <= MaxReconnectAttempts && !token.IsCancellationRequested; attempt++)
            {
                await Task.Delay(ReconnectDelayMs, token);
                if (!Servers.Contains(server))
                    return;

                server.State = DeviceState.Connecting;
                Services.LogService.Current.Info("Mqtt", "Reconnect",
                    $"第 {attempt} 次重连 {server.Address}（ClientId={server.ClientId}）");
                var (connection, error) = await OpenConnectionAsync(server, token);
                if (token.IsCancellationRequested)
                {
                    if (connection is not null)
                        await connection.DisposeAsync();
                    return;
                }

                if (connection is not null)
                {
                    _connections[server.Id] = connection;
                    server.State = DeviceState.Connected;
                    server.ErrorMessage = null;
                    Services.LogService.Current.Info("Mqtt", "Reconnect",
                        $"重连成功 {server.Address}（ClientId={connection.ClientId}）");
                    return;
                }

                server.State = DeviceState.Error;
                if (error is not null)
                    server.ErrorMessage = error;

                if (attempt == MaxReconnectAttempts)
                    server.ErrorMessage = Loc.T("重连 {0} 次失败：{1}", MaxReconnectAttempts, error ?? reason);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动取消或修改/删除服务器
        }
        finally
        {
            bool canceled = token.IsCancellationRequested;
            cts.Dispose();

            if (_reconnectCts.TryGetValue(server.Id, out var current) && ReferenceEquals(current, cts))
            {
                _reconnectCts.Remove(server.Id);
                RaisePropertyChanged(nameof(ConnectActionText));
                RaisePropertyChanged(nameof(ConnectServerMenuText));

                if (canceled && Servers.Contains(server) && server.State != DeviceState.Connected)
                {
                    server.State = DeviceState.Disconnected;
                    server.ErrorMessage = null;
                }
            }
        }
    }

    private void CancelReconnect(string serverId)
    {
        if (_reconnectCts.TryGetValue(serverId, out var cts))
        {
            cts.Cancel();
            RaisePropertyChanged(nameof(ConnectActionText));
            RaisePropertyChanged(nameof(ConnectServerMenuText));
        }
    }

    private async Task DisconnectServerAsync(MqttServerInfo server)
    {
        CancelReconnect(server.Id);
        _rapidDrops.Remove(server.Id);
        CommandRunner.StopForServer(server);
        Services.LogService.Current.Info("Mqtt", "Disconnect", $"手动断开 {server.Address}");

        if (!_connections.Remove(server.Id, out var connection))
        {
            server.State = DeviceState.Disconnected;
            server.ErrorMessage = null;
            MarkDevicesOffline(server);
            return;
        }

        try
        {
            await connection.DisconnectAsync();
        }
        catch
        {
            // 断开异常不影响释放客户端
        }

        await connection.DisposeAsync();
        server.State = DeviceState.Disconnected;
        server.ErrorMessage = null;
        MarkDevicesOffline(server);
    }

    private static void MarkDevicesOffline(MqttServerInfo server)
    {
        foreach (var device in server.Devices)
            device.State = DeviceState.Disconnected;
    }

    private void OnMessageReceived(MqttServerInfo server, MqttConnection connection, MqttIncomingMessage message)
    {
        OnUi(() =>
        {
            if (!_connections.TryGetValue(server.Id, out var current) || !ReferenceEquals(current, connection))
                return;

            HandleIncomingMessage(server, message);
        });
    }

    public const string DefaultDeviceId = "default";

    private MqttDeviceInfo EnsureAutoDevice(MqttServerInfo server, string deviceId, string model)
    {
        var device = server.Devices.FirstOrDefault(d =>
            !d.IsReplay && string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device is not null)
        {
            if (string.IsNullOrWhiteSpace(device.Model))
                device.Model = string.IsNullOrWhiteSpace(model) ? server.DefaultModel : model;
            return device;
        }

        // 与回放设备 ID 撞名时给自动发现设备加后缀，避免出现重复设备
        string uniqueId = deviceId;
        int suffix = 1;
        while (server.Devices.Any(d =>
                   string.Equals(d.DeviceId, uniqueId, StringComparison.OrdinalIgnoreCase)))
        {
            uniqueId = $"{deviceId}_{suffix++}";
        }

        device = new MqttDeviceInfo
        {
            DeviceId = uniqueId,
            Name = string.Equals(deviceId, DefaultDeviceId, StringComparison.OrdinalIgnoreCase)
                ? Loc.T("默认设备")
                : string.Empty,
            ServerId = server.Id,
            Model = string.IsNullOrWhiteSpace(model) ? server.DefaultModel : model,
            Source = MqttDeviceInfo.SourceAuto
        };
        device.UplinkTopic = server.BuildTopic(device, "uplink");
        device.DownlinkTopic = server.BuildTopic(device, "downlink");
        server.Devices.Add(device);
        if (ReferenceEquals(server, SelectedServer))
        {
            Devices.Add(device);
            WorkspaceVm.AddChartDevice(server, device);
        }

        return device;
    }

    /// <summary>
    /// 解析入站主题归属：先匹配手动设备的显式上行主题过滤器，再按主题模板捕获占位符。
    /// 返回 false 表示取不到设备标识，调用方归入默认设备。
    /// </summary>
    public static bool TryResolveMessageDevice(MqttServerInfo server, string topic,
        out MqttDeviceInfo? mapped, out string deviceId, out string model)
    {
        mapped = null;
        deviceId = string.Empty;
        model = string.Empty;

        foreach (var device in server.Devices)
        {
            if (device.IsReplay || !device.IsManual || string.IsNullOrWhiteSpace(device.UplinkTopic))
                continue;
            if (!MqttTopicFilter.Matches(device.UplinkTopic, topic))
                continue;

            mapped = device;
            deviceId = device.DeviceId;
            model = device.Model;
            return true;
        }

        if (!server.TryParseTopic(topic, out Dictionary<string, string> captures))
            return false;

        if (captures.TryGetValue("model", out string? capturedModel))
            model = capturedModel;
        return server.TryGetDeviceId(captures, out deviceId);
    }

    private void HandleIncomingMessage(MqttServerInfo server, MqttIncomingMessage message)
    {
        DateTime now = DateTime.Now;

        bool resolved = TryResolveMessageDevice(server, message.Topic,
            out MqttDeviceInfo? mapped, out string resolvedId, out string model);
        MqttDeviceInfo device = mapped
            ?? EnsureAutoDevice(server,
                resolved && resolvedId.Length > 0 ? resolvedId : DefaultDeviceId,
                model);
        string deviceId = device.DeviceId;

        device.State = DeviceState.Connected;
        device.ErrorMessage = null;
        device.LastSeen = now;

        var entry = new MqttLogEntry
        {
            Time = now,
            IsTx = false,
            DeviceId = deviceId,
            Topic = message.Topic,
            Payload = message.Payload,
            PayloadBytes = message.Bytes ?? Array.Empty<byte>(),
            QoS = message.QoS,
            Retain = message.Retain
        };
        AppendMessage(server, entry);
        CommandRunner.OnIncomingMessage(server, message);
    }

    private void OnConnectionLost(MqttServerInfo server, MqttConnection connection, string reason)
    {
        OnUi(() =>
        {
            if (!_connections.TryGetValue(server.Id, out var current))
                return;

            if (!ReferenceEquals(current, connection))
                return;

            _connections.Remove(server.Id);
            _ = connection.DisposeAsync();
            CommandRunner.StopForServer(server);
            server.State = DeviceState.Error;
            server.ErrorMessage = reason;
            MarkDevicesOffline(server);

            bool rapid = connection.ConnectedAtUtc != default &&
                         (DateTime.UtcNow - connection.ConnectedAtUtc).TotalMilliseconds < RapidDropThresholdMs;
            int drops = 0;
            if (rapid)
            {
                drops = _rapidDrops.GetValueOrDefault(server.Id) + 1;
                _rapidDrops[server.Id] = drops;
            }
            else
            {
                _rapidDrops.Remove(server.Id);
            }

            Services.LogService.Current.Warn("Mqtt", "Disconnect",
                rapid
                    ? $"连接 {server.Address} 建立 {(int)(DateTime.UtcNow - connection.ConnectedAtUtc).TotalMilliseconds}ms 即被断开：{reason}（ClientId={connection.ClientId}）"
                    : $"连接 {server.Address} 断开：{reason}（ClientId={connection.ClientId}）");

            if (drops >= RapidDropLimit)
            {
                // 同一 Client ID 被 Broker 顶下线时，重连会与另一客户端互相踢，停止自动重连
                _rapidDrops.Remove(server.Id);
                server.ErrorMessage = Loc.T(
                    "连接建立后立即被断开，可能是 Client ID「{0}」与其他客户端冲突：{1}",
                    connection.ClientId, reason);
                Services.LogService.Current.Error("Mqtt", "Disconnect", $"停止自动重连：{server.ErrorMessage}");
                return;
            }

            StartAutoReconnect(server, reason);
        });
    }

    private async Task SubscribeTopicAsync(MqttServerInfo server, MqttConnection connection, string topic, int qos)
    {
        try
        {
            await connection.SubscribeAsync(topic, qos);
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (ReferenceEquals(server, SelectedServer))
                    TopicInputError = Loc.T("订阅失败：{0}", ex.GetBaseException().Message);
            });
        }
    }

    private async Task UnsubscribeTopicAsync(MqttConnection connection, string topic)
    {
        try
        {
            await connection.UnsubscribeAsync(topic);
        }
        catch (Exception ex)
        {
            Services.LogService.Current.Error("Mqtt", "Unsubscribe", $"取消订阅 {topic} 失败：{ex.Message}");
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    /// <summary>按设备文件规则把一条 MQTT 收发消息实时落盘（未启用时写入器内部直接返回）</summary>
    public static void RecordRealtime(MqttServerInfo server, MqttDeviceInfo device, MqttLogEntry entry)
    {
        string key = string.Equals(device.ServerId, server.Id, StringComparison.Ordinal)
            ? device.RuleKey
            : MqttRuleStore.MakeDeviceKey(server, device);
        RealtimeFileRecorder.Current.Write(
            key,
            device.DeviceId, device.DeviceId, device.Model,
            entry.IsTx, entry.Time, entry.HexText ?? string.Empty, entry.Payload);
    }

    /// <summary>追加一条消息并更新主题/设备计数；只增量刷新当前工作区</summary>
    public void AppendMessage(MqttServerInfo server, MqttLogEntry entry)
    {
        server.Messages.Add(entry);

        foreach (var topic in server.Topics)
        {
            if (MqttTopicFilter.Matches(topic.Topic, entry.Topic))
                topic.MessageCount++;
        }

        if (_topicMatchedDeviceIds is not null && _deviceListTopic is { } deviceListTopic &&
            ReferenceEquals(server, SelectedServer) && !string.IsNullOrWhiteSpace(entry.DeviceId) &&
            MqttTopicFilter.Matches(deviceListTopic.Topic, entry.Topic) &&
            _topicMatchedDeviceIds.Add(entry.DeviceId))
        {
            DevicesView.Refresh();
        }

        if (!string.IsNullOrWhiteSpace(entry.DeviceId))
        {
            var device = server.Devices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, entry.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (device is not null)
            {
                device.LastSeen = entry.Time;
                device.MessageCount++;

                // 实时落盘：按该设备的文件规则边收边存（未启用时写入器内部直接返回）
                RecordRealtime(server, device, entry);
            }
        }

        if (ReferenceEquals(server, SelectedServer))
            WorkspaceVm.AppendEntry(server, entry);
    }

    private void AddTopic()
    {
        var server = SelectedServer;
        if (server is null)
        {
            TopicInputError = Loc.T("请先选择服务器");
            return;
        }

        string filter = NewTopicText.Trim();
        if (!MqttTopicFilter.TryValidate(filter, out string error))
        {
            TopicInputError = error;
            return;
        }

        if (server.Topics.Any(t => string.Equals(t.Topic, filter, StringComparison.Ordinal)))
        {
            TopicInputError = Loc.T("主题已存在");
            return;
        }

        var topic = new MqttTopicInfo
        {
            Topic = filter,
            ServerId = server.Id,
            QoS = 0
        };
        server.Topics.Add(topic);
        Topics.Add(topic);
        RecalculateCounts(server);
        NewTopicText = string.Empty;
        TopicInputError = string.Empty;
        SelectedTopic = topic;
        SaveServers();

        if (_connections.TryGetValue(server.Id, out var connection) && connection.IsConnected)
            _ = SubscribeTopicAsync(server, connection, topic.Topic, topic.QoS);
    }

    private void DeleteSelectedTopic()
    {
        var server = SelectedServer;
        var topic = SelectedTopic;
        if (server is null || topic is null)
            return;

        _syncingSelection = true;
        try
        {
            SelectedTopic = null;
        }
        finally
        {
            _syncingSelection = false;
        }

        server.Topics.Remove(topic);
        Topics.Remove(topic);
        if (ScopeKind == MqttScopeKind.Topic)
            ScopeKind = MqttScopeKind.Server;
        ClearDeviceListTopic();
        RecalculateCounts(server);
        WorkspaceVm.Refresh();
        SaveServers();

        if (_connections.TryGetValue(server.Id, out var connection) && connection.IsConnected)
            _ = UnsubscribeTopicAsync(connection, topic.Topic);
    }

    /// <summary>新增指定设备：预先登记设备 ID/型号，收到该设备消息后自动置为在线</summary>
    public void AddManualDevice() => AddDevice(replay: false);

    /// <summary>新增回放设备：只消费导入的记录文件，不参与实时消息匹配</summary>
    public void AddReplayDevice() => AddDevice(replay: true);

    private void AddDevice(bool replay)
    {
        var server = SelectedServer;
        if (server is null)
        {
            MessageBox.Show(Loc.T("请先选择服务器"), Loc.T("新增设备"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var window = new MqttDeviceEditorWindow(server, replay);
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        if (window.ShowDialog() != true)
            return;

        var device = new MqttDeviceInfo
        {
            DeviceId = window.ResultDeviceId,
            Name = window.ResultName,
            ServerId = server.Id,
            Model = window.ResultModel,
            Source = replay ? MqttDeviceInfo.SourceReplay : MqttDeviceInfo.SourceManual
        };

        if (!replay)
        {
            device.UplinkTopic = window.ResultUplinkTopic;
            device.DownlinkTopic = window.ResultDownlinkTopic;
        }

        var ruleSource = window.ResultRuleSource;
        if (ruleSource is not null)
        {
            if (string.IsNullOrWhiteSpace(device.Model))
                device.Model = ruleSource.Model;
            if (replay)
            {
                // 回放设备沿用来源设备的上下行主题，完整主题规则也能匹配
                device.UplinkTopic = ruleSource.UplinkTopic;
                device.DownlinkTopic = ruleSource.DownlinkTopic;
            }
        }

        if (string.IsNullOrWhiteSpace(device.Model))
            device.Model = server.DefaultModel;
        if (string.IsNullOrWhiteSpace(device.UplinkTopic))
            device.UplinkTopic = server.BuildTopic(device, "uplink");
        if (string.IsNullOrWhiteSpace(device.DownlinkTopic))
            device.DownlinkTopic = server.BuildTopic(device, "downlink");

        server.Devices.Add(device);
        if (ReferenceEquals(server, SelectedServer))
        {
            Devices.Add(device);
            if (ruleSource is not null)
                CopyChartRules(server, ruleSource, device);
            SaveServers();
            SelectedDevice = device;
        }
    }

    private static void CopyChartRules(MqttServerInfo server, MqttDeviceInfo source, MqttDeviceInfo target)
    {
        var sourceFile = MqttRuleStore.Load(server, source);
        if (sourceFile.Charts is not { Count: > 0 })
            return;

        var targetFile = MqttRuleStore.Load(server, target);
        targetFile.Name = string.IsNullOrWhiteSpace(target.Name) ? target.DeviceId : target.Name;
        targetFile.Model = target.Model;
        targetFile.Charts = sourceFile.Charts.Select(MqttRuleStore.Clone).ToList();
        MqttRuleStore.Save(server, target, targetFile);
    }

    /// <summary>删除设备：可选是否同时删除规则文件</summary>
    public void DeleteDevice(MqttDeviceInfo device)
    {
        var server = SelectedServer;
        if (server is null || !server.Devices.Contains(device))
            return;

        var choice = MessageBox.Show(
            Loc.T("确定删除设备“{0}”？\n「是」同时删除规则文件；「否」仅删除设备条目，保留规则文件；「取消」不删除。", device.DeviceId),
            Loc.T("删除设备"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice is not (MessageBoxResult.Yes or MessageBoxResult.No))
            return;

        bool wasSelected = ReferenceEquals(SelectedDevice, device);
        server.Devices.Remove(device);
        Devices.Remove(device);
        if (choice == MessageBoxResult.Yes)
            MqttRuleStore.Delete(server, device);

        if (wasSelected)
            SelectedDevice = null;
        else
            WorkspaceVm.Refresh(preserveSendTopic: true);

        SaveServers();
    }

    /// <summary>打开回放导入窗口（仅回放设备）</summary>
    public void OpenReplayWindow(MqttDeviceInfo device)
    {
        var server = SelectedServer;
        if (server is null || !device.IsReplay)
            return;

        var window = new MqttReplayWindow(this, server, device);
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>
    /// 读取回放文件并按回放设备的图表规则生成数据，写入其图表数据源。
    /// 文件解析在后台线程完成，UI 线程只负责把结果挂到设备上。
    /// </summary>
    public async Task<(bool Ok, string Message)> ImportReplayAsync(
        MqttDeviceInfo device, string path, bool replace,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var server = SelectedServer;
        if (server is null || !server.Devices.Contains(device))
            return (false, Loc.T("设备已不存在"));
        if (!device.IsReplay)
            return (false, Loc.T("只能向回放设备导入记录文件"));

        var ruleFile = MqttRuleStore.Load(server, device);
        var rules = ruleFile.Charts?.Where(r => r.Fields is { Count: > 0 }).ToList()
                    ?? new List<MqttChartRule>();
        string fullTopic = string.IsNullOrWhiteSpace(device.UplinkTopic)
            ? server.BuildTopic(device, "uplink")
            : device.UplinkTopic;
        string topicName = server.TryParseTopic(fullTopic, out _, out _, out string parsedTopicName)
            ? parsedTopicName
            : (fullTopic.Contains('/') ? fullTopic[(fullTopic.LastIndexOf('/') + 1)..] : fullTopic);

        var result = await Task.Run(() =>
            MqttReplayLoader.Load(path, rules, topicName, fullTopic, progress, cancellationToken),
            cancellationToken);

        if (!ReferenceEquals(SelectedServer, server))
            return (false, Loc.T("当前服务器已切换，导入已取消"));

        if (!ReferenceEquals(SelectedDevice, device))
            SelectedDevice = device;
        WorkspaceVm.ApplyReplayGroups(server, device, result.Groups, replace);

        string message = Loc.T("共 {0} 行，接收 {1} 条，生成 {2} 组图表数据",
            result.TotalLines, result.RxLines, result.Groups.Count);
        if (result.Groups.Count == 0)
            message += "；" + Loc.T("未解析到数据，请检查该设备的图表规则、主题与过滤条件");
        return (true, message);
    }

    private void AddServer()
    {
        var server = new MqttServerInfo
        {
            Name = Loc.T("新服务器"),
            Host = "127.0.0.1",
            Port = 1883
        };
        foreach (var rule in MqttDefaultTopics.CreateRules())
            server.TopicRules.Add(rule);

        var window = new MqttServerEditorWindow(server);
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;

        if (window.ShowDialog() != true)
            return;

        ApplyEditorResult(server, window);
        Servers.Add(server);
        SelectedServer = server;
        SaveServers();
    }

    private void EditServer()
    {
        var server = SelectedServer;
        if (server is null)
            return;

        if (server.State == DeviceState.Connecting && !_reconnectCts.ContainsKey(server.Id))
        {
            MessageBox.Show(Loc.T("服务器正在连接，请稍候再操作"), Loc.T("服务器设置"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        CancelReconnect(server.Id);

        var window = new MqttServerEditorWindow(server);
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;

        if (window.ShowDialog() != true)
            return;

        _ = ApplyServerEditAsync(server, window);
    }

    private async Task ApplyServerEditAsync(MqttServerInfo server, MqttServerEditorWindow window)
    {
        if (_connections.ContainsKey(server.Id))
            await DisconnectServerAsync(server);

        ApplyEditorResult(server, window);
        OnSelectedServerChanged();
        SaveServers();
    }

    private void DeleteServer()
    {
        var server = SelectedServer;
        if (server is null)
            return;

        if (MessageBox.Show(Loc.T("确定删除服务器“{0}”？", server.Name), Loc.T("删除服务器"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        if (_connections.ContainsKey(server.Id) || _reconnectCts.ContainsKey(server.Id))
            _ = DisconnectServerAsync(server);

        int index = Servers.IndexOf(server);
        Servers.Remove(server);
        CommandRunner.StopForServer(server);
        SelectedServer = Servers.Count == 0
            ? null
            : Servers[Math.Min(Math.Max(index, 0), Servers.Count - 1)];
        SaveServers();
    }

    private static void ApplyEditorResult(MqttServerInfo server, MqttServerEditorWindow window)
    {
        server.Name = window.ResultName;
        server.Host = window.ResultHost;
        server.Port = window.ResultPort;
        server.Username = window.ResultUsername;
        server.Password = window.ResultPassword;
        server.ClientId = window.ResultClientId;
        server.DefaultModel = window.ResultModel;
        server.TopicTemplate = window.ResultTemplate;
        server.DeviceIdPlaceholder = window.ResultDeviceIdPlaceholder;
        server.Vars.Clear();
        foreach (var (key, value) in window.ResultVars)
            server.Vars[key] = value;
        server.TopicRules.Clear();
        foreach (var rule in window.ResultRules)
            server.TopicRules.Add(new MqttTopicRule { Name = rule.Name, IsDeviceUplink = rule.IsDeviceUplink });
    }

    private static void RecalculateCounts(MqttServerInfo server)
    {
        foreach (var topic in server.Topics)
            topic.MessageCount = server.Messages.Count(m => MqttTopicFilter.Matches(topic.Topic, m.Topic));

        foreach (var device in server.Devices)
            device.MessageCount = server.Messages.Count(m =>
                string.Equals(m.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
    }

    private void OnSelectedServerChanged()
    {
        _syncingSelection = true;
        try
        {
            SelectedTopic = null;
            SelectedDevice = null;
        }
        finally
        {
            _syncingSelection = false;
        }

        ScopeKind = MqttScopeKind.Server;
        NewTopicText = string.Empty;
        TopicInputError = string.Empty;
        DeviceSearchOpen = false;
        _deviceListTopic = null;
        _topicMatchedDeviceIds = null;
        Topics.Clear();
        Devices.Clear();

        if (_selectedServer is not null)
        {
            foreach (var topic in _selectedServer.Topics)
                Topics.Add(topic);
            foreach (var device in _selectedServer.Devices)
                Devices.Add(device);
        }

        WorkspaceVm.Refresh();
    }

}
