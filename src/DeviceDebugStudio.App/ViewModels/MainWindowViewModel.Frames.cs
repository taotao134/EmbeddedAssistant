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
    [ObservableProperty]
    private string frameTemplateValidationMessage = "模板有效";

    [ObservableProperty]
    private bool hasFrameTemplateError;

    partial void OnFrameTemplateJsonChanged(string value) => ValidateFrameTemplateJsonPreview();

    /// <summary>
    /// 实时校验编辑框中的帧模板 JSON 语法与字段有效性。
    /// </summary>
    public void ValidateFrameTemplateJsonPreview()
    {
        if (string.IsNullOrWhiteSpace(FrameTemplateJson))
        {
            HasFrameTemplateError = true;
            FrameTemplateValidationMessage = "模板为空";
            return;
        }

        try
        {
            List<FrameTemplate> templates = DeserializeFrameTemplates(FrameTemplateJson);
            ValidateFrameTemplates(templates);
            int fieldCount = templates.Sum(item => item.Fields.Count);
            HasFrameTemplateError = false;
            FrameTemplateValidationMessage = $"模板有效 · {templates.Count} 套模板 / {fieldCount} 个字段";
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException or InvalidDataException)
        {
            HasFrameTemplateError = true;
            FrameTemplateValidationMessage = $"模板错误：{exception.Message}";
        }
    }

    [RelayCommand]
    private void FormatFrameTemplateJson()
    {
        try
        {
            List<FrameTemplate> templates = DeserializeFrameTemplates(FrameTemplateJson);
            ValidateFrameTemplates(templates);
            FrameTemplateJson = SerializeFrameTemplates(templates);
            StatusText = "帧模板 JSON 已格式化";
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException or InvalidDataException)
        {
            HasFrameTemplateError = true;
            FrameTemplateValidationMessage = $"模板错误：{exception.Message}";
            StatusText = $"格式化失败：{exception.Message}";
        }
    }

    /// <summary>
    /// 载入内置常用协议帧解析预设模板到编辑框（需点击“校验并应用模板”生效）。
    /// </summary>
    public void LoadPresetFrameTemplate(string presetKey)
    {
        FrameTemplate preset = presetKey switch
        {
            "fixed_sensor" => new FrameTemplate
            {
                Name = "定长传感器帧",
                MatchOffset = 0,
                MatchHex = "AA 55",
                Mode = FramingMode.FixedLength,
                FixedLength = 8,
                Checksum = ChecksumKind.Crc16Modbus,
                Fields =
                [
                    new FrameField { Name = "温度", Type = FrameFieldType.Int16, Offset = 2, LittleEndian = true, Scale = 0.1, Unit = "°C" },
                    new FrameField { Name = "湿度", Type = FrameFieldType.UInt16, Offset = 4, LittleEndian = true, Scale = 0.1, Unit = "%" }
                ]
            },
            "length_prefixed" => new FrameTemplate
            {
                Name = "变长帧头包",
                MatchOffset = 0,
                MatchHex = "7E",
                Mode = FramingMode.LengthField,
                LengthOffset = 1,
                LengthSize = 1,
                LengthAdjustment = 3,
                Checksum = ChecksumKind.Add8,
                Fields =
                [
                    new FrameField { Name = "命令字", Type = FrameFieldType.UInt8, Offset = 2 },
                    new FrameField { Name = "有效负载", Type = FrameFieldType.Bytes, Offset = 3, Length = 1, LengthFromOffset = 1, OffsetFromLengthOffset = 0 }
                ]
            },
            "ascii_line" => new FrameTemplate
            {
                Name = "CRLF 文本帧",
                Mode = FramingMode.Line,
                DelimiterHex = "0D 0A",
                Fields =
                [
                    new FrameField { Name = "文本行", Type = FrameFieldType.Ascii, Offset = 0, Length = 64 }
                ]
            },
            _ => new FrameTemplate()
        };

        FrameTemplateJson = SerializeTemplate(preset);
        StatusText = $"已载入预设“{preset.Name}”，点击“校验并应用模板”即可生效";
    }

    [RelayCommand]
    private void ApplyFrameTemplate()
    {
        try
        {
            List<FrameTemplate> templates = DeserializeFrameTemplates(FrameTemplateJson);
            LoadFrameTemplates(templates);
            StatusText = templates.Count == 1
                ? "帧模板已应用"
                : $"已应用 {templates.Count} 套帧模板";
            ScheduleProfileSave();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException or InvalidDataException)
        {
            StatusText = $"帧模板无效：{exception.Message}";
        }
    }

    [RelayCommand]
    private void ApplyFramingOptions()
    {
        try { ApplyValidatedFraming(); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException)
        {
            StatusText = $"分帧参数无效：{ex.Message}";
        }
    }

    private void ApplyValidatedFraming()
    {
        FrameTemplate framing = _frameTemplate with
        {
            Mode = SelectedFramingMode,
            DelimiterHex = DelimiterHex,
            FixedLength = Math.Max(1, FixedFrameLength),
            LengthOffset = LengthFieldOffset,
            LengthSize = LengthFieldSize,
            LengthAdjustment = LengthAdjustment,
            IdleGapMs = Math.Max(1, IdleGapMs)
        };
        LoadFrameTemplates(_frameTemplates.Select(template => template with
        {
            Mode = framing.Mode,
            DelimiterHex = framing.DelimiterHex,
            FixedLength = framing.FixedLength,
            LengthOffset = framing.LengthOffset,
            LengthSize = framing.LengthSize,
            LengthAdjustment = framing.LengthAdjustment,
            IdleGapMs = framing.IdleGapMs
        }));
        string modeName = FramingModes.FirstOrDefault(option => option.Mode == SelectedFramingMode)?.Name
            ?? SelectedFramingMode.ToString();
        StatusText = $"已切换分帧：{modeName}";
        ScheduleProfileSave();
    }

    private readonly Dictionary<string, (IFrameCodec Codec, DateTimeOffset Last)> _streams = new();
    public bool FramesVisible { get; set; }
    public event Action<ChartSample>? SampleAdded;
    public event Action? ChartCleared;

    public void ClearChart()
    {
        lock (_frameCodecSync) _pendingChartValues.Clear();
        ChartCleared?.Invoke();
    }

    private void ProcessFrames(TransportPacket packet)
    {
        lock (_frameCodecSync)
        {
            try
            {
                if (_frameTemplate.Mode != FramingMode.Raw || FramesVisible || _frameTemplates.Any(t => t.Fields.Count > 0))
                {
                    if (!_streams.TryGetValue(packet.Endpoint, out var state))
                    {
                        if (_streams.Count >= 128) _streams.Remove(_streams.MinBy(p => p.Value.Last).Key);
                        state = (CreateCodec(_frameTemplate), packet.Timestamp);
                    }
                    _streams[packet.Endpoint] = (state.Codec, packet.Timestamp);
                    EnqueueDecodedFrames(state.Codec.Push(packet.Data, packet.Timestamp), packet.Timestamp, packet.Endpoint);
                }
                if (ChartAutoExtract && !string.IsNullOrWhiteSpace(ChartValuePattern))
                {
                    Match match = Regex.Match(GetSelectedEncoding().GetString(packet.Data), ChartValuePattern,
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30));
                    if (match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                        EnqueueChartValue(new(packet.Timestamp, packet.Endpoint, "文本", value));
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or FormatException or ArgumentException
                or InvalidOperationException or RegexMatchTimeoutException or OverflowException)
            {
                EnqueueFrame(new FrameRecordItem(packet.Timestamp, packet.Data.Length, ByteText.ToHex(packet.Data), exception.Message, false));
            }
        }
    }

    private void FlushIdleFrames(DateTimeOffset now)
    {
        if (OfflineBusy || _frameTemplate.Mode != FramingMode.IdleGap || !Monitor.TryEnter(_frameCodecSync)) return;
        try
        {
            foreach (var (endpoint, state) in _streams)
                if (now - state.Last >= TimeSpan.FromMilliseconds(Math.Max(1, _frameTemplate.IdleGapMs)))
                    EnqueueDecodedFrames(state.Codec.Flush(), state.Last, endpoint);
        }
        finally { Monitor.Exit(_frameCodecSync); }
    }

    private void EnqueueDecodedFrames(IReadOnlyList<byte[]> frames, DateTimeOffset timestamp, string endpoint)
    {
        foreach (byte[] frame in frames)
        {
            FrameTemplate? template = SelectFrameTemplate(frame);
            DecodedFrame decoded = template is null
                ? new DecodedFrame(frame, [], false, "未匹配帧模板")
                : GenericFrameDecoder.Decode(frame, template);
            EnqueueFrame(FrameRecordItem.Create(timestamp, decoded, $"{endpoint} · {template?.Name}"));
            foreach (DecodedField field in decoded.Fields)
                if (field.Value is double numeric)
                    EnqueueChartValue(new(timestamp, endpoint, field.Name + field.Unit, numeric));
        }
    }

    private void EnqueueChartValue(ChartSample sample)
    {
        if (!double.IsFinite(sample.Value)) return;
        if (_pendingChartValues.Count >= MaximumPendingChartValues)
        {
            Interlocked.Increment(ref _chartValueDropCount);
            return;
        }
        _pendingChartValues.Enqueue(sample);
    }

    private long _queuedFrameChars;

    private void EnqueueFrame(FrameRecordItem frame)
    {
        if (_pendingFrames.Count >= MaximumPendingFrames || Interlocked.Read(ref _queuedFrameChars) > 16 * 1024 * 1024)
        {
            Interlocked.Increment(ref _frameDropCount);
            return;
        }

        Interlocked.Add(ref _queuedFrameChars, frame.Hex.Length + frame.Summary.Length);
        _pendingFrames.Enqueue(frame);
    }

    private FrameTemplate? SelectFrameTemplate(ReadOnlySpan<byte> frame)
    {
        foreach (FrameTemplate template in _frameTemplates.Where(template => !string.IsNullOrWhiteSpace(template.MatchHex)))
        {
            if (GenericFrameDecoder.Matches(frame, template))
            {
                return template;
            }
        }

        return _frameTemplates.FirstOrDefault(template => string.IsNullOrWhiteSpace(template.MatchHex));
    }

    private void LoadFrameTemplates(IEnumerable<FrameTemplate> templates)
    {
        List<FrameTemplate> next = templates.ToList();
        ValidateFrameTemplates(next);
        _invalidTemplates = false;
        lock (_frameCodecSync)
        {
            _frameTemplates = next;
            _frameTemplate = next[0];
            _streams.Clear();
        }
        SelectedFramingMode = _frameTemplate.Mode;
        DelimiterHex = _frameTemplate.DelimiterHex;
        FixedFrameLength = _frameTemplate.FixedLength;
        LengthFieldOffset = _frameTemplate.LengthOffset;
        LengthFieldSize = _frameTemplate.LengthSize;
        LengthAdjustment = _frameTemplate.LengthAdjustment;
        IdleGapMs = _frameTemplate.IdleGapMs;
        FrameTemplateJson = SerializeFrameTemplates(_frameTemplates);
        ValidateFrameTemplateJsonPreview();
    }

    private static IFrameCodec CreateCodec(FrameTemplate template) => template.Mode switch
    {
        FramingMode.Line => new LineFrameCodec(ByteText.ParseHex(template.DelimiterHex)),
        FramingMode.Delimiter => new DelimiterFrameCodec(ByteText.ParseHex(template.DelimiterHex)),
        FramingMode.FixedLength => new FixedLengthFrameCodec(Math.Max(1, template.FixedLength)),
        FramingMode.LengthField => new LengthFieldFrameCodec(template.LengthOffset, template.LengthSize, template.LittleEndian, template.LengthAdjustment),
        FramingMode.IdleGap => new IdleGapFrameCodec(TimeSpan.FromMilliseconds(Math.Max(1, template.IdleGapMs))),
        _ => new RawFrameCodec()
    };

    private string SerializeTemplate(FrameTemplate template) => JsonSerializer.Serialize(template, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    });

    private List<FrameTemplate> DeserializeFrameTemplates(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.Array => JsonSerializer.Deserialize<List<FrameTemplate>>(document.RootElement.GetRawText(), _jsonOptions) ?? [],
            JsonValueKind.Object =>
            [JsonSerializer.Deserialize<FrameTemplate>(document.RootElement.GetRawText(), _jsonOptions)
                ?? throw new JsonException("模板为空。 ")],
            _ => throw new JsonException("模板必须是 JSON 对象或数组。 ")
        };
    }

    private static void ValidateFrameTemplates(IEnumerable<FrameTemplate> templates)
    {
        List<FrameTemplate> items = templates.ToList();
        if (items.Count == 0)
        {
            throw new InvalidDataException("至少需要一套帧模板。 ");
        }

        foreach (FrameTemplate template in items)
        {
            if (template is null || template.Fields is null || template.Fields.Any(f => f is null)
                || !Enum.IsDefined(template.Mode) || !Enum.IsDefined(template.Checksum))
                throw new InvalidDataException("帧格式或字段无效。");
            if (template.Mode == FramingMode.LengthField &&
                (template.LengthSize is < 1 or > 4 || template.LengthOffset < 0 || template.LengthOffset > 1048576 - template.LengthSize))
                throw new InvalidDataException("长度宽度应为 1～4 字节，偏移和宽度之和不能超过 1 MiB。");
            if (template.Mode == FramingMode.FixedLength && template.FixedLength is < 1 or > 1048576)
                throw new InvalidDataException("固定长度应为 1～1048576 字节。");
            if (template.Mode is FramingMode.Line or FramingMode.Delimiter &&
                (string.IsNullOrWhiteSpace(template.DelimiterHex) || ByteText.ParseHex(template.DelimiterHex).Length == 0))
                throw new InvalidDataException("请输入有效的十六进制分隔符。");
            if (string.IsNullOrWhiteSpace(template.MatchHex))
            {
                continue;
            }

            if (template.MatchOffset < 0)
            {
                throw new InvalidDataException($"模板“{template.Name}”的 MatchOffset 必须大于等于 0。 ");
            }

            string[] tokens = template.MatchHex
                .Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens.Any(token => token is not ("?" or "??")
                && !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
            {
                throw new FormatException($"模板“{template.Name}”的 MatchHex 不是有效十六进制。 ");
            }
        }
    }

    private string SerializeFrameTemplates(IReadOnlyList<FrameTemplate> templates) => templates.Count == 1
        ? SerializeTemplate(templates[0])
        : JsonSerializer.Serialize(templates, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
            Converters = { new JsonStringEnumConverter() }
        });

}
