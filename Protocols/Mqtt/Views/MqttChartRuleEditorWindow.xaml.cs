using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MultiSerialTool.Models.Localization;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 图表解析规则编辑窗口：编辑一个图表页签的名称、主题、载荷格式及字段列表。
/// 字段支持直接解析（JSON 路径 / 文本正则）与十六进制偏移解析两种方式；取消不修改原对象。
/// </summary>
public partial class MqttChartRuleEditorWindow : Window
{
    private readonly ObservableCollection<FieldRow> _fields = new();
    private readonly ObservableCollection<ConditionRow> _conditions = new();
    private FieldRow? _editingRow;
    private bool _loading;

    public MqttChartRule ResultRule { get; private set; }

    public MqttChartRuleEditorWindow(MqttChartRule source, IEnumerable<string> topicNames)
    {
        InitializeComponent();

        var working = MqttRuleStore.Clone(source);
        ResultRule = source;

        var names = topicNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!names.Contains("*"))
            names.Add("*");
        TopicInput.ItemsSource = names;
        PayloadInput.ItemsSource = new[] { "auto", "json", "hex", "text" };
        DataTypeInput.ItemsSource = new[] { "u8", "i8", "u16", "i16", "u32", "i32", "u64", "i64", "float32", "float64" };

        ChartInput.Text = working.Chart;
        TopicInput.Text = working.Topic;
        SelectComboItem(PayloadInput, working.Payload, "auto");

        foreach (var field in working.Fields ?? new List<MqttChartFieldRule>())
            _fields.Add(new FieldRow(field));

        foreach (var condition in working.Filter ?? new List<MqttPayloadCondition>())
        {
            _conditions.Add(new ConditionRow
            {
                Type = condition.Type,
                Offset = condition.Offset.ToString(CultureInfo.InvariantCulture),
                Length = condition.Length.ToString(CultureInfo.InvariantCulture),
                Value = condition.Value,
                CompareOffset = condition.CompareOffset?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
            });
        }

