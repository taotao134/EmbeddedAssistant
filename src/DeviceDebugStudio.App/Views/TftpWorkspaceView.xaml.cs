using System.IO;
using System.Windows;
using System.Windows.Controls;
using DeviceDebugStudio.App.ViewModels;
using Microsoft.Win32;

namespace DeviceDebugStudio.App.Views;

/// <summary>
/// TFTP 客户端独立工作区视图，负责文件传输配置与日志交互。
/// </summary>
public partial class TftpWorkspaceView : UserControl
{
    /// <summary>
    /// 初始化 TFTP 工作区控件。
    /// </summary>
    public TftpWorkspaceView()
    {
        InitializeComponent();
    }

    private void OnTftpBrowseLocalFileClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || viewModel.TftpClient.IsBusy)
        {
            return;
        }

        string? initialDirectory = null;
        try
        {
            string configuredDirectory = viewModel.TftpClient.LocalDirectory.Trim();
            if (Directory.Exists(configuredDirectory))
            {
                initialDirectory = configuredDirectory;
            }
            else
            {
                string currentPath = viewModel.TftpClient.LocalFile.Trim();
                if (File.Exists(currentPath))
                {
                    initialDirectory = Path.GetDirectoryName(currentPath);
                }
                else if (Directory.Exists(currentPath))
                {
                    initialDirectory = currentPath;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        OpenFileDialog dialog = new()
        {
            Title = "选择 TFTP 本地文件",
            Filter = "固件文件 (*.bin;*.hex;*.srec;*.elf)|*.bin;*.hex;*.srec;*.elf|所有文件 (*.*)|*.*",
            InitialDirectory = string.IsNullOrWhiteSpace(initialDirectory) ? string.Empty : initialDirectory
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            viewModel.TftpClient.SetLocalFile(dialog.FileName);
        }
    }

    private void OnTftpLogTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox && textBox.SelectionLength == 0)
        {
            textBox.ScrollToEnd();
        }
    }
}
