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
    private readonly List<string> _history = [];
    private int _historyIndex;
    private string _draft = "";
    private CancellationTokenSource? _operation;
    private IReadOnlyList<TransportPacket> _replay = [];
    private readonly System.Threading.Channels.Channel<TransportPacket> _responses =
        System.Threading.Channels.Channel.CreateBounded<TransportPacket>(1024);
    private volatile bool _listening;
    public bool OfflineBusy { get; private set; }
    [ObservableProperty] private bool operationActive;
    [ObservableProperty] private string sendValidationSummary = "0 B";
    [ObservableProperty] private bool hasSendValidationError;
    [ObservableProperty] private string sendValidationToolTip = "当前待发送字节数（含换行与校验）";

    /// <summary>
    /// 供界面下拉选择的最近发送历史列表（最新在最前）。
    /// </summary>
    public ObservableCollection<string> SendHistoryItems { get; } = [];

    private void RememberSend(string text)
    {
        _history.Remove(text);
        _history.Add(text);
        if (_history.Count > 100) _history.RemoveAt(0);
        _historyIndex = _history.Count;

        SendHistoryItems.Remove(text);
        SendHistoryItems.Insert(0, text);
        while (SendHistoryItems.Count > 30)
        {
            SendHistoryItems.RemoveAt(SendHistoryItems.Count - 1);
        }
    }

    public void BrowseHistory(int delta)
    {
        if (_history.Count == 0 || SendRepeatEnabled) return;
        if (_historyIndex == _history.Count) _draft = SendText;
        _historyIndex = Math.Clamp(_historyIndex + delta, 0, _history.Count);
        SendText = _historyIndex == _history.Count ? _draft : _history[_historyIndex];
    }

    /// <summary>
    /// 将选中的发送历史条目回填到发送输入框。
    /// </summary>
    public void ApplySendHistoryItem(string item)
    {
        if (string.IsNullOrEmpty(item))
        {
            return;
        }

        SendText = item;
        int index = _history.IndexOf(item);
        _historyIndex = index >= 0 ? index : _history.Count;
    }

    [RelayCommand]
    private void ClearSendText() => SendText = string.Empty;

    /// <summary>
    /// 实时计算当前发送内容对应的实际字节数并校验 HEX 格式合法性。
    /// </summary>
    public void RefreshSendValidation()
    {
        if (string.IsNullOrEmpty(SendText))
        {
            HasSendValidationError = false;
            SendValidationSummary = "0 B";
            SendValidationToolTip = "当前待发送内容为空";
            return;
        }

        try
        {
            byte[] bytes = BuildSendPayload(SendText, SendAsHex, SelectedLineEnding, SelectedSendChecksum, ChecksumLittleEndian);
            HasSendValidationError = false;
            SendValidationSummary = $"{bytes.Length} B";
            SendValidationToolTip = $"将实际发送 {bytes.Length} 字节（编码 {SelectedEncodingName}，换行 {SelectedLineEnding}，校验 {SelectedSendChecksum}）";
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            HasSendValidationError = true;
            SendValidationSummary = SendAsHex ? "HEX 格式错误" : "内容格式错误";
            SendValidationToolTip = exception.Message;
        }
    }

    public string PreviewPayload()
    {
        try
        {
            byte[] bytes = BuildSendPayload(SendText, SendAsHex, SelectedLineEnding, SelectedSendChecksum, ChecksumLittleEndian);
            return $"{bytes.Length} 字节\n{ByteText.ToHex(bytes)}";
        }
        catch (Exception ex) { return ex.Message; }
    }

    [RelayCommand]
    private void CancelOperation() => _operation?.Cancel();

    private async Task RunOperationAsync(bool offline, Func<CancellationToken, Task> body, CancellationToken token = default)
    {
        if (_operation != null) { StatusText = "请先停止当前任务"; return; }
        if (offline && (_connectionDesired || _session != null || _retryPending))
        { StatusText = "请先断开连接再查看捕获或回放"; return; }
        if (!offline && !CanUseConnectedSession) { StatusText = "请先连接"; return; }
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        _operation = source;
        OperationActive = true;
        OfflineBusy = offline;
        try { await body(source.Token); }
        catch (OperationCanceledException) { StatusText = "任务已取消"; }
        catch (Exception ex) { StatusText = $"任务失败：{ex.Message}"; }
        finally
        {
            _listening = false;
            while (_responses.Reader.TryRead(out _)) { }
            OfflineBusy = OperationActive = false;
            _operation = null;
        }
    }

    public Task OpenCaptureAsync(string path) => RunOperationAsync(true, async token =>
    {
        StatusText = "正在载入捕获…";
        var result = await Task.Run(() => _captureFileReader.ReadAsync(path, cancellationToken: token), token);
        token.ThrowIfCancellationRequested();
        ClearTerminal();
        _replay = result.Packets;
        List<TerminalRecordItem> batch = [];
        foreach (var packet in _replay)
        {
            token.ThrowIfCancellationRequested();
            AppendFormattedPacket(batch, packet);
            if (batch.Count >= 1000)
            {
                AddRecords(batch);
                batch.Clear();
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
        }
        AddRecords(batch);
        StatusText = $"捕获已载入，最近 {_replay.Count:N0}/{result.TotalPackets:N0} 条，可离线回放";
    });

    [RelayCommand]
    private Task ReplayAsync() => RunOperationAsync(true, async token =>
    {
        if (_replay.Count == 0) { StatusText = "请先打开捕获数据库"; return; }
        ClearTerminal();
        StatusText = "按原始时间回放中（离线）";
        var watch = Stopwatch.StartNew();
        List<TerminalRecordItem> batch = [];
        foreach (var packet in _replay)
        {
            token.ThrowIfCancellationRequested();
            var wait = packet.Timestamp - _replay[0].Timestamp - watch.Elapsed;
            if (wait.TotalMilliseconds > 1)
            {
                if (batch.Count != 0) { AddRecords(batch); batch.Clear(); }
                await Task.Delay(wait, token);
            }
            AppendFormattedPacket(batch, packet);
            if (packet.Direction == PacketDirection.Receive) ProcessFrames(packet);
            if (batch.Count >= 200) { AddRecords(batch); batch.Clear(); await Dispatcher.Yield(DispatcherPriority.Background); }
        }
        AddRecords(batch);
        lock (_frameCodecSync)
            foreach (var (key, state) in _streams)
                if (_frameTemplate.Mode == FramingMode.IdleGap) EnqueueDecodedFrames(state.Codec.Flush(), state.Last, key);
        StatusText = "离线回放完成";
    });

    public Task SendFileAsync(string path, int chunkSize = 256, int intervalMs = 1, CancellationToken cancellationToken = default)
        => RunOperationAsync(false, async token =>
    {
        var session = _session!;
        string? target = SelectedTarget;
        byte[] buffer = new byte[Math.Clamp(chunkSize, 1, 65536)];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, true);
        long sent = 0, last = -200;
        var watch = Stopwatch.StartNew();
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            token.ThrowIfCancellationRequested();
            await session.SendAsync(buffer.AsMemory(0, count), target, token);
            sent += count;
            if (watch.ElapsedMilliseconds - last >= 200)
            {
                last = watch.ElapsedMilliseconds;
                double rate = sent / Math.Max(0.001, watch.Elapsed.TotalSeconds);
                StatusText = $"发送 {100d * sent / stream.Length:F1}% · {FormatRate(rate)} · 剩余 {(stream.Length - sent) / rate:F1} 秒";
            }
            if (intervalMs > 0) await Task.Delay(intervalMs, token);
        }
        StatusText = $"文件发送完成，共 {sent:N0} 字节";
    }, cancellationToken);

    private void ObserveResponse(TransportPacket packet)
    {
        if (_listening) _responses.Writer.TryWrite(packet);
    }

    public Task RunSequenceAsync(string script) => RunOperationAsync(false, async token =>
    {
        var session = _session!;
        string? target = SelectedTarget;
        if (IsTcpServer && target == null) throw new InvalidOperationException("请先选择单个 TCP 客户端");
        var encoding = GetSelectedEncoding();
        List<(string Op, int Timeout, byte[] Data)> steps = [];
        foreach (string line in script.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) throw new FormatException($"指令不完整：{line}");
            string op = parts[0].ToUpperInvariant();
            string arg = parts[1];
            if (op is "HEX" or "TX")
            {
                byte[] bytes = op == "HEX" ? ByteText.ParseHex(arg) : encoding.GetBytes(arg + (SelectedLineEnding switch { "CRLF" => "\r\n", "LF" => "\n", "CR" => "\r", _ => "" }));
                if (bytes.Length == 0) throw new FormatException("空指令");
                steps.Add((op, 0, bytes));
                continue;
            }
            var fields = arg.Split(' ', 2);
            if (op is not ("WAIT" or "EXPECT" or "EXPECTHEX") || !int.TryParse(fields[0], out int ms)
                || ms is < 1 or > 3600000 || (op == "WAIT") != (fields.Length == 1)) throw new FormatException($"语法错误：{line}");
            var expected = op == "WAIT" ? Array.Empty<byte>() : op == "EXPECT" ? encoding.GetBytes(fields[1]) : ByteText.ParseHex(fields[1]);
            if (op != "WAIT" && expected.Length == 0) throw new FormatException("应答不能为空");
            steps.Add((op, ms, expected));
        }
        int index = 0;
        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            StatusText = $"序列 {++index}/{steps.Count} · {step.Op}";
            if (step.Op == "WAIT") { await Task.Delay(step.Timeout, token); continue; }
            if (step.Timeout == 0)
            {
                while (_responses.Reader.TryRead(out _)) { }
                _listening = true;
                await session.SendAsync(step.Data, target, token, step.Op == "HEX");
                continue;
            }
            _listening = true;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(step.Timeout);
            Dictionary<string, byte[]> tails = [];
            try
            {
                while (true)
                {
                    var packet = await _responses.Reader.ReadAsync(deadline.Token);
                    if (target != null && packet.Endpoint != target) continue;
                    byte[] bytes = [.. tails.GetValueOrDefault(packet.Endpoint) ?? [], .. packet.Data];
                    if (bytes.AsSpan().IndexOf(step.Data) >= 0) break;
                    tails[packet.Endpoint] = bytes[Math.Max(0, bytes.Length - step.Data.Length + 1)..];
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException($"第 {index} 步等待超时，序列已停止"); }
        }
        StatusText = $"序列完成，共 {index} 步";
    });
}
