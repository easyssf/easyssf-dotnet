using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Text.Json;

using EasySsf.Core;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Transmitter;

using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EasySsf.Receiver.Set;

/// <summary>
/// <see cref="ISsfSetVerifier"/> that verifies SET signatures against the transmitter's JWK Set
/// and validates the claims required by RFC 8417 and the SSF profile.
/// <para>
/// The JWK Set location is resolved on first use, so a transmitter that is not reachable does not
/// prevent the receiver from starting. The JWK Set is cached and fetched again when a SET is
/// signed with a key that is not in it, at most once per
/// <see cref="SsfSetVerifierOptions.JwkSetRefreshRateLimit"/>. While the JWK Set cannot be fetched,
/// SETs that need it are left for a redelivery and never rejected: an outage says nothing about the
/// key of a SET.
/// </para>
/// <para>
/// <see cref="JsonWebTokenHandler"/> checks the signature and the algorithm only. The claims are
/// parsed once, here, and <c>typ</c>, <c>iss</c>, <c>aud</c>, <c>jti</c>, <c>iat</c>,
/// <c>events</c> and <c>sub_id</c> are checked here, so that the error codes of RFC 8935 stay
/// ours.
/// </para>
/// </summary>
public sealed class JwtSsfSetVerifier : ISsfSetVerifier, IDisposable
{
    /// <summary>
    /// The media type a SET must be explicitly typed with (RFC 8417, section 2.3).
    /// </summary>
    public const string SecEventJwtType = SsfDeliveryProtocol.SetJwtType;

    // draft-jones-jose-update-alg-recommendations-00, section 3: deprecated. ES256K and EdDSA,
    // which the draft names as well, are not among the supported algorithms
    private static readonly HashSet<string> AlgorithmsOn256BitCurves = new(StringComparer.Ordinal) { "ES256" };

    private static readonly MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");

    private static readonly MediaTypeWithQualityHeaderValue JwkSetMediaType = new("application/jwk-set+json");

    private readonly string _issuer;

    private readonly Func<CancellationToken, ValueTask<Uri>> _jwkSetUri;

    private readonly HttpClient _httpClient;

