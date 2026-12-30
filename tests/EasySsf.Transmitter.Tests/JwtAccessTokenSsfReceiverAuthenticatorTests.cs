using System.Net;
using System.Text.Json.Nodes;

using EasySsf.Testing;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Receivers that call with a JWT access token (RFC 9068), and where the authenticator may call
/// to verify one.
/// </summary>
public sealed class JwtAccessTokenSsfReceiverAuthenticatorTests : IDisposable
{
    private const string Issuer = "https://as.example/realms/acme";

    private const string Audience = "https://tx.example";

    private readonly TestSigningKey _key = TestSigningKey.Generate(2048, "as-key");

    private readonly AuthorizationServer _server;

    private readonly HttpClient _http;

    private readonly JwtAccessTokenSsfReceiverAuthenticator _authenticator;

    public JwtAccessTokenSsfReceiverAuthenticatorTests()
    {
        _server = new AuthorizationServer(_key);
        _http = new HttpClient(_server);
        _authenticator = new JwtAccessTokenSsfReceiverAuthenticator(Issuer, Audience, _http, new SsfJwtAccessTokenOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
        });
    }

    public void Dispose()
    {
        _authenticator.Dispose();
        _http.Dispose();
        _key.Dispose();
    }

    private JsonObject Claims(string scope = "ssf.manage")
    {
        return new JsonObject
        {
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["client_id"] = "client-1",
            ["sub"] = "client-1",
            ["scope"] = scope,
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
        };
    }

    private string Token(JsonObject claims, string type = "at+jwt", TestSigningKey? key = null)
    {
        return "Bearer " + TestTransmitter.Sign(key ?? _key, "RS256", type, claims);
    }

    [Fact]
    public async Task TokenWithoutExpIsRefused()
    {
        // RFC 9068, section 2.2: a token that does not say when it expires
        JsonObject claims = Claims();
        claims.Remove("exp");
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims)));
        claims["exp"] = "tomorrow";
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims)));
        claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims)));
    }

    [Fact]
    public async Task TokenThatIsNoAccessTokenForThisTransmitterIsRefused()
    {
        // an ID token or a SET of the same issuer is no access token (RFC 9068, section 2.1)
        Assert.Null(await _authenticator.AuthenticateAsync(Token(Claims(), "JWT")));
        Assert.Null(await _authenticator.AuthenticateAsync(Token(Claims(), "secevent+jwt")));
        Assert.Null(await _authenticator.AuthenticateAsync("Bearer " + TestTransmitter.Sign(_key, "RS256", null, Claims())));
        Assert.Null(await _authenticator.AuthenticateAsync("Bearer " + TestTransmitter.Unsigned(Claims())));
        // for another resource server (RFC 9068, section 4)
        JsonObject other = Claims();
        other["aud"] = "https://other.example";
        Assert.Null(await _authenticator.AuthenticateAsync(Token(other)));
        other.Remove("aud");
        Assert.Null(await _authenticator.AuthenticateAsync(Token(other)));
        // of another issuer, and signed with a key the issuer does not have
        JsonObject foreign = Claims();
        foreign["iss"] = "https://evil.example";
        Assert.Null(await _authenticator.AuthenticateAsync(Token(foreign)));
        using TestSigningKey otherKey = TestSigningKey.Generate(2048, "as-key");
        Assert.Null(await _authenticator.AuthenticateAsync(Token(Claims(), key: otherKey)));
        JsonObject early = Claims();
        early["nbf"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        Assert.Null(await _authenticator.AuthenticateAsync(Token(early)));
        Assert.Null(await _authenticator.AuthenticateAsync("Bearer not-a-jwt"));
        Assert.Null(await _authenticator.AuthenticateAsync("Basic dXNlcjpwYXNz"));
        Assert.Null(await _authenticator.AuthenticateAsync((string?)null));
    }

    /// <summary>
    /// A receiver that is registered while the application runs is known by the client of its
    /// registration, and no longer once the registration is gone.
    /// </summary>
    [Fact]
    public async Task ClientIsTheReceiverItIsRegisteredAs()
    {
        InMemorySsfReceiverRegistrationStore registrations = new();
        using JwtAccessTokenSsfReceiverAuthenticator authenticator = new(Issuer, Audience, _http, new SsfJwtAccessTokenOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
            Registrations = registrations,
        });
        JsonObject registered = Claims();
        registered["client_id"] = "client-2";
        registered["sub"] = "client-2";
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => authenticator.AuthenticateAsync(Token(registered)).AsTask());
        await registrations.SaveAsync(new SsfReceiverRegistration("tenant-b") { ClientId = "client-2" });
        SsfReceiverIdentity? identity = await authenticator.AuthenticateAsync(Token(registered));
        Assert.Equal("tenant-b", identity?.Name);
        Assert.Equal("client-2", identity?.ClientId);
        // what the configuration names stays what it is
        Assert.Equal("receiver", (await authenticator.AuthenticateAsync(Token(Claims())))?.Name);
        await registrations.DeleteAsync("tenant-b");
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => authenticator.AuthenticateAsync(Token(registered)).AsTask());
    }

    [Fact]
    public async Task TokenOfAClientThatIsNoReceiverOrHasNoScopeAllowsNothing()
    {
        JsonObject unknown = Claims();
        unknown["client_id"] = "client-2";
        unknown["sub"] = "client-2";
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(unknown)).AsTask());
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(Claims("openid profile"))).AsTask());
        JsonObject noScope = Claims();
        noScope.Remove("scope");
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(noScope)).AsTask());
    }

    [Fact]
    public async Task TokenAClientGotForAUserIsRefusedUnlessThatIsSwitchedOff()
    {
        // what a user may do does not make the client a receiver
        JsonObject ofAUser = Claims();
        ofAUser["sub"] = "alice";
        Assert.Null(await _authenticator.AuthenticateAsync(Token(ofAUser)));
        using JwtAccessTokenSsfReceiverAuthenticator lenient = new(Issuer, Audience, _http, new SsfJwtAccessTokenOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
            ClientCredentialsOnly = false,
        });
        Assert.NotNull(await lenient.AuthenticateAsync(Token(ofAUser)));
        // a token that names its client as azp, and its scopes as an array
        JsonObject azp = Claims();
        azp.Remove("client_id");
        azp["azp"] = "client-1";
        azp["scope"] = new JsonArray("ssf.read");
        Assert.Equal(SsfReceiverAccess.Read, (await _authenticator.AuthenticateAsync(Token(azp)))!.Access);
    }

    [Fact]
    public async Task TokenBoundToACertificateIsAcceptedFromTheHolderOfThatCertificateOnly()
    {
        // RFC 8705, section 3.1
        using TestTlsIdentity holder = TestTlsIdentity.Create("receiver");
        using TestTlsIdentity thief = TestTlsIdentity.Create("someone-else");
        JsonObject claims = Claims();
        claims["cnf"] = new JsonObject { ["x5t#S256"] = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.SHA256.HashData(holder.Certificate.RawData)) };
        string token = Token(claims);
        Assert.Null(await _authenticator.AuthenticateAsync(token));
        Assert.Null(await _authenticator.AuthenticateAsync(token, certificate: thief.Certificate));
        // the DPoP scheme is for tokens bound to a key
        Assert.Null(await _authenticator.AuthenticateAsync("DPoP" + token["Bearer".Length..], certificate: holder.Certificate));
        Assert.NotNull(await _authenticator.AuthenticateAsync(token, certificate: holder.Certificate));
        // bound in a way that cannot be checked here
        claims["cnf"] = new JsonObject { ["kid"] = "key-1" };
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims), certificate: holder.Certificate));
        claims["cnf"] = new JsonObject();
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims), certificate: holder.Certificate));
        claims["cnf"] = "bound";
        Assert.Null(await _authenticator.AuthenticateAsync(Token(claims), certificate: holder.Certificate));
    }

    [Fact]
    public async Task TokenBoundToAKeyIsAcceptedOnlyWithAProofOfThatKeyForThisRequest()
    {
        using TestSigningKey holder = TestSigningKey.GenerateEc("P-256", "holder");
        using TestSigningKey thief = TestSigningKey.GenerateEc("P-256", "thief");
        using JwtAccessTokenSsfReceiverAuthenticator authenticator = new(Issuer, Audience, _http, new SsfJwtAccessTokenOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
            DpopProofVerifier = new SsfDpopProofVerifier(),
        });
        JsonObject claims = Claims();
        claims["cnf"] = new JsonObject { ["jkt"] = AuthTestSupport.Thumbprint(holder) };
        string accessToken = TestTransmitter.Sign(_key, "RS256", "at+jwt", claims);
        string dpop = "DPoP " + accessToken;

        // presented as a bearer token, by whoever got hold of it (RFC 9449, section 7.1)
        Assert.Null(await authenticator.AuthenticateAsync("Bearer " + accessToken));
        Assert.Null(await authenticator.AuthenticateAsync("Bearer " + accessToken, AuthTestSupport.Proof(holder, accessToken)));
        // without a proof, with two, with one of another key
        Assert.Null(await authenticator.AuthenticateAsync(dpop));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken) + "," + AuthTestSupport.Proof(holder, accessToken)));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(thief, accessToken)));
        // a proof for another request, another token, another time
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, method: "POST")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, url: "https://tx.example/status")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, url: "https://other.example/streams")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, "another-token")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (_, proof) => proof.Remove("ath"))));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, issuedAt: DateTimeOffset.UtcNow.AddMinutes(-5))));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, issuedAt: DateTimeOffset.UtcNow.AddMinutes(5))));
        // what is no proof (RFC 9449, section 4.3)
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (header, _) => header["typ"] = "JWT")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (header, _) => header.Remove("jwk"))));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (header, _) => header["jwk"]!["d"] = "AAAA")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (header, _) => header["alg"] = "none")));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, (_, proof) => proof.Remove("jti"))));
        Assert.Null(await authenticator.AuthenticateAsync(dpop, "not.a.proof"));
        // an authenticator that cannot verify proofs takes no such token
        Assert.Null(await _authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken)));

        // the holder, with a proof for this request; the URL of the proof may be written another way
        string proof = AuthTestSupport.Proof(holder, accessToken);
        Assert.NotNull(await authenticator.AuthenticateAsync(dpop, proof));
        // and a proof is taken once (RFC 9449, section 11.1)
        Assert.Null(await authenticator.AuthenticateAsync(dpop, proof));
        Assert.NotNull(await authenticator.AuthenticateAsync(dpop, AuthTestSupport.Proof(holder, accessToken, url: "HTTPS://TX.example:443/streams?x=1")));
        // a token that is not bound is not presented with the DPoP scheme
        Assert.Null(await authenticator.AuthenticateAsync("DPoP " + TestTransmitter.Sign(_key, "RS256", "at+jwt", Claims()), AuthTestSupport.Proof(holder, accessToken)));
    }

    /// <summary>
    /// What else a <c>cnf</c> claim holds next to the thumbprint of the key: a member that is no
    /// confirmation method is left aside, as Keycloak adds one that names what the thumbprint is
    /// for; another confirmation method is a binding that is not checked here, and a claim with no
    /// method that is known is one as well.
    /// </summary>
    [Fact]
    public async Task MembersOfTheConfirmationThatAreNoMethodAreLeftAsideAndOtherMethodsRefused()
    {
        using TestSigningKey holder = TestSigningKey.GenerateEc("P-256", "holder");
        using TestSigningKey thief = TestSigningKey.GenerateEc("P-256", "thief");
        using JwtAccessTokenSsfReceiverAuthenticator authenticator = new(Issuer, Audience, _http, new SsfJwtAccessTokenOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
            DpopProofVerifier = new SsfDpopProofVerifier(),
        });
        string Bound(JsonObject confirmation)
        {
            JsonObject claims = Claims();
            claims["cnf"] = confirmation;
            return TestTransmitter.Sign(_key, "RS256", "at+jwt", claims);
        }

        // bound by another method as well, which nothing checks here (RFC 7800)
        foreach (string method in new[] { "jwk", "jwe", "kid", "jku", "osc" })
        {
            string other = Bound(new JsonObject { ["jkt"] = AuthTestSupport.Thumbprint(holder), [method] = "something" });
            Assert.Null(await authenticator.AuthenticateAsync("DPoP " + other, AuthTestSupport.Proof(holder, other)));
        }
        // and bound by nothing that is known
        string unknown = Bound(new JsonObject { ["kc-jkt-type"] = "DPoP" });
        Assert.Null(await authenticator.AuthenticateAsync("DPoP " + unknown, AuthTestSupport.Proof(holder, unknown)));
        Assert.Null(await authenticator.AuthenticateAsync("Bearer " + unknown));

        // as Keycloak issues it, held to its proof as any other
        string keycloak = Bound(new JsonObject { ["jkt"] = AuthTestSupport.Thumbprint(holder), ["kc-jkt-type"] = "DPoP" });
        Assert.Null(await authenticator.AuthenticateAsync("Bearer " + keycloak));
        Assert.Null(await authenticator.AuthenticateAsync("DPoP " + keycloak));
        Assert.Null(await authenticator.AuthenticateAsync("DPoP " + keycloak, AuthTestSupport.Proof(thief, keycloak)));
        Assert.NotNull(await authenticator.AuthenticateAsync("DPoP " + keycloak, AuthTestSupport.Proof(holder, keycloak)));
    }

    [Fact]
    public async Task ScopesOfTheTokenDecideWhatTheReceiverMayDo()
    {
        Assert.Equal(new SsfReceiverIdentity("receiver", SsfReceiverAccess.Manage, "client-1"), await _authenticator.AuthenticateAsync(Token(Claims("ssf.read ssf.manage"))));
        Assert.Equal(new SsfReceiverIdentity("receiver", SsfReceiverAccess.Read, "client-1"), await _authenticator.AuthenticateAsync(Token(Claims("openid ssf.read"))));
        // the type written in full, and the audience as an array
        JsonObject claims = Claims();
        claims["aud"] = new JsonArray("https://other.example", Audience);
        Assert.NotNull(await _authenticator.AuthenticateAsync(Token(claims, "application/at+jwt")));
        // the keys were found through the metadata of the authorization server, once
        Assert.Equal(1, _server.Requests.Count(url => url.EndsWith("/jwks", StringComparison.Ordinal)));
        Assert.Equal("https://as.example/.well-known/oauth-authorization-server/realms/acme", _server.Requests[0]);
    }

    [Fact]
    public async Task ReadOnlyTokenIsRefusedAtTheEndpointsThatChangeAStream()
    {
        await using TransmitterFixture fixture = new();
        EasySsf.Transmitter.Http.SsfTransmitterEndpoints endpoints = new(fixture.Transmitter, _authenticator);
        EasySsf.Transmitter.Http.SsfEndpointResponse refused = await endpoints.HandleAsync(new EasySsf.Transmitter.Http.SsfEndpointRequest("POST",
            new Uri(TransmitterFixture.Issuer + "/streams"), Token(Claims("ssf.read")), "{}"u8.ToArray()));
        Assert.Equal(403, refused.Status);
        EasySsf.Transmitter.Http.SsfEndpointResponse noScope = await endpoints.HandleAsync(new EasySsf.Transmitter.Http.SsfEndpointRequest("GET",
            new Uri(TransmitterFixture.Issuer + "/streams"), Token(Claims("openid")), null));
        Assert.Equal(403, noScope.Status);
        EasySsf.Transmitter.Http.SsfEndpointResponse created = await endpoints.HandleAsync(new EasySsf.Transmitter.Http.SsfEndpointRequest("POST",
            new Uri(TransmitterFixture.Issuer + "/streams"), Token(Claims()), "{}"u8.ToArray()));
        Assert.Equal(201, created.Status);
    }

    [Fact]
    public void IssuerWithoutAHostOrWithQueryOrFragmentIsRefusedBeforeAnyUrlIsMadeOfIt()
    {
        // RFC 8414, section 2
        foreach (string issuer in new[]
        {
            "https:/login.example/realm", "https:login.example", "https://login.example/realm?tenant=a", "https://login.example/realm#x",
            "login.example", "/realm", "https://user@login.example/realm", "file:///etc/passwd",
        })
        {
            Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.MetadataLocations(issuer, []));
            Assert.Throws<ArgumentException>(() => new JwtAccessTokenSsfReceiverAuthenticator(issuer, Audience, _http));
        }
        // and what is wrong with it is said, not that its metadata is not at https
        Assert.Contains("it needs a host, as in https://host/path",
            Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("https:/login.example/realm")).Message);
        Assert.Contains("no query and no fragment",
            Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("https://login.example/realm?tenant=a")).Message);
        Assert.Contains("is no https URL", Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("ftp://login.example")).Message);
        Assert.Contains("is no URL", Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("login.example")).Message);
        // an issuer that is such a URL and whose metadata may not be called is another matter
        ArgumentException http = Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.MetadataLocations("http://keycloak:8080/realm", []));
        Assert.Contains("may not be read without TLS", http.Message);
        Assert.Contains("http://keycloak:8080/realm", http.Message);
        Assert.Equal(new Uri("http://keycloak:8080/realm"), JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("http://keycloak:8080/realm"));
        Assert.Equal(
        [
            new Uri("https://login.example/.well-known/oauth-authorization-server/realm"),
            new Uri("https://login.example/.well-known/openid-configuration/realm"),
            new Uri("https://login.example/realm/.well-known/openid-configuration"),
        ], JwtAccessTokenSsfReceiverAuthenticator.MetadataLocations("https://login.example/realm", []));
        // an issuer without a path has two locations
        Assert.Equal(2, JwtAccessTokenSsfReceiverAuthenticator.MetadataLocations("https://login.example", []).Count);
    }

    [Fact]
    public async Task MetadataAndKeysAreCalledOverHttpsOnlyUnlessAUrlIsAllowedForDevelopment()
    {
        Assert.Throws<ArgumentException>(() => new JwtAccessTokenSsfReceiverAuthenticator("http://keycloak:8080/realms/acme", Audience, _http));
        Assert.Throws<ArgumentException>(() => new JwtAccessTokenSsfReceiverAuthenticator("http://localhost:8080/realms/acme", Audience, _http));
        Assert.Throws<ArgumentException>(() => new JwtAccessTokenSsfReceiverAuthenticator(Issuer, Audience, _http,
            new SsfJwtAccessTokenOptions { JwkSetUri = new Uri("http://as.example/jwks") }));
        // it is the metadata URLs that are asked about, not the issuer: one without a path does
        // not fit http://keycloak:8080/* while its metadata does
        using JwtAccessTokenSsfReceiverAuthenticator development = new("http://keycloak:8080", Audience, _http,
            new SsfJwtAccessTokenOptions { InsecureUrlPatterns = ["http://keycloak:8080/*"] });

        // a jwks_uri of the metadata that may not be called is not called
        _server.JwksUri = "http://as.example/realms/acme/jwks";
        using JwtAccessTokenSsfReceiverAuthenticator strict = new(Issuer, Audience, _http,
            new SsfJwtAccessTokenOptions { Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" } });
        Assert.Null(await strict.AuthenticateAsync(Token(Claims())));
        Assert.DoesNotContain(_server.Requests, url => url.StartsWith("http://", StringComparison.Ordinal));
        // and metadata of another issuer is not taken (RFC 8414, section 3.3)
        _server.JwksUri = Issuer + "/jwks";
        _server.MetadataIssuer = "https://evil.example";
        Assert.Null(await strict.AuthenticateAsync(Token(Claims())));
    }

    /// <summary>
    /// An authorization server that publishes its metadata (RFC 8414) and its keys.
    /// </summary>
    private sealed class AuthorizationServer(TestSigningKey key) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public string JwksUri { get; set; } = Issuer + "/jwks";

        public string MetadataIssuer { get; set; } = Issuer;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            string? body = null;
            if (url == "https://as.example/.well-known/oauth-authorization-server/realms/acme")
            {
                body = new JsonObject { ["issuer"] = MetadataIssuer, ["jwks_uri"] = JwksUri }.ToJsonString();
            }
            else if (url == Issuer + "/jwks")
            {
                body = new JsonObject { ["keys"] = new JsonArray(key.ToPublicJwk()) }.ToJsonString();
            }
            return Task.FromResult((body is null) ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
