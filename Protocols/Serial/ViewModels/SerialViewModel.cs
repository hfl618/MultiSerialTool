using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Windows;
using System.Windows.Threading;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Commands;
using MultiSerialTool.Services;
using MultiSerialTool.Services.Production;
using MultiSerialTool.Services.Storage;
using MultiSerialTool.Shared;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 串口页面的 ViewModel：枚举本机串口、维护设备集合、真实连接与工作区。
/// 每台设备独立日志、独立连接版本令牌，异步切换不串状态。
/// 支持热插拔自动刷新与按 VID/PID（或端口名）自动重连。
/// </summary>
public class SerialViewModel : ProtocolViewModelBase, IDisposable
{
    /// <summary>串口设备集合，绑定到表格</summary>
    public ObservableCollection<SerialDeviceInfo> Devices { get; } = new();

    /// <summary>强类型工作区引用，供内部访问</summary>
    private readonly SerialWorkspaceViewModel _workspace = new();

    /// <summary>已建立的真实连接，按端口名索引</summary>
    private readonly Dictionary<string, SerialConnection> _connections = new();

    /// <summary>在途连接任务（含波特率探测），按端口名索引，用于重连前等待旧任务结束</summary>
    private readonly Dictionary<string, Task> _connectTasks = new();

    /// <summary>每台设备的字节流成帧器（按端口名索引）：二进制定长帧 / ASCII 行 / 兜底块</summary>
    private readonly Dictionary<string, StreamFramer> _frasers = new();

    /// <summary>每台设备的上报归组器（按端口名索引）：把同一次上报的多行归为一组再解析</summary>
    private readonly Dictionary<string, ReportGrouper> _groupers = new();

    /// <summary>每台设备的规则执行引擎（按端口名索引）</summary>
    private readonly Dictionary<string, RuleExecutionEngine> _engines = new();

    /// <summary>当前活动端口（字段刷新请求按此定位引擎）</summary>
    private string? _activePort;

    /// <summary>规则下拉选项（与规则页共用同一集合，首项为“无规则”）</summary>
    public ObservableCollection<string> RuleTypeOptions => _workspace.RuleEditor.DeviceTypeOptions;

    /// <summary>旧版全局规则选择：首次运行新版时回填到各端口绑定，避免升级后全部无规则</summary>
    private readonly string? _legacyDefaultRule = PortRuleStore.Exists
        ? null
        : WorkspaceState.Load().SelectedDeviceType;

    /// <summary>热插拔 WMI 监听</summary>
    private readonly SerialDeviceWatcher _deviceWatcher = new();

    /// <summary>设备变更去抖定时器：一次插拔会连续触发多个 WMI 事件，合并为一次刷新</summary>
    private readonly DispatcherTimer _debounceTimer;

    /// <summary>
    /// 需要自动重连的设备标识：USB 设备按 VID/PID（重插后 COM 号可能变），
    /// 无 VID/PID 的原生/虚拟串口按端口名兜底。仅在连接成功后登记，手动断开时移除。
    /// </summary>
    private readonly HashSet<string> _reconnectKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>静默自动重连失败后的退避间隔（毫秒）：退避期内不再次自动 Open/Close，避免反复控制线脉冲</summary>
    private const int SilentRetryCooldownMs = 3000;

    /// <summary>各端口最近一次连接失败时间，用于静默重连退避；按端口名索引</summary>
    private readonly Dictionary<string, DateTime> _lastFailureAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 当前去抖周期内收到移除事件的端口名（WMI EventType=3）。
    /// 只有确实被移除过的端口才允许重建句柄，避免其他设备插拔误伤已连接串口。
    /// </summary>
    private readonly HashSet<string> _pendingRemovals = new(StringComparer.OrdinalIgnoreCase);

