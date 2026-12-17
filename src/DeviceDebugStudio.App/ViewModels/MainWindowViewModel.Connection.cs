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
    private void RequireManualReconnectAfterConfigurationChange()
    {
        CancelReconnect();
        bool connectionActive = _connectionDesired
            || IsConnected
            || _session is not null
            || _connectionAttemptCancellation is not null;
        if (!connectionActive || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        CancelPendingBaudRateHotSwitch();
        _connectionDesired = false;
        _manualDisconnect = true;
        SendRepeatEnabled = false;
        StopSendRepeat();
        _connectionAttemptCancellation?.Cancel();
        IsConnected = false;
        OnPropertyChanged(nameof(ConnectionButtonText));
        EnsureConnectionStateWorker();
    }

    private void EnsureConnectionStateWorker()
    {
        if (Interlocked.CompareExchange(ref _connectionWorkerRunning, 1, 0) == 0)
        {
            _ = ProcessConnectionStateAsync();
        }
    }

    private bool NeedsConnectionStateProcessing() =>
        (!_systemSuspended && _connectionDesired != IsConnected)
        || (!_connectionDesired && _session is not null);

    /// <summary>
    /// 处理 Windows 电源模式切换，睡眠时暂停连接健康判定，唤醒后恢复用户期望的连接。
    /// </summary>
    /// <param name="suspending">是否即将进入睡眠；传入 false 表示系统已唤醒。</param>
    public void HandleSystemPowerModeChanged(bool suspending)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _systemSuspended = suspending;
        if (_session?.Transport is SerialPortTransport serialTransport)
        {
            serialTransport.SetSystemSuspended(suspending);
        }

        if (suspending)
        {
            _connectionAttemptCancellation?.Cancel();
            if (_connectionDesired || IsConnected || _session is not null)
            {
                StatusText = "系统睡眠，连接将在唤醒后恢复…";
            }
            return;
        }

        if (!_connectionDesired || _manualDisconnect)
        {
            return;
        }

        // USB 串口设备可能在唤醒时被 Windows 重新枚举，主动重建会话比复用旧句柄可靠。
        IsConnected = false;
        StatusText = "系统已唤醒，正在恢复连接…";
        OnPropertyChanged(nameof(ConnectionButtonText));
        EnsureConnectionStateWorker();
    }

    private async Task ProcessConnectionStateAsync()
    {
        try
        {
            while (NeedsConnectionStateProcessing())
            {
                if (_connectionDesired && !IsConnected && _session is not null)
                {
                    await DisconnectInternalAsync().ConfigureAwait(true);
                    continue;
                }
                if (_connectionDesired)
                {
                    using CancellationTokenSource source = new();
                    _connectionAttemptCancellation = source;
                    await ConnectInternalAsync(source.Token).ConfigureAwait(true);
                    if (ReferenceEquals(_connectionAttemptCancellation, source))
                    {
                        _connectionAttemptCancellation = null;
                    }
                }
                else
                {
                    await DisconnectInternalAsync().ConfigureAwait(true);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _connectionWorkerRunning, 0);
            if (NeedsConnectionStateProcessing())
            {
                EnsureConnectionStateWorker();
            }
        }
    }

    private async Task ConnectInternalAsync(CancellationToken cancellationToken = default)
    {
        TransportKind connectingKind = SelectedTransportKind;
        IsBusy = true;
        _manualDisconnect = false;
        StatusText = connectingKind == TransportKind.TcpServer ? "正在启动监听…" : "正在连接…";
        CommunicationSession? connectingSession = null;
        try
        {
            WorkspaceMode connectingWorkspace = SelectedWorkspaceMode.Mode;
            TransportSettings settings = BuildTransportSettings();
            ITransport transport = TransportFactory.Create(settings);
            ICaptureStore capture = CaptureCommunication
                ? new SqliteCaptureStore()
                : new NullCaptureStore();
            CommunicationSession newSession = new(SelectedProfile?.Name ?? "快速调试", transport, capture);
            newSession.ReceivePacketHandler = (packet, token) =>
                HandleAnsiTerminalPacketAsync(newSession, packet, token);
            connectingSession = newSession;
            connectingSession.Faulted += OnSessionFaulted;
            ResetStreams();
            await newSession.ConnectAsync(
                    cancellationToken,
                    null)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_connectionDesired || SelectedWorkspaceMode.Mode != connectingWorkspace)
            {
                connectingSession.Faulted -= OnSessionFaulted;
                await connectingSession.DisposeAsync().ConfigureAwait(true);
                connectingSession = null;
                StatusText = _connectionDesired
                    ? connectingKind == TransportKind.TcpServer ? "监听配置已变化，请重新监听" : "连接模式已变化，请重新连接"
                    : GetDisconnectedStatusText(connectingKind);
                return;
            }

            _connectedAt = DateTimeOffset.Now;
            CancelReconnect();
            _session = connectingSession;
            connectingSession = null;
            _consumeCancellation = new CancellationTokenSource();
            CommunicationSession activeSession = _session;
            CancellationToken consumeToken = _consumeCancellation.Token;
            _consumeTask = Task.Run(() => ConsumeSessionAsync(activeSession, consumeToken), CancellationToken.None);
            _connectedWorkspaceMode = connectingWorkspace;
            Interlocked.Exchange(ref _terminalPacketDropCount, 0);
            Interlocked.Exchange(ref _chartValueDropCount, 0);
            Interlocked.Exchange(ref _frameDropCount, 0);
            _lastDisplayDropCount = 0;
            _lastTerminalDropLogCount = 0;
            _lastChartDropLogCount = 0;
            _lastFrameDropLogCount = 0;
            _lastQueueSampleTimestamp = DateTimeOffset.MinValue;
            IsConnected = true;
            StatusText = settings switch
            {
                TcpServerTransportSettings tcpServer => $"已监听：{tcpServer.LocalAddress}:{tcpServer.Port}",
                TcpClientTransportSettings tcpClient => $"已连接：{tcpClient.Host}:{tcpClient.Port}",
                _ => $"已连接：{transport.DisplayName}"
            };
            if (CaptureCommunication)
            {
                StatusText += " · 正在记录通信";
            }
            QueueCaptureConfiguration(CaptureCommunication);
        }
        catch (OperationCanceledException)
        {
            StatusText = _connectionDesired
                ? connectingKind == TransportKind.TcpServer ? "正在重新监听…" : "正在重新连接…"
                : GetDisconnectedStatusText(connectingKind);
        }
        catch (Exception exception)
        {
            StatusText = connectingKind == TransportKind.TcpServer
                ? $"监听失败：{exception.Message}"
                : $"连接失败：{exception.Message}";
            _connectionDesired = false;
            if (_retryPending) ScheduleReconnect();
            OnPropertyChanged(nameof(ConnectionButtonText));
        }
        finally
        {
            if (connectingSession is not null)
            {
                connectingSession.Faulted -= OnSessionFaulted;
                await connectingSession.DisposeAsync().ConfigureAwait(true);
            }
            IsBusy = false;
        }
    }

    private async Task DisconnectInternalAsync()
    {
        TransportKind disconnectingKind = _session?.Transport.Kind ?? SelectedTransportKind;
        await DisconnectSessionAsync(GetDisconnectedStatusText(disconnectingKind)).ConfigureAwait(true);
    }

    private static string GetDisconnectedStatusText(TransportKind kind) => kind == TransportKind.TcpServer
        ? "已停止监听"
        : "已断开连接";

    private async Task DisconnectSessionAsync(string statusText)
    {
        CancelOperation();
        ClientTargets = [Broadcast];
        TargetClient = Broadcast;
        CancellationTokenSource? consume = Interlocked.Exchange(ref _consumeCancellation, null);
        consume?.Cancel();
        CommunicationSession? session = Interlocked.Exchange(ref _session, null);
        Task? consumeTask = Interlocked.Exchange(ref _consumeTask, null);
        if (session is not null)
        {
            session.Faulted -= OnSessionFaulted;
            await session.DisposeAsync().ConfigureAwait(true);
        }
        if (consumeTask is not null)
        {
            try
            {
                await consumeTask.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
        }
        consume?.Dispose();
        ResetStreams();
        _connectedWorkspaceMode = null;
        if (session is not null) UpdateDrops(session);
        ConnectionDuration = "";
        RateText = "RX 0 B/s   TX 0 B/s";
        IsConnected = false;
        StatusText = statusText;
    }

    /// <summary>
    /// 获取串口当前数据位、校验位、停止位及流控的简写摘要（如 8N1）。
    /// </summary>
    public string SerialFrameFormatSummary =>
        Dialogs.SerialOptionsDialog.FormatFrameSummary(DataBits, SerialParity, SerialStopBits, SerialHandshake);

    /// <summary>
    /// 获取串口高级参数的中文详细说明。
    /// </summary>
    public string SerialFrameFormatToolTip =>
        $"串口帧格式：数据位 {DataBits}，校验 {SerialParity}，停止位 {SerialStopBits}，流控 {SerialHandshake}（点击修改）";
}