        FieldsGrid.ItemsSource = _fields;
        FilterGrid.ItemsSource = _conditions;
        SelectRow(_fields.FirstOrDefault());
    }

    private void FieldsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        var row = FieldsGrid.SelectedItem as FieldRow;
        if (ReferenceEquals(row, _editingRow))
            return;

        CommitCurrent();
        _editingRow = row;
        LoadRow(row);
    }

    private void ModeInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
            UpdatePanels();
    }

    private void FormatInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
            UpdatePanels();
    }

    private void AddField_Click(object sender, RoutedEventArgs e)
    {
        CommitCurrent();
        var row = new FieldRow(new MqttChartFieldRule
        {
            Key = NextKey(),
            Label = string.Empty,
            Parse = new MqttFieldParseRule { Mode = "direct", Format = "json", Endian = "big" }
        });
        _fields.Add(row);
        SelectRow(row);
        FieldsGrid.ScrollIntoView(row);
    }

    private void DeleteField_Click(object sender, RoutedEventArgs e)
    {
        if (_editingRow is null)
            return;

        int index = _fields.IndexOf(_editingRow);
        _fields.Remove(_editingRow);
        SelectRow(_fields.Count == 0
            ? null
            : _fields[Math.Min(Math.Max(index, 0), _fields.Count - 1)]);
    }

    private void AddCondition_Click(object sender, RoutedEventArgs e)
    {
        var row = new ConditionRow
        {
            Type = "bytes",
            Offset = "0",
            Length = "1",
            Value = string.Empty,
            CompareOffset = string.Empty
        };
        _conditions.Add(row);
        FilterGrid.SelectedItem = row;
        FilterGrid.ScrollIntoView(row);
    }

    private void DeleteCondition_Click(object sender, RoutedEventArgs e)
    {
        if (FilterGrid.SelectedItem is ConditionRow row)
            _conditions.Remove(row);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        CommitCurrent();

        string chartName = ChartInput.Text.Trim();
        if (chartName.Length == 0)
        {
            ShowWarning(Loc.T("图表名称不能为空"));
            ChartInput.Focus();
            return;
        }

        if (_fields.Count == 0)
        {
            ShowWarning(Loc.T("请至少添加一个字段"));
            return;
        }

        var badRow = _fields.FirstOrDefault(r => r.Error.Length > 0);
        if (badRow is not null)
        {
            ShowWarning(Loc.T("字段“{0}”规则有误：{1}",
                string.IsNullOrWhiteSpace(badRow.Rule.Key) ? Loc.T("未命名") : badRow.Rule.Key,
                badRow.Error));
            SelectRow(badRow);
            return;
        }

        var duplicate = _fields
            .GroupBy(r => r.Rule.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            ShowWarning(Loc.T("字段标识重复：{0}", duplicate.Key));
            return;
        }

        if (!TryBuildConditions(out var conditions))
            return;

        ResultRule = new MqttChartRule
        {
            Chart = chartName,
            Topic = TopicInput.Text.Trim(),
            Payload = PayloadInput.SelectedItem as string ?? "auto",
            Fields = _fields.Select(r => MqttRuleStore.CloneField(r.Rule)).ToList(),
            Filter = conditions
        };
        DialogResult = true;
    }

    private bool TryBuildConditions(out List<MqttPayloadCondition> conditions)
    {
        conditions = new List<MqttPayloadCondition>();
        for (int i = 0; i < _conditions.Count; i++)
        {
            var row = _conditions[i];
            string type = (row.Type ?? "bytes").Trim().ToLowerInvariant();
            if (type is not ("bytes" or "sum8"))
            {
                ShowConditionError(row, Loc.T("第 {0} 条过滤条件类型无效：{1}（可选 bytes / sum8）",
                    i + 1, row.Type));
                return false;
            }

            if (!int.TryParse((row.Offset ?? string.Empty).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int offset) || offset < 0)
            {
                ShowConditionError(row, Loc.T("第 {0} 条过滤条件字节偏移无效", i + 1));
                return false;
            }

            if (!int.TryParse((row.Length ?? string.Empty).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int length) || length <= 0)
            {
                ShowConditionError(row, Loc.T("第 {0} 条过滤条件字节长度无效", i + 1));
                return false;
            }

            int? compareOffset = null;
            if (!string.IsNullOrWhiteSpace(row.CompareOffset))
            {
                if (!int.TryParse(row.CompareOffset.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int parsedCompare) || parsedCompare < 0)
                {
                    ShowConditionError(row, Loc.T("第 {0} 条过滤条件校验位置无效", i + 1));
                    return false;
                }
                compareOffset = parsedCompare;
            }

            string value = (row.Value ?? string.Empty).Trim();
            if (type == "bytes" && !IsValidBytePattern(value))
            {
                ShowConditionError(row, Loc.T("第 {0} 条过滤条件期望值格式无效（HEX 字节或 ??）", i + 1));
                return false;
            }

            conditions.Add(new MqttPayloadCondition
            {
                Type = type,
                Offset = offset,
                Length = length,
                Value = value,
                CompareOffset = compareOffset,
                CompareLength = 1
            });
        }
        return true;
    }

    private void ShowConditionError(ConditionRow row, string message)
    {
        FilterGrid.SelectedItem = row;
        ShowWarning(message);
    }

    private static bool IsValidBytePattern(string value)
    {
        string text = value.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (text.Length == 0)
            return false;

        if (text.Contains(' ') || text.Contains(',') || text.Contains('?'))
        {
            foreach (string part in text.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part is "?" or "??")
                    continue;
                if (part.Length is < 1 or > 2 || !part.All(Uri.IsHexDigit))
                    return false;
            }
            return true;
        }

        return text.Length % 2 == 0 && text.All(Uri.IsHexDigit);
    }

    private void ShowWarning(string message)
    {
        MessageBox.Show(this, message, Loc.T("图表解析规则"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SelectRow(FieldRow? row)
    {
        _loading = true;
        FieldsGrid.SelectedItem = row;
        _editingRow = row;
        LoadRow(row);
        _loading = false;
    }

    private void LoadRow(FieldRow? row)
    {
        _loading = true;
        DetailPanel.IsEnabled = row is not null;

        if (row is null)
        {
            KeyInput.Text = string.Empty;
            LabelInput.Text = string.Empty;
            ModeInput.SelectedIndex = 0;
            FormatInput.SelectedIndex = 0;
            PathInput.Text = string.Empty;
            PatternInput.Text = string.Empty;
            OffsetInput.Text = string.Empty;
            LengthInput.Text = string.Empty;
            DataTypeInput.Text = string.Empty;
            EndianInput.SelectedIndex = 0;
            BitMaskInput.Text = string.Empty;
            ScaleInput.Text = string.Empty;
            UnitInput.Text = string.Empty;
        }
        else
        {
            var rule = row.Rule;
            var parse = rule.Parse ??= new MqttFieldParseRule();
            KeyInput.Text = rule.Key ?? string.Empty;
            LabelInput.Text = rule.Label ?? string.Empty;
            ModeInput.SelectedIndex = string.Equals(parse.Mode, "hexOffset",
                StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            FormatInput.SelectedIndex = string.Equals(parse.Format, "text",
                StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            PathInput.Text = parse.Path ?? string.Empty;
            PatternInput.Text = parse.Pattern ?? string.Empty;
            OffsetInput.Text = parse.Offset?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            LengthInput.Text = parse.Length?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            DataTypeInput.Text = parse.DataType ?? string.Empty;
            EndianInput.SelectedIndex = string.Equals(parse.Endian, "little",
                StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            BitMaskInput.Text = parse.BitMask ?? string.Empty;
            ScaleInput.Text = parse.Scale?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            UnitInput.Text = parse.Unit ?? string.Empty;
        }

        _loading = false;
        UpdatePanels();
    }

    private void UpdatePanels()
    {
        bool hex = ModeInput.SelectedIndex == 1;
        DirectPanel.Visibility = hex ? Visibility.Collapsed : Visibility.Visible;
        HexPanel.Visibility = hex ? Visibility.Visible : Visibility.Collapsed;

        bool text = FormatInput.SelectedIndex == 1;
        PathRow.Visibility = text ? Visibility.Collapsed : Visibility.Visible;
        PatternRow.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CommitCurrent()
    {
        if (_loading || _editingRow is null)
            return;

        var rule = _editingRow.Rule;
        var parse = rule.Parse ??= new MqttFieldParseRule();
        var errors = new List<string>();

        rule.Key = KeyInput.Text.Trim();
        rule.Label = LabelInput.Text.Trim();
        if (rule.Key.Length == 0)
            errors.Add(Loc.T("标识不能为空"));

        bool hex = ModeInput.SelectedIndex == 1;
        bool textFormat = FormatInput.SelectedIndex == 1;
        if (hex)
        {
            parse.Mode = "hexOffset";
            parse.Format = "json";
            parse.Path = null;
            parse.Pattern = null;
            parse.Offset = ParseRequiredInt(OffsetInput.Text, Loc.T("字节偏移"), errors);
            parse.Length = ParseRequiredInt(LengthInput.Text, Loc.T("字节长度"), errors);
            if (parse.Offset is < 0)
                errors.Add(Loc.T("字节偏移不能小于 0"));
            if (parse.Length is <= 0)
                errors.Add(Loc.T("字节长度必须大于 0"));
            parse.DataType = NullIfWhiteSpace(DataTypeInput.Text);
            parse.Endian = EndianInput.SelectedIndex == 1 ? "little" : "big";
            parse.BitMask = NullIfWhiteSpace(BitMaskInput.Text);
            if (parse.BitMask is not null && !IsValidHexMask(parse.BitMask))
                errors.Add(Loc.T("位掩码格式无效"));
        }
        else
        {
            parse.Mode = "direct";
            parse.Format = textFormat ? "text" : "json";
            parse.Path = textFormat ? null : NullIfWhiteSpace(PathInput.Text);
            parse.Pattern = textFormat ? NullIfWhiteSpace(PatternInput.Text) : null;
            parse.Offset = null;
            parse.Length = null;
            parse.DataType = null;
            parse.Endian = "big";
            parse.BitMask = null;
            if (textFormat && parse.Pattern is null)
                errors.Add(Loc.T("文本正则不能为空"));
        }

        parse.Scale = ParseOptionalDouble(ScaleInput.Text, Loc.T("缩放系数"), errors);
        parse.Unit = NullIfWhiteSpace(UnitInput.Text);

        _editingRow.Error = string.Join("；", errors);
        _editingRow.Refresh();
    }

    private static int? ParseRequiredInt(string text, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            errors.Add(Loc.T("{0}不能为空", label));
            return null;
        }

        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            return value;

        errors.Add(Loc.T("{0}必须是整数", label));
        return null;
    }

    private static double? ParseOptionalDouble(string text, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            return value;

        errors.Add(Loc.T("{0}格式无效", label));
        return null;
    }

    private static bool IsValidHexMask(string text)
    {
        try
        {
            Convert.ToInt64(text.Trim(), 16);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string? NullIfWhiteSpace(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static void SelectComboItem(System.Windows.Controls.ComboBox box, string? value, string fallback)
    {
        string target = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        foreach (var item in box.Items)
        {
            if (item is string text && string.Equals(text, target, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedItem = fallback;
    }

    private string NextKey()
    {
        int index = _fields.Count + 1;
        while (_fields.Any(f => string.Equals(f.Rule.Key, $"field{index}",
                   StringComparison.OrdinalIgnoreCase)))
            index++;
        return $"field{index}";
    }

    private sealed class ConditionRow
    {
        public string Type { get; set; } = "bytes";
        public string Offset { get; set; } = "0";
        public string Length { get; set; } = "1";
        public string Value { get; set; } = string.Empty;
        public string CompareOffset { get; set; } = string.Empty;
    }

    private sealed class FieldRow : INotifyPropertyChanged
    {
        public FieldRow(MqttChartFieldRule rule)
        {
            Rule = rule;
        }

        public MqttChartFieldRule Rule { get; }

        public string Error { get; set; } = string.Empty;

        public string Key => Rule.Key ?? string.Empty;

        public string Label => Rule.Label ?? string.Empty;

        public string ModeText => string.Equals(Rule.Parse?.Mode, "hexOffset",
            StringComparison.OrdinalIgnoreCase)
            ? Loc.T("十六进制偏移解析") : Loc.T("直接解析");

        public string Summary
        {
            get
            {
                if (Error.Length > 0)
                    return Loc.T("格式错误：{0}", Error);

                var parse = Rule.Parse;
                if (parse is null)
                    return string.Empty;

                if (string.Equals(parse.Mode, "hexOffset", StringComparison.OrdinalIgnoreCase))
                {
                    var sb = new StringBuilder();
                    sb.Append($"offset={parse.Offset}, len={parse.Length}");
                    if (!string.IsNullOrWhiteSpace(parse.DataType))
                        sb.Append(' ').Append(parse.DataType);
                    if (string.Equals(parse.Endian, "little", StringComparison.OrdinalIgnoreCase))
                        sb.Append(" little");
                    if (!string.IsNullOrWhiteSpace(parse.BitMask))
                        sb.Append(" &").Append(parse.BitMask);
                    if (parse.Scale is double scale)
                        sb.Append(" x").Append(scale.ToString(CultureInfo.InvariantCulture));
                    if (!string.IsNullOrWhiteSpace(parse.Unit))
                        sb.Append(' ').Append(parse.Unit);
                    return sb.ToString();
                }

                if (string.Equals(parse.Format, "text", StringComparison.OrdinalIgnoreCase))
                    return $"regex: {parse.Pattern}";

                string path = string.IsNullOrWhiteSpace(parse.Path) ? Rule.Key : parse.Path;
                return $"json: {path}";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Refresh()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
