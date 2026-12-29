using System.Net;
using System.Text.Json.Nodes;

using EasySsf.Testing;
using EasySsf.Transmitter.Auth;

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
        Assert.Null(await _authenticator.AuthenticateAsync(null));
    }

    [Fact]
    public async Task TokenOfAClientThatIsNoReceiverOrHasNoScopeAllowsNothing()
    {
        JsonObject unknown = Claims();
        unknown["client_id"] = "client-2";
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(unknown)).AsTask());
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(Claims("openid profile"))).AsTask());
        JsonObject noScope = Claims();
        noScope.Remove("scope");
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => _authenticator.AuthenticateAsync(Token(noScope)).AsTask());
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
