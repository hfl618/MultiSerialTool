using System.Management;
using System.Text.RegularExpressions;

namespace MultiSerialTool.Services;

/// <summary>
/// 串口设备热插拔监听：只订阅 Ports (COM &amp; LPT) 设备类的实例创建/删除事件。
/// 早期版本订阅系统级 Win32_DeviceChangeEvent，任意设备（U 盘、键鼠、蓝牙、显示器……）
/// 插拔都会到达，被当成串口拔插去重建句柄，表现为串口“自己断开”。
/// 现在收窄到串口设备类，并把受影响的 COM 名一并上报，供调用方精确处理。
/// 设备插入/移除事件在 WMI 后台线程触发，订阅方需自行封送到 UI 线程。
/// WMI 不可用时降级为通用设备事件（只刷新列表，不做旧句柄重建）。
/// </summary>
public sealed class SerialDeviceWatcher : IDisposable
{
    /// <summary>Ports (COM &amp; LPT) 设备类 GUID</summary>
    private const string PortsClassGuid = "{4d36e978-e325-11ce-bfc1-08002be10318}";

    /// <summary>从 PnP 设备友好名末尾提取 COM 端口名，如 "xxx (COM5)" → COM5</summary>
    private static readonly Regex ComSuffixRegex =
        new(@"\((?<port>COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private ManagementEventWatcher? _arrived;
    private ManagementEventWatcher? _removed;

    /// <summary>降级监听（通用设备事件，无法归属到具体端口）</summary>
    private ManagementEventWatcher? _fallback;

    /// <summary>
    /// 串口设备拓扑变化（到达 EventType=2 / 移除 EventType=3）时触发，参数为事件类型与 COM 名。
    /// 降级模式下 COM 名为 null，调用方此时只做列表刷新。
    /// 单次插拔可能连续触发多次，去抖由订阅方处理。
    /// </summary>
    public event Action<int, string?>? DeviceChanged;

    /// <summary>启动监听；重复调用安全，WMI 失败时只记日志不抛异常</summary>
    public void Start()
    {
        if (_arrived is not null || _fallback is not null)
            return;

        try
        {
            _arrived = CreateSerialWatcher("__InstanceCreationEvent", 2);
            _removed = CreateSerialWatcher("__InstanceDeletionEvent", 3);
        }
        catch (Exception ex)
        {
            LogService.Current.Warn("Serial",
                $"串口热插拔监听启动失败，降级为通用设备事件（仅刷新列表）：{ex.Message}");
            Stop();
            StartFallback();
        }
    }

    /// <summary>按串口设备类创建轮询监听，事件回调携带该设备对应的 COM 名</summary>
    private ManagementEventWatcher CreateSerialWatcher(string eventClass, int eventType)
    {
        var query = new WqlEventQuery(
            $"SELECT * FROM {eventClass} WITHIN 1 " +
            $"WHERE TargetInstance ISA 'Win32_PnPEntity' " +
            $"AND TargetInstance.ClassGuid = '{PortsClassGuid}'");

        var watcher = new ManagementEventWatcher(query);
        watcher.EventArrived += (_, e) => Raise(eventType, PortNameOf(e));
        watcher.Start();
        return watcher;
    }

    /// <summary>降级监听：只用于驱动列表刷新，不携带端口名，订阅方不得据此重建连接</summary>
    private void StartFallback()
    {
        try
        {
            var query = new WqlEventQuery(
                "SELECT * FROM Win32_DeviceChangeEvent WHERE EventType = 2 OR EventType = 3");

            _fallback = new ManagementEventWatcher(query);
            _fallback.EventArrived += (_, e) =>
            {
                int eventType = 0;
                try
                {
                    eventType = Convert.ToInt32(e.NewEvent?["EventType"]);
                }
                catch
                {
                    // 取不到事件类型时按“无类型变更”处理，只触发差异刷新
                }

                Raise(eventType, null);
            };
            _fallback.Start();
        }
        catch (Exception ex)
        {
            LogService.Current.Warn("Serial",
                $"热插拔监听不可用，仅支持手动刷新串口：{ex.Message}");
            Stop();
        }
    }

    /// <summary>停止监听并释放 WMI 对象</summary>
    public void Stop()
    {
        DisposeWatcher(ref _arrived);
        DisposeWatcher(ref _removed);
        DisposeWatcher(ref _fallback);
    }

    private static void DisposeWatcher(ref ManagementEventWatcher? watcher)
    {
        var target = watcher;
        watcher = null;

        if (target is null)
            return;

        try
        {
            target.Stop();
        }
        catch
        {
            // 停止失败不影响后续 Dispose
        }
        finally
        {
            target.Dispose();
        }
    }

    /// <summary>从事件中的 PnP 设备实例解析 COM 名，解析不到返回 null</summary>
    private static string? PortNameOf(EventArrivedEventArgs e)
    {
        try
        {
            if (e.NewEvent?["TargetInstance"] is not ManagementBaseObject target)
                return null;

            string? name = target["Name"]?.ToString();
            if (string.IsNullOrEmpty(name))
                return null;

            var match = ComSuffixRegex.Match(name);
            return match.Success ? match.Groups["port"].Value.ToUpperInvariant() : null;
        }
        catch
        {
            return null;
        }
    }

    private void Raise(int eventType, string? portName)
    {
        try
        {
            DeviceChanged?.Invoke(eventType, portName);
        }
        catch
        {
            // 回调异常绝不能逃逸到 WMI 后台线程，否则可能终止进程
        }
    }

    public void Dispose() => Stop();
}
