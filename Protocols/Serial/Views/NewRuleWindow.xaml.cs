using System.IO;
using System.Windows;
using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Serial
{
    /// <summary>
    /// 新建规则弹窗：填写规则名称，可选复制一份现有规则作为起点。
    /// 规则名即规则文件名（落在用户层 Rules 目录），确定后由
    /// <see cref="RuleEditorViewModel"/> 落盘、刷新下拉并绑定当前端口。
    /// </summary>
    public partial class NewRuleWindow : Window
    {
        /// <summary>确定后的规则名称（已去首尾空格）</summary>
        public string RuleName { get; private set; } = string.Empty;

        /// <summary>复制来源规则名；null 表示创建空白规则</summary>
        public string? TemplateName { get; private set; }

        /// <summary>已存在的规则名（含出厂与用户层），用于重名与模板下拉</summary>
        private readonly IReadOnlyList<string> _existingNames;

        public NewRuleWindow(IEnumerable<string> existingNames, int pendingCommandCount = 0)
        {
            InitializeComponent();

            _existingNames = existingNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();

            TemplateBox.Items.Add(Loc.T("空白规则"));
            foreach (var name in _existingNames)
                TemplateBox.Items.Add(name);
            TemplateBox.SelectedIndex = 0;

            // 从“无规则”建规则时，侧边栏里的临时命令会整体写入，这里先讲清楚
            if (pendingCommandCount > 0)
            {
                PendingText.Text = Loc.T("将把侧边栏当前 {0} 条命令一并存入新规则", pendingCommandCount);
                PendingText.Visibility = Visibility.Visible;
            }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            string name = (NameBox.Text ?? string.Empty).Trim();

            if (name.Length == 0)
            {
                System.Windows.MessageBox.Show(this, Loc.T("规则名称不能为空"), Loc.T("错误"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                NameBox.Focus();
                return;
            }

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('\\') || name.Contains('/'))
            {
                System.Windows.MessageBox.Show(this, Loc.T("规则名称不能包含文件名非法字符"), Loc.T("错误"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                NameBox.Focus();
                return;
            }

            if (string.Equals(name, DeviceRuleCache.None, StringComparison.Ordinal))
            {
                System.Windows.MessageBox.Show(this, Loc.T("“（无规则）”是保留名称，请换一个"), Loc.T("错误"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                NameBox.Focus();
                return;
            }

            // 同名会被当成同一份规则（用户层覆盖出厂层），这里直接拦住，避免误覆盖已有规则
            if (_existingNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
            {
                System.Windows.MessageBox.Show(this,
                    Loc.T("同名规则已存在：{0}，请换一个名称", name), Loc.T("错误"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                NameBox.Focus();
                return;
            }

            RuleName = name;
            TemplateName = TemplateBox.SelectedIndex > 0 ? TemplateBox.SelectedItem as string : null;
            DialogResult = true;
        }
    }
}
