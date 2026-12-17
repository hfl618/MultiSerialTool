using System.Text;

namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 一种设备类型的完整解析规则（一个 JSON 文件对应一个实例）。
/// 设备参数解析与图表数据解析放在同一文件内。
/// </summary>
public class DeviceRuleSet
{
    /// <summary>设备类型名称（界面展示用）</summary>
    public string DeviceType { get; set; } = string.Empty;

    /// <summary>设备参数解析规则（连接后查询的字段）</summary>
    public List<FieldRule> Fields { get; set; } = new();

    /// <summary>图表数据解析规则（曲线/实时数据）</summary>
    public List<ChartRule> Charts { get; set; } = new();

    /// <summary>自动应答规则（收到匹配命令后按规则回复）</summary>
    public List<AutoReplyRule> AutoReplies { get; set; } = new();

    /// <summary>快捷发送规则（侧边栏按钮 + 断言测试）</summary>
    public List<QuickSendRule> QuickSends { get; set; } = new();

    /// <summary>
    /// 统一命令规则（手动快捷发送 / 自动应答 / 双向，按 Mode 区分）。
    /// 旧字段 AutoReplies、QuickSends 仅作迁移期兼容，由 RuleMigration 归一化到此。
    /// </summary>
    public List<CommandRule> Commands { get; set; } = new();

    /// <summary>预览样例（收发原始数据）</summary>
    public SampleRule? Sample { get; set; }

    /// <summary>通用测试流程（连接后自动执行命令、等待人工输入、按列存入 CSV）</summary>
    public TestFlowRule? TestFlow { get; set; }

    /// <summary>可选测试计划列表（模板 JSON 可配置多个；为空时兼容使用 TestFlow）</summary>
    public List<TestFlowRule> TestPlans { get; set; } = new();

    /// <summary>取得可用测试计划：优先 TestPlans，兼容旧的单个 TestFlow</summary>
    public IReadOnlyList<TestFlowRule> GetTestPlans()
    {
        var plans = new List<TestFlowRule>();
        if (TestPlans is not null)
        {
            foreach (var plan in TestPlans)
                if (plan is { Enabled: true })
                    plans.Add(plan);
        }
        if (plans.Count == 0 && TestFlow is { Enabled: true })
            plans.Add(TestFlow);
        return plans;
    }
}

/// <summary>
/// 通用测试流程配置：步骤按顺序执行，支持发送规则命令并等待断言结果、
/// 输入步骤、保存步骤；输出列与去重键均在规则 JSON 中定义。
/// 计量值测试只是本流程的一个模板实例，其他测试可复用同一引擎。
/// </summary>
public class TestFlowRule
{
    /// <summary>是否启用</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>连接成功后是否自动开始</summary>
    public bool AutoStartOnConnect { get; set; } = true;

    /// <summary>界面标题</summary>
    public string Title { get; set; } = "测试流程";

    /// <summary>输出 CSV 文件名（相对 Data/Production 目录）</summary>
    public string OutputFile { get; set; } = "测试流程.csv";

    /// <summary>去重键列名；按这些列的组合判断是否为同一台设备同一端口</summary>
    public List<string> DedupBy { get; set; } = new();

    /// <summary>步骤列表</summary>
    public List<TestFlowStepRule> Steps { get; set; } = new();

    /// <summary>输出 CSV 列定义（表头顺序即写入顺序）</summary>
    public List<TestFlowColumnRule> Columns { get; set; } = new();
}

/// <summary>通用测试流程的一个步骤</summary>
public class TestFlowStepRule
{
    /// <summary>步骤显示名称</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>步骤类型：command（发送命令并等待结果）/ input（采集输入）/ save（保存 CSV）</summary>
    public string Type { get; set; } = "command";

    /// <summary>command：规则中 Commands 的名称（大小写不敏感）</summary>
    public string? Command { get; set; }

