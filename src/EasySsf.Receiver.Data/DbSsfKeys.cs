using System.Globalization;
using System.Security.Cryptography;
using System.Text;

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
    /// UTF-8 as Java encodes it: a surrogate without its pair becomes <c>?</c>, not U+FFFD.
    /// </summary>
    private static readonly Encoding Utf8 = Encoding.GetEncoding("utf-8", new EncoderReplacementFallback("?"), DecoderFallback.ReplacementFallback);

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
        return Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));
    }
}
