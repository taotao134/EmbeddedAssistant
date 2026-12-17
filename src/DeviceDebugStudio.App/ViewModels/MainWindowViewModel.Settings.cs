using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeviceDebugStudio.Infrastructure.Persistence;
using Serilog;
using Wpf.Ui.Appearance;

namespace DeviceDebugStudio.App.ViewModels;

public partial class MainWindowViewModel
{
    private static readonly char[] HighlightKeywordSeparators = [',', '，', '、', '\r', '\n'];

    /// <summary>
    /// 连续文本方向着色或关键词高亮规则变更时触发，用于即时刷新终端显示。
    /// </summary>
    public event Action? HighlightSettingsChanged;

    /// <summary>
    /// 是否为连续文本启用 TX/RX/INFO 方向语义着色。
    /// </summary>
    [ObservableProperty]
    private bool terminalDirectionColoringEnabled = true;

    /// <summary>
    /// 终端错误/高危级别关键词列表原文。
    /// </summary>
    [ObservableProperty]
    private string terminalErrorHighlightKeywords = AppSettings.DefaultTerminalErrorHighlightKeywords;

    /// <summary>
    /// 终端警告级别关键词列表原文。
    /// </summary>
    [ObservableProperty]
    private string terminalWarnHighlightKeywords = AppSettings.DefaultTerminalWarnHighlightKeywords;

    /// <summary>
    /// 解析错误级别高亮关键词数组。
    /// </summary>
    public string[] GetErrorHighlightWords() => ParseHighlightWords(TerminalErrorHighlightKeywords);

    /// <summary>
    /// 解析警告级别高亮关键词数组。
    /// </summary>
    public string[] GetWarnHighlightWords() => ParseHighlightWords(TerminalWarnHighlightKeywords);

    /// <summary>
    /// 应用新的错误/警告高亮关键词并立即触发持久化与界面刷新。
    /// </summary>
    public void ApplyHighlightKeywords(string errorKeywords, string warnKeywords)
    {
        TerminalErrorHighlightKeywords = NormalizeHighlightKeywordsText(errorKeywords);
        TerminalWarnHighlightKeywords = NormalizeHighlightKeywordsText(warnKeywords);
    }

