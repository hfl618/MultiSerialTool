using System.Windows;

namespace MultiSerialTool.Protocols.Mqtt
{
    /// <summary>
    /// MqttView.xaml 的交互逻辑
    /// </summary>
    public partial class MqttView : System.Windows.Controls.UserControl
    {
        public MqttView()
        {
            InitializeComponent();
        }

        private void DeviceSearchBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBox box && box.IsVisible)
            {
                box.Focus();
                box.SelectAll();
            }
        }

        private void DeviceSearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape && DataContext is MqttViewModel vm)
            {
                vm.DeviceSearchOpen = false;
                e.Handled = true;
            }
        }
    }
}
