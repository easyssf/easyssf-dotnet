namespace EasySsf.Core.Support;

/// <summary>
/// What both sides ask of a URI.
/// </summary>
public static class SsfUris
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
        return cut ? shown + " (the rest of the URL is left out)" : shown;
    }

    /// <summary>
    /// The same for text that may be a URL, the key of a poller for instance: text without
    /// <c>://</c> is none and stays as it is, and what has it and cannot be read is not shown.
    /// </summary>
    /// <param name="text">the text, may be <see langword="null"/></param>
    public static string ForMessage(string? text)
    {
        if (text is null)
        {
            return "(none)";
        }
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            return text;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) ? ForMessage(parsed) : LeftOut;
    }

    private const string LeftOut = "(left out)";
}