    private static string[] ParseHighlightWords(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(HighlightKeywordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static string NormalizeHighlightKeywordsText(string? text) =>
        string.Join(", ", ParseHighlightWords(text));

    partial void OnTerminalDirectionColoringEnabledChanged(bool value)
    {
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        HighlightSettingsChanged?.Invoke();
        ScheduleAppSettingsSave();
    }

    partial void OnTerminalErrorHighlightKeywordsChanged(string value)
    {
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        HighlightSettingsChanged?.Invoke();
        ScheduleAppSettingsSave();
    }

    partial void OnTerminalWarnHighlightKeywordsChanged(string value)
    {
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        HighlightSettingsChanged?.Invoke();
        ScheduleAppSettingsSave();
    }

    private void ScheduleAppSettingsSave()
    {
        _appSettingsSaveTimer.Stop();
        _appSettingsSaveTimer.Start();
    }

    partial void OnTerminalFontSizeChanged(double value)
    {
        double normalized = Math.Clamp(Math.Round(value), 9, 28);
        if (!value.Equals(normalized))
        {
            TerminalFontSize = normalized;
            return;
        }

        ScheduleAppSettingsSave();
    }

    partial void OnTerminalSeparatorEnabledChanged(bool value)
    {
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        _terminalWaveSeparatorTracker.Reset();
        RefreshTerminalRecordsView();
        ScheduleAppSettingsSave();
    }

    partial void OnTerminalSeparatorIntervalMsChanged(double value)
    {
        double normalized = Math.Clamp(Math.Round(value), 1, 600_000);
        if (!value.Equals(normalized))
        {
            TerminalSeparatorIntervalMs = normalized;
            return;
        }

        OnPropertyChanged(nameof(TerminalSeparatorPreviewText));
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        _terminalWaveSeparatorTracker.Reset();
        ScheduleAppSettingsSave();
    }

    partial void OnSelectedTerminalSeparatorStyleChanged(TerminalSeparatorStyleOption value)
    {
        OnPropertyChanged(nameof(TerminalSeparatorFillText));
        OnPropertyChanged(nameof(TerminalSeparatorPreviewText));
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        ScheduleAppSettingsSave();
    }

    public void SaveTerminalColumnWidths(
        double timeWidth,
        double directionWidth,
        double endpointWidth,
        double sizeWidth,
        double contentWidth)
    {
        TerminalTimeColumnWidth = NormalizeTerminalColumnWidth(
            timeWidth,
            AppSettings.DefaultTerminalTimeColumnWidth);
        TerminalDirectionColumnWidth = NormalizeTerminalColumnWidth(
            directionWidth,
            AppSettings.DefaultTerminalDirectionColumnWidth);
        TerminalEndpointColumnWidth = NormalizeTerminalColumnWidth(
            endpointWidth,
            AppSettings.DefaultTerminalEndpointColumnWidth);
        TerminalSizeColumnWidth = NormalizeTerminalColumnWidth(
            sizeWidth,
            AppSettings.DefaultTerminalSizeColumnWidth);
        TerminalContentColumnWidth = NormalizeTerminalColumnWidth(
            contentWidth,
            AppSettings.DefaultTerminalContentColumnWidth);
        ScheduleAppSettingsSave();
    }

    public void SaveFrameColumnWidths(
        double timeWidth,
        double lengthWidth,
        double hexWidth,
        double summaryWidth)
    {
        FrameTimeColumnWidth = NormalizeTerminalColumnWidth(
            timeWidth,
            AppSettings.DefaultFrameTimeColumnWidth);
        FrameLengthColumnWidth = NormalizeTerminalColumnWidth(
            lengthWidth,
            AppSettings.DefaultFrameLengthColumnWidth);
        FrameHexColumnWidth = NormalizeTerminalColumnWidth(
            hexWidth,
            AppSettings.DefaultFrameHexColumnWidth);
        FrameSummaryColumnWidth = NormalizeTerminalColumnWidth(
            summaryWidth,
            AppSettings.DefaultFrameSummaryColumnWidth);
        ScheduleAppSettingsSave();
    }

    private static double NormalizeTerminalColumnWidth(double value, double fallback) =>
        double.IsFinite(value) && value > 0 ? Math.Clamp(value, 24, 5000) : fallback;

    private void ApplyTerminalDisplaySettings(AppSettings settings)
    {
        _loadingTerminalDisplaySettings = true;
        try
        {
            TerminalFontSize = Math.Clamp(Math.Round(settings.TerminalFontSize), 9, 28);
            TerminalTimeColumnWidth = NormalizeTerminalColumnWidth(
                settings.TerminalTimeColumnWidth,
                AppSettings.DefaultTerminalTimeColumnWidth);
            TerminalDirectionColumnWidth = NormalizeTerminalColumnWidth(
                settings.TerminalDirectionColumnWidth,
                AppSettings.DefaultTerminalDirectionColumnWidth);
            TerminalEndpointColumnWidth = NormalizeTerminalColumnWidth(
                settings.TerminalEndpointColumnWidth,
                AppSettings.DefaultTerminalEndpointColumnWidth);
            TerminalSizeColumnWidth = NormalizeTerminalColumnWidth(
                settings.TerminalSizeColumnWidth,
                AppSettings.DefaultTerminalSizeColumnWidth);
            TerminalContentColumnWidth = NormalizeTerminalColumnWidth(
                settings.TerminalContentColumnWidth,
                AppSettings.DefaultTerminalContentColumnWidth);
            FrameTimeColumnWidth = NormalizeTerminalColumnWidth(
                settings.FrameTimeColumnWidth,
                AppSettings.DefaultFrameTimeColumnWidth);
            FrameLengthColumnWidth = NormalizeTerminalColumnWidth(
                settings.FrameLengthColumnWidth,
                AppSettings.DefaultFrameLengthColumnWidth);
            FrameHexColumnWidth = NormalizeTerminalColumnWidth(
                settings.FrameHexColumnWidth,
                AppSettings.DefaultFrameHexColumnWidth);
            FrameSummaryColumnWidth = NormalizeTerminalColumnWidth(
                settings.FrameSummaryColumnWidth,
                AppSettings.DefaultFrameSummaryColumnWidth);
            TerminalTextColor = App.NormalizeTerminalColor(settings.TerminalTextColor, App.DefaultTerminalTextColor);
            TerminalBackgroundColor = App.NormalizeTerminalColor(settings.TerminalBackgroundColor, App.DefaultTerminalBackgroundColor);
            TerminalSeparatorEnabled = settings.TerminalSeparatorEnabled;
            TerminalSeparatorIntervalMs = Math.Clamp(settings.TerminalSeparatorIntervalMs, 1, 600_000);
            SelectedTerminalSeparatorStyle = TerminalSeparatorStyles.FirstOrDefault(option =>
                string.Equals(option.Character, settings.TerminalSeparatorStyle, StringComparison.Ordinal))
                ?? TerminalSeparatorStyles[0];
            TerminalSeparatorColor = App.NormalizeTerminalColor(settings.TerminalSeparatorColor, App.DefaultTerminalSeparatorColor);
            TerminalDirectionColoringEnabled = settings.TerminalDirectionColoringEnabled;
            TerminalErrorHighlightKeywords = settings.TerminalErrorHighlightKeywords ?? string.Empty;
            TerminalWarnHighlightKeywords = settings.TerminalWarnHighlightKeywords ?? string.Empty;
            LoadTerminalPalette(TerminalTextPalette, settings.TerminalTextPalette, App.DefaultTerminalTextPalette);
            LoadTerminalPalette(TerminalBackgroundPalette, settings.TerminalBackgroundPalette, App.DefaultTerminalBackgroundPalette);
        }
        finally
        {
            _loadingTerminalDisplaySettings = false;
        }

        ApplyTerminalThemeColors(ApplicationThemeManager.GetAppTheme());
        HighlightSettingsChanged?.Invoke();
    }

    public void ApplyTerminalThemeColors(ApplicationTheme theme) =>
        App.ApplyTerminalColorsForTheme(theme, TerminalTextColor, TerminalBackgroundColor, TerminalSeparatorColor);

    partial void OnTerminalTextColorChanged(string value) => ApplyTerminalColorChange(value, true);

    partial void OnTerminalBackgroundColorChanged(string value) => ApplyTerminalColorChange(value, false);

    partial void OnTerminalSeparatorColorChanged(string value)
    {
        if (_loadingTerminalDisplaySettings || !App.TryNormalizeTerminalColor(value, out string normalized))
        {
            return;
        }

        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            TerminalSeparatorColor = normalized;
            return;
        }

        App.ApplyTerminalSeparatorColor(normalized);
        ScheduleAppSettingsSave();
    }

    private void ApplyTerminalColorChange(string value, bool isTextColor)
    {
        if (_loadingTerminalDisplaySettings)
        {
            return;
        }

        if (!App.TryNormalizeTerminalColor(value, out string normalized))
        {
            return;
        }

        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            if (isTextColor)
            {
                TerminalTextColor = normalized;
            }
            else
            {
                TerminalBackgroundColor = normalized;
            }
            return;
        }

        App.ApplyTerminalColors(TerminalTextColor, TerminalBackgroundColor, TerminalSeparatorColor);
        ScheduleAppSettingsSave();
    }

