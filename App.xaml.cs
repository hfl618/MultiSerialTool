using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Services;
using MultiSerialTool.Services.Storage;
using MultiSerialTool.Services.Update;

namespace MultiSerialTool;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private const string Source = "App";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 加载上次语言偏好（嵌入静态资源，缺失时回退 zh-CN）
        LocalizationService.Instance.Initialize();

        // 全局异常挂钩：UI 线程、非 UI 线程、后台 Task 三处统一落日志
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // 任何进程退出路径（包括 Environment.Exit）都先冲刷实时导出文件
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushRealtimeRecorder();

        LogService.Current.Info(Source, "Startup",
            $"程序启动，版本 {GetType().Assembly.GetName().Version}，CLR {Environment.Version}");

        CleanupStaleExportHistory();

        // 启动静默检查更新：不弹窗、不阻断，结果留在 UpdateService.LastResult 供关于页展示
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await UpdateService.Current.CheckAsync();
                if (result.Available)
                {
                    LogService.Current.Info(Source, "UpdateCheck",
                        $"发现新版本 {result.Latest}，当前 {result.Current}");
                }
            }
            catch (Exception ex)
            {
                LogService.Current.Error(Source, "UpdateCheck", ex.Message);
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 统一刷新并关闭所有实时导出文件流，避免缓冲丢失与句柄残留；
        // 放在 NLog 关闭之前，延时结算失败时仍能写日志
        FlushRealtimeRecorder();

        // 先记退出日志，再冲刷 NLog 异步队列并关闭后台线程/文件句柄，避免队列尾部日志丢失
        LogService.Current.Info(Source, "Shutdown", $"程序退出，退出码 {e.ApplicationExitCode}");
        NLog.LogManager.Flush();
        NLog.LogManager.Shutdown();
        base.OnExit(e);
    }

    /// <summary>清理上次异常退出残留的“记录中”导出记录与 0 字节导出文件</summary>
    private static void CleanupStaleExportHistory()
    {
        try
        {
            var (removed, deleted) = ExportHistoryStore.CleanupStale();
            if (removed > 0 || deleted > 0)
            {
                LogService.Current.Info(Source, "Startup",
                    $"已清理残留导出记录 {removed} 条、0 字节文件 {deleted} 个");
            }
        }
        catch (Exception ex)
        {
            LogService.Current.Error(Source, "Startup", $"清理导出历史失败：{ex.Message}");
        }
    }

    /// <summary>冲刷实时导出队列并关闭文件；失败只记日志，不阻塞退出</summary>
    private static void FlushRealtimeRecorder()
    {
        try
        {
            RealtimeFileRecorder.Current.CloseAll();
        }
        catch (Exception ex)
        {
            LogService.Current.Error(Source, "Shutdown", $"关闭实时导出文件失败：{ex.Message}");
        }
    }

    /// <summary>UI 线程未捕获异常：记录后吞掉，避免直接闪退</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogService.Current.Error(Source, "UnhandledException", "UI 线程未处理异常", e.Exception);
        e.Handled = true;
    }

    /// <summary>非 UI 线程致命异常</summary>
    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogService.Current.Error(Source, "UnhandledException",
                $"非 UI 线程未处理异常（终止进程：{e.IsTerminating}）", ex);

        // 致命异常不会走 OnExit，这里抢在进程终止前冲刷已接收但尚未落盘的数据
        if (e.IsTerminating)
            FlushRealtimeRecorder();
    }

    /// <summary>后台 Task 未观察的异常</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogService.Current.Error(Source, "UnhandledException", "后台 Task 未观察异常", e.Exception);
        e.SetObserved();
    }
}
