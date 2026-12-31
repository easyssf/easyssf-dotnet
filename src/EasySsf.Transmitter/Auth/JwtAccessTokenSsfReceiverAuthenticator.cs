using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// How access tokens that are JWTs are verified.
/// </summary>
public sealed class SsfJwtAccessTokenOptions : SsfAccessTokenOptions
{
    /// <summary>
    /// Where the keys of the authorization server are. If <see langword="null"/>, the
    /// <c>jwks_uri</c> of its metadata, which is read at the locations of RFC 8414, section 3 and
    /// of OpenID Connect Discovery.
    /// </summary>
    public Uri? JwkSetUri { get; init; }

    /// <summary>
    /// The <c>http</c> URLs that may be called for the metadata and the keys, for development: a
    /// URL, a URL with <c>*</c> at its end, or <c>http://*</c> for any. Everything else is
    /// <c>https</c>.
    /// </summary>
    public IReadOnlyList<string> InsecureUrlPatterns
    {
        get => _insecureUrlPatterns;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            string[] patterns = [.. value];
            SsfUrlPatterns.Validate(patterns);
            _insecureUrlPatterns = patterns;
        }
    }

    private readonly IReadOnlyList<string> _insecureUrlPatterns = [];

    /// <summary>
    /// How much the clocks of the two sides may differ.
    /// </summary>
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the keys are kept before they are fetched again.
    /// </summary>
    public TimeSpan JwkSetCacheLifetime { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Knows the receivers that call with a JWT access token of an authorization server (RFC 9068):
/// the token is typed <c>at+jwt</c>, signed with a key of the authorization server, issued by it
/// for this transmitter (<c>aud</c>), and not expired, for which it has to say when it expires
/// (<c>exp</c>). The scopes decide the access, <c>ssf.manage</c> and <c>ssf.read</c>, and the
/// <c>client_id</c> says which receiver it is, see <see cref="AccessTokenSsfReceiverAuthenticator"/>
/// for what holds for every access token, a token that is bound to its holder included.
/// <para>
/// The metadata and the keys of the authorization server are called over <c>https</c> only, unless
/// a URL is allowed for development; an issuer without a host, or with a query or fragment, is
/// refused before any URL is made of it (RFC 8414, section 2).
/// </para>
/// </summary>
public sealed class JwtAccessTokenSsfReceiverAuthenticator : AccessTokenSsfReceiverAuthenticator, IDisposable
{
    private readonly string _issuer;

    private readonly string _audience;

    private readonly HttpClient _httpClient;

    private readonly SsfJwtAccessTokenOptions _options;

    private readonly SemaphoreSlim _fetching = new(1, 1);

    private volatile KeySet? _keys;

    private Uri? _jwkSetUri;

    /// <param name="issuer">the issuer of the authorization server, the <c>iss</c> of its tokens</param>
    /// <param name="audience">what the tokens for this transmitter are issued for (<c>aud</c>, RFC 9068, section 4), as a rule its issuer</param>
    /// <param name="httpClient">fetches the metadata and the keys</param>
    /// <param name="options">how the tokens are verified, the defaults if <see langword="null"/></param>
    /// <exception cref="ArgumentException">if the issuer, or the URL of the keys, is not one that may be called</exception>
    public JwtAccessTokenSsfReceiverAuthenticator(string issuer, string audience, HttpClient httpClient, SsfJwtAccessTokenOptions? options = null)
        : base(options ??= new SsfJwtAccessTokenOptions())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);
        ArgumentNullException.ThrowIfNull(httpClient);
        _issuer = issuer;
        _audience = audience;
        _httpClient = httpClient;
        _options = options;
        if (_options.JwkSetUri is { } jwkSetUri)
        {
            _jwkSetUri = Allowed(jwkSetUri, "The URL of the keys");
        }
        else
        {
            // refused when the authenticator is made, not with the first request
            MetadataLocations(issuer, _options.InsecureUrlPatterns);
        }
    }

    /// <summary>
    /// Checks that an issuer is one whose metadata has a place: RFC 8414, section 2 has the issuer
    /// of an authorization server as a URL with a host and without a query or a fragment.
    /// <c>https:/login.example/realm</c>, with one slash, has no host, and the locations made of it
    /// would be ones of a host that is not there. Whether the metadata may be called is another
    /// question, which <see cref="MetadataLocations"/> answers: ask this first to say what is wrong
    /// with an issuer.
    /// </summary>
    /// <param name="issuer">the issuer of the authorization server</param>
    /// <returns>the issuer as a URI</returns>
    /// <exception cref="ArgumentException">if the issuer is no such URL, with what it lacks</exception>
    public static Uri CheckIssuer(string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        int colon = issuer.IndexOf(':');
        string scheme = (colon > 0) ? issuer[..colon] : "";
        if (colon <= 0 || issuer.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("The issuer " + SsfUris.ForMessage(issuer) + " is no URL", nameof(issuer));
        }
        if (!scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The issuer " + SsfUris.ForMessage(issuer) + " is no https URL", nameof(issuer));
        }
        // not left to Uri, which takes https:/host/path for https://host/path
        if (!issuer.AsSpan(colon + 1).StartsWith("//") || !Uri.TryCreate(issuer, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException("The issuer " + SsfUris.ForMessage(issuer) + " is no URL of an authorization server: it needs a host, as in https://host/path",
                nameof(issuer));
        }
        if (SsfUris.HasUserInformation(uri))
        {
            throw new ArgumentException("The issuer " + SsfUris.ForMessage(issuer) + " is no URL of an authorization server: it may have no user information",
                nameof(issuer));
        }
        if (issuer.Contains('?') || issuer.Contains('#'))
        {
            throw new ArgumentException("The issuer " + SsfUris.ForMessage(issuer) + " is no URL of an authorization server: it may have no query and no fragment",
                nameof(issuer));
        }
        return uri;
    }

    /// <summary>
    /// Where the metadata of an authorization server is looked for: at the location of RFC 8414,
    /// section 3, where the well-known part comes before the path of the issuer, and at the two
    /// OpenID Connect has, before the path and after it.
    /// </summary>
    /// <param name="issuer">the issuer of the authorization server</param>
    /// <param name="insecureUrlPatterns">the <c>http</c> URLs that may be called, for development</param>
    /// <exception cref="ArgumentException">
    /// if the issuer is no URL with a host, has a query or a fragment (RFC 8414, section 2), or one
    /// of the locations may not be called
    /// </exception>
    public static IReadOnlyList<Uri> MetadataLocations(string issuer, IReadOnlyList<string> insecureUrlPatterns)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(insecureUrlPatterns);
        Uri uri = CheckIssuer(issuer);
        string origin = uri.GetLeftPart(UriPartial.Authority);
        string path = uri.AbsolutePath.TrimEnd('/');
        Uri[] locations =
        [
            new Uri(origin + "/.well-known/oauth-authorization-server" + path),
            new Uri(origin + "/.well-known/openid-configuration" + path),
            new Uri(origin + path + "/.well-known/openid-configuration"),
        ];
        foreach (Uri location in locations)
        {
            if (!MayBeCalled(location, insecureUrlPatterns))
            {
                // the issuer is a URL of an authorization server; it is its metadata that may not be called
                throw new ArgumentException("The metadata of the authorization server " + SsfUris.ForMessage(issuer) + " may not be read without TLS: " + SsfUris.ForMessage(location),
                    nameof(issuer));
            }
        }
        return locations.Distinct().ToArray();
    }

    private Uri Allowed(Uri url, string what)
    {
        return MayBeCalled(url, _options.InsecureUrlPatterns) ? url
            : throw new ArgumentException(what + " of the authorization server " + SsfUris.ForMessage(_issuer) + " must use https: " + SsfUris.ForMessage(url));
    }

    /// <inheritdoc/>
    protected override async ValueTask<SsfAccessToken?> AccessTokenAsync(string token, CancellationToken cancellationToken)
    {
        string[] parts = token.Split('.');
        if (parts.Length != 3 || parts[2].Length == 0)
        {
            return null;
        }
        JsonElement header;
        JsonElement claims;
        byte[] signature;
        try
        {
            header = SsfJson.Parse(Base64Url.DecodeFromChars(parts[0]));
            claims = SsfJson.Parse(Base64Url.DecodeFromChars(parts[1]));
            signature = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
        // RFC 9068, section 2.1: at+jwt, which keeps an ID token or a SET from being taken for an
        // access token; application/at+jwt is the same type written in full
        string? type = header.StringMember("typ");
        if (!"at+jwt".Equals(type, StringComparison.OrdinalIgnoreCase) && !"application/at+jwt".Equals(type, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string? algorithm = header.StringMember("alg");
        if (algorithm is null || !SsfJwk.Algorithms.Contains(algorithm) || claims.StringMember("iss") != _issuer)
        {
            return null;
        }
        if (!await VerifyAsync(header.StringMember("kid"), algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, cancellationToken)
                .ConfigureAwait(false))
        {
            return null;
        }
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        // RFC 9068, section 2.2: exp is required; a token that does not say when it expires is refused
        if (claims.Member("exp") is not { ValueKind: JsonValueKind.Number } exp || !exp.TryGetDouble(out double expiresAt)
                || DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(expiresAt, 253402300799)) <= now - _options.ClockSkew)
        {
            return null;
        }
        if (claims.Member("nbf") is { ValueKind: JsonValueKind.Number } nbf && nbf.TryGetDouble(out double notBefore)
                && DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(notBefore, 253402300799)) > now + _options.ClockSkew)
        {
            return null;
        }
        // RFC 9068, section 4: the token has to be one for this resource server
        JsonElement? aud = claims.Member("aud");
        bool forUs = (aud is { ValueKind: JsonValueKind.String } single) ? single.GetString() == _audience : claims.StringArrayMember("aud").Contains(_audience);
        if (!forUs)
        {
            return null;
        }
        string? clientId = ClientId(claims);
        return (clientId is null) ? null : new SsfAccessToken(token, clientId, Scopes(claims), IsOfTheClient(claims, clientId), Confirmation(claims));
    }

    private async Task<bool> VerifyAsync(string? keyId, string algorithm, byte[] signingInput, byte[] signature, CancellationToken cancellationToken)
    {
        KeySet? keys = _keys;
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        if (keys is null || now - keys.FetchedAt >= _options.JwkSetCacheLifetime || (keyId is not null && !keys.Has(keyId) && now - keys.FetchedAt >= TimeSpan.FromSeconds(30)))
        {
            keys = await FetchAsync(cancellationToken).ConfigureAwait(false);
        }
        return keys is not null && keys.Verify(keyId, algorithm, signingInput, signature);
    }

    private async Task<KeySet?> FetchAsync(CancellationToken cancellationToken)
    {
        await _fetching.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _jwkSetUri ??= await DiscoverAsync(cancellationToken).ConfigureAwait(false);
            if (_jwkSetUri is null)
            {
                return _keys;
            }
            JsonElement? document = await GetJsonAsync(_jwkSetUri, cancellationToken).ConfigureAwait(false);
            if (document?.Member("keys") is { ValueKind: JsonValueKind.Array } keys)
            {
                _keys = new KeySet(keys.EnumerateArray().Where(key => key.ValueKind == JsonValueKind.Object).Select(key => key.Clone()).ToArray(),
                    _options.TimeProvider.GetUtcNow());
            }
            return _keys;
        }
        finally
        {
            _fetching.Release();
        }
    }

    private async Task<Uri?> DiscoverAsync(CancellationToken cancellationToken)
    {
        foreach (Uri location in MetadataLocations(_issuer, _options.InsecureUrlPatterns))
        {
            JsonElement? metadata = await GetJsonAsync(location, cancellationToken).ConfigureAwait(false);
            // RFC 8414, section 3.3: the issuer of the metadata has to be the one that was asked for
            if (metadata?.StringMember("issuer") == _issuer && metadata.Value.StringMember("jwks_uri") is { } jwksUri
                    && Uri.TryCreate(jwksUri, UriKind.Absolute, out Uri? uri) && MayBeCalled(uri, _options.InsecureUrlPatterns))
            {
                return uri;
            }
        }
        return null;
    }

    private async Task<JsonElement?> GetJsonAsync(Uri url, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            JsonElement json = SsfJson.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            return (json.ValueKind == JsonValueKind.Object) ? json : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // a call that failed, whatever it failed with: an HTTP handler of the application
            // may throw another exception than HttpRequestException, and name the URL in it
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _fetching.Dispose();
    }

    /// <summary>
    /// The keys of an authorization server as its JWK Set has them.
    /// </summary>
    private sealed record KeySet(JsonElement[] Keys, DateTimeOffset FetchedAt)
    {
        public bool Has(string keyId)
        {
            return Keys.Any(key => key.StringMember("kid") == keyId);
        }

        public bool Verify(string? keyId, string algorithm, byte[] signingInput, byte[] signature)
        {
            foreach (JsonElement key in Keys)
            {
                if ((keyId is not null && key.StringMember("kid") != keyId) || (key.StringMember("use") is { } use && use != "sig")
                        || (key.StringMember("alg") is { } alg && alg != algorithm))
                {
                    continue;
                }
                if (SsfJwk.Verify(key, algorithm, signingInput, signature))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
