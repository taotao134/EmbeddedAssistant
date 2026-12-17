using System.Globalization;
using System.Text;
using DeviceDebugStudio.Core.Protocol;
using DeviceDebugStudio.Core.Transports;

namespace DeviceDebugStudio.App.ViewModels;

public sealed record TerminalRecordItem(
    DateTimeOffset Timestamp,
    PacketDirection Direction,
    string Endpoint,
    int Size,
    byte[] Data,
    string Content,
    bool IsMessage,
    bool? SentAsHex = null)
{
    public bool IsSeparator { get; init; }
    public double SeparatorGapMilliseconds { get; init; }
    public string SeparatorGapText => FormatSeparatorGap(SeparatorGapMilliseconds);

    public string TimeText => IsSeparator ? string.Empty : Timestamp.ToString("HH:mm:ss.fff");

    public string DirectionText => IsSeparator ? string.Empty : Direction switch
    {
        PacketDirection.Receive => "RX",
        PacketDirection.Send => "TX",
        PacketDirection.Information => "INFO",
        PacketDirection.Error => "ERR",
        _ => "-"
    };

    public string GetDisplayContent(bool displayHex)
    {
        if (IsSeparator)
        {
            return SeparatorGapText;
        }
        if (IsMessage)
        {
            return ByteText.EscapeControlCharacters(Content);
        }
        if (displayHex)
        {
            return ByteText.ToHex(Data);
        }
        return Direction == PacketDirection.Send && SentAsHex == true
            ? ByteText.ToEscapedHex(Data)
            : ByteText.EscapeControlCharacters(Content);
    }

    public string GetContinuousTextContent(bool displayHex)
    {
        if (displayHex || IsMessage || Direction == PacketDirection.Send && SentAsHex == true)
        {
            return GetDisplayContent(displayHex);
        }
        return Content;
    }

    public bool MatchesSearch(string? query, bool displayHex) =>
        MatchesSearch(query, displayHex, caseSensitive: false);

    /// <summary>
    /// 判断记录是否匹配搜索词，支持指定是否区分大小写。
    /// </summary>
    public bool MatchesSearch(string? query, bool displayHex, bool caseSensitive)
    {
        string searchText = query?.Trim() ?? string.Empty;
        if (searchText.Length == 0)
        {
            return true;
        }

        StringComparison comparison = caseSensitive
            ? StringComparison.CurrentCulture
            : StringComparison.CurrentCultureIgnoreCase;
        StringComparison ordinalComparison = caseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        if (IsSeparator)
        {
            return SeparatorGapText.Contains(searchText, comparison);
        }

        return (char.IsAsciiDigit(searchText[0]) || searchText[0] is ':' or '.' or '-') && (TimeText.Contains(searchText, ordinalComparison)
            || Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                .Contains(searchText, ordinalComparison)
            || Size.ToString(CultureInfo.InvariantCulture).Contains(searchText, ordinalComparison))
            || GetDisplayContent(displayHex).Contains(searchText, comparison)
            || Endpoint.Contains(searchText, comparison)
            || GetDirectionSearchText().Contains(searchText, comparison);
    }

    private string GetDirectionSearchText() => Direction switch
    {
        PacketDirection.Receive => "RX 收 接收",
        PacketDirection.Send => "TX 发 发送",
        PacketDirection.Information => "INFO 信息",
        PacketDirection.Error => "ERR 错误",
        _ => DirectionText
    };

    public static TerminalRecordItem FromPacket(TransportPacket packet, Encoding encoding)
    {
        bool isMessage = packet.Message is not null;
        string content = packet.Message ?? ByteText.Decode(packet.Data, encoding);
        return new TerminalRecordItem(
            packet.Timestamp,
            packet.Direction,
            packet.Endpoint,
            packet.Data.Length,
            packet.Data.ToArray(),
            content,
            isMessage,
            packet.SentAsHex);
    }

    public static TerminalRecordItem CreateSeparator(DateTimeOffset timestamp, TimeSpan gap) =>
        new(timestamp, PacketDirection.Information, string.Empty, 0, [], string.Empty, true)
        {
            IsSeparator = true,
            SeparatorGapMilliseconds = Math.Max(0, gap.TotalMilliseconds)
        };

    public static string FormatSeparatorGap(double gapMilliseconds) =>
        $"间隔 {Math.Round(Math.Max(0, gapMilliseconds)).ToString("N0", CultureInfo.InvariantCulture)} ms";
}
