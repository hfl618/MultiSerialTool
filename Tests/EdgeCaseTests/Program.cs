using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using MultiSerialTool.Models;
using MultiSerialTool.Protocols.Mqtt;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Shared;
using MultiSerialTool.Shared.Find;

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail)
{
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
    if (ok) pass++; else fail++;
}

Console.WriteLine("=== MultiSerialTool 极限值 / 异常边界测试 ===");

// ============================================================
// 1. SerialRawChunk —— HEX / ASCII 三视图
// ============================================================
static SerialRawChunk Chunk(params byte[] b) => new() { Bytes = b };

Check("Text-空字节数组", Chunk().Text == "", $"\"{Chunk().Text}\"");
Check("Text-全可打印", Chunk(Encoding.ASCII.GetBytes("ABC abc 123")).Text == "ABC abc 123", $"\"{Chunk(Encoding.ASCII.GetBytes("ABC abc 123")).Text}\"");
Check("Text-高位字节 0x80/0xFF 占位", Chunk(0x41, 0x80, 0xFF, 0x42).Text == "A..B", $"\"{Chunk(0x41, 0x80, 0xFF, 0x42).Text}\"");
Check("Text-制表符 0x09 保留", Chunk(0x09).Text == "\t", $"\"{Chunk(0x09).Text.Replace("\t", "\\t")}\"");
Check("Text-LF/CR 保留", Chunk(0x0A, 0x0D).Text == "\n\r", $"\"{Chunk(0x0A, 0x0D).Text.Replace("\n", "\\n").Replace("\r", "\\r")}\"");
Check("Text-控制字符 0x00/0x1F 占位", Chunk(0x00, 0x01, 0x1F, 0x20).Text == "... ", $"\"{Chunk(0x00, 0x01, 0x1F, 0x20).Text}\"");

Check("Hex-空字节数组", Chunk().Hex == "", $"\"{Chunk().Hex}\"");
Check("Hex-单字节 0x00", Chunk(0x00).Hex == "00", $"\"{Chunk(0x00).Hex}\"");
Check("Hex-多字节", Chunk(0x01, 0x03, 0x0A).Hex == "01 03 0A", $"\"{Chunk(0x01, 0x03, 0x0A).Hex}\"");
Check("Hex-单字节高位", Chunk(0xFF).Hex == "FF", $"\"{Chunk(0xFF).Hex}\"");

// ============================================================
// 2. SerialComposer —— 草稿 / 历史边界
// ============================================================
var c = new SerialComposer();
Check("Composer-初始历史为空，上翻返回 false", !c.HistoryUp(), $"HistoryUp={c.HistoryUp()}");
Check("Composer-下翻返回 true(清空为草稿)", c.HistoryDown(), $"HistoryDown={c.HistoryDown()}");
c.Draft = "cmd1";
Check("Composer-Commit 返回文本并清空", c.Commit() == "cmd1" && c.Draft == "", $"Draft=\"{c.Draft}\"");
c.Draft = "cmd2"; c.Commit();
c.Draft = "cmd3"; c.Commit();
Check("Composer-上翻一次回到最新历史", c.HistoryUp() && c.Draft == "cmd3", $"Draft=\"{c.Draft}\"");
Check("Composer-上翻两次回到 cmd2", c.HistoryUp() && c.Draft == "cmd2", $"Draft=\"{c.Draft}\"");
Check("Composer-上翻到底后继续返回 false", c.HistoryUp() && !c.HistoryUp(), $"Draft=\"{c.Draft}\"");
Check("Composer-下翻越过末尾清空", c.HistoryDown() && c.HistoryDown() && c.HistoryDown() && c.Draft == "", $"Draft=\"{c.Draft}\"");

// ============================================================
// 3. FindMatcher —— 匹配引擎边界
// ============================================================
Check("Find-空 pattern 不命中", !FindMatcher.IsMatch("abc", "", FindMatchMode.Contains, false), "IsMatch(空)");
Check("Find-全词下划线作为单词字符", FindMatcher.IsMatch("foo_bar", "foo_bar", FindMatchMode.WholeWord, true), "foo_bar");
Check("Find-全词单字符", FindMatcher.IsMatch("a", "a", FindMatchMode.WholeWord, true), "单字符 a");
Check("Find-过滤前导分隔符 a|", FindMatcher.FilterMatch("abc", "a|", FindMatchMode.Contains, false, out _), "a| 命中 abc");
Check("Find-过滤尾随分隔符 |a", FindMatcher.FilterMatch("abc", "|a", FindMatchMode.Contains, false, out _), "|a 命中 abc");
Check("Find-过滤前导分隔符不命中", !FindMatcher.FilterMatch("xyz", "a|", FindMatchMode.Contains, false, out _), "a| 不命中 xyz");
Check("Find-过滤连续或 ||", FindMatcher.FilterMatch("abc", "def||abc", FindMatchMode.Contains, true, out _), "def||abc 命中 abc");
Check("Find-过滤空与条件 A\\", FindMatcher.FilterMatch("A", "A\\", FindMatchMode.Contains, true, out _), "A\\ 命中 A");
Check("Find-全词符号关键字不加边界", FindMatcher.IsMatch("a.b", ".", FindMatchMode.WholeWord, true), "点号命中任意含点文本(符号无边界)");
Check("Find-中文关键字包含", FindMatcher.IsMatch("电压12.3V", "电压", FindMatchMode.Contains, false), "中文包含");

// ============================================================
// 4. StreamFramer —— 二进制定长帧 / ASCII 切行 / 空闲兜底
// ============================================================
var frames = new List<(DateTime Time, byte[] Bytes, RxUnitKind Kind)>();
using (var framer = new StreamFramer(30))
{
    framer.UnitCompleted += (t, b, k) => frames.Add((t, b, k));

    // ASCII 两行一次到达 → 两个 TextLine 单元，行内不含终止符
    frames.Clear();
    framer.Append(DateTime.Now, Encoding.ASCII.GetBytes("line1\r\nline2\r\n"));
    Check("Framer-ASCII 切出两行", frames.Count == 2
        && frames[0].Kind == RxUnitKind.TextLine
        && frames[1].Kind == RxUnitKind.TextLine,
        $"count={frames.Count}");
    Check("Framer-行内容不含终止符",
        Encoding.ASCII.GetString(frames[0].Bytes) == "line1"
        && Encoding.ASCII.GetString(frames[1].Bytes) == "line2",
        $"{Encoding.ASCII.GetString(frames[0].Bytes)}/{Encoding.ASCII.GetString(frames[1].Bytes)}");

    // 二进制帧：帧头 + Length=12，整帧取出，不被数据区字节拆断
    frames.Clear();
    var bin = Crc16.HexToBytes("53 57 49 4F 54 54 0C 18 04 32 4E 92");
    framer.Append(DateTime.Now, bin);
    Check("Framer-二进制整帧取出", frames.Count == 1
        && frames[0].Kind == RxUnitKind.Binary
        && frames[0].Bytes.Length == 12,
        $"count={frames.Count} len={frames.FirstOrDefault().Bytes?.Length}");

    // 未闭合行由 CompletePending 兜底为 Raw
    frames.Clear();
    framer.Append(DateTime.Now, Encoding.ASCII.GetBytes("partial"));
    framer.CompletePending();
    Check("Framer-残留行兜底 Raw", frames.Count == 1 && frames[0].Kind == RxUnitKind.Raw,
        $"kind={frames.FirstOrDefault().Kind}");

    // 空数据不产生单元
    frames.Clear();
    framer.Append(DateTime.Now, Array.Empty<byte>());
    framer.CompletePending();
    Check("Framer-空数据不产生单元", frames.Count == 0, $"count={frames.Count}");
}

