using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeviceDebugStudio.Core.Protocol;

public static partial class ByteText
{
    public static byte[] ParseInput(string text, bool isHex, Encoding textEncoding) =>
        isHex ? ParseHex(text) : textEncoding.GetBytes(text);

    public static byte[] ParseHex(string text)
    {
        // 先剥离合法的 0x / \x 前缀与常规分隔符，保留非分隔类异常字符以便显式报错。
        string normalized = HexPrefixRegex().Replace(text, string.Empty);
        string compact = HexSeparatorRegex().Replace(normalized, string.Empty);
        if (compact.Length == 0)
        {
            return [];
        }

        foreach (char ch in compact)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                throw new FormatException("HEX 数据包含非法字符，仅允许 0-9、A-F 及常见分隔符。");
            }
        }

        if ((compact.Length & 1) != 0)
        {
            throw new FormatException("HEX 数据必须包含完整字节。 ");
        }

        byte[] result = new byte[compact.Length / 2];
        for (int index = 0; index < result.Length; index++)
        {
            result[index] = byte.Parse(compact.AsSpan(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return result;
    }

    public static string ToHex(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        char[] result = new char[data.Length * 3 - 1];
        const string digits = "0123456789ABCDEF";
        for (int index = 0; index < data.Length; index++)
        {
            int output = index * 3;
            result[output] = digits[data[index] >> 4];
            result[output + 1] = digits[data[index] & 0x0F];
            if (index < data.Length - 1)
            {
                result[output + 2] = ' ';
            }
        }

        return new string(result);
    }

    public static string ToHexCompact(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    public static string ToEscapedHex(ReadOnlySpan<byte> data)
    {
        StringBuilder result = new(data.Length * 4);
        foreach (byte value in data)
        {
            result.Append("\\x").Append(value.ToString("X2", CultureInfo.InvariantCulture));
        }
        return result.ToString();
    }

    public static string Decode(ReadOnlySpan<byte> data, Encoding encoding)
    {
        try
        {
            return encoding.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(data);
        }
    }

    public static string EscapeControlCharacters(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder result = new(text.Length);
        foreach (char value in text)
        {
            switch (value)
            {
                case '\r':
                    result.Append("\\r");
                    break;
                case '\n':
                    result.Append("\\n");
                    break;
                case '\t':
                    result.Append("\\t");
                    break;
                case '\0':
                    result.Append("\\0");
                    break;
                case '\b':
                    result.Append("\\b");
                    break;
                case '\f':
                    result.Append("\\f");
                    break;
                case '\v':
                    result.Append("\\v");
                    break;
                case '\u2028':
                case '\u2029':
                    result.Append("\\u").Append(((int)value).ToString("X4", CultureInfo.InvariantCulture));
                    break;
                default:
                    if (char.IsControl(value))
                    {
                        result.Append("\\x").Append(((int)value).ToString("X2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        result.Append(value);
                    }
                    break;
            }
        }

        return result.ToString();
    }

    public static string NormalizeSscomCommandText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\u0002') < 0)
        {
            return text;
        }

        StringBuilder result = new(text.Length);
        bool previousInputWasSeparator = false;
        foreach (char value in text)
        {
            if (value == '\u0002')
            {
                if (!previousInputWasSeparator && (result.Length == 0 || result[^1] != ','))
                {
                    result.Append(',');
                }
                else if (previousInputWasSeparator)
                {
                    result.Append(',');
                }

                previousInputWasSeparator = true;
                continue;
            }

            if (value == ',' && previousInputWasSeparator && result.Length > 0 && result[^1] == ',')
            {
                previousInputWasSeparator = false;
                continue;
            }

            result.Append(value);
            previousInputWasSeparator = false;
        }

        return result.ToString();
    }

    public static bool TryCreateParameterTemplate(
        string input,
        out string template,
        out IReadOnlyList<string> parameterValues)
    {
        template = input;
        parameterValues = [];
        if (string.IsNullOrWhiteSpace(input)
            || input.IndexOf(',') < 0
            || input.IndexOf('\r') >= 0
            || input.IndexOf('\n') >= 0
            || GetVariableNames(input).Count > 0)
        {
            return false;
        }

        string normalized = NormalizeSscomCommandText(input);
        int firstComma = normalized.IndexOf(',');
        if (firstComma <= 0)
        {
            return false;
        }

        int equalsIndex = normalized.IndexOf('=');
        bool assignmentStyle = equalsIndex >= 0 && equalsIndex < firstComma;
        string prefix;
        string[] values;
        bool prependDelimiter;
        if (assignmentStyle)
        {
            prefix = normalized[..(equalsIndex + 1)];
            values = normalized[(equalsIndex + 1)..].Split(',', StringSplitOptions.None);
            // 兼容 kas+pid=,,, 这类写法：连续逗号表示三个可编辑的空参数位置。
            if (values.Length > 1 && values.All(string.IsNullOrEmpty))
            {
                values = values[..^1];
            }
            prependDelimiter = false;
        }
        else
        {
            string[] fields = normalized.Split(',', StringSplitOptions.None);
            prefix = fields[0];
            values = fields[1..];
            prependDelimiter = true;
        }

        if (string.IsNullOrWhiteSpace(prefix) || values.Length == 0)
        {
            return false;
        }

        StringBuilder generated = new(normalized.Length + values.Length * 8);
        generated.Append(prefix);
        if (prependDelimiter)
        {
            generated.Append(',');
        }
        for (int index = 0; index < values.Length; index++)
        {
            if (index > 0)
            {
                generated.Append(',');
            }
            generated.Append("${param").Append(index + 1).Append('}');
        }

        template = generated.ToString();
        parameterValues = values;
        return true;
    }

    public static string ExpandVariables(string input, IReadOnlyDictionary<string, string> variables) =>
        VariableRegex().Replace(input, match => variables.TryGetValue(match.Groups[1].Value, out string? value) ? value : match.Value);

    public static IReadOnlyList<string> GetVariableNames(string input)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in VariableRegex().Matches(input))
        {
            string name = match.Groups[1].Value;
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    [GeneratedRegex(@"(?<![0-9A-Fa-f])0[xX](?=[0-9A-Fa-f])|\\[xX](?=[0-9A-Fa-f])")]
    private static partial Regex HexPrefixRegex();

    [GeneratedRegex(@"[\s,\-:;_]+")]
    private static partial Regex HexSeparatorRegex();

    [GeneratedRegex(@"\$\{([\p{L}\p{Nl}_][\p{L}\p{Nl}\p{M}\p{N}_]*)\}")]
    private static partial Regex VariableRegex();
}
