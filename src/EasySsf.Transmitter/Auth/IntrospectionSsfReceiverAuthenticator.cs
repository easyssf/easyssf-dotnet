using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// How an authorization server is asked about access tokens.
/// </summary>
public sealed class SsfIntrospectionOptions : SsfAccessTokenOptions
{
    /// <summary>
    /// The <c>http</c> URLs that may be called, for development: a URL, a URL with <c>*</c> at its
    /// end, or <c>http://*</c> for any. Everything else is <c>https</c>: the request carries the
    /// access token of a receiver and the secret of the transmitter.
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
    /// How long an answer is kept, at most until the token expires. Zero, the default, asks about
    /// every request, so that a token that was revoked is refused at once.
    /// </summary>
    public TimeSpan CacheDuration { get; init; } = TimeSpan.Zero;
}

/// <summary>
/// Knows the receivers that call with an access token the authorization server is asked about
/// (token introspection, RFC 7662): for opaque tokens, and for tokens whose revocation has to be
/// seen at once. The token is active, issued for this transmitter (<c>aud</c>), not expired if the
/// answer says when it expires, and of this authorization server if the answer names one.
/// <para>
/// A token that is a JWT of another issuer is not sent to this authorization server: an access
/// token is a credential, and one authorization server is not told the tokens of another. See
/// <see cref="AccessTokenSsfReceiverAuthenticator"/> for what holds for every access token.
/// </para>
/// </summary>
public sealed class IntrospectionSsfReceiverAuthenticator : AccessTokenSsfReceiverAuthenticator
{
    private const int MaxCached = 10_000;

    private readonly string _issuer;

    private readonly string _audience;

    private readonly Uri _endpoint;

    private readonly string _credentials;

    private readonly HttpClient _httpClient;

    private readonly SsfIntrospectionOptions _options;

    private readonly ConcurrentDictionary<string, Answer> _cache = new(StringComparer.Ordinal);

    /// <param name="issuer">the issuer of the authorization server</param>
    /// <param name="audience">what the tokens for this transmitter are issued for (<c>aud</c>), as a rule its issuer</param>
    /// <param name="introspectionEndpoint">the introspection endpoint of the authorization server (RFC 7662, section 2)</param>
    /// <param name="clientId">the client the transmitter is at the authorization server</param>
    /// <param name="clientSecret">its secret, sent as <c>client_secret_basic</c></param>
    /// <param name="httpClient">calls the endpoint</param>
    /// <param name="options">how the tokens are asked about, the defaults if <see langword="null"/></param>
    /// <exception cref="ArgumentException">if the endpoint is not one that may be called</exception>
    public IntrospectionSsfReceiverAuthenticator(string issuer, string audience, Uri introspectionEndpoint, string clientId, string clientSecret,
            HttpClient httpClient, SsfIntrospectionOptions? options = null)
        : base(options ??= new SsfIntrospectionOptions())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);
        ArgumentNullException.ThrowIfNull(introspectionEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);
        ArgumentNullException.ThrowIfNull(httpClient);
        if (!MayBeCalled(introspectionEndpoint, options.InsecureUrlPatterns))
        {
            // the value is not named: an endpoint may carry credentials in its URL
            throw new ArgumentException("The introspection endpoint of the authorization server " + SsfUris.ForMessage(issuer) + " must use https", nameof(introspectionEndpoint));
        }
        if (options.CacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentException("CacheDuration must not be negative", nameof(options));
        }
        _issuer = issuer;
        _audience = audience;
        _endpoint = introspectionEndpoint;
        // RFC 6749, section 2.3.1: form-urlencoded before they are joined
        _credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(clientId) + ":" + Uri.EscapeDataString(clientSecret)));
        _httpClient = httpClient;
        _options = options;
    }

    /// <inheritdoc/>
    protected override async ValueTask<SsfAccessToken?> AccessTokenAsync(string token, CancellationToken cancellationToken)
    {
        // a JWT of another issuer is none of this authorization server's, and is not shown to it
        if (UnverifiedIssuer(token) is { } issuerOfJwt && issuerOfJwt != _issuer)
        {
            return null;
        }
        JsonElement? claims = await ActiveClaimsAsync(token, cancellationToken).ConfigureAwait(false);
        if (claims is not { } active)
        {
            return null;
        }
        JsonElement? aud = active.Member("aud");
        bool forUs = (aud is { ValueKind: JsonValueKind.String } single) ? single.GetString() == _audience : active.StringArrayMember("aud").Contains(_audience);
        string? clientId = ClientId(active);
        if (!forUs || clientId is null)
        {
            return null;
        }
        return new SsfAccessToken(token, clientId, Scopes(active), IsOfTheClient(active, clientId), Confirmation(active));
    }

    private async Task<JsonElement?> ActiveClaimsAsync(string token, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        bool cached = _options.CacheDuration > TimeSpan.Zero;
        string? key = cached ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))) : null;
        if (cached && _cache.TryGetValue(key!, out Answer? kept) && now < kept.Until)
        {
            return kept.Claims;
        }
        JsonElement? claims = await IntrospectAsync(token, cancellationToken).ConfigureAwait(false);
        // RFC 7662, section 2.2: active is a boolean, and the one member that is required
        if (claims?.Member("active") is not { ValueKind: JsonValueKind.True })
        {
            return null;
        }
        DateTimeOffset? expiresAt = null;
        if (claims.Value.Member("exp") is { } exp)
        {
            if (exp.ValueKind != JsonValueKind.Number || !exp.TryGetDouble(out double seconds) || !double.IsFinite(seconds))
            {
                return null;
            }
            expiresAt = DateTimeOffset.FromUnixTimeSeconds((long)Math.Clamp(seconds, 0, 253402300799));
            if (expiresAt <= now)
            {
                return null;
            }
        }
        if (claims.Value.Member("iss") is { ValueKind: not JsonValueKind.Null } issuer && !(issuer.ValueKind == JsonValueKind.String && issuer.GetString() == _issuer))
        {
            return null;
        }
        if (cached)
        {
            if (_cache.Count >= MaxCached)
            {
                foreach (KeyValuePair<string, Answer> old in _cache)
                {
                    if (old.Value.Until <= now)
                    {
                        _cache.TryRemove(old);
                    }
                }
                if (_cache.Count >= MaxCached)
                {
                    _cache.Clear();
                }
            }
            DateTimeOffset until = now + _options.CacheDuration;
            _cache[key!] = new Answer(claims.Value, (expiresAt is { } expiry && expiry < until) ? expiry : until);
        }
        return claims;
    }

    private async Task<JsonElement?> IntrospectAsync(string token, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, _endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new FormUrlEncodedContent([new("token", token), new("token_type_hint", "access_token")]);
        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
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
            // an authorization server that cannot be asked vouches for nobody, whatever the call
            // failed with: an HTTP handler of the application may throw another exception than
            // HttpRequestException, and name the URL in it
            return null;
        }
    }

    /// <summary>
    /// The <c>iss</c> of a token that is a JWT, read without any verification, only to tell whose
    /// token it is; <see langword="null"/> for a token that is none.
    /// </summary>
    private static string? UnverifiedIssuer(string token)
    {
        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }
        try
        {
            return SsfJson.Parse(Base64Url.DecodeFromChars(parts[1])).StringMember("iss");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private sealed record Answer(JsonElement Claims, DateTimeOffset Until);
}
