using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

using Microsoft.Extensions.Logging;

namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// <see cref="ISsfTransmitterTokenProvider"/> that obtains access tokens with the OAuth2 client
/// credentials grant (RFC 6749, section 4.4) and caches them until shortly before they expire.
/// <para>
/// The client authenticates with its secret (<c>client_secret_basic</c>, or
/// <c>client_secret_post</c> with <see cref="SsfClientCredentialsOptions.AuthenticateWithRequestBody"/>),
/// or with its TLS client certificate, see <see cref="WithTlsClientAuthentication"/>, or with a JWT
/// it signs with its private key, see <see cref="WithPrivateKeyJwt"/>, or with the key of its
/// certificate, see <see cref="WithCertificateCredential"/>, or with a JWT of the platform it runs
/// on, see <see cref="WithClientAssertion"/>.
/// </para>
/// </summary>
public sealed class ClientCredentialsSsfTransmitterTokenProvider : ISsfTransmitterTokenProvider, IDisposable
{
    private const string ClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    private static readonly TimeSpan ClientAssertionLifetime = TimeSpan.FromSeconds(60);

    private static readonly MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");

    private readonly HttpClient _httpClient;

    private readonly Uri _tokenUri;

    private readonly string? _clientId;

    private readonly string? _clientSecret;

    private readonly AsymmetricAlgorithm? _assertionKey;

    private readonly string? _assertionKeyId;

    /// <summary>
    /// The <c>x5t#S256</c> header of the assertion (RFC 7515, section 4.1.8), <see langword="null"/>
    /// for a client that signs with a key without a certificate.
    /// </summary>
    private readonly string? _assertionCertificateThumbprint;

    /// <summary>
    /// Whether the key was taken from a certificate by this provider, which then disposes of it.
    /// </summary>
    private readonly bool _ownsAssertionKey;

    private readonly ISsfClientAssertionProvider? _assertionProvider;

    private readonly SsfClientCredentialsOptions _options;

    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _accessToken;

    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    /// <summary>
    /// A provider for a client that authenticates with its secret.
    /// </summary>
    /// <param name="httpClient">calls the token endpoint</param>
    /// <param name="tokenUri">the token endpoint of the authorization server of the transmitter</param>
    /// <param name="clientId">the client identifier of the receiver</param>
    /// <param name="clientSecret">the client secret of the receiver</param>
    /// <param name="options">scopes, authentication method and expiry handling, the defaults if <see langword="null"/></param>
    public ClientCredentialsSsfTransmitterTokenProvider(HttpClient httpClient, Uri tokenUri, string clientId, string clientSecret,
            SsfClientCredentialsOptions? options = null)
        : this(httpClient, tokenUri, RequireClientId(clientId), RequireClientSecret(clientSecret), null, null, null, options)
    {
    }

    private ClientCredentialsSsfTransmitterTokenProvider(HttpClient httpClient, Uri tokenUri, string? clientId, string? clientSecret,
            AsymmetricAlgorithm? assertionKey, string? assertionKeyId, ISsfClientAssertionProvider? assertionProvider,
            SsfClientCredentialsOptions? options, X509Certificate2? assertionCertificate = null)
    {
        if (assertionCertificate is not null)
        {
            // RFC 7515, section 4.1.8: the SHA-256 digest of the DER encoding, base64url
            _assertionCertificateThumbprint = Base64Url.EncodeToString(SHA256.HashData(assertionCertificate.RawData));
            _ownsAssertionKey = true;
        }
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(tokenUri);
        _httpClient = httpClient;
        _tokenUri = tokenUri;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _assertionKey = assertionKey;
        _assertionKeyId = string.IsNullOrWhiteSpace(assertionKeyId) ? null : assertionKeyId;
        _assertionProvider = assertionProvider;
        _options = options ?? new SsfClientCredentialsOptions();
        if (_options.ExpirySafetyWindow < TimeSpan.Zero)
        {
            throw new ArgumentException("ExpirySafetyWindow must not be negative", nameof(options));
        }
        if (_assertionKey is not null)
        {
            _ = AssertionAlgorithm(_assertionKey, _options.ClientAssertionAlgorithm, _assertionCertificateThumbprint is not null);
        }
        else if (!string.IsNullOrWhiteSpace(_options.ClientAssertionAlgorithm))
        {
            throw new ArgumentException("ClientAssertionAlgorithm is set, but the client does not authenticate with private_key_jwt",
                nameof(options));
        }
    }

