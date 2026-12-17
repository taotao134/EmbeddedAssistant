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
    private const string Broadcast = "全部客户端（广播）";
    private bool _refreshingPorts;
    private bool _retryPending;
    private string? _retryPort;
    private CancellationTokenSource? _reconnect;
    private DateTimeOffset _connectedAt;
    private long _lastRx, _lastTx;
    [ObservableProperty] private string[] clientTargets = [Broadcast];
    private string _targetClient = Broadcast;
    private bool _refreshingClients;
    public string TargetClient
    {
        get => _targetClient;
        set
        {
            if (!_refreshingClients && !string.IsNullOrWhiteSpace(value) && SetProperty(ref _targetClient, value))
                OnTargetClientChanged(value);
        }
    }
    [ObservableProperty] private string connectionDuration = "";
    [ObservableProperty] private string dropStatus = "丢弃 0";
    [ObservableProperty] private bool hasDrops;
    public bool IsTcpServer => SelectedTransportKind == TransportKind.TcpServer;
    private string? SelectedTarget => IsTcpServer && TargetClient != Broadcast ? TargetClient : null;

    private void OnTargetClientChanged(string value)
    {
        if (value is null) return;
        SendRepeatEnabled = false;
        foreach (var source in _repeatCommands.Values.Concat(_parameterRepeatCommands.Values).ToArray())
            CancelWithoutThrow(source);
        CancelOperation();
        lock (_ansiStreams)
        {
            _ansiTerminal = _ansiStreams.GetValueOrDefault(value) ?? new();
        }
        AnsiTerminalReset?.Invoke();
    }

    private void CancelReconnect()
    {
        _retryPending = false;
        _retryPort = null;
        _reconnect?.Cancel();
        OnPropertyChanged(nameof(ConnectionButtonText));
    }

    private async void ScheduleReconnect()
    {
        if (!AutoReconnect || !IsSerialWorkspace || _manualDisconnect || _disposed != 0) return;
        _retryPort ??= PortName;
        _retryPending = true;
        _reconnect?.Cancel();
        using var retry = new CancellationTokenSource();
        _reconnect = retry;
        OnPropertyChanged(nameof(ConnectionButtonText));
        StatusText = $"等待 {_retryPort} 恢复，每 3 秒重试";
        try
        {
            await Task.Delay(3000, retry.Token);
            if (retry.IsCancellationRequested || !_retryPending || _disposed != 0) return;
            if (string.IsNullOrWhiteSpace(_retryPort) || _retryPort != PortName)
            {
                CancelReconnect();
                StatusText = "原串口已改变，已停止自动重连";
                return;
            }
            _connectionDesired = true;
            EnsureConnectionStateWorker();
        }
        catch (OperationCanceledException) { }
        finally { if (_reconnect == retry) _reconnect = null; }
    }

    [RelayCommand]
    private void ResetCounters()
    {
        Interlocked.Exchange(ref _rxTotal, 0);
        Interlocked.Exchange(ref _txTotal, 0);
        ReceivedBytes = SentBytes = _lastRx = _lastTx = 0;
        _lastRateTimestamp = DateTimeOffset.Now;
        RateText = "RX 0 B/s   TX 0 B/s";
    }

    private void UpdateSessionStats(DateTimeOffset now)
    {
        if (now - _lastRateTimestamp < TimeSpan.FromSeconds(1)) return;
        double seconds = (now - _lastRateTimestamp).TotalSeconds;
        RateText = $"RX {FormatRate((ReceivedBytes - _lastRx) / seconds)}   TX {FormatRate((SentBytes - _lastTx) / seconds)}";
        _lastRx = ReceivedBytes;
        _lastTx = SentBytes;
        _lastRateTimestamp = now;
        if (!IsConnected || _session is null) return;
        var elapsed = now - _connectedAt;
        ConnectionDuration = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        UpdateDrops(_session);
        if (_session.Transport is TcpServerTransport server)
        {
            string[] targets = [Broadcast, .. server.Clients.Order()];
            if (targets.SequenceEqual(ClientTargets)) return;
            string selected = TargetClient;
            // Keep a disconnected destination selected until the operator explicitly switches.
            // Losing a client must never turn a targeted command into a broadcast.
            if (selected != Broadcast && !targets.Contains(selected))
            {
                targets = [.. targets, selected];
                StatusText = $"目标 {selected} 已离线，请重新选择客户端";
            }
            if (targets.SequenceEqual(ClientTargets)) return;
            _refreshingClients = true;
            try { ClientTargets = targets; }
            finally { _refreshingClients = false; }
            OnPropertyChanged(nameof(TargetClient));
        }
    }

    private void UpdateDrops(CommunicationSession session)
    {
        long display = session.DisplayDropCount + Interlocked.Read(ref _terminalPacketDropCount);
        long capture = session.CaptureDropCount;
        long frames = Interlocked.Read(ref _frameDropCount);
        long plot = Interlocked.Read(ref _chartValueDropCount);
        HasDrops = display + capture + frames + plot > 0;
        DropStatus = HasDrops ? $"丢弃 显示 {display} / 捕获 {capture} / 帧 {frames} / 曲线 {plot}" : "丢弃 0";
    }
}
