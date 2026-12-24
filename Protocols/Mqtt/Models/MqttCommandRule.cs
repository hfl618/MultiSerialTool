using System.Text.Json.Serialization;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.ViewModels;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 快捷命令规则：目标主题可以是默认主题规则名（如 downlink），也可以直接写完整主题。
/// 运行态（状态灯、轮询标记、结果说明）只用于界面展示，不写入规则文件。
/// </summary>
public sealed class MqttCommandRule : ViewModelBase
{
    /// <summary>命令名称</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>目标主题：默认主题规则名，或完整主题（以 / 开头）</summary>
    public string TargetTopic { get; set; } = "downlink";

    /// <summary>载荷格式：hex（HEX 文本原样发送）/ hexbytes（解析为原始字节）/ json / text</summary>
    public string Format { get; set; } = "hex";

    /// <summary>载荷内容</summary>
    public string Payload { get; set; } = string.Empty;

    public int QoS { get; set; } = 1;

    public bool Retain { get; set; }

    /// <summary>期望应答的主题规则名</summary>
    public string ExpectTopic { get; set; } = "uplink";

    /// <summary>等待应答超时（毫秒）</summary>
    public int TimeoutMs { get; set; } = 2000;

    /// <summary>自动重复发送间隔（毫秒），0 表示不重复</summary>
    public int RepeatMs { get; set; }

    public bool Enabled { get; set; } = true;

    private static readonly Brush IdleBrush = MakeBrush(0x9E, 0x9E, 0x9E);
    private static readonly Brush PendingBrush = MakeBrush(0x1A, 0x72, 0xBB);
    private static readonly Brush PassBrush = MakeBrush(0x2E, 0x7D, 0x32);
    private static readonly Brush FailBrush = MakeBrush(0xC6, 0x28, 0x28);
    private static readonly Brush TimeoutBrush = MakeBrush(0xF9, 0xA8, 0x25);

    /// <summary>创建冻结画刷，避免跨线程共享 Freezable 时出错</summary>
    private static Brush MakeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private bool _isSelected;
    /// <summary>侧边栏选中状态（右键操作与高亮用；不写入规则文件）</summary>
    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _isRepeating;
    /// <summary>轮询运行态（不写入规则文件），侧边栏据此显示「轮询」标记</summary>
    [JsonIgnore]
    public bool IsRepeating
    {
        get => _isRepeating;
        set
        {
            if (SetProperty(ref _isRepeating, value))
                RaisePropertyChanged(nameof(TooltipText));
        }
    }

    private ExpectStatus _status = ExpectStatus.Idle;
    /// <summary>最近一次下发/应答状态（运行态，不写入规则文件）</summary>
    [JsonIgnore]
    public ExpectStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                RaisePropertyChanged(nameof(StatusBrush));
                RaisePropertyChanged(nameof(StatusText));
                RaisePropertyChanged(nameof(TooltipText));
            }
        }
    }

    private string _resultMessage = string.Empty;
    /// <summary>最近一次操作结果说明（运行态，不写入规则文件）</summary>
    [JsonIgnore]
    public string ResultMessage
    {
        get => _resultMessage;
        private set
        {
            if (SetProperty(ref _resultMessage, value ?? string.Empty))
                RaisePropertyChanged(nameof(TooltipText));
        }
    }

    /// <summary>状态灯颜色：灰=未测，蓝=等待应答，绿=已收到应答，红=下发失败，橙=等待超时</summary>
    [JsonIgnore]
    public Brush StatusBrush => Status switch
    {
        ExpectStatus.Pending => PendingBrush,
        ExpectStatus.Pass => PassBrush,
        ExpectStatus.Fail => FailBrush,
        ExpectStatus.Timeout => TimeoutBrush,
        _ => IdleBrush
    };

    /// <summary>状态简短文本（ToolTip 展示）</summary>
    [JsonIgnore]
    public string StatusText => Status switch
    {
        ExpectStatus.Pending => "PENDING",
        ExpectStatus.Pass => "PASS",
        ExpectStatus.Fail => "FAIL",
        ExpectStatus.Timeout => "TIMEOUT",
        _ => "IDLE"
    };

    /// <summary>侧边栏悬停提示：启用状态、载荷、当前状态、结果说明</summary>
    [JsonIgnore]
    public string TooltipText
    {
        get
        {
            var lines = new List<string>();
            if (!Enabled)
                lines.Add(Loc.T("已禁用"));
            if (!string.IsNullOrWhiteSpace(Payload))
                lines.Add(Payload);
            if (IsRepeating)
                lines.Add(Loc.T("轮询中"));
            lines.Add(StatusText);
            if (!string.IsNullOrWhiteSpace(ResultMessage))
                lines.Add(ResultMessage);
            return string.Join("\n", lines);
        }
    }

    /// <summary>进入等待应答状态</summary>
    public void SetPending()
    {
        ResultMessage = Loc.T("等待应答…");
        Status = ExpectStatus.Pending;
    }

    /// <summary>收到匹配应答，判定通过</summary>
    public void SetPass(string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Pass;
    }

    /// <summary>下发失败或配置无效</summary>
    public void SetFail(string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Fail;
    }

    /// <summary>等待应答超时</summary>
    public void SetTimeout(string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Timeout;
    }

    /// <summary>回到空闲状态，只保留操作结果说明</summary>
    public void SetIdle(string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Idle;
    }
}
