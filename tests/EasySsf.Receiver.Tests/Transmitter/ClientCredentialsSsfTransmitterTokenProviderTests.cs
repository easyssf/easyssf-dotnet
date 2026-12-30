using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

namespace EasySsf.Receiver.Tests.Transmitter;

public sealed class ClientCredentialsSsfTransmitterTokenProviderTests : IDisposable
{
    private static string TokenResponse(int number)
    {
        return $$"""{"access_token":"t-{{number}}","token_type":"Bearer","expires_in":300}""";
    }

    private static readonly Uri TokenUri = new("https://idp.example/token");

    private readonly ScriptedHttpMessageHandler _http = new();

    private readonly HttpClient _client;

    private readonly TestClock _clock = new(DateTimeOffset.Parse("2026-10-03T10:00:00Z"));

    private readonly ClientCredentialsSsfTransmitterTokenProvider _provider;

    public ClientCredentialsSsfTransmitterTokenProviderTests()
    {
        _client = new HttpClient(_http);
        _provider = new ClientCredentialsSsfTransmitterTokenProvider(_client, new Uri("https://idp.example/token"), "receiver", "secret",
            new SsfClientCredentialsOptions { TimeProvider = _clock });
    }

    public void Dispose()
    {
        _provider.Dispose();
        _client.Dispose();
    }

