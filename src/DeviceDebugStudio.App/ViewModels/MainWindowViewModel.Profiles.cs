using System.IO;
using DeviceDebugStudio.Core.Profiles;
using DeviceDebugStudio.Core.Protocol;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Import;
using DeviceDebugStudio.Infrastructure.Persistence;
using Serilog;

namespace DeviceDebugStudio.App.ViewModels;

public partial class MainWindowViewModel
{
    private void ScheduleProfileSave()
    {
        if (_activeProfile is null || _suppressProfileSelection)
        {
            return;
        }
        _profileSaveTimer.Stop();
        _profileSaveTimer.Start();
    }

    private DeviceProfile? CreateActiveProfileSnapshot()
    {
        if (_activeProfile is null)
        {
            return null;
        }
        return BuildCurrentProfile(_activeProfile.Id, ProfileDisplayName);
    }

    private async Task CopyProfilesAsync(string sourceDirectory)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            return;
        }

        Directory.CreateDirectory(AppPaths.ProfilesDirectory);
        foreach (string sourcePath in Directory.EnumerateFiles(sourceDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            string destinationPath = Path.Combine(AppPaths.ProfilesDirectory, Path.GetFileName(sourcePath));
            if (File.Exists(destinationPath))
            {
                continue;
            }

            try
            {
                File.Copy(sourcePath, destinationPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warning(exception, "旧设备配置迁移失败 | 文件={Path}", sourcePath);
            }
        }
    }

    private static bool TryNormalizeDirectory(string? directory, out string resolvedDirectory)
    {
        resolvedDirectory = string.Empty;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            resolvedDirectory = Path.GetFullPath(directory);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private async Task SaveActiveProfileSnapshotAsync(bool showStatus)
    {
        DeviceProfile? snapshot = CreateActiveProfileSnapshot();
        if (snapshot is null)
        {
            return;
        }

        try
        {
            await QueueProfileSave(snapshot).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (showStatus)
            {
                StatusText = $"设备配置保存失败：{exception.Message}";
            }
            return;
        }

        // 自动保存只写文件，不替换整个 Profiles 集合；手动保存时再同步名称等轻量元数据。
        if (showStatus)
        {
            int index = Profiles.ToList().FindIndex(profile => profile.Id == snapshot.Id);
            if (index >= 0 && !string.Equals(Profiles[index].Name, snapshot.Name, StringComparison.Ordinal))
            {
                _suppressProfileSelection = true;
                try
                {
                    Profiles[index] = snapshot;
                    SelectedProfile = snapshot;
                }
                finally
                {
                    _suppressProfileSelection = false;
                }
            }
        }

        if (showStatus)
        {
            StatusText = $"设备配置已保存：{_profileStore.DirectoryPath}";
        }
    }

    private async Task SaveImportedLegacyProfilesAsync(LegacyImportResult result)
    {
        Dictionary<string, DeviceProfile> existing = Profiles.ToDictionary(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (DeviceProfile imported in result.Profiles)
        {
            DeviceProfile profile = existing.TryGetValue(imported.Name, out DeviceProfile? old)
                ? imported with { Id = old.Id }
                : imported;
            await _profileStore.SaveAsync(profile).ConfigureAwait(true);
        }

        await ReloadProfilesAsync().ConfigureAwait(true);
        StatusText = result.Warnings.Count == 0
            ? $"已导入 {result.Profiles.Count} 个设备配置到：{_profileStore.DirectoryPath}"
            : $"已导入 {result.Profiles.Count} 个配置，{result.Warnings.Count} 个警告；位置：{_profileStore.DirectoryPath}";
    }

    private async Task ReloadProfilesAsync(Guid? preferredId = null)
    {
        Guid? selectedId = preferredId ?? SelectedProfile?.Id;
        IReadOnlyList<DeviceProfile> profiles = await _profileStore.LoadAllAsync().ConfigureAwait(true);
        if (_profileStore is JsonDeviceProfileStore jsonStore && jsonStore.LastLoadWarnings.Count > 0)
        {
            foreach (string warning in jsonStore.LastLoadWarnings)
            {
                Log.Warning("加载设备配置失败 | {Warning}", warning);
            }
        }
        _suppressProfileSelection = true;
        try
        {
            Profiles.Clear();
            foreach (DeviceProfile profile in profiles)
            {
                Profiles.Add(profile);
            }
            SelectedProfile = Profiles.FirstOrDefault(profile => profile.Id == selectedId) ?? Profiles.FirstOrDefault();
        }
        finally
        {
            _suppressProfileSelection = false;
        }
        if (SelectedProfile is not null)
        {
            LoadProfile(SelectedProfile);
        }
        else
        {
            _activeProfile = null;
        }
    }

    private DeviceProfile[] GetSelectedProfileDeleteTargets(DeviceProfile selectedProfile)
    {
        string selectedName = NormalizeProfileName(selectedProfile.Name);
        DeviceProfile[] matches = Profiles
            .Where(profile => profile.Id == selectedProfile.Id
                || string.Equals(
                    NormalizeProfileName(profile.Name),
                    selectedName,
                    StringComparison.OrdinalIgnoreCase))
            .DistinctBy(profile => profile.Id)
            .ToArray();
        return matches.Length == 0 ? [selectedProfile] : matches;
    }

    private static string NormalizeProfileName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "未命名设备" : name.Trim();

    private void LoadProfile(DeviceProfile profile)
    {
        SendRepeatEnabled = false;
        StopSendRepeat();
        bool previousSuppression = _suppressProfileSelection;
        bool repairedSscomGroups = false;
        _suppressProfileSelection = true;
        try
        {
            WorkspaceMode mode = profile.WorkspaceMode;
            if (mode == WorkspaceMode.Serial && profile.Transport.Kind != TransportKind.Serial)
            {
                mode = profile.Transport.Kind == TransportKind.BleGatt ? WorkspaceMode.Bluetooth : WorkspaceMode.Network;
            }
            SelectedWorkspaceMode = WorkspaceModes.First(option => option.Mode == mode);
            ProfileName = profile.Name;
            SelectedTransportOption = TransportOptions.First(option => option.Kind == profile.Transport.Kind);
            switch (profile.Transport)
            {
                case SerialTransportSettings serial:
                    PortName = string.IsNullOrWhiteSpace(serial.PortName) && SerialPorts.Count > 0
                        ? SerialPorts[0].PortName
                        : serial.PortName;
                    BaudRate = serial.BaudRate;
                    DataBits = serial.DataBits;
                    SerialParity = serial.Parity;
                    SerialStopBits = serial.StopBits;
                    SerialHandshake = serial.Handshake;
                    DtrEnable = serial.DtrEnable;
                    RtsEnable = serial.RtsEnable;
                    break;
                case TcpClientTransportSettings tcpClient:
                    Host = tcpClient.Host;
                    RemotePort = tcpClient.Port;
                    break;
                case TcpServerTransportSettings tcpServer:
                    LocalAddress = tcpServer.LocalAddress;
                    LocalPort = tcpServer.Port;
                    break;
                case UdpTransportSettings udp:
                    LocalAddress = udp.LocalAddress;
                    LocalPort = udp.LocalPort;
                    Host = udp.RemoteAddress;
                    RemotePort = udp.RemotePort;
                    UdpBroadcast = udp.EnableBroadcast;
                    MulticastAddress = udp.MulticastAddress ?? string.Empty;
                    break;
                case BleGattTransportSettings ble:
                    BleServiceUuid = ble.ServiceUuid;
                    BleReadUuid = ble.ReadCharacteristicUuid;
                    BleWriteUuid = ble.WriteCharacteristicUuid;
                    BleNotifyUuid = ble.NotifyCharacteristicUuid;
                    BleWriteWithoutResponse = ble.WriteWithoutResponse;
                    break;
            }

            TftpClient.ApplyPreferences(profile.Tftp ?? new TftpPreferences());

            SelectedEncodingName = profile.Terminal.EncodingName;
            SelectedQuickCommandDataFormat = NormalizeQuickCommandDataFormat(profile.Terminal.QuickCommandDataFormat);
            SendAsHex = profile.Terminal.SendAsHex;
            AutoReconnect = profile.Terminal.AutoReconnect;
            AnsiResponses = profile.Terminal.AnsiResponses;
            ReceiveAsHex = profile.Terminal.ReceiveAsHex;
            SendRepeatIntervalMs = Math.Clamp(profile.Terminal.SendRepeatIntervalMs, 1, 60_000);
            ReceiveTimeoutMs = Math.Clamp(profile.Terminal.ReceiveTimeoutMs, 1, 5000);
            SelectedLineEnding = profile.Terminal.LineEnding;
            _quickCommandsByCategory.Clear();
            foreach (QuickCommandCategoryOption option in QuickCommandCategories)
            {
                _quickCommandsByCategory[option.Category] = [];
            }
            foreach (QuickCommandGroup group in profile.CommandGroups)
            {
                QuickCommandCategory category = ResolveQuickCommandCategory(profile, group);
                List<QuickCommandItemViewModel> commands = GetQuickCommandCategoryItems(category);
                foreach (QuickCommand command in group.Commands)
                {
                    QuickCommand normalizedCommand = command;
                    if (category == QuickCommandCategory.Sscom
                        && string.Equals(command.LineEnding, "None", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(profile.Terminal.LineEnding, "None", StringComparison.OrdinalIgnoreCase))
                    {
                        normalizedCommand = command with { LineEnding = profile.Terminal.LineEnding };
                    }

                    commands.Add(new QuickCommandItemViewModel(normalizedCommand));
                }
            }
            foreach (List<QuickCommandItemViewModel> commands in _quickCommandsByCategory.Values)
            {
                NormalizePinnedQuickCommandOrders(commands);
            }
            repairedSscomGroups = RemoveDuplicateSscomImportedCommandCopies(profile);
            QuickCommandCategory workspaceCategory = IsSscomImportedProfile(profile)
                ? QuickCommandCategory.Sscom
                : GetQuickCommandCategoryForWorkspace(mode);
            _switchingQuickCommandCategory = true;
            try
            {
                SelectedQuickCommandCategory = QuickCommandCategories.First(item => item.Category == workspaceCategory);
            }
            finally
            {
                _switchingQuickCommandCategory = false;
            }
            ReplaceQuickCommands(GetQuickCommandCategoryItems(SelectedQuickCommandCategory.Category));
            try { LoadFrameTemplates(profile.FrameTemplates.Count > 0 ? profile.FrameTemplates : [profile.FrameTemplate]); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException)
            {
                LoadFrameTemplates([new FrameTemplate()]);
                _invalidTemplates = true;
                StatusText = $"设备帧模板无效，暂用原始模式：{ex.Message}";
            }
            _activeProfile = profile;
        }
        finally
        {
            _suppressProfileSelection = previousSuppression;
        }

        if (repairedSscomGroups)
        {
            ScheduleProfileSave();
        }
    }

    private DeviceProfile BuildCurrentProfile(Guid id, string name) => new()
    {
        Id = id,
        Name = name,
        Description = _activeProfile?.Description ?? string.Empty,
        WorkspaceMode = SelectedWorkspaceMode.Mode,
        Transport = BuildTransportSettings(),
        Terminal = new TerminalPreferences
        {
            EncodingName = SelectedEncodingName,
            QuickCommandDataFormat = NormalizeQuickCommandDataFormat(SelectedQuickCommandDataFormat),
            SendAsHex = SendAsHex,
            AutoReconnect = AutoReconnect,
            AnsiResponses = AnsiResponses,
            ReceiveAsHex = ReceiveAsHex,
            ShowTimestamp = true,
            LineEnding = SelectedLineEnding,
            SendRepeatIntervalMs = Math.Clamp(SendRepeatIntervalMs, 1, 60_000),
            ReceiveTimeoutMs = Math.Clamp(ReceiveTimeoutMs, 1, 5000),
            UiRecordLimit = _activeProfile?.Terminal.UiRecordLimit ?? 100_000
        },
        Tftp = TftpClient.CreatePreferences(),
        CommandGroups = CreateQuickCommandGroups(),
        FrameTemplate = _invalidTemplates ? _activeProfile!.FrameTemplate : _frameTemplate,
        FrameTemplates = _invalidTemplates ? _activeProfile!.FrameTemplates : _frameTemplates.ToList(),
        ChartBindings = _activeProfile?.ChartBindings ?? []
    };
}
