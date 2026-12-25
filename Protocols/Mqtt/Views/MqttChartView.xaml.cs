using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DevExpress.Xpf.Charts;
using DevExpress.Xpf.Core;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Services;
using MultiSerialTool.Shared;

namespace MultiSerialTool.Protocols.Mqtt
{
    /// <summary>
    /// ChartView.xaml 的交互逻辑。
    /// 粘贴文本（-----chartN n="名称" ...）只用于定义“图表规则”：每个 {..} 占位符定义一个数据系列，
    /// 数据点不在粘贴文本里，而来自图表数据源设备（ChartLogGroups）实时接收到的归组，按占位符规则实时匹配绘制。
    /// 图例名：{自定义名:格式} 用自定义名，否则取占位符前的字段名。
    /// </summary>
    public partial class MqttChartView : System.Windows.Controls.UserControl
    {
        // 分段标记：-----chart1 或 -----chart1 n="光伏板信息"
        internal static readonly Regex SegmentRegex =
            new Regex(@"^\s*-{2,}\s*chart\s*(\d+)\s*(?:n\s*=\s*""([^""]*)"")?\s*$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 值占位符：{%.2f}、{%d} 或 {自定义名:%.2f}
        internal static readonly Regex PlaceholderRegex =
            new Regex(@"\{([^{}]*)\}", RegexOptions.Compiled);

        // 自动识别：日志行里的 “字段 = 数值” / “字段: 数值” 对（字段名限字母、数字、下划线与空格，
        // 与 BuildFieldRegex 的字段名口径一致，不会把时间戳里的数字吞进字段名）
        internal static readonly Regex AutoPairRegex =
            new Regex(@"(?<![A-Za-z0-9_.])(?<name>[A-Za-z][A-Za-z0-9_ ]*?)\s*[:=]\s*-?\d+(?:\.\d+)?",
                RegexOptions.Compiled);

        private static readonly System.Windows.Media.Color[] SeriesPalette =
        {
            System.Windows.Media.Color.FromRgb(0xE5, 0x39, 0x35), System.Windows.Media.Color.FromRgb(0x1E, 0x88, 0xE5),
            System.Windows.Media.Color.FromRgb(0x43, 0xA0, 0x47), System.Windows.Media.Color.FromRgb(0xFB, 0x8C, 0x00),
            System.Windows.Media.Color.FromRgb(0x8E, 0x24, 0xAA), System.Windows.Media.Color.FromRgb(0x00, 0xAC, 0xC1),
            System.Windows.Media.Color.FromRgb(0x39, 0x49, 0xAB), System.Windows.Media.Color.FromRgb(0xF5, 0x00, 0x57)
        };

        // 单条曲线最多保留的原始点数与图表记录行上限；超出后批量丢弃最旧数据
        private const int MaxRawPointsPerSeries = 10000;
        private const int MaxRecordRows = 10000;
        private const int ChartTrimBatch = 1000;

        private const int MaxPendingGroups = 10000;
        private readonly Queue<ReportGroup> _pendingGroups = new();
        private readonly DispatcherTimer _groupPumpTimer;
        private readonly List<TabRuntime> _tabs = new();
        private readonly HashSet<string> _hiddenTabNames = new(StringComparer.Ordinal);
        private DataTable _recordTable = new();

        // 每个端口的独立图表状态：规则文本、隐藏页签、是否已完成规则构建
        private readonly Dictionary<string, PortChartState> _portStates =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly string _defaultRuleText;

        private MqttWorkspaceViewModel? _vm;
        private INotifyCollectionChanged? _subscribedGroups;
        private MqttChartDevice? _chartDevice;
        private bool _autoLoaded;
        private bool _loaded;

        public MqttChartView()
        {
            InitializeComponent();
            _defaultRuleText = PasteBox.Text;
            DataContextChanged += OnDataContextChanged;
            Loaded += OnLoaded;

            // 实时归组按固定节奏批量处理，避免每条消息都立即重绘/刷新表格拖住 UI
            _groupPumpTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(80)
            };
            _groupPumpTimer.Tick += OnGroupPumpTick;
        }

        // 首次加载：按当前图表端口的独立规则自动重建图表（只执行一次，避免切 tab 时重复重建）
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_autoLoaded)
            {
                return;
            }
            _autoLoaded = true;

