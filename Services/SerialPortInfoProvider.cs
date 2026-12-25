using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MultiSerialTool.Services;

/// <summary>
/// 串口完整设备信息读取：通过 SetupAPI 枚举当前在线的 Ports 类 PnP 设备，
/// 直接从设备注册表键读取 PortName，补充友好名称、描述、厂商、硬件 ID(VID/PID)。
/// 相比 WMI 查询（每次 1~2 秒）毫秒级返回，且只返回当前真实在线的端口，
/// 可作为已拔出端口（SERIALCOMM 残留项）的权威来源。
/// </summary>
public static class SerialPortInfoProvider
{
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_MFG = 0x0000000B;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;
    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DEV = 0x00000001;
    private const uint KEY_READ = 0x20019;
    private const int ERROR_NO_MORE_ITEMS = 259;

    /// <summary>Ports (COM &amp; LPT) 设备类 GUID</summary>
    private static readonly Guid GuidDevClassPorts = new("4d36e978-e325-11ce-bfc1-08002be10318");

    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>从友好名末尾提取 COM 端口名，如 "xxx (COM5)" → COM5</summary>
    private static readonly Regex ComSuffixRegex =
        new(@"\((?<port>COM\d+)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>设备注册表 PortName 值校验，如 COM5</summary>
    private static readonly Regex ComNameRegex =
        new(@"^COM\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>从硬件 ID 中解析 VID/PID</summary>
    private static readonly Regex VidPidRegex =
        new(@"VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        out uint propertyRegDataType, byte[]? propertyBuffer, uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint scope, uint hwProfile, uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    /// <summary>
    /// 一次性查询所有当前在线的 PnP 串口设备，按 COM 名索引。
    /// SetupAPI 调用失败时返回 Succeeded=false，调用方回退到 SerialPort.GetPortNames()。
    /// </summary>
    public static SerialPortScanResult QueryAll()
    {
        var result = new Dictionary<string, SerialPortDescriptor>(StringComparer.OrdinalIgnoreCase);

        var classGuid = GuidDevClassPorts;
        IntPtr deviceInfoSet = SetupDiGetClassDevs(
            ref classGuid, null, IntPtr.Zero, DIGCF_PRESENT);
        if (deviceInfoSet == InvalidHandleValue)
        {
            LogService.Current.Warn("Serial",
                $"SetupAPI 串口枚举失败，回退短名显示：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return new SerialPortScanResult(false, result);
        }

        bool succeeded = true;
        try
        {
            uint structSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();
            uint index = 0;
            while (true)
            {
                var info = new SP_DEVINFO_DATA { cbSize = structSize };
                if (!SetupDiEnumDeviceInfo(deviceInfoSet, index, ref info))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != ERROR_NO_MORE_ITEMS)
                    {
                        LogService.Current.Warn("Serial",
                            $"SetupAPI 枚举串口设备失败：{new Win32Exception(error).Message}");
                        succeeded = false;
                    }
                    break;
                }
                index++;

                string friendlyName = ReadStringProperty(
                    deviceInfoSet, ref info, SPDRP_FRIENDLYNAME);
                string portName = ReadPortName(deviceInfoSet, ref info);
                if (!ComNameRegex.IsMatch(portName))
                {
                    var match = ComSuffixRegex.Match(friendlyName);
                    portName = match.Success ? match.Groups["port"].Value : string.Empty;
                }
                if (portName.Length == 0)
                    continue;

                string deviceId = ReadInstanceId(deviceInfoSet, ref info);
                string? vid = null;
                string? pid = null;
                var vp = VidPidRegex.Match(deviceId);
                if (vp.Success)
                {
                    vid = vp.Groups["vid"].Value;
                    pid = vp.Groups["pid"].Value;
                }

                result[portName] = new SerialPortDescriptor
                {
                    PortName = portName,
                    FullName = friendlyName,
                    Description = ReadStringProperty(deviceInfoSet, ref info, SPDRP_DEVICEDESC),
                    Manufacturer = ReadStringProperty(deviceInfoSet, ref info, SPDRP_MFG),
                    HardwareId = deviceId,
                    Vid = vid,
                    Pid = pid
                };
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return new SerialPortScanResult(succeeded, result);
    }

    /// <summary>
    /// 判断端口当前是否真实在线。SetupAPI 不可用时回退 SerialPort.GetPortNames()，
    /// 避免把已拔出但 SERIALCOMM 仍有残留项的端口当成在线。
    /// </summary>
    public static bool IsPortPresent(string portName)
    {
        var scan = QueryAll();
        if (scan.Succeeded)
            return scan.Descriptors.ContainsKey(portName);

        return System.IO.Ports.SerialPort.GetPortNames()
            .Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>读取设备注册表键中的 PortName（如 COM5）</summary>
    private static string ReadPortName(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA info)
    {
        IntPtr keyHandle = SetupDiOpenDevRegKey(
            deviceInfoSet, ref info, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
        if (keyHandle == InvalidHandleValue)
            return string.Empty;

        try
        {
            using var key = RegistryKey.FromHandle(new SafeRegistryHandle(keyHandle, ownsHandle: true));
            return key.GetValue("PortName")?.ToString()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>读取 REG_SZ 类设备属性，缺失或失败返回空串</summary>
    private static string ReadStringProperty(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA info, uint property)
    {
        var buffer = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(
                deviceInfoSet, ref info, property, out _, buffer, (uint)buffer.Length, out uint required))
        {
            return string.Empty;
        }

        int length = (int)Math.Min(required, (uint)buffer.Length);
        if (length <= 0)
            return string.Empty;

        return Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0', ' ');
    }

    /// <summary>读取设备实例 ID（如 USB\VID_1A86&amp;PID_7523\5&amp;...）</summary>
    private static string ReadInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA info)
    {
        var builder = new StringBuilder(512);
        if (!SetupDiGetDeviceInstanceId(
                deviceInfoSet, ref info, builder, (uint)builder.Capacity, out _))
        {
            return string.Empty;
        }

        return builder.ToString();
    }
}

/// <summary>一次串口枚举的结果：Succeeded=false 表示 SetupAPI 调用失败，离线端口无法判断。</summary>
public sealed class SerialPortScanResult
{
    public SerialPortScanResult(
        bool succeeded, Dictionary<string, SerialPortDescriptor> descriptors)
    {
        Succeeded = succeeded;
        Descriptors = descriptors;
    }

    /// <summary>枚举是否成功；失败时调用方应回退到 SerialPort.GetPortNames()</summary>
    public bool Succeeded { get; }

    /// <summary>当前在线的串口描述信息，按 COM 名索引</summary>
    public Dictionary<string, SerialPortDescriptor> Descriptors { get; }
}

/// <summary>SetupAPI 读取到的串口描述信息。</summary>
public class SerialPortDescriptor
{
    /// <summary>COM 短名（COM5）</summary>
    public string PortName { get; set; } = string.Empty;

    /// <summary>完整友好名称</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>设备描述</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>厂商</summary>
    public string Manufacturer { get; set; } = string.Empty;

    /// <summary>硬件 ID</summary>
    public string HardwareId { get; set; } = string.Empty;

    /// <summary>USB Vendor ID</summary>
    public string? Vid { get; set; }

    /// <summary>USB Product ID</summary>
    public string? Pid { get; set; }
}
