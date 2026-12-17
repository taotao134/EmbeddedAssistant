using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Infrastructure.Persistence;
using Microsoft.Win32;
using Serilog;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App;

public partial class MainWindow : FluentWindow
{
    private const double MinimumLayoutBreakpoint = 1120;
    private const double CompactLayoutBreakpoint = 1280;
    private const double NormalWorkspaceMinWidth = 480;
    private const double CompactWorkspaceMinWidth = 520;
    private const double MinimumWorkspaceMinWidth = 560;
    private const double NormalDevicePanelMinWidth = 150;
    private const double MinimumDevicePanelMinWidth = 160;
    private const double NormalDevicePanelWidth = 232;
    private const double CompactDevicePanelWidth = 190;
    private const double MinimumDevicePanelWidth = 170;
    private const double SplitterWidth = 5;
    private const double TerminalTimeColumnMinWidth = 60;
    private const double TerminalDirectionColumnMinWidth = 84;
    private const double TerminalEndpointColumnMinWidth = 70;
    private const double TerminalSizeColumnMinWidth = 38;
    private const double TerminalContentColumnMinWidth = 140;

    /// <summary>判定“已到底部”的容差：文本视图单位为像素，表格视图单位为条目。</summary>
    private const double TerminalScrollEndTolerance = 2;
    private const double FrameTimeColumnMinWidth = 60;
    private const double FrameLengthColumnMinWidth = 42;
    private const double FrameHexColumnMinWidth = 100;
    private const double FrameSummaryColumnMinWidth = 110;
    private static readonly TimeSpan ViewModelShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly Duration ThemeWipeDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration ThemeRevealDuration = new(TimeSpan.FromMilliseconds(100));

    private readonly MainWindowViewModel _viewModel;
    private readonly DispatcherTimer _chartRefreshTimer;
    private bool _chartDirty;
    private bool _closing;
    private bool _closeApproved;
    private bool _deviceDesiredOpen;
    private GridLength _devicePanelExpandedWidth = new(232);
    private bool _terminalColumnDragActive;
    private double _terminalViewportWidth;
    private int _terminalAutoScrollGeneration;

    /// <summary>是否仍跟随终端底部；只由 ScrollChanged 维护，避免异步撤销造成的永久挂起。</summary>
    private bool _terminalFollowTail = true;

    /// <summary>离开底部后新到的记录数，用于右下角角标。</summary>
    private int _terminalPendingNewCount;
    private bool _terminalPlainTextHadSelection;
    private long _ansiTerminalRenderedVersion = -1;
    private bool _ansiTerminalHadSelection;
    private bool _ansiTerminalRenderPending;
    private bool _frameColumnDragActive;
    private double _frameViewportWidth;
    private bool _updatePromptVisible;
    private ComboBox? _comboBoxPendingOpen;
    private ComboBox? _openComboBox;
    private bool _themeTransitionActive;
    private bool _isCompactLayout;
    private bool _isMinimumLayout;
    private QuickCommandWindow? _quickCommandWindow;

    private double CurrentWorkspaceMinWidth =>
        _isMinimumLayout
            ? MinimumWorkspaceMinWidth
            : _isCompactLayout ? CompactWorkspaceMinWidth : NormalWorkspaceMinWidth;

    private double CurrentDevicePanelMaxWidth =>
        _isMinimumLayout
            ? MinimumDevicePanelWidth
            : _isCompactLayout ? CompactDevicePanelWidth : double.PositiveInfinity;

