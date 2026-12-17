using System.Text.Json;

namespace DeviceDebugStudio.Infrastructure.Persistence;

public sealed record WindowLayout(double Left, double Top, double Width, double Height, bool Maximized,
    bool DeviceOpen, double DeviceWidth, double SendHeight, bool CompactSend, bool AutoHide, double FrameEditorWidth);

public sealed record AppSettings
{
    public const string DefaultGitHubRepository = "taotao134/EmbeddedAssistant";
    public const double DefaultTerminalTimeColumnWidth = 122;
    public const double DefaultTerminalDirectionColumnWidth = 84;
    public const double DefaultTerminalEndpointColumnWidth = 150;
    public const double DefaultTerminalSizeColumnWidth = 66;
    public const double DefaultTerminalContentColumnWidth = 760;
    public const double DefaultFrameTimeColumnWidth = 100;
    public const double DefaultFrameLengthColumnWidth = 56;
    public const double DefaultFrameHexColumnWidth = 360;
    public const double DefaultFrameSummaryColumnWidth = 360;
    public const int DefaultTerminalSeparatorIntervalMs = 1000;
    public const string DefaultTerminalSeparatorStyle = "-";
    public const string DefaultTerminalSeparatorColor = "#6F7A74";
    public const string DefaultTerminalErrorHighlightKeywords = "ERROR,FAIL,异常,失败";
    public const string DefaultTerminalWarnHighlightKeywords = "WARN,WARNING,TIMEOUT,超时,警告";

    public WindowLayout? Layout { get; init; }
    public string ProfileDirectory { get; init; } = AppPaths.ProfilesDirectory;
    public Guid? SelectedProfileId { get; init; }
    public Dictionary<Guid, string> ImportedProfileSourcePaths { get; init; } = [];
    public double TerminalFontSize { get; init; } = 12;
    public double TerminalTimeColumnWidth { get; init; } = DefaultTerminalTimeColumnWidth;
    public double TerminalDirectionColumnWidth { get; init; } = DefaultTerminalDirectionColumnWidth;
    public double TerminalEndpointColumnWidth { get; init; } = DefaultTerminalEndpointColumnWidth;
    public double TerminalSizeColumnWidth { get; init; } = DefaultTerminalSizeColumnWidth;
    public double TerminalContentColumnWidth { get; init; } = DefaultTerminalContentColumnWidth;
    public double FrameTimeColumnWidth { get; init; } = DefaultFrameTimeColumnWidth;
    public double FrameLengthColumnWidth { get; init; } = DefaultFrameLengthColumnWidth;
    public double FrameHexColumnWidth { get; init; } = DefaultFrameHexColumnWidth;
    public double FrameSummaryColumnWidth { get; init; } = DefaultFrameSummaryColumnWidth;
    public string TerminalTextColor { get; init; } = "#111111";
    public string TerminalBackgroundColor { get; init; } = "#FFFFFF";
    public bool TerminalSeparatorEnabled { get; init; }
    public int TerminalSeparatorIntervalMs { get; init; } = DefaultTerminalSeparatorIntervalMs;
    public string TerminalSeparatorStyle { get; init; } = DefaultTerminalSeparatorStyle;
    public string TerminalSeparatorColor { get; init; } = DefaultTerminalSeparatorColor;
    public bool TerminalDirectionColoringEnabled { get; init; } = true;
    public string TerminalErrorHighlightKeywords { get; init; } = DefaultTerminalErrorHighlightKeywords;
    public string TerminalWarnHighlightKeywords { get; init; } = DefaultTerminalWarnHighlightKeywords;
    public string GitHubRepository { get; init; } = DefaultGitHubRepository;
    public bool AutoUpdateEnabled { get; init; } = true;
    public bool DebugLoggingEnabled { get; init; }
    public List<string> TerminalTextPalette { get; init; } =
        ["#111111", "#7FE2B8", "#F7C574", "#9CDCFE", "#DCDCAA", "#FF8F8F", "#C586C0", "#7AA2F7"];
    public List<string> TerminalBackgroundPalette { get; init; } =
        ["#FFFFFF", "#F5F5F5", "#000000", "#1E293B", "#173A34", "#312544", "#443125", "#141817"];
}

public sealed class AppSettingsStore
{
    private static readonly SemaphoreSlim SaveLock = new(1, 1);
    private readonly string _path;
    private readonly JsonSerializerOptions _options = new() { WriteIndented = true };

    public AppSettingsStore()
        : this(Path.Combine(AppPaths.LocalDataDirectory, "settings.json"))
    {
    }

    internal AppSettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
        {
            return new AppSettings();
        }

        try
        {
            await using FileStream stream = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<AppSettings>(stream, _options, cancellationToken).ConfigureAwait(false)
                ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await SaveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string temporary = _path + ".tmp";
            await using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, settings, _options, cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, _path, true);
        }
        finally
        {
            SaveLock.Release();
        }
    }
}
