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
    /// has the scheme, the host, the port and the path, and says that there was more.
    /// </summary>
    /// <param name="url">the URL, may be <see langword="null"/></param>
    /// <returns>the URL without user information, query and fragment; what cannot be read as a URL is not shown at all</returns>
    public static string ForMessage(Uri? url)
    {
        if (url is null)
        {
            return "(none)";
        }
        return ForMessage(url.OriginalString);
    }

    /// <summary>
    /// The same for a URL as text.
    /// </summary>
    public static string ForMessage(string? url)
    {
        if (url is null)
        {
            return "(none)";
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            // not shown: what is no URL may be anything
            return "(not a URL with a host, " + url.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " characters)";
        }
        string shown = parsed.Scheme + "://" + parsed.Host + (parsed.IsDefaultPort ? "" : ":" + parsed.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + parsed.AbsolutePath;
        bool more = parsed.UserInfo.Length > 0 || parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || url.Contains('#');
        return more ? shown + " (without its user information, query and fragment)" : shown;
    }
}