    /// <summary>input：值在列定义中的引用键</summary>
    public string? InputKey { get; set; }

    /// <summary>input：输入框标签</summary>
    public string? Label { get; set; }

    /// <summary>input：单位</summary>
    public string? Unit { get; set; }

    /// <summary>input：默认值</summary>
    public string? Default { get; set; }

    /// <summary>input：最小值（含）</summary>
    public double? Min { get; set; }

    /// <summary>input：最大值（含）</summary>
    public double? Max { get; set; }

    /// <summary>input：是否必填（默认 true）</summary>
    public bool Required { get; set; } = true;

    /// <summary>
    /// input：数据来源，manual 为当前手动输入；
    /// 后续接入仪器/自动采集时在此扩展新来源，流程引擎无需改动。
    /// </summary>
    public string InputSource { get; set; } = "manual";
}

/// <summary>输出 CSV 的一列定义</summary>
public class TestFlowColumnRule
{
    /// <summary>CSV 表头</summary>
    public string Header { get; set; } = string.Empty;

    /// <summary>
    /// 取值来源：
    /// field:key（解析文本/展示值）、value:key（数值，按 Format 格式化）、
    /// input:key（人工输入）、rxlog:regex（最新匹配的接收日志文本）、
    /// accuracy:测量列:实际列（相对误差百分比）、formula:表达式（引用 {input:key}/{value:key}/{column:表头}）、
    /// time（保存时间）、port（端口名）、literal:文本。
    /// </summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>数值/时间格式（如 0.00、yyyy-MM-dd HH:mm:ss）</summary>
    public string? Format { get; set; }

    /// <summary>前缀，支持 {time:格式}、{port} 占位符（rxlog 列的 {time} 为匹配日志时间）</summary>
    public string? Prefix { get; set; }

    /// <summary>后缀，占位符规则同 Prefix</summary>
    public string? Suffix { get; set; }
}

/// <summary>快捷发送规则：侧边栏按钮，可挂预期应答做通过/失败判定</summary>
public class QuickSendRule
{
    /// <summary>按钮名称</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>分组（侧边栏按组渲染）</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>帧内容（HEX/ASCII，支持占位符）</summary>
    public string Frame { get; set; } = string.Empty;

    /// <summary>帧格式：hex / ascii</summary>
    public string Format { get; set; } = "hex";

    /// <summary>ASCII 追加后缀：none / crlf / lf / cr</summary>
    public string Append { get; set; } = "none";

    /// <summary>连发次数</summary>
    public int Repeat { get; set; } = 1;

    /// <summary>连发间隔（毫秒）</summary>
    public int IntervalMs { get; set; } = 100;

    /// <summary>预期应答与断言；null 表示只发送不判定</summary>
    public ExpectRule? Expect { get; set; }
}

/// <summary>预期应答规则</summary>
public class ExpectRule
{
    /// <summary>匹配模式：exact 精确 / mask 通配（?? 任意字节）/ regex 正则</summary>
    public string MatchMode { get; set; } = "exact";

    /// <summary>预期帧（HEX 文本或正则）</summary>
    public string Expected { get; set; } = string.Empty;

    /// <summary>超时毫秒</summary>
    public int TimeoutMs { get; set; } = 1000;

    /// <summary>数值断言列表（帧匹配后继续校验解析值）</summary>
    public List<AssertRule> Asserts { get; set; } = new();
}

/// <summary>数值断言：对解析引擎产出的字段值做判定</summary>
public class AssertRule
{
    /// <summary>字段 Key（对应 FieldRule/ChartRule 的 key）</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>判定操作：eq / ne / range / regex</summary>
    public string Op { get; set; } = "eq";

    /// <summary>eq/ne 目标值</summary>
    public double? Expected { get; set; }

    /// <summary>range 下限</summary>
    public double? Min { get; set; }

    /// <summary>range 上限</summary>
    public double? Max { get; set; }
}

