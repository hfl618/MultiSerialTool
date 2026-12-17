using System.Data;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services.Storage;

namespace MultiSerialTool.Services.Production;

/// <summary>流程步骤快照（界面展示用）</summary>
public sealed class TestFlowStepSnapshot
{
    public required string Name { get; init; }

    /// <summary>pending / running / pass / fail</summary>
    public required string State { get; init; }

    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// 通用测试流程引擎（规则 JSON 驱动，不绑定具体设备/协议）：
/// 按 <see cref="TestFlowRule.Steps"/> 顺序执行命令步骤（等待规则命令的断言结果）、
/// 输入步骤（当前 manual，后续可扩展其他来源）和保存步骤（按列定义去重写入 CSV）。
/// 连接成功后自动开始；同一设备同一端口重复插拔时按去重列更新为最新记录。
/// </summary>
public sealed class TestFlowService
{
    private sealed record RxCapture(DateTime Time, string Text, string Hex);

    /// <summary>单例</summary>
    public static TestFlowService Current { get; } = new();

    private TestFlowService()
    {
        TestSessionService.Current.ResultChanged += OnResultChanged;
    }

    /// <summary>命令发送回调：由 SerialViewModel 注入，参数为设备与命令名，返回是否已发出</summary>
    public Func<SerialDeviceInfo, string, bool>? CommandSender { get; set; }

    /// <summary>流程任何状态变化（VM 订阅刷新界面）</summary>
    public event Action? StateChanged;

    /// <summary>CSV 保存完成（参数为 CSV 路径）</summary>
    public event Action<string>? RecordSaved;

    private SerialDeviceInfo? _device;
    private DeviceRuleSet? _rule;
    private TestFlowRule? _flow;
    private List<TestFlowRule> _availablePlans = new();
    private string _selectedPlanTitle = string.Empty;
    private string _ruleName = string.Empty;

    private int _stepIndex = -1;
    private bool _running;
    private bool _completed;
    private bool _waitingResult;
    private bool _waitingInput;
    private string _pendingCommand = string.Empty;
    private TestFlowStepRule? _inputStep;
    private CancellationTokenSource? _timeoutCts;

    private string[] _stepStates = Array.Empty<string>();
    private string[] _stepDetails = Array.Empty<string>();

    private readonly Dictionary<string, double?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RxCapture> _rxHistory = new();
    private const int MaxRxHistory = 200;

    /// <summary>当前规则是否配置了测试流程</summary>
    public bool HasFlow => _flow is not null;

    /// <summary>当前规则可选测试计划列表</summary>
    public IReadOnlyList<TestFlowRule> AvailablePlans => _availablePlans;

    /// <summary>当前选中测试计划名称</summary>
    public string SelectedPlanTitle => _selectedPlanTitle;

    /// <summary>当前加载的规则名（界面展示正在运行的规则）</summary>
    public string RuleName => _ruleName;

    /// <summary>当前流程是否处于失败状态</summary>
    public bool IsFailed =>
        _flow is not null && !_running && !_completed && !_waitingInput
        && !string.IsNullOrEmpty(LastError);

    public string Title => _flow?.Title ?? "测试流程";

    public bool IsRunning => _running;

    public bool IsCompleted => _completed;

    public bool IsWaitingInput => _waitingInput;

    public string StatusText { get; private set; } = "等待设备连接";

    public string CurrentItemText { get; private set; } = string.Empty;

    /// <summary>已通过步骤占比 0~100</summary>
    public double Progress { get; private set; }

    public string InputLabel => _inputStep?.Label ?? _inputStep?.Name ?? string.Empty;

    public string InputUnit => _inputStep?.Unit ?? string.Empty;

    public string InputDefault => _inputStep?.Default ?? string.Empty;

    public string InputError { get; private set; } = string.Empty;

    public string? LastOutputPath { get; private set; }

