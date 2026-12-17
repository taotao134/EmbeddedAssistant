using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeviceDebugStudio.App.ViewModels;

namespace DeviceDebugStudio.App.Views;

/// <summary>
/// 内置 PowerShell 终端工作区视图，处理交互按键、命令历史与滚动跟随。
/// </summary>
public partial class PowerShellWorkspaceView : UserControl
{
    /// <summary>
    /// 初始化 PowerShell 工作区控件。
    /// </summary>
    public PowerShellWorkspaceView()
    {
        InitializeComponent();
    }

    private async void OnPowerShellLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.PowerShell.EnsureStartedAsync();
        }
    }

    private void OnPowerShellOutputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox && textBox.SelectionLength == 0)
        {
            textBox.ScrollToEnd();
        }
    }

    private async void OnPowerShellControlPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            await HandlePowerShellControlKeyAsync(textBox, e);
        }
    }

    private async void OnPowerShellCommandPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (await HandlePowerShellControlKeyAsync(textBox, e))
        {
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await viewModel.PowerShell.ExecuteCommandCommand.ExecuteAsync(null);
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Up or Key.Down)
        {
            e.Handled = true;
            viewModel.PowerShell.NavigateHistory(e.Key == Key.Up ? -1 : 1);
        }
    }

    private async Task<bool> HandlePowerShellControlKeyAsync(TextBox textBox, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return false;
        }

        ModifierKeys modifiers = e.KeyboardDevice.Modifiers;
        if ((modifiers & ModifierKeys.Control) == 0
            || (modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
        {
            return false;
        }

        if (e.Key == Key.C)
        {
            // 选中文本时保留 WPF 复制操作，仅在无选择时发送终端取消信号。
            if (textBox.SelectionLength > 0)
            {
                return false;
            }

            e.Handled = true;
            if (ReferenceEquals(textBox, PowerShellCommandTextBox))
            {
                viewModel.PowerShell.CommandText = string.Empty;
            }

            await viewModel.PowerShell.SendControlAsync(PowerShellControlKey.Cancel);
            return true;
        }

        if (e.Key is Key.Pause or Key.Cancel)
        {
            e.Handled = true;
            await viewModel.PowerShell.SendControlAsync(PowerShellControlKey.Break);
            return true;
        }

        if (e.Key == Key.D)
        {
            if (!viewModel.PowerShell.IsBusy
                && ReferenceEquals(textBox, PowerShellCommandTextBox)
                && textBox.CaretIndex < textBox.Text.Length)
            {
                textBox.Select(textBox.CaretIndex, 1);
                textBox.SelectedText = string.Empty;
                e.Handled = true;
                return true;
            }

            e.Handled = true;
            await viewModel.PowerShell.SendControlAsync(PowerShellControlKey.EndOfFile);
            return true;
        }

        if (e.Key == Key.Z && viewModel.PowerShell.IsBusy)
        {
            e.Handled = true;
            await viewModel.PowerShell.SendControlAsync(PowerShellControlKey.Suspend);
            return true;
        }

        if (e.Key == Key.L)
        {
            e.Handled = true;
            viewModel.PowerShell.ClearCommand.Execute(null);
            return true;
        }

        if (e.Key == Key.U && ReferenceEquals(textBox, PowerShellCommandTextBox))
        {
            e.Handled = true;
            textBox.SelectAll();
            textBox.SelectedText = string.Empty;
            return true;
        }

        if (e.Key == Key.K && ReferenceEquals(textBox, PowerShellCommandTextBox))
        {
            e.Handled = true;
            int length = Math.Max(0, textBox.Text.Length - textBox.CaretIndex);
            textBox.Select(textBox.CaretIndex, length);
            textBox.SelectedText = string.Empty;
            return true;
        }

        return false;
    }
}
