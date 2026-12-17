using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Terminal;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Persistence;
using Microsoft.Win32;

namespace DeviceDebugStudio.App;

public partial class MainWindow
{
    private const int PlainTextBlockTargetCharacters = 8_000;
    private const int PlainTextMaxRetainedCharacters = 400_000;
    private const int PlainTextTrimTargetCharacters = 300_000;

    private static readonly Brush ErrorHighlightForegroundBrush = Brushes.White;
    private static readonly Brush ErrorHighlightBackgroundBrush = CreateFrozenBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
    private static readonly Brush WarnHighlightForegroundBrush = Brushes.White;
    private static readonly Brush WarnHighlightBackgroundBrush = CreateFrozenBrush(Color.FromRgb(0xB4, 0x53, 0x09));

    private readonly Queue<(Paragraph Block, int CharacterCount)> _terminalPlainBlocks = new();
    private Regex? _errorHighlightRegex;
    private Regex? _warnHighlightRegex;
    private Paragraph? _currentPlainBlock;
    private int _currentPlainBlockCharacterCount;
    private int _terminalPlainTextCharacterCount;
    private int _plainTextMatchCursor = -1;

    private readonly record struct TerminalPlainEntry(
        string Text,
        string Prefix,
        string Body,
        PacketDirection Direction,
        bool IsSeparator);

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        SolidColorBrush brush = new(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 依据设置中的错误与警告关键词列表预编译正则表达式，减少逐条渲染开销。
    /// </summary>
    private void RebuildHighlightMatchers()
    {
        _errorHighlightRegex = CompileHighlightRegex(_viewModel.GetErrorHighlightWords());
        _warnHighlightRegex = CompileHighlightRegex(_viewModel.GetWarnHighlightWords());
    }

    private static Regex? CompileHighlightRegex(string[] keywords)
    {
        if (keywords.Length == 0)
        {
            return null;
        }

        string pattern = string.Join("|", keywords.Select(Regex.Escape));
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }

    private void OnHighlightSettingsChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(OnHighlightSettingsChanged));
            return;
        }

        RebuildHighlightMatchers();
        if (TerminalPlainTextBox.IsVisible)
        {
            RebuildTerminalPlainText();
        }
    }

    private void OnRecordsAppended(int count)
    {
        if (TerminalPlainTextBox.IsVisible) AppendTerminalPlainText(count);
        if (ReferenceEquals(TerminalDisplayTabs.SelectedItem, AnsiTerminalTab))
        {
            RefreshAnsiTerminal();
        }

        if (!_viewModel.AutoScroll)
        {
            return;
        }

        // 跟随底部且无选区时直接回底；其余情况（已暂停跟随 / 选区挡住了滚动）计入新消息由角标提示。
        if (_terminalFollowTail && IsTerminalViewSelectionEmpty())
        {
            QueueTerminalAutoScroll();
            return;
        }

        _terminalPendingNewCount += count;
        UpdateTerminalNewMessageBadge();
    }

    private void OnTerminalDisplaySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, TerminalDisplayTabs) || !_viewModel.AutoScroll)
        {
            if (ReferenceEquals(e.Source, TerminalDisplayTabs)
                && ReferenceEquals(TerminalDisplayTabs.SelectedItem, AnsiTerminalTab))
            {
                RefreshAnsiTerminal(force: true);
            }
            return;
        }

        if (ReferenceEquals(TerminalDisplayTabs.SelectedItem, AnsiTerminalTab))
        {
            RefreshAnsiTerminal(force: true);
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() =>
                {
                    if (!_closing && ReferenceEquals(TerminalDisplayTabs.SelectedItem, AnsiTerminalTab))
                    {
                        AnsiTerminalBox.Focus();
                    }
                }));
        }
        QueueTerminalAutoScroll();
    }

    /// <summary>
    /// 排队把当前终端视图滚到底部。
    /// </summary>
    private void QueueTerminalAutoScroll()
    {
        if (!_viewModel.AutoScroll || !_terminalFollowTail)
        {
            return;
        }

        int generation = ++_terminalAutoScrollGeneration;
        Action scrollAction = () =>
        {
            if (generation != _terminalAutoScrollGeneration || !_viewModel.AutoScroll || !_terminalFollowTail)
            {
                return;
            }

            if (TerminalDisplayTabs.SelectedItem == TerminalTableTab && TerminalList.Items.Count > 0)
            {
                ScrollViewer? viewer = FindVisualChild<ScrollViewer>(TerminalList);
                if (viewer is not null)
                {
                    viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
                }
            }
            else if (TerminalDisplayTabs.SelectedItem == TerminalPlainTextTab)
            {
                if (!TerminalPlainTextBox.Selection.IsEmpty)
                {
                    return;
                }
                TerminalPlainTextBox.CaretPosition = TerminalPlainTextBox.Document.ContentEnd;
                TerminalPlainTextBox.ScrollToEnd();
            }
            else if (TerminalDisplayTabs.SelectedItem == AnsiTerminalTab)
            {
                if (!AnsiTerminalBox.Selection.IsEmpty)
                {
                    return;
                }
                AnsiTerminalBox.CaretPosition = AnsiTerminalBox.Document.ContentEnd;
                AnsiTerminalBox.ScrollToEnd();
            }
            else
            {
                return;
            }

            // 已经贴底时不会再触发 ScrollChanged，这里显式收尾，避免角标残留。
            ResumeTerminalTailFollowing();
        };
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, scrollAction);
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, scrollAction);
    }

    private void ResumeTerminalTailFollowing()
    {
        _terminalFollowTail = true;
        _terminalPendingNewCount = 0;
        UpdateTerminalNewMessageBadge();
    }

    private void PauseTerminalTailFollowing()
    {
        if (!_terminalFollowTail)
        {
            UpdateTerminalNewMessageBadge();
            return;
        }

        _terminalFollowTail = false;
        _terminalPendingNewCount = 0;
        UpdateTerminalNewMessageBadge();
    }

    private void UpdateTerminalNewMessageBadge()
    {
        if (TerminalNewMessageBadge is null || TerminalNewMessageBadgeText is null)
        {
            return;
        }

        bool visible = _viewModel.AutoScroll && (!_terminalFollowTail || _terminalPendingNewCount > 0);
        TerminalNewMessageBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            TerminalNewMessageBadgeText.Text = _terminalPendingNewCount > 0
                ? $"↓ {_terminalPendingNewCount:N0} 条新消息"
                : "↓ 回到底部";
        }
    }

    private void UpdateTerminalFollowState(ScrollChangedEventArgs e)
    {
        double previousOffset = e.VerticalOffset - e.VerticalChange;
        double previousExtent = e.ExtentHeight - e.ExtentHeightChange;
        double previousViewport = e.ViewportHeight - e.ViewportHeightChange;
        bool wasAtEndBefore = previousOffset + previousViewport >= previousExtent - TerminalScrollEndTolerance;
        bool isAtEndNow = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - TerminalScrollEndTolerance;

        if (isAtEndNow)
        {
            if (!wasAtEndBefore)
            {
                ResumeTerminalTailFollowing();
            }
            return;
        }

        if (Math.Abs(e.VerticalChange) < 0.01 && wasAtEndBefore)
        {
            QueueTerminalAutoScroll();
            return;
        }

        PauseTerminalTailFollowing();
    }

    private bool IsTerminalViewSelectionEmpty()
    {
        if (ReferenceEquals(TerminalDisplayTabs.SelectedItem, AnsiTerminalTab))
        {
            return AnsiTerminalBox.Selection.IsEmpty;
        }

        return ReferenceEquals(TerminalDisplayTabs.SelectedItem, TerminalPlainTextTab)
            ? TerminalPlainTextBox.Selection.IsEmpty
            : true;
    }

    private void OnTerminalTextScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer)
        {
            UpdateTerminalFollowState(e);
        }
    }

    private void OnTerminalNewMessageBadgeClick(object sender, RoutedEventArgs e)
    {
        if (!TerminalPlainTextBox.Selection.IsEmpty)
        {
            TerminalPlainTextBox.Selection.Select(
                TerminalPlainTextBox.Document.ContentEnd,
                TerminalPlainTextBox.Document.ContentEnd);
        }
        if (!AnsiTerminalBox.Selection.IsEmpty)
        {
            AnsiTerminalBox.Selection.Select(
                AnsiTerminalBox.Document.ContentEnd,
                AnsiTerminalBox.Document.ContentEnd);
        }

        ResumeTerminalTailFollowing();
        QueueTerminalAutoScroll();
    }

    private void OnTerminalListSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTerminalColumnWidths();

    private void OnTerminalListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer)
        {
            UpdateTerminalFollowState(e);
        }

        double viewportWidth = GetTerminalViewportWidth();
        if (viewportWidth > 0 && Math.Abs(viewportWidth - _terminalViewportWidth) > 0.1)
        {
            UpdateTerminalColumnWidths(viewportWidth);
        }
    }

    private void OnFrameListSizeChanged(object sender, SizeChangedEventArgs e) => UpdateFrameColumnWidths();

    private void OnFrameListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        double viewportWidth = GetFrameViewportWidth();
        if (viewportWidth > 0 && Math.Abs(viewportWidth - _frameViewportWidth) > 0.1)
        {
            UpdateFrameColumnWidths(viewportWidth);
        }
    }

    private void OnFrameColumnHeaderDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (e.OriginalSource is not Thumb thumb
            || FindVisualParent<GridViewColumnHeader>(thumb)?.Column is not GridViewColumn column
            || !TryGetFrameColumnMinimumWidth(column, out double minimumWidth))
        {
            return;
        }

        _frameColumnDragActive = true;
        double timeMinimumWidth = GetFrameColumnMinimumWidth(FrameTimeColumn);
        double lengthMinimumWidth = GetFrameColumnMinimumWidth(FrameLengthColumn);
        double hexMinimumWidth = GetFrameColumnMinimumWidth(FrameHexColumn);
        double summaryMinimumWidth = FrameSummaryColumnMinWidth;
        FrameTimeColumn.Width = Math.Max(timeMinimumWidth, FrameTimeColumn.ActualWidth);
        FrameLengthColumn.Width = Math.Max(lengthMinimumWidth, FrameLengthColumn.ActualWidth);
        FrameHexColumn.Width = Math.Max(hexMinimumWidth, FrameHexColumn.ActualWidth);
        FrameSummaryColumn.Width = Math.Max(summaryMinimumWidth, FrameSummaryColumn.ActualWidth);

        double viewportWidth = GetFrameViewportWidth();
        double otherWidth = FrameTimeColumn.Width
            + FrameLengthColumn.Width
            + FrameHexColumn.Width
            + FrameSummaryColumn.Width
            - column.Width;
        double reservedMinimum = ReferenceEquals(column, FrameSummaryColumn) ? 0 : summaryMinimumWidth;
        double currentWidth = column.Width > 0 ? column.Width : column.ActualWidth;
        double maximumWidth = Math.Max(minimumWidth, viewportWidth - otherWidth - reservedMinimum);
        column.Width = Math.Clamp(currentWidth + e.HorizontalChange, minimumWidth, maximumWidth);
        FitFrameSummaryColumn(viewportWidth);
    }

    private void OnFrameColumnHeaderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_frameColumnDragActive)
        {
            return;
        }

        _frameColumnDragActive = false;
        FitFrameSummaryColumn(GetFrameViewportWidth());
        _viewModel.SaveFrameColumnWidths(
            FrameTimeColumn.Width,
            FrameLengthColumn.Width,
            FrameHexColumn.Width,
            FrameSummaryColumn.Width);
    }

    private bool TryGetFrameColumnMinimumWidth(GridViewColumn column, out double minimumWidth)
    {
        minimumWidth = GetFrameColumnMinimumWidth(column);
        return minimumWidth > 0;
    }

    private double GetFrameColumnMinimumWidth(GridViewColumn column) =>
        ReferenceEquals(column, FrameTimeColumn)
            ? GetFrameTextMinimumWidth("时间", item => item.TimeText, FrameTimeColumnMinWidth)
            : ReferenceEquals(column, FrameLengthColumn)
                ? GetFrameTextMinimumWidth("字节", item => item.Length.ToString(), FrameLengthColumnMinWidth)
                : ReferenceEquals(column, FrameHexColumn)
                    ? FrameHexColumnMinWidth
                    : ReferenceEquals(column, FrameSummaryColumn)
                        ? GetFrameTextMinimumWidth("字段 / 解析", item => item.Summary, FrameSummaryColumnMinWidth)
                        : 0;

    private double GetFrameTextMinimumWidth(
        string header,
        Func<FrameRecordItem, string> valueSelector,
        double hardMinimumWidth)
    {
        int maximumLength = header.Length;
        int firstIndex = Math.Max(0, _viewModel.FrameRecords.Count - 64);
        for (int index = firstIndex; index < _viewModel.FrameRecords.Count; index++)
        {
            maximumLength = Math.Max(maximumLength, valueSelector(_viewModel.FrameRecords[index]).Length);
        }

        double characterWidth = Math.Max(6, _viewModel.TerminalFontSize * 0.62);
        return Math.Max(hardMinimumWidth, Math.Min(520, maximumLength * characterWidth + 16));
    }

    private void OnTerminalColumnHeaderDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (e.OriginalSource is not Thumb thumb
            || FindVisualParent<GridViewColumnHeader>(thumb)?.Column is not GridViewColumn column
            || !TryGetTerminalColumnMinimumWidth(column, out double minimumWidth))
        {
            return;
        }

        _terminalColumnDragActive = true;
        double timeMinimumWidth = GetTerminalColumnMinimumWidth(TerminalTimeColumn);
        double directionMinimumWidth = GetTerminalColumnMinimumWidth(TerminalDirectionColumn);
        double endpointMinimumWidth = GetTerminalColumnMinimumWidth(TerminalEndpointColumn);
        double sizeMinimumWidth = GetTerminalColumnMinimumWidth(TerminalSizeColumn);
        TerminalTimeColumn.Width = Math.Max(timeMinimumWidth, TerminalTimeColumn.ActualWidth);
        TerminalDirectionColumn.Width = Math.Max(directionMinimumWidth, TerminalDirectionColumn.ActualWidth);
        TerminalEndpointColumn.Width = Math.Max(endpointMinimumWidth, TerminalEndpointColumn.ActualWidth);
        TerminalSizeColumn.Width = Math.Max(sizeMinimumWidth, TerminalSizeColumn.ActualWidth);

        double viewportWidth = GetTerminalViewportWidth();
        double otherMetadataWidth = TerminalTimeColumn.Width
            + TerminalDirectionColumn.Width
            + TerminalEndpointColumn.Width
            + TerminalSizeColumn.Width
            - column.Width;
        double maximumWidth = Math.Max(
            minimumWidth,
            viewportWidth - TerminalContentColumnMinWidth - otherMetadataWidth);
        column.Width = Math.Clamp(column.ActualWidth, minimumWidth, maximumWidth);
        FitTerminalContentColumn(viewportWidth);
    }

    private void OnTerminalColumnHeaderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_terminalColumnDragActive)
        {
            return;
        }

        _terminalColumnDragActive = false;
        FitTerminalContentColumn(GetTerminalViewportWidth());
        _viewModel.SaveTerminalColumnWidths(
            TerminalTimeColumn.Width,
            TerminalDirectionColumn.Width,
            TerminalEndpointColumn.Width,
            TerminalSizeColumn.Width,
            TerminalContentColumn.Width);
    }

    private bool TryGetTerminalColumnMinimumWidth(GridViewColumn column, out double minimumWidth)
    {
        minimumWidth = GetTerminalColumnMinimumWidth(column);
        return minimumWidth > 0;
    }

    private double GetTerminalColumnMinimumWidth(GridViewColumn column) =>
        ReferenceEquals(column, TerminalTimeColumn)
            ? GetTerminalTextMinimumWidth("时间", item => item.TimeText, TerminalTimeColumnMinWidth)
            : ReferenceEquals(column, TerminalDirectionColumn)
                ? GetTerminalTextMinimumWidth("方向", item => item.DirectionText, TerminalDirectionColumnMinWidth)
                : ReferenceEquals(column, TerminalEndpointColumn)
                    ? GetTerminalTextMinimumWidth("端点", item => item.Endpoint, TerminalEndpointColumnMinWidth)
                    : ReferenceEquals(column, TerminalSizeColumn)
                        ? GetTerminalTextMinimumWidth("字节", item => item.Size.ToString(), TerminalSizeColumnMinWidth)
                        : 0;

    private double GetTerminalTextMinimumWidth(
        string header,
        Func<TerminalRecordItem, string> valueSelector,
        double hardMinimumWidth)
    {
        int maximumLength = header.Length;
        int firstIndex = Math.Max(0, _viewModel.VisibleRecords.Count - 64);
        for (int index = firstIndex; index < _viewModel.VisibleRecords.Count; index++)
        {
            maximumLength = Math.Max(maximumLength, valueSelector(_viewModel.VisibleRecords[index]).Length);
        }

        double characterWidth = Math.Max(6, _viewModel.TerminalFontSize * 0.62);
        return Math.Max(hardMinimumWidth, Math.Min(260, maximumLength * characterWidth + 16));
    }

    private void AppendTerminalPlainText(int count)
    {
        int actualCount = Math.Min(Math.Max(0, count), _viewModel.VisibleRecords.Count);
        if (actualCount == 0)
        {
            return;
        }

        int start = _viewModel.VisibleRecords.Count - actualCount;
        if (actualCount > 5000)
        {
            RebuildTerminalPlainText();
            return;
        }

        AppendTerminalPlainTextEntries(BuildTerminalPlainTextEntries(start, actualCount));
        TrimHeadPlainTextBlocksIfNeeded();
    }

    /// <summary>
    /// 当连续文本总字符数超过保留阈值时，仅从头部移除最旧分块以保持流畅。
    /// </summary>
    private void TrimHeadPlainTextBlocksIfNeeded()
    {
        if (_terminalPlainTextCharacterCount <= PlainTextMaxRetainedCharacters)
        {
            return;
        }

        while (_terminalPlainBlocks.Count > 1 && _terminalPlainTextCharacterCount > PlainTextTrimTargetCharacters)
        {
            (Paragraph oldBlock, int charCount) = _terminalPlainBlocks.Dequeue();
            TerminalPlainTextBox.Document.Blocks.Remove(oldBlock);
            _terminalPlainTextCharacterCount = Math.Max(0, _terminalPlainTextCharacterCount - charCount);
        }
    }

    private void OnTerminalPlainTextSelectionChanged(object sender, RoutedEventArgs e)
    {
        bool hasSelection = !TerminalPlainTextBox.Selection.IsEmpty;
        bool selectionWasCleared = _terminalPlainTextHadSelection && !hasSelection;
        _terminalPlainTextHadSelection = hasSelection;
        if (selectionWasCleared && _viewModel.AutoScroll)
        {
            QueueTerminalAutoScroll();
        }
    }

    private async void OnAnsiTerminalPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        e.Handled = true;
        if (e.Text.Any(char.IsControl))
        {
            return;
        }

        await _viewModel.SendAnsiTerminalTextAsync(e.Text);
    }

    private async void OnAnsiTerminalPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C
            && (Keyboard.Modifiers & ModifierKeys.Control) != 0
            && !AnsiTerminalBox.Selection.IsEmpty)
        {
            return;
        }

        if (e.Key == Key.V
            && (Keyboard.Modifiers & ModifierKeys.Control) != 0
            && Clipboard.ContainsText())
        {
            e.Handled = true;
            await _viewModel.SendAnsiTerminalTextAsync(Clipboard.GetText());
            return;
        }

        byte[]? payload = BuildAnsiTerminalKeyPayload(e.Key, Keyboard.Modifiers);
        if (payload is null)
        {
            return;
        }

        e.Handled = true;
        await _viewModel.SendAnsiTerminalBytesAsync(payload);
    }

    private void OnAnsiTerminalSelectionChanged(object sender, RoutedEventArgs e)
    {
        bool hasSelection = !AnsiTerminalBox.Selection.IsEmpty;
        bool selectionWasCleared = _ansiTerminalHadSelection && !hasSelection;
        _ansiTerminalHadSelection = hasSelection;
        if (selectionWasCleared && _ansiTerminalRenderPending)
        {
            RefreshAnsiTerminal(force: true);
        }

        if (selectionWasCleared && _viewModel.AutoScroll)
        {
            QueueTerminalAutoScroll();
        }
    }

    private void OnAnsiTerminalReset()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(OnAnsiTerminalReset));
            return;
        }

        _ansiTerminalRenderedVersion = -1;
        _ansiTerminalRenderPending = false;
        RefreshAnsiTerminal(force: true);
    }

    private void OnSelectAllAnsiTerminalTextClick(object sender, RoutedEventArgs e)
    {
        AnsiTerminalBox.Focus();
        AnsiTerminalBox.SelectAll();
    }

    private void RefreshAnsiTerminal(bool force = false)
    {
        if (!force && _viewModel.AnsiTerminal.Version == _ansiTerminalRenderedVersion) return;
        AnsiTerminalSnapshot snapshot = _viewModel.AnsiTerminal.GetSnapshot();
        if (!force && snapshot.Version == _ansiTerminalRenderedVersion)
        {
            return;
        }

        if (!force && !AnsiTerminalBox.Selection.IsEmpty)
        {
            _ansiTerminalRenderPending = true;
            return;
        }

        ScrollViewer? previousViewer = FindVisualChild<ScrollViewer>(AnsiTerminalBox);
        double previousOffset = previousViewer?.VerticalOffset ?? 0;
        bool wasAtEnd = previousViewer is null || IsTerminalViewerAtEnd(previousViewer);
        FlowDocument document = AnsiTerminalBox.Document;
        document.Blocks.Clear();
        Paragraph paragraph = new() { Margin = new Thickness(0) };
        document.Blocks.Add(paragraph);
        Brush defaultForeground = (Brush)FindResource("TerminalTextBrush");
        Brush defaultBackground = (Brush)FindResource("TerminalBackgroundBrush");
        for (int rowIndex = 0; rowIndex < snapshot.Lines.Count; rowIndex++)
        {
            if (rowIndex > 0)
            {
                paragraph.Inlines.Add(new LineBreak());
            }

            AppendAnsiLineRuns(
                paragraph,
                snapshot.Lines[rowIndex],
                rowIndex,
                snapshot,
                defaultForeground,
                defaultBackground);
        }

        AnsiTerminalBox.CaretPosition = document.ContentEnd;
        _ansiTerminalRenderedVersion = snapshot.Version;
        _ansiTerminalRenderPending = false;
        RestoreTerminalTextScroll(AnsiTerminalBox, previousOffset, wasAtEnd);
    }

    private static bool IsTerminalViewerAtEnd(ScrollViewer viewer) =>
        viewer.VerticalOffset >= viewer.ScrollableHeight - TerminalScrollEndTolerance;

    private void RestoreTerminalTextScroll(RichTextBox box, double offset, bool wasAtEnd)
    {
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new Action(() =>
            {
                ScrollViewer? viewer = FindVisualChild<ScrollViewer>(box);
                if (viewer is null)
                {
                    return;
                }

                if ((_viewModel.AutoScroll && _terminalFollowTail) || wasAtEnd)
                {
                    viewer.ScrollToEnd();
                }
                else
                {
                    viewer.ScrollToVerticalOffset(offset);
                }
            }));
    }

    private static void AppendAnsiLineRuns(
        Paragraph paragraph,
        AnsiTerminalLine line,
        int rowIndex,
        AnsiTerminalSnapshot snapshot,
        Brush defaultForeground,
        Brush defaultBackground)
    {
        IReadOnlyList<AnsiTerminalCell> cells = line.Cells;
        int start = 0;
        while (start < cells.Count)
        {
            bool cursor = snapshot.CursorVisible
                && snapshot.CursorRow == rowIndex
                && snapshot.CursorColumn == start;
            AnsiTerminalCell style = cells[start];
            int end = start + 1;
            while (end < cells.Count
                && HasSameAnsiStyle(cells[end], style)
                && !(snapshot.CursorVisible
                    && snapshot.CursorRow == rowIndex
                    && snapshot.CursorColumn == end))
            {
                end++;
            }

            StringBuilder text = new(end - start);
            for (int index = start; index < end; index++)
            {
                text.Append(cells[index].Character);
            }

            Run run = new(text.ToString())
            {
                FontWeight = style.Bold ? FontWeights.Bold : FontWeights.Normal
            };
            ApplyAnsiRunStyle(run, style, cursor, defaultForeground, defaultBackground);
            paragraph.Inlines.Add(run);
            start = end;
        }
    }

    private static bool HasSameAnsiStyle(AnsiTerminalCell left, AnsiTerminalCell right) =>
        left.Foreground == right.Foreground
        && left.Background == right.Background
        && left.Bold == right.Bold
        && left.Inverse == right.Inverse;

    private static void ApplyAnsiRunStyle(
        Run run,
        AnsiTerminalCell cell,
        bool cursor,
        Brush defaultForeground,
        Brush defaultBackground)
    {
        Brush foreground = ResolveAnsiBrush(cell.Foreground, defaultForeground);
        Brush? background = cell.Background == AnsiTerminalColor.Default
            ? null
            : ResolveAnsiBrush(cell.Background, defaultBackground);
        if (cell.Inverse)
        {
            Brush originalForeground = foreground;
            foreground = background ?? defaultBackground;
            background = originalForeground;
        }

        if (cursor)
        {
            foreground = Brushes.Black;
            background = Brushes.White;
        }

        run.Foreground = foreground;
        run.Background = background;
    }

    private static Brush ResolveAnsiBrush(AnsiTerminalColor color, Brush defaultBrush)
    {
        if (color == AnsiTerminalColor.Default)
        {
            return defaultBrush;
        }

        SolidColorBrush brush = new(GetAnsiColor(color));
        brush.Freeze();
        return brush;
    }

    private static Color GetAnsiColor(AnsiTerminalColor color) => color switch
    {
        AnsiTerminalColor.Black => Color.FromRgb(0x00, 0x00, 0x00),
        AnsiTerminalColor.Red => Color.FromRgb(0xCD, 0x31, 0x31),
        AnsiTerminalColor.Green => Color.FromRgb(0x0D, 0xBC, 0x79),
        AnsiTerminalColor.Yellow => Color.FromRgb(0xE5, 0xE5, 0x10),
        AnsiTerminalColor.Blue => Color.FromRgb(0x24, 0x72, 0xC8),
        AnsiTerminalColor.Magenta => Color.FromRgb(0xBC, 0x3F, 0xBC),
        AnsiTerminalColor.Cyan => Color.FromRgb(0x11, 0xA8, 0xCD),
        AnsiTerminalColor.White => Color.FromRgb(0xE5, 0xE5, 0xE5),
        AnsiTerminalColor.BrightBlack => Color.FromRgb(0x66, 0x66, 0x66),
        AnsiTerminalColor.BrightRed => Color.FromRgb(0xE7, 0x48, 0x56),
        AnsiTerminalColor.BrightGreen => Color.FromRgb(0x23, 0xD1, 0x8B),
        AnsiTerminalColor.BrightYellow => Color.FromRgb(0xF5, 0xF5, 0x43),
        AnsiTerminalColor.BrightBlue => Color.FromRgb(0x3B, 0x8E, 0xD0),
        AnsiTerminalColor.BrightMagenta => Color.FromRgb(0xD6, 0x70, 0xD6),
        AnsiTerminalColor.BrightCyan => Color.FromRgb(0x29, 0xD4, 0xE8),
        AnsiTerminalColor.BrightWhite => Color.FromRgb(0xFF, 0xFF, 0xFF),
        _ => Color.FromRgb(0xF8, 0xFA, 0xFC)
    };

    private static byte[]? BuildAnsiTerminalKeyPayload(Key key, ModifierKeys modifiers)
    {
        ModifierKeys relevantModifiers = modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);
        if ((relevantModifiers & ModifierKeys.Alt) != 0)
        {
            return null;
        }

        if ((relevantModifiers & ModifierKeys.Control) != 0)
        {
            return key switch
            {
                Key.C => [0x03],
                Key.D => [0x04],
                Key.L => [0x0C],
                Key.U => [0x15],
                Key.Z => [0x1A],
                _ => null
            };
        }

        if (key == Key.Tab && (relevantModifiers & ModifierKeys.Shift) != 0)
        {
            return [0x1B, 0x5B, 0x5A];
        }

        return key switch
        {
            Key.Enter => [0x0D],
            Key.Back => [0x7F],
            Key.Tab => [0x09],
            Key.Escape => [0x1B],
            Key.Up => [0x1B, 0x5B, 0x41],
            Key.Down => [0x1B, 0x5B, 0x42],
            Key.Right => [0x1B, 0x5B, 0x43],
            Key.Left => [0x1B, 0x5B, 0x44],
            Key.Home => [0x1B, 0x5B, 0x48],
            Key.End => [0x1B, 0x5B, 0x46],
            Key.Insert => [0x1B, 0x5B, 0x32, 0x7E],
            Key.Delete => [0x1B, 0x5B, 0x33, 0x7E],
            Key.PageUp => [0x1B, 0x5B, 0x35, 0x7E],
            Key.PageDown => [0x1B, 0x5B, 0x36, 0x7E],
            Key.F1 => [0x1B, 0x4F, 0x50],
            Key.F2 => [0x1B, 0x4F, 0x51],
            Key.F3 => [0x1B, 0x4F, 0x52],
            Key.F4 => [0x1B, 0x4F, 0x53],
            _ => null
        };
    }

    private List<TerminalPlainEntry> BuildTerminalPlainTextEntries(int start, int count)
    {
        List<TerminalPlainEntry> entries = new(count);
        int end = Math.Min(_viewModel.VisibleRecords.Count, start + count);
        for (int index = Math.Max(0, start); index < end; index++)
        {
            TerminalRecordItem item = _viewModel.VisibleRecords[index];
            TerminalPlainEntry entry = BuildTerminalPlainTextEntry(item);
            if (entry.Text.Length > 0)
            {
                entries.Add(entry);
            }
        }
        return entries;
    }

    private TerminalPlainEntry BuildTerminalPlainTextEntry(TerminalRecordItem item)
    {
        if (IsConnectionStatusRecord(item))
        {
            return new TerminalPlainEntry(string.Empty, string.Empty, string.Empty, item.Direction, false);
        }

        if (item.IsSeparator)
        {
            string line = _viewModel.BuildTerminalSeparatorLine(item.SeparatorGapMilliseconds) + Environment.NewLine;
            return new TerminalPlainEntry(line, string.Empty, line, item.Direction, true);
        }

        string direction = item.Direction switch
        {
            PacketDirection.Send => "发→◇",
            PacketDirection.Receive => "收←◆",
            _ => item.DirectionText
        };
        string prefix = $"[{item.TimeText}]{direction}";
        StringBuilder bodyBuilder = new(item.Content.Length + 8);
        string content = item.GetContinuousTextContent(_viewModel.ReceiveAsHex);
        AppendAlignedContinuousContent(bodyBuilder, content, prefix);
        if (!content.EndsWith('\r') && !content.EndsWith('\n'))
        {
            bodyBuilder.AppendLine();
        }
        string body = bodyBuilder.ToString();
        return new TerminalPlainEntry(prefix + body, prefix, body, item.Direction, false);
    }

    private string FormatTerminalPlainTextRecord(TerminalRecordItem item) =>
        BuildTerminalPlainTextEntry(item).Text;

    private void AppendTerminalPlainTextEntries(IEnumerable<TerminalPlainEntry> entries)
    {
        Paragraph paragraph = EnsureCurrentPlainTextBlock();
        Brush terminalBrush = (Brush)FindResource("TerminalTextBrush");
        Brush separatorBrush = (Brush)FindResource("TerminalSeparatorBrush");
        Brush sendBrush = (Brush)FindResource("SendBrush");
        Brush receiveBrush = (Brush)FindResource("ReceiveBrush");
        Brush mutedBrush = (Brush)FindResource("MutedTextBrush");
        bool colorizeDirections = _viewModel.TerminalDirectionColoringEnabled;

        StringBuilder bufferedText = new();
        Brush? bufferedForeground = null;
        Brush? bufferedBackground = null;

        void FlushBuffer()
        {
            if (bufferedText.Length == 0 || bufferedForeground is null)
            {
                return;
            }

            string chunk = bufferedText.ToString();
            Run run = new(chunk) { Foreground = bufferedForeground };
            if (bufferedBackground is not null)
            {
                run.Background = bufferedBackground;
            }
            paragraph.Inlines.Add(run);
            _currentPlainBlockCharacterCount += chunk.Length;
            _terminalPlainTextCharacterCount += chunk.Length;
            bufferedText.Clear();
        }

        void AppendSegment(string segment, Brush foreground, Brush? background = null)
        {
            if (segment.Length == 0)
            {
                return;
            }

            if (bufferedText.Length > 0
                && (!ReferenceEquals(bufferedForeground, foreground) || !ReferenceEquals(bufferedBackground, background)))
            {
                FlushBuffer();
            }

            bufferedForeground = foreground;
            bufferedBackground = background;
            bufferedText.Append(segment);
        }

        foreach (TerminalPlainEntry entry in entries)
        {
            if (_currentPlainBlockCharacterCount >= PlainTextBlockTargetCharacters)
            {
                FlushBuffer();
                paragraph = StartNextPlainTextBlock();
            }

            if (entry.IsSeparator)
            {
                AppendSegment(entry.Text, separatorBrush);
                continue;
            }

            if (entry.Direction == PacketDirection.Error
                || (_errorHighlightRegex is not null && _errorHighlightRegex.IsMatch(entry.Text)))
            {
                AppendSegment(entry.Text, ErrorHighlightForegroundBrush, ErrorHighlightBackgroundBrush);
                continue;
            }

            if (_warnHighlightRegex is not null && _warnHighlightRegex.IsMatch(entry.Text))
            {
                AppendSegment(entry.Text, WarnHighlightForegroundBrush, WarnHighlightBackgroundBrush);
                continue;
            }

            if (!colorizeDirections)
            {
                AppendSegment(entry.Text, terminalBrush);
                continue;
            }

            switch (entry.Direction)
            {
                case PacketDirection.Send:
                    AppendSegment(entry.Text, sendBrush);
                    break;
                case PacketDirection.Receive:
                    AppendSegment(entry.Prefix, receiveBrush);
                    AppendSegment(entry.Body, terminalBrush);
                    break;
                case PacketDirection.Information:
                    AppendSegment(entry.Text, mutedBrush);
                    break;
                default:
                    AppendSegment(entry.Text, terminalBrush);
                    break;
            }
        }

        FlushBuffer();
        if (_currentPlainBlock is not null && _terminalPlainBlocks.Count > 0)
        {
            // 同步更新队列尾部块的最新字符数，确保头部裁剪统计准确。
            SyncCurrentPlainBlockCharacterCount();
        }
    }

    private Paragraph EnsureCurrentPlainTextBlock()
    {
        if (_currentPlainBlock is not null
            && ReferenceEquals(_currentPlainBlock.Parent, TerminalPlainTextBox.Document))
        {
            return _currentPlainBlock;
        }

        return StartNextPlainTextBlock();
    }

    private Paragraph StartNextPlainTextBlock()
    {
        SyncCurrentPlainBlockCharacterCount();
        Paragraph paragraph = new() { Margin = new Thickness(0) };
        TerminalPlainTextBox.Document.Blocks.Add(paragraph);
        _currentPlainBlock = paragraph;
        _currentPlainBlockCharacterCount = 0;
        _terminalPlainBlocks.Enqueue((paragraph, 0));
        return paragraph;
    }

    private void SyncCurrentPlainBlockCharacterCount()
    {
        if (_currentPlainBlock is null || _terminalPlainBlocks.Count == 0)
        {
            return;
        }

        // 只更新最新追加块记录：先转存出其他旧块再更新尾部计数，分块总数一般不超过 50 个，开销极小。
        int count = _terminalPlainBlocks.Count;
        for (int index = 0; index < count; index++)
        {
            (Paragraph block, int storedCount) = _terminalPlainBlocks.Dequeue();
            _terminalPlainBlocks.Enqueue(ReferenceEquals(block, _currentPlainBlock)
                ? (block, _currentPlainBlockCharacterCount)
                : (block, storedCount));
        }
    }

    private void ResetTerminalPlainTextDocument()
    {
        TerminalPlainTextBox.Document.Blocks.Clear();
        _terminalPlainBlocks.Clear();
        Paragraph initial = new() { Margin = new Thickness(0) };
        TerminalPlainTextBox.Document.Blocks.Add(initial);
        _currentPlainBlock = initial;
        _currentPlainBlockCharacterCount = 0;
        _terminalPlainBlocks.Enqueue((initial, 0));
        _terminalPlainTextCharacterCount = 0;
        _terminalPlainTextHadSelection = false;
        _plainTextMatchCursor = -1;
    }

    private void RebuildTerminalPlainText(int maximumCharacters = PlainTextTrimTargetCharacters)
    {
        List<TerminalPlainEntry> entries = [];
        int retainedCharacters = 0;
        for (int index = _viewModel.VisibleRecords.Count - 1; index >= 0; index--)
        {
            TerminalRecordItem item = _viewModel.VisibleRecords[index];
            TerminalPlainEntry entry = BuildTerminalPlainTextEntry(item);
            if (entry.Text.Length == 0)
            {
                continue;
            }
            if (retainedCharacters > 0 && retainedCharacters + entry.Text.Length > maximumCharacters)
            {
                break;
            }
            entries.Add(entry);
            retainedCharacters += entry.Text.Length;
        }
        entries.Reverse();
        ScrollViewer? previousViewer = FindVisualChild<ScrollViewer>(TerminalPlainTextBox);
        double previousOffset = previousViewer?.VerticalOffset ?? 0;
        bool wasAtEnd = previousViewer is null || IsTerminalViewerAtEnd(previousViewer);
        ResetTerminalPlainTextDocument();
        AppendTerminalPlainTextEntries(entries);
        RestoreTerminalTextScroll(TerminalPlainTextBox, previousOffset, wasAtEnd);
    }

    /// <summary>
    /// 在连续文本视图内定位并高亮第 N 个匹配片段，避免强行切换页签。
    /// </summary>
    private bool NavigatePlainTextMatch(string query, bool caseSensitive, int step, out int currentIndex, out int totalCount)
    {
        currentIndex = 0;
        totalCount = 0;
        if (string.IsNullOrEmpty(query))
        {
            _plainTextMatchCursor = -1;
            return false;
        }

        StringComparison comparison = caseSensitive
            ? StringComparison.CurrentCulture
            : StringComparison.CurrentCultureIgnoreCase;

        List<(TextPointer Start, TextPointer End)> matches = [];
        foreach (Block block in TerminalPlainTextBox.Document.Blocks)
        {
            if (block is not Paragraph paragraph)
            {
                continue;
            }

            foreach (Inline inline in paragraph.Inlines)
            {
                if (inline is not Run run)
                {
                    continue;
                }

                string runText = run.Text;
                int searchFrom = 0;
                while (searchFrom < runText.Length)
                {
                    int hit = runText.IndexOf(query, searchFrom, comparison);
                    if (hit < 0)
                    {
                        break;
                    }

                    TextPointer? start = run.ContentStart.GetPositionAtOffset(hit);
                    TextPointer? end = run.ContentStart.GetPositionAtOffset(hit + query.Length);
                    if (start is not null && end is not null)
                    {
                        matches.Add((start, end));
                    }

                    searchFrom = hit + Math.Max(1, query.Length);
                }
            }
        }

        totalCount = matches.Count;
        if (totalCount == 0)
        {
            _plainTextMatchCursor = -1;
            return false;
        }

        _plainTextMatchCursor = _plainTextMatchCursor < 0
            ? (step >= 0 ? 0 : totalCount - 1)
            : (_plainTextMatchCursor + step + totalCount) % totalCount;
        currentIndex = _plainTextMatchCursor + 1;

        (TextPointer matchStart, TextPointer matchEnd) = matches[_plainTextMatchCursor];
        TerminalPlainTextBox.Selection.Select(matchStart, matchEnd);
        if (matchStart.Parent is FrameworkContentElement element)
        {
            element.BringIntoView();
        }
        return true;
    }

    private static bool IsConnectionStatusRecord(TerminalRecordItem item) =>
        item.Direction == PacketDirection.Information
        && item.Content.Contains("连接状态：", StringComparison.Ordinal);

    private static void AppendAlignedContinuousContent(StringBuilder builder, string content, string continuationPrefix)
    {
        for (int index = 0; index < content.Length; index++)
        {
            char current = content[index];
            builder.Append(current);
            if (current == '\r' && index + 1 < content.Length && content[index + 1] == '\n')
            {
                builder.Append('\n');
                index++;
            }

            if ((current == '\r' || current == '\n') && index + 1 < content.Length)
            {
                builder.Append(continuationPrefix);
            }
        }
    }

    private void OnTerminalRecordsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset && _viewModel.VisibleRecords.Count == 0)
        {
            ResetTerminalPlainTextDocument();
            RefreshAnsiTerminal(force: true);
            ResumeTerminalTailFollowing();
        }
    }

    private void OnFrameRecordsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 帧记录批量到达时只更新集合，列宽由窗口尺寸/字体变化处理，避免每批数据触发整表布局。
    }

    private double GetTerminalViewportWidth()
    {
        ScrollContentPresenter? presenter = FindVisualChild<ScrollContentPresenter>(TerminalList);
        double viewportWidth = presenter is { ActualWidth: > 0 }
            ? presenter.ActualWidth
            : TerminalList.ActualWidth;
        return viewportWidth > 0 && double.IsFinite(viewportWidth) ? viewportWidth : 0;
    }

    private double GetFrameViewportWidth()
    {
        ScrollContentPresenter? presenter = FindVisualChild<ScrollContentPresenter>(FrameList);
        double viewportWidth = presenter is { ActualWidth: > 0 }
            ? presenter.ActualWidth
            : FrameList.ActualWidth;
        return viewportWidth > 0 && double.IsFinite(viewportWidth) ? viewportWidth : 0;
    }

    private void FitTerminalContentColumn(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        _terminalViewportWidth = viewportWidth;
        double metadataWidth = TerminalTimeColumn.Width
            + TerminalDirectionColumn.Width
            + TerminalEndpointColumn.Width
            + TerminalSizeColumn.Width;
        TerminalContentColumn.Width = Math.Max(TerminalContentColumnMinWidth, viewportWidth - metadataWidth);
    }

    private void UpdateTerminalColumnWidths(double? measuredViewportWidth = null)
    {
        double timeMinimumWidth = GetTerminalColumnMinimumWidth(TerminalTimeColumn);
        double directionMinimumWidth = GetTerminalColumnMinimumWidth(TerminalDirectionColumn);
        double endpointMinimumWidth = GetTerminalColumnMinimumWidth(TerminalEndpointColumn);
        double sizeMinimumWidth = GetTerminalColumnMinimumWidth(TerminalSizeColumn);
        double baseTimeWidth = _viewModel.TerminalTimeColumnWidth;
        double baseDirectionWidth = _viewModel.TerminalDirectionColumnWidth;
        double baseEndpointWidth = _viewModel.TerminalEndpointColumnWidth;
        double baseSizeWidth = _viewModel.TerminalSizeColumnWidth;
        double baseContentWidth = _viewModel.TerminalContentColumnWidth;
        double baseTotalWidth = baseTimeWidth
            + baseDirectionWidth
            + baseEndpointWidth
            + baseSizeWidth
            + baseContentWidth;

        double viewportWidth = measuredViewportWidth ?? GetTerminalViewportWidth();
        if (viewportWidth <= 0)
        {
            viewportWidth = baseTotalWidth;
        }
        _terminalViewportWidth = viewportWidth;

        if (_terminalColumnDragActive)
        {
            FitTerminalContentColumn(viewportWidth);
            return;
        }

        double scale = viewportWidth / baseTotalWidth;
        double timeWidth = Math.Max(timeMinimumWidth, baseTimeWidth * scale);
        double directionWidth = Math.Max(directionMinimumWidth, baseDirectionWidth * scale);
        double endpointWidth = Math.Max(endpointMinimumWidth, baseEndpointWidth * scale);
        double sizeWidth = Math.Max(sizeMinimumWidth, baseSizeWidth * scale);
        double contentWidth = Math.Max(TerminalContentColumnMinWidth, baseContentWidth * scale);

        double totalWidth = timeWidth + directionWidth + endpointWidth + sizeWidth + contentWidth;
        double overflow = Math.Max(0, totalWidth - viewportWidth);
        double contentReduction = Math.Min(overflow, contentWidth - TerminalContentColumnMinWidth);
        contentWidth -= contentReduction;
        overflow -= contentReduction;

        if (overflow > 0)
        {
            double flexibleMetadataWidth = timeWidth - timeMinimumWidth
                + directionWidth - directionMinimumWidth
                + endpointWidth - endpointMinimumWidth
                + sizeWidth - sizeMinimumWidth;
            if (flexibleMetadataWidth > 0)
            {
                double reductionRatio = Math.Min(1, overflow / flexibleMetadataWidth);
                timeWidth -= (timeWidth - timeMinimumWidth) * reductionRatio;
                directionWidth -= (directionWidth - directionMinimumWidth) * reductionRatio;
                endpointWidth -= (endpointWidth - endpointMinimumWidth) * reductionRatio;
                sizeWidth -= (sizeWidth - sizeMinimumWidth) * reductionRatio;
            }
        }

        double fittedWidth = timeWidth + directionWidth + endpointWidth + sizeWidth + contentWidth;
        contentWidth += Math.Max(0, viewportWidth - fittedWidth);

        TerminalTimeColumn.Width = timeWidth;
        TerminalDirectionColumn.Width = directionWidth;
        TerminalEndpointColumn.Width = endpointWidth;
        TerminalSizeColumn.Width = sizeWidth;
        TerminalContentColumn.Width = contentWidth;
    }

    private void FitFrameSummaryColumn(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        _frameViewportWidth = viewportWidth;
        double metadataWidth = FrameTimeColumn.Width
            + FrameLengthColumn.Width
            + FrameHexColumn.Width;
        FrameSummaryColumn.Width = Math.Max(
            FrameSummaryColumnMinWidth,
            viewportWidth - metadataWidth);
    }

    private void UpdateFrameColumnWidths(double? measuredViewportWidth = null)
    {
        double viewportWidth = measuredViewportWidth ?? GetFrameViewportWidth();
        double baseTimeWidth = _viewModel.FrameTimeColumnWidth;
        double baseLengthWidth = _viewModel.FrameLengthColumnWidth;
        double baseHexWidth = _viewModel.FrameHexColumnWidth;
        double baseSummaryWidth = _viewModel.FrameSummaryColumnWidth;
        double baseTotalWidth = baseTimeWidth + baseLengthWidth + baseHexWidth + baseSummaryWidth;
        if (viewportWidth <= 0)
        {
            viewportWidth = baseTotalWidth;
        }

        _frameViewportWidth = viewportWidth;
        if (_frameColumnDragActive)
        {
            FitFrameSummaryColumn(viewportWidth);
            return;
        }

        double timeMinimumWidth = GetFrameColumnMinimumWidth(FrameTimeColumn);
        double lengthMinimumWidth = GetFrameColumnMinimumWidth(FrameLengthColumn);
        double hexMinimumWidth = GetFrameColumnMinimumWidth(FrameHexColumn);
        double summaryMinimumWidth = FrameSummaryColumnMinWidth;
        double scale = viewportWidth / baseTotalWidth;
        double timeWidth = Math.Max(timeMinimumWidth, baseTimeWidth * scale);
        double lengthWidth = Math.Max(lengthMinimumWidth, baseLengthWidth * scale);
        double hexWidth = Math.Max(hexMinimumWidth, baseHexWidth * scale);
        double summaryWidth = Math.Max(summaryMinimumWidth, baseSummaryWidth * scale);

        double totalWidth = timeWidth + lengthWidth + hexWidth + summaryWidth;
        double overflow = Math.Max(0, totalWidth - viewportWidth);
        double summaryReduction = Math.Min(overflow, summaryWidth - summaryMinimumWidth);
        summaryWidth -= summaryReduction;
        overflow -= summaryReduction;

        if (overflow > 0)
        {
            double flexibleWidth = timeWidth - timeMinimumWidth
                + lengthWidth - lengthMinimumWidth
                + hexWidth - hexMinimumWidth;
            if (flexibleWidth > 0)
            {
                double reductionRatio = Math.Min(1, overflow / flexibleWidth);
                timeWidth -= (timeWidth - timeMinimumWidth) * reductionRatio;
                lengthWidth -= (lengthWidth - lengthMinimumWidth) * reductionRatio;
                hexWidth -= (hexWidth - hexMinimumWidth) * reductionRatio;
            }
        }

        double fittedWidth = timeWidth + lengthWidth + hexWidth + summaryWidth;
        summaryWidth += Math.Max(0, viewportWidth - fittedWidth);

        FrameTimeColumn.Width = timeWidth;
        FrameLengthColumn.Width = lengthWidth;
        FrameHexColumn.Width = hexWidth;
        FrameSummaryColumn.Width = summaryWidth;
    }

    private void OnTerminalPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        if (Keyboard.FocusedElement is TextBox textBox)
        {
            if (e.Key == Key.C && textBox.SelectionLength > 0)
            {
                return;
            }
            if (e.Key == Key.A)
            {
                return;
            }
        }

        if (e.Key == Key.A)
        {
            TerminalList.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.C)
        {
            CopySelectedTerminalRows();
            e.Handled = true;
        }
    }

    private void OnCopySelectedTerminalRowsClick(object sender, RoutedEventArgs e) => CopySelectedTerminalRows();

    private void OnSelectAllTerminalRowsClick(object sender, RoutedEventArgs e) => TerminalList.SelectAll();

    private void OnSelectAllTerminalTextClick(object sender, RoutedEventArgs e)
    {
        TerminalPlainTextBox.Focus();
        TerminalPlainTextBox.SelectAll();
    }

    private void CopySelectedTerminalRows()
    {
        List<TerminalRecordItem> items = TerminalList.SelectedItems.Cast<TerminalRecordItem>().ToList();
        if (items.Count == 0)
        {
            return;
        }

        string text = string.Join(
            Environment.NewLine,
            items.Select(item => item.IsSeparator
                ? _viewModel.BuildTerminalSeparatorLine(item.SeparatorGapMilliseconds)
                : $"{item.TimeText}\t{item.DirectionText}\t{item.Endpoint}\t{item.Size}\t{item.GetDisplayContent(_viewModel.ReceiveAsHex)}"));
        Clipboard.SetText(text);
    }

    private async void OnSaveTerminalPlainTextClick(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new()
        {
            Title = "保存连续文本",
            Filter = "文本日志 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = $"DeviceDebugStudio_Text_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            InitialDirectory = AppPaths.CaptureDirectory
        };
        if (dialog.ShowDialog(this) == true)
        {
            var records = _viewModel.VisibleRecords.ToArray();
            await Task.Run(async () =>
            {
                await using StreamWriter writer = new(dialog.FileName, false, new UTF8Encoding(false));
                foreach (var record in records) await writer.WriteAsync(FormatTerminalPlainTextRecord(record));
            });
            _viewModel.StatusText = $"连续文本已保存：{dialog.FileName}";
        }
    }

    private async void OnExportTerminalTableCsvClick(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new()
        {
            Title = "导出终端表格",
            Filter = "CSV 表格 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            FileName = $"DeviceDebugStudio_Table_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            InitialDirectory = AppPaths.CaptureDirectory
        };
        if (dialog.ShowDialog(this) == true)
        {
            await File.WriteAllTextAsync(dialog.FileName, _viewModel.ExportTerminalTableCsv(), new UTF8Encoding(true));
            _viewModel.StatusText = $"终端表格已导出：{dialog.FileName}";
        }
    }
}
