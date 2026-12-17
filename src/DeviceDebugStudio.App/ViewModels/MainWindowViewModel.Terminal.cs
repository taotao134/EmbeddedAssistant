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
    private readonly Dictionary<(string, PacketDirection), Decoder> _decoders = new();
    private readonly Dictionary<string, AnsiTerminalSession> _ansiStreams = new();
    private bool _invalidTemplates;
    private int _displayGeneration;
    private bool _merging;
    private CancellationTokenSource? _filterCancellation;
    private int _filterGeneration;
    private string _activeQuery = "";
    private string _activeDirection = "全部";
    private bool _activeHex;
    private bool _activeCaseSensitive;
    private int _filteredEvictions;
    private long _terminalBytes;
    private long _frameCharacters;
    public bool AnsiVisible { get; set; }
    public RangeObservableCollection<TerminalRecordItem> VisibleRecords { get; } = [];
    public event Action? FilterApplied;
    public string[] Directions { get; } = ["全部", "RX", "TX", "异常"];
    [ObservableProperty] private string directionFilter = "全部";
    [ObservableProperty] private bool searchCaseSensitive;
    [ObservableProperty] private string matchStatus = "";
    [ObservableProperty] private bool ansiResponses;
    [ObservableProperty] private bool autoReconnect;
    public WindowLayout? Layout { get; set; }

    partial void OnAutoReconnectChanged(bool value)
    {
        if (!value && _retryPending) ToggleConnection();
        ScheduleProfileSave();
    }
    partial void OnAnsiResponsesChanged(bool value) => ScheduleProfileSave();
    partial void OnSelectedEncodingNameChanged(string value)
    {
        lock (_decoderSync) _decoders.Clear();
        RefreshSendValidation();
        ScheduleProfileSave();
        RestartSendRepeatIfActive();
    }

    private void ResetStreams()
    {
        InvalidateTerminalQueue();
        lock (_decoderSync) _decoders.Clear();
        lock (_frameCodecSync)
        {
            _streams.Clear();
            _pendingFrames.Clear();
            Interlocked.Exchange(ref _queuedFrameChars, 0);
            _pendingChartValues.Clear();
        }
        _terminalWaveSeparatorTracker.Reset();
        ResetAnsiTerminal();
    }

    private void InvalidateTerminalQueue()
    {
        _displayGeneration++;
        _pendingTerminal.Clear();
        _serialTerminalBuffer.Clear();
    }

    private void ClearRecords()
    {
        _filterCancellation?.Cancel();
        _filterGeneration++;
        _terminalBytes = _frameCharacters = 0;
        TerminalRecords.Clear();
        VisibleRecords.Clear();
        _activeQuery = SearchText;
        _activeDirection = DirectionFilter;
        _activeHex = ReceiveAsHex;
        _activeCaseSensitive = SearchCaseSensitive;
        _filteredEvictions = 0;
        UpdateMatchCount();
    }

    private string DecodeIncrementally(TransportPacket packet)
    {
        lock (_decoderSync)
        {
            var key = (packet.Endpoint, packet.Direction);
            if (!_decoders.TryGetValue(key, out var decoder))
            {
                if (_decoders.Count >= 256) _decoders.Remove(_decoders.Keys.First());
                _decoders[key] = decoder = GetSelectedEncoding().GetDecoder();
            }
            char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(packet.Data.Length + 4);
            try
            {
                int written = decoder.GetChars(packet.Data, buffer, false);
                return new string(buffer, 0, written);
            }
            finally { System.Buffers.ArrayPool<char>.Shared.Return(buffer); }
        }
    }

    private async void DrainTerminal()
    {
        if (_merging || (_pendingTerminal.IsEmpty && _serialTerminalBuffer.Count == 0)) return;
        int generation = _displayGeneration;
        var batch = _serialTerminalBuffer;
        int bytes = 0;
        for (int i = 0; i < 500 && bytes < 256 * 1024 && _pendingTerminal.TryDequeue(out var packet); i++)
        {
            bytes += packet.Data.Length;
            batch.Add(packet);
        }
        _serialTerminalBuffer = [];
        IReadOnlyList<TransportPacket> packets = batch;
        if (SelectedTransportKind == TransportKind.Serial && !OfflineBusy)
        {
            TimeSpan gap = TimeSpan.FromMilliseconds(Math.Clamp(TerminalSeparatorEnabled
                ? Math.Min(ReceiveTimeoutMs, TerminalSeparatorIntervalMs) : ReceiveTimeoutMs, 1, 5000));
            _merging = true;
            try
            {
                var result = await Task.Run(() =>
                {
                    int n = TransportPacketCoalescer.GetReadyPrefixCount(batch, DateTimeOffset.Now, Stopwatch.GetTimestamp(), gap);
                    var ready = TransportPacketCoalescer.CoalesceAdjacentReceives(batch.Take(n), gap);
                    batch.RemoveRange(0, n);
                    return ready;
                });
                if (generation != _displayGeneration) return;
                _serialTerminalBuffer = batch;
                packets = result;
            }
            finally { _merging = false; }
        }
        if (packets.Count == 0) return;
        List<TerminalRecordItem> records = new(packets.Count);
        foreach (var packet in packets) AppendFormattedPacket(records, packet);
        AddRecords(records);
    }

    private void AddRecords(List<TerminalRecordItem> records)
    {
        if (records.Count == 0) return;
        foreach (var row in records) _terminalBytes += row.Data.Length + 2L * row.Content.Length;
        TerminalRecords.AddRange(records);
        int limit = Math.Clamp(SelectedProfile?.Terminal.UiRecordLimit ?? 100_000, 1, 500_000);
        const long budget = 64L * 1024 * 1024;
        if (TerminalRecords.Count > limit + TerminalEvictionBatchSize || _terminalBytes > budget)
        {
            int remove = 0;
            long target = _terminalBytes > budget ? budget * 7 / 8 : budget;
            while (remove < TerminalRecords.Count - 1 && (TerminalRecords.Count - remove > limit || _terminalBytes > target))
            {
                var row = TerminalRecords[remove++];
                _terminalBytes -= row.Data.Length + 2L * row.Content.Length;
            }
            int visible = 0;
            for (int i = 0; i < remove && visible < VisibleRecords.Count; i++)
                if (ReferenceEquals(TerminalRecords[i], VisibleRecords[visible])) visible++;
            if (remove > TerminalRecords.Count - records.Count) records.RemoveRange(0, remove - (TerminalRecords.Count - records.Count));
            TerminalRecords.RemoveFirst(remove);
            _filteredEvictions += remove;
            VisibleRecords.RemoveFirst(visible);
        }
        var appended = records.Where(IsTerminalRecordVisible).ToList();
        VisibleRecords.AddRange(appended);
        UpdateMatchCount();
        if (appended.Count > 0) RecordsAppended?.Invoke(appended.Count);
    }

    private void UpdateMatchCount() => MatchStatus = string.IsNullOrWhiteSpace(_activeQuery)
        && _activeDirection == "全部" ? "" : $"{VisibleRecords.Count:N0} 条";

    private static bool Matches(TerminalRecordItem item, string direction, string query, bool hex, bool separators, bool caseSensitive)
    {
        if (direction switch
        {
            "RX" => item.Direction != PacketDirection.Receive,
            "TX" => item.Direction != PacketDirection.Send,
            "异常" => item.Direction != PacketDirection.Error,
            _ => item.IsSeparator && !separators
        }) return false;
        return item.MatchesSearch(query, hex, caseSensitive);
    }

    public bool IsTerminalRecordVisible(TerminalRecordItem item) =>
        Matches(item, _activeDirection, _activeQuery, _activeHex, TerminalSeparatorEnabled, _activeCaseSensitive);

    partial void OnSearchTextChanged(string value) => RefreshTerminalRecordsView(true);
    partial void OnSearchCaseSensitiveChanged(bool value) => RefreshTerminalRecordsView();
    partial void OnDirectionFilterChanged(string value) => RefreshTerminalRecordsView();
    partial void OnReceiveAsHexChanged(bool value)
    {
        RefreshTerminalRecordsView();
        ScheduleProfileSave();
    }

    private async void RefreshTerminalRecordsView(bool debounce = false)
    {
        _filterCancellation?.Cancel();
        using var source = new CancellationTokenSource();
        _filterCancellation = source;
        Dispatcher ui = _uiTimer.Dispatcher;
        int generation = ++_filterGeneration;
        string query = SearchText.Trim();
        string direction = DirectionFilter;
        bool hex = ReceiveAsHex, separators = TerminalSeparatorEnabled, caseSensitive = SearchCaseSensitive;
        try
        {
            if (debounce && query.Length > 0) await Task.Delay(230, source.Token);
            if (generation != _filterGeneration) return;
            var (evicted, snapshot) = await ui.InvokeAsync(() =>
            {
                MatchStatus = "筛选中…";
                return (_filteredEvictions, TerminalRecords.ToArray());
            }, DispatcherPriority.Background, source.Token);
            bool Include(TerminalRecordItem row) => Matches(row, direction, query, hex, separators, caseSensitive);
            var found = await Task.Run(() =>
            {
                List<int> indices = [];
                for (int i = 0; i < snapshot.Length; i++)
                {
                    source.Token.ThrowIfCancellationRequested();
                    if (Include(snapshot[i])) indices.Add(i);
                }
                return indices;
            }, source.Token);
            await ui.InvokeAsync(() =>
            {
                if (generation != _filterGeneration || source.IsCancellationRequested) return;
                int removed = _filteredEvictions - evicted;
                var rows = found.Where(i => i >= removed).Select(i => snapshot[i]).ToList();
                for (int i = Math.Max(0, snapshot.Length - removed); i < TerminalRecords.Count; i++)
                    if (Include(TerminalRecords[i])) rows.Add(TerminalRecords[i]);
                _activeQuery = query;
                _activeDirection = direction;
                _activeHex = hex;
                _activeCaseSensitive = caseSensitive;
                VisibleRecords.ReplaceAll(rows);
                UpdateMatchCount();
                FilterApplied?.Invoke();
            }, DispatcherPriority.Background, source.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref _filterCancellation, null, source);
        }
    }
}
