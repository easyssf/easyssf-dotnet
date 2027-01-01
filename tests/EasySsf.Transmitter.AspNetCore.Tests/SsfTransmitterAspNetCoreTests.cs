using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;
using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Stream;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.AspNetCore.Tests;

/// <summary>
/// An ASP.NET Core application as a transmitter, over HTTP on a port of this machine.
/// </summary>
public sealed class SsfTransmitterAspNetCoreTests : IAsyncLifetime
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly List<WebApplication> _apps = [];

    private readonly HttpClient _http = new();

    private readonly List<string> _pushed = [];

    private Action<IServiceCollection>? _services;

    private Action<WebApplication>? _application;

    private bool _isolateFromApplicationCors;

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (WebApplication app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        _http.Dispose();
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// Starts an application that is a transmitter below <c>/tenants/acme</c>, with a receiver that
    /// may manage and one that may only read, and an endpoint that takes pushes.
    /// </summary>
    private async Task<(WebApplication App, string Issuer)> StartAsync(params (string Key, string? Value)[] settings)
    {
        int port = FreePort();
        string issuer = $"http://127.0.0.1:{port}/tenants/acme";
        Dictionary<string, string?> configuration = new()
        {
            ["EasySsf:Transmitter:Issuer"] = issuer,
            ["EasySsf:Transmitter:EventsSupported:0"] = "CaepSessionRevoked",
            ["EasySsf:Transmitter:Outbox:Interval"] = "00:00:00.200",
            ["EasySsf:Transmitter:InsecurePushEndpointUrls:0"] = $"http://127.0.0.1:{port}/*",
            ["EasySsf:Transmitter:Receivers:receiver:AccessToken"] = "manage-token",
            ["EasySsf:Transmitter:Receivers:auditor:AccessToken"] = "read-token",
            ["EasySsf:Transmitter:Receivers:auditor:Access"] = "Read",
        };
        foreach ((string key, string? value) in settings)
        {
            configuration[key] = value;
        }
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Configuration.AddInMemoryCollection(configuration);
        _services?.Invoke(builder.Services);
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        WebApplication app = builder.Build();
        IEndpointConventionBuilder mapped = app.MapSsfTransmitter();
        if (_isolateFromApplicationCors)
        {
            mapped.IsolateFromApplicationCors();
        }
        _application?.Invoke(app);
        app.MapPost("/receiver/push", async (HttpRequest request) =>
        {
            using StreamReader reader = new(request.Body);
            _pushed.Add(request.Headers.Authorization + " " + request.ContentType + " " + (await reader.ReadToEndAsync()).Split('.').Length);
            return Results.Accepted();
        });
        _apps.Add(app);
        await app.StartAsync();
        return (app, issuer);
    }

    private async Task<(HttpStatusCode Status, JsonElement? Body, HttpResponseMessage Response)> CallAsync(HttpMethod method, string url, string? token,
            string? body = null)
    {
        using HttpRequestMessage request = new(method, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        HttpResponseMessage response = await _http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, (text.Length > 0) ? JsonDocument.Parse(text).RootElement.Clone() : null, response);
    }

    private const string Console = "https://console.example";

    private async Task<HttpResponseMessage> FromAnotherOriginAsync(HttpMethod method, string url, string? token = null, string origin = Console)
    {
        using HttpRequestMessage request = new(method, url);
        request.Headers.Add("Origin", origin);
        if (method == HttpMethod.Options)
        {
            request.Headers.Add("Access-Control-Request-Method", "GET");
            request.Headers.Add("Access-Control-Request-Headers", "authorization");
        }
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await _http.SendAsync(request);
    }

    private static string? Header(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out IEnumerable<string>? values) ? string.Join(",", values) : null;
    }

    // ---- a page of another origin (CORS)

    [Fact]
    public async Task EndpointsThatNeedATokenPermitNoOtherOriginAndThePublicDocumentsAny()
    {
        (_, string issuer) = await StartAsync();
        string metadata = issuer.Replace("/tenants/acme", "/.well-known/ssf-configuration/tenants/acme", StringComparison.Ordinal);
        foreach (string path in new[] { "/streams", "/status", "/verify", "/subjects/add", "/poll/no-such-stream" })
        {
            using HttpResponseMessage preflight = await FromAnotherOriginAsync(HttpMethod.Options, issuer + path);
            Assert.Contains(preflight.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.MethodNotAllowed });
            Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
        }
        using HttpResponseMessage streams = await FromAnotherOriginAsync(HttpMethod.Get, issuer + "/streams", "manage-token");
        Assert.Equal(HttpStatusCode.OK, streams.StatusCode);
        Assert.Null(Header(streams, "Access-Control-Allow-Origin"));

        foreach (string url in new[] { metadata, issuer + "/jwks" })
        {
            using HttpResponseMessage read = await FromAnotherOriginAsync(HttpMethod.Get, url);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Equal("*", Header(read, "Access-Control-Allow-Origin"));
            Assert.Null(Header(read, "Access-Control-Allow-Credentials"));
            using HttpResponseMessage preflight = await FromAnotherOriginAsync(HttpMethod.Options, url);
            Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Equal(("*", "GET", "authorization"), (Header(preflight, "Access-Control-Allow-Origin"), Header(preflight, "Access-Control-Allow-Methods"),
                Header(preflight, "Access-Control-Allow-Headers")));
        }
    }

    [Fact]
    public async Task PublicDocumentsAreNotReadFromAnotherOriginWhenThatIsTurnedOff()
    {
        (_, string issuer) = await StartAsync(("EasySsf:Transmitter:Endpoints:Cors:Enabled", "false"));
        using HttpResponseMessage read = await FromAnotherOriginAsync(HttpMethod.Get, issuer + "/jwks");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Null(Header(read, "Access-Control-Allow-Origin"));
        using HttpResponseMessage preflight = await FromAnotherOriginAsync(HttpMethod.Options, issuer + "/jwks");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, preflight.StatusCode);
        Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
    }

    /// <summary>
    /// An application that permits an origin for all its endpoints, with credentials, does not
    /// permit it for the endpoints of the transmitter once they are kept from its policy.
    /// </summary>
    [Fact]
    public async Task CorsPolicyOfTheApplicationIsKeptFromTheEndpointsOfTheTransmitter()
    {
        _services = services => services.AddCors(cors => cors.AddDefaultPolicy(policy =>
            policy.WithOrigins(Console).AllowAnyMethod().AllowAnyHeader().AllowCredentials()));
        _application = app =>
        {
            app.UseCors();
            app.MapGet("/application", () => "mine");
        };
        _isolateFromApplicationCors = true;
        (_, string issuer) = await StartAsync();
        string own = issuer.Replace("/tenants/acme", "/application", StringComparison.Ordinal);
        string metadata = issuer.Replace("/tenants/acme", "/.well-known/ssf-configuration/tenants/acme", StringComparison.Ordinal);

        // the endpoints that need a token: neither a preflight request nor a request is permitted
        foreach (string path in new[] { "/streams", "/status", "/poll/no-such-stream" })
        {
            using HttpResponseMessage preflight = await FromAnotherOriginAsync(HttpMethod.Options, issuer + path);
            Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
            Assert.Null(Header(preflight, "Access-Control-Allow-Credentials"));
        }
        using HttpResponseMessage streams = await FromAnotherOriginAsync(HttpMethod.Get, issuer + "/streams", "manage-token");
        Assert.Equal(HttpStatusCode.OK, streams.StatusCode);
        Assert.Null(Header(streams, "Access-Control-Allow-Origin"));
        Assert.Null(Header(streams, "Access-Control-Allow-Credentials"));

        // the public documents: any origin, also one the application does not permit, and no credentials
        foreach (string url in new[] { metadata, issuer + "/jwks" })
        {
            foreach (string origin in new[] { Console, "https://elsewhere.example" })
            {
                using HttpResponseMessage read = await FromAnotherOriginAsync(HttpMethod.Get, url, origin: origin);
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                Assert.Equal("*", Header(read, "Access-Control-Allow-Origin"));
                Assert.Null(Header(read, "Access-Control-Allow-Credentials"));
                using HttpResponseMessage preflight = await FromAnotherOriginAsync(HttpMethod.Options, url, origin: origin);
                Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
                Assert.Equal("*", Header(preflight, "Access-Control-Allow-Origin"));
                Assert.Null(Header(preflight, "Access-Control-Allow-Credentials"));
            }
            // and without an Origin, as a receiver asks
            Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, url, null)).Status);
        }

        // the application keeps its policy for what is its own
        using HttpResponseMessage application = await FromAnotherOriginAsync(HttpMethod.Get, own);
        Assert.Equal((Console, "true"), (Header(application, "Access-Control-Allow-Origin"), Header(application, "Access-Control-Allow-Credentials")));
    }

    [Fact]
    public async Task OptionsATransmitterCannotBeMadeOfStopTheStart()
    {
        foreach (((string Key, string? Value)[] settings, string named) in new ((string, string?)[], string)[]
        {
            ([("EasySsf:Transmitter:Issuer", null)], "EasySsf:Transmitter:Issuer"),
            ([("EasySsf:Transmitter:Issuer", "http://tx.example")], "EasySsf:Transmitter:Issuer"),
            ([("EasySsf:Transmitter:Issuer", "https://tx.example?tenant=a")], "EasySsf:Transmitter:Issuer"),
            ([("EasySsf:Transmitter:DefaultSubjects", "SOME")], "EasySsf:Transmitter:DefaultSubjects"),
            ([("EasySsf:Transmitter:Receivers:nobody:Access", "Read")], "EasySsf:Transmitter:Receivers:nobody"),
            ([("EasySsf:Transmitter:Receivers:client:ClientId", "client-1")], "EasySsf:Transmitter:OAuth2:Issuer"),
            ([("EasySsf:Transmitter:OAuth2:Issuer", "http://as.example")], "EasySsf:Transmitter:OAuth2:Issuer"),
            ([("EasySsf:Transmitter:OAuth2:Issuer", "https:/as.example/realm")], "EasySsf:Transmitter:OAuth2:Issuer"),
            ([("EasySsf:Transmitter:OAuth2:Issuer", "https://as.example"), ("EasySsf:Transmitter:OAuth2:JwkSetUri", "http://as.example/jwks")],
                "EasySsf:Transmitter:OAuth2:JwkSetUri"),
            ([("EasySsf:Transmitter:OAuth2:Issuer", "https://as.example"), ("EasySsf:Transmitter:OAuth2:IntrospectionEndpoint", "https://as.example/introspect")],
                "EasySsf:Transmitter:OAuth2:IntrospectionEndpoint"),
        })
        {
            OptionsValidationException ex = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync(settings));
            Assert.Contains(named, ex.Message);
        }
        // what an issuer lacks is said with the issuer, and not that its metadata is not at https
        OptionsValidationException noHost = await Assert.ThrowsAsync<OptionsValidationException>(
            () => StartAsync(("EasySsf:Transmitter:OAuth2:Issuer", "https:/as.example/realm")));
        Assert.Contains("https:/as.example/realm is no URL of an authorization server: it needs a host", noHost.Message);
        OptionsValidationException noTls = await Assert.ThrowsAsync<OptionsValidationException>(
            () => StartAsync(("EasySsf:Transmitter:OAuth2:Issuer", "http://as.example/realm")));
        Assert.Contains("http://as.example/realm may not be read without TLS", noTls.Message);
        Assert.Contains("EasySsf:Transmitter:OAuth2:InsecureUrls", noTls.Message);
        // a signing key that is none, without the key in the message
        InvalidOperationException key = await Assert.ThrowsAsync<InvalidOperationException>(
            () => StartAsync(("EasySsf:Transmitter:Signing:Key", "-----BEGIN PRIVATE KEY-----\nc2VjcmV0\n-----END PRIVATE KEY-----")));
        Assert.Contains("EasySsf:Transmitter:Signing:Key", key.Message);
        Assert.DoesNotContain("c2VjcmV0", key.Message);
    }

    [Fact]
    public async Task RequestsWithoutCredentialsOrWithTooFewAreRefused()
    {
        (_, string issuer) = await StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, issuer + "/streams", null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, issuer + "/streams", "wrong")).Status);
        (HttpStatusCode status, _, HttpResponseMessage response) = await CallAsync(HttpMethod.Post, issuer + "/streams", "read-token", "{}");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("insufficient_scope", response.Headers.WwwAuthenticate.ToString());
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, issuer + "/streams", "read-token")).Status);
        // a body that is too large is not read to its end
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token", new string(' ', 300 * 1024))).Status);
        // http push endpoints are refused unless they are named for development
        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://receiver.example/push\"}}")).Status);
        // what is not below the issuer is not the transmitter's
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(HttpMethod.Get, issuer.Replace("/tenants/acme", "/tenants/other") + "/streams", "manage-token")).Status);
    }

    [Fact]
    public async Task DisabledTransmitterMapsNothing()
    {
        (_, string issuer) = await StartAsync(("EasySsf:Transmitter:Enabled", "false"), ("EasySsf:Transmitter:Issuer", null));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(issuer.Replace("/tenants/acme", "/.well-known/ssf-configuration/tenants/acme"))).StatusCode);
    }

    [Fact]
    public async Task MetadataAndKeysArePublicAndTheConfiguredKeySigns()
    {
        using RSA rsa = RSA.Create(2048);
        (_, string issuer) = await StartAsync(("EasySsf:Transmitter:Signing:Key", rsa.ExportPkcs8PrivateKeyPem()),
            ("EasySsf:Transmitter:Signing:KeyId", "configured-key"));
        Uri origin = new(issuer);
        (HttpStatusCode status, JsonElement? metadata, _) = await CallAsync(HttpMethod.Get,
            origin.GetLeftPart(UriPartial.Authority) + "/.well-known/ssf-configuration/tenants/acme", null);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(issuer, metadata!.Value.GetProperty("issuer").GetString());
        Assert.Equal(issuer + "/jwks", metadata.Value.GetProperty("jwks_uri").GetString());
        JsonElement jwk = (await CallAsync(HttpMethod.Get, issuer + "/jwks", null)).Body!.Value.GetProperty("keys")[0];
        Assert.Equal("configured-key", jwk.GetProperty("kid").GetString());
        Assert.Equal(System.Buffers.Text.Base64Url.EncodeToString(rsa.ExportParameters(false).Modulus), jwk.GetProperty("n").GetString());
    }

    /// <summary>
    /// A transmitter that speaks the legacy profile publishes its metadata for the receivers of
    /// the drafts as well, a public document like the other one; one that does not has no such
    /// document.
    /// </summary>
    [Fact]
    public async Task MetadataOfTheLegacyProfileIsServedByATransmitterThatSpeaksIt()
    {
        (WebApplication speaking, string issuer) = await StartAsync(("EasySsf:Transmitter:Profiles:0", "Ssf10"), ("EasySsf:Transmitter:Profiles:1", "SseCaep"));
        string legacy = new Uri(issuer).GetLeftPart(UriPartial.Authority) + "/.well-known/sse-configuration/tenants/acme";
        (HttpStatusCode status, JsonElement? metadata, _) = await CallAsync(HttpMethod.Get, legacy, null);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(issuer, metadata!.Value.GetProperty("issuer").GetString());
        Assert.False(metadata.Value.TryGetProperty("spec_version", out _));
        Assert.Equal("https://schemas.openid.net/secevent/risc/delivery-method/push", metadata.Value.GetProperty("delivery_methods_supported")[0].GetString());
        await speaking.DisposeAsync();

        (_, string other) = await StartAsync();
        Assert.Equal(HttpStatusCode.NotFound,
            (await _http.GetAsync(new Uri(other).GetLeftPart(UriPartial.Authority) + "/.well-known/sse-configuration/tenants/acme")).StatusCode);
    }

    // ---- health and metrics

    [Fact]
    public async Task TransmitterWhoseOutboxCannotBeReadIsUnhealthyAndSaysNothingOfTheDatabase()
    {
        Away outbox = new();
        _services = services =>
        {
            services.AddSingleton<ISsfOutboxStore>(outbox);
            services.AddHealthChecks().AddSsfTransmitter();
        };
        (WebApplication app, string issuer) = await StartAsync(("EasySsf:Transmitter:Outbox:Interval", "01:00:00"));
        HealthCheckService health = app.Services.GetRequiredService<HealthCheckService>();
        HealthReportEntry entry = (await health.CheckHealthAsync()).Entries[SsfTransmitterHealthCheck.Name];
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal(issuer, entry.Data["issuer"]);
        Assert.Equal("IOException", entry.Data["error"]);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain("db.internal", entry.Description + string.Join(" ", entry.Data.Values));
    }

    [Fact]
    public async Task TransmitterIsHealthyAndRecordsMetricsUnlessTheyAreSwitchedOff()
    {
        _services = services => services.AddHealthChecks().AddSsfTransmitter();
        (WebApplication app, _) = await StartAsync();
        Assert.Equal(HealthStatus.Healthy, (await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries[SsfTransmitterHealthCheck.Name].Status);
        Assert.IsType<MeterSsfTransmitterMetrics>(app.Services.GetRequiredService<ISsfTransmitterMetrics>());

        (WebApplication silent, _) = await StartAsync(("EasySsf:Transmitter:Metrics:Enabled", "false"));
        Assert.IsType<NullSsfTransmitterMetrics>(silent.Services.GetRequiredService<ISsfTransmitterMetrics>());
    }

    /// <summary>
    /// An outbox whose database is away.
    /// </summary>
    private sealed class Away : ISsfOutboxStore
    {
        private static IOException Failure => new("connection to db.internal:5432 refused for user ssf");

        public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptStreams = null, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default) => throw Failure;

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default) => throw Failure;
    }

    // ---- the outbox for whoever operates the application

    private void WithOperators()
    {
        _services = services =>
        {
            services.AddAuthentication("operator").AddScheme<AuthenticationSchemeOptions, OperatorHandler>("operator", null);
            services.AddAuthorization(options => options.AddPolicy("SsfOperator", policy => policy.RequireClaim("role", "ssf-operator")));
        };
        _application = app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapSsfTransmitterOutbox();
            app.MapSsfTransmitterOutbox("/operators/outbox").RequireAuthorization("SsfOperator");
        };
    }

    private async Task<(HttpStatusCode Status, JsonElement? Body)> OutboxAsync(HttpMethod method, string url, string? @operator)
    {
        using HttpRequestMessage request = new(method, url);
        if (@operator is not null)
        {
            request.Headers.Add("X-Operator", @operator);
        }
        using HttpResponseMessage response = await _http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, (text.Length > 0) ? JsonDocument.Parse(text).RootElement.Clone() : null);
    }

    [Fact]
    public async Task OutboxIsNotShownToWhoeverComesAlong()
    {
        WithOperators();
        (_, string issuer) = await StartAsync();
        string origin = new Uri(issuer).GetLeftPart(UriPartial.Authority);
        foreach (HttpMethod method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await OutboxAsync(method, origin + "/ssf-outbox" + ((method == HttpMethod.Get) ? "" : "/s/j"), null)).Status);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await OutboxAsync(HttpMethod.Post, origin + "/ssf-outbox/s/j/retry", null)).Status);
        // a receiver is no operator, with whatever token
        using HttpRequestMessage asReceiver = new(HttpMethod.Get, origin + "/ssf-outbox");
        asReceiver.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "manage-token");
        using HttpResponseMessage refused = await _http.SendAsync(asReceiver);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        // and who is somebody is not an operator where a policy of the application says who is
        Assert.Equal(HttpStatusCode.Forbidden, (await OutboxAsync(HttpMethod.Get, origin + "/operators/outbox", "somebody")).Status);
        Assert.Equal(HttpStatusCode.OK, (await OutboxAsync(HttpMethod.Get, origin + "/operators/outbox", "ssf-operator")).Status);
    }

    /// <summary>
    /// The authorizer of the application is asked on top of the authorization of the endpoints:
    /// an operator who may look and not change is answered with 403 for a change, and told
    /// nothing of why.
    /// </summary>
    [Fact]
    public async Task OperatorTheAuthorizerRefusesIsAnsweredWithForbidden()
    {
        WithOperators();
        Action<IServiceCollection> operators = _services!;
        _services = services =>
        {
            operators(services);
            services.AddSingleton<EasySsf.Transmitter.Auth.ISsfTransmitterAuthorizer>(new LooksOnly());
        };
        (_, string issuer) = await StartAsync();
        string outbox = new Uri(issuer).GetLeftPart(UriPartial.Authority) + "/operators/outbox";

        Assert.Equal(HttpStatusCode.OK, (await OutboxAsync(HttpMethod.Get, outbox, "ssf-operator")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await OutboxAsync(HttpMethod.Get, outbox + "/s/j", "ssf-operator")).Status);
        (HttpStatusCode status, JsonElement? body) = await OutboxAsync(HttpMethod.Delete, outbox + "/s/j", "ssf-operator");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Null(body);
        Assert.Equal(HttpStatusCode.Forbidden, (await OutboxAsync(HttpMethod.Post, outbox + "/s/j/retry", "ssf-operator")).Status);
    }

    private sealed class LooksOnly : EasySsf.Transmitter.Auth.ISsfTransmitterAuthorizer
    {
        public ValueTask AuthorizeAsync(EasySsf.Transmitter.Auth.SsfTransmitterOperation operation, EasySsf.Transmitter.Auth.SsfAuthorizationContext context,
            CancellationToken cancellationToken = default)
        {
            return EasySsf.Transmitter.Auth.SsfTransmitterOperations.IsRead(operation) ? ValueTask.CompletedTask
                : throw new EasySsf.Transmitter.Auth.SsfAccessDeniedException("s3cr3t reason of " + context.Issuer);
        }
    }

    [Fact]
    public async Task OperatorSeesWhatWasGivenUpWithoutTheSetsAndHasItTriedAgainOrRemoved()
    {
        WithOperators();
        (WebApplication app, string issuer) = await StartAsync(("EasySsf:Transmitter:Outbox:Interval", "01:00:00"));
        string outbox = new Uri(issuer).GetLeftPart(UriPartial.Authority) + "/ssf-outbox";
        SsfTransmitter transmitter = app.Services.GetRequiredService<SsfTransmitter>();
        (_, JsonElement? created, _) = await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token", "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        string streamId = created!.Value.GetProperty("stream_id").GetString()!;
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        JsonElement sets = (await CallAsync(HttpMethod.Post, issuer + "/poll/" + streamId, "manage-token", "{}")).Body!.Value.GetProperty("sets");
        string jti = sets.EnumerateObject().First().Name;
        string set = sets.EnumerateObject().First().Value.GetString()!;
        // the receiver reports an error for one: given up
        await CallAsync(HttpMethod.Post, issuer + "/poll/" + streamId, "manage-token", "{\"setErrs\":{\"" + jti + "\":{\"err\":\"invalid_key\"}}}");

        (HttpStatusCode status, JsonElement? overview) = await OutboxAsync(HttpMethod.Get, outbox, "somebody");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(issuer, overview!.Value.GetProperty("issuer").GetString());
        Assert.Equal(1, overview.Value.GetProperty("counts").GetProperty("poll").GetProperty("pending").GetInt64());
        Assert.Equal(1, overview.Value.GetProperty("counts").GetProperty("poll").GetProperty("dead_letter").GetInt64());
        JsonElement deadLetter = Assert.Single(overview.Value.GetProperty("dead_letters").EnumerateArray());
        Assert.Equal(jti, deadLetter.GetProperty("jti").GetString());
        Assert.Equal("CaepSessionRevoked", deadLetter.GetProperty("event").GetString());
        Assert.Equal("The receiver reported invalid_key", deadLetter.GetProperty("last_error").GetString());
        Assert.Equal("RECEIVER_ERROR", deadLetter.GetProperty("dead_letter_cause").GetString());
        // neither the SET nor its claims
        Assert.DoesNotContain(set.Split('.')[1], overview.Value.GetRawText());
        Assert.DoesNotContain("alice", overview.Value.GetRawText());

        string entry = outbox + "/" + streamId + "/" + jti;
        Assert.Equal("dead_letter", (await OutboxAsync(HttpMethod.Get, entry, "somebody")).Body!.Value.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await OutboxAsync(HttpMethod.Get, outbox + "/" + streamId + "/unknown", "somebody")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await OutboxAsync(HttpMethod.Post, outbox + "/" + streamId + "/unknown/retry", "somebody")).Status);

        (status, JsonElement? retried) = await OutboxAsync(HttpMethod.Post, entry + "/retry", "somebody");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("pending", retried!.Value.GetProperty("status").GetString());
        // it waits already
        Assert.Equal(HttpStatusCode.Conflict, (await OutboxAsync(HttpMethod.Post, entry + "/retry", "somebody")).Status);
        Assert.Equal(2, (await CallAsync(HttpMethod.Post, issuer + "/poll/" + streamId, "manage-token", "{}")).Body!.Value.GetProperty("sets").EnumerateObject().Count());

        Assert.Equal(HttpStatusCode.NoContent, (await OutboxAsync(HttpMethod.Delete, entry, "somebody")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await OutboxAsync(HttpMethod.Delete, entry, "somebody")).Status);
        Assert.Single((await CallAsync(HttpMethod.Post, issuer + "/poll/" + streamId, "manage-token", "{}")).Body!.Value.GetProperty("sets").EnumerateObject());
    }

    /// <summary>
    /// Knows an operator by a header, for the tests: whoever names itself is somebody, and its
    /// name is its role.
    /// </summary>
    private sealed class OperatorHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Operator", out Microsoft.Extensions.Primitives.StringValues name))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            System.Security.Claims.ClaimsIdentity identity = new([new System.Security.Claims.Claim("role", name.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    [Fact]
    public async Task SubjectManagementIsSwitchedOffByTheConfiguration()
    {
        (_, string issuer) = await StartAsync(("EasySsf:Transmitter:SubjectManagementEnabled", "false"));
        Uri origin = new(issuer);
        JsonElement metadata = (await CallAsync(HttpMethod.Get, origin.GetLeftPart(UriPartial.Authority) + "/.well-known/ssf-configuration/tenants/acme", null))
            .Body!.Value;
        Assert.False(metadata.TryGetProperty("add_subject_endpoint", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(HttpMethod.Post, issuer + "/subjects/add", "manage-token", "{}")).Status);
    }

    // ---- what the configuration says of a receiver

    [Fact]
    public async Task ReceiverGetsWhatTheConfigurationRegistersItWith()
    {
        (WebApplication app, string issuer) = await StartAsync(
            ("EasySsf:Transmitter:EventsSupported:1", "CaepCredentialChange"),
            ("EasySsf:Transmitter:Receivers:receiver:Description", "the first"),
            ("EasySsf:Transmitter:Receivers:receiver:Audience:0", "https://receiver.example"),
            ("EasySsf:Transmitter:Receivers:receiver:Events:0", "CaepCredentialChange"),
            ("EasySsf:Transmitter:Receivers:receiver:DeliveryMethods:0", "Poll"),
            ("EasySsf:Transmitter:Receivers:receiver:MinVerificationInterval", "00:00:05"),
            ("EasySsf:Transmitter:Receivers:receiver:DefaultStreamStatus", "Paused"));
        ISsfReceiverRegistrationStore registrations = app.Services.GetRequiredService<SsfTransmitter>().Registrations;
        Assert.Equal(["auditor", "receiver"], (await registrations.ListAsync()).Select(registration => registration.Name));
        Assert.Equal("the first", (await registrations.FindByNameAsync("receiver"))!.Description);
        // the access of a receiver is the most it may do
        Assert.Equal(SsfReceiverAccess.Read, (await registrations.FindByNameAsync("auditor"))!.Access);

        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}")).Status);
        (HttpStatusCode status, JsonElement? created, _) = await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        Assert.Equal(HttpStatusCode.Created, status);
        SsfStreamConfiguration stream = new(created);
        Assert.Equal(["https://receiver.example"], stream.Audience);
        Assert.Equal(["https://schemas.openid.net/secevent/caep/event-type/credential-change"], stream.EventsSupported);
        Assert.Equal(TimeSpan.FromSeconds(5), stream.MinVerificationInterval);
        Assert.Equal("paused", (await CallAsync(HttpMethod.Get, issuer + "/status?stream_id=" + stream.StreamId, "manage-token")).Body!.Value
            .GetProperty("status").GetString());
    }

    [Fact]
    public async Task ReceiversThatCannotBeRegisteredStopTheStart()
    {
        // one client, two receivers
        OptionsValidationException ex = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync(
            ("EasySsf:Transmitter:OAuth2:Issuer", "https://as.example"),
            ("EasySsf:Transmitter:Receivers:receiver:ClientId", "client-1"),
            ("EasySsf:Transmitter:Receivers:auditor:ClientId", "client-1")));
        Assert.Contains("EasySsf:Transmitter:Receivers:", ex.Message);
        ex = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync(
            ("EasySsf:Transmitter:Receivers:receiver:MinVerificationInterval", "-00:00:05")));
        Assert.Contains("EasySsf:Transmitter:Receivers:receiver", ex.Message);
    }

    [Fact]
    public async Task ReceiverOfThisRepositoryRegistersPollsAndIsPushedOverHttp()
    {
        (WebApplication app, string issuer) = await StartAsync();
        SsfTransmitter transmitter = app.Services.GetRequiredService<SsfTransmitter>();
        // the transmitter is on this machine without TLS, which the receiver is told
        SsfTransmitterMetadataResolver metadata = new(issuer, null, _http);
        SsfStreamClient streamClient = new(_http, SsfTransmitterTokenProviders.Fixed("manage-token"), metadata);
        SsfReceiverStream receiverStream = new();
        using SsfStreamRegistrar registrar = SsfStreamRegistrar.ForManagedStream(streamClient, receiverStream, SsfStreamRequest.Poll(["CaepSessionRevoked"], "polled"));
        SsfStreamConfiguration stream = await registrar.RegisterAsync();
        Assert.Equal(new Uri(issuer + "/poll/" + stream.StreamId), stream.DeliveryEndpointUrl);

        SsfSetVerifierOptions verifierOptions = new();
        verifierOptions.ExpectedAudiences.Add("receiver");
        using JwtSsfSetVerifier verifier = new(issuer, new Uri(issuer + "/jwks"), _http, verifierOptions);
        List<string> handled = [];
        SsfSetProcessor processor = new(verifier, null, [SsfEventHandler.ForEvents<SsfCaepEvent>((caepEvent, context, _) =>
        {
            handled.Add(caepEvent.Alias() + " of " + context.Subject.Subject);
            return Task.CompletedTask;
        })]);
        using SsfPoller poller = new(_http, SsfTransmitterTokenProviders.Fixed("manage-token"), () => receiverStream.Configuration?.DeliveryEndpointUrl, processor);
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal(["CaepSessionRevoked of alice"], handled);
        Assert.Equal(0, await poller.PollNowAsync());

        // the receiver asks for push instead: what is published is pushed by the delivery in the background
        string pushEndpoint = new Uri(issuer).GetLeftPart(UriPartial.Authority) + "/receiver/push";
        await streamClient.UpdateStreamAsync(stream.StreamId!, SsfStreamRequest.CreateBuilder()
            .Delivery(SsfStreamDelivery.Push(new Uri(pushEndpoint)).WithAuthorizationHeader("Bearer push-secret")).Build());
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await Eventually.UntilAsync(() => _pushed.Count == 1);
        Assert.Equal("Bearer push-secret application/secevent+jwt 3", _pushed[0]);
    }

    // ---- the header of the pushes, encrypted

    [Fact]
    public async Task HeaderThatWasEncryptedForAnotherStreamOrWithAnotherKeyRingIsNotHad()
    {
        DataProtectionSsfSecretStore secrets = new(new EphemeralDataProtectionProvider());
        SsfSecretContext stream = new("https://tx.example", "receiver", "stream-1");
        string reference = await secrets.StoreAsync(stream, "Bearer push-secret");
        Assert.DoesNotContain("push-secret", reference);
        Assert.Equal("Bearer push-secret", await secrets.ResolveAsync(stream, reference));
        // copied to another stream, to another receiver or to another transmitter
        foreach (SsfSecretContext other in new[]
        {
            stream with { StreamId = "stream-2" }, stream with { Receiver = "other" }, stream with { Issuer = "https://tx.example/tenants/other" },
        })
        {
            await Assert.ThrowsAsync<CryptographicException>(async () => await secrets.ResolveAsync(other, reference));
        }
        await Assert.ThrowsAsync<CryptographicException>(async () => await secrets.ResolveAsync(stream, "Bearer push-secret"));
        await Assert.ThrowsAsync<CryptographicException>(
            async () => await new DataProtectionSsfSecretStore(new EphemeralDataProtectionProvider()).ResolveAsync(stream, reference));
    }

    [Fact]
    public async Task HeaderOfThePushesIsKeptEncryptedAndSentInClear()
    {
        InMemorySsfStreamStore streams = new();
        _services = services =>
        {
            services.AddSingleton<ISsfStreamStore>(streams);
            services.AddSsfTransmitterSecretProtection().UseEphemeralDataProtectionProvider();
        };
        (WebApplication app, string issuer) = await StartAsync();
        string pushEndpoint = new Uri(issuer).GetLeftPart(UriPartial.Authority) + "/receiver/push";
        (HttpStatusCode status, JsonElement? created, _) = await CallAsync(HttpMethod.Post, issuer + "/streams", "manage-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + pushEndpoint + "\",\"authorization_header\":\"Bearer push-secret\"}}");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.DoesNotContain("authorization_header", created!.Value.GetRawText());

        SsfEventStream stream = Assert.Single(await streams.ListAsync());
        string kept = stream.Delivery.AuthorizationHeader!;
        Assert.DoesNotContain("push-secret", kept);
        Assert.DoesNotContain("push-secret", stream.Request.ToJsonObject().ToJsonString());

        await app.Services.GetRequiredService<SsfTransmitter>().PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await Eventually.UntilAsync(() => _pushed.Count == 1);
        Assert.StartsWith("Bearer push-secret ", _pushed[0]);
    }
}
