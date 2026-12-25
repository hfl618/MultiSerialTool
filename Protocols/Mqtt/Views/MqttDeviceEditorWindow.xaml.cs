using System.Windows;
using System.Windows.Controls;
using MultiSerialTool.Models.Localization;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 新增设备窗口：创建指定设备（预先登记，收到实时消息后自动变绿）或回放设备（导入记录文件）。
/// 可选沿用一台现有设备的图表规则；回放设备同时沿用其上行主题，保证完整主题规则能命中。
/// </summary>
public partial class MqttDeviceEditorWindow : Window
{
    private sealed record RuleSourceOption(MqttDeviceInfo? Device, string Display);

    private readonly MqttServerInfo _server;

    public string ResultDeviceId { get; private set; } = string.Empty;
    public string ResultName { get; private set; } = string.Empty;
    public string ResultModel { get; private set; } = string.Empty;
    public string ResultUplinkTopic { get; private set; } = string.Empty;
    public string ResultDownlinkTopic { get; private set; } = string.Empty;
    public MqttDeviceInfo? ResultRuleSource { get; private set; }

    public MqttDeviceEditorWindow(MqttServerInfo server, bool replay)
    {
        InitializeComponent();
        _server = server;

        ModelInput.Text = server.DefaultModel;

        var options = new List<RuleSourceOption>
        {
            new(null, Loc.T("（不沿用，新建空规则）"))
        };
        foreach (var device in server.Devices)
            options.Add(new RuleSourceOption(device, $"{device.DeviceId}（{device.SourceText}）"));
        RuleSourceBox.ItemsSource = options;
        RuleSourceBox.SelectedIndex = 0;

        TypeBox.SelectedIndex = replay ? 1 : 0;
        UpdateTypeHint();
    }

    private bool IsReplay => TypeBox.SelectedIndex == 1;

    private void TypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized)
            return;
        UpdateTypeHint();
    }

    private void UpdateTypeHint()
    {
        UplinkTopicInput.IsEnabled = !IsReplay;
        DownlinkTopicInput.IsEnabled = !IsReplay;

        if (IsReplay)
        {
            IdLabel.Text = Loc.T("回放设备名称");
            IdHint.Text = Loc.T("自动生成唯一设备 ID（replay:名称），作为独立图表数据源；导入文件只写它的图表，不参与实时匹配。");
            RuleSourceBox.ToolTip = Loc.T("提供图表解析规则与上行主题；选“不沿用”则需在图表页粘贴规则并保存");
        }
        else
        {
            IdLabel.Text = Loc.T("设备 ID");
            IdHint.Text = Loc.T("与自动发现相同的设备 ID 会归并为同一台：平时显示灰色，收到该设备消息后自动变绿。");
            RuleSourceBox.ToolTip = Loc.T("复制该设备的图表解析规则，便于新增后直接看图表");
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string input = IdInput.Text.Trim();
        if (input.Length == 0)
        {
            MessageBox.Show(this, Loc.T("请填写设备 ID 或回放设备名称"),
                Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (input.IndexOfAny(new[] { '/', '+', '#' }) >= 0)
        {
            MessageBox.Show(this, Loc.T("设备 ID 不能包含 /、+、#"),
                Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string deviceId;
        if (IsReplay)
        {
            deviceId = $"replay:{input}";
            int suffix = 2;
            while (_server.Devices.Any(d =>
                       string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)))
            {
                deviceId = $"replay:{input}_{suffix++}";
            }
        }
        else
        {
            deviceId = input;
            if (_server.Devices.Any(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, Loc.T("设备 ID“{0}”已存在", deviceId),
                    Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        string uplinkTopic = IsReplay ? string.Empty : UplinkTopicInput.Text.Trim();
        if (uplinkTopic.Length > 0 && !MqttTopicFilter.TryValidate(uplinkTopic, out string uplinkError))
        {
            MessageBox.Show(this, uplinkError,
                Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string downlinkTopic = IsReplay ? string.Empty : DownlinkTopicInput.Text.Trim();
        if (downlinkTopic.Length > 0)
        {
            if (!MqttTopicFilter.TryValidate(downlinkTopic, out string downlinkError))
            {
                MessageBox.Show(this, downlinkError,
                    Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (downlinkTopic.Contains('+') || downlinkTopic.Contains('#'))
            {
                MessageBox.Show(this, Loc.T("下行主题不能包含通配符 + 或 #"),
                    Loc.T("新增设备"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        ResultDeviceId = deviceId;
        ResultName = NameInput.Text.Trim();
        ResultModel = ModelInput.Text.Trim();
        ResultUplinkTopic = uplinkTopic;
        ResultDownlinkTopic = downlinkTopic;
        ResultRuleSource = (RuleSourceBox.SelectedItem as RuleSourceOption)?.Device;
        DialogResult = true;
    }
}
