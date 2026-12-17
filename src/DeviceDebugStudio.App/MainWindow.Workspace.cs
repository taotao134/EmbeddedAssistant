using System.ComponentModel;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Terminal;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Persistence;
using DeviceDebugStudio.Infrastructure.Transports;
using DeviceDebugStudio.Infrastructure.Updates;
using Microsoft.Win32;
using ScottPlot.Plottables;
using Serilog;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App;

public partial class MainWindow
{
    private bool _focusMode, _compactSend;
    private double _sendHeight = 92;
    private string[] _highlights = ["ERROR", "WARN", "FAIL", "异常", "失败"];
    private int _matchIndex = -1;
    private string _script = "";

    private void UpdateResponsiveLayout(double width)
    {
        _isMinimumLayout = width < MinimumLayoutBreakpoint;
        _isCompactLayout = width < CompactLayoutBreakpoint;
        Tag = _isCompactLayout ? "Compact" : "Normal";
    }

    private void EnforcePanelLayout()
    {
        if (DevicePanelColumn == null || ActualWidth <= 0) return;
        double max = Math.Min(CurrentDevicePanelMaxWidth, ActualWidth - 800 - SplitterWidth);
        ApplyDevicePanel(_deviceDesiredOpen && !_focusMode && max >= CurrentDevicePanelMinWidth
            ? Math.Clamp(_devicePanelExpandedWidth.Value, CurrentDevicePanelMinWidth, max) : 0);
    }

    private void SaveStudioLayout()
    {
        var bounds = RestoreBounds;
        if (bounds.IsEmpty) return;
        _viewModel.Layout = new(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            WindowState == WindowState.Maximized, _deviceDesiredOpen, _devicePanelExpandedWidth.Value,
            _compactSend ? _sendHeight : SendRow.ActualHeight, _compactSend,
            AutoHideDevice.IsChecked == true, FrameEditorWidth.ActualWidth);
    }

