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

        // 协议/覆盖层切换时关闭查找弹窗：视图常驻后不再触发 Unloaded
        if (DataContext is MainViewModel mainViewModel)
            mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            if (DataContext is MainViewModel mainViewModel)
                mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
            // 释放常驻协议页的热插拔监听等资源
            if (DataContext is IDisposable disposable)
                disposable.Dispose();
        };
    }

    private void OnMainViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.CurrentProtocol) or nameof(MainViewModel.HasOverlay)))
            return;

        CloseAllFindDialogs();
    }

    /// <summary>关闭各协议工作区仍打开的查找弹窗（切换协议或打开覆盖层时）</summary>
    private void CloseAllFindDialogs()
    {
        foreach (var host in FindDescendants<MultiSerialTool.Shared.Find.IFindHost>(RightContentHost))
            host.CloseFind();
    }

    /// <summary>沿可视化树查找指定类型的全部后代节点</summary>
    private static IEnumerable<T> FindDescendants<T>(System.Windows.DependencyObject? node) where T : class
    {
        if (node is null)
            yield break;

        if (node is T match)
            yield return match;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            foreach (var found in FindDescendants<T>(VisualTreeHelper.GetChild(node, i)))
                yield return found;
        }
    }

    /// <summary>Esc：在设置/日志覆盖层时返回设备区；Ctrl+F：按当前页面打开查找</summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (e.Handled)
            return;

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control
            && DataContext is MainViewModel { HasOverlay: false })
        {
            if (TryOpenFindForCurrentPage())
                e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape)
            return;

        if (DataContext is MainViewModel { HasOverlay: true } main)
        {
            main.ShowWorkspaceCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>把 Ctrl+F 交给当前协议工作区（串口/MQTT 各自查找自己的日志）</summary>
    private bool TryOpenFindForCurrentPage()
    {
        var host = FindDescendant<MultiSerialTool.Shared.Find.IFindHost>(RightContentHost);
        if (host is null)
            return false;

        host.OpenFind();
        return true;
    }

    /// <summary>沿可视化树查找指定类型的后代节点</summary>
    private static T? FindDescendant<T>(System.Windows.DependencyObject? node) where T : class
    {
        if (node is null)
            return null;

        if (node is T match && node is UIElement { IsVisible: true })
            return match;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var found = FindDescendant<T>(VisualTreeHelper.GetChild(node, i));
            if (found is not null)
                return found;
        }

        return null;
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