using System.Text.RegularExpressions;

using EasySsf.Core.Support;

namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// What the issuer of a transmitter and the endpoints it publishes must look like. SSF requires
/// <c>https</c> and an issuer without query or fragment. Loopback addresses (<c>localhost</c>,
/// <c>127.0.0.1</c>, <c>::1</c>) may use <c>http</c>, so that a transmitter on the developer's
/// machine works; <see cref="AllowInsecureHttp"/> extends that to every host, for test setups only.
/// </summary>
/// <param name="AllowInsecureHttp">whether <c>http</c> is accepted for hosts other than loopback</param>
public sealed partial record SsfTransmitterUriPolicy(bool AllowInsecureHttp)
{
    /// <summary>
    /// <c>https</c>, or <c>http</c> on loopback addresses only.
    /// </summary>
    public static SsfTransmitterUriPolicy Default { get; } = new(false);

    /// <summary>
    /// <c>http</c> on any host as well. For development and test setups only: the metadata of the
    /// transmitter decides where keys come from, and without TLS anyone on the path can change it.
    /// </summary>
    public static SsfTransmitterUriPolicy Insecure { get; } = new(true);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*://[^/?#\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteWithAuthority();

    /// <summary>
    /// Whether the URI uses plain <c>http</c>.
    /// </summary>
    public static bool IsInsecure(Uri? uri)
    {
        return uri is { IsAbsoluteUri: true } && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="issuer">the issuer of the transmitter</param>
    /// <returns>the issuer as a URI</returns>
    /// <exception cref="ArgumentException">if the issuer is not acceptable</exception>
    public Uri CheckIssuer(string issuer)
    {
        Uri uri = Parse(issuer, "Transmitter issuer");
        if (issuer.Contains('?') || issuer.Contains('#'))
        {
            throw Refused("Transmitter issuer must not have a query or fragment");
        }
        if (SsfUris.HasUserInformation(uri))
        {
            // an issuer names a transmitter, it is the iss of its SETs: nothing to log in with
            throw Refused("Transmitter issuer must not have user information");
        }
        CheckScheme(uri, "Transmitter issuer");
        return uri;
    }

    /// <param name="uri">an endpoint of the transmitter: its metadata, JWK Set, stream management or poll endpoint</param>
    /// <param name="description">what the endpoint is, for the message of the exception</param>
    /// <exception cref="ArgumentException">if the endpoint is not acceptable</exception>
    public void CheckEndpoint(Uri? uri, string description)
    {
        if (uri is null)
        {
            throw Refused(description + " must not be null");
        }
        string value = uri.OriginalString;
        Parse(value, description);
        if (value.Contains('#'))
        {
            throw Refused(description + " must not have a fragment");
        }
        if (SsfUris.HasUserInformation(uri))
        {
            // nothing of SSF needs it, RFC 9110, section 4.2.4 deprecates it, and a password in a
            // URL ends up where URLs do
            throw Refused(description + " must not have user information");
        }
        CheckScheme(uri, description);
    }

    private static Uri Parse(string? value, string description)
    {
        if (value is null)
        {
            throw Refused(description + " is not a valid URI");
        }
        // asked of the text first: what a path such as /poll is depends on the operating system
        // for Uri, an absolute file URI on Unix and no URI at all on Windows, and the same URL
        // is refused with the same words on both
        if (!AbsoluteWithAuthority().IsMatch(value))
        {
            throw Refused(description + " must be an absolute URI with a host");
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            throw Refused(description + " is not a valid URI");
        }
        if (string.IsNullOrEmpty(uri.Host))
        {
            throw Refused(description + " must be an absolute URI with a host");
        }
        return uri;
    }

    private void CheckScheme(Uri uri, string description)
    {
        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && (AllowInsecureHttp || IsLoopback(uri)))
        {
            return;
        }
        throw Refused(description + " must use https");
    }

    /// <summary>
    /// A URL the policy refuses, said by the policy: what it says is shown where a message is
    /// stored, see <see cref="SsfUris.ReasonOf"/>. It never names the URL, which is one of the
    /// transmitter and may hold a token.
    /// </summary>
    private static ArgumentException Refused(string message)
    {
        return SsfUris.InOwnWords(new ArgumentException(message));
    }

    /// <summary>
    /// Whether the host of the URI is a loopback address: <c>localhost</c> or a name under it,
    /// <c>127.0.0.0/8</c> or <c>::1</c>.
    /// </summary>
    public static bool IsLoopback(Uri uri)
    {
        return EasySsf.Core.Support.SsfUris.IsLoopback(uri);
    }
}
