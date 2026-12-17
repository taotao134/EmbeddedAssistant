using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeviceDebugStudio.Core.Profiles;
using DeviceDebugStudio.Core.Protocol;
using DeviceDebugStudio.Core.Sessions;
using DeviceDebugStudio.Core.Terminal;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Import;
using DeviceDebugStudio.Infrastructure.Persistence;
using DeviceDebugStudio.Infrastructure.Transports;
using DeviceDebugStudio.Infrastructure.Updates;
using Serilog;
using Wpf.Ui.Appearance;

namespace DeviceDebugStudio.App.ViewModels;

public partial class MainWindowViewModel
{
    private void OnQuickCommandsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_replacingQuickCommands)
        {
            return;
        }

        if (args.OldItems is not null)
        {
            foreach (QuickCommandItemViewModel item in args.OldItems)
            {
                item.PropertyChanged -= OnQuickCommandPropertyChanged;
            }
        }
        if (args.NewItems is not null)
        {
            foreach (QuickCommandItemViewModel item in args.NewItems)
            {
                item.PropertyChanged += OnQuickCommandPropertyChanged;
            }
        }
        QuickCommandsView.Refresh();
        DeleteSelectedQuickCommandsCommand.NotifyCanExecuteChanged();
        StoreCurrentQuickCommands();
        ScheduleProfileSave();
    }

    private void OnQuickCommandPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(QuickCommandItemViewModel.IsExpanded))
        {
            if (sender is QuickCommandItemViewModel { IsExpanded: true } expanded)
            {
                SelectedQuickCommand = expanded;
                foreach (QuickCommandItemViewModel command in QuickCommands)
                {
                    if (!ReferenceEquals(command, expanded) && command.IsExpanded)
                    {
                        command.IsExpanded = false;
                    }
                }
            }
            return;
        }
        if (args.PropertyName is nameof(QuickCommandItemViewModel.IsPinned)
            or nameof(QuickCommandItemViewModel.PinnedOrder))
        {
            ApplyQuickCommandSort();
            QuickCommandsView.Refresh();
            ScheduleProfileSave();
            return;
        }
        if (args.PropertyName == nameof(QuickCommandItemViewModel.IsSelectedForBulkDelete))
        {
            DeleteSelectedQuickCommandsCommand.NotifyCanExecuteChanged();
        }
        if (args.PropertyName is nameof(QuickCommandItemViewModel.Payload)
            or nameof(QuickCommandItemViewModel.Template)
            or nameof(QuickCommandItemViewModel.ResolvedPayload)
            or nameof(QuickCommandItemViewModel.VariableSets))
        {
            RefreshSendCommandAvailability();
        }
        if (sender is QuickCommandItemViewModel changedCommand)
        {
            bool sharedPayloadSettingsChanged = args.PropertyName is nameof(QuickCommandItemViewModel.LineEnding)
                or nameof(QuickCommandItemViewModel.Checksum)
                or nameof(QuickCommandItemViewModel.ChecksumLittleEndian);
            bool directPayloadChanged = args.PropertyName == nameof(QuickCommandItemViewModel.Payload)
                || sharedPayloadSettingsChanged;
            bool parameterPayloadChanged = (args.PropertyName is nameof(QuickCommandItemViewModel.Template)
                or nameof(QuickCommandItemViewModel.ResolvedPayload)
                or nameof(QuickCommandItemViewModel.SelectedVariableSet)
                or nameof(QuickCommandItemViewModel.VariableSets))
                || sharedPayloadSettingsChanged;
            bool mainRepeatStopped = changedCommand.IsRepeating
                && (directPayloadChanged || args.PropertyName == nameof(QuickCommandItemViewModel.RepeatIntervalMs));
            bool parameterRepeatStopped = changedCommand.IsParameterRepeating
                && (parameterPayloadChanged || args.PropertyName == nameof(QuickCommandItemViewModel.ParameterRepeatIntervalMs));
            if (mainRepeatStopped)
            {
                StopQuickCommandMainRepeat(changedCommand);
            }
            if (parameterRepeatStopped)
            {
                StopQuickParameterRepeat(changedCommand);
            }
            if (mainRepeatStopped || parameterRepeatStopped)
            {
                StatusText = mainRepeatStopped && parameterRepeatStopped
                    ? "快捷指令和快捷参数循环发送已停止"
                    : mainRepeatStopped
                        ? "快捷指令循环发送已停止"
                        : "快捷参数循环发送已停止";
            }
        }
        ScheduleProfileSave();
    }

    private void ReplaceQuickCommands(IReadOnlyList<QuickCommandItemViewModel> commands)
    {
        foreach (QuickCommandItemViewModel command in QuickCommands)
        {
            StopQuickCommandRepeat(command);
            command.PropertyChanged -= OnQuickCommandPropertyChanged;
        }

        _replacingQuickCommands = true;
        try
        {
            QuickCommands.ReplaceAll(commands);
        }
        finally
        {
            _replacingQuickCommands = false;
        }

        foreach (QuickCommandItemViewModel command in QuickCommands)
        {
            command.PropertyChanged += OnQuickCommandPropertyChanged;
        }

        SelectedQuickCommand = QuickCommands.FirstOrDefault();
        QuickCommandsView.Refresh();
        DeleteSelectedQuickCommandsCommand.NotifyCanExecuteChanged();
        RefreshSendCommandAvailability();
    }

    private void SelectQuickCommandCategoryForWorkspace(WorkspaceMode workspaceMode)
    {
        QuickCommandCategory category = GetQuickCommandCategoryForWorkspace(workspaceMode);
        QuickCommandCategoryOption option = QuickCommandCategories.First(item => item.Category == category);
        if (SelectedQuickCommandCategory.Category != category)
        {
            SelectedQuickCommandCategory = option;
        }
    }

    private static QuickCommandCategory GetQuickCommandCategoryForWorkspace(WorkspaceMode workspaceMode) => workspaceMode switch
    {
        WorkspaceMode.Network => QuickCommandCategory.Tcp,
        WorkspaceMode.Bluetooth => QuickCommandCategory.Bluetooth,
        _ => QuickCommandCategory.Serial
    };

    private void SwitchQuickCommandCategory(QuickCommandCategory previousCategory, QuickCommandCategory category)
    {
        if (_switchingQuickCommandCategory)
        {
            return;
        }

        _switchingQuickCommandCategory = true;
        try
        {
            StoreQuickCommands(previousCategory);
            ReplaceQuickCommands(GetQuickCommandCategoryItems(category));
        }
        finally
        {
            _switchingQuickCommandCategory = false;
        }
    }

    private List<QuickCommandItemViewModel> GetQuickCommandCategoryItems(QuickCommandCategory category)
    {
        if (!_quickCommandsByCategory.TryGetValue(category, out List<QuickCommandItemViewModel>? commands))
        {
            commands = [];
            _quickCommandsByCategory[category] = commands;
        }
        return commands;
    }

    private void StoreCurrentQuickCommands()
    {
        StoreQuickCommands(SelectedQuickCommandCategory.Category);
    }

    private void StoreQuickCommands(QuickCommandCategory category) =>
        _quickCommandsByCategory[category] = QuickCommands.ToList();

    private List<QuickCommandGroup> CreateQuickCommandGroups()
    {
        StoreCurrentQuickCommands();
        return QuickCommandCategories
            .Select(option => new QuickCommandGroup
            {
                Name = $"{option.Name}指令",
                Category = option.Category,
                Commands = GetQuickCommandCategoryItems(option.Category)
                    .Select(item => item.ToModel())
                    .ToList()
            })
            .Where(group => group.Commands.Count > 0)
            .ToList();
    }

    private static QuickCommandCategory ResolveQuickCommandCategory(
        DeviceProfile profile,
        QuickCommandGroup group)
    {
        if (group.Category != QuickCommandCategory.Serial)
        {
            return group.Category;
        }

        return IsSscomImportedProfile(profile)
            && group.Name.Contains("SSCOM", StringComparison.OrdinalIgnoreCase)
            ? QuickCommandCategory.Sscom
            : QuickCommandCategory.Serial;
    }

    private bool RemoveDuplicateSscomImportedCommandCopies(DeviceProfile profile)
    {
        if (!IsSscomImportedProfile(profile))
        {
            return false;
        }

        List<QuickCommandItemViewModel> sscomCommands = GetQuickCommandCategoryItems(QuickCommandCategory.Sscom);
        if (sscomCommands.Count == 0)
        {
            return false;
        }

        bool removed = false;
        foreach (QuickCommandCategoryOption option in QuickCommandCategories.Where(item => item.Category != QuickCommandCategory.Sscom))
        {
            List<QuickCommandItemViewModel> commands = GetQuickCommandCategoryItems(option.Category);
            if (commands.Count == sscomCommands.Count
                && commands.Select(item => item.Id).SequenceEqual(sscomCommands.Select(item => item.Id)))
            {
                commands.Clear();
                removed = true;
            }
        }
        return removed;
    }

    private static bool IsSscomImportedProfile(DeviceProfile profile) =>
        profile.Description.StartsWith("从 SSCOM 导入：", StringComparison.Ordinal);

    private bool FilterQuickCommand(object item)
    {
        if (item is not QuickCommandItemViewModel command || string.IsNullOrWhiteSpace(QuickCommandSearchText))
        {
            return true;
        }
        return command.Name.Contains(QuickCommandSearchText, StringComparison.CurrentCultureIgnoreCase)
            || command.Payload.Contains(QuickCommandSearchText, StringComparison.CurrentCultureIgnoreCase)
            || command.Template.Contains(QuickCommandSearchText, StringComparison.CurrentCultureIgnoreCase);
    }

    private void ApplyQuickCommandSort()
    {
        QuickCommandsView.SortDescriptions.Clear();
        QuickCommandsView.SortDescriptions.Add(new SortDescription(nameof(QuickCommandItemViewModel.IsPinned), ListSortDirection.Descending));
        QuickCommandsView.SortDescriptions.Add(new SortDescription(nameof(QuickCommandItemViewModel.PinnedOrder), ListSortDirection.Ascending));
        switch (SelectedQuickCommandSort)
        {
            case "使用频率":
                QuickCommandsView.SortDescriptions.Add(new SortDescription(nameof(QuickCommandItemViewModel.UsageCount), ListSortDirection.Descending));
                QuickCommandsView.SortDescriptions.Add(new SortDescription(nameof(QuickCommandItemViewModel.LastUsedAt), ListSortDirection.Descending));
                break;
            case "最近使用":
                QuickCommandsView.SortDescriptions.Add(new SortDescription(nameof(QuickCommandItemViewModel.LastUsedAt), ListSortDirection.Descending));
                break;
        }
    }

    private static void NormalizePinnedQuickCommandOrders(IList<QuickCommandItemViewModel> commands)
    {
        int order = 0;
        foreach (QuickCommandItemViewModel command in commands
                     .Select((item, index) => (item, index))
                     .Where(item => item.item.IsPinned)
                     .OrderBy(item => item.item.PinnedOrder)
                     .ThenBy(item => item.index)
                     .Select(item => item.item))
        {
            command.PinnedOrder = order++;
        }
    }
}