// ============================================================
// 5. ReportGrouper —— 锚点归组 + 二进制独立成组
// ============================================================
var groups = new List<ReportGroup>();
using (var grouper = new ReportGrouper(300))
{
    grouper.GroupCompleted += g => groups.Add(g);

    SerialRawChunk TextChunk(string text, RxUnitKind kind = RxUnitKind.TextLine) =>
        new() { Time = DateTime.Now, Bytes = Encoding.ASCII.GetBytes(text), Kind = kind };

    grouper.Accept(TextChunk("----- 2026-11-13 12:35:1 -----"));
    grouper.Accept(TextChunk("Solar voltage: 38.72, current: 3.22"));
    grouper.Accept(TextChunk("Battery voltage: 29.21, capacity: 100"));
    grouper.CompletePending();

    Check("Grouper-三行归入一组", groups.Count == 1 && groups[0].Units.Count == 3,
        $"groups={groups.Count} units={groups[0].Units.Count}");
    Check("Grouper-合并文本含两行字段",
        groups[0].CombinedText.Contains("Solar") && groups[0].CombinedText.Contains("Battery"),
        groups[0].CombinedText.Replace("\n", " | "));

    // 二进制帧独立成组，不并入前一 ASCII 组
    groups.Clear();
    grouper.Accept(TextChunk("AT+CSQ"));
    grouper.Accept(new SerialRawChunk
    {
        Time = DateTime.Now,
        Bytes = Crc16.HexToBytes("53 57 49 4F 54 54 0C 18 04 32 4E 92"),
        Kind = RxUnitKind.Binary
    });
    grouper.CompletePending();
    Check("Grouper-二进制独立成组", groups.Count == 2 && groups[1].IsBinary,
        $"groups={groups.Count}");
}

// ============================================================
// 6. ScoreData —— 反射私有静态方法（波特率评分边界）
// ============================================================
var scoreMethod = typeof(SerialConnection).GetMethod("ScoreData",
    BindingFlags.NonPublic | BindingFlags.Static);
int Score(List<byte> data, int frameErrors) =>
    (int)scoreMethod!.Invoke(null, new object[] { data, frameErrors })!;

Check("Score-样本不足 8 字节返回 0", Score(new List<byte> { 0x41, 0x42, 0x43 }, 0) == 0, $"score={Score(new List<byte> { 0x41, 0x42, 0x43 }, 0)}");
Check("Score-帧错误重罚", Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 1) <= 0, $"score={Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 1)}");
Check("Score-帧错误多处为 0", Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 5) == 0, $"score={Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 5)}");
Check("Score-全可打印无帧错误 ≥55", Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 0) >= 55, $"score={Score(Enumerable.Repeat((byte)0x41, 20).ToList(), 0)}");
Check("Score-含换行加分", Score(Enumerable.Repeat((byte)0x41, 20).Concat(new byte[] { 0x0A }).ToList(), 0) >= 65, $"score={Score(Enumerable.Repeat((byte)0x41, 20).Concat(new byte[] { 0x0A }).ToList(), 0)}");
Check("Score-垃圾字节(0xFF)拉低分", Score(Enumerable.Repeat((byte)0xFF, 20).ToList(), 0) < 55, $"score={Score(Enumerable.Repeat((byte)0xFF, 20).ToList(), 0)}");

