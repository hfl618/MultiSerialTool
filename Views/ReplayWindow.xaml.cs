using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Shared;

namespace MultiSerialTool.Views;

/// <summary>
/// 导入回放：读取实时写入产生的记录文件，一次性注入当前串口或界面。
/// 日志与图表保留记录中的原始时间戳，但不等待原始间隔。
/// </summary>
public partial class ReplayWindow : Window
{
    /// <summary>每导入多少行让出一次 UI 线程并刷新进度</summary>
    private const int YieldEvery = 100;

    private readonly SerialWorkspaceViewModel _workspace;
    private readonly SerialDeviceInfo _device;

    private ReplayLog? _log;
    private bool _closed;
    private bool _importing;
    private bool _cancelRequested;

    public ReplayWindow(SerialWorkspaceViewModel workspace, SerialDeviceInfo device)
    {
        InitializeComponent();

        _workspace = workspace;
        _device = device;

        _workspace.PropertyChanged += OnWorkspacePropertyChanged;
        _device.PropertyChanged += OnDevicePropertyChanged;

        // Esc 关闭窗口：正在导入时由 OnClosed 取消，避免后台继续注入
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            Close();
            e.Handled = true;
        };

        UpdateButtons();
    }

    /// <summary>同一工作区、同一设备是否已有回放窗口</summary>
    public bool Matches(SerialWorkspaceViewModel workspace, SerialDeviceInfo device)
        => ReferenceEquals(_workspace, workspace) && ReferenceEquals(_device, device);

    /// <summary>目标：0=当前串口，1=只喂界面</summary>
    private bool IsPortTarget => TargetBox.SelectedIndex == 0;

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (_importing)
            return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要回放的文件"),
            Filter = "回放文件 (*.csv;*.txt;*.hex;*.jsonl)|*.csv;*.txt;*.hex;*.jsonl|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await LoadFileAsync(dialog.FileName);
    }

    /// <summary>读取并解析回放文件：浏览按钮与冒烟测试共用。</summary>
    private async Task LoadFileAsync(string path)
    {
        Progress.Value = 0;
        FilePathBox.Text = path;
        FileInfoText.Text = Loc.T("解析中…");
        StatusText.Text = string.Empty;
        _log = null;
        UpdateButtons();

        try
        {
            var log = await Task.Run(() => ReplayLogReader.Read(path));
            if (_closed)
                return;

            _log = log;
            if (log.Entries.Count == 0)
            {
                FileInfoText.Text = Loc.T("回放文件为空或无法解析");
            }
            else
            {
                string info = Loc.T("共 {0} 行，时长 {1}",
                                    log.Entries.Count, FormatDuration(log.Duration));
                if (!log.HasTimestamps)
                    info += "；" + Loc.T("该文件没有时间戳，按导入顺序写入");
                FileInfoText.Text = info;
            }
        }
        catch (Exception ex)
        {
            if (_closed)
                return;

            FileInfoText.Text = Loc.T("回放文件读取失败：{0}", ex.Message);
        }

        UpdateButtons();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_log is not { Entries.Count: > 0 } log || _importing)
            return;

        if (!ReferenceEquals(_workspace.Device, _device))
        {
            StatusText.Text = Loc.T("当前选中设备已切换，导入已停止");
            return;
        }

        if (IsPortTarget && _device.State != DeviceState.Connected)
        {
            System.Windows.MessageBox.Show(this,
                Loc.T("当前串口未连接，无法导入到串口；可把目标改为「只喂界面」"),
                Loc.T("导入回放"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _importing = true;
        _cancelRequested = false;
        Progress.Value = 0;
        StatusText.Text = Loc.T("正在导入…");
        UpdateButtons();

        int total = log.Entries.Count;
        int sent = 0;

        try
        {
            foreach (var entry in log.Entries)
            {
                if (_cancelRequested || _closed)
                    break;

                InjectEntry(entry);
                sent++;

                if (sent % YieldEvery == 0)
                {
                    Progress.Value = sent / (double)total;
                    StatusText.Text = Loc.T("已导入 {0} / {1} 行", sent, total);
                    await Task.Yield();
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.T("导入失败：{0}", ex.Message);
            _importing = false;
            UpdateButtons();
            return;
        }

        _importing = false;
        UpdateButtons();

        if (_closed)
            return;

        if (sent < total)
        {
            StatusText.Text = Loc.T("已停止");
        }
        else
        {
            Progress.Value = 1;
            StatusText.Text = Loc.T("导入完成");
        }
    }

    /// <summary>按目标写出或注入一条记录；界面注入保留记录中的原始时间</summary>
    private void InjectEntry(ReplayEntry entry)
    {
        if (IsPortTarget)
        {
            // 当前串口：TX/RX 行都按发送写出
            _workspace.ReplaySubmitTx(entry.HexText);

            // 同时把 RX 行喂给图表解析；日志已由发送侧记录，这里不重复写
            if (!entry.IsTx)
                _workspace.ReplayRx(entry.Time ?? DateTime.Now, entry.Bytes, logEntry: false);
            return;
        }

        DateTime time = entry.Time ?? DateTime.Now;
        if (entry.IsTx)
            _workspace.ReplayAppendTx(time, entry.Bytes);
        else
            _workspace.ReplayRx(time, entry.Bytes);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_importing)
            return;

        _cancelRequested = true;
        StatusText.Text = Loc.T("已停止");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>切换设备：注入目标已失效，停止导入</summary>
    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SerialWorkspaceViewModel.Device)
            && !ReferenceEquals(_workspace.Device, _device))
        {
            _cancelRequested = true;
        }
    }

    /// <summary>导入到串口时端口断开：停止，避免逐行报发送失败</summary>
    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SerialDeviceInfo.State)
            && IsPortTarget
            && _device.State != DeviceState.Connected)
        {
            _cancelRequested = true;
        }
    }

    private void UpdateButtons()
    {
        BrowseButton.IsEnabled = !_importing;
        TargetBox.IsEnabled = !_importing;
        StartButton.IsEnabled = !_importing && _log is { Entries.Count: > 0 };
        StopButton.IsEnabled = _importing;
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;

        return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _cancelRequested = true;
        // 构造期间 InitializeComponent 抛异常时字段尚未赋值，这里按空值跳过
        if (_workspace is not null)
            _workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        if (_device is not null)
            _device.PropertyChanged -= OnDevicePropertyChanged;
        base.OnClosed(e);
    }
}
