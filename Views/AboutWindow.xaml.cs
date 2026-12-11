using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;

namespace MultiSerialTool.Views;

/// <summary>
/// 版本（关于）窗口交互逻辑。
/// </summary>
public partial class AboutWindow : Window
{
    private readonly AboutViewModel _viewModel = new();

    public AboutWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Closed += (_, _) => _viewModel.Dispose();

        // Run 位于 Hyperlink 内时不继承 DataContext，地址直接用代码填充
        GitHubUrlRun.Text = _viewModel.GitHubUrl;
        GitHubLink.NavigateUri = new Uri(_viewModel.GitHubUrl);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            Close();
            e.Handled = true;
        };
    }

    /// <summary>点击 GitHub 链接：用系统默认浏览器打开，异常保护</summary>
    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 浏览器打开失败不影响版本页使用
        }

        e.Handled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