    /// <summary>
    /// A provider for a client that authenticates with its X.509 certificate in the TLS handshake,
    /// OAuth 2.0 Mutual-TLS Client Authentication (RFC 8705, section 2): the methods
    /// <c>tls_client_auth</c> and <c>self_signed_tls_client_auth</c>, which differ only in how the
    /// authorization server checks the certificate. The token request names the client with
    /// <c>client_id</c> (RFC 8705, section 2) and carries no secret.
    /// <para>
    /// The certificate is not part of the request, the HTTP client presents it: use a client whose
    /// handler has the certificate (<c>SocketsHttpHandler.SslOptions.ClientCertificates</c>). The
    /// access tokens of such a client are usually bound to its certificate (RFC 8705, section 3),
    /// so the calls to the transmitter have to present it as well: give the stream client and the
    /// poller a client with the same certificate.
    /// </para>
    /// </summary>
    /// <param name="httpClient">calls the token endpoint and presents the certificate</param>
    /// <param name="tokenUri">the token endpoint; of an authorization server that publishes <c>mtls_endpoint_aliases</c> (RFC 8705, section 5) the <c>token_endpoint</c> of those</param>
    /// <param name="clientId">the client identifier of the receiver</param>
    /// <param name="options">scopes and expiry handling, the defaults if <see langword="null"/></param>
    public static ClientCredentialsSsfTransmitterTokenProvider WithTlsClientAuthentication(HttpClient httpClient, Uri tokenUri, string clientId,
            SsfClientCredentialsOptions? options = null)
    {
        return new ClientCredentialsSsfTransmitterTokenProvider(httpClient, tokenUri, RequireClientId(clientId), null, null, null, null, options);
    }

    /// <summary>
    /// A provider for a client that authenticates with a JWT it signs with its private key, the
    /// method <c>private_key_jwt</c> (OpenID Connect Core 1.0, section 9; RFC 7523, sections 2.2
    /// and 3). The authorization server verifies the JWT with the public key registered for the
    /// client, as a certificate or in its JWK Set. Every token request carries a new assertion that
    /// is valid for a minute, with the client id as <c>iss</c> and <c>sub</c>, a <c>jti</c> of its
    /// own and the token endpoint as <c>aud</c>, unless
    /// <see cref="SsfClientCredentialsOptions.ClientAssertionAudience"/> names another.
    /// </summary>
    /// <param name="httpClient">calls the token endpoint</param>
    /// <param name="tokenUri">the token endpoint of the authorization server of the transmitter</param>
    /// <param name="clientId">the client identifier of the receiver</param>
    /// <param name="privateKey">
    /// the <see cref="RSA"/> or <see cref="ECDsa"/> key to sign with; the caller owns it and keeps it
    /// alive as long as the provider. The algorithm is <c>RS256</c> for an RSA key and <c>ES256</c>,
    /// <c>ES384</c> or <c>ES512</c> by the curve of an EC key, unless
    /// <see cref="SsfClientCredentialsOptions.ClientAssertionAlgorithm"/> names another. A key of
    /// the curve P-256 is used with a warning, as <c>ES256</c> is being deprecated
    /// (draft-jones-jose-update-alg-recommendations); prefer an RSA key of 3072 bits or more or the
    /// curve P-384.
    /// </param>
    /// <param name="keyId">the <c>kid</c> header of the assertion, by which an authorization server picks the key from the JWK Set of the client; <see langword="null"/> to send none</param>
    /// <param name="options">scopes, the algorithm and audience of the assertion and expiry handling, the defaults if <see langword="null"/></param>
    /// <param name="logger">warns about a key of the curve P-256, nothing if <see langword="null"/></param>
    /// <exception cref="ArgumentException">if the key is neither an RSA key nor an EC key of the curve P-256, P-384 or P-521, or the algorithm does not fit it</exception>
    public static ClientCredentialsSsfTransmitterTokenProvider WithPrivateKeyJwt(HttpClient httpClient, Uri tokenUri, string clientId,
            AsymmetricAlgorithm privateKey, string? keyId = null, SsfClientCredentialsOptions? options = null,
            ILogger<ClientCredentialsSsfTransmitterTokenProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ClientCredentialsSsfTransmitterTokenProvider provider = new(httpClient, tokenUri, RequireClientId(clientId), null, privateKey, keyId,
            null, options);
        provider.WarnAboutEs256(logger);
        return provider;
    }

