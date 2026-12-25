using System.Collections.Concurrent;
using System.IO;
using System.Text;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services.Storage;

namespace MultiSerialTool.Services;

/// <summary>
/// 串口数据实时落盘记录器（单例）。每台设备维护独立的追加流，
/// 支持 CSV / TXT / HEX / JSON Lines 四种结构。
/// 写入调用只入队后立即返回，由单独后台线程合并写入并约每 150ms 刷新一次到系统缓存，
/// 避免磁盘 IO 阻塞 UI 线程与串口接收；规则变更与关闭请求同样按队列顺序处理。
/// 应用运行期间同一设备始终追加同一个文件，不按自然日切分。
/// </summary>
public sealed class RealtimeFileRecorder
{
    /// <summary>单例</summary>
    public static RealtimeFileRecorder Current { get; } = new();

    /// <summary>每设备写入状态（按设备 Key 索引，仅后台写入线程访问）</summary>
    private readonly ConcurrentDictionary<string, WriterState> _states = new();

    private readonly BlockingCollection<Command> _queue = new(new ConcurrentQueue<Command>());
    private readonly Thread _worker;

    /// <summary>批量刷新到系统的最大间隔：越大吞吐越高，进程崩溃时最多丢失该窗口内的数据</summary>
    private const int FlushIntervalMs = 150;

    /// <summary>队列积压告警阈值与最小告警间隔</summary>
    private const int QueueWarnThreshold = 10_000;
    private const int QueueWarnIntervalMs = 10_000;

    private long _lastQueueWarnTick;

    private RealtimeFileRecorder()
    {
        FileRuleStore.RuleChanged += OnRuleChanged;
        _worker = new Thread(ProcessLoop)
        {
            IsBackground = true,
            Name = "RealtimeFileRecorder",
            Priority = ThreadPriority.BelowNormal
        };
        _worker.Start();
    }

    /// <summary>
    /// 记录一条收发消息。只入队不等待落盘；未启用实时写入时由后台线程直接跳过。
    /// 设备名与 Key 在调用线程取快照，避免后台执行时设备对象已被修改。
    /// </summary>
    public void Write(SerialDeviceInfo device, bool isTx, DateTime time,
                      string hex, string text)
    {
        if (device is null)
            return;

        string key = DeviceKeyProvider.GetKey(device);
        Write(key, device.Name, key, string.Empty, isTx, time, hex, text);
    }

    /// <summary>
    /// 按显式设备标识记录一条收发消息（串口之外的协议如 MQTT 使用）。
    /// key 为文件规则存储键；deviceToken 展开文件名 {device} 占位符。
    /// </summary>
    public void Write(string key, string portName, string deviceToken, string model,
                      bool isTx, DateTime time, string hex, string text)
    {
        if (string.IsNullOrEmpty(key))
            return;

        Enqueue(new WriteCommand(key, portName ?? string.Empty, deviceToken ?? string.Empty,
            model ?? string.Empty, isTx, time, hex ?? string.Empty, text ?? string.Empty));
    }

    private void Enqueue(Command command)
    {
        try
        {
            _queue.Add(command);
        }
        catch (InvalidOperationException)
        {
            // 队列已结束（退出阶段），丢弃后续写入
        }
    }

    private void ProcessLoop()
    {
        long lastFlush = Environment.TickCount64;
        while (true)
        {
            try
            {
                if (_queue.TryTake(out var command, FlushIntervalMs))
                {
                    while (true)
                    {
                        HandleCommand(command);
                        MaybeFlush(ref lastFlush);

                        if (!_queue.TryTake(out command))
                            break;
                    }
                }
                else
                {
                    MaybeFlush(ref lastFlush);
                }
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Export", $"实时写入线程异常：{ex.Message}");
            }
        }
    }

