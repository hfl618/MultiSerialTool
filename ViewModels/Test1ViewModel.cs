using System.Collections.ObjectModel;
using System.Collections.Specialized;
using MultiSerialTool.Commands;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services;
using MultiSerialTool.Services.Production;
using MultiSerialTool.Services.Storage;

namespace MultiSerialTool.ViewModels;

/// <summary>
/// Test1 测试页 ViewModel：复用当前串口连接。
/// 顶部下拉选择测试计划：规则配置了 testPlans/testFlow 时选择并执行通用测试流程，
/// 未配置流程的旧规则仍保留按步执行手动命令的行为。
/// </summary>
public sealed class Test1ViewModel : ViewModelBase
{
    private const string LegacyPlanName = "手动命令（按步执行）";

    private readonly List<string> _legacyTasks = new();
    private SerialDeviceInfo? _device;
    private string? _selectedTask;
    private bool _isLegacyPlan;
    private int _legacyIndex;
    private bool _legacyFailed;
    private string _legacyStatus = "请选择测试任务";
    private string? _legacyLastExportPath;

    private bool _wasWaitingInput;
    private string _lastInputLabel = string.Empty;
    private string _inputText = string.Empty;
    private ObservableCollection<TestSessionLogEntry>? _boundEntries;

    private bool _isHexDisplay;
    /// <summary>是否以 HEX 显示测试日志：跟随串口工作区同一工作区状态（只读跟随）</summary>
    public bool IsHexDisplay => _isHexDisplay;

    public ObservableCollection<string> TestTasks { get; } = new();

    public ObservableCollection<TestSessionLogEntry> TestLogs { get; } = new();

    public RelayCommand NextCommand { get; }

    public RelayCommand ResetCommand { get; }

    public RelayCommand SubmitInputCommand { get; }

    public string? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (value is null || !TestTasks.Contains(value))
                return;
            if (string.Equals(_selectedTask, value, StringComparison.Ordinal))
                return;

