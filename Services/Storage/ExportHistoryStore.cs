using System.IO;

namespace MultiSerialTool.Services.Storage;

/// <summary>一条实时导出记录：同一次打开到关闭的同一个文件算一条</summary>
public sealed class ExportRecord
{
    /// <summary>设备稳定 Key</summary>
    public string DeviceKey { get; set; } = string.Empty;

    /// <summary>设备显示名，便于历史列表阅读</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>导出的完整文件路径</summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>首次写入时间</summary>
    public DateTime StartTime { get; set; }

    /// <summary>关闭时间；null 表示仍在记录中</summary>
    public DateTime? EndTime { get; set; }

    /// <summary>本次写入的数据行数（不含 CSV 表头）</summary>
    public long Lines { get; set; }

    /// <summary>本次写入的字节数</summary>
    public long Bytes { get; set; }
}

/// <summary>
/// 实时导出历史：内存缓存 + JSON 持久化，最多保留最近 500 条。
/// 写入发生在串口后台线程，所有访问加锁；读取返回快照供界面绑定。
/// </summary>
public static class ExportHistoryStore
{
    /// <summary>保留的历史条数上限，超出丢弃最旧的记录</summary>
    private const int MaxRecords = 500;

    /// <summary>挂起的变更合并落盘的最小间隔，避免每次开关文件都整份重写历史 JSON</summary>
    private const int SaveDebounceMs = 500;

    private static readonly object Sync = new();

    private static List<ExportRecord>? _records;
    private static bool _dirty;
    private static long _lastSaveTick;

    /// <summary>开始一次导出记录（打开文件后首次写入时调用）</summary>
    public static ExportRecord Begin(string deviceKey, string deviceName, string filePath)
    {
        var record = new ExportRecord
        {
            DeviceKey = deviceKey,
            DeviceName = deviceName,
            FilePath = filePath,
            StartTime = DateTime.Now
        };

        lock (Sync)
        {
            var records = Records();
            records.Insert(0, record);
            if (records.Count > MaxRecords)
                records.RemoveRange(MaxRecords, records.Count - MaxRecords);
            _dirty = true;
        }

        return record;
    }

    /// <summary>结束一次导出记录，补齐关闭时间、行数与字节数</summary>
    public static void Complete(ExportRecord record, long lines, long bytes)
    {
        lock (Sync)
        {
            record.EndTime = DateTime.Now;
            record.Lines = lines;
            record.Bytes = bytes;
            _dirty = true;
        }
    }

    /// <summary>
    /// 把挂起的导出历史变更落盘：默认按 SaveDebounceMs 节流，force 立即写。
    /// 由实时写入线程周期调用，关闭全部文件时传 force 统一结算。
    /// </summary>
    public static void FlushPending(bool force = false)
    {
        lock (Sync)
        {
            if (!_dirty)
                return;

            long now = Environment.TickCount64;
            if (!force && now - _lastSaveTick < SaveDebounceMs)
                return;

            SaveNowLocked(Records());
        }
    }

    /// <summary>历史快照（最新在前），供列表展示；返回副本避免界面读到写入中的字段</summary>
    public static IReadOnlyList<ExportRecord> Snapshot()
    {
        lock (Sync)
            return Records().Select(r => new ExportRecord
            {
                DeviceKey = r.DeviceKey,
                DeviceName = r.DeviceName,
                FilePath = r.FilePath,
                StartTime = r.StartTime,
                EndTime = r.EndTime,
                Lines = r.Lines,
                Bytes = r.Bytes
            }).ToArray();
    }

    /// <summary>
    /// 启动时清理：移除上次异常退出残留的“记录中”记录（EndTime 为空），
    /// 并删除历史中引用到但为 0 字节的空文件，避免条目与空文件日积月累。
    /// 正常退出时所有记录都会由 CloseAll 结算，因此启动阶段剩余的“记录中”必为残留。
    /// </summary>
    public static (int RemovedRecords, int DeletedFiles) CleanupStale()
    {
        lock (Sync)
        {
            var records = Records();
            var paths = records.Select(r => r.FilePath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            int removed = records.RemoveAll(r => r.EndTime is null);

            int deleted = 0;
            foreach (var path in paths)
            {
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length == 0)
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception ex)
                {
                    LogService.Current.Error("Export", $"清理空导出文件失败 {path}：{ex.Message}");
                }
            }

            if (removed > 0)
                SaveNowLocked(records);

            return (removed, deleted);
        }
    }

    /// <summary>
    /// 删除历史记录，返回删除条数。界面拿到的是快照副本，
    /// 因此按设备、文件与开始时间三个字段匹配原始记录。
    /// </summary>
    public static int Remove(IEnumerable<ExportRecord> records)
    {
        var targets = records.Select(r => (r.DeviceKey, r.FilePath, r.StartTime)).ToHashSet();

        lock (Sync)
        {
            var list = Records();
            var removed = list.RemoveAll(r => targets.Contains((r.DeviceKey, r.FilePath, r.StartTime)));
            if (removed > 0)
                SaveNowLocked(list);
            return removed;
        }
    }

    private static List<ExportRecord> Records() =>
        _records ??= JsonFile.Load(AppPaths.ExportHistoryFile, () => new List<ExportRecord>());

    private static void SaveNowLocked(List<ExportRecord> records)
    {
        _dirty = false;
        _lastSaveTick = Environment.TickCount64;
        Save(records);
    }

    private static void Save(List<ExportRecord> records) =>
        JsonFile.Save(AppPaths.ExportHistoryFile, records);
}