// ============================================================
// 7. ChartView 解析正则 —— 反射 internal static Regex
// ============================================================
var segRegex = (Regex)typeof(MultiSerialTool.Views.ChartView)
    .GetField("SegmentRegex", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
var phRegex = (Regex)typeof(MultiSerialTool.Views.ChartView)
    .GetField("PlaceholderRegex", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

Check("Chart-分段标记 无名称", segRegex.IsMatch("-----chart1"), "-----chart1 命中");
Check("Chart-分段标记 带名称", segRegex.IsMatch("-----chart2 n=\"光伏板信息\""), "-----chart2 n=... 命中");
Check("Chart-分段标记 拒绝非 chart", !segRegex.IsMatch("-----table1"), "-----table1 不命中");
Check("Chart-占位符 {%.2f}", phRegex.IsMatch("{%.2f}"), "{%2f} 命中");
Check("Chart-占位符 {自定义:%.2f}", phRegex.IsMatch("{电压:%.2f}"), "{电压:%.2f} 命中");
Check("Chart-占位符 {%d}", phRegex.IsMatch("{%d}"), "{%d} 命中");

// 7b. 同一组内多行数据不能串值：LED 的 current/power 必须取自己那一行
var parseBodyMethod = typeof(MultiSerialTool.Views.ChartView)
    .GetMethod("ParseRuleBody", BindingFlags.NonPublic | BindingFlags.Static)!;
var matchValuesMethod = typeof(MultiSerialTool.Views.ChartView)
    .GetMethod("MatchValues", BindingFlags.NonPublic | BindingFlags.Static)!;

List<(string Column, Regex Regex)> BuildFields(string body)
{
    var list = new List<(string, Regex)>();
    foreach (var r in (System.Collections.IEnumerable)parseBodyMethod.Invoke(null, new object[] { body })!)
    {
        var t = r.GetType();
        list.Add(((string)t.GetProperty("Legend")!.GetValue(r)!,
                  (Regex)t.GetProperty("ValueRegex")!.GetValue(r)!));
    }
    return list;
}

Dictionary<string, double> MatchFields(List<(string Column, Regex Regex)> fields, string text)
{
    var map = new Dictionary<string, double>();
    var anchor = fields.Count > 0 ? fields[0].Regex : null;
    var result = (System.Collections.IEnumerable)matchValuesMethod
        .Invoke(null, new object?[] { anchor, fields, text })!;
    foreach (var item in result)
    {
        var t = item.GetType();
        map[(string)t.GetField("Item1")!.GetValue(item)!] =
            (double)t.GetField("Item2")!.GetValue(item)!;
    }
    return map;
}

const string solarRule = "Solar voltage: {光伏电压:%.2f}/current: {光伏电流:%.2f}/power: {%.2f}\n";
const string ledRule = "LED voltage: {LED电压:%.2f}/current: {LED电流:%.2f}/power: {%.2f}\n";
const string twoLineGroup =
    "Solar voltage: 12.50/current: 3.20/power: 40.00\nLED voltage: 11.80/current: 0.50/power: 5.90";

var solarValues = MatchFields(BuildFields(solarRule), twoLineGroup);
var ledValues = MatchFields(BuildFields(ledRule), twoLineGroup);

Check("Chart-光伏电流取本行",
    solarValues.TryGetValue("光伏电流", out var sv) && Math.Abs(sv - 3.20) < 1e-9,
    $"光伏电流={sv}");
Check("Chart-光伏功率取本行",
    solarValues.TryGetValue("power", out var sp) && Math.Abs(sp - 40.00) < 1e-9,
    $"power={sp}");
Check("Chart-LED电流取本行",
    ledValues.TryGetValue("LED电流", out var lv) && Math.Abs(lv - 0.50) < 1e-9,
    $"LED电流={lv}");
Check("Chart-LED功率取本行",
    ledValues.TryGetValue("power", out var lp) && Math.Abs(lp - 5.90) < 1e-9,
    $"LED power={lp}");

// 7c. 自动识别：日志行 → 规则文本，生成的规则必须能回匹配原日志
var autoRuleMethod = typeof(MultiSerialTool.Views.ChartView)
    .GetMethod("BuildAutoRuleText", BindingFlags.NonPublic | BindingFlags.Static)!;
string AutoRule(params string[] lines) =>
    (string)autoRuleMethod.Invoke(null, new object[] { lines })!;

const string sampleLine =
    "2026-12-8 10:34:52  Voltage = 277.95, Current = 1.30, Power = 350.64, Total energy = 1835.43, Energy address = 1884";
var autoText = AutoRule(
    "[2026-12-08 18:34:11] RX OnNvmDataChange, state = 1, change size = 88",
    sampleLine,
    sampleLine,
    "RX SWIOTT CTW50x:~#");

Check("Chart-自动识别 生成分段与页签名",
    autoText.StartsWith("-----chart1 n=\"Voltage\""), autoText.Replace("\n", " | "));
Check("Chart-自动识别 字段按出现顺序",
    autoText.Split('\n')[1] ==
    "Voltage = {%.2f}, Current = {%.2f}, Power = {%.2f}, Total energy = {%.2f}, Energy address = {%.2f}",
    autoText.Split('\n')[1]);

var autoValues = MatchFields(BuildFields(autoText.Split('\n')[1] + "\n"), sampleLine);
Check("Chart-自动识别 生成规则可回匹配",
    autoValues.Count == 5 && Math.Abs(autoValues["Power"] - 350.64) < 1e-9,
    $"字段数={autoValues.Count}");

Check("Chart-自动识别 无匹配返回空",
    AutoRule("RX SWIOTT CTW50x:~#", string.Empty) == string.Empty, "空串");

// 7d. 下划线/带单位字段名：V_sol=0.00V 这类日志
const string underRule =
    "V_sol={光伏板电压:%.2f}/I_sol={光伏板电流:%.2f}/P_sol={光伏板功率:%.2f}\n";
const string underLog =
    "[2026-12-17 11:46:44] RX V_sol=0.00V I_sol=1.25A P_sol=3.12W | V_bat=13.14V I_bat=0.00A | V_led=42.28V I_led=0.00A P_led=0.00W | Dim=100% | Mode=3 | SOC=49% | BP=100%";

var underValues = MatchFields(BuildFields(underRule), underLog);
Check("Chart-下划线字段 V_sol 匹配",
    underValues.Count == 3 && Math.Abs(underValues["光伏板电压"] - 0.00) < 1e-9,
    $"字段数={underValues.Count}");
Check("Chart-下划线字段 I_sol 匹配",
    underValues.TryGetValue("光伏板电流", out var iv) && Math.Abs(iv - 1.25) < 1e-9,
    $"光伏板电流={iv}");
Check("Chart-下划线字段 P_sol 匹配",
    underValues.TryGetValue("光伏板功率", out var pv) && Math.Abs(pv - 3.12) < 1e-9,
    $"光伏板功率={pv}");

var spaceValues = MatchFields(BuildFields("V sol={电压:%.2f}\n"), underLog);
Check("Chart-空格字段名亦可匹配下划线日志",
    spaceValues.TryGetValue("电压", out var sv2) && Math.Abs(sv2 - 0.00) < 1e-9,
    $"电压={sv2}");

var underAuto = AutoRule(underLog);
Check("Chart-下划线自动识别 字段完整且无 RX 前缀",
    underAuto.StartsWith("-----chart1 n=\"V_sol\"") &&
    underAuto.Split('\n')[1].StartsWith("V_sol = {%.2f}, I_sol = {%.2f}, P_sol = {%.2f}, V_bat = {%.2f}") &&
    !underAuto.Contains("RX "),
    underAuto.Replace("\n", " | "));

var underAutoValues = MatchFields(BuildFields(underAuto.Split('\n')[1] + "\n"), underLog);
Check("Chart-下划线自动识别 生成规则可回匹配",
    underAutoValues.Count == 12 &&
    Math.Abs(underAutoValues["V_bat"] - 13.14) < 1e-9 &&
    Math.Abs(underAutoValues["Dim"] - 100) < 1e-9 &&
    Math.Abs(underAutoValues["SOC"] - 49) < 1e-9,
    $"字段数={underAutoValues.Count}");

// ============================================================
// 8. AppInfo —— 版本/命名
// ============================================================
Check("AppInfo-三段版本号", AppInfo.Version.Split('.').Length == 3, $"Version={AppInfo.Version}");
Check("AppInfo-完整命名格式", AppInfo.FullName == $"MultiSerialTool-{AppInfo.Version}-hfl", $"FullName={AppInfo.FullName}");

// ============================================================
// 6. Modbus RTU —— 追加 CRC / 应答帧长推算 / 成帧
// ============================================================
Check("Modbus-追加CRC16(低字节在前)",
    ModbusRtu.AppendCrc("01 03 00 00 00 0A") == "01 03 00 00 00 0A C5 CD",
    ModbusRtu.AppendCrc("01 03 00 00 00 0A"));
Check("Modbus-空帧不追加CRC",
    ModbusRtu.AppendCrc("") == "",
    $"\"{ModbusRtu.AppendCrc("")}\"");
Check("Modbus-校验合法帧",
    ModbusRtu.IsValidCrc(Crc16.HexToBytes("01 03 00 00 00 0A C5 CD")),
    "写入请求帧");
Check("Modbus-校验非法帧",
    !ModbusRtu.IsValidCrc(Crc16.HexToBytes("01 03 00 00 00 0A C5 CE")),
    "CRC 篡改一字节");
Check("Modbus-读保持寄存器应答帧长",
    ModbusRtu.TryGetFrameLength(new byte[] { 0x01, 0x03 }, 0, 2, out _) == false,
    "首部不足暂不判定");
Check("Modbus-读保持寄存器应答帧长=5+字节数",
    ModbusRtu.TryGetFrameLength(new byte[] { 0x01, 0x03, 0x02, 0x00, 0x7A, 0x39, 0xA7 }, 0, 7, out int len1)
        && len1 == 7,
    $"len={len1}");
Check("Modbus-写单寄存器应答帧长=8",
    ModbusRtu.TryGetFrameLength(new byte[] { 0x01, 0x06, 0x00, 0x01, 0x00, 0x03, 0x0A, 0x0B }, 0, 8, out int len2)
        && len2 == 8,
    $"len={len2}");
Check("Modbus-异常应答帧长=5",
    ModbusRtu.TryGetFrameLength(new byte[] { 0x01, 0x83, 0x02, 0xC0, 0xF1 }, 0, 5, out int len3)
        && len3 == 5,
    $"len={len3}");
Check("Modbus-未知功能码返回false",
    !ModbusRtu.TryGetFrameLength(new byte[] { 0x01, 0x55 }, 0, 2, out _),
    "功能码 0x55 未知");

// Modbus RTU 模式：应答帧内含 0A/0D 字节也不按行拆断
using (var modbusFramer = new StreamFramer(30) { ModbusRtuMode = true })
{
    var modbusFrames = new List<byte[]>();
    modbusFramer.UnitCompleted += (_, b, _) => modbusFrames.Add(b);

    // 01 03 04 0A 0D 00 01 CRC（含 0A、0D 数据字节）
    string frameHex = ModbusRtu.AppendCrc("01 03 04 0A 0D 00 01");
    modbusFramer.Append(DateTime.Now, Crc16.HexToBytes(frameHex));
    Check("Modbus-Framer 整帧切出不被 0A/0D 拆断",
        modbusFrames.Count == 1 && modbusFrames[0].Length == 9,
        $"count={modbusFrames.Count} len={modbusFrames.FirstOrDefault()?.Length}");

    // 分两次到达仍拼成整帧
    modbusFrames.Clear();
    var bytes = Crc16.HexToBytes(frameHex);
    modbusFramer.Append(DateTime.Now, bytes.Take(4).ToArray());
    modbusFramer.Append(DateTime.Now, bytes.Skip(4).ToArray());
    Check("Modbus-Framer 分片到达拼整帧",
        modbusFrames.Count == 1 && modbusFrames[0].SequenceEqual(bytes),
        $"count={modbusFrames.Count}");
}

// ============================================================
// 9. MQTT 图表解析 —— 直接解析 / 十六进制偏移解析 / 主题匹配
// ============================================================
var jsonChartRule = new MqttChartRule
{
    Chart = "设备遥测",
    Topic = "uplink",
    Payload = "json",
    Fields = new List<MqttChartFieldRule>
    {
        new() { Key = "voltage", Label = "电压", Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Path = "data.voltage" } },
        new() { Key = "current", Label = "电流", Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Path = "data.current" } },
        new() { Key = "item", Label = "子项", Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Path = "items[0].v" } },
        new() { Key = "missing", Label = "缺失", Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Path = "data.missing" } }
    }
};
const string jsonPayload = "{\"data\":{\"voltage\":12.3,\"current\":0.5},\"items\":[{\"v\":7}]}";
var parsedJson = MqttPayloadParser.ParseValues(
    new[] { jsonChartRule }, "uplink", "/scb/dev1/uplink", jsonPayload);
Check("Mqtt-直接解析 JSON 路径取值",
    parsedJson.Count == 3 &&
    parsedJson.Any(v => v.Key == "voltage" && Math.Abs(v.Value - 12.3) < 1e-9) &&
    parsedJson.Any(v => v.Key == "current" && Math.Abs(v.Value - 0.5) < 1e-9) &&
    parsedJson.Any(v => v.Key == "item" && Math.Abs(v.Value - 7) < 1e-9),
    $"count={parsedJson.Count}");
Check("Mqtt-直接解析 JSON 缺失路径跳过",
    parsedJson.All(v => v.Key != "missing"),
    "missing 不产生数据点");
Check("Mqtt-主题名不匹配不解析",
    MqttPayloadParser.ParseValues(new[] { jsonChartRule }, "event", "/scb/dev1/event", jsonPayload).Count == 0,
    "event 消息被 topic 规则过滤");

var textRule = new MqttChartRule
{
    Chart = "文本",
    Topic = "*",
    Payload = "text",
    Fields = new List<MqttChartFieldRule>
    {
        new() { Key = "temp", Label = "温度", Parse = new MqttFieldParseRule { Mode = "direct", Format = "text", Pattern = @"temp=(-?\d+(?:\.\d+)?)" } }
    }
};
var parsedText = MqttPayloadParser.ParseValues(
    new[] { textRule }, string.Empty, "/x/y", "temp=25.5 C");
