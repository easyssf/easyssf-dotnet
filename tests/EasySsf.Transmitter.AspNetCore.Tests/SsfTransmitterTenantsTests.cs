using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Registry;
using EasySsf.Transmitter.Set;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Transmitter.AspNetCore.Tests;

/// <summary>
/// An ASP.NET Core application with several transmitters, one per tenant, behind one set of
/// endpoints: the one of the configuration and the ones the application registers while it runs.
/// </summary>
public sealed class SsfTransmitterTenantsTests : IAsyncLifetime
{
    private const string Stream = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}";

    private readonly List<WebApplication> _apps = [];

    private readonly List<IAsyncDisposable> _tenants = [];

    private readonly HttpClient _http = new();

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate("key-of-globex");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (WebApplication app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        foreach (IAsyncDisposable tenant in _tenants)
        {
            await tenant.DisposeAsync();
        }
        _signer.Dispose();
        _http.Dispose();
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// An application whose configuration has the tenant acme, with a receiver of its own, and
    /// which answers for its transmitters with the middleware and for everything else itself.
    /// </summary>
    private async Task<(WebApplication App, string Origin)> StartAsync(Action<IServiceCollection, string>? services = null)
    {
        int port = FreePort();
        string origin = $"http://127.0.0.1:{port}";
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(origin);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EasySsf:Transmitter:Issuer"] = origin + "/tenants/acme",
            ["EasySsf:Transmitter:EventsSupported:0"] = "CaepSessionRevoked",
            ["EasySsf:Transmitter:Receivers:receiver:AccessToken"] = "token-of-acme",
        });
        services?.Invoke(builder.Services, origin);
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        WebApplication app = builder.Build();
        app.UseSsfTransmitters();
        // what is not a transmitter's is the application's
        app.MapFallback(context =>
        {
            context.Response.StatusCode = StatusCodes.Status418ImATeapot;
            return Task.CompletedTask;
        });
        _apps.Add(app);
        await app.StartAsync();
        return (app, origin);
    }

    private SsfTransmitter Tenant(string issuer)
    {
        SsfTransmitter transmitter = new(new SsfTransmitterSettings(issuer) { EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"] }, _signer,
            new SsfTransmitterParts());
        _tenants.Add(transmitter);
        return transmitter;
    }

    private async Task<(HttpStatusCode Status, JsonElement? Body)> CallAsync(HttpMethod method, string url, string? token = null, string? body = null)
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
        using HttpResponseMessage response = await _http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, (text.Length > 0) ? JsonDocument.Parse(text).RootElement.Clone() : null);
    }

    // ---- what is of one tenant is not to be had through another

    /// <summary>
    /// The receivers of the configuration are the receivers of the transmitter of the
    /// configuration: at a tenant the application registered, their token is nobody's, and where
    /// the application has no authenticator for that tenant, nobody is a receiver of it.
    /// </summary>
    [Fact]
    public async Task ReceiverOfTheConfigurationIsNoReceiverOfAnotherTenant()
    {
        (WebApplication app, string origin) = await StartAsync();
        await app.Services.GetRequiredService<SsfTransmitters>().RegisterAsync(Tenant(origin + "/tenants/globex"));

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, origin + "/tenants/acme/streams", "token-of-acme")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/streams", "token-of-acme")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Post, origin + "/tenants/globex/streams", "token-of-acme", Stream)).Status);
        // its public documents are there all the same
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/jwks")).Status);
    }

    [Fact]
    public async Task RequestThatIsBelowNoIssuerIsTheApplications()
    {
        (WebApplication app, string origin) = await StartAsync();
        foreach (string path in new[]
        {
            "/tenants/unknown/streams", "/tenants/unknown/jwks", "/.well-known/ssf-configuration/tenants/unknown", "/.well-known/ssf-configuration",
            "/streams", "/tenants/acme/nothing", "/orders/7",
        })
        {
            Assert.Equal((HttpStatusCode)418, (await CallAsync(HttpMethod.Get, origin + path, "token-of-acme")).Status);
        }
        // and a tenant that left is the application's again
        SsfTransmitters transmitters = app.Services.GetRequiredService<SsfTransmitters>();
        await transmitters.RegisterAsync(Tenant(origin + "/tenants/globex"));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/jwks")).Status);
        Assert.NotNull(await transmitters.UnregisterAsync(origin + "/tenants/globex"));
        Assert.Equal((HttpStatusCode)418, (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/jwks")).Status);
    }

    // ---- each tenant answers for itself

    [Fact]
    public async Task TenantsAreRegisteredWhileTheApplicationRunsAndEachHasItsReceiversAndStreams()
    {
        (WebApplication app, string origin) = await StartAsync((services, at) => services.AddSingleton(
            SsfReceiverAuthenticators.ForIssuer(at + "/tenants/globex", new FixedTokenSsfReceiverAuthenticator("receiver", "token-of-globex"))));
        SsfTransmitters transmitters = app.Services.GetRequiredService<SsfTransmitters>();
        // the transmitter of the configuration is the first of them
        Assert.Equal([origin + "/tenants/acme"], transmitters.All.Select(transmitter => transmitter.Settings.Issuer));
        await transmitters.RegisterAsync(Tenant(origin + "/tenants/globex"));

        (HttpStatusCode status, JsonElement? metadata) = await CallAsync(HttpMethod.Get, origin + "/.well-known/ssf-configuration/tenants/globex");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(origin + "/tenants/globex", metadata!.Value.GetProperty("issuer").GetString());
        Assert.Equal(origin + "/tenants/acme",
            (await CallAsync(HttpMethod.Get, origin + "/.well-known/ssf-configuration/tenants/acme")).Body!.Value.GetProperty("issuer").GetString());
        Assert.Equal("key-of-globex", (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/jwks")).Body!.Value.GetProperty("keys")[0].GetProperty("kid").GetString());

        // a receiver of the same name at each, with a token and a stream of its own
        (status, JsonElement? globex) = await CallAsync(HttpMethod.Post, origin + "/tenants/globex/streams", "token-of-globex", Stream);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(origin + "/tenants/globex", globex!.Value.GetProperty("iss").GetString());
        Assert.Equal(2, globex.Value.GetProperty("events_delivered").GetArrayLength());
        (status, JsonElement? acme) = await CallAsync(HttpMethod.Post, origin + "/tenants/acme/streams", "token-of-acme", Stream);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(1, acme!.Value.GetProperty("events_delivered").GetArrayLength());
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, origin + "/tenants/acme/streams", "token-of-globex")).Status);
        // the stream of one is not found through the other
        string query = "?stream_id=" + globex.Value.GetProperty("stream_id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(HttpMethod.Get, origin + "/tenants/acme/streams" + query, "token-of-acme")).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, origin + "/tenants/globex/streams" + query, "token-of-globex")).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Post, globex.Value.GetProperty("delivery").GetProperty("endpoint_url").GetString()!,
            "token-of-globex", "{\"returnImmediately\":true}")).Status);
    }

    /// <summary>
    /// An application that keeps its tenants elsewhere gives a resolver, which takes the place of
    /// the transmitters that are registered and is asked with the issuer of a request.
    /// </summary>
    [Fact]
    public async Task ResolverOfTheApplicationTakesThePlaceOfTheRegisteredTransmitters()
    {
        Lookup lookup = new();
        (_, string origin) = await StartAsync((services, _) => services.AddSingleton<ISsfTransmitterResolver>(lookup));
        lookup.Known = Tenant(origin + "/tenants/initech");

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Get, origin + "/tenants/initech/jwks")).Status);
        // the transmitter of the configuration is none the resolver knows
        Assert.Equal((HttpStatusCode)418, (await CallAsync(HttpMethod.Get, origin + "/tenants/acme/jwks")).Status);
        Assert.Contains(origin + "/tenants/initech", lookup.Asked);
        Assert.Contains(origin + "/tenants/acme", lookup.Asked);
    }

    private sealed class Lookup : ISsfTransmitterResolver
    {
        public SsfTransmitter? Known { get; set; }

        public List<string> Asked { get; } = [];

        public ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default)
        {
            lock (Asked)
            {
                Asked.Add(issuer);
            }
            return ValueTask.FromResult((Known?.Settings.Issuer == issuer) ? Known : null);
        }
    }
}