            try
            {
                BindViewModel(DataContext as MqttWorkspaceViewModel);
                _loaded = true;

                var device = _vm?.ChartSelectedDevice;
                if (!ReferenceEquals(_chartDevice, device))
                    SwitchChartSource(device);
                else
                    ActivatePort(device);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"自动加载图表配置失败：{ex.Message}");
            }
        }

        private static string PortKey(MqttChartDevice? device)
            => device?.ChartKey ?? string.Empty;

        // 取当前端口状态；首次访问时从配置加载该端口自己的规则与隐藏页签
        private PortChartState GetOrCreateState(MqttChartDevice? device)
        {
            var key = PortKey(device);
            if (_portStates.TryGetValue(key, out var existing))
            {
                // 规则文件被修改保存后，同一 ChartKey 的缓存状态需要跟随新的规则文本
                if (device is not null && !string.IsNullOrWhiteSpace(device.RuleText) &&
                    !string.Equals(existing.DeviceRuleText, device.RuleText, StringComparison.Ordinal))
                {
                    existing.DeviceRuleText = device.RuleText;
                    existing.RuleText = device.RuleText;
                    existing.HasRule = true;
                }
                return existing;
            }

            var cfg = AppConfig.Load();
            string ruleText = _defaultRuleText;
            bool hasRule = false;

            // 规则文件 charts 节生成的规则优先；没有时退回该设备在配置里保存的粘贴规则
            if (device is not null && !string.IsNullOrWhiteSpace(device.RuleText))
            {
                ruleText = device.RuleText;
                hasRule = true;
            }
            else if (device is not null
                && cfg.ChartRulesByPort is not null
                && cfg.ChartRulesByPort.TryGetValue(device.ChartKey, out var perPort)
                && !string.IsNullOrWhiteSpace(perPort))
            {
                ruleText = perPort;
                hasRule = true;
            }

            var hidden = new HashSet<string>(StringComparer.Ordinal);
            if (device is not null
                && cfg.HiddenChartTabsByPort is not null
                && cfg.HiddenChartTabsByPort.TryGetValue(device.ChartKey, out var perHidden)
                && perHidden is not null)
            {
                foreach (var name in perHidden)
                    if (!string.IsNullOrWhiteSpace(name)) hidden.Add(name);
            }

            var state = new PortChartState
            {
                RuleText = ruleText,
                DeviceRuleText = device?.RuleText ?? string.Empty,
                HiddenTabs = hidden,
                HasRule = hasRule
            };
            _portStates[key] = state;
            return state;
        }

        // 激活端口：恢复该端口自己的规则文本、隐藏状态与图表数据
        private void ActivatePort(MqttChartDevice? device)
        {
            if (device is not null)
                _chartDevice = device;

            var state = GetOrCreateState(device);
            PasteBox.Text = state.RuleText;
            _hiddenTabNames.Clear();
            foreach (var name in state.HiddenTabs)
                _hiddenTabNames.Add(name);

            if (state.HasRule)
                RebuildRules();
            else
                ClearChartsOnly();
        }

        private void ClearChartsOnly()
        {
            _pendingGroups.Clear();
            _groupPumpTimer.Stop();
            ChartTabs.Items.Clear();
            _tabs.Clear();
            _recordTable = new DataTable();
            RecordGrid.ItemsSource = null;
            UpdateEmptyStates();
        }

        // 保存配置：把当前端口的规则文本持久化，下次打开自动重建
        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (TryApplyHexTemplateFromPaste(showMessage: true))
                return;

            try
            {
                var cfg = AppConfig.Load();
                cfg.ChartRulesByPort ??= new();
                cfg.ChartRulesByPort[PortKey(_chartDevice)] = PasteBox.Text;
                cfg.Save();

                if (_chartDevice is not null)
                {
                    var state = GetOrCreateState(_chartDevice);
                    state.RuleText = PasteBox.Text;
                }

                DXMessageBox.Show(
                    $"图表配置已保存（设备 {PortKey(_chartDevice)}），下次打开将自动加载。", "图表",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                DXMessageBox.Show($"保存配置失败：{ex.Message}", "图表",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ===== 粘贴并解析：追加模式保留数据，否则重建 =====
        private void BtnParse_Click(object sender, RoutedEventArgs e)
        {
            if (TryApplyHexTemplateFromPaste(showMessage: true))
                return;

            if (ChkAppend.IsChecked == true)
                MergeRules();
            else
                RebuildRules();
        }

        // 自动识别：从日志提炼“字段 = 数值”规则写回粘贴框，再按当前追加/重建模式解析
        private void BtnAutoDetect_Click(object sender, RoutedEventArgs e)
        {
            if (TryApplyHexTemplateFromPaste(showMessage: true))
                return;

            var sampleLines = CollectSampleLines();

            // 粘贴框里已经是规则文本（含 {占位符}）而不是日志：自动识别无事可做，
            // 直接按规则解析，避免再弹“未识别出…”，让人误以为规则写错了
            if (sampleLines.Count == 0 && PasteBox.Text.IndexOf('{') >= 0)
            {
                if (ChkAppend.IsChecked == true)
                    MergeRules();
                else
                    RebuildRules();
                return;
            }

            string ruleText = BuildAutoRuleText(sampleLines);
            if (ruleText.Length == 0)
            {
                DXMessageBox.Show(
                    "未识别出“字段 = 数值”或“字段: 数值”形式的数据。\n" +
                    "请先在粘贴框里贴上几行接收日志，或先连接设备接收数据再试。",
                    "自动识别", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            PasteBox.Text = ruleText;
            if (ChkAppend.IsChecked == true)
                MergeRules();
            else
                RebuildRules();
        }

        // 取样行：优先用粘贴框里的日志行（规则行含占位符或分段标记，跳过）；
        // 粘贴框里只有规则时，改用图表数据源已收到的最近 300 个归组
        private List<string> CollectSampleLines()
        {
            var lines = new List<string>();
            foreach (var raw in PasteBox.Text.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.Contains('{') || SegmentRegex.IsMatch(raw))
                    continue;
                lines.Add(raw);
            }

            if (lines.Count == 0 && _vm?.ChartLogGroups is { } groups)
            {
                foreach (var group in groups.Skip(Math.Max(0, groups.Count - 300)))
                    lines.AddRange(group.CombinedText.Split('\n'));
            }

            return lines;
        }

        // HEX 模板粘贴：解析成图表解析规则，写入设备规则文件并由工作区按新规则重建图表数据
        private bool TryApplyHexTemplateFromPaste(bool showMessage)
        {
            if (!MqttPasteTemplateParser.LooksLikeTemplate(PasteBox.Text))
                return false;

            var vm = _vm ?? DataContext as MqttWorkspaceViewModel;
            var device = _chartDevice ?? vm?.ChartSelectedDevice;
            if (vm is null || device is null)
            {
                if (showMessage)
                {
                    DXMessageBox.Show("请先选择图表数据源设备。", "图表解析",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return true;
            }

            if (!MqttPasteTemplateParser.TryParse(PasteBox.Text, out var rules, out string error))
            {
                if (showMessage)
                {
                    DXMessageBox.Show($"模板解析失败：{error}", "图表解析",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return true;
            }

            string templateText = PasteBox.Text;
            bool append = ChkAppend.IsChecked == true;
            if (!vm.TrySaveChartRules(device, rules, append, out error))
            {
                if (showMessage)
                {
                    DXMessageBox.Show($"保存图表解析规则失败：{error}", "图表解析",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return true;
            }

            // 重建过程会用规则文件里的展开文本覆盖粘贴框；这里恢复用户粘贴的 HEX 模板，
            // 图表页构建页签时仍用 EffectiveRuleText 把模板转换成匹配文本
            if (_chartDevice is not null)
            {
                var state = GetOrCreateState(_chartDevice);
                state.RuleText = templateText;
                state.HasRule = true;
                PasteBox.Text = templateText;
            }

            if (showMessage)
            {
                DXMessageBox.Show(
                    $"已保存 {rules.Count} 个图表解析规则，并按新规则重绘图表。", "图表解析",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return true;
        }

        /// <summary>粘贴文本若为 HEX 模板则转成图表视图可用的规则文本，否则原样返回</summary>
        private static string EffectiveRuleText(string pasteText)
        {
            if (!MqttPasteTemplateParser.LooksLikeTemplate(pasteText))
                return pasteText;

            return MqttPasteTemplateParser.TryParse(pasteText, out var rules, out _) && rules.Count > 0
                ? MqttPayloadParser.BuildRuleText(rules)
                : string.Empty;
        }

        // 重建模式：清空现有图表与数据，按当前粘贴框规则从零建立
        private void RebuildRules()
        {
            try
            {
                if (_chartDevice is not null)
                {
                    var state = GetOrCreateState(_chartDevice);
                    state.RuleText = PasteBox.Text;
                    state.HasRule = !string.IsNullOrWhiteSpace(PasteBox.Text);
                    state.HiddenTabs = new HashSet<string>(_hiddenTabNames, StringComparer.Ordinal);
                }

                var segments = SplitSegments(EffectiveRuleText(PasteBox.Text));
                if (segments.Count == 0)
                {
                    segments.Add(new ChartSegment { Index = 1, Name = null });
                }

                ChartTabs.Items.Clear();
                _tabs.Clear();

                _recordTable = new DataTable();
                _recordTable.Columns.Add("时间", typeof(DateTime));

                foreach (var seg in segments)
                    _tabs.Add(BuildTab(seg));

                RecordGrid.ItemsSource = _recordTable.DefaultView;
                UpdateEmptyStates();
                if (ChartTabs.Items.Count > 0)
                    ChartTabs.SelectedIndex = 0;

                BindViewModel(DataContext as MqttWorkspaceViewModel);
                SubscribeGroups(_chartDevice);

                // 新表与空系列：回放当前数据源设备的历史 RX，恢复曲线与记录
                Replay(_chartDevice?.LogGroups ?? _vm?.ChartLogGroups);
            }
            catch (Exception ex)
            {
                DXMessageBox.Show($"规则解析失败：{ex.Message}", "图表",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // 为一个分段创建图表页签、runtime 与数据表列（不触碰其他页签与数据）
        private TabRuntime BuildTab(ChartSegment seg)
        {
            string tabName = string.IsNullOrWhiteSpace(seg.Name)
                ? $"图表{seg.Index}" : seg.Name!;

            var rules = ParseRuleBody(seg.Body);
            var (chart, seriesList) = BuildEmptyChart(rules);

            var runtime = new TabRuntime
            {
                TabName = tabName,
                Chart = chart,
                IsHidden = _hiddenTabNames.Contains(tabName)
            };
            for (int i = 0; i < rules.Count; i++)
            {
                var fb = new FieldBinding
                {
                    Legend = rules[i].Legend,
                    ValueRegex = rules[i].ValueRegex,
                    ColorIndex = i
                };
                fb.Segments.Add(seriesList[i]);
                fb.Column = $"{tabName}.{fb.Legend}";
                runtime.Fields.Add(fb);

                if (!_recordTable.Columns.Contains(fb.Column))
                    _recordTable.Columns.Add(fb.Column, typeof(double));
            }
            runtime.AnchorRegex = rules.Count > 0 ? rules[0].ValueRegex : null;
            ApplyAxes(runtime);
            ApplyScale(runtime);

            var tabItem = new DXTabItem { Header = tabName, Content = chart };
            runtime.TabItem = tabItem;
            if (!runtime.IsHidden)
                ChartTabs.Items.Add(tabItem);
            return runtime;
        }

        // 追加（合并）模式：不重建数据表、不清空数据，只增量补充新页签/新字段
        private void MergeRules()
        {
            try
            {
                if (_chartDevice is not null)
                {
                    var state = GetOrCreateState(_chartDevice);
                    state.RuleText = PasteBox.Text;
                    state.HasRule = !string.IsNullOrWhiteSpace(PasteBox.Text);
                }

                var segments = SplitSegments(EffectiveRuleText(PasteBox.Text));
                if (segments.Count == 0)
                {
                    DXMessageBox.Show("粘贴内容未解析出有效规则。", "追加解析",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // 首次追加（当前还没有任何规则）：初始化数据表，解析完成后回放已有消息
                bool firstParse = _tabs.Count == 0;
                if (firstParse)
                {
                    _recordTable = new DataTable();
                    _recordTable.Columns.Add("时间", typeof(DateTime));
                }

                // 记录合并前的页签锚点，用于确定需要回补历史的字段
                var previousAnchors = _tabs.ToDictionary(
                    t => t.TabName, t => t.AnchorRegex?.ToString(), StringComparer.Ordinal);
                var affectedColumns = new HashSet<string>(StringComparer.Ordinal);

                int addedTabs = 0;
                int addedFields = 0;
                // 记录本次粘贴框中页签的最新顺序（去重），用于末尾重排
                var preferredNames = new List<string>();

                foreach (var seg in segments)
                {
                    string tabName = string.IsNullOrWhiteSpace(seg.Name)
                        ? $"图表{seg.Index}" : seg.Name!;

                    if (!preferredNames.Contains(tabName))
                        preferredNames.Add(tabName);

                    var runtime = _tabs.FirstOrDefault(t =>
                        string.Equals(t.TabName, tabName, StringComparison.Ordinal));

                    if (runtime is null)
                    {
                        // 全新页签：整体创建（含其全部字段），全部字段需要按历史归组回补
                        var built = BuildTab(seg);
                        _tabs.Add(built);
                        foreach (var field in built.Fields)
                            affectedColumns.Add(field.Column);
                        addedTabs++;
                        continue;
                    }

                    // 已存在页签：逐字段增量追加，已存在的字段保留历史点
                    var diagram = runtime.Chart?.Diagram as XYDiagram2D;
                    var rules = ParseRuleBody(seg.Body);
                    var ruleBindings = new Dictionary<string, FieldBinding>(StringComparer.Ordinal);

                    foreach (var rule in rules)
                    {
                        string column = $"{tabName}.{rule.Legend}";
                        var existing = runtime.Fields.FirstOrDefault(f =>
                            string.Equals(f.Column, column, StringComparison.Ordinal));
                        if (existing is not null)
                        {
                            // 同名图例在新规则里重新定义了取值字段：更新正则以新规则为准，
                            // 否则旧字段正则（尤其页签锚点）不匹配新日志，整页签无数据
                            if (!string.Equals(existing.ValueRegex.ToString(),
                                    rule.ValueRegex.ToString(), StringComparison.Ordinal))
                            {
                                affectedColumns.Add(column);
                            }
                            existing.ValueRegex = rule.ValueRegex;
                            ruleBindings[column] = existing;
                            continue;
                        }

                        var series = CreateSeries(rule.Legend, runtime.Fields.Count);
                        diagram?.Series.Add(series);

                        var binding = new FieldBinding
                        {
                            Legend = rule.Legend,
                            ValueRegex = rule.ValueRegex,
                            ColorIndex = runtime.Fields.Count,
                            Column = column
                        };
                        binding.Segments.Add(series);
                        runtime.Fields.Add(binding);
                        ruleBindings[column] = binding;

                        if (!_recordTable.Columns.Contains(column))
                            _recordTable.Columns.Add(column, typeof(double));

                        affectedColumns.Add(column);
                        addedFields++;
                    }

                    // 锚点取本次新规则的首个字段（而非始终取历史首个字段），
                    // 这样换格式后页签仍能命中新日志的首字段
                    runtime.AnchorRegex = rules.Count > 0
                        ? ruleBindings[$"{tabName}.{rules[0].Legend}"].ValueRegex
                        : runtime.Fields.Count > 0 ? runtime.Fields[0].ValueRegex : null;
                    ApplyAxes(runtime);
                }

                // 页签锚点变化会让该页签所有字段重新匹配，整页签都需要回补
                foreach (var runtime in _tabs)
                {
                    if (previousAnchors.TryGetValue(runtime.TabName, out var oldAnchor)
                        && !string.Equals(oldAnchor, runtime.AnchorRegex?.ToString(),
                            StringComparison.Ordinal))
                    {
                        foreach (var field in runtime.Fields)
                            affectedColumns.Add(field.Column);
                    }
                }

                // 重新绑定让 DataGrid 为运行时新增的列生成视图列（AutoGenerateColumns
                // 仅在首次绑定生效），数据仍在同一 DataTable，不丢失
                RefreshRecordGrid();
                UpdateEmptyStates();

                BindViewModel(DataContext as MqttWorkspaceViewModel);

                // 规则生效后立刻重放已有归组：首次解析全量回放，增量合并只回补受影响字段
                var groups = _chartDevice?.LogGroups ?? _vm?.ChartLogGroups;
                if (firstParse)
                    Replay(groups);
                else if (affectedColumns.Count > 0)
                    BackfillHistory(groups, affectedColumns);

                // 按新规则顺序重排页签（仅移动排列，不重建、不影响任何数据）
                ReorderTabs(preferredNames);

                DXMessageBox.Show(
                    $"追加完成：新增 {addedTabs} 个页签、{addedFields} 个字段，已有数据已全部保留。",
                    "追加解析", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                DXMessageBox.Show($"追加解析失败：{ex.Message}", "追加解析",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 按粘贴框规则的最新顺序重排页签。只移动 DXTabItem 的位置（Remove/Insert，
        /// 不 dispose、不重建），因此各 runtime、曲线点、字段与数据表列完全不受影响；
        /// 未出现在新规则里的页签按原相对顺序补在末尾。隐藏页签不参与可见页签排序。
        /// </summary>
        private void ReorderTabs(List<string> preferredNames)
        {
            // 完整期望顺序：新规则页签在前，未涉及的现有页签保持原顺序补末尾
            var desired = new List<string>(preferredNames);
            foreach (var rt in _tabs)
            {
                if (!desired.Contains(rt.TabName))
                    desired.Add(rt.TabName);
            }

            // 同步内部 runtime 列表顺序（仅排列，不改动任何字段与数据）
            var reordered = desired
                .Select(name => _tabs.FirstOrDefault(t =>
                    string.Equals(t.TabName, name, StringComparison.Ordinal)))
                .Where(t => t is not null)
                .ToList();

            _tabs.Clear();
            _tabs.AddRange(reordered!);

            // 可见页签按 runtime 顺序重排；Remove/Insert 仅改变排列，不销毁图表与数据
            int visibleIndex = 0;
            foreach (var rt in _tabs)
            {
                if (rt.IsHidden || rt.TabItem is null)
                    continue;

                int current = ChartTabs.Items.IndexOf(rt.TabItem);
                if (current < 0)
                {
                    ChartTabs.Items.Insert(Math.Min(visibleIndex, ChartTabs.Items.Count), rt.TabItem);
                }
                else if (current != visibleIndex)
                {
                    ChartTabs.Items.Remove(rt.TabItem);
                    ChartTabs.Items.Insert(Math.Min(visibleIndex, ChartTabs.Items.Count), rt.TabItem);
                }
                visibleIndex++;
            }
        }

        private void SetTabHidden(TabRuntime rt, bool hidden, bool persist = true)
        {
            if (rt.IsHidden == hidden)
                return;

            rt.IsHidden = hidden;
            if (hidden)
                _hiddenTabNames.Add(rt.TabName);
            else
                _hiddenTabNames.Remove(rt.TabName);

            ApplyTabVisibility(rt);
            RefreshRecordGrid();
            UpdateEmptyStates();
            if (persist)
                SaveHiddenTabs();
        }

        private void ApplyTabVisibility(TabRuntime rt)
        {
            if (rt.TabItem is null)
                return;

            int current = ChartTabs.Items.IndexOf(rt.TabItem);
            if (rt.IsHidden)
            {
                if (current >= 0)
                    ChartTabs.Items.Remove(rt.TabItem);
                if (ChartTabs.Items.Count > 0 && ChartTabs.SelectedIndex < 0)
                    ChartTabs.SelectedIndex = 0;
                return;
            }

            if (current >= 0)
                return;

            int index = _tabs.IndexOf(rt);
            int insertAt = 0;
            for (int i = 0; i < index; i++)
            {
                var other = _tabs[i];
                if (!other.IsHidden && other.TabItem is not null &&
                    ChartTabs.Items.Contains(other.TabItem))
                {
                    insertAt++;
                }
            }

            ChartTabs.Items.Insert(Math.Min(insertAt, ChartTabs.Items.Count), rt.TabItem);
            ChartTabs.SelectedItem = rt.TabItem;
        }

        private void UpdateEmptyStates()
        {
            bool hasTabs = _tabs.Count > 0;
            bool hasVisibleTabs = _tabs.Any(t => !t.IsHidden && t.TabItem is not null);
            EmptyState.Visibility = hasTabs ? Visibility.Collapsed : Visibility.Visible;
            AllHiddenState.Visibility = hasTabs && !hasVisibleTabs
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private HashSet<string> GetHiddenColumns() => _tabs
            .Where(t => t.IsHidden)
            .SelectMany(t => t.Fields)
            .Select(f => f.Column)
            .ToHashSet(StringComparer.Ordinal);

        private void SaveHiddenTabs()
        {
            try
            {
                var hidden = _hiddenTabNames
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();

                var cfg = AppConfig.Load();
                cfg.HiddenChartTabsByPort ??= new();
                cfg.HiddenChartTabsByPort[PortKey(_chartDevice)] = hidden;
                cfg.Save();

                if (_chartDevice is not null)
                    GetOrCreateState(_chartDevice).HiddenTabs =
                        new HashSet<string>(_hiddenTabNames, StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"保存图表隐藏状态失败：{ex.Message}");
            }
        }

        private void BtnChartVisible_Click(object sender, RoutedEventArgs e)
        {
            if (_tabs.Count == 0)
                return;

            var menu = new System.Windows.Controls.ContextMenu
            {
                PlacementTarget = BtnChartVisible,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
            };

            foreach (var rt in _tabs)
            {
                var tab = rt;
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = tab.TabName,
                    IsCheckable = true,
                    IsChecked = !tab.IsHidden,
                    StaysOpenOnClick = true
                };
                item.Click += (_, _) => SetTabHidden(tab, !tab.IsHidden);
                menu.Items.Add(item);
            }

            menu.Closed += (_, _) => BtnChartVisible.ContextMenu = null;
            BtnChartVisible.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void BtnHelp_Click(object sender, RoutedEventArgs e)
        {
            var window = new MqttChartHelpWindow
            {
                Owner = Window.GetWindow(this)
            };
            window.ShowDialog();
        }

        private void HideCurrentTab_Click(object sender, RoutedEventArgs e)
        {
            if (ChartTabs.SelectedItem is DXTabItem { Header: string name })
            {
                var rt = _tabs.FirstOrDefault(t =>
                    string.Equals(t.TabName, name, StringComparison.Ordinal));
                if (rt is not null)
                    SetTabHidden(rt, true);
            }
        }

        // 清空：清除图表点、记录与订阅，回到空状态
        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            UnbindGroups();
            ChartTabs.Items.Clear();
            _tabs.Clear();
            _recordTable = new DataTable();
            RecordGrid.ItemsSource = null;
            if (_hiddenTabNames.Count > 0)
            {
                _hiddenTabNames.Clear();
                SaveHiddenTabs();
            }
            UpdateEmptyStates();
        }

        // 导出数据记录表为 CSV（UTF-8 BOM，Excel 可直接打开）
        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            if (_recordTable.Rows.Count == 0)
            {
                DXMessageBox.Show("暂无数据可导出，请先解析规则并接收数据。", "导出CSV",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "CSV 文件 (*.csv)|*.csv",
                FileName = $"数据记录_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                CsvExporter.WriteDataTable(_recordTable, dialog.FileName, GetHiddenColumns());
                DXMessageBox.Show(
                    $"已导出 {_recordTable.Rows.Count} 条记录到：\n{dialog.FileName}",
                    "导出CSV", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                DXMessageBox.Show($"导出失败：{ex.Message}", "导出CSV",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // 解析一段规则：每个占位符生成一个字段规则（归一化键 + 图例名 + 实时取值正则）
        private static List<FieldRule> ParseRuleBody(string body)
        {
            var result = new List<FieldRule>();
            int prevEnd = 0;

            foreach (Match ph in PlaceholderRegex.Matches(body))
            {
                string before = body[prevEnd..ph.Index];
                prevEnd = ph.Index + ph.Length;

                var (key, defaultDisplay) = ExtractFieldName(before);
                if (key.Length == 0)
                {
                    continue;
                }

                string legend = ResolveLegend(ph.Groups[1].Value, defaultDisplay);
                result.Add(new FieldRule
                {
                    Key = key,
                    Legend = legend,
                    ValueRegex = BuildFieldRegex(key)
                });
            }

            return result;
        }

        /// <summary>
        /// 自动识别：从日志行提炼“字段 = 数值”规则文本。
        /// 同一组字段名序列归为一个页签，按出现次数多的排在前面，最多生成 8 个页签；
        /// 页签名取首个字段名。识别不出返回空串。
        /// </summary>
        internal static string BuildAutoRuleText(IEnumerable<string> lines)
        {
            var shapes = new List<(string Signature, List<string> Names, int Count)>();

            foreach (var line in lines)
            {
                var names = ExtractFieldNames(line);
                if (names.Count == 0)
                    continue;

                string signature = string.Join("\u0001", names.Select(NormalizeKey));
                int hit = shapes.FindIndex(s => s.Signature == signature);
                if (hit >= 0)
                {
                    var shape = shapes[hit];
                    shapes[hit] = (signature, shape.Names, shape.Count + 1);
                }
                else
                {
                    shapes.Add((signature, names, 1));
                }
            }

            if (shapes.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();
            int index = 1;
            foreach (var shape in shapes.OrderByDescending(s => s.Count).Take(8))
            {
                sb.Append("-----chart").Append(index)
                    .Append(" n=\"").Append(shape.Names[0]).Append("\"\n");
                sb.Append(string.Join(", ",
                    shape.Names.Select(n => $"{n} = {{%.2f}}"))).Append('\n');
                index++;
            }

            return sb.ToString().TrimEnd('\n');
        }

        // 取一行里的全部字段名（去重，保持出现顺序）
        private static List<string> ExtractFieldNames(string line)
        {
            var names = new List<string>();
            foreach (Match m in AutoPairRegex.Matches(line))
            {
                string display = Regex.Replace(
                    m.Groups["name"].Value.Trim(), @"\s+", " ");
                display = Regex.Replace(display, @"^(?:RX|TX)\s+", "",
                    RegexOptions.IgnoreCase);
                string key = NormalizeKey(display);
                if (key.Length == 0 || names.Any(n => NormalizeKey(n) == key))
                    continue;
                names.Add(display);
            }
            return names;
        }

        // 从占位符前的文本提取字段名：取最后一个 / 或换行之后片段，下划线与数字保留，其余非字母字符变空格
        private static (string key, string display) ExtractFieldName(string before)
        {
            var parts = before.Split('/', '\n', '\r');
            var seg = parts[^1];

            int colon = seg.LastIndexOf(':');
            if (colon >= 0)
            {
                seg = seg[..colon];
            }

            var cleaned = new StringBuilder();
            foreach (char c in seg)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || char.IsWhiteSpace(c))
                {
                    cleaned.Append(c);
                }
                else
                {
                    cleaned.Append(' ');
                }
            }

            string display = cleaned.ToString().Trim();
            return (NormalizeKey(display), display);
        }

        // 占位符内容：含冒号且冒号前非空则用自定义名，否则用默认字段名
        private static string ResolveLegend(string inner, string defaultDisplay)
        {
            int idx = inner.IndexOf(':');
            if (idx > 0)
            {
                var custom = inner[..idx].Trim();
                if (custom.Length > 0)
                {
                    return custom;
                }
            }
            return defaultDisplay;
        }

        // 为字段构建独立取值正则：允许前缀词（network rssi）、: 或 = 分隔、数值后单位；
        // 键里的空格/下划线视作同一分隔，V_sol 与 V sol 都能匹配
        private static Regex BuildFieldRegex(string normalizedKey)
        {
            var words = normalizedKey.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var keyPattern = string.Join(@"[\s_]+", words.Select(Regex.Escape));
            var pattern = $@"(?i)(?:[a-z][a-z ]*?\s+)?{keyPattern}\s*[:=]\s*(-?\d+(?:\.\d+)?)(?:\s*[a-z%]+)?";
            return new Regex(pattern, RegexOptions.Compiled);
        }

        // 构建空图表：时间横轴可见，每个字段一条平滑曲线
        private (ChartControl chart, List<SplineSeries2D> series)
            BuildEmptyChart(List<FieldRule> rules)
        {
            var chart = new ChartControl
            {
                Background = System.Windows.Media.Brushes.White,
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xCC, 0xCC, 0xCC)),
                BorderThickness = new Thickness(1),
                ToolTipEnabled = true
            };

            chart.Legend = new Legend
            {
                DockTarget = chart,
                Margin = new Thickness(6, 2, 6, 2)
            };

            // 十字光标：同一时刻的电压/电流/功率显示在同一个方框里，便于对照。
            // 它按光标位置沿线取值，两点之间给出的是插值结果，注意区别于原始上报点。
            chart.CrosshairEnabled = true;
            chart.CrosshairOptions = new CrosshairOptions
            {
                SnapMode = CrosshairSnapMode.NearestArgument,
                // 同一字段在数据中断处会拆成多条曲线段（每段是一条独立 Series），
                // 默认“每条曲线各自一个标签框”会让一次悬停冒出好几个时间头（同一时刻的值被拆成两组），
                // 因此改成所有曲线共用一个标签框，只显示光标所在的那个时间点
                CrosshairLabelMode = CrosshairLabelMode.ShowCommonForAllSeries,
                ShowCrosshairLabels = true,
                ShowValueLabels = true,
                ShowArgumentLabels = true,
                // 方框头部同样固定完整时间，不随小时/天刻度只显示整点
                GroupHeaderPattern = "{A:yyyy-MM-dd HH:mm:ss}"
            };

            var diagram = new XYDiagram2D();
            diagram.AxisX = new AxisX2D
            {
                Visible = true,
                // 十字光标的参数标签固定显示命中点的完整时间；否则按小时/天刻度格式化后
                // 只剩整点（如 0:00），看起来像多个点被合并，无法确认是哪一个上报点
                CrosshairAxisLabelOptions = new CrosshairAxisLabelOptions
                {
                    Pattern = "{A:yyyy-MM-dd HH:mm:ss}"
                },
                // AggregateFunction 默认 Average：同一时间刻度区间内的多个上报点会被取平均，
                // 曲线显示的上报值并不存在（如功率 0.36 与 141.08 合成 70.72），必须关闭
                DateTimeScaleOptions = new AutomaticDateTimeScaleOptions
                {
                    AggregateFunction = AggregateFunction.None
                }
            };
            diagram.AxisY = new AxisY2D();

            // 轴导航：横轴（时间）支持滚轮缩放、拖拽平移、底部滑块与框选；
            // 纵轴不参与导航，量程随数据自动调整
            diagram.EnableAxisXNavigation = true;
            diagram.EnableAxisYNavigation = false;
            diagram.NavigationOptions = new NavigationOptions
            {
                UseMouse = true,
                UseKeyboard = true,
                UseScrollBars = true,
                EnableZoomToRectangle = true,
                // X 轴允许放大到原始范围 100 倍查看局部；Y 轴固定 100%，即不缩放
                AxisXMaxZoomPercent = 10000,
                AxisYMaxZoomPercent = 100
            };

            chart.Diagram = diagram;

            var list = new List<SplineSeries2D>();
            int colorIndex = 0;
            foreach (var rule in rules)
            {
                var series = CreateSeries(rule.Legend, colorIndex);
                diagram.Series.Add(series);
                list.Add(series);
                colorIndex++;
            }

            return (chart, list);
        }

        // 按统一调色板与样式创建一条曲线：样条平滑只影响观感，数据点、提示框与导出
        // 仍是原始上报值；十字光标不显示两点之间的插值数值。
        private SplineSeries2D CreateSeries(string legend, int colorIndex, bool showInLegend = true) => new()
        {
            DisplayName = legend,
            ShowInLegend = showInLegend,
            MarkerVisible = true,
            MarkerSize = 3,
            ToolTipEnabled = true,
            ToolTipPointPattern = "{}{A:HH:mm:ss}  {S}: {V:0.00}",
            Brush = new SolidColorBrush(SeriesPalette[colorIndex % SeriesPalette.Length]),
            LineStyle = new LineStyle { Thickness = 2 }
        };

        // 判为数据中断的阈值：取最近上报间隔的中位数，超过 5 倍（且不少于 2 分钟）才算中断；
        // 样本不足时按 10 分钟，避免刚接收几帧就误判
        private static double GapLimit(FieldBinding field)
        {
            if (field.GapSamples.Count < 3)
            {
                return 600;
            }

            var sorted = field.GapSamples.ToArray();
            Array.Sort(sorted);
            return Math.Max(120, sorted[sorted.Length / 2] * 5);
        }

        // 数据量级相差 10 倍以上才给曲线单独开轴：同量级的曲线留在主轴按真实比例画，
        // 否则每条曲线都被拉满同一高度，形状相近的曲线（如电流与功率）会完全叠在一起。
        private void RefreshAxes(TabRuntime tab)
        {
            if (tab.Chart?.Diagram is not XYDiagram2D)
            {
                return;
            }

            int desired = ChkAutoRange.IsChecked == true ? ChoosePromoted(tab) : -1;
            if (desired == tab.PromotedIndex)
            {
                return;
            }

            ApplyAxes(tab);
        }

        // 选出量级明显更小、最需要独立量程的那一条曲线；没有则返回 -1。
        // 用绝对值量级而不是波动幅度判断：电压 275 上下抖 0.6V 无需分轴，电流 0.5A 才是被压扁的。
        private static int ChoosePromoted(TabRuntime tab)
        {
            double maxMagnitude = 0;
            foreach (var field in tab.Fields)
            {
                if (field.HasData)
                    maxMagnitude = Math.Max(maxMagnitude, field.AbsMax);
            }

            if (maxMagnitude <= 0)
            {
                return -1;
            }

            int best = -1;
            double bestAbs = double.MaxValue;
            for (int i = 0; i < tab.Fields.Count; i++)
            {
                var field = tab.Fields[i];
                if (!field.HasData)
                    continue;

                // 已提升的曲线用更宽的保留阈值，避免量级刚过线时在两条轴之间来回跳
                double factor = i == tab.PromotedIndex ? 5 : 10;
                if (field.AbsMax * factor > maxMagnitude)
                    continue;
                if (field.AbsMax < bestAbs)
                {
                    best = i;
                    bestAbs = field.AbsMax;
                }
            }

            return best;
        }

        // "独立量程"开关：勾选时把量级最小的那条曲线挂到右侧独立 Y 轴，
        // 避免电流这类小数值被电压/功率的大量程压成贴底直线；取消则全部回到左侧主轴。
        // 轴对象按字段缓存复用，切换开关只改变显隐与归属，不重建轴集合。
        private void ApplyAxes(TabRuntime tab)
        {
            if (tab.Chart?.Diagram is not XYDiagram2D diagram || diagram.AxisY is null)
            {
                return;
            }

            tab.PromotedIndex = ChkAutoRange.IsChecked == true ? ChoosePromoted(tab) : -1;

            for (int i = 0; i < tab.Fields.Count; i++)
            {
                var field = tab.Fields[i];
                var brush = field.Segments[0].Brush;

                if (i != tab.PromotedIndex)
                {
                    if (field.Axis is not null)
                        field.Axis.Visible = false;
                    foreach (var series in field.Segments)
                        series.AxisY = diagram.AxisY;
                    continue;
                }

                if (field.Axis is null)
                {
                    field.Axis = new SecondaryAxisY2D
                    {
                        Alignment = AxisAlignment.Far,
                        Brush = brush,
                        GridLinesVisible = false,
                        Title = new AxisTitle
                        {
                            Content = field.Legend,
                            Foreground = brush
                        }
                    };
                    diagram.SecondaryAxesY.Add(field.Axis);
                }

                field.Axis.Visible = true;
                foreach (var series in field.Segments)
                    series.AxisY = field.Axis;
            }
        }

        private void ChkAutoRange_EditValueChanged(
            object sender, DevExpress.Xpf.Editors.EditValueChangedEventArgs e)
        {
            foreach (var tab in _tabs)
            {
                ApplyAxes(tab);
            }
        }

        // ===== 实时数据订阅 =====
        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            BindViewModel(DataContext as MqttWorkspaceViewModel);
        }

        private void BindViewModel(MqttWorkspaceViewModel? vm)
        {
            if (ReferenceEquals(_vm, vm))
            {
                return;
            }

            if (_vm != null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            _vm = vm;

            if (_vm != null)
            {
                _vm.PropertyChanged += OnVmPropertyChanged;
            }
            SwitchChartSource(_vm?.ChartSelectedDevice);
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MqttWorkspaceViewModel.ChartLogGroups))
            {
                SwitchChartSource(_vm?.ChartSelectedDevice);
            }
        }

        /// <summary>
        /// 图表数据源设备切换：保存旧端口规则草稿，加载新端口自己的规则文本、
        /// 隐藏页签与数据（每个端口的图表解析规则与数据互不相干）。
        /// </summary>
        private void SwitchChartSource(MqttChartDevice? device)
        {
            if (ReferenceEquals(_chartDevice, device))
                return;

            if (_loaded && _chartDevice is not null)
            {
                var oldState = GetOrCreateState(_chartDevice);
                oldState.RuleText = PasteBox.Text;
                oldState.HiddenTabs =
                    new HashSet<string>(_hiddenTabNames, StringComparer.Ordinal);
            }

            UnbindGroups();
            _chartDevice = device;
            SubscribeGroups(device);

            if (!_loaded)
                return;

            ActivatePort(device);
        }

        private void SubscribeGroups(MqttChartDevice? device)
        {
            if (_subscribedGroups is not null
                || device?.LogGroups is not INotifyCollectionChanged groups)
                return;

            _subscribedGroups = groups;
            groups.CollectionChanged += OnGroupsChanged;
        }

        /// <summary>
        /// 回放集合中已有的归组，用于切换设备或重建规则后恢复历史曲线。
        /// 只能在曲线点已清空（或全新空系列）时调用，避免重复。
        /// </summary>
        private void Replay(object? groups)
        {
            if (groups is not IEnumerable<ReportGroup> reportGroups)
                return;

            _pendingGroups.Clear();
            _groupPumpTimer.Stop();

            foreach (var group in reportGroups)
            {
                ProcessGroup(group);
            }
        }

        private void UnbindGroups()
        {
            if (_subscribedGroups is INotifyCollectionChanged nc)
            {
                nc.CollectionChanged -= OnGroupsChanged;
            }
            _subscribedGroups = null;
            _pendingGroups.Clear();
            _groupPumpTimer.Stop();
        }

        private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems == null)
            {
                return;
            }

            void Enqueue()
            {
                foreach (var item in e.NewItems)
                {
                    if (item is ReportGroup group)
                    {
                        _pendingGroups.Enqueue(group);
                        while (_pendingGroups.Count > MaxPendingGroups)
                            _pendingGroups.Dequeue();
                    }
                }

                if (_pendingGroups.Count > 0 && !_groupPumpTimer.IsEnabled)
                    _groupPumpTimer.Start();
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(Enqueue);
            }
            else
            {
                Enqueue();
            }
        }

        /// <summary>定时批量消费待处理归组：每批最多占用约 12ms，剩余留到下个周期保持界面响应</summary>
        private void OnGroupPumpTick(object? sender, EventArgs e)
        {
            _groupPumpTimer.Stop();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_pendingGroups.Count > 0 && sw.ElapsedMilliseconds < 12)
            {
                ProcessGroup(_pendingGroups.Dequeue());
            }

            if (_pendingGroups.Count > 0)
                _groupPumpTimer.Start();
        }

        // 时间刻度切换：自动/秒/分钟/小时/天，应用到所有图表的横轴（每个轴独立实例，避免共享）。
        // 小时/天不再把 MeasureUnit 设为 Hour/Day：DevExpress 会把数据点的参数精度截断到该单位，
        // 同一小时内的多个上报点因此落到同一个 X（看起来是合并）。改为保留秒级精度，
        // 由 RebuildSeries 只保留“最接近整时/整天”的那个原始点。
        private void ScaleBox_SelectionChanged(
            object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            foreach (var tab in _tabs)
            {
                ApplyScale(tab);
            }
        }

        private void ApplyScale(TabRuntime tab)
        {
            if (tab.Chart?.Diagram is not XYDiagram2D diag || diag.AxisX is null)
            {
                return;
            }

            diag.AxisX.DateTimeScaleOptions = CreateScaleOptions(ScaleBox.SelectedIndex);
            // 轴标签对象默认是 null，需要先创建再设置格式
            var axisLabel = diag.AxisX.Label ??= new AxisLabel();
            // 参数精度是秒，刻度标签仍按小时/天显示，避免出现 HH:mm:ss 的密集标签
            axisLabel.TextPattern = ScaleBox.SelectedIndex switch
            {
                2 => "{A:HH:mm}",
                3 => "{A:HH:mm}",
                4 => "{A:MM-dd}",
                _ => string.Empty
            };

            bool reduced = IsReducedScale;
            foreach (var field in tab.Fields)
            {
                RebuildSeries(field, reduced);
            }
        }

        private static DateTimeScaleOptionsBase CreateScaleOptions(int index)
        {
            return index switch
            {
                // 自动/秒/分钟：连续时间轴按真实时间戳定位点，不做任何分桶/截断。
                // Manual 的 MeasureUnit 会把参数精度截断到该单位，同一分钟内的多个点
                // 落到同一个 X，样条只能上下折返，画面上就是来回回折的回环；
                // Manual + AggregateFunction.None 仍会按桶折叠，因此不能用于分钟/自动。
                0 or 1 => new ContinuousDateTimeScaleOptions
                {
                    GridAlignment = DateTimeGridAlignment.Second,
                    AutoGrid = true
                },
                2 => new ContinuousDateTimeScaleOptions
                {
                    GridAlignment = DateTimeGridAlignment.Minute,
                    AutoGrid = true
                },
                // 小时/天：连续时间轴同样不截断参数，网格固定对齐到整点/整天；
                // 显示点由 RebuildSeries 按“最接近整点/整天”的原始点裁剪
                3 => new ContinuousDateTimeScaleOptions
                {
                    GridAlignment = DateTimeGridAlignment.Hour,
                    GridSpacing = 1,
                    AutoGrid = false
                },
                4 => new ContinuousDateTimeScaleOptions
                {
                    GridAlignment = DateTimeGridAlignment.Day,
                    GridSpacing = 1,
                    AutoGrid = false
                },
                _ => new ContinuousDateTimeScaleOptions
                {
                    GridAlignment = DateTimeGridAlignment.Second,
                    AutoGrid = true
                }
            };
        }

        // 小时/天刻度：每个整数小时/天只显示最接近该整点的原始上报点
        private bool IsReducedScale => ScaleBox is not null && ScaleBox.SelectedIndex is 3 or 4;

        private long CurrentScaleUnitTicks => ScaleBox.SelectedIndex == 3
            ? TimeSpan.TicksPerHour
            : TimeSpan.TicksPerDay;

        // 按四舍五入归到最近的整时/整天，再取该桶内离整点最近的点
        private static long BucketKey(DateTime time, long unitTicks)
            => (time.Ticks + unitTicks / 2) / unitTicks;

        private static long BucketDelta(DateTime time, long unitTicks)
            => Math.Abs(time.Ticks - BucketKey(time, unitTicks) * unitTicks);

        /// <summary>
        /// 按当前刻度重建一条曲线的显示点：小时/天刻度下每个桶只保留离整点最近的上报点，
        /// 其余刻度恢复全部原始点。原始点始终保留在 FieldBinding.RawPoints 中，切换不丢数据。
        /// </summary>
        private void RebuildSeries(FieldBinding field, bool reduced)
        {
            foreach (var (series, raw) in field.RawPoints)
            {
                raw.BucketIndex.Clear();
                raw.BucketDelta.Clear();
                series.Points.Clear();

                if (!reduced)
                {
                    foreach (var p in raw.Points)
                        series.Points.Add(new SeriesPoint(p.Time, p.Value));
                    continue;
                }

                long unit = CurrentScaleUnitTicks;
                var best = new Dictionary<long, (long Delta, DateTime Time, double Value)>();
                foreach (var p in raw.Points)
                {
                    long key = BucketKey(p.Time, unit);
                    long delta = BucketDelta(p.Time, unit);
                    if (!best.TryGetValue(key, out var current) || delta < current.Delta)
                        best[key] = (delta, p.Time, p.Value);
                }

                foreach (var pair in best.OrderBy(b => b.Value.Time))
                {
                    raw.BucketIndex[pair.Key] = series.Points.Count;
                    raw.BucketDelta[pair.Key] = pair.Value.Delta;
                    series.Points.Add(new SeriesPoint(pair.Value.Time, pair.Value.Value));
                }
            }
        }

        // 新点到达时增量维护显示：非小时/天刻度直接追加；小时/天刻度按桶比较是否更接近整点
        private void AppendPoint(FieldBinding field, SplineSeries2D series, DateTime time, double value)
        {
            var raw = field.RawOf(series);
            raw.Points.Add((time, value));

            if (raw.Points.Count > MaxRawPointsPerSeries)
            {
                int remove = Math.Min(
                    raw.Points.Count - MaxRawPointsPerSeries + ChartTrimBatch,
                    raw.Points.Count);
                raw.Points.RemoveRange(0, remove);
                RebuildSeries(field, IsReducedScale);
                return;
            }

            if (!IsReducedScale)
            {
                series.Points.Add(new SeriesPoint(time, value));
                return;
            }

            long unit = CurrentScaleUnitTicks;
            long key = BucketKey(time, unit);
            long delta = BucketDelta(time, unit);

            if (raw.BucketIndex.TryGetValue(key, out int index))
            {
                if (delta < raw.BucketDelta[key])
                {
                    series.Points[index] = new SeriesPoint(time, value);
                    raw.BucketDelta[key] = delta;
                }
                return;
            }

            raw.BucketIndex[key] = series.Points.Count;
            raw.BucketDelta[key] = delta;
            series.Points.Add(new SeriesPoint(time, value));
        }

        // 列名含点号（tab.字段）会被默认绑定当成属性导航导致空白，改用索引器路径 [列名]；
        // 索引器路径无法参与排序（DataRowView 上不存在该属性），关闭排序避免点击表头抛异常
        private void RecordGrid_AutoGeneratingColumn(
            object sender, System.Windows.Controls.DataGridAutoGeneratingColumnEventArgs e)
        {
            if (e.PropertyName is not null && GetHiddenColumns().Contains(e.PropertyName))
            {
                e.Cancel = true;
                return;
            }

            if (e.Column is System.Windows.Controls.DataGridTextColumn tc && e.PropertyName != null)
            {
                tc.Binding = new System.Windows.Data.Binding($"[{e.PropertyName}]")
                {
                    Mode = System.Windows.Data.BindingMode.OneWay
                };
            }

            e.Column.CanUserSort = false;
        }

        /// <summary>
        /// 重新绑定记录表，强制 DataGrid 重新生成全部列。
        /// 追加新字段后必须调用，否则运行时新增的列不会显示；数据保留在同一 DataTable。
        /// </summary>
        private void RefreshRecordGrid()
        {
            RecordGrid.ItemsSource = null;
            RecordGrid.ItemsSource = _recordTable.DefaultView;
        }

        // 实时归组（一个上报组可能含多个页签的多行数据）：
        // 一个组只建一行，所有命中锚点的页签把字段填到同一行，曲线点时间统一为组时间
        private void ProcessGroup(ReportGroup group)
        {
            if (_tabs.Count == 0)
            {
                return;
            }

            DataRow? row = null;

            foreach (var tab in _tabs)
            {
                if (tab.AnchorRegex is null)
                {
                    continue;
                }

                var fields = tab.Fields
                    .Select(f => (Column: f.Column, Regex: f.ValueRegex))
                    .ToList();

                foreach (var (column, value) in MatchValues(tab.AnchorRegex, fields, group.CombinedText))
                {
                    var field = tab.Fields.First(f => f.Column == column);
                    ApplyFieldValue(tab, field, group.Time, value);

                    row ??= _recordTable.NewRow();
                    row["时间"] = group.Time;
                    row[column] = value;
                }

                RefreshAxes(tab);
            }

            // 至少有一个字段命中才新增记录行，保证同一组数据的各字段落在同一行
            if (row is not null)
            {
                _recordTable.Rows.Add(row);
                TrimRecordTable();
            }
        }

        // 单字段落点：断档另起曲线段、维护原始点与量程统计，
        // 实时接收与历史回补共用同一套逻辑，保证回补结果与实时一致
        private void ApplyFieldValue(TabRuntime tab, FieldBinding field, DateTime time, double value)
        {
            var series = field.Segments[^1];

            if (field.LastTime is DateTime lastTime)
            {
                double gap = (time - lastTime).TotalSeconds;
                if (gap > GapLimit(field))
                {
                    // 长时间没有上报：另起一段曲线，不让样条跨越空档画出虚假走势
                    var previousAxis = series.AxisY;
                    series = CreateSeries(field.Legend, field.ColorIndex, showInLegend: false);
                    if (tab.Chart?.Diagram is XYDiagram2D diagram)
                        diagram.Series.Add(series);
                    series.AxisY = previousAxis;
                    field.Segments.Add(series);
                }
                else if (gap > 0)
                {
                    field.GapSamples.Add(gap);
                    if (field.GapSamples.Count > 12)
                        field.GapSamples.RemoveAt(0);
                }
            }

            field.LastTime = time;
            AppendPoint(field, series, time, value);
            field.HasData = true;
            field.Min = Math.Min(field.Min, value);
            field.Max = Math.Max(field.Max, value);
        }

        // 增量历史回补：只重算受规则变更影响的字段，已有字段的曲线与记录不动，避免重复点
        private void BackfillHistory(object? groups, HashSet<string> affectedColumns)
        {
            if (groups is not IEnumerable<ReportGroup> reportGroups || affectedColumns.Count == 0)
                return;

            _pendingGroups.Clear();
            _groupPumpTimer.Stop();

            var affectedTabs = new HashSet<TabRuntime>();
            foreach (var tab in _tabs)
            {
                foreach (var field in tab.Fields)
                {
                    if (!affectedColumns.Contains(field.Column))
                        continue;

                    ResetField(tab, field);
                    affectedTabs.Add(tab);
                }
            }

            // 受影响列先清空：命中新规则的组再写回，未命中的保持空值
            foreach (var column in affectedColumns)
            {
                if (!_recordTable.Columns.Contains(column))
                    continue;
                foreach (DataRow row in _recordTable.Rows)
                    row[column] = DBNull.Value;
            }

            // 已有记录行按时间排队，回补时把新值写回原来的组所在行
            var rowsByTime = new Dictionary<DateTime, Queue<DataRow>>();
            foreach (DataRow row in _recordTable.Rows)
            {
                if (row["时间"] is not DateTime time)
                    continue;
                if (!rowsByTime.TryGetValue(time, out var queue))
                    rowsByTime[time] = queue = new Queue<DataRow>();
                queue.Enqueue(row);
            }

            foreach (var group in reportGroups)
            {
                DataRow? existingRow = null;
                if (rowsByTime.TryGetValue(group.Time, out var queue) && queue.Count > 0)
                    existingRow = queue.Dequeue();

                DataRow? newRow = null;
                foreach (var tab in _tabs)
                {
                    if (tab.AnchorRegex is null)
                        continue;

                    var fields = tab.Fields
                        .Select(f => (Column: f.Column, Regex: f.ValueRegex))
                        .ToList();

                    foreach (var (column, value) in MatchValues(tab.AnchorRegex, fields, group.CombinedText))
                    {
                        if (affectedColumns.Contains(column))
                        {
                            var field = tab.Fields.First(f => f.Column == column);
                            ApplyFieldValue(tab, field, group.Time, value);
                        }

                        if (existingRow is not null)
                        {
                            if (affectedColumns.Contains(column))
                                existingRow[column] = value;
                        }
                        else
                        {
                            newRow ??= _recordTable.NewRow();
                            newRow["时间"] = group.Time;
                            newRow[column] = value;
                        }
                    }
                }

                if (existingRow is null && newRow is not null)
                    InsertRecordRow(newRow, group.Time);
            }

            foreach (var tab in affectedTabs)
                ApplyAxes(tab);

            TrimRecordTable();
            RefreshRecordGrid();
        }

        // 重置单个字段：移除旧曲线段与原始点，恢复为一条空曲线，等待按新规则回补
        private void ResetField(TabRuntime tab, FieldBinding field)
        {
            if (tab.Chart?.Diagram is XYDiagram2D diagram)
            {
                foreach (var series in field.Segments)
                    diagram.Series.Remove(series);
            }

            field.Segments.Clear();
            field.RawPoints.Clear();
            field.GapSamples.Clear();
            field.LastTime = null;
            field.HasData = false;
            field.Min = double.MaxValue;
            field.Max = double.MinValue;

            var fresh = CreateSeries(field.Legend, field.ColorIndex);
            if (tab.Chart?.Diagram is XYDiagram2D freshDiagram)
            {
                freshDiagram.Series.Add(fresh);
                if (field.Axis is not null && field.Axis.Visible == true)
                    fresh.AxisY = field.Axis;
            }
            field.Segments.Add(fresh);
        }

        // 按时间顺序插入新记录行，保持记录表与曲线的时间顺序一致
        private void InsertRecordRow(DataRow row, DateTime time)
        {
            int index = _recordTable.Rows.Count;
            while (index > 0
                   && _recordTable.Rows[index - 1]["时间"] is DateTime prev
                   && prev > time)
            {
                index--;
            }

            if (index >= _recordTable.Rows.Count)
                _recordTable.Rows.Add(row);
            else
                _recordTable.Rows.InsertAt(row, index);
        }

        /// <summary>记录表行数超限时批量丢弃最旧记录，避免长时间运行无限增长</summary>
        private void TrimRecordTable()
        {
            int overflow = _recordTable.Rows.Count - MaxRecordRows;
            if (overflow <= 0)
            {
                return;
            }

            int remove = Math.Min(_recordTable.Rows.Count, overflow + ChartTrimBatch);
            for (int i = 0; i < remove; i++)
            {
                _recordTable.Rows.RemoveAt(0);
            }
        }

        /// <summary>
        /// 在组文本里为页签取字段值：逐行查找锚点，字段只在锚点所在行、锚点之后匹配。
        /// 一个上报组常含多行（光伏/电池/LED/信号），整段匹配会让后一页签抓到前一页签的
        /// 同名字段（如 current/power），表现为各页数值完全一样。
        /// </summary>
        internal static List<(string Column, double Value)> MatchValues(
            Regex? anchor,
            IReadOnlyList<(string Column, Regex Regex)> fields,
            string combinedText)
        {
            var result = new List<(string, double)>();
            if (anchor is null || fields.Count == 0)
            {
                return result;
            }

            foreach (var line in combinedText.Split('\n'))
            {
                var anchorMatch = anchor.Match(line);
                if (!anchorMatch.Success)
                {
                    continue;
                }

                foreach (var (column, regex) in fields)
                {
                    var m = regex.Match(line, anchorMatch.Index);
                    if (m.Success && double.TryParse(m.Groups[1].Value,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var v))
                    {
                        result.Add((column, v));
                    }
                }

                // 每个页签在一个组里只取第一条命中锚点的行
                break;
            }

            return result;
        }

        // 字段名归一：小写、去首尾空白、下划线与连续空白压成一个空格
        private static string NormalizeKey(string key)
        {
            var sb = new StringBuilder();
            bool prevSpace = false;
            foreach (char c in key.Trim().ToLowerInvariant())
            {
                if (char.IsWhiteSpace(c) || c == '_')
                {
                    if (!prevSpace) sb.Append(' ');
                    prevSpace = true;
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }
            return sb.ToString();
        }

        // 按分段标记切分文本
        internal static List<ChartSegment> SplitSegments(string text)
        {
            var result = new List<ChartSegment>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return result;
            }

            ChartSegment? current = null;
            foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            {
                var m = SegmentRegex.Match(line);
                if (m.Success)
                {
                    current = new ChartSegment
                    {
                        Index = int.Parse(m.Groups[1].Value),
                        Name = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null
                    };
                    result.Add(current);
                }
                else if (current != null)
                {
                    current.Body += line + "\n";
                }
                else
                {
                    current = new ChartSegment { Index = 1, Name = null, Body = line + "\n" };
                    result.Add(current);
                }
            }
            return result;
        }

        internal sealed class ChartSegment
        {
            public int Index { get; set; }
            public string? Name { get; set; }
            public string Body { get; set; } = string.Empty;
        }

        // 规则解析中间产物
        internal sealed class FieldRule
        {
            public string Key { get; set; } = string.Empty;
            public string Legend { get; set; } = string.Empty;
            public Regex ValueRegex { get; set; } = RegexValue();
        }

        // 单个端口的独立图表状态
        private sealed class PortChartState
        {
            public string RuleText { get; set; } = string.Empty;
            /// <summary>最近一次从规则文件生成并应用到该设备的规则文本</summary>
            public string DeviceRuleText { get; set; } = string.Empty;
            public HashSet<string> HiddenTabs { get; set; } =
                new(StringComparer.Ordinal);
            // 该端口是否已有可自动重建的规则（保存过或本次已解析）
            public bool HasRule { get; set; }
        }

        // 单个图表页签运行时
        internal sealed class TabRuntime
        {
            public string TabName { get; set; } = string.Empty;
            public Regex? AnchorRegex { get; set; }
            public ChartControl? Chart { get; set; }
            public DXTabItem? TabItem { get; set; }
            public bool IsHidden { get; set; }
            public List<FieldBinding> Fields { get; } = new();
            // 当前挂独立轴的字段下标，-1 表示全部共用主轴
            public int PromotedIndex { get; set; } = -1;
        }

        // 单个字段运行时绑定
        internal sealed class FieldBinding
        {
            public string Legend { get; set; } = string.Empty;
            public string Column { get; set; } = string.Empty;
            public Regex ValueRegex { get; set; } = RegexValue();
            // 该字段的曲线段：数据中断（间隔过长）时另起一段，段与段之间不连线
            public List<SplineSeries2D> Segments { get; } = new();
            // 每段曲线收到的全部原始上报点；小时/天刻度只显示离整点最近的点，切换回来恢复全部
            public Dictionary<SplineSeries2D, SeriesRaw> RawPoints { get; } = new();

            public SeriesRaw RawOf(SplineSeries2D series)
            {
                if (!RawPoints.TryGetValue(series, out var raw))
                {
                    raw = new SeriesRaw();
                    RawPoints[series] = raw;
                }
                return raw;
            }
            public int ColorIndex { get; set; }
            // 上一次收到该字段上报的时间，以及与最近上报间隔样本，用于判断数据中断
            public DateTime? LastTime { get; set; }
            public List<double> GapSamples { get; } = new();
            // 独立量程时该曲线使用的右侧纵轴，取消独立量程后保留并隐藏以便再次勾选
            public SecondaryAxisY2D? Axis { get; set; }
            // 已收到数据的最小/最大值，用于判断哪条曲线量级明显更小
            public bool HasData { get; set; }
            public double Min { get; set; } = double.MaxValue;
            public double Max { get; set; } = double.MinValue;
            public double AbsMax => !HasData ? 0 : Math.Max(Math.Abs(Min), Math.Abs(Max));
        }

        // 一段曲线的原始上报点，以及小时/天抽稀显示时桶到显示点下标的映射
        internal sealed class SeriesRaw
        {
            public List<(DateTime Time, double Value)> Points { get; } = new();
            public Dictionary<long, int> BucketIndex { get; } = new();
            public Dictionary<long, long> BucketDelta { get; } = new();
        }

        private static Regex RegexValue() => new(".*");
    }
}
