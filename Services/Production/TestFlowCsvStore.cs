using System.IO;
using System.Text;

namespace MultiSerialTool.Services.Production;

/// <summary>
/// 通用测试流程 CSV 存取：按规则列定义写表，按去重键列更新已有行并移到最新位置。
/// 所有单元格统一走 <see cref="CsvCell"/>（含超 8 位数字的 Excel 文本处理），UTF-8 BOM 落盘。
/// </summary>
public static class TestFlowCsvStore
{
    /// <summary>
    /// 插入或更新一行：
    /// 1) 文件不存在/空时按 ruleHeaders 建表头；
    /// 2) 文件已存在时沿用磁盘表头，规则新增列追加到末尾，旧数据不丢；
    /// 3) dedupBy 列的值为非空且已存在相同组合时，更新原行并移动到末尾（保留最新记录）；
    /// 4) 原子写盘（先写 .tmp 再替换）。
    /// </summary>
    public static string Upsert(string path, IReadOnlyList<string> ruleHeaders,
        IReadOnlyDictionary<string, string> row, IReadOnlyList<string>? dedupBy)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var headers = new List<string>();
        var rows = new List<Dictionary<string, string>>();

        if (File.Exists(path) && new FileInfo(path).Length > 0)
            Read(path, out headers, out rows);

        if (headers.Count == 0)
        {
            foreach (var header in ruleHeaders)
                if (!string.IsNullOrWhiteSpace(header))
                    headers.Add(header);
        }
        else
        {
            foreach (var header in ruleHeaders)
            {
                if (!string.IsNullOrWhiteSpace(header)
                    && !headers.Contains(header, StringComparer.Ordinal))
                    headers.Add(header);
            }
        }

        var newRow = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in headers)
            newRow[header] = row.TryGetValue(header, out var value) ? value ?? string.Empty : string.Empty;

        if (dedupBy is { Count: > 0 })
        {
            string key = BuildKey(newRow, dedupBy);
            if (!string.IsNullOrEmpty(key))
            {
                int existingIndex = rows.FindIndex(r => BuildKey(r, dedupBy) == key);
                if (existingIndex >= 0)
                    rows.RemoveAt(existingIndex);
            }
        }

        rows.Add(newRow);
        Write(path, headers, rows);
        return path;
    }

    /// <summary>读取 CSV 为表头 + 行字典列表（支持引号内逗号/换行；还原长数字文本）</summary>
    public static void Read(string path, out List<string> headers, out List<Dictionary<string, string>> rows)
    {
        headers = new List<string>();
        rows = new List<Dictionary<string, string>>();

        if (!File.Exists(path))
            return;

        string content = File.ReadAllText(path, Encoding.UTF8);
        var parsed = ParseCsv(content);
        if (parsed.Count == 0)
            return;

        headers = parsed[0].Select(CsvCell.NormalizeTextCell).ToList();
        for (int r = 1; r < parsed.Count; r++)
        {
            var cells = parsed[r];
            if (cells.All(string.IsNullOrEmpty))
                continue;

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int c = 0; c < headers.Count; c++)
                dict[headers[c]] = c < cells.Count ? CsvCell.NormalizeTextCell(cells[c]) : string.Empty;
            rows.Add(dict);
        }
    }

    private static string BuildKey(IReadOnlyDictionary<string, string> row, IReadOnlyList<string> columns)
    {
        var parts = new List<string>();
        foreach (var column in columns)
        {
            string value = row.TryGetValue(column, out var v) ? CsvCell.NormalizeTextCell(v) : string.Empty;
            parts.Add(value.Trim());
        }
        return string.Join("\u001F", parts).Trim('\u001F');
    }

    private static void Write(string path, IReadOnlyList<string> headers,
        IReadOnlyList<Dictionary<string, string>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendJoin(',', headers.Select(CsvCell.Escape)).Append("\r\n");
        foreach (var row in rows)
        {
            sb.AppendJoin(',', headers.Select(h =>
                CsvCell.Escape(row.TryGetValue(h, out var value) ? value : string.Empty)))
                .Append("\r\n");
        }

        string tempPath = path + ".tmp";
        File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>RFC 4180 风格解析：支持引号包裹、引号双写与字段内换行</summary>
    private static List<List<string>> ParseCsv(string content)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    if (i + 1 < content.Length && content[i + 1] == '\n')
                        i++;
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = new List<string>();
                    break;
                case '\n':
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = new List<string>();
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }
}
