using System.Collections.ObjectModel;
using System.IO;
using MultiSerialTool.Commands;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services.Storage;
using MultiSerialTool.ViewModels;
using Application = System.Windows.Application;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 规则页 ViewModel：
/// 1) 当前设备的默认主题规则展示；
/// 2) 快捷命令（可新增、删除、保存到规则文件、下发到 Broker）；
/// 3) 文件规则（实时导出设置，按服务器 + 设备独立保存，与串口文件规则隔离）。
/// </summary>
public sealed class MqttRuleEditorViewModel : ViewModelBase
{
    private readonly MqttViewModel _owner;

    private MqttServerInfo? _currentServer;
    private MqttDeviceInfo? _currentDevice;
    private string _loadedDeviceKey = string.Empty;
    private FileExportRule? _fileRule;

    /// <summary>默认主题规则（已按当前设备解析出完整主题）</summary>
    public ObservableCollection<MqttRuleTopicRow> TopicRows { get; } = new();

    /// <summary>当前设备的快捷命令</summary>
    public ObservableCollection<MqttCommandRule> Commands { get; } = new();

    /// <summary>当前设备的图表解析规则（与快捷命令同存一个规则文件）</summary>
    public ObservableCollection<MqttChartRule> Charts { get; } = new();

    private MqttChartRule? _selectedChart;
    public MqttChartRule? SelectedChart
    {
        get => _selectedChart;
        set => SetProperty(ref _selectedChart, value);
    }

    /// <summary>导出类型下拉选项</summary>
    public string[] FormatOptions { get; } = FileExportFormats.All;

    private MqttCommandRule? _selectedCommand;
    public MqttCommandRule? SelectedCommand
    {
        get => _selectedCommand;
        set
        {
            if (ReferenceEquals(_selectedCommand, value))
                return;

            if (_selectedCommand is not null)
                _selectedCommand.IsSelected = false;

            _selectedCommand = value;

            if (_selectedCommand is not null)
                _selectedCommand.IsSelected = true;

            RaisePropertyChanged();
        }
    }

    private string _commandStatus = string.Empty;
    /// <summary>快捷命令操作结果提示</summary>
    public string CommandStatus
    {
        get => _commandStatus;
        private set => SetProperty(ref _commandStatus, value ?? string.Empty);
    }

    public bool HasDevice => _currentServer is not null && _currentDevice is not null;

    public bool HasNoDevice => !HasDevice;

    public string DeviceSummary => _currentDevice is null
        ? Loc.T("未选择设备")
        : $"{_currentServer?.Name} › {_currentDevice.DeviceId}";

    public string RuleNameText => _currentDevice is null
        ? Loc.T("请先在左侧选择连接设备")
        : Loc.T("设备规则：{0}", string.IsNullOrWhiteSpace(_currentDevice.RuleName)
            ? Loc.T("无规则")
            : _currentDevice.RuleName);

    // ===== 文件规则 =====

    private bool _realtimeEnabled;
    /// <summary>是否启用实时写入</summary>
    public bool RealtimeEnabled
    {
        get => _realtimeEnabled;
        set
        {
            if (SetProperty(ref _realtimeEnabled, value) && _fileRule is not null)
            {
                _fileRule.RealtimeEnabled = value;
                SaveFileRuleOnly();
            }
        }
    }

    private string _fileDirectory = string.Empty;
    /// <summary>导出目录</summary>
    public string FileDirectory
    {
        get => _fileDirectory;
        set
        {
            if (SetProperty(ref _fileDirectory, value ?? string.Empty) && _fileRule is not null)
            {
                _fileRule.Directory = _fileDirectory;
                SaveFileRuleOnly();
                RaisePropertyChanged(nameof(PreviewFilePath));
            }
        }
    }

    private string _customFileName = string.Empty;
    /// <summary>自定义文件名（不含扩展名）</summary>
    public string CustomFileName
    {
        get => _customFileName;
        set
        {
            if (SetProperty(ref _customFileName, value ?? string.Empty) && _fileRule is not null)
            {
                _fileRule.FileName = _customFileName;
                SaveFileRuleOnly();
                RaisePropertyChanged(nameof(PreviewFilePath));
            }
        }
    }

