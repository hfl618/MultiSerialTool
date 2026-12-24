using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace MultiSerialTool.Protocols.Mqtt
{
    /// <summary>
    /// MQTT 快捷命令侧边栏：布局与交互与串口 SidePaneView 一致。
    /// DataContext 继承自 MqttWorkspaceView，为 MqttWorkspaceViewModel。
    /// </summary>
    public partial class MqttSidePaneView : System.Windows.Controls.UserControl
    {
        public MqttSidePaneView()
        {
            InitializeComponent();
        }

        private void Row_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is MqttWorkspaceViewModel vm &&
                sender is FrameworkElement row &&
                row.DataContext is MqttCommandRule command)
            {
                vm.Rules.SelectedCommand = command;
            }
        }

        private void Row_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is MqttWorkspaceViewModel vm &&
                sender is FrameworkElement row &&
                row.DataContext is MqttCommandRule command)
            {
                vm.Rules.SelectedCommand = command;
            }
        }

        private void PaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (DataContext is MqttWorkspaceViewModel vm && sender is FrameworkElement splitter)
            {
                double width = splitter.Parent is FrameworkElement parent
                    ? parent.ActualWidth
                    : vm.SidePaneWidth;
                vm.SidePaneWidth = width;
            }
        }
    }
}