Check("Mqtt-直接解析文本正则",
    parsedText.Count == 1 && Math.Abs(parsedText[0].Value - 25.5) < 1e-9,
    $"count={parsedText.Count}");

var hexRule = new MqttChartRule
{
    Chart = "寄存器",
    Topic = "uplink",
    Payload = "hex",
    Fields = new List<MqttChartFieldRule>
    {
        new() { Key = "voltage", Label = "电压", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 3, Length = 2, DataType = "u16", Scale = 0.1 } },
        new() { Key = "current", Label = "电流", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 5, Length = 2, DataType = "u16", Scale = 0.01 } },
        new() { Key = "mask", Label = "掩码", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 2, Length = 1, DataType = "u8", BitMask = "0x0F" } },
        new() { Key = "little", Label = "小端", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 5, Length = 2, DataType = "u16", Endian = "little" } }
    }
};
var parsedHexSpaces = MqttPayloadParser.ParseValues(
    new[] { hexRule }, "uplink", "/scb/dev1/uplink", "01 03 04 00 7A 00 C8");
var parsedHexCompact = MqttPayloadParser.ParseValues(
    new[] { hexRule }, "uplink", "/scb/dev1/uplink", "010304007A00C8");
Check("Mqtt-十六进制偏移解析(空格分隔)",
    parsedHexSpaces.Count == 4 &&
    parsedHexSpaces.Any(v => v.Key == "voltage" && Math.Abs(v.Value - 12.2) < 1e-9) &&
    parsedHexSpaces.Any(v => v.Key == "current" && Math.Abs(v.Value - 2.0) < 1e-9) &&
    parsedHexSpaces.Any(v => v.Key == "mask" && Math.Abs(v.Value - 4) < 1e-9) &&
    parsedHexSpaces.Any(v => v.Key == "little" && Math.Abs(v.Value - 0xC800) < 1e-9),
    $"count={parsedHexSpaces.Count}");
Check("Mqtt-十六进制偏移解析(连续HEX)",
    parsedHexCompact.Count == 4 &&
    parsedHexCompact.Any(v => v.Key == "voltage" && Math.Abs(v.Value - 12.2) < 1e-9),
    $"count={parsedHexCompact.Count}");

var autoHexRule = new MqttChartRule
{
    Chart = "自动HEX",
    Topic = "uplink",
    Payload = "auto",
    Fields = new List<MqttChartFieldRule>
    {
        new() { Key = "v", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 1, Length = 1, DataType = "u8" } }
    }
};
var autoParsed = MqttPayloadParser.ParseValues(new[] { autoHexRule }, "uplink", "/a/b/uplink", "AA 05 BB");
Check("Mqtt-载荷格式自动识别 HEX",
    autoParsed.Count == 1 && Math.Abs(autoParsed[0].Value - 5) < 1e-9,
    $"count={autoParsed.Count}");
Check("Mqtt-非法 HEX 不解析",
    MqttPayloadParser.ParseValues(new[] { hexRule }, "uplink", "/a/b/uplink", "01 03 ZZ").Count == 0,
    "非法字节返回空");
var negativeParsed = MqttPayloadParser.ParseValues(new[]
{
    new MqttChartRule
    {
        Chart = "负数", Topic = "*", Payload = "hex",
        Fields = new List<MqttChartFieldRule>
        {
            new() { Key = "n", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 0, Length = 2, DataType = "i16", Endian = "little" } }
        }
    }
}, "uplink", "/a/b/uplink", "FE FF");
Check("Mqtt-负值 int16 小端",
    negativeParsed.Count == 1 && Math.Abs(negativeParsed[0].Value + 2) < 1e-9,
    $"value={negativeParsed.FirstOrDefault().Value}");

Check("Mqtt-完整主题通配匹配",
    MqttPayloadParser.MatchesTopic(
        new MqttChartRule { Topic = "/scb/+/uplink" }, string.Empty, "/scb/dev1/uplink") &&
    !MqttPayloadParser.MatchesTopic(
        new MqttChartRule { Topic = "/scb/+/uplink" }, string.Empty, "/scb/dev1/event"),
    "通配过滤器匹配完整主题");

string chartText = MqttPayloadParser.BuildChartText(
    new[] { jsonChartRule }, "uplink", "/scb/dev1/uplink", jsonPayload);
Check("Mqtt-规范图表文本按规则顺序",
    chartText == "voltage: 12.3, current: 0.5, item: 7",
    chartText);

string generatedRuleText = MqttPayloadParser.BuildRuleText(new[] { jsonChartRule });
Check("Mqtt-规则文件生成图表视图规则文本",
    generatedRuleText.Contains("-----chart1 n=\"设备遥测\"") &&
    generatedRuleText.Contains("voltage: {电压:%.2f}") &&
    generatedRuleText.Contains("current: {电流:%.2f}"),
    generatedRuleText.Replace("\n", " | "));

var chartRuleFile = new MqttRuleFile { Charts = new List<MqttChartRule> { jsonChartRule, hexRule } };
string chartRuleJson = System.Text.Json.JsonSerializer.Serialize(
    chartRuleFile, MultiSerialTool.Services.Storage.JsonFile.Options);
var reloadedChartRuleFile = System.Text.Json.JsonSerializer.Deserialize<MqttRuleFile>(
    chartRuleJson, MultiSerialTool.Services.Storage.JsonFile.Options)!;
Check("Mqtt-规则文件 charts 往返序列化",
    reloadedChartRuleFile.Charts.Count == 2 &&
    reloadedChartRuleFile.Charts[0].Fields.Count == 4 &&
    reloadedChartRuleFile.Charts[0].Fields[0].Parse.Path == "data.voltage" &&
    reloadedChartRuleFile.Charts[1].Fields[0].Parse.Mode == "hexOffset" &&
    reloadedChartRuleFile.Charts[1].Fields[0].Parse.Scale == 0.1,
    $"charts={reloadedChartRuleFile.Charts.Count}");

// 示例报文 18 04 32 4E：命令 18、长度 04、点灯值 32、累加校验 4E（18+04+32=4E）
var ledChartRule = new MqttChartRule
{
    Chart = "点灯",
    Topic = "uplink",
    Payload = "auto",
    Filter = new List<MqttPayloadCondition>
    {
        new() { Type = "bytes", Offset = 0, Length = 1, Value = "18" },
        new() { Type = "bytes", Offset = 1, Length = 1, Value = "04" },
        new() { Type = "sum8", Offset = 0, Length = 3, CompareOffset = 3, CompareLength = 1 }
    },
    Fields = new List<MqttChartFieldRule>
    {
        new() { Key = "light", Label = "点灯值", Parse = new MqttFieldParseRule { Mode = "hexOffset", Offset = 2, Length = 1, DataType = "u8" } }
    }
};
var ledParsedValues = MqttPayloadParser.ParseValues(
    new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "1804324E");
Check("Mqtt-示例1804324E 点灯值解析=50",
    ledParsedValues.Count == 1 && Math.Abs(ledParsedValues[0].Value - 50) < 1e-9,
    $"count={ledParsedValues.Count} value={ledParsedValues.FirstOrDefault().Value}");
Check("Mqtt-示例1804324E 图表文本",
    MqttPayloadParser.BuildChartText(new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "1804324E")
        == "light: 50",
    MqttPayloadParser.BuildChartText(new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "1804324E"));

var ledRawBytes = new byte[] { 0x18, 0x04, 0x32, 0x4E };
var ledRawValues = MqttPayloadParser.ParseValues(
    new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "\u0018\u00042N", ledRawBytes);
Check("Mqtt-示例1804324E 原始二进制字节解析",
    ledRawValues.Count == 1 && Math.Abs(ledRawValues[0].Value - 50) < 1e-9,
    $"count={ledRawValues.Count}");
Check("Mqtt-示例校验错误不解析",
    MqttPayloadParser.ParseValues(new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "1804324F").Count == 0,
    "校验 4F 不等于累加和 4E");
Check("Mqtt-示例命令字不匹配不解析",
    MqttPayloadParser.ParseValues(new[] { ledChartRule }, "uplink", "/scb/dev1/uplink", "1904324E").Count == 0,
    "命令 19 不匹配 18");
Check("Mqtt-过滤条件通配匹配",
    MqttPayloadParser.MatchesFilter(new MqttChartRule
    {
        Filter = new List<MqttPayloadCondition>
        {
            new() { Type = "bytes", Offset = 0, Length = 4, Value = "18 ?? 32 ??" }
        }
    }, ledRawBytes),
    "18 ?? 32 ?? 命中 18 04 32 4E");

