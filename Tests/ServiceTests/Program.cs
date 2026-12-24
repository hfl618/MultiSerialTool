using System.Data;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services;
using MultiSerialTool.Services.Production;
using MultiSerialTool.Services.Storage;
using MultiSerialTool.Services.Update;

// 服务层测试：内置设备规则、CSV 导出、帧匹配、实时落盘记录器
int pass = 0, fail = 0, skip = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
    if (ok) pass++; else fail++;
}
void Skip(string name, string reason)
{
    Console.WriteLine($"[SKIP] {name}  {reason}");
    skip++;
}

static bool IsHexToken(string token)
    => token.Length == 2 && token.All(Uri.IsHexDigit);

static bool IsFrameToken(string token)
    => token == "??" || IsHexToken(token);

static string[] Tokens(string value)
    => FrameMatcher.NormalizeHex(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);

static bool TryCompileRegex(string? pattern, out string error)
{
    error = string.Empty;
    if (string.IsNullOrEmpty(pattern))
    {
        error = "pattern 为空";
        return false;
    }
    try
    {
        _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
        return true;
    }
    catch (Exception ex)
    {
        error = ex.Message;
        return false;
    }
}

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "Assets", "DeviceRules")))
            return dir.FullName;
        dir = dir.Parent;
    }
    return null;
}

// ================= A. 内置设备规则文件 =================
Console.WriteLine("=== A. 内置设备规则加载与结构校验 ===");

