using System.Windows;
using System.Windows.Controls;
using MultiSerialTool.Models.Localization;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>MQTT 快捷命令编辑窗口：新增或编辑一条命令，取消不修改原对象。</summary>
public partial class MqttCommandEditorWindow : Window
{
    public MqttCommandRule ResultCommand { get; private set; }

    public MqttCommandEditorWindow(MqttCommandRule source, IEnumerable<string> topicNames)
    {
        InitializeComponent();

        var names = topicNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TopicInput.ItemsSource = names;
        ExpectInput.ItemsSource = names;
        QosInput.ItemsSource = new[] { 0, 1, 2 };

        NameInput.Text = source.Name;
        TopicInput.Text = source.TargetTopic;
        SelectFormat(source.Format);
        PayloadInput.Text = source.Payload;
        QosInput.SelectedItem = Math.Clamp(source.QoS, 0, 2);
        RetainInput.IsChecked = source.Retain;
        ExpectInput.Text = source.ExpectTopic;
        TimeoutInput.Text = source.TimeoutMs.ToString();
        RepeatInput.Text = source.RepeatMs.ToString();
        EnabledInput.IsChecked = source.Enabled;

        ResultCommand = source;
    }

    /// <summary>按规则里的格式值选中下拉项，未知值回退为 HEX 文本</summary>
    private void SelectFormat(string? format)
    {
        string value = string.IsNullOrWhiteSpace(format) ? "hex" : format.Trim();
        foreach (var item in FormatInput.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, value, StringComparison.OrdinalIgnoreCase))
            {
                FormatInput.SelectedItem = item;
                return;
            }
        }
        FormatInput.SelectedIndex = 0;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string name = NameInput.Text.Trim();
        string target = TopicInput.Text.Trim();
        if (name.Length == 0 || target.Length == 0)
        {
            MessageBox.Show(this,
                Loc.T("请填写命令名称和目标主题"),
                Loc.T("命令设置"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int timeout = int.TryParse(TimeoutInput.Text.Trim(), out int t) && t >= 0 ? t : 2000;
        int repeat = int.TryParse(RepeatInput.Text.Trim(), out int r) && r >= 0 ? r : 0;
        int qos = QosInput.SelectedItem is int selectedQos ? selectedQos : 0;

        ResultCommand = new MqttCommandRule
        {
            Name = name,
            TargetTopic = target,
            Format = (FormatInput.SelectedItem as ComboBoxItem)?.Tag as string ?? "hex",
            Payload = PayloadInput.Text,
            QoS = qos,
            Retain = RetainInput.IsChecked == true,
            ExpectTopic = ExpectInput.Text.Trim(),
            TimeoutMs = timeout,
            RepeatMs = repeat,
            Enabled = EnabledInput.IsChecked == true
        };
        DialogResult = true;
    }
}