    private double CurrentDevicePanelMinWidth =>
        _isMinimumLayout ? MinimumDevicePanelMinWidth : NormalDevicePanelMinWidth;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Title = App.MainWindowTitle;
        AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnComboBoxPreviewMouseDown),
            true);
        AddHandler(
            Mouse.PreviewMouseUpEvent,
            new MouseButtonEventHandler(OnComboBoxPreviewMouseUp),
            true);
        Loaded += OnMainWindowLoaded;
        TerminalList.AddHandler(
            Thumb.DragDeltaEvent,
            new DragDeltaEventHandler(OnTerminalColumnHeaderDragDelta),
            true);
        TerminalList.AddHandler(
            Thumb.DragCompletedEvent,
            new DragCompletedEventHandler(OnTerminalColumnHeaderDragCompleted),
            true);
        FrameList.AddHandler(
            Thumb.DragDeltaEvent,
            new DragDeltaEventHandler(OnFrameColumnHeaderDragDelta),
            true);
        FrameList.AddHandler(
            Thumb.DragCompletedEvent,
            new DragCompletedEventHandler(OnFrameColumnHeaderDragCompleted),
            true);

        _chartRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _chartRefreshTimer.Tick += (_, _) => RefreshChart();
        _chartRefreshTimer.Start();

        _viewModel.SampleAdded += OnSample;
        _viewModel.ChartCleared += ResetChart;
        _viewModel.FilterApplied += FilterUpdated;
        _viewModel.HighlightSettingsChanged += OnHighlightSettingsChanged;
        RebuildHighlightMatchers();
        PreviewKeyDown += OnStudioKey;
        UpdateFrameOptions();
        _viewModel.RecordsAppended += OnRecordsAppended;
        _viewModel.AnsiTerminalReset += OnAnsiTerminalReset;
        _viewModel.VisibleRecords.CollectionChanged += OnTerminalRecordsCollectionChanged;
        _viewModel.FrameRecords.CollectionChanged += OnFrameRecordsCollectionChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.UpdateAvailable += OnUpdateAvailable;
        UpdateTerminalColumnWidths();
        UpdateFrameColumnWidths();
        _viewModel.RefreshSendValidation();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        App.ApplyWindowTitleBarTheme(this, ApplicationThemeManager.GetAppTheme());
    }

    private void OnComboBoxPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        ComboBox? comboBox = FindComboBoxAncestor(source);
        if (comboBox is null
            || !comboBox.IsEnabled
            || comboBox.IsDropDownOpen
            || comboBox.IsEditable && IsInsideEditableTextBox(source, comboBox))
        {
            return;
        }

        _comboBoxPendingOpen = comboBox;
        comboBox.Focus();
        e.Handled = true;
    }

    private void OnComboBoxPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        ComboBox? comboBox = _comboBoxPendingOpen;
        _comboBoxPendingOpen = null;
        if (e.ChangedButton != MouseButton.Left || comboBox is null)
        {
            return;
        }

        e.Handled = true;
        if (!comboBox.IsEnabled || !comboBox.IsMouseOver)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (comboBox.IsEnabled && comboBox.IsVisible)
            {
                PositionComboBoxPopup(comboBox);
                TrackOpenComboBox(comboBox);
                comboBox.IsDropDownOpen = true;
            }
        }));
    }

    private void TrackOpenComboBox(ComboBox comboBox)
    {
        if (ReferenceEquals(_openComboBox, comboBox))
        {
            return;
        }

        if (_openComboBox is not null)
        {
            _openComboBox.DropDownClosed -= OnTrackedComboBoxDropDownClosed;
        }

        _openComboBox = comboBox;
        comboBox.DropDownClosed += OnTrackedComboBoxDropDownClosed;
    }

    private void OnTrackedComboBoxDropDownClosed(object? sender, EventArgs e)
    {
        if (sender is not ComboBox comboBox || !ReferenceEquals(_openComboBox, comboBox))
        {
            return;
        }

        comboBox.DropDownClosed -= OnTrackedComboBoxDropDownClosed;
        _openComboBox = null;
    }

    private void CloseOpenComboBox()
    {
        _comboBoxPendingOpen = null;
        ComboBox? comboBox = _openComboBox;
        _openComboBox = null;
        if (comboBox is null)
        {
            return;
        }

        comboBox.DropDownClosed -= OnTrackedComboBoxDropDownClosed;
        comboBox.IsDropDownOpen = false;
    }

    private static void PositionComboBoxPopup(ComboBox comboBox)
    {
        if (!comboBox.IsVisible)
        {
            return;
        }

        comboBox.ApplyTemplate();
        Popup? popup = comboBox.Template.FindName("Popup", comboBox) as Popup
            ?? comboBox.Template.FindName("PART_Popup", comboBox) as Popup
            ?? FindVisualChild<Popup>(comboBox);
        Point controlTopLeft = comboBox.PointToScreen(new Point(0, 0));
        Point controlBottomRight = comboBox.PointToScreen(new Point(comboBox.ActualWidth, comboBox.ActualHeight));
        System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)Math.Round(controlTopLeft.X), (int)Math.Round(controlTopLeft.Y)));
        System.Drawing.Rectangle workArea = screen.WorkingArea;
        double scaleY = comboBox.ActualHeight > 0
            ? Math.Max(1, (controlBottomRight.Y - controlTopLeft.Y) / comboBox.ActualHeight)
            : 1;
        double estimatedHeight = Math.Min(
            comboBox.MaxDropDownHeight,
            comboBox.Items.Count * Math.Max(comboBox.ActualHeight, 32) + 8);
        double contentHeight = popup?.Child is FrameworkElement popupContent
            ? Math.Max(popupContent.ActualHeight, popupContent.DesiredSize.Height)
            : 0;
        double desiredHeight = Math.Max(contentHeight, estimatedHeight) * scaleY;
        double availableBelow = workArea.Bottom - controlBottomRight.Y;
        double availableAbove = controlTopLeft.Y - workArea.Top;
        PlacementMode placement = availableBelow < desiredHeight && availableAbove > availableBelow
            ? PlacementMode.Top
            : PlacementMode.Bottom;

        comboBox.SetCurrentValue(Popup.PlacementProperty, placement);
        if (popup is not null)
        {
            // 在打开前使用淡入淡出，避免默认滑动与自定义上下定位同时发生。
            popup.SetCurrentValue(Popup.AllowsTransparencyProperty, true);
            popup.SetCurrentValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
            popup.HorizontalOffset = 0;
            popup.VerticalOffset = 0;
            popup.Placement = placement;
        }
    }

    private static ComboBox? FindComboBoxAncestor(DependencyObject source)
    {
        for (DependencyObject? current = source; current is not null; current = GetVisualOrLogicalParent(current))
        {
            if (current is ComboBox comboBox)
            {
                return comboBox;
            }
        }

        return null;
    }

    private static bool IsInsideEditableTextBox(DependencyObject source, ComboBox comboBox)
    {
        for (DependencyObject? current = source;
             current is not null && !ReferenceEquals(current, comboBox);
             current = GetVisualOrLogicalParent(current))
        {
            if (current is TextBox)
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? GetVisualOrLogicalParent(DependencyObject source) =>
        source is Visual
            ? VisualTreeHelper.GetParent(source)
            : LogicalTreeHelper.GetParent(source);

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnMainWindowLoaded;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _viewModel.UpdateAvailable -= OnUpdateAvailable;
        _viewModel.FrameRecords.CollectionChanged -= OnFrameRecordsCollectionChanged;
        _viewModel.AnsiTerminalReset -= OnAnsiTerminalReset;
        _viewModel.HighlightSettingsChanged -= OnHighlightSettingsChanged;
        base.OnClosed(e);
        bool hasVisibleWindow = Application.Current.Windows
            .OfType<MainWindow>()
            .Any(window => window.IsVisible);
        if (!Application.Current.Dispatcher.HasShutdownStarted && !hasVisibleWindow)
        {
            Application.Current.Shutdown();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        bool suspending = e.Mode == PowerModes.Suspend;
        bool resuming = e.Mode == PowerModes.Resume;
        if ((!suspending && !resuming) || _closing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!_closing)
            {
                _viewModel.HandleSystemPowerModeChanged(suspending);
            }
        }));
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsPowerShellWorkspace))
        {
            EnforcePanelLayout();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.AutoScroll))
        {
            if (_viewModel.AutoScroll)
            {
                ResumeTerminalTailFollowing();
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
                QueueTerminalAutoScroll();
            }
            else
            {
                _terminalAutoScrollGeneration++;
                UpdateTerminalNewMessageBadge();
            }
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.Layout)) RestoreStudioLayout();
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedFramingMode)) UpdateFrameOptions();
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedTerminalSeparatorStyle)) FilterUpdated();
        else if (e.PropertyName == nameof(MainWindowViewModel.TerminalFontSize))
        {
            UpdateTerminalColumnWidths();
            UpdateFrameColumnWidths();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedProfile)
            && _viewModel.SelectedProfile is { } selectedProfile)
        {
            ProfilesList.ScrollIntoView(selectedProfile);
        }
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnMainWindowLoaded;
        TerminalDisplayTabs.SelectedIndex = 0;
        UpdateResponsiveLayout(ActualWidth > 0 ? ActualWidth : Width);
        EnforcePanelLayout();
        RefreshAnsiTerminal(force: true);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(PrewarmBaudRateComboBox));
    }

    private void PrewarmBaudRateComboBox()
    {
        if (_closing || !BaudRateComboBox.IsLoaded)
        {
            return;
        }

        try
        {
            BaudRateComboBox.ApplyTemplate();
            if (BaudRateComboBox.IsDropDownOpen)
            {
                return;
            }

            // 在空闲时创建一次 Popup 和项目容器，避免用户首次展开时承担模板初始化成本。
            BaudRateComboBox.IsDropDownOpen = true;
            BaudRateComboBox.UpdateLayout();
            BaudRateComboBox.IsDropDownOpen = false;
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "预热波特率下拉框失败");
        }
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
    {
        const double tolerance = 0.5;
        return delta > 0
            ? viewer.VerticalOffset > tolerance
            : viewer.VerticalOffset < viewer.ScrollableHeight - tolerance;
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static T? FindVisualParent<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
            {
                return match;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    private async void OnImportLegacyClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择 SSCOM 或 NetAssist 配置文件",
            Filter = "配置文件 (*.ini;*.cfg)|*.ini;*.cfg|SSCOM 配置 (sscom51.ini)|sscom51.ini|NetAssist 配置 (netassist.cfg)|netassist.cfg|所有文件 (*.*)|*.*",
            InitialDirectory = @"C:\Users\12087\Desktop\串口",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.ImportLegacyFilesAsync(dialog.FileNames);
        }
    }

    private void OnOpenProfileActionsClick(object sender, RoutedEventArgs e)
    {
        OpenContextMenuBelow(ProfileActionsMenu, ProfileActionsButton);
    }

    private void OnOpenTerminalMoreMenuClick(object sender, RoutedEventArgs e)
    {
        OpenContextMenuBelow(TerminalMoreMenu, TerminalMoreButton);
    }

    private static void OpenContextMenuBelow(ContextMenu menu, FrameworkElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
    }

    private async void OnImportDeviceProfileClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "导入设备配置",
            Filter = "设备配置 JSON (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.ImportDeviceProfilesAsync(dialog.FileNames);
        }
    }

    private async void OnExportDeviceProfileClick(object sender, RoutedEventArgs e)
    {
        string profileName = string.IsNullOrWhiteSpace(_viewModel.ProfileName) ? "设备配置" : _viewModel.ProfileName;
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            profileName = profileName.Replace(invalid, '_');
        }

        SaveFileDialog dialog = new()
        {
            Title = "导出当前设备配置",
            Filter = "设备配置 JSON (*.json)|*.json",
            FileName = $"{profileName}.json"
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.ExportSelectedProfileAsync(dialog.FileName);
        }
    }

    private async void OnOpenProfileFolderClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.OpenProfileFolderAsync();
    }

    private async void OnOpenCaptureClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "打开捕获数据库",
            Filter = "捕获数据库 (*.db)|*.db|所有文件 (*.*)|*.*",
            InitialDirectory = AppPaths.CaptureDirectory
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.OpenCaptureAsync(dialog.FileName);
        }
    }

    private void OnTerminalPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        _viewModel.TerminalFontSize += e.Delta > 0 ? 1 : -1;
        e.Handled = true;
    }

    private void OnSendTextPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            OnTerminalPreviewMouseWheel(sender, e);
            return;
        }

        if (sender is not TextBox textBox
            || textBox.Template.FindName("PART_ContentHost", textBox) is not ScrollViewer scrollViewer
            || scrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        double targetOffset = Math.Clamp(
            scrollViewer.VerticalOffset - e.Delta,
            0,
            scrollViewer.ScrollableHeight);
        scrollViewer.ScrollToVerticalOffset(targetOffset);
        e.Handled = true;
    }

    private async void OnDeleteProfileClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedProfile is null)
        {
            return;
        }
        int deleteCount = _viewModel.SelectedProfileDeleteCount;
        string message = deleteCount > 1
            ? $"检测到 {deleteCount} 个同名设备配置“{_viewModel.SelectedProfile.Name}”，将全部删除。原 SSCOM 文件不会受影响。"
            : $"删除设备配置“{_viewModel.SelectedProfile.Name}”？原 SSCOM 文件不会受影响。";
        MessageBoxResult result = MessageBox.Show(
            message,
            "删除设备配置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result == MessageBoxResult.Yes)
        {
            await _viewModel.DeleteSelectedProfileAsync();
        }
    }

    private async void OnSendFileClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择要原始发送的文件",
            Filter = "所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.SendFileAsync(dialog.FileName);
        }
    }

    private async void OnImportFrameTemplateClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "导入帧模板 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.FrameTemplateJson = await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8);
            _viewModel.ApplyFrameTemplateCommand.Execute(null);
        }
    }

    private async void OnExportFrameTemplateClick(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new()
        {
            Title = "导出帧模板 JSON",
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = "frame-template.json"
        };
        if (dialog.ShowDialog(this) == true)
        {
            await File.WriteAllTextAsync(dialog.FileName, _viewModel.FrameTemplateJson, new UTF8Encoding(false));
        }
    }

    private void OnExportChartClick(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new()
        {
            Title = "导出曲线 PNG",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"Chart_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };
        if (dialog.ShowDialog(this) == true)
        {
            int width = Math.Max(800, (int)RealtimePlot.ActualWidth);
            int height = Math.Max(480, (int)RealtimePlot.ActualHeight);
            RealtimePlot.Plot.SavePng(dialog.FileName, width, height);
        }
    }

    private async void OnAddWindowClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            await app.OpenAdditionalWindowAsync(_viewModel.SelectedProfile?.Id);
        }
    }

    private void OnToggleDevicePanelClick(object sender, RoutedEventArgs e)
    {
        _deviceDesiredOpen = !_deviceDesiredOpen;
        EnforcePanelLayout();
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DevicePanelColumn is null)
        {
            return;
        }

        UpdateResponsiveLayout(e.NewSize.Width);
        CloseOpenComboBox();
        EnforcePanelLayout();
        UpdateFrameColumnWidths();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        CloseOpenComboBox();
        base.OnLocationChanged(e);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        CloseOpenComboBox();
        base.OnStateChanged(e);
    }

    private void OnDeviceSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DevicePanelColumn.Width.Value >= 10)
        {
            _devicePanelExpandedWidth = DevicePanelColumn.Width;
        }

        EnforcePanelLayout();
    }

    private void ApplyDevicePanel(double width)
    {
        if (width >= CurrentDevicePanelMinWidth)
        {
            DevicePanelColumn.MinWidth = CurrentDevicePanelMinWidth;
            DevicePanelColumn.Width = new GridLength(width);
            DeviceSplitterColumn.Width = new GridLength(SplitterWidth);
            return;
        }

        CollapseDevicePanel();
    }

    private void CollapseDevicePanel()
    {
        DevicePanelColumn.MinWidth = 0;
        DevicePanelColumn.Width = new GridLength(0);
        DeviceSplitterColumn.Width = new GridLength(0);
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeApproved)
        {
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        _chartRefreshTimer.Stop();
        SaveStudioLayout();
        _viewModel.SampleAdded -= OnSample;
        _viewModel.ChartCleared -= ResetChart;
        _viewModel.FilterApplied -= FilterUpdated;
        _viewModel.RecordsAppended -= OnRecordsAppended;
        _viewModel.VisibleRecords.CollectionChanged -= OnTerminalRecordsCollectionChanged;
        _viewModel.FrameRecords.CollectionChanged -= OnFrameRecordsCollectionChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.HighlightSettingsChanged -= OnHighlightSettingsChanged;
        try
        {
            await _viewModel.DisposeAsync().AsTask().WaitAsync(ViewModelShutdownTimeout);
        }
        catch (TimeoutException)
        {
            Log.Warning("主窗口关闭清理超时，继续结束应用");
        }
        catch (Exception exception)
        {
            Log.Error(exception, "主窗口关闭清理失败，继续结束应用");
        }
        finally
        {
            CloseQuickCommandWindow();
            _closeApproved = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
        }
    }
}