    private void HandleCommand(Command command)
    {
        switch (command)
        {
            case WriteCommand w:
                HandleWrite(w);
                break;

            case RuleChangedCommand r:
                HandleRuleChanged(r.Key);
                break;

            case CloseAllCommand c:
                try
                {
                    CloseAllStates();
                }
                finally
                {
                    c.Done.Set();
                }
                break;
        }
    }

    /// <summary>到期后把有写入的流统一刷新到系统缓存，并结算导出历史与积压告警</summary>
    private void MaybeFlush(ref long lastFlush)
    {
        long now = Environment.TickCount64;
        if (now - lastFlush < FlushIntervalMs)
            return;

        lastFlush = now;
        FlushDirtyStates();
        ExportHistoryStore.FlushPending();
        WarnIfBacklogged(now);
    }

    private void FlushDirtyStates()
    {
        foreach (var state in _states.Values)
        {
            if (!state.Dirty)
                continue;

            try
            {
                state.FlushIfDirty();
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Export", $"实时导出刷新失败：{ex.Message}");
                state.Close();
            }
        }
    }

    private void WarnIfBacklogged(long now)
    {
        int pending = _queue.Count;
        if (pending < QueueWarnThreshold || now - _lastQueueWarnTick < QueueWarnIntervalMs)
            return;

        _lastQueueWarnTick = now;
        LogService.Current.Warn("Export", $"实时导出队列积压 {pending} 条，写入速度可能跟不上消息产生速度");
    }

    /// <summary>按设备规则惰性打开/切换文件并追加一行（仅后台写入线程调用）</summary>
    private void HandleWrite(WriteCommand cmd)
    {
        var state = _states.GetOrAdd(cmd.Key, _ => new WriterState());
        try
        {
            var rule = state.Rule ??= FileRuleStore.Load(cmd.Key);
            if (!rule.RealtimeEnabled)
            {
                state.Close();
                return;
            }

            string effectiveHex = !string.IsNullOrEmpty(cmd.Hex)
                ? cmd.Hex
                : BitConverter.ToString(Encoding.UTF8.GetBytes(cmd.Text))
                              .Replace('-', ' ');
            string effectiveText = cmd.Text;

            // 打开后路径固定；仅当设备标识变化时才重新展开模板，避免每条消息重复清洗文件名
            string path;
            if (state.MatchesPathSource(cmd.PortName, cmd.DeviceToken, cmd.Model))
            {
                path = state.Path!;
            }
            else
            {
                path = BuildPath(rule, cmd.PortName, cmd.DeviceToken, cmd.Model, state.StampFor(cmd.Time));
                if (state.Writer is null || !string.Equals(state.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    state.Close();
                    Open(path, rule.Format, state);
                }
                state.SetPathSource(cmd.PortName, cmd.DeviceToken, cmd.Model);
            }

            string dir = cmd.IsTx ? "TX" : "RX";

            // 打开后的第一条数据才计入历史，避免开关切换留下空记录
            if (state.Record is null)
            {
                state.StartOffset = state.Writer!.BaseStream.Length;
                state.Record = ExportHistoryStore.Begin(cmd.Key, cmd.PortName, path);
            }

            AppendLine(state, rule.Format, cmd.Time, dir, effectiveHex, effectiveText);
            state.LineCount++;
        }
        catch (Exception ex)
        {
            LogService.Current.Error("Export", $"实时写入失败 {cmd.Key}：{ex.Message}");
            state.Close();
        }
    }

    /// <summary>规则变更：清缓存并关闭旧流，下次写入按新规则重开（仅后台写入线程调用）</summary>
    private void HandleRuleChanged(string key)
    {
        if (!_states.TryGetValue(key, out var state))
            return;

        state.Rule = null;
        state.Close();
    }

    /// <summary>规则变更事件（任意线程）：入队，保证与写入顺序一致</summary>
    private void OnRuleChanged(string key) => Enqueue(new RuleChangedCommand(key));

    /// <summary>打开追加流，CSV 写入表头与 BOM</summary>
    private static void Open(string path, string format, WriterState state)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        bool exists = File.Exists(path);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024);
        bool newFile = !exists || stream.Length == 0;

