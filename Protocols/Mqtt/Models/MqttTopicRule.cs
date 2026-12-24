using MultiSerialTool.Models.Localization;
using MultiSerialTool.ViewModels;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// 服务器默认主题规则中的一条：主题名 + 方向（设备上行 / 设备订阅）。
/// 设备 ID 由服务器主题模板带入，例如 /scb/{deviceId}/{topic}。
/// </summary>
public sealed class MqttTopicRule : ViewModelBase
{
    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value ?? string.Empty);
    }

    private bool _isDeviceUplink;
    /// <summary>true=设备上行（设备发给服务器），false=设备订阅（服务器下发给设备）</summary>
    public bool IsDeviceUplink
    {
        get => _isDeviceUplink;
        set
        {
            if (SetProperty(ref _isDeviceUplink, value))
                RaisePropertyChanged(nameof(DirectionText));
        }
    }

    public string DirectionText => IsDeviceUplink ? Loc.T("设备上行") : Loc.T("设备订阅");
}
