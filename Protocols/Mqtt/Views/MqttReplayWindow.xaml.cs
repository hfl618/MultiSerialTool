using System.IO;
using System.Windows;
using System.Windows.Controls;
using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 回放导入窗口：选择记录文件并导入到指定回放设备的图表数据源。
/// 解析在后台线程执行，保留记录原始时间戳；只影响该回放设备，不写实时日志与落盘。
/// </summary>
public partial class MqttReplayWindow : Window
{
    private readonly MqttViewModel _vm;
    private readonly MqttDeviceInfo _device;

    private CancellationTokenSource? _cts;
    private bool _importing;

    public MqttReplayWindow(MqttViewModel vm, MqttServerInfo server, MqttDeviceInfo device)
    {
        InitializeComponent();
        _vm = vm;
        _device = device;

        DeviceText.Text = Loc.T("目标回放设备：{0}", device.DeviceId);
        StatusText.Text = Loc.T("选择记录文件后点击“开始导入”");
        UpdateButtons();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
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

        FilePathBox.Text = dialog.FileName;
    }

    private void FilePathBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateButtons();

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_importing)
            return;

        string path = FilePathBox.Text.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            StatusText.Text = Loc.T("请选择存在的回放文件");
            return;
        }

        _importing = true;
        _cts = new CancellationTokenSource();
        UpdateButtons();
        Progress.Value = 0;
        StatusText.Text = Loc.T("正在导入…");

        try
        {
            var progress = new Progress<double>(value => Progress.Value = value);
            var result = await _vm.ImportReplayAsync(
                _device, path, replace: ChkAppend.IsChecked != true, progress, _cts.Token);
            StatusText.Text = result.Message;
            if (result.Ok)
                Progress.Value = 1;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.T("已取消");
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.T("导入失败：{0}", ex.Message);
        }
        finally
        {
            _importing = false;
            _cts?.Dispose();
            _cts = null;
            UpdateButtons();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_importing)
            return;
        _cts?.Cancel();
        StatusText.Text = Loc.T("正在停止…");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateButtons()
    {
        BrowseButton.IsEnabled = !_importing;
        ChkAppend.IsEnabled = !_importing;
        StopButton.IsEnabled = _importing;
        CloseButton.IsEnabled = !_importing;
        StartButton.IsEnabled = !_importing && !string.IsNullOrWhiteSpace(FilePathBox.Text);
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        base.OnClosed(e);
    }
}
