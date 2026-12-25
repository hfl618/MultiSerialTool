using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Views;

namespace ReplaySmoke;

/// <summary>
/// 导入回放端到端冒烟：创建真实 SerialViewModel 与 ReplayWindow，
/// 加载 CSV 后按「只喂界面」回放，检查日志方向、字节与图表归组。
/// </summary>
internal static class Program
{
    // 追加解析完成会弹模态提示框：后台等窗口出现后关闭它，避免冒烟测试阻塞
    private static void CloseDialogWhenShown(string title)
    {
        var closer = new System.Threading.Thread(() =>
        {
            var deadline = DateTime.Now.AddSeconds(5);
            while (DateTime.Now < deadline)
            {
                IntPtr found = IntPtr.Zero;
                EnumWindows((h, _) =>
                {
                    var sb = new StringBuilder(256);
                    GetWindowText(h, sb, sb.Capacity);
                    if (sb.ToString() == title) { found = h; return false; }
                    return true;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero)
                {
                    PostMessage(found, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                System.Threading.Thread.Sleep(50);
            }
        }) { IsBackground = true };
        closer.Start();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private static int _pass;
    private static int _fail;

    [STAThread]
    private static int Main(string[] args)
    {
        string? realFile = args.Length > 0 ? args[0] : null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await RunAsync(realFile);
            }
            catch (Exception ex)
            {
                Check("冒烟过程无异常", false, ex.ToString());
            }
            finally
            {
                app.Shutdown();
            }
        }));

        app.Run();
        Console.WriteLine($"=== 结果：{_pass} 通过 / {_fail} 失败 ===");
        return _fail == 0 ? 0 : 1;
    }