var filteredRuleFile = new MqttRuleFile { Charts = new List<MqttChartRule> { ledChartRule } };
string filteredJson = System.Text.Json.JsonSerializer.Serialize(
    filteredRuleFile, MultiSerialTool.Services.Storage.JsonFile.Options);
var filteredReloaded = System.Text.Json.JsonSerializer.Deserialize<MqttRuleFile>(
    filteredJson, MultiSerialTool.Services.Storage.JsonFile.Options)!;
Check("Mqtt-规则文件过滤条件往返序列化",
    filteredReloaded.Charts[0].Filter.Count == 3 &&
    filteredReloaded.Charts[0].Filter[2].Type == "sum8" &&
    filteredReloaded.Charts[0].Filter[2].CompareOffset == 3 &&
    filteredReloaded.Charts[0].FilterSummary.Contains("sum8(0,3)@3"),
    filteredReloaded.Charts[0].FilterSummary);

// ============================================================
// 10. MQTT 快捷命令 —— 主题解析 / 运行态 / 应答匹配
// ============================================================
var cmdServer = new MqttServerInfo { DefaultModel = "scb" };
foreach (var rule in MqttDefaultTopics.CreateRules())
    cmdServer.TopicRules.Add(rule);
var cmdDevice = new MqttDeviceInfo { DeviceId = "dev1", Model = "scb" };

Check("Mqtt-快捷命令目标主题按规则名解析",
    MqttViewModel.TryResolveTopic(cmdServer, cmdDevice, "downlink", out string downlinkTopic) &&
    downlinkTopic == "/scb/dev1/downlink",
    downlinkTopic);
Check("Mqtt-快捷命令目标主题支持完整主题",
    MqttViewModel.TryResolveTopic(cmdServer, cmdDevice, "/custom/topic", out string fullTopic) &&
    fullTopic == "/custom/topic",
    fullTopic);
Check("Mqtt-快捷命令未知主题规则名解析失败",
    !MqttViewModel.TryResolveTopic(cmdServer, cmdDevice, "unknown", out _), "unknown");
var explicitDevice = new MqttDeviceInfo
{
    DeviceId = "dev1", Model = "scb",
    UplinkTopic = "/custom/dev1/up", DownlinkTopic = "/custom/dev1/cmd"
};
bool downOk = MqttViewModel.TryResolveTopic(cmdServer, explicitDevice, "downlink", out string explicitDown);
bool upOk = MqttViewModel.TryResolveTopic(cmdServer, explicitDevice, "uplink", out string explicitUp);
bool eventOk = MqttViewModel.TryResolveTopic(cmdServer, explicitDevice, "event", out string templateEvent);
Check("Mqtt-显式上下行主题优先于主题模板",
    downOk && explicitDown == "/custom/dev1/cmd" &&
    upOk && explicitUp == "/custom/dev1/up" &&
    eventOk && templateEvent == "/scb/dev1/event",
    $"{explicitDown} | {explicitUp} | {templateEvent}");
Check("Mqtt-快捷命令空主题解析失败",
    !MqttViewModel.TryResolveTopic(cmdServer, cmdDevice, "  ", out _), "空白");
Check("Mqtt-快捷命令应答主题通配匹配",
    MqttTopicFilter.Matches("/scb/dev1/+", "/scb/dev1/uplink") &&
    !MqttTopicFilter.Matches("/scb/dev1/uplink", "/scb/dev2/uplink"),
    "通配/精确应答主题");

// ============================================================
// 9b. MQTT 通用主题：任意占位符 / 设备 ID 占位符 / 显式主题映射
// ============================================================
Check("Mqtt模板-校验放宽不要求 deviceId 与 topic",
    MqttServerInfo.TryValidateTemplate("/factory/{model}/telemetry", out string tvErr1) &&
    tvErr1.Length == 0 &&
    MqttServerInfo.TryValidateTemplate("/{productKey}/{deviceName}/thing/{topic}", out _),
    "无 deviceId 模板合法");
Check("Mqtt模板-拒绝空格通配符与未闭合花括号",
    !MqttServerInfo.TryValidateTemplate("/a b/{deviceId}", out _) &&
    !MqttServerInfo.TryValidateTemplate("/a/+/b", out _) &&
    !MqttServerInfo.TryValidateTemplate("/a/#", out _) &&
    !MqttServerInfo.TryValidateTemplate("/a/{deviceId", out _),
    "非法模板被拒");

var aliyunServer = new MqttServerInfo
{
    TopicTemplate = "/{productKey}/{deviceName}/thing/{topic}",
    DeviceIdPlaceholder = "deviceName",
    DefaultModel = "scb"
};
aliyunServer.Vars["productKey"] = "pk123";
aliyunServer.TopicRules.Add(new MqttTopicRule { Name = "event/property/post", IsDeviceUplink = true });
aliyunServer.TopicRules.Add(new MqttTopicRule { Name = "service/property/set", IsDeviceUplink = false });
var aliyunDevice = new MqttDeviceInfo { DeviceId = "devA", Model = "scb" };

Check("Mqtt模板-阿里云风格主题拼接",
    aliyunServer.BuildTopic(aliyunDevice, "event/property/post")
        == "/pk123/devA/thing/event/property/post",
    aliyunServer.BuildTopic(aliyunDevice, "event/property/post"));
Check("Mqtt模板-规则名含斜杠反向捕获",
    aliyunServer.TryParseTopic("/pk123/devA/thing/event/property/post", out var aliyunCaptures) &&
    aliyunCaptures["productKey"] == "pk123" &&
    aliyunCaptures["deviceName"] == "devA" &&
    aliyunCaptures["topic"] == "event/property/post" &&
    aliyunServer.TryGetDeviceId(aliyunCaptures, out string aliyunId) &&
    aliyunId == "devA",
    string.Join(",", aliyunCaptures.Select(kv => $"{kv.Key}={kv.Value}")));
Check("Mqtt模板-快捷命令解析多段规则名",
    MqttViewModel.TryResolveTopic(aliyunServer, aliyunDevice, "service/property/set", out string aliyunDownlink) &&
    aliyunDownlink == "/pk123/devA/thing/service/property/set",
    aliyunDownlink);

var repeatedServer = new MqttServerInfo { TopicTemplate = "/{deviceId}/x/{deviceId}" };
Check("Mqtt模板-重复占位符拼接与回填一致",
    repeatedServer.BuildTopic("", "dev1", "") == "/dev1/x/dev1" &&
    repeatedServer.TryParseTopic("/dev1/x/dev1", out string repeatedModel, out string repeatedId, out _) &&
    repeatedModel.Length == 0 && repeatedId == "dev1" &&
    !repeatedServer.TryParseTopic("/dev1/x/dev2", out _, out _, out _),
    "同名占位符必须相同");

var noDeviceTemplateServer = new MqttServerInfo
{
    TopicTemplate = "/{model}/{topic}",
    DefaultModel = "scb"
};
noDeviceTemplateServer.TopicRules.Add(new MqttTopicRule { Name = "telemetry", IsDeviceUplink = true });
Check("Mqtt模板-无设备占位符不可从主题取设备 ID",
    noDeviceTemplateServer.TryParseTopic("/scb/telemetry", out var noIdCaptures) &&
    !noDeviceTemplateServer.TryGetDeviceId(noIdCaptures, out _),
    string.Join(",", noIdCaptures.Select(kv => $"{kv.Key}={kv.Value}")));
// 入站路由：手动设备显式上行过滤器优先，其次主题模板捕获，都取不到由调用方归默认设备
var routeServer = new MqttServerInfo
{
    TopicTemplate = "/{model}/{deviceId}/{topic}",
    DefaultModel = "scb"
};
var manualMapped = new MqttDeviceInfo
{
    DeviceId = "manual1", ServerId = routeServer.Id, Source = MqttDeviceInfo.SourceManual,
    UplinkTopic = "/special/+/data"
};
var autoHolder = new MqttDeviceInfo
{
    DeviceId = "dev2", ServerId = routeServer.Id, Source = MqttDeviceInfo.SourceAuto,
    UplinkTopic = "/scb/dev2/uplink"
};
routeServer.Devices.Add(manualMapped);
routeServer.Devices.Add(autoHolder);
var replayMapped = new MqttDeviceInfo
{
    DeviceId = "replay:r1", ServerId = routeServer.Id, Source = MqttDeviceInfo.SourceReplay,
    UplinkTopic = "/special/+/data"
};
routeServer.Devices.Insert(0, replayMapped);
Check("Mqtt路由-手动设备显式主题过滤器优先且回放设备不参与",
    MqttViewModel.TryResolveMessageDevice(routeServer, "/special/abc/data", out var mappedDevice, out string mappedId, out _) &&
    ReferenceEquals(mappedDevice, manualMapped) && mappedId == "manual1",
    mappedId);
