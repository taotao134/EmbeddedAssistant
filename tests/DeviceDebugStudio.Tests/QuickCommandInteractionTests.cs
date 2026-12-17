using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Profiles;
using DeviceDebugStudio.Infrastructure.Import;
using DeviceDebugStudio.Infrastructure.Persistence;
using DeviceDebugStudio.Infrastructure.Transports;
using DeviceDebugStudio.Infrastructure.Updates;

namespace DeviceDebugStudio.Tests;

public sealed class QuickCommandInteractionTests
{
    [Fact]
    public async Task TerminalOptionsValidateBeforeApplyingAndPreviewUsesActualEncoding()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService update = new(currentVersion: new Version(1, 0, 0));
        await using var vm = CreateViewModel(directory, update);
        Assert.False(vm.AutoReconnect);
        Assert.False(vm.AnsiResponses);
        vm.SendText = "AT";
        vm.SelectedLineEnding = "CRLF";
        Assert.Contains("41 54 0D 0A", vm.PreviewPayload());
        vm.FrameTemplateJson = """{"Mode":"LengthField","LengthSize":5}""";
        vm.ApplyFrameTemplateCommand.Execute(null);
        Assert.Contains("无效", vm.StatusText);
        Assert.Equal(FramingMode.Raw, vm.SelectedFramingMode);
        vm.SelectedFramingMode = FramingMode.Delimiter;
        vm.DelimiterHex = "ZZ";
        vm.ApplyFramingOptionsCommand.Execute(null);
        Assert.Contains("无效", vm.StatusText);
        await vm.DisposeAsync();
        Directory.Delete(directory, true);
    }

    [Fact]
    public void EmptyTemplateUsesDirectPayloadForSchemePreview()
    {
        QuickCommandItemViewModel command = new(new QuickCommand
        {
            Payload = "ads"
        });

        Assert.Equal("ads", command.ResolvedPayload);

        command.Payload = "status";

        Assert.Equal("status", command.ResolvedPayload);
    }

    [Fact]
    public void FixedTemplateTakesPrecedenceOverDirectPayload()
    {
        QuickCommandItemViewModel command = new(new QuickCommand
        {
            Payload = "ads",
            Template = "fixed-command"
        });

        Assert.Equal("fixed-command", command.ResolvedPayload);
    }

    [Fact]
    public async Task AddQuickCommandClearsSearchAndSelectsNewCommand()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService updateService = new(currentVersion: new Version(1, 0, 0));
        MainWindowViewModel viewModel = CreateViewModel(directory, updateService);

        try
        {
            viewModel.QuickCommandSearchText = "不会匹配";

            viewModel.AddQuickCommandCommand.Execute(null);

            QuickCommandItemViewModel command = Assert.Single(viewModel.QuickCommands);
            Assert.Same(command, viewModel.SelectedQuickCommand);
            Assert.Empty(viewModel.QuickCommandSearchText);
            Assert.Contains(command, viewModel.QuickCommandsView.Cast<QuickCommandItemViewModel>());
        }
        finally
        {
            await viewModel.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task BulkDeleteCommandTracksCheckboxSelection()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService updateService = new(currentVersion: new Version(1, 0, 0));
        MainWindowViewModel viewModel = CreateViewModel(directory, updateService);

        try
        {
            QuickCommandItemViewModel command = new(new QuickCommand { Name = "待删除" });
            viewModel.QuickCommands.Add(command);

            Assert.False(viewModel.DeleteSelectedQuickCommandsCommand.CanExecute(null));

            command.IsSelectedForBulkDelete = true;

            Assert.True(viewModel.DeleteSelectedQuickCommandsCommand.CanExecute(null));
            viewModel.DeleteSelectedQuickCommandsCommand.Execute(null);
            Assert.Empty(viewModel.QuickCommands);
        }
        finally
        {
            await viewModel.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task BulkDeleteCommandDeletesTheSelectedCommandWhenNothingIsChecked()
    {
        string directory = CreateTemporaryDirectory();
        using OnlineUpdateService updateService = new(currentVersion: new Version(1, 0, 0));
        MainWindowViewModel viewModel = CreateViewModel(directory, updateService);

        try
        {
            QuickCommandItemViewModel command = new(new QuickCommand { Name = "当前指令" });
            viewModel.QuickCommands.Add(command);
            viewModel.SelectedQuickCommand = command;

            Assert.True(viewModel.DeleteSelectedQuickCommandsCommand.CanExecute(null));
            viewModel.DeleteSelectedQuickCommandsCommand.Execute(null);

            Assert.Empty(viewModel.QuickCommands);
            Assert.Null(viewModel.SelectedQuickCommand);
        }
        finally
        {
            await viewModel.DisposeAsync();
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
