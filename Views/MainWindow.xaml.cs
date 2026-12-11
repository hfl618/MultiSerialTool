using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;
using MultiSerialTool.Models;
using MultiSerialTool.Protocols.Instruments;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Views;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>
    /// 状态栏时钟定时器：与日志/测试记录同源，均取 DateTime.Now。
    /// 每秒刷新一次，显示完整日期与时、分、秒，作为测试记录时间基准。
    /// </summary>
    private readonly DispatcherTimer _clockTimer;

    /// <summary>示波器窗口单例：重复点击菜单时聚焦已有窗口，避免开多个 SCPI 连接</summary>
    private ScopeDemoWindow? _scopeWindow;

    public MainWindow()
    {
        InitializeComponent();

        try
        {
            Title = AppInfo.FullName;
        }
        catch
        {
            // 标题设置失败时保留 XAML 中的默认标题
        }

        // 立即刷新一次，避免启动后 1 秒内仍显示占位文本
        UpdateClock();

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            // 释放常驻协议页的热插拔监听等资源
            if (DataContext is IDisposable disposable)
                disposable.Dispose();
        };
    }

    /// <summary>Esc：在设置/日志覆盖层时返回设备区；主界面本身不关闭</summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (e.Handled || e.Key != Key.Escape)
            return;

        if (DataContext is MainViewModel { HasOverlay: true } main)
        {
            main.ShowWorkspaceCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 更新状态栏时间。格式与日志时间戳保持同一时间源（本机系统时间 DateTime.Now），
    /// 状态栏显示值即可直接作为测试记录时间引用。
    /// </summary>
    private void UpdateClock()
    {
        ClockItem.Content = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>仪器 → 示波器：打开 MDO3024 实时采集窗口（单例）</summary>
    private void OpenScope_Click(object sender, DevExpress.Xpf.Bars.ItemClickEventArgs e)
    {
        if (_scopeWindow is { IsLoaded: true })
        {
            if (_scopeWindow.WindowState == WindowState.Minimized)
                _scopeWindow.WindowState = WindowState.Normal;
            _scopeWindow.Activate();
            return;
        }

        var scope = new ScopeDemoWindow { Owner = this };
        scope.Closed += (_, _) =>
        {
            _scopeWindow = null;
            // 关闭子窗口后把前台交还主界面，避免主窗口被其他程序压到后面
            Activate();
        };
        _scopeWindow = scope;
        scope.Show();
    }
}