    public DateTime? LastRecordTime { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>步骤状态快照</summary>
    public IReadOnlyList<TestFlowStepSnapshot> GetSteps()
    {
        if (_flow is null)
            return Array.Empty<TestFlowStepSnapshot>();

        var list = new List<TestFlowStepSnapshot>(_flow.Steps.Count);
        for (int i = 0; i < _flow.Steps.Count; i++)
        {
            list.Add(new TestFlowStepSnapshot
            {
                Name = _flow.Steps[i].Name,
                State = i < _stepStates.Length ? _stepStates[i] : "pending",
                Detail = i < _stepDetails.Length ? _stepDetails[i] : string.Empty
            });
        }
        return list;
    }

    /// <summary>更新可选测试计划目录（规则切换时调用；未在运行时同步显示状态）</summary>
    public void ConfigurePlans(DeviceRuleSet? rule)
    {
        Dispatch(() =>
        {
            _ruleName = rule?.DeviceType ?? string.Empty;
            _availablePlans = rule?.GetTestPlans().ToList() ?? new List<TestFlowRule>();
            var selected = _availablePlans.FirstOrDefault(p =>
                               string.Equals(p.Title, _selectedPlanTitle, StringComparison.OrdinalIgnoreCase))
                           ?? _availablePlans.FirstOrDefault();
            string? previous = _selectedPlanTitle;
            _selectedPlanTitle = selected?.Title ?? string.Empty;

            if (_running || _waitingInput || _waitingResult)
            {
                if (!string.Equals(previous, _selectedPlanTitle, StringComparison.OrdinalIgnoreCase))
                {
                    CancelTimeout();
                    _running = false;
                    _waitingInput = false;
                    _waitingResult = false;
                    _pendingCommand = string.Empty;
                    _inputStep = null;
                    _flow = selected;
                    LastError = "测试计划已切换";
                    StatusText = _flow is null ? "当前规则未配置测试计划" : $"已切换测试计划：{_flow.Title}";
                    RaiseState();
                }
                return;
            }

            _flow = selected;
            _completed = false;
            _stepIndex = -1;
            LastError = null;
            if (_flow is null)
            {
                _stepStates = Array.Empty<string>();
                _stepDetails = Array.Empty<string>();
                Progress = 0;
                CurrentItemText = string.Empty;
                StatusText = BuildIdleStatus(null);
            }
            else
            {
                _stepStates = Enumerable.Repeat("pending", _flow.Steps.Count).ToArray();
                _stepDetails = Enumerable.Repeat(string.Empty, _flow.Steps.Count).ToArray();
                Progress = 0;
                CurrentItemText = $"0/{_flow.Steps.Count}";
                StatusText = BuildIdleStatus(_flow);
            }
            RaiseState();
        });
    }

    /// <summary>选择测试计划（连接前也可选，连接后按所选计划启动）</summary>
    public void SelectPlan(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;

        Dispatch(() =>
        {
            var plan = _availablePlans.FirstOrDefault(p =>
                string.Equals(p.Title, title, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
                return;

            if (ReferenceEquals(plan, _flow) && !_running && !_completed
                && !_waitingInput && !_waitingResult)
                return;

            CancelTimeout();
            _selectedPlanTitle = plan.Title;
            _flow = plan;
            _stepIndex = -1;
            _running = false;
            _completed = false;
            _waitingResult = false;
            _waitingInput = false;
            _pendingCommand = string.Empty;
            _inputStep = null;
            InputError = string.Empty;
            LastError = null;
            _values.Clear();
            _texts.Clear();
            _inputs.Clear();
            _rxHistory.Clear();
            _stepStates = Enumerable.Repeat("pending", plan.Steps.Count).ToArray();
            _stepDetails = Enumerable.Repeat(string.Empty, plan.Steps.Count).ToArray();
            Progress = 0;
            CurrentItemText = $"0/{plan.Steps.Count}";
            StatusText = BuildIdleStatus(plan);
            RaiseState();
        });
    }

    /// <summary>重置当前计划流程为待开始状态（不发送命令）</summary>
    public void ResetState()
    {
        Dispatch(() =>
        {
            CancelTimeout();
            _running = false;
            _completed = false;
            _waitingResult = false;
            _waitingInput = false;
            _pendingCommand = string.Empty;
            _inputStep = null;
            InputError = string.Empty;
            LastError = null;
            _stepIndex = -1;
            if (_flow is null)
            {
                _stepStates = Array.Empty<string>();
                _stepDetails = Array.Empty<string>();
                Progress = 0;
                CurrentItemText = string.Empty;
                StatusText = BuildIdleStatus(null);
            }
            else
            {
                _stepStates = Enumerable.Repeat("pending", _flow.Steps.Count).ToArray();
                _stepDetails = Enumerable.Repeat(string.Empty, _flow.Steps.Count).ToArray();
                Progress = 0;
                CurrentItemText = $"0/{_flow.Steps.Count}";
                StatusText = BuildIdleStatus(_flow);
            }
            RaiseState();
        });
    }

    /// <summary>连接成功：载入规则流程，按配置自动开始</summary>
    public void OnDeviceConnected(SerialDeviceInfo device, DeviceRuleSet? rule)
    {
        Dispatch(() =>
        {
            var plans = rule?.GetTestPlans().ToList() ?? new List<TestFlowRule>();

            // 其他设备连接且自身无计划时，不打断正在运行中的流程
            if (plans.Count == 0 && _device is not null && !ReferenceEquals(device, _device)
                && (_running || _waitingInput || _waitingResult))
                return;

            CancelTimeout();
            _availablePlans = plans;
            _ruleName = rule?.DeviceType ?? string.Empty;
            var selected = _availablePlans.FirstOrDefault(p =>
                               string.Equals(p.Title, _selectedPlanTitle, StringComparison.OrdinalIgnoreCase))
                           ?? _availablePlans.FirstOrDefault();
            _selectedPlanTitle = selected?.Title ?? string.Empty;
            _device = device;
            _rule = rule;
            _flow = selected;
            _stepIndex = -1;
            _running = false;
            _completed = false;
            _waitingResult = false;
            _waitingInput = false;
            _pendingCommand = string.Empty;
            _inputStep = null;
            InputError = string.Empty;
            LastError = null;
            _values.Clear();
            _texts.Clear();
            _inputs.Clear();
            _rxHistory.Clear();
            Progress = 0;
            CurrentItemText = string.Empty;

            if (_flow is null || _flow.Steps.Count == 0)
            {
                _stepStates = Array.Empty<string>();
                _stepDetails = Array.Empty<string>();
                StatusText = _flow is null ? BuildIdleStatus(null) : "测试计划没有步骤";
                RaiseState();
                return;
            }

            _stepStates = Enumerable.Repeat("pending", _flow.Steps.Count).ToArray();
            _stepDetails = Enumerable.Repeat(string.Empty, _flow.Steps.Count).ToArray();
            CurrentItemText = $"0/{_flow.Steps.Count}";
            StatusText = _flow.AutoStartOnConnect ? "准备开始…" : BuildIdleStatus(_flow);
            RaiseState();

            if (_flow.AutoStartOnConnect)
                StartRunInternal();
        });
    }

    /// <summary>设备断开：中止进行中的流程并保留状态供界面查看</summary>
    public void OnDeviceDisconnected(SerialDeviceInfo device)
    {
        Dispatch(() =>
        {
            if (_device is null || !ReferenceEquals(device, _device)
                && !string.Equals(device.Name, _device.Name, StringComparison.OrdinalIgnoreCase))
                return;

            CancelTimeout();
            if (!_running && !_waitingInput && !_waitingResult)
                return;

            if (_stepIndex >= 0 && _stepIndex < _stepStates.Length
                && _stepStates[_stepIndex] == "running")
            {
                _stepStates[_stepIndex] = "fail";
                _stepDetails[_stepIndex] = "设备断开";
            }

            _running = false;
            _waitingInput = false;
            _waitingResult = false;
            _pendingCommand = string.Empty;
            _inputStep = null;
            LastError = "设备已断开";
            StatusText = "设备已断开，流程中止";
            RaiseState();
        });
    }

    /// <summary>重新执行当前选中的测试计划（设备仍连接时可用）</summary>
    public void Restart()
    {
        Dispatch(() =>
        {
            if (_flow is null || _flow.Steps.Count == 0)
                return;
            if (_device is null)
            {
                StatusText = "设备未连接，无法开始测试";
                RaiseState();
                return;
            }
            StartRunInternal();
        });
    }

    /// <summary>RX 归组解析完成：缓存解析值/文本与最近接收日志（供流程列取值）</summary>
    public void OnRxGroup(SerialDeviceInfo device, ReportGroup group,
        IReadOnlyDictionary<string, double?> values,
        IReadOnlyDictionary<string, string> texts)
    {
        Dispatch(() =>
        {
            if (_device is null || !string.Equals(device.Name, _device.Name, StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var kv in values)
                if (kv.Value is not null)
                    _values[kv.Key] = kv.Value;

            foreach (var kv in texts)
                if (kv.Value is not null)
                    _texts[kv.Key] = kv.Value;

            _rxHistory.Add(new RxCapture(group.Time, group.CombinedText, group.CombinedHex));
            if (_rxHistory.Count > MaxRxHistory)
                _rxHistory.RemoveRange(0, _rxHistory.Count - MaxRxHistory);
        });
    }

    /// <summary>提交输入步骤的值；校验失败返回 false 并设置 InputError</summary>
    public bool SubmitInput(string? raw)
    {
        if (!_waitingInput || _inputStep is null)
            return false;

        var step = _inputStep;
        string text = (raw ?? string.Empty).Trim();
        string key = string.IsNullOrWhiteSpace(step.InputKey) ? step.Name : step.InputKey!;

        if (string.IsNullOrEmpty(text))
        {
            if (step.Required)
            {
                InputError = "请输入数值";
                RaiseState();
                return false;
            }
            _inputs[key] = string.Empty;
        }
        else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            if (step.Required)
            {
                InputError = "请输入有效数字";
                RaiseState();
                return false;
            }
            _inputs[key] = text;
        }
        else
        {
            if (step.Min is not null && number < step.Min.Value)
            {
                InputError = $"数值不能小于 {step.Min.Value}";
                RaiseState();
                return false;
            }
            if (step.Max is not null && number > step.Max.Value)
            {
                InputError = $"数值不能大于 {step.Max.Value}";
                RaiseState();
                return false;
            }
            _inputs[key] = text;
        }

        InputError = string.Empty;
        _waitingInput = false;
        _inputStep = null;
        MarkPass("已录入");
        RaiseState();
        Advance();
        return true;
    }

    private void StartRunInternal()
    {
        if (_flow is null || _device is null)
            return;

        CancelTimeout();
        _values.Clear();
        _texts.Clear();
        _inputs.Clear();
        _rxHistory.Clear();
        _stepStates = Enumerable.Repeat("pending", _flow.Steps.Count).ToArray();
        _stepDetails = Enumerable.Repeat(string.Empty, _flow.Steps.Count).ToArray();
        _stepIndex = -1;
        _running = true;
        _completed = false;
        _waitingResult = false;
        _waitingInput = false;
        _pendingCommand = string.Empty;
        _inputStep = null;
        InputError = string.Empty;
        LastError = null;
        Progress = 0;
        CurrentItemText = $"0/{_flow.Steps.Count}";
        StatusText = $"规则：{_ruleName} ｜ 开始：{Title}";
        RaiseState();
        Advance();
    }

    private void Advance()
    {
        if (_flow is null)
            return;

        while (true)
        {
            _stepIndex++;
            if (_stepIndex >= _flow.Steps.Count)
            {
                _running = false;
                _completed = true;
                Progress = 100;
                CurrentItemText = $"{_flow.Steps.Count}/{_flow.Steps.Count}";
                StatusText = "流程完成";
                RaiseState();
                return;
            }

            var step = _flow.Steps[_stepIndex];
            switch ((step.Type ?? "command").Trim().ToLowerInvariant())
            {
                case "command":
                    ExecuteCommandStep(step);
                    return;
                case "input":
                    BeginInputStep(step);
                    return;
                case "save":
                    ExecuteSaveStep(step);
                    return;
                default:
                    MarkRunning(step);
                    Fail($"未知步骤类型：{step.Type}");
                    return;
            }
        }
    }

    private void ExecuteCommandStep(TestFlowStepRule step)
    {
        MarkRunning(step);
        var cmd = _rule?.Commands.FirstOrDefault(c =>
                      c.IsManual && string.Equals(c.Name, step.Command, StringComparison.OrdinalIgnoreCase))
                  ?? _rule?.Commands.FirstOrDefault(c =>
                      string.Equals(c.Name, step.Command, StringComparison.OrdinalIgnoreCase));
        if (cmd is null)
        {
            Fail($"未找到命令：{step.Command}");
            return;
        }

        if (string.IsNullOrWhiteSpace(cmd.TxFrame))
        {
            Fail($"命令「{cmd.Name}」未配置发送帧，请在规则中填写 TxFrame 后重试");
            return;
        }

        if (cmd.Expect is null)
        {
            Fail($"命令「{cmd.Name}」未配置预期应答，无法判定是否合格");
            return;
        }

        if (CommandSender is null)
        {
            Fail("未连接串口工作区，无法发送命令");
            return;
        }

        _pendingCommand = cmd.Name;
        _waitingResult = true;
        int timeout = Math.Max(cmd.Expect.TimeoutMs + 2000, 3000);
        StartTimeout(timeout, cmd.Name);

        bool sent = CommandSender(_device!, cmd.Name);
        if (!sent)
        {
            CancelTimeout();
            _waitingResult = false;
            _pendingCommand = string.Empty;
            Fail($"无法发送命令：{cmd.Name}");
            return;
        }

        StatusText = $"等待返回：{cmd.Name}";
        RaiseState();
    }

    private void BeginInputStep(TestFlowStepRule step)
    {
        MarkRunning(step);
        string source = string.IsNullOrWhiteSpace(step.InputSource) ? "manual" : step.InputSource.Trim();
        if (!string.Equals(source, "manual", StringComparison.OrdinalIgnoreCase))
        {
            Fail($"输入步骤「{step.Name}」暂不支持的数据来源：{source}");
            return;
        }

        _inputStep = step;
        _waitingInput = true;
        InputError = string.Empty;
        StatusText = $"请录入：{step.Label ?? step.Name}";
        RaiseState();
    }

    private void ExecuteSaveStep(TestFlowStepRule step)
    {
        MarkRunning(step);
        if (_flow is null || _device is null)
        {
            Fail("无活动设备或流程");
            return;
        }

        try
        {
            DateTime recordTime = DateTime.Now;
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var column in _flow.Columns)
            {
                if (string.IsNullOrWhiteSpace(column.Header))
                    continue;
                row[column.Header] = ResolveColumn(column, row, recordTime, _device.Name);
            }

            string fileName = string.IsNullOrWhiteSpace(_flow.OutputFile)
                ? "测试流程.csv"
                : _flow.OutputFile.Trim();
            if (!fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                fileName += ".csv";

            string path = Path.Combine(ProductionRecordService.RootDirectory, fileName);
            var headers = _flow.Columns
                .Select(c => c.Header)
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .ToList();

            TestFlowCsvStore.Upsert(path, headers, row, _flow.DedupBy);

            MarkPass("已保存");
            _running = false;
            _completed = true;
            _waitingResult = false;
            Progress = 100;
            CurrentItemText = $"{_flow.Steps.Count}/{_flow.Steps.Count}";
            LastOutputPath = path;
            LastRecordTime = recordTime;
            LastError = null;
            StatusText = $"测试完成，已保存：{path}";
            RaiseState();
            RecordSaved?.Invoke(path);
        }
        catch (Exception ex)
        {
            LogService.Current.Error("TestFlow", $"保存记录失败：{ex.Message}");
            Fail($"保存失败：{ex.Message}");
        }
    }

    private void OnResultChanged(TestResultEventArgs args)
    {
        Dispatch(() =>
        {
            if (!_waitingResult || _device is null)
                return;
            if (!string.Equals(args.TestName, _pendingCommand, StringComparison.Ordinal))
                return;
            if (!string.Equals(args.SessionId, DeviceKeyProvider.GetKey(_device),
                    StringComparison.OrdinalIgnoreCase))
                return;

            string commandName = _pendingCommand;
            CancelTimeout();
            _waitingResult = false;
            _pendingCommand = string.Empty;

            if (args.Passed)
            {
                MarkPass("通过");
                RaiseState();
                Advance();
            }
            else
            {
                Fail($"{commandName} 未通过：{args.Message}");
            }
        });
    }

    private void StartTimeout(int milliseconds, string commandName)
    {
        CancelTimeout();
        var cts = new CancellationTokenSource();
        _timeoutCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(milliseconds, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Dispatch(() =>
            {
                if (_waitingResult && _pendingCommand == commandName)
                {
                    _waitingResult = false;
                    _pendingCommand = string.Empty;
                    CancelTimeout();
                    Fail($"命令「{commandName}」等待结果超时（{milliseconds}ms）");
                }
            });
        });
    }

    private void CancelTimeout()
    {
        try
        {
            _timeoutCts?.Cancel();
        }
        catch
        {
            // 忽略已释放的取消源
        }
        _timeoutCts?.Dispose();
        _timeoutCts = null;
    }

    private void MarkRunning(TestFlowStepRule step)
    {
        if (_stepIndex >= 0 && _stepIndex < _stepStates.Length)
        {
            _stepStates[_stepIndex] = "running";
            _stepDetails[_stepIndex] = string.Empty;
        }
        UpdateProgress();
        if (_flow is not null && _stepIndex >= 0)
            CurrentItemText = $"{_stepIndex + 1}/{_flow.Steps.Count}  {step.Name}";
    }

    private void MarkPass(string detail)
    {
        if (_stepIndex >= 0 && _stepIndex < _stepStates.Length)
        {
            _stepStates[_stepIndex] = "pass";
            _stepDetails[_stepIndex] = detail;
        }
        UpdateProgress();
    }

    private void UpdateProgress()
    {
        if (_flow is null || _flow.Steps.Count == 0)
        {
            Progress = 0;
            return;
        }
        int passed = _stepStates.Count(s => s == "pass");
        Progress = (double)passed / _flow.Steps.Count * 100;
    }

    private void Fail(string message)
    {
        CancelTimeout();
        if (_stepIndex >= 0 && _stepIndex < _stepStates.Length)
        {
            _stepStates[_stepIndex] = "fail";
            _stepDetails[_stepIndex] = message;
        }
        _running = false;
        _waitingResult = false;
        _waitingInput = false;
        _pendingCommand = string.Empty;
        _inputStep = null;
        LastError = message;
        StatusText = $"失败：{message}";
        LogService.Current.Warn("TestFlow", message);
        RaiseState();
    }

    private string ResolveColumn(TestFlowColumnRule column, Dictionary<string, string> resolved,
        DateTime recordTime, string portName)
    {
        string source = column.Source?.Trim() ?? string.Empty;
        string raw = string.Empty;
        DateTime baseTime = recordTime;

        if (source.StartsWith("field:", StringComparison.OrdinalIgnoreCase))
        {
            string key = source[6..].Trim();
            if (_texts.TryGetValue(key, out var text))
                raw = text;
            else if (_values.TryGetValue(key, out var value) && value is not null)
                raw = FormatNumber(value.Value, column.Format ?? "0.###");
        }
        else if (source.StartsWith("value:", StringComparison.OrdinalIgnoreCase))
        {
            string key = source[6..].Trim();
            if (_values.TryGetValue(key, out var value) && value is not null)
                raw = FormatNumber(value.Value, column.Format ?? "0.###");
            else if (_texts.TryGetValue(key, out var text))
                raw = text;
        }
        else if (source.StartsWith("input:", StringComparison.OrdinalIgnoreCase))
        {
            string key = source[6..].Trim();
            raw = _inputs.TryGetValue(key, out var input) ? input : string.Empty;
        }
        else if (source.StartsWith("rxlog:", StringComparison.OrdinalIgnoreCase))
        {
            var hit = FindLatestRx(source[6..].Trim());
            if (hit is not null)
            {
                raw = hit.Text;
                baseTime = hit.Time;
            }
        }
        else if (source.StartsWith("accuracy:", StringComparison.OrdinalIgnoreCase))
        {
            raw = ResolveAccuracy(source[9..], resolved, column.Format);
        }
        else if (source.StartsWith("formula:", StringComparison.OrdinalIgnoreCase))
        {
            raw = EvaluateFormula(source[8..], resolved, baseTime, portName, column.Format);
        }
        else if (source.Equals("time", StringComparison.OrdinalIgnoreCase))
        {
            string format = string.IsNullOrWhiteSpace(column.Format)
                ? "yyyy-MM-dd HH:mm:ss.fff"
                : column.Format!;
            raw = recordTime.ToString(format, CultureInfo.InvariantCulture);
        }
        else if (source.Equals("port", StringComparison.OrdinalIgnoreCase))
        {
            raw = portName;
        }
        else if (source.StartsWith("literal:", StringComparison.OrdinalIgnoreCase))
        {
            raw = source[8..];
        }

        string prefix = ExpandTokens(column.Prefix, baseTime, portName);
        string suffix = ExpandTokens(column.Suffix, baseTime, portName);
        return prefix + raw + suffix;
    }

    private static string ResolveAccuracy(string spec, IReadOnlyDictionary<string, string> resolved,
        string? format)
    {
        var parts = spec.Split(':', 2);
        if (parts.Length < 2)
            return string.Empty;

        if (!resolved.TryGetValue(parts[0].Trim(), out var measuredText)
            || !resolved.TryGetValue(parts[1].Trim(), out var actualText))
            return string.Empty;

        if (!double.TryParse(measuredText, NumberStyles.Float, CultureInfo.InvariantCulture, out var measured)
            || !double.TryParse(actualText, NumberStyles.Float, CultureInfo.InvariantCulture, out var actual)
            || Math.Abs(actual) < double.Epsilon)
            return string.Empty;

        double percent = Math.Abs(measured - actual) / Math.Abs(actual) * 100.0;
        string formatted = FormatNumber(percent, string.IsNullOrWhiteSpace(format) ? "0.####" : format!);
        return formatted + "%";
    }

    private string EvaluateFormula(string expression, IReadOnlyDictionary<string, string> resolved,
        DateTime baseTime, string portName, string? format)
    {
        string expanded = FormulaRefRegex.Replace(ExpandTokens(expression, baseTime, portName), match =>
        {
            string kind = match.Groups[1].Value.ToLowerInvariant();
            string key = match.Groups[2].Value.Trim();

            string? token = kind switch
            {
                "input" => _inputs.TryGetValue(key, out var input) ? input : null,
                "column" => resolved.TryGetValue(key, out var columnValue) ? columnValue : null,
                "value" => _values.TryGetValue(key, out var value) && value is not null
                    ? value.Value.ToString("R", CultureInfo.InvariantCulture)
                    : null,
                "field" => GetNumericToken(key),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException($"公式引用无值：{match.Value}");
            return token;
        });

        var table = new DataTable();
        object? result = table.Compute(expanded, null);
        if (result is null || result == DBNull.Value)
            return string.Empty;

        string text = Convert.ToString(result, CultureInfo.InvariantCulture) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(format)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return FormatNumber(number, format);
        }
        return text;
    }

    private string? GetNumericToken(string key)
    {
        if (_values.TryGetValue(key, out var value) && value is not null)
            return value.Value.ToString("R", CultureInfo.InvariantCulture);
        if (_texts.TryGetValue(key, out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed.ToString("R", CultureInfo.InvariantCulture);
        return null;
    }

    private RxCapture? FindLatestRx(string pattern)
    {
        for (int i = _rxHistory.Count - 1; i >= 0; i--)
        {
            var capture = _rxHistory[i];
            if (string.IsNullOrWhiteSpace(pattern))
                return capture;
            try
            {
                if (Regex.IsMatch(capture.Text, pattern) || Regex.IsMatch(capture.Hex, pattern))
                    return capture;
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static readonly Regex TokenRegex =
        new(@"\{(time|port)(?::([^}]+))?\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string ExpandTokens(string? template, DateTime time, string portName)
    {
        if (string.IsNullOrEmpty(template))
            return string.Empty;

        return TokenRegex.Replace(template, match =>
        {
            if (match.Groups[1].Value.Equals("port", StringComparison.OrdinalIgnoreCase))
                return portName;

            string format = match.Groups[2].Success ? match.Groups[2].Value : "yyyy-MM-dd HH:mm:ss.fff";
            try
            {
                return time.ToString(format, CultureInfo.InvariantCulture);
            }
            catch
            {
                return time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            }
        });
    }

    private static readonly Regex FormulaRefRegex =
        new(@"\{(field|value|input|column):([^}]+)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string FormatNumber(double value, string format)
    {
        try
        {
            return value.ToString(format, CultureInfo.InvariantCulture);
        }
        catch
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    private string BuildIdleStatus(TestFlowRule? plan)
    {
        string rulePart = string.IsNullOrWhiteSpace(_ruleName) ? "无规则" : _ruleName;
        if (plan is null)
            return $"当前规则：{rulePart} ｜ 未配置测试计划";

        return _device is null
            ? $"当前规则：{rulePart} ｜ 测试计划：{plan.Title} ｜ 等待设备连接"
            : $"当前规则：{rulePart} ｜ 测试计划：{plan.Title} ｜ 已选择，点击开始测试";
    }

    private void RaiseState() => StateChanged?.Invoke();

    private static void Dispatch(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