    /// <summary>
    /// A provider for a client that authenticates with a JWT it signs with the private key of its
    /// X.509 certificate: <c>private_key_jwt</c> as <see cref="WithPrivateKeyJwt"/>, for an
    /// authorization server that knows the client by a certificate and finds it by its thumbprint,
    /// as Microsoft Entra ID does for its certificate credentials. The assertion differs in what
    /// Entra ID asks for: the header <c>x5t#S256</c> with the SHA-256 thumbprint of the certificate
    /// (RFC 7515, section 4.1.8) and <c>typ</c> of <c>JWT</c>, the claim <c>nbf</c>, and
    /// <c>PS256</c> instead of <c>RS256</c> as the algorithm of an RSA key unless
    /// <see cref="SsfClientCredentialsOptions.ClientAssertionAlgorithm"/> names another.
    /// </summary>
    /// <param name="httpClient">calls the token endpoint</param>
    /// <param name="tokenUri">the token endpoint of the authorization server of the transmitter</param>
    /// <param name="clientId">the client identifier of the receiver</param>
    /// <param name="certificate">
    /// the certificate with its RSA or EC private key, which need not be exportable: a certificate
    /// of the certificate store of Windows works as one read from a file. The caller owns the
    /// certificate and keeps it alive as long as the provider.
    /// </param>
    /// <param name="keyId">the <c>kid</c> header of the assertion; <see langword="null"/> to send none, the thumbprint tells the key</param>
    /// <param name="options">scopes, the algorithm and audience of the assertion and expiry handling, the defaults if <see langword="null"/></param>
    /// <param name="logger">warns about a key of the curve P-256, nothing if <see langword="null"/></param>
    /// <exception cref="ArgumentException">if the certificate has no RSA or EC private key, or the algorithm does not fit it</exception>
    public static ClientCredentialsSsfTransmitterTokenProvider WithCertificateCredential(HttpClient httpClient, Uri tokenUri, string clientId,
            X509Certificate2 certificate, string? keyId = null, SsfClientCredentialsOptions? options = null,
            ILogger<ClientCredentialsSsfTransmitterTokenProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        AsymmetricAlgorithm? privateKey = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
        if (privateKey is null)
        {
            throw new ArgumentException("The certificate " + certificate.Subject + " has no RSA or EC private key", nameof(certificate));
        }
        ClientCredentialsSsfTransmitterTokenProvider provider;
        try
        {
            provider = new ClientCredentialsSsfTransmitterTokenProvider(httpClient, tokenUri, RequireClientId(clientId), null, privateKey, keyId,
                null, options, certificate);
        }
        catch
        {
            privateKey.Dispose();
            throw;
        }
        provider.WarnAboutEs256(logger);
        return provider;
    }

