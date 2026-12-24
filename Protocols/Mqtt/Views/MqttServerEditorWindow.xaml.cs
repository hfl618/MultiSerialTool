using System.Collections.ObjectModel;
using System.Windows;
using MultiSerialTool.Models.Localization;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 服务器设置窗口：编辑服务器地址、默认型号、主题模板与默认主题规则。
/// 只在点击“确定”后由调用方应用结果，取消不会修改原服务器。
/// </summary>
public partial class MqttServerEditorWindow : Window
{
    private readonly ObservableCollection<MqttTopicRule> _rules = new();

    public string ResultName { get; private set; } = string.Empty;
    public string ResultHost { get; private set; } = string.Empty;
    public int ResultPort { get; private set; } = 1883;
    public string ResultUsername { get; private set; } = string.Empty;
    public string ResultPassword { get; private set; } = string.Empty;
    public string ResultClientId { get; private set; } = string.Empty;
    public string ResultModel { get; private set; } = string.Empty;
    public string ResultTemplate { get; private set; } = MqttDefaultTopics.DefaultTemplate;
    public IReadOnlyList<MqttTopicRule> ResultRules => _rules;

    public MqttServerEditorWindow(MqttServerInfo? source = null)
    {
        InitializeComponent();

        if (source is not null)
        {
            NameInput.Text = source.Name;
            HostInput.Text = source.Host;
            PortInput.Text = source.Port.ToString();
            UsernameInput.Text = source.Username;
            PasswordInput.Password = source.Password;
            ClientIdInput.Text = source.ClientId;
            ModelInput.Text = source.DefaultModel;
            TemplateInput.Text = source.TopicTemplate;
            foreach (var rule in source.TopicRules)
            {
                if (string.IsNullOrWhiteSpace(rule.Name))
                    continue;
                _rules.Add(new MqttTopicRule { Name = rule.Name, IsDeviceUplink = rule.IsDeviceUplink });
            }
        }
        else
        {
            NameInput.Text = Loc.T("新服务器");
            HostInput.Text = "127.0.0.1";
            PortInput.Text = "1883";
            TemplateInput.Text = MqttDefaultTopics.DefaultTemplate;
        }

        if (_rules.Count == 0)
        {
            foreach (var rule in MqttDefaultTopics.CreateRules())
                _rules.Add(rule);
        }

        RulesList.ItemsSource = _rules;
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        string name = "newtopic";
        int suffix = 1;
        while (_rules.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = $"newtopic{suffix++}";

        var rule = new MqttTopicRule { Name = name, IsDeviceUplink = true };
        _rules.Add(rule);
        RulesList.SelectedItem = rule;
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (RulesList.SelectedItem is MqttTopicRule rule)
            _rules.Remove(rule);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string name = NameInput.Text.Trim();
        string host = HostInput.Text.Trim();
        if (name.Length == 0 || host.Length == 0 ||
            !int.TryParse(PortInput.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this,
                Loc.T("请填写服务器名称、Broker 地址和 1~65535 的有效端口"),
                Loc.T("服务器设置"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string template = TemplateInput.Text.Trim();
        if (!template.Contains("{deviceId}") || !template.Contains("{topic}"))
        {
            MessageBox.Show(this,
                Loc.T("主题模板必须包含 {deviceId} 和 {topic}"),
                Loc.T("服务器设置"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var normalized = new List<MqttTopicRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in _rules)
        {
            string ruleName = rule.Name.Trim();
            if (ruleName.Length == 0 || ruleName.IndexOfAny(new[] { '/', '+', '#', ' ', '\t' }) >= 0)
            {
                MessageBox.Show(this,
                    Loc.T("主题规则名不能为空，且不能包含 /、+、# 或空格"),
                    Loc.T("服务器设置"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!seen.Add(ruleName))
            {
                MessageBox.Show(this,
                    Loc.T("主题规则名重复：{0}", ruleName),
                    Loc.T("服务器设置"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            normalized.Add(new MqttTopicRule { Name = ruleName, IsDeviceUplink = rule.IsDeviceUplink });
        }

        ResultName = name;
        ResultHost = host;
        ResultPort = port;
        ResultUsername = UsernameInput.Text.Trim();
        ResultPassword = PasswordInput.Password;
        ResultClientId = ClientIdInput.Text.Trim();
        ResultModel = ModelInput.Text.Trim();
        ResultTemplate = template;

        _rules.Clear();
        foreach (var rule in normalized)
            _rules.Add(rule);

        DialogResult = true;
    }
}