/// <summary>自动应答规则：匹配到命令时回复指定内容</summary>
public class AutoReplyRule : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>属性变更事件（表格内开关、下拉等控件实时联动）</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>属性赋值并在变化时通知 UI，返回是否发生变化</summary>
    private bool Set<T>(ref T field, T value,
                       [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
        return true;
    }

    private int _index;
    /// <summary>序号（界面展示，由 ViewModel 统一维护）</summary>
    public int Index { get => _index; set => Set(ref _index, value); }

    private bool _enabled = true;
    /// <summary>是否启用（停用后不参与匹配）</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private string _name = string.Empty;
    /// <summary>简写名称（侧边栏显示）</summary>
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _matchMode = "exact";
    /// <summary>匹配模式：exact 精确 / mask 通配（?? 任意字节）/ regex 正则</summary>
    public string MatchMode { get => _matchMode; set => Set(ref _matchMode, value); }

    private string _command = string.Empty;
    /// <summary>命令：触发应答的接收帧（HEX/ASCII 文本）</summary>
    public string Command { get => _command; set => Set(ref _command, value); }

    private string _expected = string.Empty;
    /// <summary>预期：预期接收到的匹配内容说明</summary>
    public string Expected { get => _expected; set => Set(ref _expected, value); }

    private string _operation = string.Empty;
    /// <summary>操作：匹配后执行的动作（如“自动回复”）</summary>
    public string Operation { get => _operation; set => Set(ref _operation, value); }

    private string _actualReply = string.Empty;
    /// <summary>实际回复：命中后发出的应答帧</summary>
    public string ActualReply { get => _actualReply; set => Set(ref _actualReply, value); }

    private int _delayMs;
    /// <summary>命中后延时发送（毫秒）</summary>
    public int DelayMs { get => _delayMs; set => Set(ref _delayMs, value); }

    private int _maxTimes;
    /// <summary>命中次数上限，0 不限</summary>
    public int MaxTimes { get => _maxTimes; set => Set(ref _maxTimes, value); }

    private int _hitCount;
    /// <summary>运行期命中计数（不参与规则语义，界面展示用）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int HitCount
    {
        get => _hitCount;
        set
        {
            if (Set(ref _hitCount, value))
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(HasHit)));
        }
    }

    /// <summary>是否已产生过命中（界面行高亮用）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasHit => _hitCount > 0;
}

/// <summary>统一命令规则的触发模式</summary>
public static class CommandRuleMode
{
    /// <summary>仅手动：侧边栏按钮主动下发，可挂断言</summary>
    public const string Manual = "manual";

    /// <summary>仅自动：RX 帧匹配后自动应答</summary>
    public const string Auto = "auto";

    /// <summary>双向：既是手动按钮，又参与自动应答</summary>
    public const string Both = "both";
}