    public void UpdateTerminalPaletteColor(ColorPaletteItem item, string color, bool isTextColor)
    {
        ObservableCollection<ColorPaletteItem> palette = isTextColor ? TerminalTextPalette : TerminalBackgroundPalette;
        if (!palette.Contains(item) || !App.TryNormalizeTerminalColor(color, out string normalized))
        {
            return;
        }

        item.Color = normalized;
        if (isTextColor)
        {
            TerminalTextColor = normalized;
        }
        else
        {
            TerminalBackgroundColor = normalized;
        }
        ScheduleAppSettingsSave();
    }

    public void ResetTerminalDisplaySettings()
    {
        TerminalFontSize = 12;
        TerminalTextColor = App.DefaultTerminalTextColor;
        TerminalBackgroundColor = App.DefaultTerminalBackgroundColor;
        TerminalSeparatorEnabled = false;
        TerminalSeparatorIntervalMs = AppSettings.DefaultTerminalSeparatorIntervalMs;
        SelectedTerminalSeparatorStyle = TerminalSeparatorStyles[0];
        TerminalSeparatorColor = App.DefaultTerminalSeparatorColor;
        TerminalDirectionColoringEnabled = true;
        TerminalErrorHighlightKeywords = AppSettings.DefaultTerminalErrorHighlightKeywords;
        TerminalWarnHighlightKeywords = AppSettings.DefaultTerminalWarnHighlightKeywords;
        LoadTerminalPalette(TerminalTextPalette, App.DefaultTerminalTextPalette, App.DefaultTerminalTextPalette);
        LoadTerminalPalette(TerminalBackgroundPalette, App.DefaultTerminalBackgroundPalette, App.DefaultTerminalBackgroundPalette);
        ScheduleAppSettingsSave();
    }

