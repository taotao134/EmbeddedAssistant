using System.Text;
using DeviceDebugStudio.App.Dialogs;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Protocol;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Import;
using DeviceDebugStudio.Infrastructure.Persistence;
using DeviceDebugStudio.Infrastructure.Transports;
using DeviceDebugStudio.Infrastructure.Updates;

namespace DeviceDebugStudio.Tests;

/// <summary>
/// 覆盖主界面与调试台体验增强功能的单元测试。
/// </summary>
public sealed class WorkspaceEnhancementsTests
{
    [Fact]
    public async Task AppSettingsStore_PersistsDirectionColoringAndHighlightKeywords()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string settingsPath = Path.Combine(directory, "settings.json");
            AppSettingsStore store = new(settingsPath);
            AppSettings saved = new()
            {
                TerminalDirectionColoringEnabled = false,
                TerminalErrorHighlightKeywords = "FATAL, PANIC",
                TerminalWarnHighlightKeywords = "RETRY, SLOW"
            };

            await store.SaveAsync(saved);
            AppSettings loaded = await store.LoadAsync();

            Assert.False(loaded.TerminalDirectionColoringEnabled);
            Assert.Equal("FATAL, PANIC", loaded.TerminalErrorHighlightKeywords);
            Assert.Equal("RETRY, SLOW", loaded.TerminalWarnHighlightKeywords);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void TerminalRecordItem_MatchesSearch_RespectsCaseSensitiveFlag()
    {
        TerminalRecordItem record = new(
            DateTimeOffset.Now,
            PacketDirection.Receive,
            "COM5",
            9,
            Encoding.UTF8.GetBytes("BootReady"),
            "BootReady",
            false);

        Assert.True(record.MatchesSearch("bootready", displayHex: false, caseSensitive: false));
        Assert.False(record.MatchesSearch("bootready", displayHex: false, caseSensitive: true));
        Assert.True(record.MatchesSearch("BootReady", displayHex: false, caseSensitive: true));
    }

    [Theory]
    [InlineData(8, SerialParity.None, SerialStopBits.One, SerialHandshake.None, "8N1")]
    [InlineData(8, SerialParity.Even, SerialStopBits.One, SerialHandshake.RtsCts, "8E1·RTS")]
    [InlineData(7, SerialParity.Odd, SerialStopBits.Two, SerialHandshake.XOnXOff, "7O2·XON")]
    [InlineData(8, SerialParity.Mark, SerialStopBits.OnePointFive, SerialHandshake.RtsCtsXOnXOff, "8M1.5·RTS/XON")]
    public void SerialOptionsDialog_FormatFrameSummary_FormatsExpectedSummary(
        int dataBits,
        SerialParity parity,
        SerialStopBits stopBits,
        SerialHandshake handshake,
        string expected)
    {
        Assert.Equal(expected, SerialOptionsDialog.FormatFrameSummary(dataBits, parity, stopBits, handshake));
    }

    [Fact]
    public async Task ViewModel_SendValidation_TracksByteCountAndHexErrors()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService update = new(currentVersion: new Version(1, 0, 0));
        await using MainWindowViewModel vm = CreateViewModel(directory, update);

        try
        {
            Assert.False(vm.HasSendValidationError);
            Assert.Equal("0 B", vm.SendValidationSummary);

            vm.SendAsHex = false;
            vm.SelectedLineEnding = "CRLF";
            vm.SelectedSendChecksum = ChecksumKind.None;
            vm.SendText = "AT";
            Assert.False(vm.HasSendValidationError);
            Assert.Equal("4 B", vm.SendValidationSummary);

            vm.SendAsHex = true;
            vm.SendText = "ZZ 01";
            Assert.True(vm.HasSendValidationError);
            Assert.Equal("HEX 格式错误", vm.SendValidationSummary);

            vm.SendText = "AA 5";
            Assert.True(vm.HasSendValidationError);
            Assert.Equal("HEX 格式错误", vm.SendValidationSummary);
            Assert.Equal([0xAA, 0x55], ByteText.ParseHex(@"\xAA\x55"));

            vm.SendText = "AA 55";
            Assert.False(vm.HasSendValidationError);
            Assert.Equal("4 B", vm.SendValidationSummary);

            vm.ClearSendTextCommand.Execute(null);
            Assert.Empty(vm.SendText);
            Assert.False(vm.HasSendValidationError);
            Assert.Equal("0 B", vm.SendValidationSummary);
        }
        finally
        {
            await vm.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_FramePresetsAndFormat_ValidateJsonCorrectly()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService update = new(currentVersion: new Version(1, 0, 0));
        await using MainWindowViewModel vm = CreateViewModel(directory, update);

        try
        {
            vm.LoadPresetFrameTemplate("fixed_sensor");
            Assert.False(vm.HasFrameTemplateError);
            Assert.Contains("定长传感器帧", vm.FrameTemplateJson);
            Assert.Contains("2 个字段", vm.FrameTemplateValidationMessage);

            vm.FrameTemplateJson = """{"Name":"Compact","Mode":"FixedLength","FixedLength":8,"Fields":[]}""";
            vm.FormatFrameTemplateJsonCommand.Execute(null);
            Assert.False(vm.HasFrameTemplateError);
            Assert.Contains("\n", vm.FrameTemplateJson);

            vm.FrameTemplateJson = "{ invalid json";
            Assert.True(vm.HasFrameTemplateError);
            Assert.Contains("模板错误", vm.FrameTemplateValidationMessage);
        }
        finally
        {
            await vm.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_SerialFrameFormatSummary_UpdatesWhenSerialOptionsChange()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService update = new(currentVersion: new Version(1, 0, 0));
        await using MainWindowViewModel vm = CreateViewModel(directory, update);

        try
        {
            Assert.Equal("8N1", vm.SerialFrameFormatSummary);

            vm.DataBits = 7;
            vm.SerialParity = SerialParity.Even;
            vm.SerialStopBits = SerialStopBits.Two;
            vm.SerialHandshake = SerialHandshake.RtsCts;

            Assert.Equal("7E2·RTS", vm.SerialFrameFormatSummary);
        }
        finally
        {
            await vm.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_ApplyHighlightKeywords_NormalizesAndDeduplicates()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService update = new(currentVersion: new Version(1, 0, 0));
        await using MainWindowViewModel vm = CreateViewModel(directory, update);

        try
        {
            vm.ApplyHighlightKeywords("ERROR，fail\nerror", "WARN, timeout");

            Assert.Equal(["ERROR", "fail"], vm.GetErrorHighlightWords());
            Assert.Equal(["WARN", "timeout"], vm.GetWarnHighlightWords());
        }
        finally
        {
            await vm.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    private static MainWindowViewModel CreateViewModel(string directory, OnlineUpdateService updateService) => new(
        new JsonDeviceProfileStore(directory),
        new LegacyConfigImporter(),
        new AppSettingsStore(Path.Combine(directory, "settings.json")),
        new DeviceProfileFileService(),
        new CaptureFileReader(),
        updateService,
        new BleDiscoveryService(),
        new BleGattBrowserService());

    private static string CreateTemporaryDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"DeviceDebugStudio.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
