namespace EasySsf.Core.Support;

/// <summary>
/// What both sides ask of a URI.
/// </summary>
public static partial class SsfUris
{
    /// <summary>
    /// Whether the host of the URI is a loopback address: <c>localhost</c> or a name under it,
    /// <c>127.0.0.0/8</c> or <c>::1</c>. A receiver accepts <c>http</c> for a transmitter there,
    /// and a transmitter may have an <c>http</c> issuer there, on the machine of a developer.
    /// </summary>
    public static bool IsLoopback(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }
        return uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A URL for a message, a log line or a detail of the health of an application: where it
    /// leads, without what may be a secret in it. A URL a peer chose, the poll endpoint of a
    /// stream for instance, may hold a token in its query or a password before its host; a message
    /// has the scheme, the host, the port and the path, and says when there was more.
    /// </summary>
    /// <param name="url">the URL, may be <see langword="null"/></param>
    /// <returns>the URL without user information, query and fragment; of what is no URL with a host only its scheme</returns>
    public static string ForMessage(Uri? url)
    {
        if (url is null)
        {
            return "(none)";
        }
        if (!url.IsAbsoluteUri)
        {
            return LeftOut;
        }
        if (string.IsNullOrEmpty(url.Host))
        {
            // not a URL with a host: only what says of what kind it is
            return url.Scheme + ":" + LeftOut;
        }
        string shown = url.Scheme + "://" + url.Host + (url.IsDefaultPort ? "" : ":" + url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string given = url.OriginalString;
        int rest = given.AsSpan().IndexOfAny('?', '#');
        // a URL without a path is shown without one, as it was given
        if (url.AbsolutePath != "/" || ((rest < 0) ? given : given[..rest]).TrimEnd().EndsWith('/'))
        {
            shown += url.AbsolutePath;
        }
        bool cut = url.UserInfo.Length > 0 || rest >= 0;
        return cut ? shown + Rest : shown;
    }

    /// <summary>
    /// The same for text that is a URL, is meant to be one, or is something else: a value of a
    /// configuration that is refused for not being a URL, or the name of a transmitter under which
    /// the same is kept as under a URL. What cannot be read as a URL with a host is cut before
    /// its query and not shown at all if it has user information.
    /// </summary>
    /// <param name="text">the text, may be <see langword="null"/></param>
    /// <returns>a URL without what may be a secret; text that has nothing of a URL as it is</returns>
    public static string ForMessage(string? text)
    {
        if (text is null)
        {
            return "(none)";
        }
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) && !string.IsNullOrEmpty(parsed.Host) && text.Contains("://", StringComparison.Ordinal))
        {
            return ForMessage(parsed);
        }
        // not a URL: what is before its query is shown
        int cut = text.AsSpan().IndexOfAny('?', '#');
        string shown = (cut >= 0) ? text[..cut] : text;
        if (shown.Contains('@'))
        {
            // user information, wherever a URL that cannot be read has it
            return LeftOut;
        }
        return (cut >= 0) ? shown + Rest : shown;
    }

    /// <summary>
    /// A message of something else, an exception of an HTTP client for instance, without the URL
    /// it may quote: every occurrence of the URL is replaced by <see cref="ForMessage(Uri)"/>, and
    /// so are its query, its fragment and its user information where they stand alone.
    /// </summary>
    /// <param name="message">the message, may be <see langword="null"/></param>
    /// <param name="url">the URL that was called</param>
    /// <returns>the message without what the URL may hold of a secret</returns>
    public static string? WithoutSecretsOf(string? message, Uri? url)
    {
        if (message is null || url is null)
        {
            return message;
        }
        string shown = ForMessage(url);
        string scrubbed = message.Replace(url.OriginalString, shown, StringComparison.Ordinal);
        if (url.IsAbsoluteUri)
        {
            scrubbed = scrubbed.Replace(url.AbsoluteUri, shown, StringComparison.Ordinal).Replace(url.ToString(), shown, StringComparison.Ordinal);
            foreach (string part in new[] { url.Query.TrimStart('?'), url.Fragment.TrimStart('#'), url.UserInfo, Uri.UnescapeDataString(url.Query.TrimStart('?')),
                Uri.UnescapeDataString(url.Fragment.TrimStart('#')), Uri.UnescapeDataString(url.UserInfo) })
            {
                if (part.Length > 0)
                {
                    scrubbed = scrubbed.Replace(part, LeftOut, StringComparison.Ordinal);
                }
            }
        }
        return scrubbed;
    }

    /// <summary>
    /// A text of somebody else, the message of an exception or what a transmitter says about an
    /// error, without what the URLs in it may hold of a secret: every URL it quotes is replaced by
    /// <see cref="ForMessage(string)"/>. For a text that is stored, shown by a health check or
    /// logged, where it is not known which URL it quotes.
    /// </summary>
    /// <param name="text">the text, may be <see langword="null"/></param>
    /// <returns>the text with its URLs cut to scheme, host, port and path</returns>
    public static string? WithoutUrlSecrets(string? text)
    {
        if (text is null || !text.Contains("://", StringComparison.Ordinal))
        {
            return text;
        }
        return UrlInText().Replace(text, url => ForMessage(url.Value));
    }

    /// <summary>
    /// An exception and its causes in a line, each by its type and its message without the secrets
    /// of URLs: for a log that would otherwise print the exception with its causes as they are. An
    /// HTTP client, or a handler of the application, may name the URL it called in the message of
    /// a cause.
    /// </summary>
    /// <param name="exception">the exception, may be <see langword="null"/></param>
    /// <returns>the types and messages of the chain, the outermost first</returns>
    public static string Describe(Exception? exception)
    {
        System.Text.StringBuilder chain = new();
        int depth = 0;
        for (Exception? cause = exception; cause is not null && depth < 8; cause = cause.InnerException, depth++)
        {
            if (depth > 0)
            {
                chain.Append("; caused by ");
            }
            chain.Append(cause.GetType().FullName).Append(": ").Append(WithoutUrlSecrets(cause.Message));
        }
        return chain.ToString();
    }

    /// <summary>
    /// Something that looks like a URL in a text, up to what ends it there.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("[A-Za-z][A-Za-z0-9+.-]*://[^\\s\"'<>\\]\\[,;]+")]
    private static partial System.Text.RegularExpressions.Regex UrlInText();

    private const string LeftOut = "(left out)";

    private const string Rest = " (the rest of the URL is left out)";
}