    private readonly SsfSetVerifierOptions _options;

    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };

    private readonly SemaphoreSlim _fetchLock = new(1, 1);

    private readonly Lock _policyLock = new();

    /// <summary>
    /// Replaced as a whole when a policy is added or removed, so that a SET is asked about one
    /// state of the list.
    /// </summary>
    private volatile ISsfSetPolicy[] _policies = [];

    private volatile JwkSetSnapshot? _jwkSet;

    /// <summary>
    /// The last attempt to fetch the JWK Set if it failed, with the number of failures in a row;
    /// <see langword="null"/> once a fetch succeeded.
    /// </summary>
    private volatile FetchFailure? _fetchFailure;

    /// <param name="issuer">the issuer every SET must be issued by</param>
    /// <param name="jwkSetUri">the location of the transmitter's JWK Set</param>
    /// <param name="httpClient">used to fetch the JWK Set</param>
    /// <param name="options">how SETs are verified, the defaults if <see langword="null"/></param>
    /// <param name="logger">warns about accepted algorithms that are being deprecated, nothing if <see langword="null"/></param>
    public JwtSsfSetVerifier(string issuer, Uri jwkSetUri, HttpClient httpClient, SsfSetVerifierOptions? options = null,
            ILogger<JwtSsfSetVerifier>? logger = null)
        : this(issuer, Resolved(jwkSetUri), httpClient, options, logger)
    {
    }

    /// <param name="issuer">the issuer every SET must be issued by</param>
    /// <param name="jwkSetUri">
    /// supplies the location of the transmitter's JWK Set, called once on first use; may throw
    /// <see cref="SsfTransmitterUnavailableException"/>
    /// </param>
    /// <param name="httpClient">used to fetch the JWK Set</param>
    /// <param name="options">how SETs are verified, the defaults if <see langword="null"/></param>
    /// <param name="logger">warns about accepted algorithms that are being deprecated, nothing if <see langword="null"/></param>
    public JwtSsfSetVerifier(string issuer, Func<CancellationToken, ValueTask<Uri>> jwkSetUri, HttpClient httpClient,
            SsfSetVerifierOptions? options = null, ILogger<JwtSsfSetVerifier>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentNullException.ThrowIfNull(jwkSetUri);
        ArgumentNullException.ThrowIfNull(httpClient);
        _issuer = issuer;
        _jwkSetUri = jwkSetUri;
        _httpClient = httpClient;
        _options = options ?? new SsfSetVerifierOptions();
        List<string> deprecated = AcceptedAlgorithms().Where(AlgorithmsOn256BitCurves.Contains).Order(StringComparer.Ordinal).ToList();
        if (deprecated.Count > 0)
        {
            logger?.LogWarning("SETs of {Issuer} may be signed with {Algorithms}: algorithms on 256-bit elliptic curves are being deprecated"
                + " for JOSE, ask the transmitter for RSA with 3072 bits or more, ES384 or ES512", issuer, string.Join(", ", deprecated));
        }
    }

    /// <summary>
    /// The issuer every SET must be issued by.
    /// </summary>
    public string Issuer => _issuer;

    /// <summary>
    /// How SETs are verified. Read for every SET.
    /// </summary>
    public SsfSetVerifierOptions Options => _options;

    /// <summary>
    /// The policies that are asked about a SET, in their order.
    /// </summary>
    public IReadOnlyList<ISsfSetPolicy> Policies => Array.AsReadOnly(_policies);

    /// <summary>
    /// Adds a policy that is asked about every SET once its signature and claims are verified,
    /// after the ones added before: <see cref="SsfSetMaxAgePolicy"/> for the age of a SET by its
    /// events, or one of the application. A SET a policy refuses is not returned.
    /// </summary>
    public void AddPolicy(ISsfSetPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_policyLock)
        {
            _policies = [.. _policies, policy];
        }
    }

    /// <summary>
    /// Adds a policy unless the verifier has one that is equal to it.
    /// </summary>
    /// <returns>whether the policy was added</returns>
    internal bool AddPolicyIfAbsent(ISsfSetPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_policyLock)
        {
            if (_policies.Contains(policy))
            {
                return false;
            }
            _policies = [.. _policies, policy];
            return true;
        }
    }

    /// <summary>
    /// Takes a policy away again that was added: for whoever asks it elsewhere from now on.
    /// </summary>
    /// <returns>whether the policy was among the ones of this verifier</returns>
    public bool RemovePolicy(ISsfSetPolicy policy)
    {
        lock (_policyLock)
        {
            int index = Array.IndexOf(_policies, policy);
            if (index < 0)
            {
                return false;
            }
            _policies = [.. _policies[..index], .. _policies[(index + 1)..]];
            return true;
        }
    }

    private static Func<CancellationToken, ValueTask<Uri>> Resolved(Uri jwkSetUri)
    {
        ArgumentNullException.ThrowIfNull(jwkSetUri);
        return _ => ValueTask.FromResult(jwkSetUri);
    }

    public bool KnowsIssuer(string? issuer)
    {
        return _issuer == issuer;
    }

    public async Task<SsfEventToken> VerifyAsync(string encodedSet, CancellationToken cancellationToken = default)
    {
        ParsedJws jws = Parse(encodedSet);
        IReadOnlySet<string> algorithms = AcceptedAlgorithms();
        if (!algorithms.Contains(jws.Algorithm))
        {
            throw Invalid(SsfSetVerificationException.InvalidKey,
                $"The SET is signed with the algorithm {jws.Algorithm}, which is not accepted");
        }
        IReadOnlyList<JsonWebKey> keys = await SelectKeysAsync(jws, cancellationToken).ConfigureAwait(false);
        if (keys.Count == 0)
        {
            throw Invalid(SsfSetVerificationException.InvalidKey, "The SET is signed with an unknown key");
        }
        TokenValidationParameters parameters = new()
        {
            // typ header and claims are validated by this class
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            RequireExpirationTime = false,
            ValidateTokenReplay = false,
            ValidateIssuerSigningKey = false,
            RequireSignedTokens = true,
            IssuerSigningKeys = keys,
            ValidAlgorithms = algorithms,
        };
        TokenValidationResult result = await _handler.ValidateTokenAsync(encodedSet, parameters).ConfigureAwait(false);
        if (!result.IsValid)
        {
            throw Rejected(result.Exception);
        }
        Validate(jws);
        SsfEventToken eventToken = ToEventToken(jws.Claims);
        foreach (ISsfSetPolicy policy in _policies)
        {
            await policy.CheckAsync(eventToken, cancellationToken).ConfigureAwait(false);
        }
        return eventToken;
    }

    private static SsfSetVerificationException Rejected(Exception? cause)
    {
        return cause switch
        {
            SecurityTokenInvalidSignatureException => Invalid(SsfSetVerificationException.InvalidKey,
                "The signature of the SET is invalid", cause),
            SecurityTokenInvalidAlgorithmException => Invalid(SsfSetVerificationException.InvalidKey,
                "The SET is signed with an algorithm that is not accepted", cause),
            _ => Invalid(SsfSetVerificationException.InvalidRequest,
                "The SET was rejected: " + (cause?.Message ?? "unknown reason"), cause),
        };
    }

    private static ParsedJws Parse(string encodedSet)
    {
        if (string.IsNullOrWhiteSpace(encodedSet))
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET is empty");
        }
        string[] parts = encodedSet.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET is not a JWS in compact serialization");
        }
        JsonElement header;
        JsonElement claims;
        try
        {
            header = SsfJson.Parse(Base64Url.DecodeFromChars(parts[0]));
            claims = SsfJson.Parse(Base64Url.DecodeFromChars(parts[1]));
        }
        catch (FormatException ex)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET is not a JWS in compact serialization", ex);
        }
        catch (JsonException ex)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The header or payload of the SET is not JSON", ex);
        }
        if (header.ValueKind != JsonValueKind.Object || claims.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The header or payload of the SET is not a JSON object");
        }
        string? algorithm = header.StringMember("alg");
        if (algorithm is null || algorithm.Equals("none", StringComparison.OrdinalIgnoreCase) || parts[2].Length == 0)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET is not a signed JWT");
        }
        return new ParsedJws(header, claims, algorithm, header.StringMember("kid"));
    }

    private IReadOnlySet<string> AcceptedAlgorithms()
    {
        HashSet<string> algorithms = new(StringComparer.Ordinal);
        foreach (string name in _options.AcceptedAlgorithms)
        {
            string algorithm = name.Trim();
            if (!SsfSetVerifierOptions.SupportedAlgorithms.Contains(algorithm))
            {
                throw new ArgumentException("Not an asymmetric signature algorithm: " + name);
            }
            algorithms.Add(algorithm);
        }
        if (algorithms.Count == 0)
        {
            throw new ArgumentException("AcceptedAlgorithms must not be empty");
        }
        return algorithms;
    }

    private void Validate(ParsedJws jws)
    {
        string? type = jws.Header.StringMember("typ");
        if (_options.RequireTypeHeader && !SecEventJwtType.Equals(type, StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest,
                "The SET must be typed with a typ header of " + SecEventJwtType);
        }
        JsonElement claims = jws.Claims;
        if (claims.StringMember("iss") != _issuer)
        {
            throw Invalid(SsfSetVerificationException.InvalidIssuer, "The SET was not issued by the expected transmitter");
        }
        IReadOnlyCollection<string> expectedAudiences = ExpectedAudiences();
        if (expectedAudiences.Count > 0 && !Audiences(claims).Intersect(expectedAudiences, StringComparer.Ordinal).Any())
        {
            throw Invalid(SsfSetVerificationException.InvalidAudience, "The SET is not addressed to this receiver");
        }
        if (claims.StringMember("jti") is not { } jti || string.IsNullOrWhiteSpace(jti))
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET has no jti claim");
        }
        if (jti.Length > SsfSetVerifierOptions.MaxJtiLength)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest,
                $"The jti claim of the SET is longer than {SsfSetVerifierOptions.MaxJtiLength} characters");
        }
        if (jti.Contains('\0'))
        {
            // Unicode, and JSON can write it (RFC 8259, section 7), but PostgreSQL does not take it
            // in a text column: the SET could not be recorded as processed. A limit of the
            // receiver like the length, not a rule of a specification
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The jti claim of the SET holds the character U+0000");
        }
        DateTimeOffset? issuedAt = IssuedAt(claims);
        if (issuedAt is null)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET has no iat claim");
        }
        if (issuedAt > _options.TimeProvider.GetUtcNow() + _options.ClockSkew)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET was issued in the future");
        }
        if (claims.Member("events") is not { } events || !events.IsNonEmptyObject())
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET has no events claim");
        }
        foreach (JsonProperty eventOfSet in events.EnumerateObject())
        {
            // RFC 8417, section 2.2: the name of an event is a URI. One without a name is refused
            // here, rather than handed to the handlers next to the real ones
            if (string.IsNullOrWhiteSpace(eventOfSet.Name))
            {
                throw Invalid(SsfSetVerificationException.InvalidRequest, "The SET has an event without an event type");
            }
        }
        if (_options.SubjectCompatibility == SubjectCompatibilityMode.Strict
                && (claims.Member("sub_id") is not { } subjectId || !subjectId.IsNonEmptyObject()))
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest,
                "The SET has no top-level sub_id claim, which SSF 1.0 requires (the subject compatibility mode"
                    + " Legacy accepts SETs of transmitters that put the subject into the event)");
        }
    }

    private IReadOnlyCollection<string> ExpectedAudiences()
    {
        if (_options.ExpectedAudiencesProvider is { } provider)
        {
            return provider() ?? [];
        }
        return _options.ExpectedAudiences.ToArray();
    }

    private static List<string> Audiences(JsonElement claims)
    {
        List<string> audiences = [];
        JsonElement? aud = claims.Member("aud");
        if (aud is { ValueKind: JsonValueKind.String } single)
        {
            audiences.Add(single.GetString()!);
        }
        else if (aud is { ValueKind: JsonValueKind.Array } several)
        {
            foreach (JsonElement audience in several.EnumerateArray())
            {
                if (audience.ValueKind == JsonValueKind.String)
                {
                    audiences.Add(audience.GetString()!);
                }
                else
                {
                    throw Invalid(SsfSetVerificationException.InvalidRequest, "The aud claim of the SET is malformed");
                }
            }
        }
        else if (aud is not null)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The aud claim of the SET is malformed");
        }
        return audiences;
    }

    private static DateTimeOffset? IssuedAt(JsonElement claims)
    {
        if (claims.Member("iat") is not { ValueKind: JsonValueKind.Number } iat)
        {
            return null;
        }
        if (iat.TryGetInt64(out long seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        if (iat.TryGetDouble(out double fraction) && double.IsFinite(fraction))
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)fraction);
        }
        return null;
    }

    private static SsfEventToken ToEventToken(JsonElement claims)
    {
        try
        {
            // the one place a SET is read from its claims, so that the components of a token
            // cannot differ from them
            return SsfEventToken.Parse(claims);
        }
        catch (ArgumentException ex)
        {
            throw Invalid(SsfSetVerificationException.InvalidRequest, "The claims of the SET are malformed: " + ex.Message, ex);
        }
    }

    private static SsfSetVerificationException Invalid(string errorCode, string message, Exception? cause = null)
    {
        return new SsfSetVerificationException(errorCode, message, cause);
    }

    private async ValueTask<IReadOnlyList<JsonWebKey>> SelectKeysAsync(ParsedJws jws, CancellationToken cancellationToken)
    {
        JwkSetSnapshot jwkSet = await GetJwkSetAsync(refresh: false, cancellationToken).ConfigureAwait(false);
        List<JsonWebKey> keys = Matching(jwkSet, jws);
        if (keys.Count == 0 && jws.KeyId is not null)
        {
            // the transmitter may have rotated its keys since the JWK Set was fetched
            jwkSet = await GetJwkSetAsync(refresh: true, cancellationToken).ConfigureAwait(false);
            keys = Matching(jwkSet, jws);
        }
        return keys;
    }

    private List<JsonWebKey> Matching(JwkSetSnapshot jwkSet, ParsedJws jws)
    {
        List<JsonWebKey> keys = [];
        foreach (JsonWebKey key in jwkSet.Keys)
        {
            if (jws.KeyId is not null && key.Kid != jws.KeyId)
            {
                continue;
            }
            if (!string.IsNullOrEmpty(key.Use) && key.Use != JsonWebKeyUseNames.Sig)
            {
                continue;
            }
            if (!string.IsNullOrEmpty(key.Alg) && key.Alg != jws.Algorithm)
            {
                continue;
            }
            if (key.Kty != KeyType(jws.Algorithm))
            {
                continue;
            }
            // an ECDSA algorithm is bound to its curve (RFC 7518, section 3.4)
            if (key.Kty == JsonWebAlgorithmsKeyTypes.EllipticCurve && key.Crv != Curve(jws.Algorithm))
            {
                continue;
            }
            if (key.Kty == JsonWebAlgorithmsKeyTypes.RSA && _options.MinRsaKeySize > 0 && key.KeySize < _options.MinRsaKeySize)
            {
                continue;
            }
            keys.Add(key);
        }
        return keys;
    }

    private static string KeyType(string algorithm)
    {
        return algorithm.StartsWith("ES", StringComparison.Ordinal) ? JsonWebAlgorithmsKeyTypes.EllipticCurve
            : JsonWebAlgorithmsKeyTypes.RSA;
    }

    private static string? Curve(string algorithm)
    {
        return algorithm switch
        {
            "ES256" => "P-256",
            "ES384" => "P-384",
            "ES512" => "P-521",
            _ => null,
        };
    }

    private async ValueTask<JwkSetSnapshot> GetJwkSetAsync(bool refresh, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        JwkSetSnapshot? jwkSet = _jwkSet;
        if (jwkSet is not null && !NeedsFetch(jwkSet, now, refresh))
        {
            return jwkSet;
        }
        await _fetchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            jwkSet = _jwkSet;
            if (jwkSet is not null && !NeedsFetch(jwkSet, now, refresh))
            {
                return jwkSet;
            }
            FetchFailure? failure = _fetchFailure;
            if (failure is { Count: >= 2 } && now - failure.At < _options.JwkSetRetryInterval)
            {
                // the JWK Set could not be fetched a moment ago, twice: the SET is as little to
                // blame as the ones before, and the transmitter is not asked again for each of them
                throw new SsfTransmitterUnavailableException(failure.Cause.Message, failure.Cause);
            }
            Uri uri = jwkSet?.Uri ?? await _jwkSetUri(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<JsonWebKey> keys;
            try
            {
                keys = await FetchJwkSetAsync(uri, cancellationToken).ConfigureAwait(false);
            }
            catch (SsfTransmitterUnavailableException ex)
            {
                _fetchFailure = new FetchFailure(_options.TimeProvider.GetUtcNow(), ex, (failure?.Count ?? 0) + 1);
                throw;
            }
            _fetchFailure = null;
            jwkSet = new JwkSetSnapshot(uri, keys, _options.TimeProvider.GetUtcNow());
            _jwkSet = jwkSet;
            return jwkSet;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private bool NeedsFetch(JwkSetSnapshot jwkSet, DateTimeOffset now, bool refresh)
    {
        TimeSpan age = now - jwkSet.FetchedAt;
        if (age >= _options.JwkSetCacheLifetime)
        {
            return true;
        }
        return refresh && age >= _options.JwkSetRefreshRateLimit;
    }

    private async Task<IReadOnlyList<JsonWebKey>> FetchJwkSetAsync(Uri uri, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        request.Headers.Accept.Add(JwkSetMediaType);
        request.Headers.Accept.Add(JsonMediaType);
        string body;
        try
        {
            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // without the location, which is a URL of the transmitter and may hold a token
                throw new SsfTransmitterUnavailableException($"The JWK Set endpoint answered with status {(int)response.StatusCode}");
            }
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SsfTransmitterUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // the request failed or timed out, whatever it failed with: an HTTP handler of the
            // application that throws another exception than HttpRequestException would
            // otherwise pass for neither a call that failed nor an answer that is wrong. Named by
            // its type, as its message may quote the URL that was called
            throw new SsfTransmitterUnavailableException("Could not retrieve the keys to verify the SET: " + SsfUris.ReasonOf(ex), ex);
        }
        try
        {
            return new JsonWebKeySet(body).Keys.AsReadOnly();
        }
        catch (ArgumentException ex)
        {
            throw new SsfTransmitterUnavailableException("The JWK Set endpoint did not answer with a JWK Set", ex);
        }
    }

    public void Dispose()
    {
        _fetchLock.Dispose();
    }

    private sealed record ParsedJws(JsonElement Header, JsonElement Claims, string Algorithm, string? KeyId);

    private sealed record FetchFailure(DateTimeOffset At, SsfTransmitterUnavailableException Cause, int Count);

    private sealed record JwkSetSnapshot(Uri Uri, IReadOnlyList<JsonWebKey> Keys, DateTimeOffset FetchedAt);
}
