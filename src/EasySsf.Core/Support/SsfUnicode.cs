using System.Text;
using System.Text.Json;

namespace EasySsf.Core.Support;

/// <summary>
/// Text that is not Unicode. A JSON document may hold an escaped surrogate without its pair,
/// <c>"\uD800"</c> (RFC 8259, section 8.2), which a <see cref="string"/> can keep as it is. Such
/// text does not survive where it leaves the process: encoded as UTF-8, in a request or by a
/// database driver, the surrogate is replaced or refused, so that an identifier is no longer the
/// one that was received. <c>System.Text.Json</c> neither reads nor writes it; what has to be
/// said about such text all the same, the report of a SET whose <c>jti</c> it is, is read and
/// written with this class.
/// </summary>
public static class SsfUnicode
{
    /// <summary>
    /// Whether the text is Unicode: every surrogate has its pair.
    /// </summary>
    /// <returns><see langword="true"/> for <see langword="null"/></returns>
    public static bool IsWellFormed(string? text)
    {
        return text is null || IndexOfUnpairedSurrogate(text, 0) < 0;
    }

    /// <summary>
    /// The text as a JSON string, in quotes, with every surrogate without a pair written as the
    /// escape it came as, <c>\uD800</c> (RFC 8259, section 7), which a JSON writer refuses or
    /// replaces.
    /// </summary>
    public static string ToJsonString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder json = new(text.Length + 8);
        json.Append('"');
        int from = 0;
        int unpaired = IndexOfUnpairedSurrogate(text, 0);
        while (unpaired >= 0)
        {
            json.Append(JsonEncodedText.Encode(text.AsSpan(from, unpaired - from)).Value);
            json.Append("\\u").Append(((int)text[unpaired]).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            from = unpaired + 1;
            unpaired = IndexOfUnpairedSurrogate(text, from);
        }
        json.Append(JsonEncodedText.Encode(text.AsSpan(from)).Value);
        return json.Append('"').ToString();
    }

    /// <summary>
    /// Reads the string or the name of a member a reader is at, also one that is not Unicode,
    /// which <see cref="Utf8JsonReader.GetString"/> refuses: an escaped surrogate without its pair
    /// stays in the text as it is.
    /// </summary>
    /// <param name="reader">a reader at a <see cref="JsonTokenType.String"/> or <see cref="JsonTokenType.PropertyName"/> of a document in one piece</param>
    public static string ReadText(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString() ?? "";
        }
        catch (InvalidOperationException) when (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && !reader.HasValueSequence)
        {
            return Unescape(Encoding.UTF8.GetString(reader.ValueSpan));
        }
    }

    /// <summary>
    /// Makes text for a person, a log message or the description of an error, fit for a database:
    /// U+0000, which is Unicode but which PostgreSQL takes in no text column, and every surrogate
    /// without its pair become U+FFFD, the replacement character. Not for an identifier, which
    /// would be another one afterwards.
    /// </summary>
    /// <param name="text">the text, may be <see langword="null"/></param>
    /// <returns>the text with these characters replaced, the same instance if there is none</returns>
    public static string? Storable(string? text)
    {
        if (text is null || (!text.Contains('\0') && IndexOfUnpairedSurrogate(text, 0) < 0))
        {
            return text;
        }
        StringBuilder storable = new(text);
        int unpaired = IndexOfUnpairedSurrogate(text, 0);
        while (unpaired >= 0)
        {
            storable[unpaired] = '\uFFFD';
            unpaired = IndexOfUnpairedSurrogate(text, unpaired + 1);
        }
        return storable.Replace('\0', '\uFFFD').ToString();
    }

    /// <summary>
    /// The text of a JSON string as it is written, without its quotes: the escapes of RFC 8259,
    /// section 7 are replaced, a <c>\u</c> escape by its code unit whatever it is.
    /// </summary>
    private static string Unescape(string raw)
    {
        StringBuilder text = new(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c != '\\' || i + 1 >= raw.Length)
            {
                text.Append(c);
                continue;
            }
            char escape = raw[++i];
            switch (escape)
            {
                case 'b':
                    text.Append('\b');
                    break;
                case 'f':
                    text.Append('\f');
                    break;
                case 'n':
                    text.Append('\n');
                    break;
                case 'r':
                    text.Append('\r');
                    break;
                case 't':
                    text.Append('\t');
                    break;
                case 'u' when i + 4 < raw.Length && ushort.TryParse(raw.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ushort unit):
                    text.Append((char)unit);
                    i += 4;
                    break;
                default:
                    // a quote, a backslash or a slash; the reader has refused anything else
                    text.Append(escape);
                    break;
            }
        }
        return text.ToString();
    }

    private static int IndexOfUnpairedSurrogate(string text, int from)
    {
        for (int i = from; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                return i;
            }
        }
        return -1;
    }
}