string? repoRoot = FindRepoRoot();
if (repoRoot is null)
{
    Skip("定位设备规则目录", "未找到 Assets/DeviceRules");
}
else
{
    var ruleDirs = new List<string> { Path.Combine(repoRoot, "Assets", "DeviceRules") };
    var binRules = Path.Combine(repoRoot, "bin", "Debug", "net9.0-windows", "DeviceRules");
    if (Directory.Exists(binRules))
        ruleDirs.Add(binRules);

    foreach (var ruleDir in ruleDirs)
    {
        Console.WriteLine($"-- 目录：{ruleDir}");
        var files = Directory.GetFiles(ruleDir, "*.json");
        Check($"规则文件数量 > 0 ({Path.GetFileName(Path.GetDirectoryName(ruleDir))})", files.Length > 0, $"共 {files.Length} 个");

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            DeviceRuleSet? rule;
            try
            {
                var json = File.ReadAllText(file);
                rule = JsonSerializer.Deserialize<DeviceRuleSet>(json, JsonFile.Options);
            }
            catch (Exception ex)
            {
                Check($"{name} 反序列化", false, ex.Message);
                continue;
            }

            if (rule is null)
            {
                Check($"{name} 反序列化", false, "结果为空");
                continue;
            }

            RuleMigration.Normalize(rule);

            Check($"{name} DeviceType 非空", !string.IsNullOrWhiteSpace(rule.DeviceType), rule.DeviceType);
            Check($"{name} 命令归一化非空", rule.Commands.Count > 0,
                $"commands={rule.Commands.Count}（含旧字段迁移）");

            var fieldKeys = rule.Fields.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var chartKeys = rule.Charts.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 字段 / 图表：Key、解析规则
            var duplicateFieldKeys = rule.Fields.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Check($"{name} 字段 Key 唯一", duplicateFieldKeys.Count == 0,
                duplicateFieldKeys.Count == 0 ? $"{rule.Fields.Count} 个字段" : "重复：" + string.Join(",", duplicateFieldKeys));

            var badFields = new List<string>();
            foreach (var f in rule.Fields)
            {
                if (string.IsNullOrWhiteSpace(f.Key)) badFields.Add("(空Key)");
                if (string.IsNullOrWhiteSpace(f.Query)) badFields.Add($"{f.Key}:Query 为空");
                if (f.Format is not ("hex" or "ascii")) badFields.Add($"{f.Key}:Format={f.Format}");
                if (f.Parse is null) { badFields.Add($"{f.Key}:Parse 为空"); continue; }

                var p = f.Parse;
                if (p.Type.Equals("regex", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryCompileRegex(p.Pattern, out var err)) badFields.Add($"{f.Key}:正则 {err}");
                }
                else
                {
                    if (p.Offset is null or < 0) badFields.Add($"{f.Key}:Offset 无效");
                    if (p.Length is null or <= 0) badFields.Add($"{f.Key}:Length 无效");
                    if (p.Endian is not ("big" or "little")) badFields.Add($"{f.Key}:Endian={p.Endian}");
                    if (p.DataType is not (null or "u8" or "i8" or "u16" or "i16" or "u32" or "i32" or "float32"))
                        badFields.Add($"{f.Key}:DataType={p.DataType}");
                }

                if (!string.IsNullOrEmpty(p.FrameFilter))
                {
                    var bad = Tokens(p.FrameFilter).Where(t => !IsFrameToken(t)).ToList();
                    if (bad.Count > 0) badFields.Add($"{f.Key}:FrameFilter 非法字节 {string.Join(",", bad)}");
                }
            }
            Check($"{name} 字段解析规则有效", badFields.Count == 0,
                badFields.Count == 0 ? $"{rule.Fields.Count} 条" : string.Join("; ", badFields.Take(4)));

            var badCharts = new List<string>();
            foreach (var c in rule.Charts)
            {
                if (string.IsNullOrWhiteSpace(c.Key)) badCharts.Add("(空Key)");
                if (c.Parse is null) { badCharts.Add($"{c.Key}:Parse 为空"); continue; }
                var p = c.Parse;
                if (p.Type.Equals("regex", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryCompileRegex(p.Pattern, out var err)) badCharts.Add($"{c.Key}:正则 {err}");
                }
                else
                {
                    if (p.Offset is null or < 0) badCharts.Add($"{c.Key}:Offset 无效");
                    if (p.Length is null or <= 0) badCharts.Add($"{c.Key}:Length 无效");
                }
            }
            Check($"{name} 图表解析规则有效", badCharts.Count == 0,
                badCharts.Count == 0 ? $"{rule.Charts.Count} 条" : string.Join("; ", badCharts.Take(4)));

            // 统一命令：模式、帧、断言
            var badCmds = new List<string>();
            foreach (var cmd in rule.Commands)
            {
                var label = string.IsNullOrWhiteSpace(cmd.Name) ? "(未命名)" : cmd.Name;
                if (string.IsNullOrWhiteSpace(cmd.Name)) badCmds.Add("存在未命名命令");
                if (cmd.Mode is not ("manual" or "auto" or "both")) badCmds.Add($"{label}:Mode={cmd.Mode}");
                if (cmd.Format is not ("hex" or "ascii")) badCmds.Add($"{label}:Format={cmd.Format}");
                if (cmd.Append is not ("none" or "crlf" or "lf" or "cr")) badCmds.Add($"{label}:Append={cmd.Append}");
                if (cmd.Repeat < 1) badCmds.Add($"{label}:Repeat={cmd.Repeat}");
                if (cmd.IntervalMs < 0) badCmds.Add($"{label}:IntervalMs={cmd.IntervalMs}");

                if (string.IsNullOrWhiteSpace(cmd.TxFrame))
                {
                    // 停用命令允许留空，作为模板占位（例如待填写的校准命令）
                    if (cmd.Enabled)
                        badCmds.Add($"{label}:TxFrame 为空");
                }
                else if (cmd.Format == "hex")
                {
                    var tokens = Tokens(ChecksumEncoder.EncodeHex(cmd.TxFrame));
                    if (tokens.Length == 0 || tokens.Any(t => !IsHexToken(t)))
                        badCmds.Add($"{label}:TX 帧编码后非法 [{string.Join(' ', tokens)}]");
                }

                bool triggerLooksHex = !string.IsNullOrWhiteSpace(cmd.TriggerFrame)
                                       && Tokens(cmd.TriggerFrame).All(IsFrameToken);
                if (cmd.IsAuto)
                {
                    if (string.IsNullOrWhiteSpace(cmd.TriggerFrame)) badCmds.Add($"{label}:触发帧为空");
                    if (cmd.TriggerMode is not ("exact" or "mask" or "regex")) badCmds.Add($"{label}:TriggerMode={cmd.TriggerMode}");
                    if (cmd.TriggerMode == "regex")
                    {
                        if (!TryCompileRegex(cmd.TriggerFrame, out var err)) badCmds.Add($"{label}:触发正则 {err}");
                    }
                    else if (!triggerLooksHex)
                    {
                        // ASCII 触发帧在 exact/mask 下无法匹配（FrameMatcher 只比较 HEX），由 F 节单独判定
                    }
                    if (cmd.DelayMs < 0) badCmds.Add($"{label}:DelayMs={cmd.DelayMs}");
                    if (cmd.MaxTimes < 0) badCmds.Add($"{label}:MaxTimes={cmd.MaxTimes}");
                }

                if (cmd.Expect is { } expect)
                {
                    if (expect.MatchMode is not ("exact" or "mask" or "regex")) badCmds.Add($"{label}:Expect.MatchMode={expect.MatchMode}");
                    if (expect.TimeoutMs <= 0) badCmds.Add($"{label}:Expect.TimeoutMs={expect.TimeoutMs}");
                    if (string.IsNullOrWhiteSpace(expect.Expected)) badCmds.Add($"{label}:Expect.Expected 为空");
                    else if (expect.MatchMode == "regex")
                    {
                        if (!TryCompileRegex(expect.Expected, out var err)) badCmds.Add($"{label}:预期正则 {err}");
                    }
                    else
                    {
                        var bad = Tokens(expect.Expected).Where(t => !IsFrameToken(t)).ToList();
                        if (bad.Count > 0) badCmds.Add($"{label}:预期帧非法字节 {string.Join(",", bad)}");
                    }

                    foreach (var a in expect.Asserts)
                    {
                        if (string.IsNullOrWhiteSpace(a.Source)) { badCmds.Add($"{label}:断言 Source 为空"); continue; }
                        if (!fieldKeys.Contains(a.Source) && !chartKeys.Contains(a.Source))
                            badCmds.Add($"{label}:断言 Source '{a.Source}' 不存在");
                        if (a.Op is not ("eq" or "ne" or "range" or "regex")) badCmds.Add($"{label}:断言 Op={a.Op}");
                        if (a.Op is "eq" or "ne" && a.Expected is null) badCmds.Add($"{label}:断言 {a.Op} 缺 Expected");
                        if (a.Op == "range" && (a.Min is null || a.Max is null)) badCmds.Add($"{label}:断言 range 缺 Min/Max");
                    }
                }
            }
            Check($"{name} 命令规则有效", badCmds.Count == 0,
                badCmds.Count == 0 ? $"{rule.Commands.Count} 条" : string.Join("; ", badCmds.Take(4)));

            // 样例：若有 regex+ascii 字段，样例应答至少能解析出一个值
            if (rule.Sample is { } sample && !string.IsNullOrWhiteSpace(sample.Response))
            {
                var regexFields = rule.Fields
                    .Where(f => f.Format == "ascii" && f.Parse is not null
                                && f.Parse.Type.Equals("regex", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (regexFields.Count > 0 && !sample.Response.Contains(' '))
                {
                    int parsed = regexFields.Count(f =>
                    {
                        var value = FrameParser.Parse(f.Parse, Array.Empty<byte>(), sample.Response);
                        return value.Numeric is not null || value.Display is not null;
                    });
                    Check($"{name} 样例应答可解析字段", parsed > 0, $"解析成功 {parsed}/{regexFields.Count}");
                }
            }
        }
    }
}

// ================= B. 帧匹配 =================
Console.WriteLine();
Console.WriteLine("=== B. FrameMatcher 匹配 ===");
Check("exact 归一化大小写/空白", FrameMatcher.Match("exact", "01 03 02 00 7A", "", "01 03 02 00 7a"));
Check("mask ?? 通配", FrameMatcher.Match("mask", "01 03 02 00 7A", "", "01 03 02 ?? 7A"));
Check("mask 长度不同不匹配", !FrameMatcher.Match("mask", "01 03 02", "", "01 03 02 ??"));
Check("regex 匹配 HEX", FrameMatcher.Match("regex", "01 03 02 00 7A", "abc", "^01 03"));
Check("regex 匹配文本", FrameMatcher.Match("regex", "", "OK+CSQ: 20", @"CSQ:\s*\d+"));
Check("空白归一化", FrameMatcher.NormalizeHex(" 0x01\t03 ") == "01 03");

// ================= B2. 自动应答 ASCII 触发与回复 =================
Console.WriteLine();
Console.WriteLine("=== B2. 自动应答 ASCII 支持（4G 透传模组规则场景）===");
const string asciiCmd = "AT+CGSN\r\n";
string asciiCmdHex = BitConverter.ToString(Encoding.UTF8.GetBytes(asciiCmd)).Replace('-', ' ');
Check("ASCII 触发帧 exact 可匹配", FrameMatcher.Match("exact", asciiCmdHex, asciiCmd, asciiCmd),
    $"RX HEX=[{asciiCmdHex}] 规则=AT+CGSN");
Check("ASCII 触发帧 mask 可匹配", FrameMatcher.Match("mask", asciiCmdHex, asciiCmd, asciiCmd));
Check("ASCII 触发帧 regex 可匹配", FrameMatcher.Match("regex", asciiCmdHex, asciiCmd, @"AT\+CGSN"));

// 成帧后的文本不含行尾终止符，规则里带 \r\n 也必须能命中
var asciiRuleSet = new DeviceRuleSet();
asciiRuleSet.AutoReplies.Add(new AutoReplyRule
{
    Name = "IMEI",
    MatchMode = "exact",
    Command = asciiCmd,
    ActualReply = "860123456789012\r\nOK"
});
var hit = AutoReplyEngine.FindMatch(asciiRuleSet, asciiCmdHex, "AT+CGSN");
Check("ASCII 触发帧命中自动应答规则", hit is not null, hit?.Reply ?? "未命中");

var asciiPayload = hit is null ? null : AutoReplyEngine.BuildReplyPayload(hit.Value.Reply);
Check("ASCII 自动应答按原样回发",
    asciiPayload is { IsHex: false, Text: "860123456789012\r\nOK" },
    asciiPayload is null ? "无载荷" : $"IsHex={asciiPayload.IsHex} Text={asciiPayload.Text.Replace("\r", "\\r").Replace("\n", "\\n")}");

var hexPayload = AutoReplyEngine.BuildReplyPayload("01 03 02 00 7A [CRC16]");
Check("HEX 自动应答仍替换校验占位符",
    hexPayload is { IsHex: true, Text: "01 03 02 00 7A 39 A7" },
    $"IsHex={hexPayload.IsHex} Text={hexPayload.Text}");

// 引擎级验证：RX 到达后按规则自动发出 ASCII 应答
var engine = new RuleExecutionEngine();
var emitted = new List<SerialTxPayload>();
engine.FrameReady += p => emitted.Add(p);
engine.UpdateRule(asciiRuleSet);
engine.ProcessRx(Encoding.UTF8.GetBytes(asciiCmd), asciiCmdHex, "AT+CGSN");
Check("引擎自动应答发出 ASCII 载荷",
    emitted.Count == 1 && emitted[0] is { IsHex: false, Text: "860123456789012\r\nOK" },
    emitted.Count == 0 ? "未发出" : $"IsHex={emitted[0].IsHex} Text={emitted[0].Text.Replace("\r", "\\r").Replace("\n", "\\n")}");

// ================= C. CSV 导出 =================
Console.WriteLine();
Console.WriteLine("=== C. CsvExporter ===");
var csvDir = Path.Combine(Path.GetTempPath(), "MultiSerialToolTests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(csvDir);
try
{
    var table = new DataTable();
    table.Columns.Add("名称", typeof(string));
    table.Columns.Add("时间", typeof(DateTime));
    table.Columns.Add("数值", typeof(double));
    table.Rows.Add("普通", new DateTime(2026, 11, 14, 1, 2, 3, 45), 1.5);
    table.Rows.Add("含,逗号", new DateTime(2026, 11, 14, 2, 3, 4, 5), 2.5);
    table.Rows.Add("含\"引号\"", DBNull.Value, 3.5);

    var csvPath = Path.Combine(csvDir, "out.csv");
    CsvExporter.WriteDataTable(table, csvPath);
    byte[] raw = File.ReadAllBytes(csvPath);
    Check("CSV 带 UTF-8 BOM", raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);

    string text = File.ReadAllText(csvPath, Encoding.UTF8);
    var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
    Check("CSV 行数", lines.Length == 4, $"实际 {lines.Length}（1 表头 + 3 数据）");
    Check("CSV 表头", lines[0] == "名称,时间,数值", lines[0]);
    Check("CSV 日期格式", lines[1].Contains("2026-11-14 01:02:03.045"), lines[1]);
    Check("CSV 逗号转义", lines[2].Contains("\"含,逗号\""), lines[2]);
    Check("CSV 引号双写", lines[3].Contains("\"含\"\"引号\"\"\""), lines[3]);

    var csvExcludedPath = Path.Combine(csvDir, "out_excluded.csv");
    CsvExporter.WriteDataTable(table, csvExcludedPath, new HashSet<string> { "名称" });
    var excludedLines = File.ReadAllText(csvExcludedPath, Encoding.UTF8)
        .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
    Check("CSV 可排除隐藏列",
        excludedLines.Length == 4 && excludedLines[0] == "时间,数值" &&
        !excludedLines[1].Contains("普通"),
        excludedLines.Length > 0 ? excludedLines[0] : "空");
}
finally
{
    try { Directory.Delete(csvDir, true); } catch { }
}

// ================= D. 实时落盘记录器 =================
Console.WriteLine();
Console.WriteLine("=== D. RealtimeFileRecorder 四种格式 ===");
const string testPortName = "COM_SVC_TEST_9471";
var recorderDir = Path.Combine(Path.GetTempPath(), "MultiSerialToolTests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(recorderDir);
var device = new SerialDeviceInfo { Name = testPortName, FullName = "Service Test Device" };
string deviceKey = DeviceKeyProvider.GetKey(device);
string ruleFile = Path.Combine(AppPaths.FileRulesDirectory, deviceKey + ".json");
bool rulePreexisting = File.Exists(ruleFile);
if (rulePreexisting)
{
    Skip("实时落盘记录器", $"设备 Key 规则文件已存在，跳过以免覆盖：{ruleFile}");
}
else
{
    try
    {
        var time = new DateTime(2026, 11, 14, 10, 20, 30, 456);

        void RunFormat(string format)
        {
            FileRuleStore.Save(deviceKey, new FileExportRule
            {
                RealtimeEnabled = true,
                Directory = recorderDir,
                FileName = "rec_{port}_{date}",
                Format = format
            });

            RealtimeFileRecorder.Current.Write(device, isTx: false, time, "41 42", "AB");
            RealtimeFileRecorder.Current.Write(device, isTx: true, time, "43 0A", "C\n");
            RealtimeFileRecorder.Current.CloseAll();

            string path = Path.Combine(recorderDir,
                $"rec_{testPortName}_{time:yyyyMMdd}{FileExportFormats.GetExtension(format)}");
            Check($"记录器-{format} 文件生成", File.Exists(path), path);
            if (!File.Exists(path)) return;

            var bytes = File.ReadAllBytes(path);
            string content = File.ReadAllText(path, Encoding.UTF8);

            switch (format)
            {
                case FileExportFormats.Csv:
                    Check("记录器-CSV BOM", bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                    Check("记录器-CSV 表头", content.Contains("时间,方向,HEX,ASCII"));
                    Check("记录器-CSV RX/TX 行", content.Contains(",RX,41 42,AB") && content.Contains(",TX,43 0A,"));
                    break;
                case FileExportFormats.Txt:
                    Check("记录器-TXT 时间戳与方向", content.Contains($"[{time:yyyy-MM-dd HH:mm:ss.fff}] RX AB")
                                                     && content.Contains("] TX C"));
                    break;
                case FileExportFormats.Hex:
                    var hexLines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                          .Select(l => l.TrimEnd('\r')).ToList();
                    Check("记录器-HEX 仅字节行", hexLines.Count == 2 && hexLines[0] == "41 42" && hexLines[1] == "43 0A",
                        string.Join(" | ", hexLines));
                    break;
                case FileExportFormats.Json:
                    var jsonLines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    bool jsonOk = jsonLines.Length == 2;
                    var dirs = new List<string>();
                    foreach (var line in jsonLines)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            dirs.Add(doc.RootElement.GetProperty("dir").GetString() ?? "");
                            jsonOk &= doc.RootElement.TryGetProperty("time", out _)
                                      && doc.RootElement.TryGetProperty("hex", out _)
                                      && doc.RootElement.TryGetProperty("ascii", out _);
                        }
                        catch { jsonOk = false; }
                    }
                    Check("记录器-JSONL 每行可解析", jsonOk, string.Join(",", dirs));
                    break;
            }
        }

        RunFormat(FileExportFormats.Csv);
        RunFormat(FileExportFormats.Txt);
        RunFormat(FileExportFormats.Hex);
        RunFormat(FileExportFormats.Json);

        // 关闭实时写入后不再生成新文件
        FileRuleStore.Save(deviceKey, new FileExportRule
        {
            RealtimeEnabled = false,
            Directory = recorderDir,
            FileName = "off_{port}",
            Format = FileExportFormats.Csv
        });
        DateTime later = new(2026, 11, 15, 0, 0, 0);
        RealtimeFileRecorder.Current.Write(device, false, later, "00", ".");
        RealtimeFileRecorder.Current.CloseAll();
        Check("记录器-关闭实时写入不落盘",
            !File.Exists(Path.Combine(recorderDir, $"off_{testPortName}.csv")));

        // 队列写入：一次入队大量数据后 CloseAll，必须全部落盘不丢行
        FileRuleStore.Save(deviceKey, new FileExportRule
        {
            RealtimeEnabled = true,
            Directory = recorderDir,
            FileName = "bulk_{port}",
            Format = FileExportFormats.Csv
        });
        const int bulkCount = 500;
        for (int i = 0; i < bulkCount; i++)
            RealtimeFileRecorder.Current.Write(device, isTx: i % 2 == 0, time, "41 42", "AB");
        RealtimeFileRecorder.Current.CloseAll();
        string bulkPath = Path.Combine(recorderDir, $"bulk_{testPortName}.csv");
        int bulkLines = File.Exists(bulkPath) ? File.ReadAllLines(bulkPath).Length : -1;
        Check("记录器-队列冲刷无丢失", bulkLines == bulkCount + 1, $"行数 {bulkLines}");

        // MQTT 等非串口协议按显式设备键写入，支持 {device} 与 {model} 占位符
        string mqttKey = "mqtt_svc_test_" + Guid.NewGuid().ToString("N");
        string mqttRuleFile = Path.Combine(AppPaths.FileRulesDirectory, mqttKey + ".json");
        try
        {
            FileRuleStore.Save(mqttKey, new FileExportRule
            {
                RealtimeEnabled = true,
                Directory = recorderDir,
                FileName = "{device}_{model}_{date}",
                Format = FileExportFormats.Txt
            });
            RealtimeFileRecorder.Current.Write(mqttKey, "dev01", "dev01", "scb",
                false, time, "41 42", "AB");
            RealtimeFileRecorder.Current.Write(mqttKey, "dev01", "dev01", "scb",
                true, time, "43", "C");
            RealtimeFileRecorder.Current.CloseAll();

            string mqttPath = Path.Combine(recorderDir, $"dev01_scb_{time:yyyyMMdd}.txt");
            Check("记录器-MQTT 显式键与 model 占位符", File.Exists(mqttPath), mqttPath);
            if (File.Exists(mqttPath))
            {
                string mqttContent = File.ReadAllText(mqttPath, Encoding.UTF8);
                Check("记录器-MQTT RX/TX 行",
                    mqttContent.Contains("] RX AB") && mqttContent.Contains("] TX C"));
            }
        }
        finally
        {
            RealtimeFileRecorder.Current.CloseAll();
            try { File.Delete(mqttRuleFile); } catch { }
        }

        // MQTT 消息入口：通过 MqttViewModel.RecordRealtime 走真实规则键与日志字段落盘
        var mqttServer = new MultiSerialTool.Protocols.Mqtt.MqttServerInfo { Id = "svc_srv", Name = "Svc" };
        var mqttDevice = new MultiSerialTool.Protocols.Mqtt.MqttDeviceInfo
        {
            DeviceId = "dev02", ServerId = mqttServer.Id, Model = "ctb501"
        };
        string mqttLogKey = MultiSerialTool.Protocols.Mqtt.MqttRuleStore.MakeDeviceKey(mqttServer, mqttDevice);
        string mqttLogRule = Path.Combine(AppPaths.FileRulesDirectory, mqttLogKey + ".json");
        try
        {
            FileRuleStore.Save(mqttLogKey, new FileExportRule
            {
                RealtimeEnabled = true,
                Directory = recorderDir,
                FileName = "mqtt_{device}_{date}",
                Format = FileExportFormats.Csv
            });
            MultiSerialTool.Protocols.Mqtt.MqttViewModel.RecordRealtime(mqttServer, mqttDevice,
                new MultiSerialTool.Protocols.Mqtt.MqttLogEntry
                {
                    Time = time, IsTx = false, DeviceId = "dev02", Topic = "scb/dev02/uplink",
                    Payload = "AB", PayloadBytes = new byte[] { 0x41, 0x42 }
                });
            MultiSerialTool.Protocols.Mqtt.MqttViewModel.RecordRealtime(mqttServer, mqttDevice,
                new MultiSerialTool.Protocols.Mqtt.MqttLogEntry
                {
                    Time = time, IsTx = true, DeviceId = "dev02", Topic = "scb/dev02/downlink",
                    Payload = "C", PayloadBytes = new byte[] { 0x43 }
                });
            RealtimeFileRecorder.Current.CloseAll();

            string mqttLogPath = Path.Combine(recorderDir, $"mqtt_dev02_{time:yyyyMMdd}.csv");
            Check("记录器-MQTT 消息入口落盘", File.Exists(mqttLogPath), mqttLogPath);
            if (File.Exists(mqttLogPath))
            {
                string csv = File.ReadAllText(mqttLogPath, Encoding.UTF8);
                Check("记录器-MQTT 消息入口 RX/TX 与 HEX",
                    csv.Contains(",RX,41 42,AB") && csv.Contains(",TX,43,C"));
            }
        }
        finally
        {
            RealtimeFileRecorder.Current.CloseAll();
            try { File.Delete(mqttLogRule); } catch { }
        }
    }
    finally
    {
        RealtimeFileRecorder.Current.CloseAll();
        try { File.Delete(ruleFile); } catch { }
        try { Directory.Delete(recorderDir, true); } catch { }
    }
}

// ================= E. 导出格式常量 =================
Console.WriteLine();
Console.WriteLine("=== E. FileExportFormats ===");
Check("扩展名映射", FileExportFormats.GetExtension(FileExportFormats.Csv) == ".csv"
                   && FileExportFormats.GetExtension(FileExportFormats.Txt) == ".txt"
                   && FileExportFormats.GetExtension(FileExportFormats.Hex) == ".hex"
                   && FileExportFormats.GetExtension(FileExportFormats.Json) == ".jsonl");
Check("下拉选项顺序", string.Join(",", FileExportFormats.All) == "csv,txt,hex,json");
Check("默认导出目录在文档下", AppPaths.DefaultExportDirectory.Contains("MultiSerialTool"));
Check("默认规则关闭实时写入", !FileRuleStore.CreateDefault().RealtimeEnabled);

// ================= F. 更新清单与版本比较 =================
Console.WriteLine();
Console.WriteLine("=== F. 更新清单与版本比较 ===");

Check("版本-数值比较", UpdateVersions.Compare("1.2.10", "1.2.9") > 0);
Check("版本-相同", UpdateVersions.Compare("1.0.6", "1.0.6") == 0);
Check("版本-v 前缀", UpdateVersions.Compare("v1.0.7", "1.0.6") > 0);
Check("版本-预发布低于同号正式版", UpdateVersions.Compare("1.2.3-beta", "1.2.3") < 0);
Check("版本-预发布之间比较", UpdateVersions.Compare("1.2.3-beta.2", "1.2.3-beta.1") > 0);
Check("版本-非法串回退字符串比较", UpdateVersions.Compare("abc", "abd") < 0);

string manifestJson = """
    {
      "version": "9.9.9",
      "exeName": "MultiSerialTool-hfl.exe",
      "forceUpdate": true,
      "packageUrl": "app-9.9.9.zip",
      "sha256": "ABCDEF",
      "size": 123,
      "releaseNotes": "notes",
      "publishedAt": "2026-11-20T08:00:00+08:00"
    }
    """;

var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestJson, JsonFile.Options);
Check("清单-解析必填字段", manifest is { Version: "9.9.9", ForceUpdate: true, Size: 123 });
Check("清单-缺安装包字段为 null", manifest?.InstallerUrl is null && manifest?.InstallerSha256 is null);

var helper = UpdateApplier.BuildHelperStartInfo("Write-Output 1", new Dictionary<string, string>
{
    ["MST_SRC"] = @"C:\程序 目录\子目录"
});
Check("替换器-路径不进命令行",
    !helper.Arguments.Contains("程序") && helper.Arguments.Contains("-EncodedCommand"));
Check("替换器-路径走环境变量", helper.Environment["MST_SRC"] == @"C:\程序 目录\子目录");

string updateDir = Path.Combine(Path.GetTempPath(), "mst-update-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(updateDir);
try
{
    string payload = Path.Combine(updateDir, "payload.bin");
    File.WriteAllBytes(payload, new byte[] { 1, 2, 3, 4, 5 });
    string payloadSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(payload)));

    string copied = await UpdateService.Current.DownloadAsync(payload, payloadSha, 5, Path.Combine(updateDir, "ok.bin"));
    Check("下载-本地包校验通过", File.Exists(copied) && new FileInfo(copied).Length == 5);

    string badTarget = Path.Combine(updateDir, "bad.bin");
    bool rejected = false;
    try
    {
        await UpdateService.Current.DownloadAsync(payload, "00FF", 5, badTarget);
    }
    catch (UpdateException)
    {
        rejected = true;
    }

    Check("下载-校验不符被拒绝且不留残文件", rejected && !File.Exists(badTarget));

    Check("地址-相对路径解析",
        UpdateService.ResolveAssetUrl("app.zip").EndsWith("app.zip", StringComparison.OrdinalIgnoreCase));

    // 本地目录充当发布源：清单与包放在同一目录，包地址用相对文件名
    string feed = Path.Combine(updateDir, "feed");
    Directory.CreateDirectory(feed);
    string feedZip = Path.Combine(feed, "app-9.9.9.zip");
    File.WriteAllBytes(feedZip, new byte[] { 9, 9, 9 });
    string feedSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(feedZip)));
    File.WriteAllText(Path.Combine(feed, "update_manifest.json"), $$"""
        {
          "version": "9.9.9",
          "exeName": "MultiSerialTool-hfl.exe",
          "packageUrl": "app-9.9.9.zip",
          "sha256": "{{feedSha}}",
          "size": 3,
          "forceUpdate": false
        }
        """);

    string? previousSource = Environment.GetEnvironmentVariable(UpdateService.ManifestUrlVariable);
    Environment.SetEnvironmentVariable(
        UpdateService.ManifestUrlVariable, Path.Combine(feed, "update_manifest.json"));
    try
    {
        var check = await UpdateService.Current.CheckAsync();
        Check("检查-本地清单识别新版本",
            check.Available && check.Latest == "9.9.9" && check.Manifest?.PackageUrl == "app-9.9.9.zip");
        Check("检查-相对包地址指向清单目录",
            UpdateService.ResolveAssetUrl("app-9.9.9.zip") == feedZip);
    }
    finally
    {
        Environment.SetEnvironmentVariable(UpdateService.ManifestUrlVariable, previousSource);
    }
}
finally
{
    try { Directory.Delete(updateDir, true); } catch { }
}