/// <summary>
/// 统一命令规则：一条 TX 动作 + 触发方向（Mode）+ 可选 RX 触发/断言。
/// manual 用 Expect/Repeat/IntervalMs；auto 用 Trigger*/DelayMs/MaxTimes；
/// both 两组字段同时生效。
/// </summary>
public class CommandRule : System.ComponentModel.INotifyPropertyChanged, IExpectationTarget
{
    /// <summary>属性变更事件（表格内控件实时联动）</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>属性赋值并在变化时通知 UI，返回是否发生变化</summary>
    private bool Set<T>(ref T field, T value,
                       [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
        return true;
    }

    private int _index;
    /// <summary>序号（ViewModel 统一维护）</summary>
    public int Index { get => _index; set => Set(ref _index, value); }

    private string _mode = CommandRuleMode.Manual;
    /// <summary>触发模式：manual / auto / both</summary>
    public string Mode
    {
        get => _mode;
        set
        {
            if (Set(ref _mode, value))
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsAuto)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsManual)));
                // AutoSend 是 Mode 的代理，不通知会让侧边栏复选框停在旧状态
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(AutoSend)));
            }
        }
    }

    private bool _enabled = true;
    /// <summary>是否启用</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private string _name = string.Empty;
    /// <summary>名称（按钮/表格展示）</summary>
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _group = string.Empty;
    /// <summary>分组（侧边栏按组渲染）</summary>
    public string Group { get => _group; set => Set(ref _group, value); }

    private string _txFrame = string.Empty;
    /// <summary>发送帧（HEX/ASCII 文本，支持 [CRC16] 占位符）</summary>
    public string TxFrame
    {
        get => _txFrame;
        set
        {
            if (Set(ref _txFrame, value))
                NotifyReplyComparison();
        }
    }

    private string _expected = string.Empty;
    /// <summary>预期回复：与「实际回复」逐字节比对，一致行绿、不同行红</summary>
    public string Expected
    {
        get => _expected;
        set
        {
            if (Set(ref _expected, value))
                NotifyReplyComparison();
        }
    }

    private void NotifyReplyComparison()
    {
        PropertyChanged?.Invoke(this,
            new System.ComponentModel.PropertyChangedEventArgs(nameof(ReplyMatchState)));
    }

    /// <summary>预期回复与实际回复的比对结果：none（缺一项）/ match / mismatch</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ReplyMatchState
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_expected) || string.IsNullOrWhiteSpace(_txFrame))
                return "none";

            if (string.Equals(FrameMatcher.NormalizeHex(_expected),
                              FrameMatcher.NormalizeHex(_txFrame),
                              StringComparison.OrdinalIgnoreCase))
                return "match";

            // 一边填 HEX、一边填 ASCII 时按实际发送的字节比较
            try
            {
                return ToReplyBytes(_expected).AsSpan().SequenceEqual(ToReplyBytes(_txFrame))
                    ? "match"
                    : "mismatch";
            }
            catch
            {
                return "mismatch";
            }
        }
    }

    /// <summary>按应答帧的发送形式取字节：HEX 帧解析为字节，ASCII 帧取 UTF-8</summary>
    private static byte[] ToReplyBytes(string frame)
        => AutoReplyEngine.IsHexReply(frame)
            ? Crc16.HexToBytes(FrameMatcher.NormalizeHex(frame))
            : System.Text.Encoding.UTF8.GetBytes(frame);

    private string _format = "hex";
    /// <summary>帧格式：hex / ascii</summary>
    public string Format { get => _format; set => Set(ref _format, value); }

    private string _append = "none";
    /// <summary>ASCII 追加后缀：none / crlf / lf / cr</summary>
    public string Append { get => _append; set => Set(ref _append, value); }

    private string _triggerMode = "exact";
    /// <summary>RX 触发匹配模式：exact / mask / regex（auto/both 用）</summary>
    public string TriggerMode { get => _triggerMode; set => Set(ref _triggerMode, value); }

    private string _triggerFrame = string.Empty;
    /// <summary>RX 触发帧（auto/both 用，HEX/ASCII 文本）</summary>
    public string TriggerFrame { get => _triggerFrame; set => Set(ref _triggerFrame, value); }

    private ExpectRule? _expect;
    /// <summary>手动发送后的预期应答与断言（manual/both 用）；null 表示只发不判定</summary>
    public ExpectRule? Expect { get => _expect; set => Set(ref _expect, value); }

    private int _repeat = 1;
    /// <summary>连发次数（手动方向）</summary>
    public int Repeat { get => _repeat; set => Set(ref _repeat, value); }

    private int _intervalMs = 100;
    /// <summary>连发间隔（毫秒，手动方向）</summary>
    public int IntervalMs { get => _intervalMs; set => Set(ref _intervalMs, value); }

    private int _delayMs;
    /// <summary>命中后延时发送（毫秒，自动方向）</summary>
    public int DelayMs { get => _delayMs; set => Set(ref _delayMs, value); }

    private bool _periodic;
    /// <summary>定时发送：点击命令开始按 IntervalSec 反复发送，再次点击停止</summary>
    public bool Periodic { get => _periodic; set => Set(ref _periodic, value); }

    private int _intervalSec = 1;
    /// <summary>定时发送间隔（秒，最小 1）</summary>
    public int IntervalSec
    {
        get => _intervalSec;
        set => Set(ref _intervalSec, Math.Max(1, value));
    }

    private bool _multiLine;
    /// <summary>多行发送：ASCII 帧按行拆分，每行追加所选换行符后分别发送</summary>
    public bool MultiLine { get => _multiLine; set => Set(ref _multiLine, value); }

    private bool _isRepeating;
    /// <summary>定时发送运行态（不序列化），侧边栏据此显示「定时」标记</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRepeating { get => _isRepeating; set => Set(ref _isRepeating, value); }

    private int _maxTimes;
    /// <summary>命中次数上限，0 不限（自动方向）</summary>
    public int MaxTimes { get => _maxTimes; set => Set(ref _maxTimes, value); }

    private int _hitCount;
    /// <summary>运行期命中计数（不序列化，界面展示用）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int HitCount
    {
        get => _hitCount;
        set
        {
            if (Set(ref _hitCount, value))
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(HasHit)));
        }
    }

    /// <summary>是否已产生过命中（行高亮用）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasHit => _hitCount > 0;

    private bool _isSelected;
    /// <summary>侧边栏选中态（Ctrl/Shift+单击、右键进入；仅运行期，不序列化）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    private bool _isRotatingCurrent;
    /// <summary>轮发当前条：侧边栏圆点脉冲点亮（仅运行期，不序列化）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRotatingCurrent
    {
        get => _isRotatingCurrent;
        set => Set(ref _isRotatingCurrent, value);
    }

    /// <summary>是否参与自动应答（auto/both）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAuto => _mode is CommandRuleMode.Auto or CommandRuleMode.Both;

    /// <summary>是否参与手动快捷发送（manual/both）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsManual => _mode is CommandRuleMode.Manual or CommandRuleMode.Both;

    private bool _autoSend;
    /// <summary>
    /// 侧边栏「自动发送」复选框：勾选=auto（RX 命中自动应答），取消=manual。
    /// 仅代理 Mode，不单独序列化；both 视为勾选。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AutoSend
    {
        get => IsAuto;
        set => Mode = value ? CommandRuleMode.Auto : CommandRuleMode.Manual;
    }

    private ExpectStatus _status = ExpectStatus.Idle;
    /// <summary>当前测试状态（运行态，不序列化）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ExpectStatus Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value))
            {
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusBrush)));
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusText)));
            }
        }
    }

    private string _resultMessage = string.Empty;
    /// <summary>判定详情（ToolTip，运行态不序列化）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResultMessage
    {
        get => _resultMessage;
        private set => Set(ref _resultMessage, value);
    }

    /// <summary>状态灯色：绿=一致，红=不符，黄=无返回，蓝=等待，灰=未测</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Windows.Media.Brush StatusBrush => Status switch
    {
        ExpectStatus.Pending => new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x1A, 0x72, 0xBB)),
        ExpectStatus.Pass => new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32)),
        ExpectStatus.Fail => new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xC6, 0x28, 0x28)),
        ExpectStatus.Timeout => new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xF9, 0xA8, 0x25)),
        _ => new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88))
    };

    /// <summary>状态简短文本</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusText => Status switch
    {
        ExpectStatus.Pending => "...",
        ExpectStatus.Pass => "PASS",
        ExpectStatus.Fail => "FAIL",
        ExpectStatus.Timeout => "T-OUT",
        _ => "IDLE"
    };

    /// <summary>进入等待态</summary>
    public void SetPending()
    {
        ResultMessage = "等待应答…";
        Status = ExpectStatus.Pending;
    }

    /// <summary>判定通过（预期与实际一致）</summary>
    public void SetPass(string actualFrame, string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Pass;
    }

    /// <summary>判定失败（应答不符）</summary>
    public void SetFail(string actualFrame, string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Fail;
    }

    /// <summary>超时无返回</summary>
    public void SetTimeout(string message)
    {
        ResultMessage = message;
        Status = ExpectStatus.Timeout;
    }

    /// <summary>重置为未测试</summary>
    public void ResetStatus()
    {
        ResultMessage = string.Empty;
        Status = ExpectStatus.Idle;
    }

    /// <summary>从缓存恢复历史状态</summary>
    public void RestoreStatus(ExpectStatus status)
    {
        ResultMessage = "上次结果：" + status;
        Status = status;
    }
}