    private static async Task RunAsync(string? realFile)
    {
        string root = Path.Combine(Path.GetTempPath(), "replaysmoke_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        string csv = Path.Combine(root, "sample.csv");
        File.WriteAllText(csv,
            "时间,方向,HEX,ASCII\r\n" +
            "2026-12-11 10:00:00.000,TX,41 54,\r\n" +
            "2026-12-11 10:00:00.300,RX,01 02,\r\n" +
            "2026-12-11 10:00:01.000,TX,43 4D 44,\r\n",
            new UTF8Encoding(true));

        SerialViewModel? serial = null;
        ReplayWindow? window = null;

        try
        {
            Console.WriteLine("=== 导入回放端到端冒烟 ===");

            serial = new SerialViewModel();
            var workspace = (SerialWorkspaceViewModel)serial.Workspace!;

            var device = new SerialDeviceInfo
            {
                Name = "COM-SMOKE",
                FullName = "Smoke Device (COM-SMOKE)"
            };
            serial.Devices.Add(device);
            serial.SelectedDevice = device;

            Check("工作区已切到冒烟设备", ReferenceEquals(workspace.Device, device));

            window = new ReplayWindow(workspace, device);
            Check("回放窗口创建且标题本地化", window.Title == Loc.T("导入回放"), window.Title);

            // 走窗口真实的加载路径
            var load = typeof(ReplayWindow).GetMethod(
                "LoadFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)load.Invoke(window, new object[] { csv })!;

            var info = (TextBlock)window.FindName("FileInfoText")!;
            string expectedInfo = Loc.T("共 {0} 行，时长 {1}", 3, "00:00:01");
            Check("文件信息已按本地化格式填充", info.Text == expectedInfo, info.Text);

            // 目标：只喂界面
            var target = (ComboBox)window.FindName("TargetBox")!;
            target.SelectedIndex = 1;

            var status = (TextBlock)window.FindName("StatusText")!;
            var start = typeof(ReplayWindow).GetMethod(
                "Start_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var clock = Stopwatch.StartNew();
            start.Invoke(window, new object?[] { window, new RoutedEventArgs() });

            var deadline = DateTime.Now.AddSeconds(5);
            while (DateTime.Now < deadline)
            {
                await Task.Delay(50);
                if (status.Text == Loc.T("导入完成"))
                    break;
            }

            clock.Stop();

            Check("导入完成", status.Text == Loc.T("导入完成"), status.Text);
            Check("一次性导入，不等待原始间隔（<0.8s）",
                  clock.Elapsed < TimeSpan.FromMilliseconds(800), clock.Elapsed.ToString());

            Check("日志行数 3", device.LogEntries.Count == 3, $"count={device.LogEntries.Count}");
            Check("方向 TX/RX/TX",
                  device.LogEntries.Count == 3
                  && device.LogEntries[0].IsTx
                  && !device.LogEntries[1].IsTx
                  && device.LogEntries[2].IsTx);
            Check("日志保留记录中的原始时间",
                  device.LogEntries.Count == 3
                  && device.LogEntries[0].Time == new DateTime(2026, 12, 11, 10, 0, 0)
                  && device.LogEntries[1].Time == new DateTime(2026, 12, 11, 10, 0, 0, 300)
                  && device.LogEntries[2].Time == new DateTime(2026, 12, 11, 10, 0, 1),
                  device.LogEntries.Count == 3
                      ? $"{device.LogEntries[0].Time:HH:mm:ss.fff} / " +
                        $"{device.LogEntries[1].Time:HH:mm:ss.fff} / " +
                        $"{device.LogEntries[2].Time:HH:mm:ss.fff}"
                      : null);
            Check("RX 字节 01 02",
                  device.LogEntries.Count == 3
                  && device.LogEntries[1].Bytes is { Length: 2 } rx
                  && rx[0] == 0x01 && rx[1] == 0x02);
            Check("RX 已注入图表归组", device.LogGroups.Count == 1,
                  $"groups={device.LogGroups.Count}");
            Check("TX 日志显示解码文本而非 HEX 串",
                  device.LogEntries.Count == 3
                  && device.LogEntries[0].Text == "AT"
                  && device.LogEntries[2].Text == "CMD",
                  $"{device.LogEntries[0].Text} / {device.LogEntries[2].Text}");
            Check("导入条目带回放标记且 HEX 开关下仍显示文本",
                  device.LogEntries.All(e => e.IsReplay)
                  && device.LogEntries[0].DisplayContent(true) == "AT"
                  && device.LogEntries[2].DisplayContent(true) == "CMD",
                  device.LogEntries.Count > 0
                      ? device.LogEntries[0].DisplayContent(true)
                      : null);

            // 实时条目仍跟随 HEX 开关
            var liveEntry = new MultiSerialTool.Shared.LogEntry
            {
                Text = "AT",
                HexText = "41 54",
                Bytes = new byte[] { 0x41, 0x54 }
            };
            Check("实时条目仍跟随 HEX 开关",
                  liveEntry.DisplayContent(true) == "41 54"
                  && liveEntry.DisplayContent(false) == "AT");

            // 用户格式：TXT 正文是十六进制文本，导入后日志应显示解码后的文本
            string txtHex = Path.Combine(root, "hextext.txt");
            File.WriteAllText(txtHex,
                "[2026-12-11 12:53:20] TX 32 30 32 36 2D 31 32 2D 31 30 20 31 31 3A 33 30 3A 32 37 " +
                "20 20 56 6F 6C 74 61 67 65 20 3D 20 32 37 34 2E 39 35\r\n",
                new UTF8Encoding(true));

            int beforeHexTxt = device.LogEntries.Count;
            await (Task)load.Invoke(window, new object[] { txtHex })!;
            start.Invoke(window, new object?[] { window, new RoutedEventArgs() });

            Check("TXT HEX 正文导入为可读文本",
                  device.LogEntries.Count == beforeHexTxt + 1
                  && device.LogEntries[^1].IsTx
                  && device.LogEntries[^1].DisplayContent(true)
                      .StartsWith("2026-12-10 11:30:27", StringComparison.Ordinal),
                  device.LogEntries.Count > 0
                      ? device.LogEntries[^1].DisplayContent(true)
                      : null);

            // 图表解析：导入的 RX 数据应按图表规则生成曲线点
            string chartTxt = Path.Combine(root, "chart.txt");
            File.WriteAllText(chartTxt,
                "[2026-12-11 10:00:00.000] RX Voltage = 274.95, Current = 0.53, Power = 141.22\r\n" +
                "[2026-12-11 10:00:01.000] RX Voltage = 275.10, Current = 0.54, Power = 141.50\r\n",
                new UTF8Encoding(true));

            var chartView = new ChartView { DataContext = workspace };
            var paste = (TextBox)chartView.FindName("PasteBox")!;
            paste.Text = "Voltage = {%.2f}, Current = {%.2f}, Power = {%.2f}\r\n";
            var rebuild = typeof(ChartView).GetMethod(
                "RebuildRules", BindingFlags.Instance | BindingFlags.NonPublic)!;
            rebuild.Invoke(chartView, null);

            await (Task)load.Invoke(window, new object[] { chartTxt })!;
            start.Invoke(window, new object?[] { window, new RoutedEventArgs() });

            await WaitForChartPointsAsync(chartView, 6);
            Check("图表解析导入的 RX 数据（2 行 × 3 字段）",
                  GetChartPointCount(chartView) == 6,
                  $"points={GetChartPointCount(chartView)}");

            // 串口模式用的注入方式：只喂图表、不重复写日志
            int beforeGroupOnly = device.LogGroups.Count;
            int beforeLogOnly = device.LogEntries.Count;
            workspace.ReplayRx(new DateTime(2026, 12, 11, 10, 0, 2),
                Encoding.UTF8.GetBytes("Voltage = 300.00, Current = 0.60, Power = 150.00"),
                logEntry: false);
            await WaitForChartPointsAsync(chartView, 9);
            Check("图表注入可只喂图表不写日志",
                  device.LogGroups.Count == beforeGroupOnly + 1
                  && device.LogEntries.Count == beforeLogOnly
                  && GetChartPointCount(chartView) == 9,
                  $"groups={device.LogGroups.Count - beforeGroupOnly} " +
                  $"log={device.LogEntries.Count - beforeLogOnly} " +
                  $"points={GetChartPointCount(chartView)}");

            // 隐藏图表页签：页签与数据记录列隐藏、导出排除，但数据继续累计，取消隐藏后恢复
            var tabsField = typeof(ChartView).GetField(
                "_tabs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var tabs = (System.Collections.IList)tabsField.GetValue(chartView)!;
            var tabRuntime = tabs[0]!;
            var setHidden = typeof(ChartView).GetMethod(
                "SetTabHidden", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var getHiddenColumns = typeof(ChartView).GetMethod(
                "GetHiddenColumns", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var chartTabs = chartView.FindName("ChartTabs")!;
            int tabItemCount = ((System.Collections.IEnumerable)chartTabs.GetType()
                .GetProperty("Items")!.GetValue(chartTabs)!).Cast<object>().Count();
            var allHiddenState = (UIElement)chartView.FindName("AllHiddenState")!;

            setHidden.Invoke(chartView, new object?[] { tabRuntime, true, false });
            var hiddenColumns = (IReadOnlySet<string>)getHiddenColumns.Invoke(chartView, null)!;
            int tabItemCountAfterHide = ((System.Collections.IEnumerable)chartTabs.GetType()
                .GetProperty("Items")!.GetValue(chartTabs)!).Cast<object>().Count();

            workspace.ReplayRx(new DateTime(2026, 12, 11, 10, 0, 3),
                Encoding.UTF8.GetBytes("Voltage = 310.00, Current = 0.70, Power = 160.00"),
                logEntry: false);
            await WaitForChartPointsAsync(chartView, 12);

            Check("隐藏页签后页签移除且显示全部隐藏提示",
                  tabItemCount == 1 && tabItemCountAfterHide == 0 &&
                  allHiddenState.Visibility == Visibility.Visible,
                  $"tabs={tabItemCount}->{tabItemCountAfterHide} " +
                  $"allHidden={allHiddenState.Visibility}");
            Check("隐藏页签对应数据列被排除",
                  hiddenColumns.Count == 3 &&
                  hiddenColumns.Contains("图表1.Voltage") &&
                  hiddenColumns.Contains("图表1.Current") &&
                  hiddenColumns.Contains("图表1.Power"),
                  string.Join(",", hiddenColumns));
            Check("隐藏期间数据继续累计",
                  GetChartPointCount(chartView) == 12,
                  $"points={GetChartPointCount(chartView)}");

            setHidden.Invoke(chartView, new object?[] { tabRuntime, false, false });
            int tabItemCountAfterShow = ((System.Collections.IEnumerable)chartTabs.GetType()
                .GetProperty("Items")!.GetValue(chartTabs)!).Cast<object>().Count();
            Check("取消隐藏后页签恢复且数据保留",
                  tabItemCountAfterShow == 1 &&
                  allHiddenState.Visibility == Visibility.Collapsed &&
                  GetChartPointCount(chartView) == 12,
                  $"tabs={tabItemCountAfterShow} points={GetChartPointCount(chartView)}");

            // 追加解析：旧规则页签保留历史字段，但新规则重定义的同名图例须更新正则与锚点，
            // 否则旧字段正则（如 V_sol / Dim）不匹配新日志，整页签解析不出数据
            CloseDialogWhenShown("追加解析");
            var chart2View = new ChartView { DataContext = workspace };
            var paste2 = (TextBox)chart2View.FindName("PasteBox")!;
            paste2.Text =
                "-----chart1 n=\"光伏板\"\r\nV_sol={光伏板电压:%.2f} I_sol={光伏板电流:%.2f} P_sol={光伏板功率:%.2f}\r\n" +
                "-----chart2 n=\"电池组\"\r\nV_bat={电池电压:%.2f}/I_bat={电池电流:%.2f}/SOC={电量:%d}\r\n" +
                "-----chart3 n=\"LED\"\r\nV_led={LED电压:%.2f} I_led={LED电流:%.2f} P_led={LED功率:%.2f}\r\n" +
                "-----chart4 n=\"状态\"\r\nDim={调光:%d} Mode={模式:%d} SOC={电量:%d} BP={电池百分比:%d}\r\n";
            rebuild.Invoke(chart2View, null);

            paste2.Text =
                "-----chart1 n=\"光伏板\"\nSolar voltage={光伏板电压:%.2f} current={光伏板电流:%.2f} power={光伏板功率:%.2f} current offset={电流偏置:%.3f} pwm={PWM:%.2f}\n" +
                "-----chart2 n=\"电池组\"\nBattery voltage={电池电压:%.2f} current={电池电流:%.2f} capacity={电量:%d} mode={模式:%d}\n" +
                "-----chart3 n=\"LED\"\nLED voltage={LED电压:%.2f} current={LED电流:%.2f} power={LED功率:%.2f} energy={能量:%.2f}\n" +
                "-----chart4 n=\"状态\"\nMode={模式:%d}\n";
            var merge = typeof(ChartView).GetMethod("MergeRules", BindingFlags.Instance | BindingFlags.NonPublic)!;
            merge.Invoke(chart2View, null);

            workspace.ReplayRx(new DateTime(2026, 12, 24, 19, 2, 43),
                Encoding.UTF8.GetBytes(
                    "-------------------------------------- 2026-12-24 19:2:44 --------------------------------------\n" +
                    "  Solar voltage: 27.20, current: 0.06,    power: 1.67, current offset: 0.303, pwm: 0.54\n" +
                    "Battery voltage: 14.58, current: 0.09, capacity: 100, mode: 3\n" +
                    "    LED voltage: 37.21, current: 0.06,    power: 2.40, energy: 0.00"),
                logEntry: false);
            await WaitForChartPointsAsync(chart2View, 14);
            Check("追加解析更新旧字段正则与锚点，新格式日志可解析",
                  GetChartPointCount(chart2View) == 14,
                  $"points={GetChartPointCount(chart2View)}");

            // 追加解析新增字段：只回补新字段，已有字段点数不变（不重复画点）
            CloseDialogWhenShown("追加解析");
            paste2.Text =
                "-----chart1 n=\"光伏板\"\nSolar voltage={光伏板电压:%.2f} current={光伏板电流:%.2f} power={光伏板功率:%.2f} current offset={电流偏置:%.3f} pwm={PWM:%.2f} power={功率副本:%.2f}\n" +
                "-----chart2 n=\"电池组\"\nBattery voltage={电池电压:%.2f} current={电池电流:%.2f} capacity={电量:%d} mode={模式:%d}\n" +
                "-----chart3 n=\"LED\"\nLED voltage={LED电压:%.2f} current={LED电流:%.2f} power={LED功率:%.2f} energy={能量:%.2f}\n" +
                "-----chart4 n=\"状态\"\nMode={模式:%d}\n";
            merge.Invoke(chart2View, null);
            var recordTable = (System.Data.DataTable)typeof(ChartView)
                .GetField("_recordTable", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(chart2View)!;
            int copyFilled = recordTable.Rows.Cast<System.Data.DataRow>()
                .Count(r => r["光伏板.功率副本"] != DBNull.Value);
            Check("追加新字段按历史归组回补且旧字段不重复",
                  GetChartPointCount(chart2View) == 15 && copyFilled == 1,
                  $"points={GetChartPointCount(chart2View)} copy={copyFilled}");

            // 未开启规则时已有历史归组：首次追加解析直接回放到图表，不等下一条数据
            CloseDialogWhenShown("追加解析");
            var freshChartView = new ChartView { DataContext = workspace };
            var freshPaste = (TextBox)freshChartView.FindName("PasteBox")!;
            freshPaste.Text = "Voltage={电压:%.2f} Current={电流:%.2f}\n";
            merge.Invoke(freshChartView, null);
            Check("首次追加解析立即回放已有历史归组",
                  GetChartPointCount(freshChartView) == 10,
                  $"points={GetChartPointCount(freshChartView)}");

            // 大批量：贴近真实 3379 行、跨度近 16 小时的 TXT 记录
            string big = Path.Combine(root, "big.txt");
            var builder = new StringBuilder();
            DateTime begin = new(2026, 12, 11, 10, 0, 0);
            for (var i = 0; i < 3379; i++)
            {
                DateTime stamp = begin.AddSeconds(i * 17);
                builder.Append('[')
                       .Append(stamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                       .Append("] ")
                       .Append(i % 2 == 0 ? "TX" : "RX")
                       .Append(" line ")
                       .Append(i)
                       .Append("\r\n");
            }
            File.WriteAllText(big, builder.ToString(), new UTF8Encoding(true));

            await (Task)load.Invoke(window, new object[] { big })!;
            Check("大批量文件识别行数", info.Text.Contains("3379"), info.Text);

            int beforeLog = device.LogEntries.Count;
            int beforeGroups = device.LogGroups.Count;

            var bigClock = Stopwatch.StartNew();
            start.Invoke(window, new object?[] { window, new RoutedEventArgs() });

            var bigDeadline = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < bigDeadline)
            {
                await Task.Delay(50);
                if (status.Text == Loc.T("导入完成"))
                    break;
            }

            bigClock.Stop();

            Check("3379 行一次性导入（<5s）",
                  status.Text == Loc.T("导入完成")
                  && bigClock.Elapsed < TimeSpan.FromSeconds(5),
                  $"{status.Text} {bigClock.Elapsed}");
            Check("大批量日志行数 +3379",
                  device.LogEntries.Count - beforeLog == 3379,
                  $"delta={device.LogEntries.Count - beforeLog}");
            Check("大批量 RX 归组 +1689",
                  device.LogGroups.Count - beforeGroups == 1689,
                  $"delta={device.LogGroups.Count - beforeGroups}");

            // 可选：直接导入真实记录文件
            if (realFile is not null)
            {
                await (Task)load.Invoke(window, new object[] { realFile })!;
                Console.WriteLine($"真实文件信息：{info.Text}");

                int beforeReal = device.LogEntries.Count;
                var realClock = Stopwatch.StartNew();
                start.Invoke(window, new object?[] { window, new RoutedEventArgs() });

                var realDeadline = DateTime.Now.AddSeconds(15);
                while (DateTime.Now < realDeadline)
                {
                    await Task.Delay(50);
                    if (status.Text == Loc.T("导入完成"))
                        break;
                }

                realClock.Stop();
                Check("真实文件导入完成（<10s）",
                      status.Text == Loc.T("导入完成")
                      && realClock.Elapsed < TimeSpan.FromSeconds(10),
                      $"{status.Text} {realClock.Elapsed}");
                Check("真实文件导入了数据",
                      device.LogEntries.Count - beforeReal > 0,
                      $"delta={device.LogEntries.Count - beforeReal}");

                var realTx = device.LogEntries.Skip(beforeReal)
                    .FirstOrDefault(e => e.IsTx);
                Check("真实文件 TX 文本导入",
                      realTx is not null && realTx.DisplayContent(true) == "AT+CGSN",
                      realTx?.DisplayContent(true));
            }
        }
        finally
        {
            window?.Close();
            serial?.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}  {detail}");
        if (ok) _pass++; else _fail++;
    }

    /// <summary>图表实时归组按定时批处理刷新，等待目标点数出现后再断言</summary>
    private static async Task<bool> WaitForChartPointsAsync(ChartView view, int expected, int timeoutMs = 2000)
    {
        var deadline = DateTime.Now.AddMilliseconds(timeoutMs);
        while (GetChartPointCount(view) != expected && DateTime.Now < deadline)
            await Task.Delay(25);

        return GetChartPointCount(view) == expected;
    }

    /// <summary>反射读取图表所有页签的曲线点总数（私有运行时结构，仅冒烟使用）</summary>
    private static int GetChartPointCount(ChartView view)
    {
        var tabsField = typeof(ChartView).GetField(
            "_tabs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tabs = (System.Collections.IEnumerable)tabsField.GetValue(view)!;

        int total = 0;
        foreach (var tab in tabs)
        {
            var fields = (System.Collections.IEnumerable)tab!.GetType()
                .GetProperty("Fields")!.GetValue(tab)!;
            foreach (var field in fields)
            {
                var segments = (field!.GetType().GetProperty("Segments")!.GetValue(field)
                    as System.Collections.IEnumerable)?.Cast<object>()
                    ?? new[] { field.GetType().GetProperty("Series")?.GetValue(field)! };
                foreach (var series in segments)
                {
                    var points = series.GetType().GetProperty("Points")!.GetValue(series)!;
                    total += (int)points.GetType().GetProperty("Count")!.GetValue(points)!;
                }
            }
        }

        return total;
    }
}
