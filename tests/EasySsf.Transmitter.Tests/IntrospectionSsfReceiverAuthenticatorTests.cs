using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Testing;
using EasySsf.Transmitter.Auth;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Receivers whose access tokens the authorization server is asked about (RFC 7662).
/// </summary>
public sealed class IntrospectionSsfReceiverAuthenticatorTests : IDisposable
{
    private const string Issuer = "https://as.example";

    private const string Audience = "https://tx.example";

    private static readonly Uri Endpoint = new("https://as.example/oauth2/introspect");

    private readonly IntrospectionEndpoint _server = new();

    private readonly HttpClient _http;

    public IntrospectionSsfReceiverAuthenticatorTests()
    {
        _http = new HttpClient(_server);
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    private IntrospectionSsfReceiverAuthenticator Authenticator(SsfIntrospectionOptions? options = null)
    {
        return new IntrospectionSsfReceiverAuthenticator(Issuer, Audience, Endpoint, "transmitter", "s3cr3t:&", _http,
            options ?? new SsfIntrospectionOptions { Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" } });
    }

    private static JsonObject Active(string scope = "ssf.manage")
    {
        return new JsonObject
        {
            ["active"] = true,
            ["client_id"] = "client-1",
            ["scope"] = scope,
            ["aud"] = Audience,
            ["iss"] = Issuer,
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
        };
    }

    [Fact]
    public async Task TokenTheAuthorizationServerDoesNotVouchForIsRefused()
    {
        IntrospectionSsfReceiverAuthenticator authenticator = Authenticator();
        // RFC 7662, section 2.2: active is a boolean, and the one member that is required
        foreach (JsonObject answer in new[]
        {
            new JsonObject { ["active"] = false },
            new JsonObject { ["client_id"] = "client-1", ["scope"] = "ssf.manage", ["aud"] = Audience },
            Change(Active(), answer => answer["active"] = "true"),
            // for another resource server, or for none that is named
            Change(Active(), answer => answer["aud"] = "https://other.example"),
            Change(Active(), answer => answer.Remove("aud")),
            Change(Active(), answer => answer["exp"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()),
            Change(Active(), answer => answer["exp"] = "later"),
            Change(Active(), answer => answer["iss"] = "https://evil.example"),
            Change(Active(), answer => answer.Remove("client_id")),
            // a token a client got for a user
            Change(Active(), answer => answer["sub"] = "alice"),
        })
        {
            _server.Answer = answer.ToJsonString();
            Assert.Null(await authenticator.AuthenticateAsync("Bearer opaque-token"));
        }
        _server.Answer = "<html>";
        Assert.Null(await authenticator.AuthenticateAsync("Bearer opaque-token"));
        _server.Status = HttpStatusCode.InternalServerError;
        _server.Answer = Active().ToJsonString();
        Assert.Null(await authenticator.AuthenticateAsync("Bearer opaque-token"));
        _server.Status = HttpStatusCode.OK;
        // a client that is no receiver, and a token without one of the scopes: known, and allowed nothing
        _server.Answer = Change(Active(), answer => answer["client_id"] = "client-2").ToJsonString();
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => authenticator.AuthenticateAsync("Bearer opaque-token").AsTask());
        _server.Answer = Active("openid").ToJsonString();
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => authenticator.AuthenticateAsync("Bearer opaque-token").AsTask());
    }

    [Fact]
    public async Task TokenOfAnotherIssuerIsNotShownToTheAuthorizationServer()
    {
        using TestSigningKey key = TestSigningKey.Generate(2048, "other");
        string foreign = TestTransmitter.Sign(key, "RS256", "at+jwt", new JsonObject { ["iss"] = "https://other-as.example", ["client_id"] = "client-1" });
        _server.Answer = Active().ToJsonString();
        Assert.Null(await Authenticator().AuthenticateAsync("Bearer " + foreign));
        Assert.Empty(_server.Requests);
        // one of its own is
        string own = TestTransmitter.Sign(key, "RS256", "at+jwt", new JsonObject { ["iss"] = Issuer });
        Assert.NotNull(await Authenticator().AuthenticateAsync("Bearer " + own));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public void IntrospectionEndpointWithoutTlsIsRefusedUnlessItIsAllowedForDevelopment()
    {
        // the request carries the token of a receiver and the secret of the transmitter
        ArgumentException ex = Assert.Throws<ArgumentException>(() => new IntrospectionSsfReceiverAuthenticator(Issuer, Audience,
            new Uri("http://user:pass@as.example/introspect"), "transmitter", "s3cr3t", _http));
        Assert.DoesNotContain("pass", ex.Message);
        Assert.NotNull(new IntrospectionSsfReceiverAuthenticator(Issuer, Audience, new Uri("http://keycloak:8080/introspect"), "transmitter", "s3cr3t", _http,
            new SsfIntrospectionOptions { InsecureUrlPatterns = ["http://keycloak:8080/*"] }));
    }

    [Fact]
    public async Task ActiveTokenOfAClientThatIsAReceiverIsAccepted()
    {
        IntrospectionSsfReceiverAuthenticator authenticator = Authenticator();
        _server.Answer = Active("ssf.read").ToJsonString();
        Assert.Equal(new SsfReceiverIdentity("receiver", SsfReceiverAccess.Read, "client-1"), await authenticator.AuthenticateAsync("Bearer opaque-token"));
        (string authorization, string body) = Assert.Single(_server.Requests);
        // RFC 7662, section 2.1, as the client the transmitter is (RFC 6749, section 2.3.1)
        Assert.Equal("token=opaque-token&token_type_hint=access_token", body);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("transmitter:s3cr3t%3A%26")), authorization);

        // a token that was revoked is refused with the next request
        _server.Answer = "{\"active\":false}";
        Assert.Null(await authenticator.AuthenticateAsync("Bearer opaque-token"));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task AnswerIsKeptOnlyWhereTheTransmitterWasToldSoAndNotLongerThanTheTokenLives()
    {
        TestClock clock = new();
        IntrospectionSsfReceiverAuthenticator cached = Authenticator(new SsfIntrospectionOptions
        {
            Receivers = new Dictionary<string, string> { ["client-1"] = "receiver" },
            CacheDuration = TimeSpan.FromMinutes(10),
            TimeProvider = clock,
        });
        _server.Answer = Change(Active(), answer => answer["exp"] = clock.GetUtcNow().AddMinutes(2).ToUnixTimeSeconds()).ToJsonString();
        Assert.NotNull(await cached.AuthenticateAsync("Bearer opaque-token"));
        Assert.NotNull(await cached.AuthenticateAsync("Bearer opaque-token"));
        Assert.Single(_server.Requests);
        // another token is asked about
        Assert.NotNull(await cached.AuthenticateAsync("Bearer another-token"));
        Assert.Equal(2, _server.Requests.Count);
        // the token has expired by now, whatever the cache was told
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(await cached.AuthenticateAsync("Bearer opaque-token"));
        Assert.Equal(3, _server.Requests.Count);
    }

    [Fact]
    public async Task TokenBoundToACertificateIsAcceptedFromItsHolderOnly()
    {
        using TestTlsIdentity holder = TestTlsIdentity.Create("receiver");
        _server.Answer = Change(Active(), answer => answer["cnf"] = new JsonObject
        {
            ["x5t#S256"] = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.SHA256.HashData(holder.Certificate.RawData)),
        }).ToJsonString();
        IntrospectionSsfReceiverAuthenticator authenticator = Authenticator();
        Assert.Null(await authenticator.AuthenticateAsync("Bearer opaque-token"));
        Assert.NotNull(await authenticator.AuthenticateAsync("Bearer opaque-token", certificate: holder.Certificate));
    }

    private static JsonObject Change(JsonObject answer, Action<JsonObject> change)
    {
        change(answer);
        return answer;
    }

    private sealed class IntrospectionEndpoint : HttpMessageHandler
    {
        public List<(string Authorization, string Body)> Requests { get; } = [];

        public string Answer { get; set; } = "{\"active\":false}";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Endpoint, request.RequestUri);
            Requests.Add((request.Headers.Authorization!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }
}