/// <summary>设备参数字段规则</summary>
public class FieldRule
{
    /// <summary>字段唯一 Key</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>界面标签</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>查询帧（ASCII/AT/HEX 文本）</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>查询帧格式：hex / ascii（默认 hex）</summary>
    public string Format { get; set; } = "hex";

    /// <summary>应答解析规则</summary>
    public ParseRule? Parse { get; set; }

    /// <summary>是否显示手动刷新按钮</summary>
    public bool Refresh { get; set; }
}

/// <summary>图表数据项规则</summary>
public class ChartRule
{
    /// <summary>数据项唯一 Key</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>曲线/数据标签</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>解析规则</summary>
    public ParseRule? Parse { get; set; }
}

/// <summary>
/// 解析规则：regex 正则提取；offset 固定字节偏移；modbus 寄存器取值（按 offset 处理）。
/// </summary>
public class ParseRule
{
    /// <summary>解析类型：regex / offset / modbus</summary>
    public string Type { get; set; } = "regex";

    /// <summary>
    /// 帧过滤条件：只有匹配该条件的帧才解析本字段（防止查询回环等无关帧污染值）。
    /// 空表示不过滤。模式由 FrameFilterMode 决定。
    /// </summary>
    public string? FrameFilter { get; set; }

    /// <summary>帧过滤模式：exact / mask（默认）/ regex</summary>
    public string FrameFilterMode { get; set; } = "mask";