Check("Mqtt路由-模板占位符捕获设备 ID",
    MqttViewModel.TryResolveMessageDevice(routeServer, "/scb/dev2/event", out var captureDevice, out string captureId, out string captureModel) &&
    captureDevice is null && captureId == "dev2" && captureModel == "scb",
    $"{captureId}/{captureModel}");
Check("Mqtt路由-无设备标识回落默认设备",
    !MqttViewModel.TryResolveMessageDevice(noDeviceTemplateServer, "/scb/telemetry", out _, out string noId, out string noIdModel) &&
    noId.Length == 0 && noIdModel == "scb",
    $"id=\"{noId}\" model=\"{noIdModel}\"");
Check("Mqtt路由-默认设备 ID 常量", MqttViewModel.DefaultDeviceId == "default", MqttViewModel.DefaultDeviceId);

// 持久化往返：隔离临时文件，不碰用户真实 mqtt-servers.json
string storeDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MqttStoreTests_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(storeDir);
try
{
    string storePath = System.IO.Path.Combine(storeDir, "mqtt-servers.json");
    var savedServer = new MqttServerInfo
    {
        Name = "aliyun",
        Host = "broker.example.com",
        Port = 1883,
        DefaultModel = "scb",
        TopicTemplate = "/{productKey}/{deviceName}/thing/{topic}",
        DeviceIdPlaceholder = "deviceName"
    };
    savedServer.Vars["productKey"] = "pk123";
    savedServer.TopicRules.Add(new MqttTopicRule { Name = "event/property/post", IsDeviceUplink = true });
    savedServer.TopicRules.Add(new MqttTopicRule { Name = "service/property/set", IsDeviceUplink = false });
    var savedDevice = new MqttDeviceInfo
    {
        DeviceId = "devA", Name = "设备A", ServerId = savedServer.Id, Model = "scb",
        Source = MqttDeviceInfo.SourceManual,
        UplinkTopic = "/custom/+/data",
        DownlinkTopic = "/custom/devA/cmd"
    };
    savedServer.Devices.Add(savedDevice);

    MqttServerStore.Save(new[] { savedServer }, savedServer.Id, storePath);
    var (loadedServers, loadedSelectedId) = MqttServerStore.Load(storePath);
    var loaded = loadedServers.FirstOrDefault();
    Check("Mqtt存储-服务器变量与设备 ID 占位符往返",
        loaded is not null &&
        loaded.Id == savedServer.Id &&
        loadedSelectedId == savedServer.Id &&
        loaded.TopicTemplate == "/{productKey}/{deviceName}/thing/{topic}" &&
        loaded.DeviceIdPlaceholder == "deviceName" &&
        loaded.Vars["productKey"] == "pk123" &&
        loaded.Vars.TryGetValue("PRODUCTKEY", out string? caseInsensitive) && caseInsensitive == "pk123" &&
        loaded.TopicRules.Count == 2 &&
        loaded.TopicRules[0].Name == "event/property/post" &&
        loaded.TopicRules[0].IsDeviceUplink &&
        !loaded.TopicRules[1].IsDeviceUplink,
        loaded is null ? "未加载" : $"vars={loaded.Vars.Count} rules={loaded.TopicRules.Count}");
    var loadedDevice = loaded?.Devices.FirstOrDefault();
    Check("Mqtt存储-手动设备显式上下行主题往返",
        loadedDevice is not null &&
        loadedDevice.DeviceId == "devA" &&
        loadedDevice.UplinkTopic == "/custom/+/data" &&
        loadedDevice.DownlinkTopic == "/custom/devA/cmd" &&
        loadedDevice.IsManual,
        loadedDevice is null ? "无设备" : $"{loadedDevice.UplinkTopic} | {loadedDevice.DownlinkTopic}");
}
finally
{
    try { Directory.Delete(storeDir, recursive: true); } catch { }
}

var runtimeRule = new MqttCommandRule
{
    Name = "读取 58H", TargetTopic = "downlink", Payload = "7B0468005A",
    QoS = 1, ExpectTopic = "uplink", TimeoutMs = 2000, RepeatMs = 1000, Enabled = true
};
runtimeRule.IsSelected = true;
runtimeRule.IsRepeating = true;
runtimeRule.SetPass("收到应答：OK");
Check("Mqtt-快捷命令状态与提示",
    runtimeRule.Status == ExpectStatus.Pass &&
    runtimeRule.StatusText == "PASS" &&
    runtimeRule.TooltipText.Contains("收到应答：OK") &&
    runtimeRule.TooltipText.Contains("轮询中") &&
    runtimeRule.TooltipText.Contains("7B0468005A"),
    runtimeRule.TooltipText.Replace("\n", " | "));

string runtimeJson = System.Text.Json.JsonSerializer.Serialize(
    new MqttRuleFile { Commands = new List<MqttCommandRule> { runtimeRule } },
    MultiSerialTool.Services.Storage.JsonFile.Options);
Check("Mqtt-快捷命令运行态不写入规则文件",
    !runtimeJson.Contains("Status") && !runtimeJson.Contains("ResultMessage") &&
    !runtimeJson.Contains("IsRepeating") && !runtimeJson.Contains("IsSelected") &&
    runtimeJson.Contains("\"RepeatMs\": 1000"),
    "运行态字段被忽略");

var reloadedCommand = System.Text.Json.JsonSerializer.Deserialize<MqttRuleFile>(
    runtimeJson, MultiSerialTool.Services.Storage.JsonFile.Options)!.Commands[0];
Check("Mqtt-快捷命令规则字段往返序列化",
    reloadedCommand.ExpectTopic == "uplink" &&
    reloadedCommand.TimeoutMs == 2000 &&
    reloadedCommand.RepeatMs == 1000 &&
    reloadedCommand.Enabled &&
    reloadedCommand.Status == ExpectStatus.Idle &&
    !reloadedCommand.IsRepeating &&
    reloadedCommand.ResultMessage.Length == 0,
    $"repeat={reloadedCommand.RepeatMs} status={reloadedCommand.Status}");

var disabledRule = new MqttCommandRule { Name = "禁用", Enabled = false };
Check("Mqtt-快捷命令禁用提示",
    disabledRule.TooltipText.Contains("已禁用") && disabledRule.Status == ExpectStatus.Idle,
    disabledRule.TooltipText.Replace("\n", " | "));

var cmdHexTextRule = new MqttCommandRule { Format = "hex", Payload = "7B0468005A" };
Check("Mqtt-快捷命令 HEX 文本按字符发送",
    MqttViewModel.TryEncodePayload(cmdHexTextRule, out byte[] hexTextBytes, out _) &&
    hexTextBytes.Length == 10 &&
    Encoding.ASCII.GetString(hexTextBytes) == "7B0468005A",
    $"len={hexTextBytes.Length}");

var cmdHexBytesRule = new MqttCommandRule { Format = "hexbytes", Payload = "7B0468005A" };
Check("Mqtt-快捷命令原始字节解析",
    MqttViewModel.TryEncodePayload(cmdHexBytesRule, out byte[] rawPayloadBytes, out _) &&
    rawPayloadBytes.SequenceEqual(new byte[] { 0x7B, 0x04, 0x68, 0x00, 0x5A }),
    Convert.ToHexString(rawPayloadBytes));

var cmdBadHexRule = new MqttCommandRule { Format = "hex", Payload = "7B04ZZ" };
Check("Mqtt-快捷命令 HEX 文本格式校验",
    !MqttViewModel.TryEncodePayload(cmdBadHexRule, out _, out string badHexError) &&
    badHexError.Length > 0,
    badHexError);

var cmdPlainTextRule = new MqttCommandRule { Format = "text", Payload = "hello" };
Check("Mqtt-快捷命令普通文本按 UTF-8 发送",
    MqttViewModel.TryEncodePayload(cmdPlainTextRule, out byte[] plainTextBytes, out _) &&
    Encoding.UTF8.GetString(plainTextBytes) == "hello",
    Encoding.UTF8.GetString(plainTextBytes));

