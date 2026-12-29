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
}