    /// <summary>regex 类型的正则表达式</summary>
    public string? Pattern { get; set; }

    /// <summary>offset/modbus：起始字节偏移</summary>
    public int? Offset { get; set; }

    /// <summary>offset/modbus：字节长度</summary>
    public int? Length { get; set; }

    /// <summary>数据类型：u8/i8/u16/i16/u32/i32/float32；空则按长度推断</summary>
    public string? DataType { get; set; }

    /// <summary>字节序：big（默认）/ little</summary>
    public string Endian { get; set; } = "big";

    /// <summary>位掩码（十六进制字符串，如 0x000F），可空</summary>
    public string? BitMask { get; set; }

    /// <summary>枚举映射：原始值字符串 → 显示文本，可空</summary>
    public Dictionary<string, string>? EnumMap { get; set; }

    /// <summary>数值缩放系数（可选）</summary>
    public double? Scale { get; set; }

    /// <summary>单位（可选）</summary>
    public string? Unit { get; set; }

    /// <summary>界面展示用的一句话摘要</summary>
    public string Summary
    {
        get
        {
            var sb = new StringBuilder(Type);
            if (!string.IsNullOrEmpty(Pattern))
                sb.Append($"：{Pattern}");
            if (Offset is not null)
                sb.Append($"：偏移{Offset}，长度{Length ?? 0}");
            if (Scale is not null)
                sb.Append($"，×{Scale}");
            if (!string.IsNullOrEmpty(Unit))
                sb.Append($" {Unit}");
            return sb.ToString();
        }
    }
}

/// <summary>预览样例：原始收发数据</summary>
public class SampleRule
{
    /// <summary>发送样例</summary>
    public string Request { get; set; } = string.Empty;

    /// <summary>应答样例</summary>
    public string Response { get; set; } = string.Empty;
}