// ============================================================
// 11. MQTT 图表粘贴模板 —— 大小端 / 自动偏移 / sum8 校验
// ============================================================
Check("Mqtt模板-识别 HEX 模板",
    MqttPasteTemplateParser.LooksLikeTemplate("D60B{LED 能耗：%8h}{电池能耗：%8h}{校验:sum8}"),
    "含 hex 类型占位符");
Check("Mqtt模板-不误判文本规则",
    !MqttPasteTemplateParser.LooksLikeTemplate("voltage: {电压:%.2f}/current: {电流:%.2f}"),
    "%.2f 仍走文本规则");

const string ledTemplate = "-----chart1 n=\"能耗\" topic=uplink endian=le\nD60B{LED 能耗：%8h}{电池能耗：%8h}{校验:sum8}";
bool templateOk = MqttPasteTemplateParser.TryParse(ledTemplate, out var templateRules, out string templateError);
Check("Mqtt模板-解析成功", templateOk && templateRules.Count == 1 && templateError.Length == 0, templateError);
var tmplRule = templateRules.FirstOrDefault();
Check("Mqtt模板-字段偏移/类型/小端",
    tmplRule?.Fields.Count == 2 &&
    tmplRule.Fields[0].Key == "c1_v1" &&
    tmplRule.Fields[0].Label == "LED 能耗" &&
    tmplRule.Fields[0].Parse.Offset == 2 &&
    tmplRule.Fields[0].Parse.Length == 4 &&
    tmplRule.Fields[0].Parse.DataType == "u32" &&
    tmplRule.Fields[0].Parse.Endian == "little" &&
    tmplRule.Fields[1].Parse.Offset == 6 &&
    tmplRule.Chart == "能耗" &&
    tmplRule.Topic == "uplink",
    $"fields={tmplRule?.Fields.Count} offset1={tmplRule?.Fields[0].Parse.Offset} endian={tmplRule?.Fields[0].Parse.Endian}");
Check("Mqtt模板-自动生成字面过滤与 sum8",
    tmplRule?.Filter.Count == 2 &&
    tmplRule.Filter[0].Type == "bytes" &&
    tmplRule.Filter[0].Offset == 0 &&
    tmplRule.Filter[0].Value == "D6 0B" &&
    tmplRule.Filter[1].Type == "sum8" &&
    tmplRule.Filter[1].Offset == 0 &&
    tmplRule.Filter[1].Length == 10 &&
    tmplRule.Filter[1].CompareOffset == 10,
    string.Join("; ", tmplRule?.Filter.Select(c => c.Summary) ?? Array.Empty<string>()));

var templateValues = MqttPayloadParser.ParseValues(
    templateRules, "uplink", "/scb/dev1/uplink", "D60B9201000062090000DF");
Check("Mqtt模板-示例报文 LED能耗=402 电池能耗=2402",
    templateValues.Count == 2 &&
    templateValues.Any(v => v.Key == "c1_v1" && Math.Abs(v.Value - 402) < 1e-9) &&
    templateValues.Any(v => v.Key == "c1_v2" && Math.Abs(v.Value - 2402) < 1e-9),
    string.Join(", ", templateValues.Select(v => $"{v.Key}={v.Value}")));
Check("Mqtt模板-校验错误不解析",
    MqttPayloadParser.ParseValues(
        templateRules, "uplink", "/scb/dev1/uplink", "D60B9201000062090000DE").Count == 0,
    "末字节 0xDE 不是累加和");
string templateText = MqttPayloadParser.BuildChartText(
    templateRules, "uplink", "/scb/dev1/uplink", "D60B9201000062090000DF");
Check("Mqtt模板-规范图表文本", templateText == "c1_v1: 402, c1_v2: 2402", templateText);
string templateRuleText = MqttPayloadParser.BuildRuleText(templateRules);
Check("Mqtt模板-生成图表视图规则文本",
    templateRuleText.Contains("-----chart1 n=\"能耗\"") &&
    templateRuleText.Contains("c1_v1: {LED 能耗:%.2f}") &&
    templateRuleText.Contains("c1_v2: {电池能耗:%.2f}"),
    templateRuleText.Replace("\n", " | "));

const string beTemplate = "-----chart1 n=\"大端\"\nD60B{v:u32be}DF";
bool beOk = MqttPasteTemplateParser.TryParse(beTemplate, out var beRules, out _);
var beValues = beOk
    ? MqttPayloadParser.ParseValues(beRules, string.Empty, "/x/uplink", "D60B00000192DF")
    : new List<(string Chart, string Key, double Value)>();
Check("Mqtt模板-u32be 字段后缀与末尾字面字节过滤",
    beValues.Count == 1 && Math.Abs(beValues[0].Value - 402) < 1e-9,
    $"count={beValues.Count} value={beValues.FirstOrDefault().Value}");
Check("Mqtt模板-末尾字面字节不匹配不解析",
    beOk && MqttPayloadParser.ParseValues(
        beRules, string.Empty, "/x/uplink", "D60B0000019200").Count == 0,
    "末字节 00 不匹配 DF");

var plainTemplates = "D60B{LED 能耗:u32le}{电池能耗:u32le}DF\nAA{v:u8}\n";
bool plainOk = MqttPasteTemplateParser.TryParse(plainTemplates, out var plainRules, out _);
Check("Mqtt模板-无分段头按行生成多个图表",
    plainOk && plainRules.Count == 2 &&
    plainRules[0].Chart == "LED 能耗" &&
    plainRules[0].Fields[0].Parse.Endian == "little" &&
    plainRules[1].Chart == "v" &&
    plainRules[1].Fields[0].Parse.Offset == 1,
    $"count={plainRules.Count} names={string.Join(",", plainRules.Select(r => r.Chart))}");

// 406 原始值 × 0.1 = 40.2 Wh：模板里用 :系数:单位 指定缩放与单位
const string whTemplate = "-----chart1 n=\"能耗\" endian=le\nD60B{LED 能耗：%8h:0.1:Wh}{电池能耗：%8h:0.1:Wh}{校验:sum8}";
bool whOk = MqttPasteTemplateParser.TryParse(whTemplate, out var whRules, out string whError);
var whValues = whOk
    ? MqttPayloadParser.ParseValues(
        whRules, "uplink", "/scb/dev1/uplink", "D60B9201000062090000DF")
    : new List<(string Chart, string Key, double Value)>();
Check("Mqtt模板-系数与单位 40.2Wh",
    whOk && whValues.Count == 2 &&
    whValues.Any(v => v.Key == "c1_v1" && Math.Abs(v.Value - 40.2) < 1e-9) &&
    whValues.Any(v => v.Key == "c1_v2" && Math.Abs(v.Value - 240.2) < 1e-9) &&
    whRules[0].Fields[0].Parse.Unit == "Wh",
    whOk ? string.Join(", ", whValues.Select(v => $"{v.Key}={v.Value}")) : whError);
string whRuleText = whOk ? MqttPayloadParser.BuildRuleText(whRules) : string.Empty;
Check("Mqtt模板-图例带单位",
    whRuleText.Contains("c1_v1: {LED 能耗 (Wh):%.2f}") &&
    whRuleText.Contains("c1_v2: {电池能耗 (Wh):%.2f}"),
    whRuleText.Replace("\n", " | "));

// 同一模板拆多个图表时，各图表共用同一组 TXT 行：字段键必须跨图表唯一，
// 否则每个页签的首字段锚点都命中第一行，所有图表显示同一组数值
const string multiChartTemplate =
    "-----chart1 n=\"能耗\" endian=le\n" +
    "DE24{发电量:u32:0.1:Wh}{灯用电量:u32:0.1:Wh}????\n" +
    "-----chart2 n=\"PV\" endian=le\n" +
    "DE24????????????????{PV电压:u16:0.1:V}";
bool multiOk = MqttPasteTemplateParser.TryParse(multiChartTemplate, out var multiRules, out string multiError);
Check("Mqtt模板-多图表字段键唯一",
    multiOk && multiRules.Count == 2 &&
    multiRules[0].Fields.All(f => f.Key.StartsWith("c1_")) &&
    multiRules[1].Fields.All(f => f.Key.StartsWith("c2_")) &&
    multiRules.SelectMany(r => r.Fields.Select(f => f.Key)).Distinct().Count() == 3,
    multiOk ? string.Join(",", multiRules.SelectMany(r => r.Fields.Select(f => f.Key)))
            : multiError);

