using System.Windows;
using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>MQTT 图表使用说明窗口：给测试人员看的操作与模板语法速查。</summary>
public partial class MqttChartHelpWindow : Window
{
    public MqttChartHelpWindow()
    {
        InitializeComponent();

        TemplateExample.Text =
            "-----chart1 n=\"能耗\" topic=uplink endian=le\n" +
            "D60B{LED 能耗：%8h:0.1:Wh}{电池能耗：%8h:0.1:Wh}{校验:sum8}";

        TxtQuick1.Text = Loc.T("1. 在左侧选择 MQTT 服务器和设备，切到“图表”页，顶部“数据源”选择要解析的设备。");
        TxtQuick2.Text = Loc.T("2. 把帧模板或文字规则贴进“粘贴日志”，点击“粘贴并解析”。勾选“追加解析”按图表名合并，不勾选则替换该设备的全部图表规则。");
        TxtQuick3.Text = Loc.T("3. 规则保存在设备规则文件的 charts 节（%LocalAppData%\\MultiSerialTool\\MqttRules 下），重启后自动加载；也可以在“规则”页用编辑窗口维护。");

        TxtTemplate1.Text = Loc.T("模板从左到右按字节排布：固定 HEX 字节自动作为过滤条件（?? 表示任意字节），字段偏移按模板顺序自动推算。");
        TxtTemplate2.Text = Loc.T("占位符格式为 {显示名:类型[:系数[:单位]]}；类型支持 u8/i8/u16/i16/u32/i32/u64/i64/f32/f64，后缀 le/be 指定大小端，省略时使用分段头 endian（默认大端）。");
        TxtTemplate3.Text = Loc.T("%2h / %4h / %8h / %16h 分别表示 1 / 2 / 4 / 8 字节无符号整数，大小端跟随分段头 endian。");
        TxtTemplate4.Text = Loc.T("校验占位符 {校验:sum8} 占用 1 字节，校验前面所有字节累加和的低 8 位。");
        TxtTemplateExampleTitle.Text = Loc.T("示例：帧头 D6 0B、两个 4 字节小端能耗值、末字节累加校验");
        TxtTemplate5.Text = Loc.T("上报 D60B9201000062090000DF 得到 LED 能耗 = 40.2 Wh、电池能耗 = 240.2 Wh；校验字节不符或命令不匹配的帧会被过滤。");
        TxtTemplate6.Text = Loc.T("多个图表用 -----chart1 / -----chart2 分段标记并分别在 n 里写图表名称；不写分段头时一行一个图表。");

        TxtRule1.Text = Loc.T("直接解析：JSON 按路径取值（如 data.voltage、items[0].v），或按文本正则取第一个捕获组。");
        TxtRule2.Text = Loc.T("十六进制偏移解析：按字节偏移、长度、数据类型、字节序、位掩码取值，可乘缩放系数并带单位。");
        TxtRule3.Text = Loc.T("过滤条件：bytes 按偏移比对 HEX 字节（支持 ?? 通配）；sum8 校验前面字节累加和；全部条件满足才解析本图表。");
        TxtRule4.Text = Loc.T("在“规则”页的“图表解析规则”区域新增/编辑图表和字段，点击“保存规则”后图表自动重载。");

        TxtChart1.Text = Loc.T("右键图表页签可“隐藏当前图表”；工具栏“显示/隐藏图表”可恢复；隐藏图表会同时隐藏记录表列并从 CSV 导出中排除。");
        TxtChart2.Text = Loc.T("独立量程：量级相差 10 倍以上的曲线自动使用右侧独立 Y 轴，取消勾选后全部共用左侧主轴。");
        TxtChart3.Text = Loc.T("时间刻度：自动 / 秒 / 分钟 / 小时 / 天；小时和天刻度每个整点只保留最接近整点的原始上报点，切回其他刻度恢复全部点。");
        TxtChart4.Text = Loc.T("鼠标悬停查看原始点数值；滚轮缩放、拖拽或底部滑块平移、框选放大；长时间没有数据会自动断开曲线，不跨空档连线。");
        TxtChart5.Text = Loc.T("数据记录表一行对应一条上报，列名带单位；工具栏导出按钮可导出 CSV。");

        TxtFaq1.Text = Loc.T("没有曲线：确认数据源设备是否选对、topic 是否匹配（默认匹配全部）、过滤与 sum8 校验是否通过、payload 是否为 HEX 或 JSON。");
        TxtFaq2.Text = Loc.T("数值偏大或偏小：检查字段大小端 le/be 与缩放系数，例如原始值 402 × 0.1 = 40.2 Wh。");
        TxtFaq3.Text = Loc.T("修改规则后没有变化：重新点击“粘贴并解析”，或在“规则”页点击“保存规则”。");
        TxtFaq4.Text = Loc.T("追加解析保留已有图表与数据；不勾选追加会清空当前图表并按新规则重放历史消息。");
    }
}
