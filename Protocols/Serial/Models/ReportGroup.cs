using System.Text;

namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 一次上报的归组结果：把近乎同时到达、同属一条上报的若干 RX 单元（多行 ASCII
/// 或单个二进制帧）聚合在一起，供规则解析与图表按“一条记录”处理。
/// </summary>
public sealed class ReportGroup
{
    // 追加时只写 StringBuilder，聚合字符串首次访问时才生成，避免逐行追加时反复整串拼接
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _hex = new();
    private string? _combinedText;
    private string? _combinedHex;

    /// <summary>组起始时间（取首个单元时间）</summary>
    public DateTime Time { get; init; }

    /// <summary>组内单元，按到达顺序</summary>
    public List<SerialRawChunk> Units { get; } = new();

    /// <summary>合并文本（行以 LF 拼接），供 regex 解析与图表匹配</summary>
    public string CombinedText => _combinedText ??= _text.ToString();

    /// <summary>合并 HEX（单元间空格分隔），供应答/断言匹配</summary>
    public string CombinedHex => _combinedHex ??= _hex.ToString();

    /// <summary>主帧字节：二进制帧取该帧；纯文本组取首行字节，供 offset 解析</summary>
    public byte[] PrimaryBytes { get; private set; } = Array.Empty<byte>();

    /// <summary>是否为独立二进制帧组（不与后续 ASCII 行合并）</summary>
    public bool IsBinary { get; private set; }

    /// <summary>组内原始字节总数，用于归组器限制单组体积</summary>
    public int TotalBytes { get; private set; }

    /// <summary>追加一个单元并更新聚合视图</summary>
    public void Add(SerialRawChunk unit)
    {
        if (Units.Count == 0)
        {
            _text.Append(unit.Text);
            _hex.Append(unit.Hex);
        }
        else
        {
            _text.Append('\n').Append(unit.Text);
            _hex.Append(' ').Append(unit.Hex);
        }

        Units.Add(unit);
        _combinedText = null;
        _combinedHex = null;
        TotalBytes += unit.Bytes.Length;

        if (PrimaryBytes.Length == 0)
            PrimaryBytes = unit.Bytes;

        if (unit.Kind == RxUnitKind.Binary)
            IsBinary = true;
    }
}