string multiChartText = multiOk
    ? MqttPayloadParser.BuildChartText(
        multiRules, "uplink", "/scb/dev1/uplink", "DE24920100002A0A00000A01")
    : string.Empty;
string multiRuleText = multiOk ? MqttPayloadParser.BuildRuleText(multiRules) : string.Empty;
var mqttParseBody = (System.Reflection.MethodInfo?)typeof(MqttChartView)
    .GetMethod("ParseRuleBody", BindingFlags.NonPublic | BindingFlags.Static);
var mqttMatchValues = (System.Reflection.MethodInfo?)typeof(MqttChartView)
    .GetMethod("MatchValues", BindingFlags.NonPublic | BindingFlags.Static);
List<(string Legend, Regex Regex)> MqttFields(string body)
{
    var list = new List<(string, Regex)>();
    if (mqttParseBody is null)
        return list;
    foreach (var r in (System.Collections.IEnumerable)mqttParseBody.Invoke(null, new object[] { body })!)
    {
        var t = r.GetType();
        list.Add(((string)t.GetProperty("Legend")!.GetValue(r)!,
                  (Regex)t.GetProperty("ValueRegex")!.GetValue(r)!));
    }
    return list;
}
Dictionary<string, double> MqttMatch(string ruleText, string chartName, string text)
{
    var map = new Dictionary<string, double>();
    if (mqttMatchValues is null)
        return map;
    var splitSegments = (System.Reflection.MethodInfo?)typeof(MqttChartView)
        .GetMethod("SplitSegments", BindingFlags.NonPublic | BindingFlags.Static);
    string? body = null;
    if (splitSegments?.Invoke(null, new object[] { ruleText }) is System.Collections.IEnumerable segList)
    {
        foreach (var s in segList)
        {
            var st = s.GetType();
            if (string.Equals((string?)st.GetProperty("Name")!.GetValue(s), chartName, StringComparison.Ordinal))
            {
                body = (string?)st.GetProperty("Body")!.GetValue(s);
                break;
            }
        }
    }
    var fields = body is null ? new List<(string, Regex)>() : MqttFields(body);
    var anchor = fields.Count > 0 ? fields[0].Item2 : null;
    var result = (System.Collections.IEnumerable)mqttMatchValues
        .Invoke(null, new object?[] { anchor, fields, text })!;
    foreach (var item in result)
    {
        var t = item.GetType();
        map[(string)t.GetField("Item1")!.GetValue(item)!] =
            (double)t.GetField("Item2")!.GetValue(item)!;
    }
    return map;
}
var pvMatched = MqttMatch(multiRuleText, "PV", multiChartText);
var energyMatched = MqttMatch(multiRuleText, "能耗", multiChartText);
Check("Mqtt模板-多图表按行匹配各自数值",
    multiChartText.Split('\n').Length == 2 &&
    pvMatched.Count == 1 && Math.Abs(pvMatched["PV电压"] - 26.6) < 1e-9 &&
    energyMatched.Count == 2 &&
    Math.Abs(energyMatched["发电量 (Wh)"] - 40.2) < 1e-9 &&
    Math.Abs(energyMatched["灯用电量 (Wh)"] - 260.2) < 1e-9,
    $"text={multiChartText.Replace("\n", " | ")} pv={string.Join(",", pvMatched)} energy={string.Join(",", energyMatched)}");

// ============================================================
// 内存上限 —— 有界集合 / 归组上限 / 发送历史上限
// ============================================================
var bounded = new BoundedObservableCollection<int>(10);
int resetCount = 0;
bounded.CollectionChanged += (_, e) =>
{
    if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        resetCount++;
};
for (int i = 0; i < 100; i++) bounded.Add(i);
Check("有界集合-封顶并保留最新", bounded.Count <= 10 && bounded[^1] == 99 && bounded[0] > 0,
    $"count={bounded.Count} first={bounded[0]} last={bounded[^1]}");
Check("有界集合-批量裁剪触发 Reset", resetCount > 0, $"resets={resetCount}");

var streamGroups = new List<ReportGroup>();
using (var streamGrouper = new ReportGrouper(300))
{
    streamGrouper.GroupCompleted += streamGroups.Add;
    for (int i = 0; i < 1200; i++)
    {
        streamGrouper.Accept(new SerialRawChunk
        {
            Time = new DateTime(2026, 12, 24, 10, 0, 0).AddMilliseconds(i),
            Kind = RxUnitKind.TextLine,
            Bytes = Encoding.ASCII.GetBytes("line")
        });
    }
    streamGrouper.CompletePending();
}
Check("归组器-连续文本流按上限分组",
    streamGroups.Count == 3 && streamGroups.All(g => g.Units.Count <= 500)
        && streamGroups.Sum(g => g.Units.Count) == 1200,
    $"groups={streamGroups.Count} sizes={string.Join(",", streamGroups.Select(g => g.Units.Count))}");

var aggGroup = new ReportGroup { Time = DateTime.Now };
aggGroup.Add(Chunk(0x61));
aggGroup.Add(Chunk(0x62));
aggGroup.Add(Chunk(0x63));
Check("归组-增量聚合文本与 HEX",
    aggGroup.CombinedText == "a\nb\nc" && aggGroup.CombinedHex == "61 62 63"
        && aggGroup.TotalBytes == 3,
    $"{aggGroup.CombinedText.Replace("\n", "|")} / {aggGroup.CombinedHex}");

var historyComposer = new SerialComposer();
for (int i = 0; i < 80; i++)
{
    historyComposer.Draft = "h" + i;
    historyComposer.Commit();
}
int upSteps = 0;
while (historyComposer.HistoryUp()) upSteps++;
Check("Composer-发送历史封顶 50", upSteps == 50, $"steps={upSteps}");

// 7e. 真实 SCx 文本上报：同一行多字段、含 current offset / pwm，按图例取各自数值
const string scxLog =
    "-------------------------------------- 2026-12-24 19:2:44 --------------------------------------\n" +
    "  Solar voltage: 27.20, current: 0.06,    power: 1.67, current offset: 0.303, pwm: 0.54\n" +
    "Battery voltage: 14.58, current: 0.09, capacity: 100, mode: 3\n" +
    "    LED voltage: 37.21, current: 0.06,    power: 2.40, energy: 0.00";
var scxSolar = MatchFields(BuildFields(
    "Solar voltage={光伏板电压:%.2f} current={光伏板电流:%.2f} power={光伏板功率:%.2f} current offset={电流偏置:%.3f} pwm={PWM:%.2f}\n"), scxLog);
Check("Chart-SCx 光伏板 5 字段（含 current offset / pwm）",
    scxSolar.Count == 5
    && Math.Abs(scxSolar["光伏板电流"] - 0.06) < 1e-9
    && Math.Abs(scxSolar["电流偏置"] - 0.303) < 1e-9
    && Math.Abs(scxSolar["PWM"] - 0.54) < 1e-9,
    string.Join(", ", scxSolar.Select(kv => $"{kv.Key}={kv.Value}")));
var scxBattery = MatchFields(BuildFields(
    "Battery voltage={电池电压:%.2f} current={电池电流:%.2f} capacity={电量:%d} mode={模式:%d}\n"), scxLog);
Check("Chart-SCx 电池组 4 字段",
    scxBattery.Count == 4 && Math.Abs(scxBattery["电池电压"] - 14.58) < 1e-9
    && scxBattery["电量"] == 100 && scxBattery["模式"] == 3,
    string.Join(", ", scxBattery.Select(kv => $"{kv.Key}={kv.Value}")));
var scxLed = MatchFields(BuildFields(
    "LED voltage={LED电压:%.2f} current={LED电流:%.2f} power={LED功率:%.2f} energy={能量:%.2f}\n"), scxLog);
Check("Chart-SCx LED 4 字段",
    scxLed.Count == 4 && Math.Abs(scxLed["LED功率"] - 2.40) < 1e-9
    && Math.Abs(scxLed["能量"] - 0.00) < 1e-9,
    string.Join(", ", scxLed.Select(kv => $"{kv.Key}={kv.Value}")));
var scxState = MatchFields(BuildFields("Mode={模式:%d}\n"), scxLog);
Check("Chart-SCx 状态页签 模式=3",
    scxState.Count == 1 && scxState["模式"] == 3,
    string.Join(", ", scxState.Select(kv => $"{kv.Key}={kv.Value}")));

Console.WriteLine($"=== 结果：{pass} 通过 / {fail} 失败 ===");
return fail == 0 ? 0 : 1;