    private SerialDeviceInfo? _selectedDevice;
    /// <summary>当前选中的串口设备，绑定表格 SelectedItem</summary>
    public SerialDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                _workspace.Device = value;
                CurrentDeviceService.Current.Publish(value);
            }

            RaisePropertyChanged(nameof(ToggleText));
        }
    }

    /// <summary>菜单/操作显示文字，随选中设备状态切换</summary>
    public string ToggleText =>
        _selectedDevice?.State == DeviceState.Connected
            ? Loc.T("断开连接")
            : Loc.T("连接串口");

    /// <summary>切换连接/断开（双击行、右键菜单共用）</summary>
    public RelayCommand ToggleConnectCommand { get; }

    /// <summary>重新扫描本机串口（差量更新，保留已连接设备）</summary>
    public RelayCommand RefreshCommand { get; }

    public SerialViewModel()
    {
        Title = Loc.T("串口");
        Workspace = _workspace;
        ToggleConnectCommand = new RelayCommand(ToggleConnect);
        RefreshCommand = new RelayCommand(() => _ = RefreshPortsAsync());

        _workspace.TxSubmitted += OnTxSubmitted;
        _workspace.ModbusRtuModeChanged += OnModbusRtuModeChanged;
        _workspace.ReplayTxRequested += OnReplayTxRequested;
        _workspace.ReplayRxRequested += OnReplayRxRequested;
        _workspace.FieldRequested += OnFieldRequested;
        _workspace.RecordSaveRequested += OnRecordSaveRequested;
        TestCommandRelay.Current.CommandRequested += OnTestCommandRequested;
        TestFlowService.Current.CommandSender = ExecuteFlowCommand;

        // 语言切换时刷新动态文本（异常保护，避免通知失败影响其他订阅者）
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;

        // 规则实例被整体替换（恢复出厂/导入替换）时，绑定同名规则的端口重新挂载
        DeviceRuleCache.Replaced += OnRuleReplaced;

        // 去抖 500ms：WMI 事件在后台线程到达，封送到 UI 线程后重启定时器
        _debounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _debounceTimer.Tick += OnDebounceTick;

        _deviceWatcher.DeviceChanged += OnDeviceChanged;
        _deviceWatcher.Start();

        _ = LoadPortsAsync();

        // 把设备集合注入工作区，图表页可独立选择数据源设备（默认第一个）
        _workspace.AttachDevices(Devices);
    }

    /// <summary>WMI 回调（后台线程）：封送到 UI 线程，记录事件类型并重置去抖定时器</summary>
    private void OnDeviceChanged(int eventType, string? portName)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        if (dispatcher.CheckAccess())
            ArmDebounce(eventType, portName);
        else
            dispatcher.BeginInvoke(new Action(() => ArmDebounce(eventType, portName)));
    }

    private void ArmDebounce(int eventType, string? portName)
    {
        // EventType: 2=设备到达, 3=设备移除；到达由差量刷新处理，这里只需记录移除的端口。
        // 拿不到端口名（降级监听）时不记录，避免把无关设备变更当成串口拔插。
        if (eventType == 3 && !string.IsNullOrEmpty(portName))
            _pendingRemovals.Add(portName);

        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private async void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        try
        {
            await HandleDeviceChangedAsync();
        }
        catch (Exception ex)
        {
            LogService.Current.Error("Serial", $"热插拔处理失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 热插拔处理：差量刷新设备列表，对登记过自动重连的新设备静默发起连接。
    /// </summary>
    private async Task HandleDeviceChangedAsync()
    {
        string[] removedPorts = _pendingRemovals.ToArray();
        _pendingRemovals.Clear();

        var addedDevices = await RefreshPortsAsync();

        foreach (var device in addedDevices)
        {
            if (!_reconnectKeys.Contains(ReconnectKey(device)))
                continue;

            LogService.Current.Info("Serial", $"{device.Name} 设备重新插入，自动重连");
            StartConnect(device, silent: true);
        }

        // 边缘场景：去抖窗口内完成“拔出又插回”，端口名净变化为零，RefreshPorts 不会
        // 移除/新增该行，但 USB 重新枚举后旧句柄已失效。只对本周期确实收到移除事件的
        // 端口丢弃旧句柄重建连接；其他设备（U 盘/键鼠等）的插拔不可能进入 removedPorts。
        if (removedPorts.Length == 0)
            return;

        var scan = await Task.Run(SerialPortInfoProvider.QueryAll);
        string[] currentPorts = scan.Succeeded
            ? scan.Descriptors.Keys.ToArray()
            : SerialPort.GetPortNames();
        foreach (var device in Devices.ToList())
        {
            if (device.State is not (DeviceState.Connected or DeviceState.Connecting))
                continue;
            if (!removedPorts.Contains(device.Name, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!currentPorts.Any(p => string.Equals(p, device.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!_reconnectKeys.Contains(ReconnectKey(device)))
                continue;

            LogService.Current.Info("Serial",
                $"{device.Name} 检测到快速拔插，旧句柄已失效，强制重新连接");
            ForceReconnect(device);
        }
    }

    /// <summary>
    /// 启动连接并跟踪在途任务：保证同一端口同时只有一个连接流程，
    /// 强制重连时可先等待旧任务（可能正在波特率探测）结束。
    /// </summary>
    private void StartConnect(SerialDeviceInfo device, bool silent = false)
    {
        if (device.State is DeviceState.Connecting or DeviceState.Connected)
            return;

        // 静默自动重连（热插拔、切页补连、强制重连）在失败退避期内不再发起；
        // 用户手动连接不受退避限制。
        if (silent && _lastFailureAt.TryGetValue(device.Name, out var last) &&
            DateTime.Now - last < TimeSpan.FromMilliseconds(SilentRetryCooldownMs))
            return;

        _connectTasks[device.Name] = ConnectAndTrackAsync(device, silent);
    }

    private async Task ConnectAndTrackAsync(SerialDeviceInfo device, bool silent)
    {
        try
        {
            await ConnectAsync(device, silent);
        }
        catch (Exception ex)
        {
            // ConnectAsync 内部已捕获连接异常，这里兜底防止任务成为未观察异常
            LogService.Current.Error("Serial", $"{device.Name} 连接任务异常：{ex.Message}");
        }
        finally
        {
            // 同一端口的新连接只会在旧任务结束后启动（状态检查或 ForceReconnect 等待），
            // 因此直接移除本端口的在途记录不会误删新任务
            _connectTasks.Remove(device.Name);
        }
    }

    /// <summary>
    /// 强制重连：使在途异步结果过期、释放旧句柄、等待旧连接任务结束后静默重新连接，
    /// 避免两个流程同时打开同一端口造成占用竞争。
    /// </summary>
    private async void ForceReconnect(SerialDeviceInfo device)
    {
        device.ConnectVersion++;

        if (_connections.TryGetValue(device.Name, out var connection))
        {
            connection.Dispose();
            _connections.Remove(device.Name);
        }

        TestSessionService.Current.Stop(device);
        TestFlowService.Current.OnDeviceDisconnected(device);
        device.ErrorMessage = null;
        device.State = DeviceState.Disconnected;

        // 等待在途探测/连接任务自行过期结束（版本已递增，其结果会被丢弃）
        if (_connectTasks.TryGetValue(device.Name, out var running))
        {
            try
            {
                await running;
            }
            catch
            {
                // 旧任务异常已在其内部记录，等待期间忽略
            }
        }

        // 等待期间切页补连等其他流程可能已重新连上或又发起了连接：保持现状，不重复打开端口
        if (device.State == DeviceState.Connected || _connectTasks.ContainsKey(device.Name))
            return;

        // 过期任务退出时不改状态，可能残留 Connecting；先归零，否则 StartConnect 会直接返回
        device.State = DeviceState.Disconnected;
        StartConnect(device, silent: true);
    }

    /// <summary>
    /// 自动重连标识：USB 设备优先 VID/PID（COM 号变化也能匹配），
    /// 否则按端口名兜底。
    /// </summary>
    private static string ReconnectKey(SerialDeviceInfo device)
        => device.Vid is not null && device.Pid is not null
            ? $"USB:{device.Vid}:{device.Pid}"
            : $"PORT:{device.Name}";


    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        try
        {
            RaisePropertyChanged(nameof(ToggleText));
        }
        catch
        {
            // 本地化刷新异常被吞掉，不影响主流程
        }
    }

    private void ToggleConnect()
    {
        if (_selectedDevice is null)
            return;

        switch (_selectedDevice.State)
        {
            case DeviceState.Connected:
                Disconnect(_selectedDevice);
                break;
            case DeviceState.Connecting:
                CancelConnecting(_selectedDevice);
                break;
            default:
                StartConnect(_selectedDevice, silent: false);
                break;
        }
    }

    /// <summary>
    /// 建立真实连接：后台线程执行自动波特率探测与打开，避免阻塞 UI。
    /// 版本令牌保证过期的异步结果被丢弃。
    /// </summary>
    private async Task ConnectAsync(SerialDeviceInfo device, bool silent = false)
    {
        if (device.State is DeviceState.Connecting or DeviceState.Connected)
            return;

        int version = ++device.ConnectVersion;
        device.ErrorMessage = null;
        device.State = DeviceState.Connecting;

        var connection = new SerialConnection(device.Name, device.BaudRate);

        // 重建连接时先丢弃旧成帧/归组器，避免两套链路同时向同一设备写日志
        RemoveFraming(device.Name);
        RemoveEngine(device.Name);

        var config = AppConfig.Load();
        var framer = new StreamFramer(config.MessageIdleGapMs)
        {
            ModbusRtuMode = _workspace.IsModbusRtu
        };
        framer.UnitCompleted += (msgTime, bytes, kind)
            => OnUnitCompleted(device, version, msgTime, bytes, kind);
        _frasers[device.Name] = framer;

        var grouper = new ReportGrouper(config.MessageGroupGapMs);
        grouper.GroupCompleted += group => OnGroupCompleted(device, version, group);
        _groupers[device.Name] = grouper;

        // 规则执行引擎：按本端口绑定的规则工作，待发帧写回本连接
        var rule = DeviceRuleCache.Get(device.RuleName);
        var engine = new RuleExecutionEngine();
        engine.UpdateRule(rule);
        engine.FrameReady += frameHex => OnEngineFrameReady(device, version, frameHex);
        _engines[device.Name] = engine;

        // 工作区字段区绑定到该引擎，并登记为活动端口
        _activePort = device.Name;
        _workspace.BindFieldRows(engine.FieldRows);

        // 原始字节先喂成帧器拆成独立单元，再交归组器聚合后解析；
        // 异步投递下断连/重连后仍可能有旧连接的数据块到达，用版本号丢弃过期数据
        connection.ChunkReceived += chunk =>
        {
            if (version == device.ConnectVersion)
                framer.Append(chunk.Time, chunk.Bytes);
        };
        connection.Faulted += ex => OnConnectionFaulted(device, version, ex);

        try
        {
            await Task.Run(() => connection.Open());

            // 探测期间用户已取消或再次发起连接，过期结果直接释放
            if (version != device.ConnectVersion)
            {
                connection.Dispose();
                return;
            }

            if (_connections.TryGetValue(device.Name, out var old))
                old.Dispose();
            _connections[device.Name] = connection;

            device.BaudRate = connection.BaudRate;
            device.State = DeviceState.Connected;
            // 登记自动重连标识，拔出后同设备再插入时自动重连
            _reconnectKeys.Add(ReconnectKey(device));
            _lastFailureAt.Remove(device.Name);
            LogService.Current.Info("Serial",
                $"{device.Name} 已连接，波特率 {connection.BaudRate}，规则 {(string.IsNullOrWhiteSpace(device.RuleName) ? "（无）" : device.RuleName)}");

            // 新会话必须在初始查询前建立，保证完整记录上电后的全部收发
            TestSessionService.Current.Start(device);

            // 连接成功后按规则下发初始查询帧
            if (_engines.TryGetValue(device.Name, out var connectedEngine))
                connectedEngine.RunInitialQueries();

            // 规则配置了通用测试流程时自动启动（查 UUID → 查 APN → 校准 → 输入 → 存表）
            TestFlowService.Current.OnDeviceConnected(device, rule);
        }
        catch (Exception ex)
        {
            connection.Dispose();

            if (version != device.ConnectVersion)
                return;

            device.ErrorMessage = ex.Message;
            device.State = DeviceState.Error;
            _lastFailureAt[device.Name] = DateTime.Now;
            LogService.Current.Error("Serial", $"{device.Name} 连接失败：{ex.Message}");

            // 自动重连失败不弹窗打断，仅保留行状态与日志
            if (!silent)
                NotifyError(device, ex.Message, Loc.T("串口连接失败"));
        }
    }

    /// <summary>
    /// 错误通知：仅当故障设备是当前选中设备时弹窗，避免后台设备打断正在进行的操作；
    /// 非选中设备只保留行状态（红色+悬停提示）与日志，切过去即可看到。
    /// </summary>
    private void NotifyError(SerialDeviceInfo device, string message, string title)
    {
        if (ReferenceEquals(device, _selectedDevice))
            ShowError(message, title);
    }

    /// <summary>取消正在进行的连接：版本递增使后台结果过期，立即回退状态</summary>
    private void CancelConnecting(SerialDeviceInfo device)
    {
        device.ConnectVersion++;
        device.ErrorMessage = null;
        device.State = DeviceState.Disconnected;
        LogService.Current.Info("Serial", $"{device.Name} 已取消连接");
    }

    /// <summary>
    /// 运行期故障（拔线、IO/帧错误）：仅当版本匹配时处理，清理连接、置 Error 并弹窗。
    /// </summary>
    private void OnConnectionFaulted(SerialDeviceInfo device, int version, Exception ex)
    {
        if (version != device.ConnectVersion)
            return;

        if (_connections.TryGetValue(device.Name, out var connection))
        {
            connection.Dispose();
            _connections.Remove(device.Name);
        }

        device.ErrorMessage = ex.Message;
        device.State = DeviceState.Error;
        _lastFailureAt[device.Name] = DateTime.Now;
        TestSessionService.Current.Stop(device);
        TestFlowService.Current.OnDeviceDisconnected(device);
        LogService.Current.Error("Serial", $"{device.Name} 运行异常：{ex.Message}");

        // 物理拔线时端口已不在系统枚举中，设备行将被热插拔刷新移除，不弹窗；
        // 端口仍在线（波特率/线路错误等）才弹窗提示。用 SetupAPI 在线枚举判断，
        // 避免 SERIALCOMM 残留项把已拔出端口误判为在线。
        if (SerialPortInfoProvider.IsPortPresent(device.Name))
            NotifyError(device, ex.Message, Loc.T("串口连接异常"));
    }

    /// <summary>统一错误弹窗：仅提示，不退出软件</summary>
    private static void ShowError(string message, string title)
    {
        System.Windows.MessageBox.Show(
            message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>断开并释放连接</summary>
    private void Disconnect(SerialDeviceInfo device)
    {
        // 同时使任何在途的异步结果过期
        device.ConnectVersion++;

        if (_connections.TryGetValue(device.Name, out var connection))
        {
            connection.Dispose();
            _connections.Remove(device.Name);
        }

        RemoveFraming(device.Name);
        RemoveEngine(device.Name);

        device.ErrorMessage = null;
        device.State = DeviceState.Disconnected;
        TestSessionService.Current.Stop(device);
        TestFlowService.Current.OnDeviceDisconnected(device);
        // 用户手动断开：取消自动重连登记，再次插入不再自动连接
        _reconnectKeys.Remove(ReconnectKey(device));
        LogService.Current.Info("Serial", $"{device.Name} 已断开");
    }

    /// <summary>
    /// 一个 RX 成帧单元完成：日志层按单元逐条显示（不跨单元合并），
    /// 实时落盘/测试会话同步记录，再交给归组器聚合。
    /// </summary>
    private void OnUnitCompleted(
        SerialDeviceInfo device, int version, DateTime time, byte[] bytes, RxUnitKind kind)
    {
        if (version != device.ConnectVersion || bytes.Length == 0)
            return;

        var part = new SerialRawChunk { Time = time, Bytes = bytes, Kind = kind };
        device.LogEntries.Add(new LogEntry
        {
            Time = time,
            IsTx = false,
            Text = part.Text,
            HexText = part.Hex,
            Bytes = bytes
        });

        // 实时落盘：按该设备文件规则边收边存（未启用时写入器内部直接返回）
        RealtimeFileRecorder.Current.Write(device, isTx: false, time, part.Hex, part.Text);

        // Modbus RTU 模式下校验应答 CRC，失败仅告警，不影响后续收发
        if (kind == RxUnitKind.Binary
            && _frasers.TryGetValue(device.Name, out var framer)
            && framer.ModbusRtuMode
            && !ModbusRtu.IsValidCrc(bytes))
            LogService.Current.Warn("Serial", $"{device.Name} Modbus RTU 应答 CRC 校验失败：{part.Hex}");
        TestSessionService.Current.Record(device, isTx: false, time, part.Hex, part.Text);

        if (_groupers.TryGetValue(device.Name, out var grouper))
            grouper.Accept(part);
    }

    /// <summary>
    /// 回放注入：把一条记录当作 RX 单元送入接收链路（日志、图表、规则解析）。
    /// 不经过实时归组器——回放是瞬间完成的，空闲封组会把整份文件并成一组。
    /// </summary>
    private void OnReplayRxRequested(DateTime time, byte[] bytes, bool logEntry)
    {
        if (_selectedDevice is null || bytes.Length == 0)
            return;

        var device = _selectedDevice;
        var part = new SerialRawChunk { Time = time, Bytes = bytes, Kind = RxUnitKind.Raw };
        if (logEntry)
        {
            device.LogEntries.Add(new LogEntry
            {
                Time = time,
                IsTx = false,
                IsReplay = true,
                Text = part.Text,
                HexText = part.Hex,
                Bytes = bytes
            });
        }

        var group = new ReportGroup { Time = time };
        group.Add(part);
        PublishGroup(device, group);
    }

    /// <summary>
    /// 回放驱动：把一条记录写出到当前串口。与普通发送不同，
    /// 日志的 ASCII 视图显示解码后的文本，HEX 视图仍保留原始字节。
    /// </summary>
    private void OnReplayTxRequested(string hex)
    {
        if (_selectedDevice is null)
            return;

        var device = _selectedDevice;
        byte[] bytes;
        string normalized;
        try
        {
            normalized = FrameMatcher.NormalizeHex(hex);
            bytes = Crc16.HexToBytes(normalized);
        }
        catch (Exception ex)
        {
            LogService.Current.Error("Replay", $"回放帧无效：{ex.Message}");
            return;
        }

        if (bytes.Length == 0)
            return;

        var chunk = new SerialRawChunk { Bytes = bytes };
        device.LogEntries.Add(new LogEntry
        {
            Time = DateTime.Now,
            IsTx = true,
            IsReplay = true,
            Text = chunk.Text,
            HexText = chunk.Hex,
            Bytes = bytes
        });

        if (!_connections.TryGetValue(device.Name, out var connection))
        {
            string msg = $"{device.Name} 未连接，无法发送，请先建立连接";
            LogService.Current.Warn("Serial", msg);
            ShowError(msg, Loc.T("发送失败"));
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                connection.WriteBytes(bytes);
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Serial", $"{device.Name} 发送失败：{ex.Message}");
                DispatchToUi(() => ShowError(ex.Message, Loc.T("发送失败")));
                return;
            }

            var time = DateTime.Now;
            DispatchToUi(() =>
            {
                RealtimeFileRecorder.Current.Write(device, isTx: true, time,
                    chunk.Hex, chunk.Text);
                TestSessionService.Current.Record(device, isTx: true, time,
                    chunk.Hex, chunk.Text);
            });
        });
    }

    /// <summary>
    /// 一次上报归组完成：归组结果入图表历史，然后交给规则执行引擎做字段解析与自动应答。
    /// </summary>
    private void OnGroupCompleted(
        SerialDeviceInfo device, int version, ReportGroup group)
    {
        if (version != device.ConnectVersion)
            return;

        PublishGroup(device, group);
    }

    /// <summary>
    /// 一组 RX 数据入库：图表历史、规则解析、学习应答与断言都从这里进入。
    /// 未连接（没有引擎）时只保留图表记录。
    /// </summary>
    private void PublishGroup(SerialDeviceInfo device, ReportGroup group)
    {
        device.LogGroups.Add(group);

        if (!_engines.TryGetValue(device.Name, out var engine))
            return;

        // 执行引擎：offset 解析取主帧字节，regex 解析取合并文本；应答经 FrameReady 回调写出
        engine.ProcessRx(group.PrimaryBytes, group.CombinedHex, group.CombinedText);

        // 通用测试流程：缓存解析值与接收日志，供步骤列取值
        TestFlowService.Current.OnRxGroup(device, group, engine.ParsedValues, engine.ParsedTexts);

        // 学习模式：本端口刚发出的命令，其返回帧录成自动应答
        _workspace.TryLearnReply(device, group.CombinedHex);

        if (engine.ParsedValues.TryGetValue("device_code", out var deviceCode) && deviceCode is not null)
            TestSessionService.Current.UpdateDeviceId(device, deviceCode.Value.ToString("0"));

        // 断言判定使用真实解析值，数值断言此时可生效
        _workspace.FeedRx(group.CombinedHex, group.CombinedText, engine.ParsedValues);
    }

    /// <summary>
    /// 引擎产出待发帧（初始查询/自动应答）：版本校验后按载荷格式写真实连接并记录 TX 日志。
    /// 写端口在后台线程执行——端口故障时 Write 会一直阻塞到 WriteTimeout，
    /// 放在 UI 线程会让连接后批量下发查询帧时界面周期性卡死。
    /// </summary>
    private void OnEngineFrameReady(
        SerialDeviceInfo device, int version, SerialTxPayload payload)
    {
        // 延时自动应答在后台线程到期回调，日志集合与状态必须回 UI 线程写入
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnEngineFrameReady(device, version, payload));
            return;
        }

        if (version != device.ConnectVersion
            || !_connections.TryGetValue(device.Name, out var connection))
            return;

        _ = Task.Run(() =>
        {
            byte[] txBytes;
            string txHex;
            try
            {
                if (payload.IsHex)
                {
                    txHex = FrameMatcher.NormalizeHex(payload.Text);
                    txBytes = Crc16.HexToBytes(txHex);
                    connection.WriteBytes(txBytes);
                }
                else
                {
                    txBytes = System.Text.Encoding.UTF8.GetBytes(payload.Text);
                    txHex = BitConverter.ToString(txBytes).Replace('-', ' ');
                    connection.Write(payload.Text);
                }
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Serial", $"引擎帧发送失败：{ex.Message}");
                return;
            }

            var time = DateTime.Now;
            DispatchToUi(() =>
            {
                device.LogEntries.Add(new LogEntry
                {
                    Time = time,
                    IsTx = true,
                    Text = payload.Text,
                    HexText = txHex,
                    Bytes = txBytes
                });
                RealtimeFileRecorder.Current.Write(device, isTx: true, time,
                    txHex, payload.Text);
                TestSessionService.Current.Record(device, isTx: true, time,
                    txHex, payload.Text);
            });
        });
    }

    /// <summary>把 UI 绑定相关的收尾动作封送回 UI 线程（无 UI 上下文时直接执行）</summary>
    private static void DispatchToUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    /// <summary>移除规则执行引擎</summary>
    private void RemoveEngine(string portName)
    {
        if (!_engines.Remove(portName, out _))
            return;

        if (_activePort == portName)
            _activePort = null;
    }

    /// <summary>工作区手动刷新字段：活动引擎下发对应查询帧</summary>
    private void OnFieldRequested(string fieldKey)
    {
        if (_activePort is not null
            && _engines.TryGetValue(_activePort, out var engine))
            engine.RequestField(fieldKey);
    }

    /// <summary>测试页请求执行命令：复用当前串口工作区，不另建连接。</summary>
    private void OnTestCommandRequested(string commandName)
    {
        if (!_workspace.ExecuteCommandByName(commandName))
            LogService.Current.Warn("Production", $"未找到可执行测试命令：{commandName}");
    }

    /// <summary>通用测试流程命令发送：切到目标设备后复用工作区命令执行与断言。</summary>
    private bool ExecuteFlowCommand(SerialDeviceInfo device, string commandName)
    {
        if (device.State != DeviceState.Connected)
            return false;

        if (!ReferenceEquals(_selectedDevice, device))
            SelectedDevice = device;

        return _workspace.ExecuteCommandByName(commandName);
    }

    /// <summary>
    /// 保存本台记录（产线过站）：校验设备码 → 自动截主窗口 →
    /// 按设备码追加一条汇总到程序目录 Data\Production 对应 CSV。
    /// </summary>
    private void OnRecordSaveRequested()
    {
        if (string.IsNullOrEmpty(_activePort)
            || !_engines.TryGetValue(_activePort, out var engine))
        {
            LogService.Current.Warn("Production", "无活动设备，无法保存记录");
            return;
        }

        var activeDevice = Devices.FirstOrDefault(d => d.Name == _activePort);
        var rule = DeviceRuleCache.Get(activeDevice?.RuleName);
        if (rule is null)
        {
            LogService.Current.Warn("Production", "活动端口未绑定设备规则，无法保存记录");
            return;
        }

        if (!engine.ParsedValues.TryGetValue("device_code", out var code) || code is null)
        {
            LogService.Current.Warn("Production",
                "尚未读到设备码，请先执行固定参数查询（D7）再保存");
            return;
        }

        string codeText = code.Value.ToString("0");
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        // 测完自动截主窗口；截图失败不阻断存表，仅截图列留空
        string? imageRel = WindowCaptureService.CaptureMainWindow(
            $"设备{codeText}_{stamp}");

        string csvPath = ProductionRecordService.Current.Append(
            rule, engine.ParsedValues, codeText, _activePort, imageRel);

        LogService.Current.Info("Production",
            $"设备码 {codeText} 记录已保存：{csvPath}" +
            (imageRel is null ? "（截图失败）" : ""));
    }

    /// <summary>移除并释放指定端口的成帧器与归组器</summary>
    private void RemoveFraming(string portName)
    {
        if (_frasers.Remove(portName, out var framer))
            framer.Dispose();
        if (_groupers.Remove(portName, out var grouper))
            grouper.Dispose();
    }

    /// <summary>Modbus RTU 模式切换：同步到所有已建连接的成帧器</summary>
    private void OnModbusRtuModeChanged(bool enabled)
    {
        foreach (var framer in _frasers.Values)
            framer.ModbusRtuMode = enabled;
    }

    /// <summary>
    /// 工作区发送事件：TX 先记录到当前设备日志，再写入其真实连接。
    /// HEX 载荷按原始字节写出，文本载荷按 UTF-8 写出。
    /// 写端口放在后台线程：故障端口的 Write 会阻塞到 WriteTimeout，不能拖住 UI。
    /// 未连接或写入失败时提示，异常不逃逸、软件继续运行。
    /// </summary>
    private void OnTxSubmitted(SerialTxPayload payload)
    {
        if (_selectedDevice is null || string.IsNullOrEmpty(payload.Text))
            return;

        var device = _selectedDevice;

        byte[] txBytes;
        string txHex;
        if (payload.IsHex)
        {
            txHex = FrameMatcher.NormalizeHex(payload.Text);
            txBytes = Crc16.HexToBytes(txHex);
        }
        else
        {
            txBytes = System.Text.Encoding.UTF8.GetBytes(payload.Text);
            txHex = BitConverter.ToString(txBytes).Replace('-', ' ');
        }

        device.LogEntries.Add(new LogEntry
        {
            Time = DateTime.Now,
            IsTx = true,
            Text = payload.Text,
            HexText = txHex,
            Bytes = txBytes
        });

        if (!_connections.TryGetValue(device.Name, out var connection))
        {
            string msg = $"{device.Name} 未连接，无法发送，请先建立连接";
            LogService.Current.Warn("Serial", msg);
            ShowError(msg, Loc.T("发送失败"));
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (payload.IsHex)
                    connection.WriteBytes(txBytes);
                else
                    connection.Write(payload.Text);
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Serial", $"{device.Name} 发送失败：{ex.Message}");
                DispatchToUi(() => ShowError(ex.Message, Loc.T("发送失败")));
                return;
            }

            var time = DateTime.Now;
            DispatchToUi(() =>
            {
                RealtimeFileRecorder.Current.Write(device, isTx: true, time,
                    txHex, payload.Text);
                TestSessionService.Current.Record(device, isTx: true, time,
                    txHex, payload.Text);
            });
        });
    }

    /// <summary>
    /// 首次枚举本机所有 COM 口并生成行数据。
    /// SetupAPI 毫秒级枚举当前在线端口，避免阻塞启动阶段界面。
    /// </summary>
    private async Task LoadPortsAsync()
    {
        try
        {
            var scan = await Task.Run(SerialPortInfoProvider.QueryAll);
            string[] ports = scan.Succeeded
                ? scan.Descriptors.Keys.ToArray()
                : SerialPort.GetPortNames();

            foreach (string port in ports)
            {
                if (Devices.Any(d => string.Equals(d.Name, port, StringComparison.OrdinalIgnoreCase)))
                    continue;
                Devices.Add(CreateDevice(port, scan.Descriptors.GetValueOrDefault(port)));
            }

            // 默认选中首行：规则页的文件规则跟随选中设备，未选中时整块不可编辑
            if (_selectedDevice is null && Devices.Count > 0)
                SelectedDevice = Devices[0];
        }
        catch (Exception ex)
        {
            LogService.Current.Error("Serial", $"串口枚举失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 重新扫描并差量更新：
    /// 已消失的口（含已连接）关闭移除，新出现的口加入，未变化的保留原状态。
    /// 返回本次新加入的设备列表，供热插拔自动重连判断。
    /// 端口来源优先 SetupAPI 在线枚举，过滤掉已拔出但 SERIALCOMM 仍有残留的幽灵口。
    /// </summary>
    private async Task<List<SerialDeviceInfo>> RefreshPortsAsync()
    {
        try
        {
            var scan = await Task.Run(SerialPortInfoProvider.QueryAll);

            string[] currentPorts = scan.Succeeded
                ? scan.Descriptors.Keys.ToArray()
                : SerialPort.GetPortNames();
            var descriptors = scan.Descriptors;
            var currentSet = new HashSet<string>(currentPorts, StringComparer.OrdinalIgnoreCase);

            bool selectedRemoved = false;

            // 移除已消失的口
            foreach (var existing in Devices.Where(d => !currentSet.Contains(d.Name)).ToList())
            {
                existing.ConnectVersion++;
                existing.PropertyChanged -= OnDevicePropertyChanged;

                if (ReferenceEquals(existing, _selectedDevice))
                    selectedRemoved = true;

                if (_connections.TryGetValue(existing.Name, out var connection))
                {
                    connection.Dispose();
                    _connections.Remove(existing.Name);
                }
                RemoveFraming(existing.Name);
                RemoveEngine(existing.Name);
                TestFlowService.Current.OnDeviceDisconnected(existing);
                Devices.Remove(existing);
            }

            // 加入新插入的口
            var existingNames = new HashSet<string>(
                Devices.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

            var addedDevices = new List<SerialDeviceInfo>();
            foreach (string port in currentPorts)
            {
                if (existingNames.Contains(port))
                    continue;

                var device = CreateDevice(port, descriptors.GetValueOrDefault(port));
                Devices.Add(device);
                addedDevices.Add(device);
            }

            // 选中设备已消失或尚未选中：改选剩余首行，没有则清空，避免工作区悬空指向已移除设备
            if (selectedRemoved || _selectedDevice is null)
                SelectedDevice = Devices.FirstOrDefault();

            // 图表数据源设备被拔出：回退到剩余首行，保证图表仍有有效数据源
            if (_workspace.ChartSelectedDevice is not null
                && !Devices.Contains(_workspace.ChartSelectedDevice))
            {
                _workspace.ChartSelectedDevice = Devices.FirstOrDefault();
            }

            LogService.Current.Debug("Serial",
                $"串口刷新完成，当前 {Devices.Count} 个端口，新增 {addedDevices.Count} 个");

            return addedDevices;
        }
        catch (Exception ex)
        {
            LogService.Current.Error("Serial", $"串口刷新失败：{ex.Message}");
            return new List<SerialDeviceInfo>();
        }
    }

    private SerialDeviceInfo CreateDevice(string port, SerialPortDescriptor? descriptor)
    {
        var device = new SerialDeviceInfo
        {
            Name = port,
            // WMI 完整信息：查不到（虚拟串口/WMI 异常）时保留空值，界面 DisplayName 自动回退短名
            FullName = descriptor?.FullName ?? string.Empty,
            Description = descriptor?.Description ?? string.Empty,
            Manufacturer = descriptor?.Manufacturer ?? string.Empty,
            HardwareId = descriptor?.HardwareId ?? string.Empty,
            Vid = descriptor?.Vid,
            Pid = descriptor?.Pid,
            Type = "RS232",
            Address = "本机串口",
            BaudRate = AppConfig.Load().DefaultBaudRate,
            State = DeviceState.Disconnected
        };

        // 端口规则绑定：首次升级沿用旧版全局选择并立即落盘，之后各端口独立
        string key = DeviceKeyProvider.GetKey(device);
        string? bound = PortRuleStore.Load(key);
        if (bound is null && !string.IsNullOrWhiteSpace(_legacyDefaultRule))
        {
            bound = _legacyDefaultRule;
            PortRuleStore.Save(key, bound);
        }
        device.RuleName = bound ?? string.Empty;
        device.PropertyChanged += OnDevicePropertyChanged;

        // 绑定设备缓存：恢复该设备上次的草稿与发送历史
        device.Composer.Attach(key);
        return device;
    }

    private void OnDevicePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not SerialDeviceInfo device)
            return;

        if (e.PropertyName == nameof(SerialDeviceInfo.RuleName))
        {
            PortRuleStore.Save(DeviceKeyProvider.GetKey(device), device.RuleName);

            var rule = DeviceRuleCache.Get(device.RuleName);
            if (_engines.TryGetValue(device.Name, out var engine))
                engine.UpdateRule(rule);
            if (ReferenceEquals(device, _selectedDevice))
                RuleSessionService.Current.Publish(device.RuleName, rule);
        }
        else if (e.PropertyName == nameof(SerialDeviceInfo.State)
                 && ReferenceEquals(device, _selectedDevice))
        {
            RaisePropertyChanged(nameof(ToggleText));
        }
    }

    /// <summary>规则实例被整体替换：绑定同名规则的端口换到新实例</summary>
    private void OnRuleReplaced(string name)
    {
        var rule = DeviceRuleCache.Get(name);
        foreach (var device in Devices)
        {
            if (!string.Equals(device.RuleName, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (_engines.TryGetValue(device.Name, out var engine))
                engine.UpdateRule(rule);
            if (ReferenceEquals(device, _selectedDevice))
                RuleSessionService.Current.Publish(name, rule);
        }
    }

    /// <summary>
    /// 释放热插拔资源：停止 WMI 监听与去抖定时器。
    /// 已建立的串口连接保持现状（与页面切换时的既有行为一致），不在此强制关闭。
    /// </summary>
    public void Dispose()
    {
        _debounceTimer.Stop();
        _deviceWatcher.DeviceChanged -= OnDeviceChanged;
        _deviceWatcher.Dispose();
        DeviceRuleCache.Replaced -= OnRuleReplaced;

        foreach (var framer in _frasers.Values)
            framer.Dispose();
        _frasers.Clear();
        foreach (var grouper in _groupers.Values)
            grouper.Dispose();
        _groupers.Clear();
    }
}