    private void RestoreStudioLayout()
    {
        if (_viewModel.Layout is not { } l) return;
        Width = Math.Clamp(l.Width, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        Height = Math.Clamp(l.Height, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        Left = Math.Clamp(l.Left, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + Math.Max(0, SystemParameters.VirtualScreenWidth - Width));
        Top = Math.Clamp(l.Top, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + Math.Max(0, SystemParameters.VirtualScreenHeight - Height));
        if (l.Maximized) WindowState = WindowState.Maximized;
        _deviceDesiredOpen = l.DeviceOpen;
        AutoHideDevice.IsChecked = l.AutoHide;
        _devicePanelExpandedWidth = new(Math.Clamp(l.DeviceWidth, 150, 500));
        if (l.FrameEditorWidth > 0) FrameEditorWidth.Width = new(Math.Clamp(l.FrameEditorWidth, 155, 450));
        _sendHeight = Math.Clamp(l.SendHeight, 90, Math.Min(346, Height * 0.35));
        SetCompact(l.CompactSend);
        EnforcePanelLayout();
    }

    private void OnFocusMode(object sender, RoutedEventArgs e)
    {
        _focusMode = !_focusMode;
        ModesBar.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        if (_focusMode) ConnectionHeaderBorder.Visibility = Visibility.Collapsed;
        else ConnectionHeaderBorder.ClearValue(VisibilityProperty);
        EnforcePanelLayout();
    }

    private void OnCompactSend(object sender, RoutedEventArgs e)
    {
        if (!_compactSend) _sendHeight = Math.Max(90, SendRow.ActualHeight);
        SetCompact(!_compactSend);
    }

    private void SetCompact(bool compact)
    {
        _compactSend = compact;
        foreach (UIElement child in SendGrid.Children)
            if (Grid.GetRow(child) < 2) child.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SendRow.MinHeight = compact ? 48 : 90;
        SendRow.Height = new(compact ? 48 : _sendHeight);
        CompactButton.Content = compact ? "展开" : "折叠";
    }

    private void OnStudioKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (_focusMode && e.Key == Key.Escape))
        { OnFocusMode(sender, e); e.Handled = true; }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && TerminalToolbarGrid.IsVisible)
        { OnFind(sender, e); e.Handled = true; }
        else if (e.Key == Key.F3 && TerminalToolbarGrid.IsVisible)
        { NavigateMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1); e.Handled = true; }
    }

    private void OnFind(object sender, RoutedEventArgs e)
    {
        TerminalSearchBorder.Visibility = Visibility.Visible;
        TerminalSearchTextBox.Focus();
        TerminalSearchTextBox.SelectAll();
    }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _viewModel.SearchText = "";
            TerminalSearchBorder.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
        if (e.Key == Key.Enter)
        {
            NavigateMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
            e.Handled = true;
        }
    }

    private void NavigateMatch(int step)
    {
        int n = _viewModel.VisibleRecords.Count;
        if (n == 0) return;
        _matchIndex = _matchIndex < 0 ? (step > 0 ? 0 : n - 1) : (_matchIndex + step + n) % n;
        TerminalDisplayTabs.SelectedItem = TerminalTableTab;
        TerminalList.SelectedIndex = _matchIndex;
        TerminalList.ScrollIntoView(TerminalList.SelectedItem);
        _viewModel.StatusText = $"匹配 {_matchIndex + 1} / {n}";
    }

    private void FilterUpdated()
    {
        _matchIndex = -1;
        if (TerminalPlainTextBox.IsVisible) RebuildTerminalPlainText();
    }

    private void OnPlainVisibility(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue && _viewModel.VisibleRecords.Count > 0) RebuildTerminalPlainText();
    }
    private void OnFramesVisibility(object sender, DependencyPropertyChangedEventArgs e) => _viewModel.FramesVisible = (bool)e.NewValue;
    private void OnAnsiVisibility(object sender, DependencyPropertyChangedEventArgs e) => _viewModel.AnsiVisible = (bool)e.NewValue;
    private void OnRecordSelection(object sender, SelectionChangedEventArgs e)
    {
        if (TerminalList.SelectedItems.Count != 2) return;
        var a = (TerminalRecordItem)TerminalList.SelectedItems[0]!;
        var b = (TerminalRecordItem)TerminalList.SelectedItems[1]!;
        _viewModel.StatusText = $"两条记录相差 {Math.Abs((a.Timestamp - b.Timestamp).TotalMilliseconds):F3} ms";
    }

    private void OnSendKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_viewModel.CanSend) _viewModel.SendCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.None && SendTextBox.LineCount <= 1)
        {
            _viewModel.BrowseHistory(e.Key == Key.Up ? -1 : 1);
            SendTextBox.CaretIndex = SendTextBox.Text.Length;
            e.Handled = true;
        }
    }

    private void OnProfileSearch(object sender, TextChangedEventArgs e)
    {
        if (ProfilesList == null) return;
        string query = ((TextBox)sender).Text.Trim();
        ProfilesList.Items.Filter = item => item is DeviceDebugStudio.Core.Profiles.DeviceProfile p
            && p.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void OnProfileChosen(object sender, MouseButtonEventArgs e)
    {
        if (AutoHideDevice.IsChecked == true && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ProfilesList, source) != null)
        { _deviceDesiredOpen = false; EnforcePanelLayout(); }
    }

    private void UpdateFrameOptions()
    {
        string mode = _viewModel.SelectedFramingMode.ToString();
        foreach (FrameworkElement item in FrameOptions.Children)
            if (item.Tag is string name)
                item.Visibility = name == mode || name == "Delimiter" && mode == "Line" ? Visibility.Visible : Visibility.Collapsed;
    }

    private string? EditText(string title, string hint, string text, string action, bool readOnly = false)
    {
        var panel = new DockPanel { Margin = new Thickness(16) };
        var window = new Window { Owner = this, Title = title, Width = 560, Height = 350,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var help = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) };
        DockPanel.SetDock(help, Dock.Top);
        panel.Children.Add(help);
        var button = new Button { Content = action, Padding = new Thickness(16,5,16,5), Margin = new Thickness(0,12,0,0), HorizontalAlignment = HorizontalAlignment.Right };
        button.Click += (_, _) => window.DialogResult = true;
        DockPanel.SetDock(button, Dock.Bottom);
        panel.Children.Add(button);
        var editor = new TextBox { Text = text, AcceptsReturn = true, IsReadOnly = readOnly, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(editor);
        return window.ShowDialog() == true ? editor.Text : null;
    }
    private void OnPreviewPayload(object sender, RoutedEventArgs e) =>
        EditText("发送预览", "包含当前编码、换行和校验。预览不会发送数据。", _viewModel.PreviewPayload(), "关闭", true);
    private async void OnSequence(object sender, RoutedEventArgs e)
    {
        string? script = EditText("指令序列", "每行一步。TX AT 使用当前编码和换行，HEX 01 02 原样发送。WAIT 100 延时，EXPECT 1000 OK 或 EXPECTHEX 1000 AA 等待应答，超时停止。时间单位为 ms。", _script, "开始发送");
        if (script == null) return;
        _script = script;
        await _viewModel.RunSequenceAsync(script);
    }
    private void OnHighlight(object sender, RoutedEventArgs e)
    {
        if (EditText("连续文本高亮", "多个关键词用逗号分隔，留空关闭。", string.Join(",", _highlights), "应用") is not { } text) return;
        _highlights = text.Split([',','，','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        FilterUpdated();
    }
    private void OnSerialOptions(object sender, RoutedEventArgs e)
    {
        var vm = _viewModel;
        if (!vm.IsSerialWorkspace || vm.IsConnected) { vm.StatusText = "请先切换至未连接的串口"; return; }
        var stack = new StackPanel { Margin = new Thickness(16) };
        var win = new Window { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = "串口高级参数", Width = 320, SizeToContent = SizeToContent.Height, Content = stack };
        ComboBox Add(string name, Array items, object value)
        {
            stack.Children.Add(new TextBlock { Text = name });
            var box = new ComboBox { ItemsSource = items, SelectedItem = value, Margin = new Thickness(0,4,0,12) };
            stack.Children.Add(box);
            return box;
        }
        var bits = Add("数据位", new[]{5,6,7,8}, vm.DataBits);
        var parity = Add("校验位", Enum.GetValues<SerialParity>(), vm.SerialParity);
        var stop = Add("停止位", Enum.GetValues<SerialStopBits>(), vm.SerialStopBits);
        var flow = Add("流控", Enum.GetValues<SerialHandshake>(), vm.SerialHandshake);
        var ok = new Button { Content = "应用" };
        ok.Click += (_, _) => win.DialogResult = true;
        stack.Children.Add(ok);
        if (win.ShowDialog() != true) return;
        vm.DataBits = (int)bits.SelectedItem;
        vm.SerialParity = (SerialParity)parity.SelectedItem;
        vm.SerialStopBits = (SerialStopBits)stop.SelectedItem;
        vm.SerialHandshake = (SerialHandshake)flow.SelectedItem;
    }
}
