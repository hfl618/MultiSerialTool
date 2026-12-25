using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Interop;

namespace MultiSerialTool.Services;

/// <summary>
/// 串口设备热插拔监听：优先使用原生 RegisterDeviceNotification 订阅串口设备接口
/// （GUID_DEVINTERFACE_COMPORT），毫秒级收到到达/移除消息，不再持续轮询 WMI。
/// 早期版本用 WQL WITHIN 1 轮询 Win32_PnPEntity，每秒枚举整个 PnP 设备类两次，
/// 长期占用 WMI 导致界面发卡；原生注册失败时才回退该 WMI 监听。
/// 事件携带的 COM 名通过 SetupAPI 当前在线端口快照与接口路径缓存解析，
/// 供调用方精确处理快速拔插；解析不到时降级为只刷新列表。
/// 事件在窗口消息线程触发，订阅方需自行封送到 UI 线程。
/// </summary>
public sealed class SerialDeviceWatcher : IDisposable
{
    /// <summary>Ports (COM &amp; LPT) 设备类 GUID</summary>
    private const string PortsClassGuid = "{4d36e978-e325-11ce-bfc1-08002be10318}";

    /// <summary>串口设备接口类 GUID（GUID_DEVINTERFACE_COMPORT）</summary>
    private static readonly Guid GuidDevInterfaceComPort =
        new("86e0d1e0-8089-11d0-9ce4-08003e301f73");

    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    /// <summary>消息专用窗口的父窗口句柄（HWND_MESSAGE）</summary>
    private static readonly IntPtr HwndMessage = new(-3);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;
        public Guid dbcc_classguid;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotification(
        IntPtr hRecipient, IntPtr notificationFilter, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);

    /// <summary>从 PnP 设备友好名末尾提取 COM 端口名，如 "xxx (COM5)" → COM5</summary>
    private static readonly Regex ComSuffixRegex =
        new(@"\((?<port>COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private HwndSource? _hwndSource;
    private IntPtr _registration;
    private HashSet<string> _knownPorts = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _pathToPort = new(StringComparer.OrdinalIgnoreCase);

    private ManagementEventWatcher? _arrived;
    private ManagementEventWatcher? _removed;

    /// <summary>降级监听（通用设备事件，无法归属到具体端口）</summary>
    private ManagementEventWatcher? _fallback;

    /// <summary>
    /// 串口设备拓扑变化（到达 EventType=2 / 移除 EventType=3）时触发，参数为事件类型与 COM 名。
    /// 解析不到端口名时为 null，调用方此时只做列表刷新。
    /// 单次插拔可能连续触发多次，去抖由订阅方处理。
    /// </summary>
    public event Action<int, string?>? DeviceChanged;

    /// <summary>启动监听；重复调用安全，失败时只记日志不抛异常</summary>
    public void Start()
    {
        if (_hwndSource is not null || _arrived is not null || _fallback is not null)
            return;

        try
        {
            StartNative();
        }
        catch (Exception ex)
        {
            LogService.Current.Warn("Serial",
                $"原生串口热插拔监听启动失败，回退 WMI 监听：{ex.Message}");
            StopNative();
            StartWmiFallback();
        }
    }

    /// <summary>原生监听：消息窗口 + 串口设备接口通知，查询快照建立端口映射</summary>
    private void StartNative()
    {
        var parameters = new HwndSourceParameters("MultiSerialTool.SerialDeviceWatcher")
        {
            ParentWindow = HwndMessage,
            Width = 0,
            Height = 0
        };

        var source = new HwndSource(parameters);
        try
        {
            source.AddHook(WndProc);

            int structSize = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>();
            IntPtr filter = Marshal.AllocHGlobal(structSize);
            try
            {
                var broadcast = new DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = structSize,
                    dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_classguid = GuidDevInterfaceComPort
                };
                Marshal.StructureToPtr(broadcast, filter, false);

                _registration = RegisterDeviceNotification(
                    source.Handle, filter, DEVICE_NOTIFY_WINDOW_HANDLE);
                if (_registration == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeHGlobal(filter);
            }

            RefreshSnapshot();
            _hwndSource = source;
        }
        catch
        {
            source.RemoveHook(WndProc);
            source.Dispose();
            throw;
        }
    }

    /// <summary>窗口消息：过滤串口接口的到达/移除通知并解析端口名</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_DEVICECHANGE)
            return IntPtr.Zero;

        int eventType = wParam.ToInt32();
        if (eventType is not (DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE))
            return IntPtr.Zero;

        string? path = ReadInterfacePath(lParam);
        if (path is null)
            return IntPtr.Zero;

        int serialEventType = eventType == DBT_DEVICEARRIVAL ? 2 : 3;
        try
        {
            HandleDeviceEvent(serialEventType, path);
        }
        catch (Exception ex)
        {
            // 回调异常绝不能逃逸到窗口消息线程，否则可能终止进程
            LogService.Current.Warn("Serial", $"热插拔事件处理失败：{ex.Message}");
        }

        return IntPtr.Zero;
    }

