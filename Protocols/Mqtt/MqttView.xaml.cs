using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MultiSerialTool.Models.Localization;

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

        private void ServerItem_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (DataContext is MqttViewModel vm &&
                sender is ListBoxItem { DataContext: MqttServerInfo server })
            {
                e.Handled = true;
                _ = vm.ToggleConnectAsync(server);
            }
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

        private void AddDevice_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not MqttViewModel vm)
                return;

            var menu = new ContextMenu
            {
                PlacementTarget = (UIElement)sender,
                Placement = PlacementMode.Bottom
            };

            var manual = new MenuItem { Header = Loc.T("新增指定设备") };
            manual.Click += (_, _) => vm.AddManualDevice();
            var replay = new MenuItem { Header = Loc.T("新增回放设备") };
            replay.Click += (_, _) => vm.AddReplayDevice();

            menu.Items.Add(manual);
            menu.Items.Add(replay);
            menu.IsOpen = true;
        }

        private void DeleteDevice_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is MqttViewModel vm &&
                (sender as FrameworkElement)?.DataContext is MqttDeviceInfo device)
            {
                vm.DeleteDevice(device);
            }
        }

        private void ImportReplay_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is MqttViewModel vm &&
                (sender as FrameworkElement)?.DataContext is MqttDeviceInfo device)
            {
                vm.OpenReplayWindow(device);
            }
        }
    }
}