    private string _fileFormat = FileExportFormats.Csv;
    /// <summary>导出类型：csv / txt / hex / json</summary>
    public string FileFormat
    {
        get => _fileFormat;
        set
        {
            if (SetProperty(ref _fileFormat, value ?? FileExportFormats.Csv) && _fileRule is not null)
            {
                _fileRule.Format = _fileFormat;
                SaveFileRuleOnly();
                RaisePropertyChanged(nameof(PreviewFilePath));
            }
        }
    }

    /// <summary>当前配置下的完整文件路径预览</summary>
    public string PreviewFilePath
    {
        get
        {
            if (_currentServer is null || _currentDevice is null || _fileRule is null)
                return string.Empty;

            string template = string.IsNullOrWhiteSpace(_fileRule.FileName)
                ? "{device}_{date}"
                : _fileRule.FileName.Trim();
            DateTime now = DateTime.Now;
            string name = template
                .Replace("{port}", _currentDevice.DeviceId)
                .Replace("{device}", _currentDevice.DeviceId)
                .Replace("{model}", _currentDevice.Model)
                .Replace("{datetime}", now.ToString("yyyyMMdd_HHmmss"))
                .Replace("{date}", now.ToString("yyyyMMdd"))
                .Replace("{time}", now.ToString("HHmmss"));
            string directory = string.IsNullOrWhiteSpace(_fileRule.Directory)
                ? AppPaths.DefaultExportDirectory
                : _fileRule.Directory;
            return Path.Combine(directory, name + FileExportFormats.GetExtension(_fileRule.Format));
        }
    }

