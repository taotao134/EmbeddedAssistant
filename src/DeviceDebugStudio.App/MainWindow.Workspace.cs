using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DeviceDebugStudio.App.Dialogs;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Profiles;

namespace DeviceDebugStudio.App;

public partial class MainWindow
{
    private bool _focusMode, _compactSend;
    private double _sendHeight = 96;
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
        _sendHeight = Math.Clamp(l.SendHeight, 82, Math.Min(346, Height * 0.35));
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
        if (!_compactSend) _sendHeight = Math.Max(82, SendRow.ActualHeight);
        SetCompact(!_compactSend);
    }

    private void SetCompact(bool compact)
    {
        _compactSend = compact;
        // 发送选项栏位于第 0 行，折叠时仅收起该行并保留下方发送输入与按钮行
        foreach (UIElement child in SendGrid.Children)
            if (Grid.GetRow(child) == 0) child.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SendRow.MinHeight = compact ? 48 : ExpandedSendMinimum;
        SendRow.Height = new(compact ? 48 : _sendHeight);
        CompactButtonText.Text = compact ? "展开" : "折叠";
        CompactButtonIcon.Symbol = compact ? Wpf.Ui.Controls.SymbolRegular.ChevronUp20 : Wpf.Ui.Controls.SymbolRegular.ChevronDown20;
    }

    // 根据发送选项自动换行后的高度动态抬高最小高度，避免选项与输入框重叠
    private double ExpandedSendMinimum => 82 + Math.Max(0, SendOptions.ActualHeight - (double)FindResource("ToolHeight"));

    private void OnSendOptionsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_compactSend && e.HeightChanged)
            SendRow.MinHeight = ExpandedSendMinimum;
    }

    private static bool IsEditableInputFocused() =>
        Keyboard.FocusedElement is TextBox { IsReadOnly: false }
        || Keyboard.FocusedElement is RichTextBox { IsReadOnly: false };

    private void OnStudioKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (_focusMode && e.Key == Key.Escape))
        {
            OnFocusMode(sender, e);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && TerminalToolbarGrid.IsVisible)
        {
            OnFind(sender, e);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F3 && TerminalToolbarGrid.IsVisible)
        {
            NavigateMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ShowQuickCommandWindow();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.Control || IsEditableInputFocused())
        {
            return;
        }

        if (e.Key == Key.L && TerminalToolbarGrid.IsVisible)
        {
            _viewModel.ClearTerminalCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.H && TerminalToolbarGrid.IsVisible)
        {
            _viewModel.ReceiveAsHex = !_viewModel.ReceiveAsHex;
            e.Handled = true;
        }
        else if (e.Key == Key.P && TerminalToolbarGrid.IsVisible)
        {
            _viewModel.IsPaused = !_viewModel.IsPaused;
            e.Handled = true;
        }
        else if (e.Key is >= Key.D1 and <= Key.D5)
        {
            int modeIndex = e.Key - Key.D1;
            if (modeIndex >= 0 && modeIndex < _viewModel.WorkspaceModes.Count)
            {
                _viewModel.SelectedWorkspaceMode = _viewModel.WorkspaceModes[modeIndex];
                e.Handled = true;
            }
        }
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
            ClearTerminalSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            NavigateMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
            e.Handled = true;
        }
    }

    private void OnSearchPreviousClick(object sender, RoutedEventArgs e) => NavigateMatch(-1);

    private void OnSearchNextClick(object sender, RoutedEventArgs e) => NavigateMatch(1);

    private void OnClearTerminalSearchClick(object sender, RoutedEventArgs e) => ClearTerminalSearch();

    private void ClearTerminalSearch()
    {
        _viewModel.SearchText = "";
        _matchIndex = -1;
        _plainTextMatchCursor = -1;
        TerminalSearchPositionText.Text = string.Empty;
        TerminalSearchBorder.Visibility = Visibility.Collapsed;
    }

    private void NavigateMatch(int step)
    {
        string query = _viewModel.SearchText.Trim();
        if (ReferenceEquals(TerminalDisplayTabs.SelectedItem, TerminalPlainTextTab))
        {
            if (string.IsNullOrEmpty(query))
            {
                TerminalSearchPositionText.Text = string.Empty;
                return;
            }

            if (NavigatePlainTextMatch(query, _viewModel.SearchCaseSensitive, step, out int current, out int total))
            {
                TerminalSearchPositionText.Text = $"{current}/{total}";
                _viewModel.StatusText = $"匹配 {current} / {total}";
            }
            else
            {
                TerminalSearchPositionText.Text = "0/0";
                _viewModel.StatusText = "当前文本视图未找到匹配内容";
            }
            return;
        }

        int n = _viewModel.VisibleRecords.Count;
        if (n == 0)
        {
            TerminalSearchPositionText.Text = string.IsNullOrEmpty(query) ? string.Empty : "0/0";
            return;
        }

        _matchIndex = _matchIndex < 0 ? (step > 0 ? 0 : n - 1) : (_matchIndex + step + n) % n;
        TerminalDisplayTabs.SelectedItem = TerminalTableTab;
        TerminalList.SelectedIndex = _matchIndex;
        TerminalList.ScrollIntoView(TerminalList.SelectedItem);
        TerminalSearchPositionText.Text = $"{_matchIndex + 1}/{n}";
        _viewModel.StatusText = $"匹配 {_matchIndex + 1} / {n}";
    }

    private void FilterUpdated()
    {
        _matchIndex = -1;
        _plainTextMatchCursor = -1;
        TerminalSearchPositionText.Text = string.Empty;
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
        ProfilesList.Items.Filter = item => item is DeviceProfile p
            && _viewModel.GetProfileDisplayName(p).Contains(query, StringComparison.CurrentCultureIgnoreCase);
        _viewModel.RestoreFilteredSelection(ProfilesList.Items.Cast<DeviceProfile>());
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
        TextDialogWindow dialog = new(this, title, hint, text, action, readOnly);
        return dialog.ShowDialog() == true ? dialog.ResultText : null;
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
        HighlightRulesDialog dialog = new(
            this,
            _viewModel.TerminalErrorHighlightKeywords,
            _viewModel.TerminalWarnHighlightKeywords);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.ApplyHighlightKeywords(dialog.ErrorKeywords, dialog.WarnKeywords);
        }
    }

    private void OnSerialOptions(object sender, RoutedEventArgs e)
    {
        var vm = _viewModel;
        if (!vm.IsSerialWorkspace || vm.IsConnected)
        {
            vm.StatusText = "请先切换至未连接的串口";
            return;
        }

        SerialOptionsDialog dialog = new(
            this,
            vm.DataBits,
            vm.SerialParity,
            vm.SerialStopBits,
            vm.SerialHandshake);
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        vm.DataBits = dialog.SelectedDataBits;
        vm.SerialParity = dialog.SelectedParity;
        vm.SerialStopBits = dialog.SelectedStopBits;
        vm.SerialHandshake = dialog.SelectedHandshake;
    }

    private void OnOpenSendHistoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement target)
        {
            return;
        }

        ContextMenu menu = new();
        if (_viewModel.SendHistoryItems.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "暂无发送历史", IsEnabled = false });
        }
        else
        {
            foreach (string history in _viewModel.SendHistoryItems)
            {
                string preview = history.Replace("\r", "\\r").Replace("\n", "\\n");
                if (preview.Length > 48)
                {
                    preview = preview[..48] + "…";
                }

                MenuItem item = new() { Header = preview, ToolTip = history };
                item.Click += (_, _) =>
                {
                    _viewModel.ApplySendHistoryItem(history);
                    SendTextBox.Focus();
                    SendTextBox.CaretIndex = SendTextBox.Text.Length;
                };
                menu.Items.Add(item);
            }
        }

        OpenContextMenuBelow(menu, target);
    }

    private void OnOpenFramePresetMenuClick(object sender, RoutedEventArgs e) =>
        OpenContextMenuBelow(FramePresetMenu, FramePresetButton);

    private void OnFramePresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string presetKey })
        {
            _viewModel.LoadPresetFrameTemplate(presetKey);
        }
    }
}