    /// <summary>
    /// A token endpoint may have a query, a tenant or a key of an API gateway. What says that no
    /// token was to be had is logged and shown as a detail of the health of the application.
    /// </summary>
    [Fact]
    public async Task FailedTokenRequestDoesNotTellWhatTheTokenEndpointHasInItsQuery()
    {
        using ClientCredentialsSsfTransmitterTokenProvider provider = new(_client, new Uri("https://idp.example/token?key=example-secret"), "receiver", "secret",
            new SsfClientCredentialsOptions { TimeProvider = _clock });
        _http.Respond(HttpStatusCode.InternalServerError, "down");
        _http.Respond(HttpStatusCode.OK, "{}");
        for (int i = 0; i < 2; i++)
        {
            SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => provider.GetAccessTokenAsync().AsTask());
            Assert.DoesNotContain("example-secret", ex.Message);
            Assert.Contains("https://idp.example/token", ex.Message);
        }
    }

    [Fact]
    public async Task SendsTheGrantWithScopesAndAdditionalParameters()
    {
        _provider.Options.Scopes.Add("ssf.read");
        _provider.Options.Scopes.Add("ssf.manage");
        _provider.Options.AdditionalParameters["audience"] = "https://tr.example";
        _provider.Options.AdditionalParameters["grant_type"] = "ignored";
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        Assert.Equal("t-1", await _provider.GetAccessTokenAsync());
        string body = _http.Requests[0].Body!;
        Assert.Contains("grant_type=client_credentials", body);
        Assert.Contains("scope=ssf.read+ssf.manage", body);
        Assert.Contains("audience=https%3A%2F%2Ftr.example", body);
        Assert.DoesNotContain("grant_type=ignored", body);
        Assert.Equal("Basic", _http.Requests[0].Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task RenewsTheTokenAheadOfItsExpiryByTheSafetyWindow()
    {
        _http.Respond(HttpStatusCode.OK, TokenResponse(1)).Respond(HttpStatusCode.OK, TokenResponse(2));
        Assert.Equal("t-1", await _provider.GetAccessTokenAsync());
        // 300s lifetime, 30s default window: renewed after 270s
        _clock.Advance(TimeSpan.FromSeconds(269));
        Assert.Equal("t-1", await _provider.GetAccessTokenAsync());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("t-2", await _provider.GetAccessTokenAsync());
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task SafetyWindowIsConfigurableButAtMostAQuarterOfTheLifetime()
    {
        _provider.Options.ExpirySafetyWindow = TimeSpan.FromSeconds(100);
        _http.Respond(HttpStatusCode.OK, TokenResponse(1)).Respond(HttpStatusCode.OK, TokenResponse(2));
        await _provider.GetAccessTokenAsync();
        // a quarter of 300s is 75s: renewed after 225s, not after 200s
        _clock.Advance(TimeSpan.FromSeconds(224));
        Assert.Equal("t-1", await _provider.GetAccessTokenAsync());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("t-2", await _provider.GetAccessTokenAsync());
    }

    [Fact]
    public async Task InvalidateMakesTheNextCallRequestAToken()
    {
        _http.Respond(HttpStatusCode.OK, TokenResponse(1)).Respond(HttpStatusCode.OK, TokenResponse(2));
        Assert.Equal("t-1", await _provider.GetAccessTokenAsync());
        _provider.Invalidate();
        Assert.Equal("t-2", await _provider.GetAccessTokenAsync());
    }

    [Fact]
    public async Task ReportsATokenEndpointThatDoesNotAnswerWithAToken()
    {
        _http.Respond(HttpStatusCode.OK, "{\"token_type\":\"Bearer\"}");
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => _provider.GetAccessTokenAsync().AsTask());
        _http.Respond(HttpStatusCode.InternalServerError, "");
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => _provider.GetAccessTokenAsync().AsTask());
    }

    [Fact]
    public async Task BasicCredentialsAreFormEncodedBeforeTheyAreJoined()
    {
        // RFC 6749, section 2.3.1: a server that decodes them would otherwise read another secret
        using ClientCredentialsSsfTransmitterTokenProvider provider = new(_client, TokenUri, "urn:receiver one", "a+b%2Fc:d");
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        await provider.GetAccessTokenAsync();
        string credentials = Encoding.UTF8.GetString(Convert.FromBase64String(_http.Requests[0].Headers.Authorization!.Parameter!));
        Assert.Equal("urn%3Areceiver+one:a%2Bb%252Fc%3Ad", credentials);
    }

    [Fact]
    public void ClientWithoutCertificateAuthenticationNeedsItsSecret()
    {
        Assert.Contains("clientSecret",
            Assert.ThrowsAny<ArgumentException>(() => new ClientCredentialsSsfTransmitterTokenProvider(_client, TokenUri, "receiver", null!)).Message);
        Assert.Contains("clientId", Assert.ThrowsAny<ArgumentException>(
            () => ClientCredentialsSsfTransmitterTokenProvider.WithTlsClientAuthentication(_client, TokenUri, " ")).Message);
    }

    [Fact]
    public async Task ClientAuthenticatingWithItsCertificateSendsItsIdAndNoSecret()
    {
        // the secret methods do not apply, whatever is asked for
        SsfClientCredentialsOptions options = new() { AuthenticateWithRequestBody = true };
        options.Scopes.Add("ssf.read");
        using ClientCredentialsSsfTransmitterTokenProvider mtls =
            ClientCredentialsSsfTransmitterTokenProvider.WithTlsClientAuthentication(_client, TokenUri, "receiver", options);
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        Assert.Equal("t-1", await mtls.GetAccessTokenAsync());
        // RFC 8705, section 2: client_id in the request, the certificate in the handshake
        Assert.Equal("grant_type=client_credentials&scope=ssf.read&client_id=receiver", _http.Requests[0].Body);
        Assert.Null(_http.Requests[0].Headers.Authorization);
    }

    [Fact]
    public void PrivateKeyJwtNeedsAKeyAndAnAlgorithmThatFitsIt()
    {
        Assert.Throws<ArgumentNullException>(
            () => ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(_client, TokenUri, "receiver", null!));
        using ECDiffieHellman notASigningKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("RSA key or an EC key", Assert.Throws<ArgumentException>(
            () => ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(_client, TokenUri, "receiver", notASigningKey)).Message);
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (string algorithm in new[] { "RS256", "ES384" })
        {
            Assert.Contains("does not fit", Assert.Throws<ArgumentException>(() => ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
                _client, TokenUri, "receiver", ec, null, new SsfClientCredentialsOptions { ClientAssertionAlgorithm = algorithm })).Message);
        }
        using RSA rsa = RSA.Create(2048);
        Assert.Contains("does not fit", Assert.Throws<ArgumentException>(() => ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
            _client, TokenUri, "receiver", rsa, null, new SsfClientCredentialsOptions { ClientAssertionAlgorithm = "ES256" })).Message);
        // only a client with a key signs
        Assert.Contains("private_key_jwt", Assert.Throws<ArgumentException>(() => new ClientCredentialsSsfTransmitterTokenProvider(
            _client, TokenUri, "receiver", "secret", new SsfClientCredentialsOptions { ClientAssertionAlgorithm = "RS256" })).Message);
    }

    [Fact]
    public async Task PrivateKeyJwtSendsANewSignedAssertionWithEveryTokenRequest()
    {
        using RSA key = RSA.Create(2048);
        using ClientCredentialsSsfTransmitterTokenProvider privateKeyJwt = ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
            _client, TokenUri, "receiver", key, "key-1", new SsfClientCredentialsOptions { TimeProvider = _clock });
        _http.Respond(HttpStatusCode.OK, TokenResponse(1)).Respond(HttpStatusCode.OK, TokenResponse(2));
        Assert.Equal("t-1", await privateKeyJwt.GetAccessTokenAsync());
        privateKeyJwt.Invalidate();
        Assert.Equal("t-2", await privateKeyJwt.GetAccessTokenAsync());

        Dictionary<string, string> form = Form(_http.Requests[0].Body!);
        Assert.Null(_http.Requests[0].Headers.Authorization);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("receiver", form["client_id"]);
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
        Assert.DoesNotContain("client_secret", form.Keys);
        (JsonElement header, JsonElement claims, byte[] signingInput, byte[] signature) = Jws(form["client_assertion"]);
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal("key-1", header.GetProperty("kid").GetString());
        Assert.True(key.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        // RFC 7523, section 3
        Assert.Equal("receiver", claims.GetProperty("iss").GetString());
        Assert.Equal("receiver", claims.GetProperty("sub").GetString());
        Assert.Equal(TokenUri.ToString(), claims.GetProperty("aud").GetString());
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
        Assert.Equal(_clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        string jti = claims.GetProperty("jti").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(jti));
        Assert.NotEqual(jti, Jws(Form(_http.Requests[1].Body!)["client_assertion"]).Claims.GetProperty("jti").GetString());
    }

    [Fact]
    public async Task PrivateKeyJwtAlgorithmFollowsTheKeyAndAudienceAndAlgorithmAreConfigurable()
    {
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        RecordingLogger<ClientCredentialsSsfTransmitterTokenProvider> log = new();
        using ClientCredentialsSsfTransmitterTokenProvider withEcKey = ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
            _client, TokenUri, "receiver", ec, null, new SsfClientCredentialsOptions { ClientAssertionAudience = "https://idp.example" }, log);
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        await withEcKey.GetAccessTokenAsync();
        (JsonElement header, JsonElement claims, byte[] signingInput, byte[] signature) = Jws(Form(_http.Requests[0].Body!)["client_assertion"]);
        Assert.Equal("ES384", header.GetProperty("alg").GetString());
        Assert.False(header.TryGetProperty("kid", out _));
        Assert.True(ec.VerifyData(signingInput, signature, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.Equal("https://idp.example", claims.GetProperty("aud").GetString());
        Assert.Empty(log.Warnings);

        using RSA rsa = RSA.Create(2048);
        using ClientCredentialsSsfTransmitterTokenProvider withPss = ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
            _client, TokenUri, "receiver", rsa, null, new SsfClientCredentialsOptions { ClientAssertionAlgorithm = "PS256" });
        _http.Respond(HttpStatusCode.OK, TokenResponse(2));
        await withPss.GetAccessTokenAsync();
        (header, _, signingInput, signature) = Jws(Form(_http.Requests[1].Body!)["client_assertion"]);
        Assert.Equal("PS256", header.GetProperty("alg").GetString());
        Assert.True(rsa.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    [Fact]
    public void PrivateKeyJwtWithAKeyOfTheCurveP256IsWarnedAbout()
    {
        // draft-jones-jose-update-alg-recommendations-00, section 3.1: ES256 is deprecated
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        RecordingLogger<ClientCredentialsSsfTransmitterTokenProvider> log = new();
        using ClientCredentialsSsfTransmitterTokenProvider provider =
            ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(_client, TokenUri, "receiver", ec, null, null, log);
        Assert.Contains("ES256", Assert.Single(log.Warnings));
    }

    [Fact]
    public async Task ClientAssertionIsTypedAndSaysFromWhenItIsValid()
    {
        // both optional in RFC 7523 and listed by Microsoft Entra ID, with or without a certificate
        using RSA rsa = RSA.Create(2048);
        using ClientCredentialsSsfTransmitterTokenProvider provider = ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(
            _client, TokenUri, "receiver", rsa, "key-1", new SsfClientCredentialsOptions { TimeProvider = _clock });
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        await provider.GetAccessTokenAsync();
        (JsonElement header, JsonElement claims, _, _) = Jws(Form(_http.Requests[0].Body!)["client_assertion"]);
        Assert.Equal("JWT", header.GetProperty("typ").GetString());
        Assert.Equal("key-1", header.GetProperty("kid").GetString());
        Assert.False(header.TryGetProperty("x5t#S256", out _));
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), claims.GetProperty("nbf").GetInt64());
        Assert.Equal(claims.GetProperty("iat").GetInt64(), claims.GetProperty("nbf").GetInt64());
    }

    [Fact]
    public async Task CertificateCredentialCarriesTheThumbprintOfTheCertificate()
    {
        // what Microsoft Entra ID asks of a certificate credential: x5t#S256, typ, PS256, nbf
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        using ClientCredentialsSsfTransmitterTokenProvider provider = ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(
            _client, TokenUri, "receiver", identity.Certificate, null, new SsfClientCredentialsOptions { TimeProvider = _clock });
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        Assert.Equal("t-1", await provider.GetAccessTokenAsync());
        Dictionary<string, string> form = Form(_http.Requests[0].Body!);
        Assert.Equal("receiver", form["client_id"]);
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
        (JsonElement header, JsonElement claims, byte[] signingInput, byte[] signature) = Jws(form["client_assertion"]);
        Assert.Equal("PS256", header.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.GetProperty("typ").GetString());
        // RFC 7515, section 4.1.8: the SHA-256 digest of the DER encoding of the certificate
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(identity.Certificate.RawData)), header.GetProperty("x5t#S256").GetString());
        Assert.False(header.TryGetProperty("kid", out _));
        using RSA publicKey = identity.Certificate.GetRSAPublicKey()!;
        Assert.True(publicKey.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        Assert.Equal("receiver", claims.GetProperty("iss").GetString());
        Assert.Equal("receiver", claims.GetProperty("sub").GetString());
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), claims.GetProperty("nbf").GetInt64());
        Assert.Equal(_clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
    }

    [Fact]
    public async Task CertificateCredentialTakesAnotherAlgorithmAKeyIdAndAnEcKey()
    {
        using TestTlsIdentity rsa = TestTlsIdentity.Create("receiver");
        using ClientCredentialsSsfTransmitterTokenProvider withRs256 = ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(
            _client, TokenUri, "receiver", rsa.Certificate, "key-1", new SsfClientCredentialsOptions { ClientAssertionAlgorithm = "RS256" });
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        await withRs256.GetAccessTokenAsync();
        JsonElement header = Jws(Form(_http.Requests[0].Body!)["client_assertion"]).Header;
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal("key-1", header.GetProperty("kid").GetString());

        using TestTlsIdentity ec = TestTlsIdentity.CreateEc("receiver", "P-384");
        using ClientCredentialsSsfTransmitterTokenProvider withEcKey =
            ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(_client, TokenUri, "receiver", ec.Certificate);
        _http.Respond(HttpStatusCode.OK, TokenResponse(2));
        await withEcKey.GetAccessTokenAsync();
        (header, _, byte[] signingInput, byte[] signature) = Jws(Form(_http.Requests[1].Body!)["client_assertion"]);
        Assert.Equal("ES384", header.GetProperty("alg").GetString());
        using ECDsa publicKey = ec.Certificate.GetECDsaPublicKey()!;
        Assert.True(publicKey.VerifyData(signingInput, signature, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void CertificateCredentialNeedsACertificateWithItsPrivateKey()
    {
        Assert.Throws<ArgumentNullException>(
            () => ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(_client, TokenUri, "receiver", null!));
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        using X509Certificate2 publicOnly = X509Certificate2.CreateFromPem(identity.CertificatePem);
        Assert.Contains("no RSA or EC private key", Assert.Throws<ArgumentException>(
            () => ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(_client, TokenUri, "receiver", publicOnly)).Message);
        Assert.Contains("does not fit", Assert.Throws<ArgumentException>(() => ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(
            _client, TokenUri, "receiver", identity.Certificate, null, new SsfClientCredentialsOptions { ClientAssertionAlgorithm = "ES256" })).Message);
    }

    [Fact]
    public async Task FailsWithoutClientAssertionAndAsksForItAgain()
    {
        string directory = Directory.CreateTempSubdirectory("easyssf-assertion").FullName;
        try
        {
            string file = Path.Combine(directory, "token");
            using ClientCredentialsSsfTransmitterTokenProvider federated = ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(
                _client, TokenUri, "receiver", new FileSsfClientAssertionProvider(file));
            // no file yet, an empty one, a provider without an assertion: no token request
            SsfTransmitterUnavailableException ex =
                await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => federated.GetAccessTokenAsync().AsTask());
            Assert.Contains("client assertion", ex.Message);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);
            await File.WriteAllTextAsync(file, " \n");
            ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => federated.GetAccessTokenAsync().AsTask());
            Assert.Contains("is empty", ex.InnerException!.Message);
            using ClientCredentialsSsfTransmitterTokenProvider withoutAssertion = ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(
                _client, TokenUri, "receiver", new DelegateAssertionProvider(() => null));
            await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => withoutAssertion.GetAccessTokenAsync().AsTask());
            Assert.Empty(_http.Requests);
            Assert.Throws<ArgumentNullException>(
                () => ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(_client, TokenUri, "receiver", null!));

            await File.WriteAllTextAsync(file, "header.claims.signature\n");
            _http.Respond(HttpStatusCode.OK, TokenResponse(1));
            Assert.Equal("t-1", await federated.GetAccessTokenAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ClientAssertionIsReadFromTheFileForEveryTokenRequest()
    {
        string directory = Directory.CreateTempSubdirectory("easyssf-assertion").FullName;
        try
        {
            string file = Path.Combine(directory, "token");
            await File.WriteAllTextAsync(file, "first.jwt.assertion\n");
            using ClientCredentialsSsfTransmitterTokenProvider federated = ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(
                _client, TokenUri, null, new FileSsfClientAssertionProvider(file));
            _http.Respond(HttpStatusCode.OK, TokenResponse(1)).Respond(HttpStatusCode.OK, TokenResponse(2));
            Assert.Equal("t-1", await federated.GetAccessTokenAsync());
            // the platform replaced the token
            await File.WriteAllTextAsync(file, "second.jwt.assertion");
            federated.Invalidate();
            Assert.Equal("t-2", await federated.GetAccessTokenAsync());

            // RFC 7523, section 2.2; no client id was given, so none is sent
            Assert.Null(_http.Requests[0].Headers.Authorization);
            Dictionary<string, string> form = Form(_http.Requests[0].Body!);
            Assert.Equal(["client_assertion", "client_assertion_type", "grant_type"], form.Keys.Order());
            Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
            Assert.Equal("first.jwt.assertion", form["client_assertion"]);
            Assert.Equal("second.jwt.assertion", Form(_http.Requests[1].Body!)["client_assertion"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ClientAssertionOfAProviderIsSentWithTheClientId()
    {
        using ClientCredentialsSsfTransmitterTokenProvider federated = ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(
            _client, TokenUri, "receiver", new DelegateAssertionProvider(() => "a.b.c"));
        _http.Respond(HttpStatusCode.OK, TokenResponse(1));
        await federated.GetAccessTokenAsync();
        Dictionary<string, string> form = Form(_http.Requests[0].Body!);
        Assert.Equal("receiver", form["client_id"]);
        Assert.Equal("a.b.c", form["client_assertion"]);
        Assert.DoesNotContain("client_secret", form.Keys);
    }

    private static Dictionary<string, string> Form(string body)
    {
        Dictionary<string, string> form = new(StringComparer.Ordinal);
        foreach (string parameter in body.Split('&'))
        {
            string[] pair = parameter.Split('=', 2);
            form[pair[0]] = WebUtility.UrlDecode(pair[1]);
        }
        return form;
    }

    private static (JsonElement Header, JsonElement Claims, byte[] SigningInput, byte[] Signature) Jws(string jws)
    {
        string[] parts = jws.Split('.');
        Assert.Equal(3, parts.Length);
        using JsonDocument header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using JsonDocument claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        return (header.RootElement.Clone(), claims.RootElement.Clone(), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            Base64Url.DecodeFromChars(parts[2]));
    }

    private sealed class DelegateAssertionProvider(Func<string?> assertion) : ISsfClientAssertionProvider
    {
        public ValueTask<string?> GetClientAssertionAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(assertion());
        }
    }
}