        // UTF-8 BOM 仅在新建空文件时写入，保证 Excel 识别中文
        if (format == FileExportFormats.Csv && newFile)
            stream.Write(Encoding.UTF8.Preamble);

        // 关闭逐行自动刷新，由后台线程按 FlushIntervalMs 批量刷新，显著减少系统调用
        state.Writer = new StreamWriter(stream, new UTF8Encoding(false), 8 * 1024) { AutoFlush = false };
        state.Path = path;
        state.Dirty = true;

        if (format == FileExportFormats.Csv && newFile)
            state.Writer.WriteLine("时间,方向,HEX,ASCII");
    }

    /// <summary>按格式追加一行</summary>
    private static void AppendLine(WriterState state, string format,
                                    DateTime time, string dir, string hex, string text)
    {
        var w = state.Writer ?? throw new InvalidOperationException("写入流未打开");
        string stamp = time.ToString("yyyy-MM-dd HH:mm:ss.fff");

        switch (format)
        {
            case FileExportFormats.Csv:
                w.WriteLine(string.Join(",",
                    CsvEscape(stamp), CsvEscape(dir), CsvEscape(hex), CsvEscape(text)));
                break;

            case FileExportFormats.Txt:
                w.WriteLine($"[{stamp}] {dir} {text}");
                break;

            case FileExportFormats.Hex:
                w.WriteLine(hex);
                break;

            case FileExportFormats.Json:
                w.Write("{\"time\":\"");
                w.Write(stamp);
                w.Write("\",\"dir\":\"");
                w.Write(dir);
                w.Write("\",\"hex\":\"");
                w.Write(EscapeJson(hex));
                w.Write("\",\"ascii\":\"");
                w.Write(EscapeJson(text));
                w.WriteLine("\"}");
                break;
        }

        state.Dirty = true;
    }

    /// <summary>JSON 字符串转义：无特殊字符时零分配返回原串</summary>
    private static string EscapeJson(string value)
    {
        bool needsEscape = false;
        foreach (char c in value)
        {
            if (c is '"' or '\\' || c < 0x20)
            {
                needsEscape = true;
                break;
            }
        }

        if (!needsEscape)
            return value;

        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>计算完整文件路径（应用占位符并清洗文件名）</summary>
    private static string BuildPath(FileExportRule rule, string portName,
                                    string deviceToken, string model, DateTime stamp)
    {
        string template = string.IsNullOrWhiteSpace(rule.FileName)
            ? "{port}_{date}"
            : rule.FileName.Trim();

        string name = template
            .Replace("{port}", portName)
            .Replace("{device}", deviceToken)
            .Replace("{model}", model)
            .Replace("{datetime}", stamp.ToString("yyyyMMdd_HHmmss"))
            .Replace("{date}", stamp.ToString("yyyyMMdd"))
            .Replace("{time}", stamp.ToString("HHmmss"));

        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        string directory = string.IsNullOrWhiteSpace(rule.Directory)
            ? AppPaths.DefaultExportDirectory
            : rule.Directory;

        return Path.Combine(directory, name + FileExportFormats.GetExtension(rule.Format));
    }

    /// <summary>CSV 字段转义：含逗号/引号/换行时用双引号包裹，内部引号双写</summary>
    private static string CsvEscape(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    /// <summary>
    /// 冲刷并关闭全部流：先让后台线程处理完队列中已有写入，再关闭句柄并结算导出历史。
    /// 应用退出与致命异常终止前必须调用。
    /// </summary>
    public void CloseAll()
    {
        if (!_worker.IsAlive)
        {
            CloseAllStates();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        Enqueue(new CloseAllCommand(done));
        if (!done.Wait(TimeSpan.FromSeconds(10)))
            LogService.Current.Warn("Export", $"关闭实时导出文件超时，队列中还有 {_queue.Count} 条待处理");
    }

    private void CloseAllStates()
    {
        foreach (var state in _states.Values)
        {
            try
            {
                state.Close();
            }
            catch (Exception ex)
            {
                LogService.Current.Error("Export", $"关闭实时导出文件失败：{ex.Message}");
            }
        }

        // 全部流关闭后统一落盘一次导出历史，避免每关闭一个文件都整份重写历史文件
        ExportHistoryStore.FlushPending(force: true);
    }

    /// <summary>写入队列命令</summary>
    private abstract record Command;

    private sealed record WriteCommand(
        string Key, string PortName, string DeviceToken, string Model,
        bool IsTx, DateTime Time, string Hex, string Text) : Command;

    private sealed record RuleChangedCommand(string Key) : Command;

    private sealed record CloseAllCommand(ManualResetEventSlim Done) : Command;

    /// <summary>单设备写入状态，仅后台写入线程访问</summary>
    private sealed class WriterState
    {
        /// <summary>当前追加写入器；null 表示未打开</summary>
        public StreamWriter? Writer { get; set; }

        /// <summary>当前写入的完整路径</summary>
        public string? Path { get; set; }

        /// <summary>缓存的规则；null 表示需重新加载</summary>
        public FileExportRule? Rule { get; set; }

        /// <summary>当前文件的导出历史记录；null 表示尚未写入数据</summary>
        public ExportRecord? Record { get; set; }

        /// <summary>文件打开时的长度，用于算出本次写入的字节数</summary>
        public long StartOffset { get; set; }

        /// <summary>本次写入的数据行数</summary>
        public long LineCount { get; set; }

        /// <summary>缓冲区有尚未刷新到系统的数据</summary>
        public bool Dirty { get; set; }

        /// <summary>本次记录的起始时间，用于展开文件名占位符；应用运行期间固定不变</summary>
        private DateTime? _stamp;

        private string? _sourcePortName;
        private string? _sourceDeviceToken;
        private string? _sourceModel;

        /// <summary>取文件名时间戳：固定为首次写入的时刻，跨夜也不切分文件</summary>
        public DateTime StampFor(DateTime time)
        {
            _stamp ??= time;
            return _stamp.Value;
        }

        public bool MatchesPathSource(string portName, string deviceToken, string model)
            => Writer is not null
               && string.Equals(_sourcePortName, portName, StringComparison.Ordinal)
               && string.Equals(_sourceDeviceToken, deviceToken, StringComparison.Ordinal)
               && string.Equals(_sourceModel, model, StringComparison.Ordinal);

        public void SetPathSource(string portName, string deviceToken, string model)
        {
            _sourcePortName = portName;
            _sourceDeviceToken = deviceToken;
            _sourceModel = model;
        }

        public void FlushIfDirty()
        {
            if (!Dirty || Writer is null)
                return;

            Writer.Flush();
            Dirty = false;
        }

        /// <summary>关闭流、结算导出历史并重置路径</summary>
        public void Close()
        {
            var writer = Writer;
            if (writer is not null)
            {
                long bytes = 0;
                try
                {
                    bytes = writer.BaseStream.Length - StartOffset;
                }
                catch (Exception)
                {
                    // 流已失效时按 0 计，不影响关闭流程
                }

                try
                {
                    writer.Dispose();
                }
                catch (Exception ex)
                {
                    LogService.Current.Error("Export", $"关闭实时导出文件失败：{ex.Message}");
                }

                if (Record is not null)
                    ExportHistoryStore.Complete(Record, LineCount, bytes);
            }

            Writer = null;
            Path = null;
            Record = null;
            StartOffset = 0;
            LineCount = 0;
            Dirty = false;
            _sourcePortName = null;
            _sourceDeviceToken = null;
            _sourceModel = null;
        }
    }
}
