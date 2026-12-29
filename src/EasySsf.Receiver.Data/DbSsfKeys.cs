using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using EasySsf.Core.Support;

namespace EasySsf.Receiver.Data;

/// <summary>
/// The keys of tables: the SHA-256 of what a row is looked up by, in lower-case hex. An issuer is a
/// URL of any length, which is no column to put a unique index on; and a key that is hex compares
/// the same under every collation, where the default ones of MySQL and MariaDB take <c>A</c> for
/// <c>a</c>. The keys are those of the Java library easyssf, so that both find the same row.
/// </summary>
public static class DbSsfKeys
{
    /// <summary>
    /// The key of a list of parts.
    /// </summary>
    /// <param name="parts">
    /// what the key stands for; the same parts in the same order give the same key, and no two lists
    /// of parts the same key
    /// </param>
    /// <returns>the key, 64 characters</returns>
    public static string Of(params string[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        StringBuilder text = new();
        foreach (string part in parts)
        {
            ArgumentNullException.ThrowIfNull(part, nameof(parts));
            // the length keeps ("ab", "c") apart from ("a", "bc")
            text.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
        }
        return OfText(text.ToString());
    }

    /// <summary>
    /// The key of a text.
    /// </summary>
    /// <param name="text">what the key stands for as it is, a document in a canonical form for instance</param>
    /// <returns>the key, 64 characters: the SHA-256 of the text in UTF-8</returns>
    public static string OfText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Bytes(text)));
    }

    /// <summary>
    /// The text in UTF-8. A surrogate without its pair, which is no Unicode and which UTF-8 has no
    /// bytes for, is written as the three bytes its number would have, which no text that is
    /// Unicode has: two texts that differ in such a character have two keys, where an encoder
    /// writes the same replacement for each of them. As the Java library writes them.
    /// </summary>
    private static byte[] Bytes(string text)
    {
        if (SsfUnicode.IsWellFormed(text))
        {
            return Encoding.UTF8.GetBytes(text);
        }
        using MemoryStream bytes = new(text.Length * 3);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                bytes.Write(Encoding.UTF8.GetBytes(text.Substring(i++, 2)));
            }
            else if (char.IsSurrogate(c))
            {
                bytes.WriteByte((byte)(0xE0 | (c >> 12)));
                bytes.WriteByte((byte)(0x80 | ((c >> 6) & 0x3F)));
                bytes.WriteByte((byte)(0x80 | (c & 0x3F)));
            }
            else
            {
                bytes.Write(Encoding.UTF8.GetBytes(c.ToString()));
            }
        }
        return bytes.ToArray();
    }
}
