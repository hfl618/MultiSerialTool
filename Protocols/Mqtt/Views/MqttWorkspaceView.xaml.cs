using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using MultiSerialTool.Shared.Find;
using MultiSerialTool.ViewModels;
using MultiSerialTool.Views;

namespace MultiSerialTool.Protocols.Mqtt
{
    /// <summary>
    /// MqttWorkspaceView.xaml 的交互逻辑：日志查找/过滤，交互方式与串口工作区一致。
    /// </summary>
    public partial class MqttWorkspaceView : System.Windows.Controls.UserControl, IFindHost
    {
        private FindDialog? _findDialog;
        private FindDialogViewModel? _findVm;
        private INotifyCollectionChanged? _findSubscription;
        private bool _filterApplied;
        private System.Windows.Threading.DispatcherTimer? _copyHintTimer;

        public MqttWorkspaceView()
        {
            InitializeComponent();
            PreviewKeyDown += OnPreviewKeyDown;
            Unloaded += OnUnloaded;
        }

        /// <summary>Ctrl + F 快捷打开查找弹窗</summary>
        private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OpenFindDialog();
                e.Handled = true;
            }
        }

        private void BtnFind_Click(object sender, RoutedEventArgs e)
            => OpenFindDialog();

        private void LogList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control)
                return;

            if (LogList.SelectedItems.Count == 0)
                return;

            CopyEntries(LogList.SelectedItems.OfType<MqttLogEntry>());
            e.Handled = true;
        }

        private void CopySelected_Click(object sender, RoutedEventArgs e)
            => CopyEntries(LogList.SelectedItems.OfType<MqttLogEntry>());

        private void CopyAll_Click(object sender, RoutedEventArgs e)
            => CopyEntries(LogList.Items.OfType<MqttLogEntry>());

        private void CopyEntries(IEnumerable<MqttLogEntry> entries)
        {
            var list = entries.ToList();
            if (list.Count == 0)
            {
                ShowCopyHint("没有可复制的内容");
                return;
            }

            var sb = new System.Text.StringBuilder();
            bool hex = (DataContext as MqttWorkspaceViewModel)?.IsHexDisplay ?? false;
            foreach (var entry in list)
            {
                sb.Append('[').Append(entry.Time.ToString("yyyy-MM-dd HH:mm:ss"))
                  .Append("] ").Append(entry.Prefix)
                  .Append(' ').Append(entry.DeviceDisplay)
                  .Append(' ').Append(entry.Topic)
                  .Append(' ').Append(entry.FlagText)
                  .Append(' ').AppendLine(entry.DisplayContent(hex));
            }

            try
            {
                System.Windows.Clipboard.SetText(sb.ToString());
                ShowCopyHint($"已复制 {list.Count} 条");
            }
            catch (Exception ex)
            {
                ShowCopyHint($"复制失败：{ex.Message}");
            }
        }

        private void ShowCopyHint(string message)
        {
            CopyHint.Text = message;

            _copyHintTimer ??= new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1.5)
            };
            _copyHintTimer.Tick -= OnCopyHintTimerTick;
            _copyHintTimer.Tick += OnCopyHintTimerTick;
            _copyHintTimer.Start();
        }

        private void OnCopyHintTimerTick(object? sender, EventArgs e)
        {
            _copyHintTimer?.Stop();
            CopyHint.Text = string.Empty;
        }

        private void LogList_PreviewMouseRightButtonDown(
            object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var container = FindAncestor<System.Windows.Controls.ListBoxItem>(
                e.OriginalSource as DependencyObject);
            if (container is not null)
            {
                container.Focus();
                LogList.SelectedItem = container.DataContext;
            }
        }

        private static T? FindAncestor<T>(DependencyObject? node)
            where T : DependencyObject
        {
            while (node is not null)
            {
                if (node is T match)
                    return match;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        /// <summary>供主窗口按当前页面路由 Ctrl+F</summary>
        public void OpenFind() => OpenFindDialog();

        /// <summary>供主窗口在切换页面时关闭本页查找</summary>
        public void CloseFind() => CloseFindDialog();

        private void OnUnloaded(object sender, RoutedEventArgs e)
            => CloseFindDialog();

        /// <summary>
        /// 创建并显示置顶查找弹窗；重复点击时仅激活已有弹窗。
        /// </summary>
        private void OpenFindDialog()
        {
            if (!IsLoaded)
                return;

            if (_findDialog is not null)
            {
                if (_findDialog.WindowState == WindowState.Minimized)
                    _findDialog.WindowState = WindowState.Normal;
                _findDialog.Activate();
                return;
            }

            try
            {
                _findVm = new FindDialogViewModel(
                    itemsProvider: () =>
                    {
                        var items = new List<object?>();
                        if (LogList.ItemsSource is IEnumerable<object?> source)
                            items.AddRange(source);
                        return items;
                    },
                    textSelector: SelectSearchText,
                    locateCallback: LocateItem);

                _findVm.FilterStateChanged += ApplyFindFilter;

                _findDialog = new FindDialog(_findVm)
                {
                    Owner = Window.GetWindow(this)
                };
                _findDialog.Closed += OnFindDialogClosed;

                BindCollectionSubscription(LogList.ItemsSource as INotifyCollectionChanged);
                ApplyFindFilter();
                _findDialog.Show();
            }
            catch (Exception ex)
            {
                Services.LogService.Current.Error(
                    "Mqtt", "FindDialog", "打开查找弹窗失败", ex);
                CleanupFindDialog();
                System.Windows.MessageBox.Show(
                    "打开查找弹窗失败：" + ex.Message,
                    "查找",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }
        }

        /// <summary>搜索文本覆盖日志行实际显示的字段，载荷跟随当前 HEX/文本视图</summary>
        private string SelectSearchText(object? item)
        {
            if (item is not MqttLogEntry entry)
                return item?.ToString() ?? string.Empty;

            bool hex = (DataContext as MqttWorkspaceViewModel)?.IsHexDisplay ?? false;
            return $"{entry.TimeText} {entry.Prefix} {entry.DeviceDisplay} {entry.Topic} {entry.FlagText} {entry.DisplayContent(hex)}";
        }

        /// <summary>命中定位：选中日志行并滚动到可见位置</summary>
        private void LocateItem(object? item)
        {
            if (item is null || !LogList.Items.Contains(item))
                return;

            LogList.SelectedItem = item;
            LogList.UpdateLayout();
            LogList.ScrollIntoView(item);
        }

        /// <summary>
        /// 把查找 VM 的谓词挂到集合默认视图：
        /// 查找模式谓词恒为 true（不隐藏），过滤模式按表达式隐藏不命中项。
        /// </summary>
        private void ApplyFindFilter()
        {
            if (LogList.ItemsSource is null || _findVm is null)
                return;

            var view = CollectionViewSource.GetDefaultView(LogList.ItemsSource);

            bool wantFilter = _findVm.IsFilterMode;
            if (wantFilter || _filterApplied)
            {
                view.Filter = wantFilter ? _findVm.Matches : null;
                // 同方法组委托相等，重复赋值不触发刷新；清空关键字后需显式刷新
                view.Refresh();
                _filterApplied = wantFilter;
            }

            if (DataContext is MqttWorkspaceViewModel workspace)
            {
                workspace.FindHighlightQuery = _findVm.Keyword;
                workspace.FindHighlightMode = _findVm.Mode;
                workspace.FindHighlightMatchCase = _findVm.MatchCase;
            }
        }

        /// <summary>订阅/退订日志集合变化，新增或清空后重新计算命中</summary>
        private void BindCollectionSubscription(INotifyCollectionChanged? collection)
        {
            if (_findSubscription is not null)
                _findSubscription.CollectionChanged -= OnFindCollectionChanged;

            _findSubscription = collection;

            if (_findSubscription is not null)
                _findSubscription.CollectionChanged += OnFindCollectionChanged;
        }

        private void OnFindCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _findVm?.ScheduleRefresh();
        }

        private void OnFindDialogClosed(object? sender, EventArgs e)
            => CleanupFindDialog();

        private void CloseFindDialog()
        {
            if (_findDialog is not null)
            {
                _findDialog.Close();
                return;
            }

            CleanupFindDialog();
        }

        /// <summary>释放查找弹窗状态，恢复列表完整显示</summary>
        private void CleanupFindDialog()
        {
            BindCollectionSubscription(null);

            if (LogList.ItemsSource is not null)
            {
                var view = CollectionViewSource.GetDefaultView(LogList.ItemsSource);
                view.Filter = null;
                view.Refresh();
            }

            _filterApplied = false;

            if (DataContext is MqttWorkspaceViewModel workspace)
                workspace.FindHighlightQuery = string.Empty;

            if (_findVm is not null)
                _findVm.FilterStateChanged -= ApplyFindFilter;

            if (_findDialog is not null)
                _findDialog.Closed -= OnFindDialogClosed;

            _findDialog = null;
            _findVm = null;
        }
    }
}
