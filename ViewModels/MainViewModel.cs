using System.Collections.Generic;
using System.ComponentModel;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Commands;
using MultiSerialTool.Protocols.Mqtt;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Protocols.Tcp;
using MultiSerialTool.Views;

namespace MultiSerialTool.ViewModels;

/// <summary>
/// 主窗口 ViewModel：左侧协议下拉，右侧按协议工作区/设置页切换。
/// </summary>
public class MainViewModel : ViewModelBase, IDisposable
{
    /// <summary>协议下拉选项</summary>
    public List<string> Protocols { get; } = new() { "串口", "MQTT", "TCP", "仪器" };

    private string _currentProtocol = "串口";
    /// <summary>当前选中的协议</summary>
    public string CurrentProtocol
    {
        get => _currentProtocol;
        set
        {
            // 下拉框在重绑/初始化瞬间可能写入 null 中间态：
            // 直接忽略，避免把它当成一次真实切换而重建设备页。
            if (string.IsNullOrEmpty(value))
                return;

            if (SetProperty(ref _currentProtocol, value))
            {
                // 切换协议即换页：停留的 设置/LOG 覆盖层随之关闭
                SetOverlay(null);
                SwitchPage(value);
            }
        }
    }

    private object? _currentViewModel;
    /// <summary>左侧设备区当前协议 ViewModel</summary>
    public object? CurrentViewModel
    {
        get => _currentViewModel;
        set => SetProperty(ref _currentViewModel, value);
    }

    private object? _overlay;
    /// <summary>
    /// 右侧实际内容：有覆盖层（设置页/日志页）时显示覆盖层，否则显示当前协议工作区。
    /// </summary>
    public object? RightContent =>
        _overlay ?? (CurrentViewModel as ProtocolViewModelBase)?.Workspace;

    /// <summary>右侧覆盖层内容（设置/LOG），无覆盖层时为 null</summary>
    public object? OverlayContent => _overlay;

    /// <summary>设置/日志覆盖层是否打开（供 Esc 返回设备区判断）</summary>
    public bool HasOverlay => _overlay is not null;

    /// <summary>串口 ViewModel（常驻单例）</summary>
    public SerialViewModel SerialViewModel { get; }

    /// <summary>MQTT ViewModel（常驻单例）</summary>
    public MqttViewModel MqttViewModel { get; }

    /// <summary>TCP ViewModel（常驻单例）</summary>
    public TcpViewModel TcpViewModel { get; }

    /// <summary>串口工作区 ViewModel（常驻单例）</summary>
    public object? SerialWorkspace => SerialViewModel.Workspace;

    /// <summary>MQTT 工作区 ViewModel（常驻单例）</summary>
    public object? MqttWorkspace => MqttViewModel.Workspace;

    public RelayCommand ShowSettingsCommand { get; }
    public RelayCommand ShowWorkspaceCommand { get; }
    public RelayCommand ShowLogCommand { get; }
    /// <summary>语言切换命令，参数为 culture code（zh-CN / en-US）</summary>
    public RelayCommand<string> SwitchLanguageCommand { get; }
    /// <summary>打开版本（关于）窗口</summary>
    public RelayCommand ShowAboutCommand { get; }

    // ===== 各协议 VM 单例缓存：
    // 协议切换只在这几个常驻实例间切换显隐，绝不重建视图或 VM。
    // 串口/MQTT 连接、设备状态、收发历史、发送草稿、列表滚动位置全部保留。
    private LogViewModel? _logViewModel;

    public MainViewModel()
    {
        SerialViewModel = new SerialViewModel();
        MqttViewModel = new MqttViewModel();
        TcpViewModel = new TcpViewModel();
        CurrentViewModel = SerialViewModel;

        ShowSettingsCommand = new RelayCommand(() => SetOverlay(new SettingsViewModel()));
        ShowWorkspaceCommand = new RelayCommand(() => SetOverlay(null));
        ShowLogCommand = new RelayCommand(() =>
        {
            // 复用同一个实例：级别过滤与滚动位置保留，
            // 也避免每次都新建 VM 重复挂 DirectoryChanged 事件（旧 VM 无法回收）。
            _logViewModel ??= new LogViewModel();
            _logViewModel.OnPageActivated();
            SetOverlay(_logViewModel);
        });

        SwitchLanguageCommand = new RelayCommand<string>(SwitchLanguage);
        ShowAboutCommand = new RelayCommand(ShowAbout);
    }

    /// <summary>模态打开版本窗口 </summary>
    private void ShowAbout()
    {
        try
        {
            var window = new AboutWindow
            {
                Owner = System.Windows.Application.Current?.MainWindow
            };
            window.ShowDialog();
        }
        catch
        {
            // 版本窗口打开失败不影响主界面
        }
    }

    /// <summary>切换界面语言 </summary>
    private void SwitchLanguage(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
            return;

        try
        {
            LocalizationService.Instance.Switch(culture);
        }
        catch
        {
            // 语言切换失败保持当前语言，不弹窗打断用户
        }
    }

    /// <summary>通知右侧内容刷新</summary>
    private void RaiseRightContent()
        => RaisePropertyChanged(nameof(RightContent));

    /// <summary>设置或关闭右侧覆盖层，并通知显隐相关绑定</summary>
    private void SetOverlay(object? overlay)
    {
        _overlay = overlay;
        RaisePropertyChanged(nameof(OverlayContent));
        RaisePropertyChanged(nameof(HasOverlay));
        RaiseRightContent();
    }

    /// <summary>
    /// 根据协议名切换左侧设备页：全部复用常驻实例，不销毁、不重建，
    /// 也不在切页时重新扫描端口或改变已有连接状态。
    /// </summary>
    private void SwitchPage(string protocol)
    {
        CurrentViewModel = protocol switch
        {
            "TCP" => TcpViewModel,
            "MQTT" => MqttViewModel,
            _ => SerialViewModel
        };
    }

    private bool _disposed;

    /// <summary>
    /// 进程退出时释放常驻串口页的热插拔监听等资源；
    /// 已打开的串口连接随进程关闭由系统回收。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        SerialViewModel?.Dispose();
    }
}
