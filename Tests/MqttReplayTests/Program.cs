using System.IO;
using System.Text;
using MultiSerialTool.Protocols.Mqtt;

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail)
{
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
    if (ok) pass++; else fail++;
}

string dir = Path.Combine(Path.GetTempPath(), "MqttReplayTests_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);

try
{
    Console.WriteLine("=== MQTT 回放解析测试 ===");

    // 1. CSV + JSON 字段规则：只取 RX，保留原始时间
    var jsonRule = new MqttChartRule
    {
        Chart = "电压",
        Topic = "uplink",
        Fields =
        {
            new MqttChartFieldRule
            {
                Key = "v",
                Label = "电压",
                Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Path = "v", Unit = "V" }
            }
        }
    };

    string csvPath = Path.Combine(dir, "device.csv");
    File.WriteAllText(csvPath,
        "时间,方向,HEX,ASCII\n" +
        "2026-12-25 10:00:00.000,RX,7B2276223A31322E357D,\"{\"\"v\"\":12.5}\"\n" +
        "2026-12-25 10:00:01.000,TX,7B2276223A392E397D,\"{\"\"v\"\":9.9}\"\n" +
        "2026-12-25 10:00:02.000,RX,7B2276223A31332E307D,\"{\"\"v\"\":13.0}\"\n",
        Encoding.UTF8);

    var csvResult = MqttReplayLoader.Load(csvPath, new[] { jsonRule }, "uplink", "/scb/dev1/uplink");
    Check("CSV 跳过 TX 只保留 RX", csvResult.TotalLines == 3 && csvResult.RxLines == 2 && csvResult.Groups.Count == 2,
        $"total={csvResult.TotalLines} rx={csvResult.RxLines} groups={csvResult.Groups.Count}");
    Check("CSV 保留记录原始时间并解析 JSON 字段",
        csvResult.Groups.Count == 2
        && csvResult.Groups[0].Time == new DateTime(2026, 12, 25, 10, 0, 0)
        && csvResult.Groups[0].CombinedText.Contains("12.5", StringComparison.Ordinal)
        && csvResult.Groups[1].CombinedText.Contains("13", StringComparison.Ordinal),
        csvResult.Groups.Count > 0 ? csvResult.Groups[0].CombinedText : "empty");

    // 2. CSV + HEX 偏移解析 + 字节过滤 + sum8 校验
    var hexRule = new MqttChartRule
    {
        Chart = "能耗",
        Topic = "*",
        Payload = "hex",
        Filter =
        {
            new MqttPayloadCondition { Type = "bytes", Offset = 0, Length = 2, Value = "D6 0B" },
            new MqttPayloadCondition { Type = "sum8", Offset = 0, Length = 10, CompareOffset = 10 }
        },
        Fields =
        {
            new MqttChartFieldRule
            {
                Key = "energy",
                Label = "能耗",
                Parse = new MqttFieldParseRule
                {
                    Mode = "hexOffset", Offset = 2, Length = 4,
                    DataType = "u32", Endian = "little", Scale = 0.1, Unit = "Wh"
                }
            }
        }
    };

    string hexCsv = Path.Combine(dir, "hex.csv");
    File.WriteAllText(hexCsv,
        "时间,方向,HEX,ASCII\n" +
        "2026-12-25 10:01:00.000,RX,D60B9201000062090000DF,\n" +
        "2026-12-25 10:01:01.000,RX,D60B9201000062090000FF,\n",
        Encoding.UTF8);

    var hexResult = MqttReplayLoader.Load(hexCsv, new[] { hexRule }, "uplink", "/scb/dev1/uplink");
    Check("HEX 偏移规则 + 过滤/sum8 只保留校验通过帧",
        hexResult.Groups.Count == 1
        && hexResult.Groups[0].CombinedText.Contains("40.2", StringComparison.Ordinal),
        hexResult.Groups.Count > 0 ? hexResult.Groups[0].CombinedText : "empty");

    // 3. 纯 HEX 文件无方向：全部按 RX 处理
    string hexFile = Path.Combine(dir, "raw.hex");
    File.WriteAllText(hexFile, "D60B9201000062090000DF\n");
    var rawHexResult = MqttReplayLoader.Load(hexFile, new[] { hexRule }, "uplink", "/scb/dev1/uplink");
    Check("纯 HEX 文件按 RX 解析",
        rawHexResult.RxLines == 1 && rawHexResult.Groups.Count == 1,
        $"rx={rawHexResult.RxLines} groups={rawHexResult.Groups.Count}");

    // 4. 旧文件没有 Topic 时用设备上行主题兜底；无规则时按 JSON 平铺兼容
    string jsonOnlyCsv = Path.Combine(dir, "norule.csv");
    File.WriteAllText(jsonOnlyCsv,
        "时间,方向,HEX,ASCII\n" +
        "2026-12-25 10:02:00.000,RX,7B2261223A317D,\"{\"\"a\"\":1}\"\n",
        Encoding.UTF8);
    var noRuleResult = MqttReplayLoader.Load(jsonOnlyCsv, Array.Empty<MqttChartRule>(), "uplink", "/scb/dev1/uplink");
    Check("无规则回退 JSON 平铺",
        noRuleResult.Groups.Count == 1
        && noRuleResult.Groups[0].CombinedText.Contains("a: 1", StringComparison.Ordinal),
        noRuleResult.Groups.Count > 0 ? noRuleResult.Groups[0].CombinedText : "empty");

    // 5. 设备来源标记
    var manual = new MqttDeviceInfo { DeviceId = "dev1", Source = MqttDeviceInfo.SourceManual };
    var auto = new MqttDeviceInfo { DeviceId = "dev2" };
    var replay = new MqttDeviceInfo { DeviceId = "replay:test", Source = MqttDeviceInfo.SourceReplay };
    Check("设备来源标记",
        manual.IsManual && !manual.IsReplay
        && !auto.IsManual && !auto.IsReplay
        && replay.IsReplay && !replay.IsManual,
        $"manual={manual.SourceTag} auto={auto.SourceTag} replay={replay.SourceTag}");
}
finally
{
    try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败忽略 */ }
}

Console.WriteLine($"=== 结果：{pass} 通过 / {fail} 失败 ===");
return fail == 0 ? 0 : 1;