    /// <summary>从 DEV_BROADCAST_DEVICEINTERFACE 结构提取设备接口路径</summary>
    private static string? ReadInterfacePath(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
            return null;

        int deviceType = Marshal.ReadInt32(lParam, 4);
        if (deviceType != DBT_DEVTYP_DEVICEINTERFACE)
            return null;

        // 结构布局：size(0) + devicetype(4) + reserved(8) + classguid(12, 16 字节)，名称从偏移 28 开始
        return Marshal.PtrToStringUni(IntPtr.Add(lParam, 28));
    }

    /// <summary>
    /// 记录事件到端口名的映射：先按接口路径查当前/缓存的端口映射，
    /// 再对比快照把其余增减端口一并上报，避免 SetupAPI 快照滞后时漏报。
    /// </summary>
    private void HandleDeviceEvent(int eventType, string path)
    {
        var scan = SerialPortInfoProvider.QueryAll();
        var currentMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (scan.Succeeded)
        {
            foreach (var descriptor in scan.Descriptors.Values)
            {
                string interfacePath = InterfacePathOf(descriptor.HardwareId);
                if (interfacePath.Length > 0)
                    currentMap[interfacePath] = descriptor.PortName;
            }
        }

        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? port = null;
        if (!currentMap.TryGetValue(path, out port))
            _pathToPort.TryGetValue(path, out port);
        if (!string.IsNullOrEmpty(port))
        {
            reported.Add(port);
            Raise(eventType, port);
        }

        if (scan.Succeeded)
        {
            foreach (string removed in _knownPorts.Where(p => !scan.Descriptors.ContainsKey(p)))
            {
                if (reported.Add(removed))
                    Raise(3, removed);
            }
            foreach (string arrived in scan.Descriptors.Keys.Where(p => !_knownPorts.Contains(p)))
            {
                if (reported.Add(arrived))
                    Raise(2, arrived);
            }

            _knownPorts = new HashSet<string>(
                scan.Descriptors.Keys, StringComparer.OrdinalIgnoreCase);
            _pathToPort = currentMap;
        }
        else if (reported.Count == 0)
        {
            // 快照不可用且路径解析失败：降级为只刷新列表
            Raise(eventType, null);
        }
    }

    /// <summary>由设备实例 ID 推导串口设备接口路径，与通知消息里的 dbcc_name 同格式</summary>
    private static string InterfacePathOf(string hardwareId)
    {
        if (string.IsNullOrEmpty(hardwareId))
            return string.Empty;

        return @"\\?\" + hardwareId.Replace('\\', '#') + "#"
            + GuidDevInterfaceComPort.ToString("B");
    }

    /// <summary>刷新当前在线端口快照（数据不可用时保留空快照）</summary>
    private void RefreshSnapshot()
    {
        var scan = SerialPortInfoProvider.QueryAll();
        if (!scan.Succeeded)
            return;

        _knownPorts = new HashSet<string>(scan.Descriptors.Keys, StringComparer.OrdinalIgnoreCase);
        _pathToPort = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in scan.Descriptors.Values)
        {
            string interfacePath = InterfacePathOf(descriptor.HardwareId);
            if (interfacePath.Length > 0)
                _pathToPort[interfacePath] = descriptor.PortName;
        }
    }

    /// <summary>WMI 降级监听：串口设备类事件不可用时退回通用设备事件</summary>
    private void StartWmiFallback()
    {
        try
        {
            _arrived = CreateSerialWatcher("__InstanceCreationEvent", 2);
            _removed = CreateSerialWatcher("__InstanceDeletionEvent", 3);
        }
        catch (Exception ex)
        {
            LogService.Current.Warn("Serial",
                $"串口热插拔监听启动失败，降级为通用设备事件（仅刷新列表）：{ex.Message}");
            StopWmi();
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
            StopWmi();
        }
    }

    /// <summary>停止监听并释放原生通知与 WMI 对象</summary>
    public void Stop()
    {
        StopNative();
        StopWmi();
    }

    private void StopNative()
    {
        if (_registration != IntPtr.Zero)
        {
            try
            {
                UnregisterDeviceNotification(_registration);
            }
            catch
            {
                // 注销失败不影响后续 Dispose
            }
            _registration = IntPtr.Zero;
        }

        var source = _hwndSource;
        _hwndSource = null;
        if (source is null)
            return;

        try
        {
            source.RemoveHook(WndProc);
            source.Dispose();
        }
        catch
        {
            // 窗口释放失败不影响后续
        }
    }

    private void StopWmi()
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