            _selectedTask = value;
            RaisePropertyChanged();
            ApplySelectedPlan();
        }
    }

    public string CurrentItemText
    {
        get
        {
            if (_isLegacyPlan)
            {
                if (_legacyTasks.Count == 0)
                    return "无可用测试任务";
                if (_legacyIndex >= _legacyTasks.Count)
                    return $"{_legacyTasks.Count}/{_legacyTasks.Count}  全部测试通过";
                return $"{_legacyIndex + 1}/{_legacyTasks.Count}  {_legacyTasks[_legacyIndex]}";
            }

            return TestFlowService.Current.HasFlow
                ? TestFlowService.Current.CurrentItemText
                : "无可用测试计划";
        }
    }

    public double Progress
    {
        get
        {
            if (_isLegacyPlan)
            {
                if (_legacyTasks.Count == 0)
                    return 0;
                return (double)Math.Min(_legacyIndex, _legacyTasks.Count) / _legacyTasks.Count * 100;
            }

            return TestFlowService.Current.Progress;
        }
    }

    public bool IsFailed => _isLegacyPlan ? _legacyFailed : TestFlowService.Current.IsFailed;

    public string StatusText
    {
        get
        {
            if (_isLegacyPlan)
                return _legacyStatus;

            var service = TestFlowService.Current;
            return service.HasFlow || !string.IsNullOrEmpty(service.StatusText)
                ? service.StatusText
                : "请选择测试计划";
        }
    }

    public string? LastExportPath => _isLegacyPlan ? _legacyLastExportPath : null;

    public string NextButtonText
    {
        get
        {
            if (_isLegacyPlan)
                return "下一步";

            var service = TestFlowService.Current;
            if (service.IsWaitingInput)
                return "请先输入";
            if (service.IsRunning)
                return "测试中";
            if (service.IsCompleted || service.IsFailed)
                return "重新开始";
            return "开始测试";
        }
    }

    public bool IsWaitingInput => !_isLegacyPlan && TestFlowService.Current.IsWaitingInput;

    public string InputLabel => IsWaitingInput ? TestFlowService.Current.InputLabel : string.Empty;

    public string InputUnit => IsWaitingInput ? TestFlowService.Current.InputUnit : string.Empty;

    public string InputError => IsWaitingInput ? TestFlowService.Current.InputError : string.Empty;

    public string InputText
    {
        get => _inputText;
        set => SetProperty(ref _inputText, value);
    }

    public Test1ViewModel()
    {
        NextCommand = new RelayCommand(ExecuteNext, CanExecuteNext);
        ResetCommand = new RelayCommand(Reset);
        SubmitInputCommand = new RelayCommand(SubmitInput, () => IsWaitingInput);

        CurrentDeviceService.Current.DeviceChanged += OnDeviceChanged;
        RuleSessionService.Current.RuleChanged += OnRuleChanged;
        TestSessionService.Current.ResultChanged += OnResultChanged;
        TestSessionService.Current.SessionChanged += _ => OnDeviceChanged(CurrentDeviceService.Current.Device);
        TestFlowService.Current.StateChanged += OnFlowStateChanged;

        _device = CurrentDeviceService.Current.Device;
        ReloadPlans();
        BindLogs();
    }

    private bool CanExecuteNext()
    {
        if (_device is null)
            return false;

        if (_isLegacyPlan)
            return !_legacyFailed && _legacyTasks.Count > 0 && _legacyIndex < _legacyTasks.Count;

        return TestFlowService.Current.HasFlow
               && !TestFlowService.Current.IsRunning
               && !TestFlowService.Current.IsWaitingInput;
    }

    private void ExecuteNext()
    {
        if (_device is null)
        {
            if (_isLegacyPlan)
            {
                _legacyStatus = "设备未连接";
                RaiseDisplayProperties();
            }
            return;
        }

        if (_isLegacyPlan)
        {
            if (_legacyTasks.Count == 0 || _legacyIndex >= _legacyTasks.Count)
                return;

            string task = _legacyTasks[_legacyIndex];
            _legacyStatus = $"正在测试：{task}";
            RaiseDisplayProperties();
            TestCommandRelay.Current.Send(task);
            return;
        }

        TestFlowService.Current.Restart();
        RefreshFlow();
    }

    private void SubmitInput()
    {
        TestFlowService.Current.SubmitInput(InputText);
        RefreshFlow();
    }

    private void Reset()
    {
        if (_isLegacyPlan)
        {
            _legacyFailed = false;
            _legacyLastExportPath = null;
            _legacyIndex = 0;
            _legacyStatus = "请选择测试任务";
            TestLogs.Clear();
            _boundEntries = null;
            BindLogs();
            RaiseDisplayProperties();
            return;
        }

        TestFlowService.Current.ResetState();
        RefreshFlow();
    }

    private void ApplySelectedPlan()
    {
        if (_selectedTask == LegacyPlanName)
        {
            _isLegacyPlan = true;
            _legacyIndex = 0;
            _legacyFailed = false;
            _legacyStatus = "请选择测试任务";
            _legacyLastExportPath = null;
        }
        else
        {
            _isLegacyPlan = false;
            TestFlowService.Current.SelectPlan(_selectedTask);
        }

        RefreshFlow();
    }

    private void OnDeviceChanged(SerialDeviceInfo? device)
    {
        _device = device;
        _legacyFailed = false;
        _legacyLastExportPath = null;
        _legacyIndex = 0;
        _legacyStatus = "请选择测试任务";
        ReloadPlans();
        BindLogs();
        RefreshFlow();
    }

    private void OnRuleChanged()
    {
        _legacyFailed = false;
        _legacyLastExportPath = null;
        _legacyIndex = 0;
        _legacyStatus = "请选择测试任务";
        ReloadPlans();
        BindLogs();
        RefreshFlow();
    }

    private void OnFlowStateChanged()
    {
        bool waiting = TestFlowService.Current.IsWaitingInput;
        string label = TestFlowService.Current.InputLabel;
        if (waiting && (!_wasWaitingInput || !string.Equals(label, _lastInputLabel, StringComparison.Ordinal)))
            InputText = TestFlowService.Current.InputDefault;
        _wasWaitingInput = waiting;
        _lastInputLabel = waiting ? label : string.Empty;
        RefreshFlow();
    }

    private void OnResultChanged(TestResultEventArgs args)
    {
        if (!_isLegacyPlan)
            return;
        if (_legacyTasks.Count == 0 || _legacyIndex >= _legacyTasks.Count)
            return;

        string currentTask = _legacyTasks[_legacyIndex];
        if (!string.Equals(args.TestName, currentTask, StringComparison.Ordinal))
            return;

        if (args.Passed)
        {
            if (_legacyIndex < _legacyTasks.Count - 1)
            {
                _legacyIndex++;
                _legacyStatus = $"PASS：{args.TestName}";
            }
            else
            {
                _legacyIndex = _legacyTasks.Count;
                _legacyStatus = "全部测试通过";
            }
        }
        else
        {
            _legacyFailed = true;
            _legacyStatus = $"FAIL：{args.TestName} - {args.Message}";
            _legacyLastExportPath = args.ExportPath;
        }

        RaiseDisplayProperties();
    }

    private void ReloadPlans()
    {
        var rule = RuleSessionService.Current.CurrentRule;
        TestFlowService.Current.ConfigurePlans(rule);

        var flowPlans = rule?.GetTestPlans() ?? Array.Empty<TestFlowRule>();

        _legacyTasks.Clear();
        if (flowPlans.Count == 0 && rule is not null)
        {
            foreach (var cmd in rule.Commands
                         .Where(c => c.Enabled && c.IsManual && c.Expect is not null)
                         .Select(c => c.Name)
                         .Distinct(StringComparer.Ordinal))
            {
                _legacyTasks.Add(cmd);
            }
        }

        TestTasks.Clear();
        foreach (var plan in flowPlans)
            TestTasks.Add(plan.Title);
        if (flowPlans.Count == 0 && _legacyTasks.Count > 0)
            TestTasks.Add(LegacyPlanName);

        string? desired = _selectedTask;
        if (string.IsNullOrEmpty(desired) || !TestTasks.Contains(desired))
        {
            desired = flowPlans.Count > 0
                ? flowPlans[0].Title
                : (_legacyTasks.Count > 0 ? LegacyPlanName : null);
        }

        _selectedTask = desired;
        RaisePropertyChanged(nameof(SelectedTask));

        _isLegacyPlan = _selectedTask == LegacyPlanName;
        if (!_isLegacyPlan && !string.IsNullOrEmpty(_selectedTask))
            TestFlowService.Current.SelectPlan(_selectedTask);
        else if (_isLegacyPlan)
        {
            _legacyIndex = 0;
            _legacyFailed = false;
            _legacyStatus = "请选择测试任务";
            _legacyLastExportPath = null;
        }

        RefreshFlow();
    }

    private void RefreshFlow()
    {
        RaiseDisplayProperties();
    }

    private void RaiseDisplayProperties()
    {
        RaisePropertyChanged(nameof(CurrentItemText));
        RaisePropertyChanged(nameof(Progress));
        RaisePropertyChanged(nameof(IsFailed));
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(LastExportPath));
        RaisePropertyChanged(nameof(NextButtonText));
        RaisePropertyChanged(nameof(IsWaitingInput));
        RaisePropertyChanged(nameof(InputLabel));
        RaisePropertyChanged(nameof(InputUnit));
        RaisePropertyChanged(nameof(InputError));
        NextCommand.RaiseCanExecuteChanged();
        SubmitInputCommand.RaiseCanExecuteChanged();
    }

    private void BindLogs()
    {
        if (_boundEntries is not null)
            _boundEntries.CollectionChanged -= OnTestEntriesChanged;
        _boundEntries = null;

        TestLogs.Clear();

        // 重读共享 HEX 显示偏好，测试日志页通篇跟随串口工作区开关
        _isHexDisplay = WorkspaceState.Load().IsHexDisplay;
        RaisePropertyChanged(nameof(IsHexDisplay));

        if (_device is null)
            return;

        var entries = TestSessionService.Current.GetTestEntries(_device);
        if (entries is null)
            return;

        _boundEntries = entries;
        foreach (var entry in entries)
            TestLogs.Add(entry);
        entries.CollectionChanged += OnTestEntriesChanged;
    }

    private void OnTestEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void Apply()
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                TestLogs.Clear();
                if (_boundEntries is not null)
                    foreach (var entry in _boundEntries)
                        TestLogs.Add(entry);
                return;
            }

            if (e.NewItems is not null)
                foreach (TestSessionLogEntry entry in e.NewItems)
                    TestLogs.Add(entry);
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.BeginInvoke(Apply);
    }
}
