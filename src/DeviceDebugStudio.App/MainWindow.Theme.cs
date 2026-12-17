using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeviceDebugStudio.Infrastructure.Updates;
using Wpf.Ui.Appearance;

namespace DeviceDebugStudio.App;

public partial class MainWindow
{
    private const int SwRestore = 9;

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        UpdateCheckResult? result = await _viewModel.CheckForUpdatesAsync();
        if (result is null)
        {
            MessageBox.Show(this, _viewModel.UpdateStatusText, "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!result.IsUpdateAvailable)
        {
            MessageBox.Show(
                this,
                $"当前版本 {result.CurrentVersion} 已是最新版本。",
                "检查更新",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await PromptForUpdateAsync(result);
    }

    private void OnUpdateAvailable(UpdateCheckResult result)
    {
        if (_closing)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => _ = PromptForUpdateAsync(result)));
    }

    private async Task PromptForUpdateAsync(UpdateCheckResult result)
    {
        if (_updatePromptVisible || !result.IsUpdateAvailable)
        {
            return;
        }

        _updatePromptVisible = true;
        try
        {
            string notes = string.IsNullOrWhiteSpace(result.Manifest.ReleaseNotes)
                ? "发布说明未提供。"
                : result.Manifest.ReleaseNotes.Trim();
            if (notes.Length > 1200)
            {
                notes = notes[..1200] + "…";
            }

            MessageBoxResult choice = MessageBox.Show(
                this,
                $"发现 GitHub 新版本 {result.LatestVersion}。\n\n{notes}\n\n现在下载并重启更新吗？",
                "发现更新",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                MessageBoxResult.Yes);
            if (choice != MessageBoxResult.Yes)
            {
                return;
            }

            using CancellationTokenSource updateCancellation = new();
            UpdateProgressWindow progressWindow = new(result)
            {
                Owner = this
            };
            progressWindow.CancellationRequested += (_, _) => updateCancellation.Cancel();

            bool wasEnabled = IsEnabled;
            bool started = false;
            progressWindow.Show();
            IsEnabled = false;
            try
            {
                Progress<UpdateProgressInfo> progress = new(progressWindow.ReportProgress);
                started = await _viewModel
                    .DownloadAndApplyUpdateAsync(result, progress, updateCancellation.Token);
                if (started)
                {
                    progressWindow.MarkCompleted();
                    await Task.Delay(350);
                }
            }
            finally
            {
                progressWindow.AllowClose();
                if (progressWindow.IsVisible)
                {
                    progressWindow.Close();
                }

                IsEnabled = wasEnabled;
            }

            if (started)
            {
                Close();
            }
            else if (!progressWindow.IsCancellationRequested)
            {
                MessageBox.Show(this, _viewModel.UpdateStatusText, "更新失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _updatePromptVisible = false;
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsWindow window = new(_viewModel)
        {
            Owner = this
        };
        window.ShowDialog();
    }

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        if (_themeTransitionActive)
        {
            return;
        }

        ApplicationTheme next = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark
            ? ApplicationTheme.Light
            : ApplicationTheme.Dark;
        StartThemeTransition(next);
    }

    private void OnToggleCommandPanelClick(object sender, RoutedEventArgs e) => ShowQuickCommandWindow();

    /// <summary>
    /// 打开快捷指令窗口；若窗口已存在或处于最小化/后台状态，则恢复并前置激活。
    /// </summary>
    private void ShowQuickCommandWindow()
    {
        if (_quickCommandWindow is null)
        {
            _quickCommandWindow = new QuickCommandWindow(_viewModel);
            _quickCommandWindow.Closed += (_, _) => _quickCommandWindow = null;
            PositionToolWindow(_quickCommandWindow, 1040, 680);
            _quickCommandWindow.Show();
        }

        QuickCommandWindow window = _quickCommandWindow;
        BringWindowToFront(window);

        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            new Action(() =>
            {
                if (!_closing && ReferenceEquals(_quickCommandWindow, window))
                {
                    nint handle = new WindowInteropHelper(window).Handle;
                    if (handle == 0 || GetForegroundWindow() != handle)
                    {
                        BringWindowToFront(window);
                    }
                }
            }));
    }

    /// <summary>
    /// 将目标窗口从隐藏、最小化或后台状态恢复并前置到最前。
    /// </summary>
    internal static void BringWindowToFront(Window window)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        nint handle = new WindowInteropHelper(window).Handle;
        if (window.WindowState == WindowState.Minimized)
        {
            if (handle != 0)
            {
                _ = ShowWindow(handle, SwRestore);
            }

            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
        }

        if (!window.Topmost)
        {
            window.Topmost = true;
            window.Topmost = false;
        }

        if (handle != 0)
        {
            _ = BringWindowToTop(handle);
            _ = SetForegroundWindow(handle);
        }

        window.Activate();
        window.Focus();
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private void PositionToolWindow(Window window, double width, double height)
    {
        double availableWidth = Math.Max(0, ActualWidth - width);
        double availableHeight = Math.Max(0, ActualHeight - height);
        window.Left = Left + Math.Max(20, availableWidth / 2);
        window.Top = Top + Math.Max(20, availableHeight / 2);
    }

    private void StartThemeTransition(ApplicationTheme next)
    {
        double width = WindowLayoutRoot.ActualWidth;
        if (!IsLoaded || width <= 1)
        {
            App.ApplyTheme(next);
            _viewModel.ApplyTerminalThemeColors(next);
            return;
        }

        _themeTransitionActive = true;
        ThemeTransitionOverlay.Visibility = Visibility.Visible;
        ThemeTransitionOverlay.IsHitTestVisible = true;
        ThemeTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        ThemeTransitionOverlay.Opacity = 1;
        ResetThemeWipes();

        if (next == ApplicationTheme.Dark)
        {
            BeginThemeWipe(DarkThemeWipe, width, () => CompleteThemeTransition(next));
            return;
        }

        BeginThemeWipe(LightThemeLeftWipe, width / 2, null);
        BeginThemeWipe(LightThemeRightWipe, width / 2, () => CompleteThemeTransition(next));
    }

    private static void BeginThemeWipe(FrameworkElement wipe, double width, Action? onCompleted)
    {
        DoubleAnimation animation = new(0, width, ThemeWipeDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        if (onCompleted is not null)
        {
            animation.Completed += (_, _) => onCompleted();
        }
        wipe.BeginAnimation(FrameworkElement.WidthProperty, animation);
    }

    private void CompleteThemeTransition(ApplicationTheme next)
    {
        App.ApplyTheme(next);
        _viewModel.ApplyTerminalThemeColors(next);
        DoubleAnimation reveal = new(1, 0, ThemeRevealDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        reveal.Completed += (_, _) =>
        {
            ThemeTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, null);
            ThemeTransitionOverlay.Opacity = 1;
            ThemeTransitionOverlay.Visibility = Visibility.Collapsed;
            ThemeTransitionOverlay.IsHitTestVisible = false;
            ResetThemeWipes();
            _themeTransitionActive = false;
        };
        ThemeTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, reveal);
    }

    private void ResetThemeWipes()
    {
        foreach (FrameworkElement wipe in new FrameworkElement[]
        {
            DarkThemeWipe,
            LightThemeLeftWipe,
            LightThemeRightWipe
        })
        {
            wipe.BeginAnimation(FrameworkElement.WidthProperty, null);
            wipe.Width = 0;
        }
    }

    private void CloseQuickCommandWindow()
    {
        QuickCommandWindow? quickWindow = _quickCommandWindow;
        _quickCommandWindow = null;
        if (quickWindow?.IsVisible == true)
        {
            quickWindow.Close();
        }
    }
}
