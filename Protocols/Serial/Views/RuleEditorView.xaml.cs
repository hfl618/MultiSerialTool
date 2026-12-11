namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// 规则页视图：DataContext 由 XAML 绑定到 SerialWorkspaceViewModel.RuleEditor
/// （单一实例，随工作区 VM 生命周期），设计时为 null，不再自建带文件 IO 的 VM。
/// </summary>
public partial class RuleEditorView : System.Windows.Controls.UserControl
{
    public RuleEditorView()
    {
        InitializeComponent();
    }

    /// <summary>单元格编辑结束：通知 VM 调度防抖保存</summary>
    private void AutoReplyGrid_CellEditEnding(object sender,
                                              System.Windows.Controls.DataGridCellEditEndingEventArgs e)
    {
        if (DataContext is RuleEditorViewModel vm && e.EditAction == System.Windows.Controls.DataGridEditAction.Commit)
            vm.NotifyEdited();
    }

    /// <summary>打开导出历史列表（每次实时写入的时间、行数与字节数）</summary>
    private void BtnExportHistory_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var window = new MultiSerialTool.Views.ExportHistoryWindow
        {
            Owner = System.Windows.Window.GetWindow(this)
        };
        window.ShowDialog();
    }

    /// <summary>打开导入回放：按记录文件的时间戳重放当前设备的数据</summary>
    private void BtnReplay_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not RuleEditorViewModel vm
            || vm.CurrentDevice is not { } device
            || vm.Workspace is not { } workspace)
            return;

        // 同一设备只保留一个回放窗口，重复点击激活已有窗口
        var existing = System.Windows.Application.Current.Windows
            .OfType<MultiSerialTool.Views.ReplayWindow>()
            .FirstOrDefault(window => window.Matches(workspace, device));
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        var owner = System.Windows.Window.GetWindow(this);
        var replay = new MultiSerialTool.Views.ReplayWindow(workspace, device)
        {
            Owner = owner
        };
        // 关闭子窗口后把前台交还主界面，避免主窗口被其他程序压到后面
        replay.Closed += (_, _) => owner?.Activate();
        replay.Show();
    }
}