// ================= G. 通用测试流程与计量值模板 =================
Console.WriteLine();
Console.WriteLine("=== G. 通用测试流程与计量值模板 ===");
{
    var uuidResp = Convert.FromHexString("5357494F545413810BCA5A88E1EAF03C2D5CB5");
    var uuidParse = new ParseRule
    {
        Type = "hex", Offset = 9, Length = 8,
        FrameFilter = "53 57 49 4F 54 54 13 81 0B ?? ?? ?? ?? ?? ?? ?? ?? ?? ??"
    };
    var uuidVal = FrameParser.Parse(uuidParse, uuidResp, "");
    Check("解析-hex 按偏移取 UUID", uuidVal.Display == "CA5A88E1EAF03C2D", uuidVal.Display ?? "null");

    var apnResp = Convert.FromHexString("5357494F545417810F696F742E316E63652E6E6574E6CD");
    var apnParse = new ParseRule
    {
        Type = "ascii", Offset = 9, Length = 12,
        FrameFilter = "53 57 49 4F 54 54 17 81 0F ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ??"
    };
    var apnVal = FrameParser.Parse(apnParse, apnResp, "");
    Check("解析-ascii 按偏移取 APN", apnVal.Display == "iot.1nce.net", apnVal.Display ?? "null");

    const string calText =
        "Voltage = 220.00, Current = 0.89, Power = 195.41, Total energy = 133.03, Energy address = 836";
    var powerVal = FrameParser.Parse(
        new ParseRule { Type = "regex", Pattern = @"Power\s*=\s*([\d.]+)" },
        Array.Empty<byte>(), calText);
    Check("解析-regex 校准功率",
        powerVal.Numeric is not null && Math.Abs(powerVal.Numeric.Value - 195.41) < 1e-9,
        powerVal.Numeric?.ToString() ?? "null");

    Check("CSV-超 8 位数字转文本公式",
        CsvCell.Escape("123456789") == "\"=\"\"123456789\"\"\"",
        CsvCell.Escape("123456789"));
    Check("CSV-8 位数字保持原样", CsvCell.Escape("12345678") == "12345678", CsvCell.Escape("12345678"));
    Check("CSV-长数字文本还原", CsvCell.NormalizeTextCell("=\"123456789\"") == "123456789");

    var flowDir = Path.Combine(Path.GetTempPath(), "MultiSerialToolTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(flowDir);
    try
    {
        var flowPath = Path.Combine(flowDir, "计量值测试.csv");
        var headers = new[] { "ID", "电参数日志读取数据", "0~10V", "功率实际值", "精度", "记录时间", "端口" };
        var row1 = new Dictionary<string, string>
        {
            ["ID"] = "1234567890123456",
            ["电参数日志读取数据"] = "[2026-05-09 16:46:38.198]: Voltage = 220.00, Current = 0.89, Power = 195.41",
            ["0~10V"] = "10.04",
            ["功率实际值"] = "195.3",
            ["精度"] = "0.0563%",
            ["记录时间"] = "2026-05-09 16:46:38",
            ["端口"] = "COM9"
        };
        TestFlowCsvStore.Upsert(flowPath, headers, row1, new[] { "ID", "端口" });
        string text1 = File.ReadAllText(flowPath, Encoding.UTF8);
        Check("流程CSV-长数字写入文本公式",
            text1.Contains("\"=\"\"1234567890123456\"\"\""),
            text1.Split('\n').ElementAtOrDefault(1) ?? "空");
        Check("流程CSV-表头正确",
            text1.Split('\n')[0].Trim() == string.Join(",", headers),
            text1.Split('\n')[0]);

        var row2 = new Dictionary<string, string>(row1)
        {
            ["0~10V"] = "10.06",
            ["功率实际值"] = "195.2",
            ["精度"] = "0.1025%",
            ["记录时间"] = "2026-05-10 09:00:00"
        };
        TestFlowCsvStore.Upsert(flowPath, headers, row2, new[] { "ID", "端口" });
        TestFlowCsvStore.Read(flowPath, out _, out var rows);
        Check("流程CSV-同设备同端口去重", rows.Count == 1, $"行数={rows.Count}");
        Check("流程CSV-保留最新记录",
            rows.Count == 1 && rows[0]["0~10V"] == "10.06" && rows[0]["记录时间"] == "2026-05-10 09:00:00",
            rows.Count == 0 ? "空" : $"{rows[0]["0~10V"]} / {rows[0]["记录时间"]}");
        Check("流程CSV-读回长数字还原",
            rows.Count == 1 && rows[0]["ID"] == "1234567890123456");

        var rowOtherPort = new Dictionary<string, string>(row2) { ["端口"] = "COM10" };
        TestFlowCsvStore.Upsert(flowPath, headers, rowOtherPort, new[] { "ID", "端口" });
        TestFlowCsvStore.Read(flowPath, out _, out var rows2);
        Check("流程CSV-不同端口保留独立行", rows2.Count == 2, $"行数={rows2.Count}");
    }
    finally
    {
        try { Directory.Delete(flowDir, true); } catch { }
    }

    // 测试计划目录：testPlans 支持多计划，过滤停用项，可切换选择
    var multiPlanRule = new DeviceRuleSet
    {
        DeviceType = "MultiPlan",
        TestPlans =
        {
            new TestFlowRule { Title = "计划A", Enabled = true },
            new TestFlowRule { Title = "计划B", Enabled = false },
            new TestFlowRule { Title = "计划C", Enabled = true }
        }
    };
    var planList = multiPlanRule.GetTestPlans();
    Check("测试计划-多计划过滤停用项",
        planList.Count == 2 && planList[0].Title == "计划A" && planList[1].Title == "计划C",
        string.Join(",", planList.Select(p => p.Title)));
    TestFlowService.Current.ConfigurePlans(multiPlanRule);
    TestFlowService.Current.SelectPlan("计划C");
    Check("测试计划-选择切换生效",
        TestFlowService.Current.SelectedPlanTitle == "计划C",
        TestFlowService.Current.SelectedPlanTitle);

    // 流程引擎端到端：模拟两条命令应答、人工输入与保存
    string e2eFileName = "flow_e2e_" + Guid.NewGuid().ToString("N")[..8] + ".csv";
    string e2ePath = Path.Combine(ProductionRecordService.RootDirectory, e2eFileName);
    var flowDevice = new SerialDeviceInfo { Name = "COM_FLOW_E2E", FullName = "Flow E2E" };
    var flowRule = new DeviceRuleSet
    {
        DeviceType = "FlowE2E",
        Commands =
        {
            new CommandRule
            {
                Name = "Q1", Mode = CommandRuleMode.Manual, Enabled = true,
                TxFrame = "01", Format = "hex",
                Expect = new ExpectRule { MatchMode = "exact", Expected = "01", TimeoutMs = 1000 }
            },
            new CommandRule
            {
                Name = "Q2", Mode = CommandRuleMode.Manual, Enabled = true,
                TxFrame = "02", Format = "hex",
                Expect = new ExpectRule { MatchMode = "exact", Expected = "02", TimeoutMs = 1000 }
            }
        },
        TestFlow = new TestFlowRule
        {
            Enabled = true,
            AutoStartOnConnect = true,
            Title = "流程E2E",
            OutputFile = e2eFileName,
            DedupBy = { "ID", "端口" },
            Steps =
            {
                new TestFlowStepRule { Name = "查 UUID", Type = "command", Command = "Q1" },
                new TestFlowStepRule { Name = "校准", Type = "command", Command = "Q2" },
                new TestFlowStepRule
                {
                    Name = "输入电压", Type = "input", InputKey = "voltage_0_10",
                    Label = "0~10V", InputSource = "manual"
                },
                new TestFlowStepRule
                {
                    Name = "输入功率", Type = "input", InputKey = "actual_power",
                    Label = "功率实际值", InputSource = "manual"
                },
                new TestFlowStepRule { Name = "保存", Type = "save" }
            },
            Columns =
            {
                new TestFlowColumnRule { Header = "ID", Source = "field:uuid" },
                new TestFlowColumnRule
                {
                    Header = "电参数日志读取数据",
                    Source = @"rxlog:Voltage\s*=[\s\S]*?Power\s*=",
                    Prefix = "[{time:yyyy-MM-dd HH:mm:ss.fff}]: "
                },
                new TestFlowColumnRule { Header = "0~10V", Source = "input:voltage_0_10" },
                new TestFlowColumnRule { Header = "功率实际值", Source = "input:actual_power" },
                new TestFlowColumnRule { Header = "计量值-功率", Source = "value:cal_power", Format = "0.00" },
                new TestFlowColumnRule { Header = "精度", Source = "accuracy:计量值-功率:功率实际值", Format = "0.####" },
                new TestFlowColumnRule { Header = "记录时间", Source = "time", Format = "yyyy-MM-dd HH:mm:ss" },
                new TestFlowColumnRule { Header = "端口", Source = "port" }
            }
        }
    };

    ReportGroup MakeGroup(string text)
    {
        var group = new ReportGroup { Time = new DateTime(2026, 5, 9, 16, 46, 38, 198) };
        group.Add(new SerialRawChunk
        {
            Time = group.Time,
            Bytes = Encoding.UTF8.GetBytes(text)
        });
        return group;
    }

    TestSessionService.Current.Start(flowDevice);
    TestFlowService.Current.CommandSender = (dev, cmdName) =>
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(30);
            if (cmdName == "Q1")
            {
                TestFlowService.Current.OnRxGroup(dev, MakeGroup("53 57 49 4F 54 54 13 81 0B CA 5A 88 E1 EA F0 3C 2D 5C B5"),
                    new Dictionary<string, double?>(),
                    new Dictionary<string, string> { ["uuid"] = "CA5A88E1EAF03C2D" });
            }
            else if (cmdName == "Q2")
            {
                TestFlowService.Current.OnRxGroup(dev,
                    MakeGroup("Voltage = 220.00, Current = 0.89, Power = 195.41, Total energy = 133.03, Energy address = 836"),
                    new Dictionary<string, double?> { ["cal_power"] = 195.41 },
                    new Dictionary<string, string> { ["uuid"] = "CA5A88E1EAF03C2D" });
            }
            TestSessionService.Current.Resolve(dev, cmdName, true, "ok");
        });
        return true;
    };

    TestFlowService.Current.OnDeviceConnected(flowDevice, flowRule);
    bool waitInput = false;
    for (int i = 0; i < 100 && !waitInput; i++)
    {
        waitInput = TestFlowService.Current.IsWaitingInput;
        if (!waitInput)
            Thread.Sleep(20);
    }
    Check("流程引擎-命令通过后进入输入步骤", waitInput, TestFlowService.Current.StatusText);

    bool firstInput = waitInput && TestFlowService.Current.SubmitInput("10.04");
    bool secondInput = firstInput && TestFlowService.Current.SubmitInput("195.3");
    bool completed = false;
    for (int i = 0; i < 50 && !completed; i++)
    {
        completed = TestFlowService.Current.IsCompleted;
        if (!completed)
            Thread.Sleep(20);
    }
    Check("流程引擎-输入后保存完成", secondInput && completed, TestFlowService.Current.StatusText);
    Check("流程引擎-输出 CSV 生成", File.Exists(e2ePath), e2ePath);
    if (File.Exists(e2ePath))
    {
        TestFlowCsvStore.Read(e2ePath, out var e2eHeaders, out var e2eRows);
        Check("流程引擎-CSV 行数与列数",
            e2eRows.Count == 1 && e2eHeaders.Count == 8,
            $"行={e2eRows.Count} 列={e2eHeaders.Count}");
        if (e2eRows.Count == 1)
        {
            var r = e2eRows[0];
            Check("流程引擎-ID 取自解析字段", r["ID"] == "CA5A88E1EAF03C2D", r["ID"]);
            Check("流程引擎-日志列取自 rxlog",
                r["电参数日志读取数据"].Contains("Voltage = 220.00, Current = 0.89, Power = 195.41"),
                r["电参数日志读取数据"]);
            Check("流程引擎-输入列写入",
                r["0~10V"] == "10.04" && r["功率实际值"] == "195.3",
                $"{r["0~10V"]}/{r["功率实际值"]}");
            Check("流程引擎-功率与精度计算",
                r["计量值-功率"] == "195.41" && r["精度"] == "0.0563%",
                $"{r["计量值-功率"]} / {r["精度"]}");
            Check("流程引擎-端口与时间列", r["端口"] == "COM_FLOW_E2E" && r["记录时间"].Length > 0,
                $"{r["端口"]} / {r["记录时间"]}");
        }
    }
    TestFlowService.Current.OnDeviceDisconnected(flowDevice);
    TestFlowService.Current.CommandSender = null;
    try { if (File.Exists(e2ePath)) File.Delete(e2ePath); } catch { }
}

Console.WriteLine($"=== 结果：{pass} 通过 / {fail} 失败 / {skip} 跳过 ===");
return fail == 0 ? 0 : 1;
