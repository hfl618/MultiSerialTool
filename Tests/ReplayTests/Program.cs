using System.Text;
using MultiSerialTool.Protocols.Serial;

// 带参数时只解析指定记录文件并打印摘要：
// dotnet run --project Tests/ReplayTests -- <文件路径>
if (args.Length > 0)
{
    string target = args[0];
    Console.WriteLine($"=== 解析记录文件：{target} ===");
    try
    {
        var fileLog = ReplayLogReader.Read(target);
        Console.WriteLine($"条目={fileLog.Entries.Count} 带时间戳={fileLog.HasTimestamps} " +
                          $"时长={fileLog.Duration} " +
                          $"TX={fileLog.Entries.Count(e => e.IsTx)} " +
                          $"RX={fileLog.Entries.Count(e => !e.IsTx)}");
        foreach (var entry in fileLog.Entries.Take(3))
            Console.WriteLine($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} " +
                              $"{(entry.IsTx ? "TX" : "RX")} {entry.HexText}");
        if (fileLog.Entries.Count > 0)
            Console.WriteLine($"末条: {fileLog.Entries[^1].Time:yyyy-MM-dd HH:mm:ss.fff} " +
                              $"{(fileLog.Entries[^1].IsTx ? "TX" : "RX")} " +
                              $"{fileLog.Entries[^1].HexText}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"解析失败：{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
    if (ok) pass++; else fail++;
}

string root = Path.Combine(Path.GetTempPath(), "replaytests_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

try
{
    Console.WriteLine("=== ReplayLogReader 回放文件解析测试 ===");

    // CSV：表头 + 引号字段 + 逗号 + BOM
    string csv = Path.Combine(root, "sample.csv");
    File.WriteAllText(csv,
        "时间,方向,HEX,ASCII\r\n" +
        "2026-12-11 10:00:00.000,TX,41 54 0D 0A,AT\r\n" +
        "2026-12-11 10:00:00.500,RX,01 02,\r\n" +
        "2026-12-11 10:00:01.000,TX,\"DE AD\",\"x,y\"\r\n",
        new UTF8Encoding(true));

    var log = ReplayLogReader.Read(csv);
    Check("CSV 跳过表头", log.Entries.Count == 3, $"count={log.Entries.Count}");
    Check("CSV 有时间戳", log.HasTimestamps);
    Check("CSV 偏移 0/500/1000",
        log.Entries[0].Offset == TimeSpan.Zero
        && log.Entries[1].Offset == TimeSpan.FromMilliseconds(500)
        && log.Entries[2].Offset == TimeSpan.FromMilliseconds(1000),
        $"{log.Entries[0].Offset}/{log.Entries[1].Offset}/{log.Entries[2].Offset}");
    Check("CSV 方向", log.Entries[0].IsTx && !log.Entries[1].IsTx && log.Entries[2].IsTx);
    Check("CSV 保留原始时间", log.Entries[1].Time == new DateTime(2026, 12, 11, 10, 0, 0, 500),
        log.Entries[1].Time?.ToString("O"));
    Check("CSV HEX 字节", log.Entries[0].Bytes.SequenceEqual(new byte[] { 0x41, 0x54, 0x0D, 0x0A }));
    Check("CSV 引号 HEX", log.Entries[2].Bytes.SequenceEqual(new byte[] { 0xDE, 0xAD }));
    Check("CSV 总时长", log.Duration == TimeSpan.FromSeconds(1), log.Duration.ToString());

    // TXT：时间 + 方向 + 文本
    string txt = Path.Combine(root, "sample.txt");
    File.WriteAllText(txt,
        "[2026-12-11 10:00:00.000] TX hello\r\n" +
        "[2026-12-11 10:00:02.000] RX world\r\n");

    log = ReplayLogReader.Read(txt);
    Check("TXT 行数", log.Entries.Count == 2, $"count={log.Entries.Count}");
    Check("TXT 偏移 2 秒", log.Entries[1].Offset == TimeSpan.FromSeconds(2));
    Check("TXT 方向", log.Entries[0].IsTx && !log.Entries[1].IsTx);
    Check("TXT 文本编码", Encoding.UTF8.GetString(log.Entries[0].Bytes) == "hello");

    // TXT 正文是 HEX 文本时按字节还原；无时间戳的纯 HEX 行按接收导入
    string txtHex = Path.Combine(root, "hextext.txt");
    File.WriteAllText(txtHex,
        "[2026-12-11 10:00:00.000] TX 32 30 32 36\r\n" +
        "69 74 6C 65 6E\r\n");
    var hexTxtLog = ReplayLogReader.Read(txtHex);
    Check("TXT HEX 正文解码为字节", hexTxtLog.Entries.Count == 2
        && hexTxtLog.Entries[0].Bytes.SequenceEqual(new byte[] { 0x32, 0x30, 0x32, 0x36 }),
        $"count={hexTxtLog.Entries.Count}");
    Check("TXT 无时间戳 HEX 行按接收导入", hexTxtLog.Entries.Count == 2
        && !hexTxtLog.Entries[1].IsTx
        && Encoding.UTF8.GetString(hexTxtLog.Entries[1].Bytes) == "itlen");
    Check("TXT 续行沿用上一行时间", hexTxtLog.Entries.Count == 2
        && hexTxtLog.Entries[1].Time == new DateTime(2026, 12, 11, 10, 0, 0),
        hexTxtLog.Entries.Count == 2 ? hexTxtLog.Entries[1].Time?.ToString("O") : null);

    // HEX：每行一段，无时间戳；0x 前缀、逗号、紧凑写法、注释
    string hex = Path.Combine(root, "sample.hex");
    File.WriteAllText(hex, "41 54\r\n0x01,0x02\r\n// comment\r\nAABB\r\n");

    log = ReplayLogReader.Read(hex);
    Check("HEX 行数", log.Entries.Count == 3, $"count={log.Entries.Count}");
    Check("HEX 无时间戳", !log.HasTimestamps);
    Check("HEX 固定间隔 200ms",
        log.Entries[0].Offset == TimeSpan.Zero
        && log.Entries[1].Offset == TimeSpan.FromMilliseconds(200)
        && log.Entries[2].Offset == TimeSpan.FromMilliseconds(400));
    Check("HEX 全部按发送", log.Entries.All(e => e.IsTx));
    Check("HEX 紧凑字节", log.Entries[2].Bytes.SequenceEqual(new byte[] { 0xAA, 0xBB }));

    // JSONL：hex 为空时回退 ASCII；方向保留
    string jsonl = Path.Combine(root, "sample.jsonl");
    File.WriteAllLines(jsonl, new[]
    {
        "{\"time\":\"2026-12-11 10:00:00.000\",\"dir\":\"TX\",\"hex\":\"41 54\",\"ascii\":\"AT\"}",
        "{\"time\":\"2026-12-11 10:00:00.250\",\"dir\":\"RX\",\"hex\":\"\",\"ascii\":\"OK\"}"
    });

    log = ReplayLogReader.Read(jsonl);
    Check("JSONL 行数", log.Entries.Count == 2, $"count={log.Entries.Count}");
    Check("JSONL 偏移 250ms", log.Entries[1].Offset == TimeSpan.FromMilliseconds(250));
    Check("JSONL 方向", log.Entries[0].IsTx && !log.Entries[1].IsTx);
    Check("JSONL ASCII 回退", Encoding.UTF8.GetString(log.Entries[1].Bytes) == "OK");

    // 未知扩展名：按首行嗅探为 CSV
    string unknown = Path.Combine(root, "sample.dat");
    File.WriteAllText(unknown,
        "时间,方向,HEX,ASCII\r\n" +
        "2026-12-11 10:00:00.000,RX,01 02,\r\n");
    log = ReplayLogReader.Read(unknown);
    Check("未知扩展名嗅探", log.Entries.Count == 1 && !log.Entries[0].IsTx,
        $"count={log.Entries.Count}");

    // 文件被其他程序占用（允许读、不允许写）时仍能共享读取
    string locked = Path.Combine(root, "locked.txt");
    File.WriteAllText(locked, "[2026-12-11 10:00:00.000] TX hi\r\n");
    using (var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite,
                                       FileShare.Read))
    {
        bool plainReadFailed = false;
        try
        {
            File.ReadAllText(locked);
        }
        catch (IOException)
        {
            plainReadFailed = true;
        }

        Check("对照：普通读取被占用文件失败", plainReadFailed);
        var lockedLog = ReplayLogReader.Read(locked);
        Check("共享读取被占用文件", lockedLog.Entries.Count == 1,
            $"count={lockedLog.Entries.Count}");
    }
}
finally
{
    Directory.Delete(root, true);
}

Console.WriteLine($"=== 结果：{pass} 通过 / {fail} 失败 ===");
return fail == 0 ? 0 : 1;