    /// <summary>
    /// A provider for a client that authenticates with a JWT it is given instead of one it signs
    /// (RFC 7523, section 2.2): the token of the workload that the platform issues, such as the
    /// projected service account token of a Kubernetes pod, accepted by an authorization server
    /// that federates with the issuer of the platform. The assertion is asked for with every token
    /// request.
    /// </summary>
    /// <param name="httpClient">calls the token endpoint</param>
    /// <param name="tokenUri">the token endpoint of the authorization server of the transmitter</param>
    /// <param name="clientId">the client id to send as <c>client_id</c>; <see langword="null"/> or blank to send none, for an authorization server that tells the client by the assertion alone</param>
    /// <param name="assertionProvider">where the assertion comes from, for example a <see cref="FileSsfClientAssertionProvider"/></param>
    /// <param name="options">scopes and expiry handling, the defaults if <see langword="null"/></param>
    public static ClientCredentialsSsfTransmitterTokenProvider WithClientAssertion(HttpClient httpClient, Uri tokenUri, string? clientId,
            ISsfClientAssertionProvider assertionProvider, SsfClientCredentialsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assertionProvider);
        return new ClientCredentialsSsfTransmitterTokenProvider(httpClient, tokenUri, string.IsNullOrWhiteSpace(clientId) ? null : clientId, null,
            null, null, assertionProvider, options);
    }

    /// <summary>
    /// How tokens are obtained.
    /// </summary>
    public SsfClientCredentialsOptions Options => _options;

    private void WarnAboutEs256(ILogger? logger)
    {
        if (AssertionAlgorithm(_assertionKey!, _options.ClientAssertionAlgorithm, _assertionCertificateThumbprint is not null) == "ES256")
        {
            // draft-jones-jose-update-alg-recommendations-00, section 3.1: deprecated
            logger?.LogWarning("The client assertions of {ClientId} for {TokenUri} are signed with ES256: algorithms on 256-bit elliptic curves"
                + " are being deprecated for JOSE, use an RSA key of 3072 bits or more or an EC key of the curve P-384 or P-521", _clientId, SsfUris.ForMessage(_tokenUri));
        }
    }

    private static string RequireClientId(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        return clientId;
    }

    private static string RequireClientSecret(string clientSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);
        return clientSecret;
    }

    public void Invalidate()
    {
        _lock.Wait();
        try
        {
            _accessToken = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_accessToken is null || _options.TimeProvider.GetUtcNow() >= _expiresAt)
            {
                await RequestTokenAsync(cancellationToken).ConfigureAwait(false);
            }
            return _accessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The algorithm a key signs client assertions with: the one asked for if it fits the key, else
    /// the default of the key.
    /// </summary>
    /// <param name="key">the key of the client</param>
    /// <param name="configured">the algorithm asked for, <see langword="null"/> or blank for the default</param>
    /// <param name="certificateCredential">whether the key is the one of a certificate the authorization server knows the client by: Microsoft Entra ID asks for <c>PS256</c> there</param>
    private static string AssertionAlgorithm(AsymmetricAlgorithm key, string? configured, bool certificateCredential)
    {
        string defaultAlgorithm = key switch
        {
            RSA => certificateCredential ? "PS256" : "RS256",
            // RFC 7518, section 3.4: the curve decides the algorithm
            ECDsa { KeySize: 256 } => "ES256",
            ECDsa { KeySize: 384 } => "ES384",
            ECDsa { KeySize: 521 } => "ES512",
            _ => throw new ArgumentException("privateKey must be an RSA key or an EC key of the curve P-256, P-384 or P-521, not a "
                + key.GetType().Name, nameof(key)),
        };
        if (string.IsNullOrWhiteSpace(configured))
        {
            return defaultAlgorithm;
        }
        string algorithm = configured.Trim();
        bool fits = algorithm == defaultAlgorithm
            || (key is RSA && algorithm is "RS256" or "RS384" or "RS512" or "PS256" or "PS384" or "PS512");
        if (!fits)
        {
            throw new ArgumentException($"The algorithm {algorithm} does not fit the {(key is RSA ? "RSA" : "EC")} key of the client");
        }
        return algorithm;
    }

    /// <summary>
    /// The JWT the client authenticates with: RFC 7523, section 3 for the claims, a new <c>jti</c>
    /// each time, as the authorization server may refuse a second use.
    /// </summary>
    private string SignClientAssertion()
    {
        AsymmetricAlgorithm key = _assertionKey!;
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        string algorithm;
        try
        {
            algorithm = AssertionAlgorithm(key, _options.ClientAssertionAlgorithm, _assertionCertificateThumbprint is not null);
        }
        catch (ArgumentException ex)
        {
            throw new SsfTransmitterUnavailableException("Could not sign the client assertion for the token endpoint " + SsfUris.ForMessage(_tokenUri), ex);
        }
        string header = Encode(writer =>
        {
            writer.WriteString("alg", algorithm);
            // optional in RFC 7523, listed by Microsoft Entra ID
            writer.WriteString("typ", "JWT");
            if (_assertionKeyId is not null)
            {
                writer.WriteString("kid", _assertionKeyId);
            }
            if (_assertionCertificateThumbprint is not null)
            {
                // how an authorization server finds the key of the client by its certificate
                // (RFC 7515, section 4.1.8), Microsoft Entra ID for instance
                writer.WriteString("x5t#S256", _assertionCertificateThumbprint);
            }
        });
        string claims = Encode(writer =>
        {
            writer.WriteString("iss", _clientId);
            writer.WriteString("sub", _clientId);
            writer.WriteString("aud", string.IsNullOrWhiteSpace(_options.ClientAssertionAudience) ? _tokenUri.ToString() : _options.ClientAssertionAudience);
            writer.WriteString("jti", Guid.NewGuid().ToString());
            writer.WriteNumber("iat", now.ToUnixTimeSeconds());
            // the time it was issued at: optional in RFC 7523, listed by Microsoft Entra ID
            writer.WriteNumber("nbf", now.ToUnixTimeSeconds());
            writer.WriteNumber("exp", (now + ClientAssertionLifetime).ToUnixTimeSeconds());
        });
        byte[] signingInput = Encoding.ASCII.GetBytes(header + "." + claims);
        HashAlgorithmName hash = algorithm[2..] switch
        {
            "384" => HashAlgorithmName.SHA384,
            "512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA256,
        };
        byte[] signature;
        try
        {
            signature = key switch
            {
                // the signature of a JWS is R and S concatenated (RFC 7518, section 3.4), not DER
                ECDsa ec => ec.SignData(signingInput, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation),
                RSA rsa => rsa.SignData(signingInput, hash,
                    algorithm.StartsWith("PS", StringComparison.Ordinal) ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1),
                _ => throw new CryptographicException("Not an RSA or EC key"),
            };
        }
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException)
        {
            throw new SsfTransmitterUnavailableException("Could not sign the client assertion for the token endpoint " + SsfUris.ForMessage(_tokenUri), ex);
        }
        return header + "." + claims + "." + Base64Url.EncodeToString(signature);
    }

    private static string Encode(Action<Utf8JsonWriter> members)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            members(writer);
            writer.WriteEndObject();
        }
        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    private async ValueTask<string> ProvidedClientAssertionAsync(CancellationToken cancellationToken)
    {
        string? assertion;
        try
        {
            assertion = await _assertionProvider!.GetClientAssertionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SsfTransmitterUnavailableException("Could not obtain the client assertion for the token endpoint " + SsfUris.ForMessage(_tokenUri), ex);
        }
        if (string.IsNullOrWhiteSpace(assertion))
        {
            throw new SsfTransmitterUnavailableException("There is no client assertion for the token endpoint " + SsfUris.ForMessage(_tokenUri));
        }
        return assertion;
    }

    private async Task RequestTokenAsync(CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> form = [new("grant_type", "client_credentials")];
        if (_options.Scopes.Count > 0)
        {
            form.Add(new KeyValuePair<string, string>("scope", string.Join(' ', _options.Scopes)));
        }
        foreach ((string name, string value) in _options.AdditionalParameters)
        {
            if (!form.Any(parameter => parameter.Key == name))
            {
                form.Add(new KeyValuePair<string, string>(name, value));
            }
        }
        using HttpRequestMessage request = new(HttpMethod.Post, _tokenUri);
        request.Headers.Accept.Add(JsonMediaType);
        if (_assertionKey is not null || _assertionProvider is not null)
        {
            // RFC 7523, section 2.2; client_id is not needed, but some servers ask for it
            if (_clientId is not null)
            {
                form.Add(new KeyValuePair<string, string>("client_id", _clientId));
            }
            form.Add(new KeyValuePair<string, string>("client_assertion_type", ClientAssertionType));
            form.Add(new KeyValuePair<string, string>("client_assertion", (_assertionProvider is not null)
                ? await ProvidedClientAssertionAsync(cancellationToken).ConfigureAwait(false) : SignClientAssertion()));
        }
        else if (_clientSecret is null)
        {
            // RFC 8705, section 2: the certificate authenticates, client_id tells whose
            form.Add(new KeyValuePair<string, string>("client_id", _clientId!));
        }
        else if (_options.AuthenticateWithRequestBody)
        {
            form.Add(new KeyValuePair<string, string>("client_id", _clientId!));
            form.Add(new KeyValuePair<string, string>("client_secret", _clientSecret));
        }
        else
        {
            // RFC 6749, section 2.3.1: client identifier and secret are form-urlencoded before they
            // are joined, the authorization server decodes them
            string credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(WebUtility.UrlEncode(_clientId) + ":" + WebUtility.UrlEncode(_clientSecret)));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
        request.Content = new FormUrlEncodedContent(form);
        JsonElement response;
        try
        {
            using HttpResponseMessage httpResponse = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                throw SsfUris.InOwnWords(new InvalidOperationException("the token endpoint answered with status " + (int)httpResponse.StatusCode));
            }
            response = SsfJson.Parse(await httpResponse.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // what went wrong is said with the message if it is one of easyssf, and by the type of
            // the exception otherwise: an HTTP handler may name the URL it called, and this
            // message is what a poll that needed the token fails with
            throw new SsfTransmitterUnavailableException(
                "Could not obtain an access token for the SSF transmitter from " + SsfUris.ForMessage(_tokenUri) + ": " + SsfUris.ReasonOf(ex), ex);
        }
        string? token = response.StringMember("access_token");
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new SsfTransmitterUnavailableException("The token response of " + SsfUris.ForMessage(_tokenUri) + " has no access_token");
        }
        long expiresIn = (response.Member("expires_in") is { ValueKind: JsonValueKind.Number } seconds && seconds.TryGetInt64(out long lifetime))
            ? lifetime : 60;
        _accessToken = token;
        // renew ahead of the expiry, but still use a short-lived token for most of its lifetime
        long safetyWindow = Math.Min((long)_options.ExpirySafetyWindow.TotalSeconds, expiresIn / 4);
        _expiresAt = _options.TimeProvider.GetUtcNow().AddSeconds(expiresIn - safetyWindow);
    }

    public void Dispose()
    {
        if (_ownsAssertionKey)
        {
            _assertionKey?.Dispose();
        }
        _lock.Dispose();
    }
}