    public RelayCommand AddCommandCommand { get; }
    public RelayCommand DeleteCommandCommand { get; }
    public RelayCommand EditSelectedCommand { get; }
    public RelayCommand MoveSelectedUpCommand { get; }
    public RelayCommand MoveSelectedDownCommand { get; }
    public RelayCommand<MqttCommandRule> MoveCommandUpCommand { get; }
    public RelayCommand<MqttCommandRule> MoveCommandDownCommand { get; }
    public RelayCommand SaveRuleCommand { get; }
    public RelayCommand AddChartRuleCommand { get; }
    public RelayCommand EditChartRuleCommand { get; }
    public RelayCommand DeleteChartRuleCommand { get; }
    public RelayCommand SendSelectedCommand { get; }
    public RelayCommand<MqttCommandRule> SendRuleCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }

    public MqttRuleEditorViewModel(MqttViewModel owner)
    {
        _owner = owner;
        _owner.CommandRunner.StatusReported += message => CommandStatus = message;
        AddCommandCommand = new RelayCommand(AddCommand);
        DeleteCommandCommand = new RelayCommand(DeleteCommand);
        EditSelectedCommand = new RelayCommand(EditSelected);
        MoveSelectedUpCommand = new RelayCommand(() => MoveCommand(SelectedCommand, -1));
        MoveSelectedDownCommand = new RelayCommand(() => MoveCommand(SelectedCommand, 1));
        MoveCommandUpCommand = new RelayCommand<MqttCommandRule>(command => MoveCommand(command, -1));
        MoveCommandDownCommand = new RelayCommand<MqttCommandRule>(command => MoveCommand(command, 1));
        SaveRuleCommand = new RelayCommand(SaveRuleFile);
        AddChartRuleCommand = new RelayCommand(AddChartRule, () => HasDevice);
        EditChartRuleCommand = new RelayCommand(EditChartRule, () => SelectedChart is not null);
        DeleteChartRuleCommand = new RelayCommand(DeleteChartRule, () => SelectedChart is not null);
        SendSelectedCommand = new RelayCommand(() => SendRule(SelectedCommand));
        SendRuleCommand = new RelayCommand<MqttCommandRule>(SendRule);
        BrowseFolderCommand = new RelayCommand(BrowseFolder, () => HasDevice);
    }

    /// <summary>上下文刷新：服务器/设备或主题规则变化时调用；同设备不重载命令，避免丢失未保存编辑</summary>
    public void RefreshContext()
    {
        var server = _owner.SelectedServer;
        var device = _owner.SelectedDevice;

        string nextKey = server is not null && device is not null
            ? MakeDeviceKey(server, device)
            : string.Empty;
        if (!string.Equals(_loadedDeviceKey, nextKey, StringComparison.Ordinal) &&
            _loadedDeviceKey.Length > 0 &&
            _currentServer is not null && _currentDevice is not null)
        {
            SaveRuleFile(_currentServer, _currentDevice, _loadedDeviceKey);
        }

        _currentServer = server;
        _currentDevice = device;

        TopicRows.Clear();
        if (server is not null)
        {
            foreach (var rule in server.TopicRules)
            {
                string model = string.IsNullOrWhiteSpace(server.DefaultModel) ? "+" : server.DefaultModel;
                string topic = device is not null
                    ? MqttViewModel.ResolveRuleTopic(server, device, rule)
                    : server.BuildTopic(model, "+", rule.Name);
                TopicRows.Add(new MqttRuleTopicRow
                {
                    Name = rule.Name,
                    DirectionText = rule.DirectionText,
                    Topic = topic
                });
            }
        }

        RaisePropertyChanged(nameof(HasDevice));
        RaisePropertyChanged(nameof(HasNoDevice));
        RaisePropertyChanged(nameof(DeviceSummary));
        RaisePropertyChanged(nameof(RuleNameText));
        BrowseFolderCommand.RaiseCanExecuteChanged();

        LoadForDevice(server, device);
    }

    private void LoadForDevice(MqttServerInfo? server, MqttDeviceInfo? device)
    {
        if (server is null || device is null)
        {
            _owner.CommandRunner.StopAll();
            _loadedDeviceKey = string.Empty;
            _fileRule = null;
            Commands.Clear();
            Charts.Clear();
            SelectedCommand = null;
            SelectedChart = null;
            CommandStatus = string.Empty;
            RaiseFileRuleProperties();
            return;
        }

        string key = MakeDeviceKey(server, device);
        if (string.Equals(_loadedDeviceKey, key, StringComparison.Ordinal))
            return;

        _owner.CommandRunner.StopAll();
        _loadedDeviceKey = key;

        var ruleFile = JsonFile.Load(GetRulePath(key), () => CreateDefaultRuleFile(device));
        Commands.Clear();
        foreach (var command in ruleFile.Commands ?? new List<MqttCommandRule>())
            Commands.Add(command);
        SelectedCommand = Commands.FirstOrDefault();

        Charts.Clear();
        foreach (var chart in ruleFile.Charts ?? new List<MqttChartRule>())
            Charts.Add(chart);
        SelectedChart = Charts.FirstOrDefault();

        _fileRule = FileRuleStore.Load(key);
        _realtimeEnabled = _fileRule.RealtimeEnabled;
        _fileDirectory = _fileRule.Directory;
        _customFileName = _fileRule.FileName;
        _fileFormat = _fileRule.Format;
        RaiseFileRuleProperties();
        CommandStatus = string.Empty;
    }

    private void AddCommand()
    {
        if (!HasDevice)
        {
            CommandStatus = Loc.T("请先选择连接设备");
            return;
        }

        var draft = new MqttCommandRule
        {
            Name = Loc.T("新命令"),
            TargetTopic = "downlink",
            Format = "hex",
            Payload = string.Empty,
            QoS = 1,
            ExpectTopic = "uplink",
            TimeoutMs = 2000,
            Enabled = true
        };

        var window = new MqttCommandEditorWindow(draft, GetTopicRuleNames());
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        if (window.ShowDialog() != true)
            return;

        Commands.Add(window.ResultCommand);
        SelectedCommand = window.ResultCommand;
        CommandStatus = Loc.T("已新增命令，编辑后请点击保存规则");
    }

    private void EditSelected()
    {
        var current = SelectedCommand;
        if (current is null)
            return;

        var window = new MqttCommandEditorWindow(Clone(current), GetTopicRuleNames());
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        if (window.ShowDialog() != true)
            return;

        _owner.CommandRunner.Forget(current);
        int index = Commands.IndexOf(current);
        if (index >= 0)
            Commands[index] = window.ResultCommand;
        SelectedCommand = window.ResultCommand;
        CommandStatus = Loc.T("命令已修改，请点击保存规则");
    }

    private void MoveCommand(MqttCommandRule? command, int offset)
    {
        if (command is null)
            return;

        int from = Commands.IndexOf(command);
        int to = from + offset;
        if (from < 0 || to < 0 || to >= Commands.Count)
            return;

        Commands.Move(from, to);
        SelectedCommand = command;
    }

    private List<string> GetTopicRuleNames()
    {
        var names = _currentServer?.TopicRules
            .Select(r => r.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();
        if (names.Count == 0)
        {
            names.Add("downlink");
            names.Add("uplink");
        }
        return names;
    }

    private void DeleteCommand()
    {
        if (SelectedCommand is null)
            return;

        MqttCommandRule target = SelectedCommand;
        _owner.CommandRunner.Forget(target);
        int index = Commands.IndexOf(target);
        Commands.Remove(target);
        SelectedCommand = Commands.Count == 0
            ? null
            : Commands[Math.Min(Math.Max(index, 0), Commands.Count - 1)];
        CommandStatus = Loc.T("已删除命令");
    }

    private void SendRule(MqttCommandRule? rule)
    {
        if (rule is null)
            return;

        _owner.CommandRunner.Execute(rule);
    }

    private void SaveRuleFile()
    {
        if (_currentServer is null || _currentDevice is null)
            return;

        SaveRuleFile(_currentServer, _currentDevice, MakeDeviceKey(_currentServer, _currentDevice), notify: true);
        CommandStatus = Loc.T("规则文件已保存");
    }

    private void SaveRuleFile(MqttServerInfo server, MqttDeviceInfo device, string key, bool notify = false)
    {
        // 快捷命令与图表解析规则同在设备规则文件里，保存时两份都写入
        var file = new MqttRuleFile
        {
            Name = string.IsNullOrWhiteSpace(device.RuleName) ? "default" : device.RuleName,
            Model = device.Model,
            Commands = Commands.Select(Clone).ToList(),
            Charts = Charts.Select(MqttRuleStore.Clone).ToList()
        };
        MqttRuleStore.Save(server, device, file);
        if (notify)
            _owner.NotifyRuleFileSaved(server, device);
    }

    /// <summary>图表解析规则由粘贴模板保存后，重新从规则文件加载 charts 节（不动未保存的快捷命令）</summary>
    public void ReloadCharts(MqttServerInfo server, MqttDeviceInfo device)
    {
        if (_currentServer is null || _currentDevice is null)
            return;

        if (!string.Equals(MakeDeviceKey(_currentServer, _currentDevice),
                MakeDeviceKey(server, device), StringComparison.Ordinal))
            return;

        var ruleFile = MqttRuleStore.Load(server, device);
        string? selectedChart = SelectedChart?.Chart;
        Charts.Clear();
        foreach (var chart in ruleFile.Charts ?? new List<MqttChartRule>())
            Charts.Add(chart);
        SelectedChart = Charts.FirstOrDefault(c =>
                string.Equals(c.Chart, selectedChart, StringComparison.Ordinal))
            ?? Charts.FirstOrDefault();
    }

    private void AddChartRule()
    {
        if (!HasDevice)
        {
            CommandStatus = Loc.T("请先选择连接设备");
            return;
        }

        var draft = new MqttChartRule
        {
            Chart = Loc.T("新图表"),
            Topic = "uplink",
            Payload = "auto",
            Fields = new List<MqttChartFieldRule>
            {
                new()
                {
                    Key = "value",
                    Label = Loc.T("数值"),
                    Parse = new MqttFieldParseRule { Mode = "direct", Format = "json" }
                }
            }
        };

        var window = new MqttChartRuleEditorWindow(draft, GetTopicRuleNames());
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        if (window.ShowDialog() != true)
            return;

        Charts.Add(window.ResultRule);
        SelectedChart = window.ResultRule;
        CommandStatus = Loc.T("已新增图表解析规则，编辑后请点击保存规则");
    }

    private void EditChartRule()
    {
        var current = SelectedChart;
        if (current is null)
            return;

        var window = new MqttChartRuleEditorWindow(
            MqttRuleStore.Clone(current), GetTopicRuleNames());
        if (Application.Current?.MainWindow is { } owner)
            window.Owner = owner;
        if (window.ShowDialog() != true)
            return;

        int index = Charts.IndexOf(current);
        if (index >= 0)
            Charts[index] = window.ResultRule;
        SelectedChart = window.ResultRule;
        CommandStatus = Loc.T("图表解析规则已修改，请点击保存规则");
    }

    private void DeleteChartRule()
    {
        var target = SelectedChart;
        if (target is null)
            return;

        int index = Charts.IndexOf(target);
        Charts.Remove(target);
        SelectedChart = Charts.Count == 0
            ? null
            : Charts[Math.Min(Math.Max(index, 0), Charts.Count - 1)];
        CommandStatus = Loc.T("已删除图表解析规则，请点击保存规则");
    }

    private static MqttCommandRule Clone(MqttCommandRule source) => new()
    {
        Name = source.Name,
        TargetTopic = source.TargetTopic,
        Format = source.Format,
        Payload = source.Payload,
        QoS = source.QoS,
        Retain = source.Retain,
        ExpectTopic = source.ExpectTopic,
        TimeoutMs = source.TimeoutMs,
        RepeatMs = source.RepeatMs,
        Enabled = source.Enabled
    };

    private static MqttRuleFile CreateDefaultRuleFile(MqttDeviceInfo device) => new()
    {
        Name = string.IsNullOrWhiteSpace(device.RuleName) ? "default" : device.RuleName,
        Model = device.Model,
        Commands = new List<MqttCommandRule>
        {
            new()
            {
                Name = "读取 58H", TargetTopic = "downlink", Format = "hex",
                Payload = "7B0468005A", QoS = 1, ExpectTopic = "uplink", TimeoutMs = 2000
            },
            new()
            {
                Name = "读取 5AH", TargetTopic = "downlink", Format = "hex",
                Payload = "7B045A0058", QoS = 1, ExpectTopic = "uplink", TimeoutMs = 2000
            },
            new()
            {
                Name = "自动跟查 58H/5AH", TargetTopic = "downlink", Format = "hex",
                Payload = "7B0468005A", QoS = 1, ExpectTopic = "uplink",
                TimeoutMs = 2000, RepeatMs = 1000
            }
        }
    };

    private static string MakeDeviceKey(MqttServerInfo server, MqttDeviceInfo device)
        => MqttRuleStore.MakeDeviceKey(server, device);

    private static string GetRulePath(string key)
        => MqttRuleStore.GetRulePath(key);

    private void RaiseFileRuleProperties()
    {
        RaisePropertyChanged(nameof(RealtimeEnabled));
        RaisePropertyChanged(nameof(FileDirectory));
        RaisePropertyChanged(nameof(CustomFileName));
        RaisePropertyChanged(nameof(FileFormat));
        RaisePropertyChanged(nameof(PreviewFilePath));
    }

    private void SaveFileRuleOnly()
    {
        if (_loadedDeviceKey.Length == 0 || _fileRule is null)
            return;

        FileRuleStore.Save(_loadedDeviceKey, _fileRule);
    }

    private void BrowseFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("选择导出目录")
        };
        if (!string.IsNullOrWhiteSpace(FileDirectory) && Directory.Exists(FileDirectory))
            dialog.InitialDirectory = FileDirectory;

        if (dialog.ShowDialog() == true)
            FileDirectory = dialog.FolderName;
    }
}