    public void ResetOnlineUpdateSettings()
    {
        GitHubRepository = AppSettings.DefaultGitHubRepository;
        AutoUpdateEnabled = true;
        UpdateStatusText = "未检查";
        ScheduleAppSettingsSave();
    }

    public void ResetDiagnosticSettings()
    {
        DebugLoggingEnabled = false;
        ScheduleAppSettingsSave();
    }

    private static void LoadTerminalPalette(
        ObservableCollection<ColorPaletteItem> target,
        IReadOnlyList<string>? savedColors,
        IReadOnlyList<string> defaultColors)
    {
        target.Clear();
        for (int index = 0; index < defaultColors.Count; index++)
        {
            string candidate = savedColors is not null && index < savedColors.Count
                ? savedColors[index]
                : defaultColors[index];
            target.Add(new ColorPaletteItem(App.NormalizeTerminalColor(candidate, defaultColors[index])));
        }
    }

    partial void OnGitHubRepositoryChanged(string value) => ScheduleAppSettingsSave();

    partial void OnAutoUpdateEnabledChanged(bool value) => ScheduleAppSettingsSave();

    partial void OnDebugLoggingEnabledChanged(bool value)
    {
        if (App.DiagnosticLoggingEnabled != value)
        {
            App.ConfigureDiagnosticLogging(value);
        }
        if (value)
        {
            Log.Information("调试日志已开启");
        }
        ScheduleAppSettingsSave();
    }

    private async Task SaveAppSettingsAsync()
    {
        await _appSettingsSaveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _appSettingsStore.SaveAsync(new AppSettings
            {
                Layout = Layout,
                ProfileDirectory = _profileStore.DirectoryPath,
                SelectedProfileId = SelectedProfile?.Id,
                ImportedProfileSourcePaths = [],
                TerminalFontSize = TerminalFontSize,
                TerminalTimeColumnWidth = TerminalTimeColumnWidth,
                TerminalDirectionColumnWidth = TerminalDirectionColumnWidth,
                TerminalEndpointColumnWidth = TerminalEndpointColumnWidth,
                TerminalSizeColumnWidth = TerminalSizeColumnWidth,
                TerminalContentColumnWidth = TerminalContentColumnWidth,
                FrameTimeColumnWidth = FrameTimeColumnWidth,
                FrameLengthColumnWidth = FrameLengthColumnWidth,
                FrameHexColumnWidth = FrameHexColumnWidth,
                FrameSummaryColumnWidth = FrameSummaryColumnWidth,
                TerminalTextColor = App.NormalizeTerminalColor(TerminalTextColor, App.DefaultTerminalTextColor),
                TerminalBackgroundColor = App.NormalizeTerminalColor(TerminalBackgroundColor, App.DefaultTerminalBackgroundColor),
                TerminalSeparatorEnabled = TerminalSeparatorEnabled,
                TerminalSeparatorIntervalMs = (int)TerminalSeparatorIntervalMs,
                TerminalSeparatorStyle = SelectedTerminalSeparatorStyle.Character,
                TerminalSeparatorColor = App.NormalizeTerminalColor(TerminalSeparatorColor, App.DefaultTerminalSeparatorColor),
                TerminalDirectionColoringEnabled = TerminalDirectionColoringEnabled,
                TerminalErrorHighlightKeywords = TerminalErrorHighlightKeywords,
                TerminalWarnHighlightKeywords = TerminalWarnHighlightKeywords,
                GitHubRepository = GitHubRepository.Trim(),
                AutoUpdateEnabled = AutoUpdateEnabled,
                DebugLoggingEnabled = DebugLoggingEnabled,
                TerminalTextPalette = TerminalTextPalette.Select(item => item.Color).ToList(),
                TerminalBackgroundPalette = TerminalBackgroundPalette.Select(item => item.Color).ToList()
            }).ConfigureAwait(false);
        }
        finally
        {
            _appSettingsSaveLock.Release();
        }
    }
}
