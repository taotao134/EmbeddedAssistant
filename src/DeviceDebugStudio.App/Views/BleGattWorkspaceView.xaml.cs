using System.Windows;
using System.Windows.Controls;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Infrastructure.Transports;

namespace DeviceDebugStudio.App.Views;

/// <summary>
/// 蓝牙 BLE GATT 服务浏览与特征值 UUID 配置视图。
/// </summary>
public partial class BleGattWorkspaceView : UserControl
{
    /// <summary>
    /// 初始化 BLE GATT 工作区控件。
    /// </summary>
    public BleGattWorkspaceView()
    {
        InitializeComponent();
    }

    private void OnGattTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        switch (e.NewValue)
        {
            case BleGattServiceInfo service:
                viewModel.BleServiceUuid = service.Uuid.ToString();
                break;
            case BleGattCharacteristicInfo characteristic:
                if (characteristic.Properties.Contains("读", StringComparison.Ordinal))
                {
                    viewModel.BleReadUuid = characteristic.Uuid.ToString();
                }
                if (characteristic.Properties.Contains("写", StringComparison.Ordinal))
                {
                    viewModel.BleWriteUuid = characteristic.Uuid.ToString();
                }
                if (characteristic.Properties.Contains("通知", StringComparison.Ordinal) || characteristic.Properties.Contains("指示", StringComparison.Ordinal))
                {
                    viewModel.BleNotifyUuid = characteristic.Uuid.ToString();
                }
                break;
        }
    }
}
