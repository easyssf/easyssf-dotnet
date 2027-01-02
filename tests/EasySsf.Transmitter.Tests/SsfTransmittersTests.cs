using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Registry;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Several transmitters behind one set of endpoints, one per tenant: each is an issuer of its
/// own, and what is of one is not to be had through another.
/// </summary>
public sealed class SsfTransmittersTests : IAsyncLifetime
{
    private const string Acme = "https://ssf.example/tenants/acme";

    private const string Globex = "https://ssf.example/tenants/globex";

    /// <summary>a tenant with a host of its own</summary>
    private const string Initech = "https://initech.ssf.example";

    private static readonly SsfSubject User = SsfSubject.ForIssSub("https://idp.example", "user");

    private readonly List<SsfSetSigner> _signers = [];

    private readonly SsfTransmitter _acme;

    private readonly SsfTransmitter _globex;

    private readonly SsfTransmitter _initech;

    private readonly SsfTransmitterEndpoints _endpoints;

    /// <summary>every tenant has a receiver that is called "receiver", with a token of its own</summary>
    private static readonly ISsfReceiverAuthenticator Authenticator = SsfReceiverAuthenticators.AnyOf(
        [.. new[] { Acme, Globex, Initech }.Select(issuer => SsfReceiverAuthenticators.ForIssuer(issuer,
            new FixedTokenSsfReceiverAuthenticator("receiver", "token-of-" + issuer)))]);

    public SsfTransmittersTests()
    {
        _acme = Transmitter(Acme, "CaepSessionRevoked");
        _globex = Transmitter(Globex, "CaepSessionRevoked", "CaepCredentialChange");
        _initech = Transmitter(Initech, "CaepSessionRevoked");
        _endpoints = new SsfTransmitterEndpoints(SsfTransmitters.Of(_acme, _globex, _initech), Authenticator);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _acme.DisposeAsync();
        await _globex.DisposeAsync();
        await _initech.DisposeAsync();
        _signers.ForEach(signer => signer.Dispose());
    }

    private SsfTransmitter Transmitter(string issuer, params string[] eventsSupported)
    {
        // each tenant has its settings, its key and its stores
        SsfSetSigner signer = SsfSetSigner.Generate("key-" + (_signers.Count + 1));
        _signers.Add(signer);
        return new SsfTransmitter(new SsfTransmitterSettings(issuer) { EventsSupported = eventsSupported }, signer, new SsfTransmitterParts());
    }

    private Task<SsfEndpointResponse> CallAsync(string method, string url, string? token = null, string? body = null)
    {
        return CallAsync(_endpoints, method, url, token, body);
    }

    private static Task<SsfEndpointResponse> CallAsync(SsfTransmitterEndpoints endpoints, string method, string url, string? token = null, string? body = null)
    {
        return endpoints.HandleAsync(new SsfEndpointRequest(method, new Uri(url, UriKind.RelativeOrAbsolute), (token is null) ? null : "Bearer " + token,
            (body is null) ? null : Encoding.UTF8.GetBytes(body)));
    }

    private static JsonObject Json(SsfEndpointResponse response)
    {
        return JsonNode.Parse(response.Body!)!.AsObject();
    }

    private async Task<JsonObject> CreateStreamAsync(string issuer)
    {
        SsfEndpointResponse created = await CallAsync("POST", issuer + "/streams", "token-of-" + issuer,
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\",\""
            + SsfEventTypes.CaepCredentialChange + "\"]}");
        Assert.Equal(201, created.Status);
        return Json(created);
    }

    private async Task<JsonObject> PollAsync(JsonObject stream)
    {
        SsfEndpointResponse response = await CallAsync("POST", stream["delivery"]!["endpoint_url"]!.GetValue<string>(),
            "token-of-" + stream["iss"]!.GetValue<string>(), "{\"returnImmediately\":true}");
        Assert.Equal(200, response.Status);
        return Json(response)["sets"]!.AsObject();
    }

    // ---- what is of one tenant is not to be had through another

    [Fact]
    public async Task TokenOfOneTenantIsNotAcceptedByAnother()
    {
        Assert.Equal(401, (await CallAsync("GET", Acme + "/streams", "token-of-" + Globex)).Status);
        Assert.Equal(401, (await CallAsync("GET", Initech + "/streams", "token-of-" + Acme)).Status);
        Assert.Equal(200, (await CallAsync("GET", Acme + "/streams", "token-of-" + Acme)).Status);
    }

    /// <summary>
    /// An authenticator that is one tenant's knows nobody where no transmitter is named, and the
    /// endpoints name the one that is called.
    /// </summary>
    [Fact]
    public async Task AuthenticatorOfAnIssuerKnowsNobodyAtAnotherTransmitter()
    {
        ISsfReceiverAuthenticator ofAcme = SsfReceiverAuthenticators.ForIssuer(Acme + "/", new FixedTokenSsfReceiverAuthenticator("receiver", "token"));
        SsfAuthenticationRequest request = new("GET", new Uri(Acme + "/streams"), "Bearer token");
        Assert.Null(await ofAcme.AuthenticateAsync(request));
        Assert.Null(await ofAcme.AuthenticateAsync(request with { Issuer = Globex }));
        Assert.Equal("receiver", (await ofAcme.AuthenticateAsync(request with { Issuer = Acme }))!.Name);

        List<string?> asked = [];
        SsfTransmitterEndpoints endpoints = new(SsfTransmitters.Of(_acme, _globex), new Noting(asked));
        await CallAsync(endpoints, "GET", Globex + "/streams", "token");
        await CallAsync(endpoints, "POST", Acme + "/poll/stream-1", "token", "{}");
        Assert.Equal([Globex, Acme], asked);
    }

    private sealed class Noting(List<string?> asked) : ISsfReceiverAuthenticator
    {
        public ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default)
        {
            asked.Add(request.Issuer);
            return ValueTask.FromResult<SsfReceiverIdentity?>(null);
        }
    }

    [Fact]
    public async Task StreamOfOneTenantIsNotFoundThroughAnother()
    {
        string streamId = (await CreateStreamAsync(Acme))["stream_id"]!.GetValue<string>();
        string query = "?stream_id=" + streamId;
        string token = "token-of-" + Globex;

        Assert.Equal(404, (await CallAsync("GET", Globex + "/streams" + query, token)).Status);
        Assert.Equal(404, (await CallAsync("GET", Globex + "/status" + query, token)).Status);
        Assert.Equal(404, (await CallAsync("DELETE", Globex + "/streams" + query, token)).Status);
        Assert.Equal(404, (await CallAsync("POST", Globex + "/verify", token, "{\"stream_id\":\"" + streamId + "\"}")).Status);
        Assert.Equal(404, (await CallAsync("POST", Globex + "/poll/" + streamId, token, "{}")).Status);
        Assert.Equal("[]", (await CallAsync("GET", Globex + "/streams", token)).Body);
        // and it is still there
        Assert.Equal(200, (await CallAsync("GET", Acme + "/streams" + query, "token-of-" + Acme)).Status);
    }

    [Fact]
    public async Task EventOfOneTenantIsNotDeliveredToAnother()
    {
        JsonObject acmeStream = await CreateStreamAsync(Acme);
        JsonObject globexStream = await CreateStreamAsync(Globex);

        Assert.Equal(1, await _acme.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, User));
        Assert.Empty(await PollAsync(globexStream));
        string set = Assert.Single(await PollAsync(acmeStream)).Value!.GetValue<string>();
        Assert.Equal(Acme, TransmitterFixture.Claims(set)["iss"]!.GetValue<string>());
        // signed with the key of that tenant
        string kid = JsonNode.Parse(Base64Url(set.Split('.')[0]))!["kid"]!.GetValue<string>();
        Assert.Equal(KeyId(_acme), kid);
        Assert.NotEqual(KeyId(_globex), kid);
    }

    private static string Base64Url(string text)
    {
        return Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(text));
    }

    private static string KeyId(SsfTransmitter transmitter)
    {
        return transmitter.JwkSet["keys"]![0]!["kid"]!.GetValue<string>();
    }

    [Fact]
    public async Task RequestThatIsBelowNoIssuerIsNotFound()
    {
        // no tenant of that name, and no transmitter at the host without a path
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example/tenants/unknown/streams", "x")).Status);
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example/.well-known/ssf-configuration")).Status);
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example/streams", "x")).Status);
        // the path of one tenant at the host of another
        Assert.Equal(404, (await CallAsync("GET", "https://initech.ssf.example/.well-known/ssf-configuration/tenants/acme")).Status);
        Assert.Equal(404, (await CallAsync("GET", "https://other.example/tenants/acme/streams", "token-of-" + Acme)).Status);
        // a tenant whose name starts like another's
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example/tenants/acme2/streams", "token-of-" + Acme)).Status);
        // without TLS, which is for a loopback address only
        Assert.Equal(404, (await CallAsync("GET", "http://ssf.example/tenants/acme/jwks")).Status);
        // and what is no endpoint, whoever asks
        Assert.Equal(404, (await CallAsync("GET", Acme + "/nothing", "token-of-" + Acme)).Status);
        Assert.Equal(404, (await CallAsync("POST", Acme + "/poll/", "token-of-" + Acme, "{}")).Status);
        Assert.False(await _endpoints.HandlesAsync(new Uri("https://ssf.example/tenants/unknown/jwks")));
        Assert.False(await _endpoints.PermitsCrossOriginAsync(new Uri("https://ssf.example/tenants/unknown/jwks")));
        Assert.False(await _endpoints.PermitsCrossOriginAsync(new Uri(Acme + "/streams")));
    }

    [Fact]
    public async Task RequestWithoutHostIsForNoTransmitter()
    {
        Assert.Equal(404, (await CallAsync("GET", "/tenants/acme/streams", "token-of-" + Acme)).Status);
        Assert.False(await _endpoints.HandlesAsync(new Uri("/tenants/acme/jwks", UriKind.Relative)));
    }

    [Fact]
    public async Task TransmittersAreRegisteredAndUnregisteredWhileRunning()
    {
        SsfTransmitters transmitters = SsfTransmitters.Of(_acme);
        // the two sides of the registry: one puts transmitters in service, the other finds them
        ISsfTransmitterRegistrar registrar = transmitters;
        ISsfTransmitterResolver resolver = transmitters;
        SsfTransmitterEndpoints endpoints = new(resolver, Authenticator);
        Assert.Equal(404, (await CallAsync(endpoints, "GET", Globex + "/jwks")).Status);

        await registrar.RegisterAsync(_globex);
        Assert.Equal(200, (await CallAsync(endpoints, "GET", Globex + "/jwks")).Status);
        Assert.Same(_globex, await transmitters.ResolveAsync(Globex));
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(async () => await registrar.RegisterAsync(_globex));
        Assert.DoesNotContain("ssf.example", refused.Message);

        Assert.Same(_globex, await registrar.UnregisterAsync(Globex));
        Assert.Null(await registrar.UnregisterAsync(Globex));
        Assert.Equal(404, (await CallAsync(endpoints, "GET", Globex + "/jwks")).Status);
        Assert.Same(_acme, await transmitters.ResolveAsync(Acme));
        Assert.Throws<ArgumentException>(() => SsfTransmitters.Of(_acme, _acme));
    }

    // ---- each tenant answers for itself

    [Fact]
    public async Task ReceiversOfTheSameNameHaveAStreamAtEachTenant()
    {
        JsonObject acmeStream = await CreateStreamAsync(Acme);
        JsonObject globexStream = await CreateStreamAsync(Globex);
        JsonObject initechStream = await CreateStreamAsync(Initech);

        Assert.Equal(Acme, acmeStream["iss"]!.GetValue<string>());
        Assert.Equal(Acme + "/poll/" + acmeStream["stream_id"], acmeStream["delivery"]!["endpoint_url"]!.GetValue<string>());
        Assert.Equal(Globex, globexStream["iss"]!.GetValue<string>());
        Assert.Equal(Initech + "/poll/" + initechStream["stream_id"], initechStream["delivery"]!["endpoint_url"]!.GetValue<string>());
        // each tenant delivers what it supports
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], acmeStream["events_delivered"]!.AsArray().Select(type => type!.GetValue<string>()));
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.CaepCredentialChange],
            globexStream["events_delivered"]!.AsArray().Select(type => type!.GetValue<string>()));
        // one stream per receiver, at each of them
        Assert.Equal(409, (await CallAsync("POST", Acme + "/streams", "token-of-" + Acme, "{}")).Status);
    }

    [Fact]
    public async Task MetadataIsThatOfTheIssuerTheUrlIsBelow()
    {
        JsonObject acme = Json(await CallAsync("GET", "https://ssf.example/.well-known/ssf-configuration/tenants/acme"));
        Assert.Equal(Acme, acme["issuer"]!.GetValue<string>());
        Assert.Equal(Acme + "/jwks", acme["jwks_uri"]!.GetValue<string>());
        Assert.Equal(Globex, Json(await CallAsync("GET", "https://ssf.example/.well-known/ssf-configuration/tenants/globex"))["issuer"]!.GetValue<string>());
        Assert.Equal(Initech, Json(await CallAsync("GET", "https://initech.ssf.example/.well-known/ssf-configuration"))["issuer"]!.GetValue<string>());
        Assert.Equal(_acme.JwkSet.ToJsonString(), (await CallAsync("GET", Acme + "/jwks")).Body);
        Assert.Equal("/.well-known/ssf-configuration/tenants/acme", SsfTransmitterEndpoints.MetadataPath(Acme));
        Assert.Equal("/.well-known/ssf-configuration", SsfTransmitterEndpoints.MetadataPath(Initech));
        Assert.True(await _endpoints.PermitsCrossOriginAsync(new Uri(Globex + "/jwks")));
        Assert.True(await _endpoints.HandlesAsync(new Uri(Globex + "/streams")));
    }

    [Fact]
    public async Task HostIsNotCaseSensitiveAndThePortOfHttpsMayBeNamed()
    {
        Assert.Equal(200, (await CallAsync("GET", "https://SSF.example/tenants/acme/jwks")).Status);
        Assert.Equal(200, (await CallAsync("GET", "https://ssf.example:443/tenants/acme/jwks")).Status);
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example:8443/tenants/acme/jwks")).Status);
        // the path is compared as it is: a tenant is not another for the case of its name
        Assert.Equal(404, (await CallAsync("GET", "https://ssf.example/tenants/ACME/jwks")).Status);
    }

    [Fact]
    public async Task TransmitterOfATenantIsResolvedWhenItIsAskedFor()
    {
        List<string> asked = [];
        SsfTransmitterEndpoints endpoints = new(new Asked(asked, _acme), Authenticator);

        Assert.Equal(200, (await CallAsync(endpoints, "GET", Acme + "/jwks")).Status);
        Assert.Equal(200, (await CallAsync(endpoints, "GET", "https://ssf.example/.well-known/ssf-configuration/tenants/acme")).Status);
        Assert.Equal(404, (await CallAsync(endpoints, "POST", Acme + "/poll/stream-1", "token-of-" + Acme, "{}")).Status);
        // the issuer is read off the URL: one transmitter is asked for, not all are tried
        Assert.Equal([Acme, Acme, Acme], asked);

        asked.Clear();
        Assert.Equal(404, (await CallAsync(endpoints, "GET", Globex + "/jwks")).Status);
        Assert.Equal([Globex, "https://ssf.example:443/tenants/globex"], asked);
    }

    private sealed class Asked(List<string> asked, SsfTransmitter known) : ISsfTransmitterResolver
    {
        public ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default)
        {
            asked.Add(issuer);
            return ValueTask.FromResult((issuer == known.Settings.Issuer) ? known : null);
        }
    }

    [Fact]
    public async Task TransmittersDelegateToWhatTheApplicationGivesThem()
    {
        InMemorySsfTransmitterRegistry registry = new();
        List<string> registered = [];
        SsfTransmitters transmitters = new(registry, new Announcing(registry, registered));

        Assert.Null(await transmitters.ResolveAsync(Acme));
        await transmitters.RegisterAsync(_acme);
        Assert.Same(_acme, await transmitters.ResolveAsync(Acme));
        Assert.Equal([_acme], registry.All);
        // a registrar that only passes transmitters on lists none
        Assert.Empty(transmitters.All);
        Assert.Same(_acme, await transmitters.UnregisterAsync(Acme));
        Assert.Null(await transmitters.ResolveAsync(Acme));
        Assert.Equal(["+" + Acme, "-" + Acme], registered);
    }

    private sealed class Announcing(InMemorySsfTransmitterRegistry registry, List<string> registered) : ISsfTransmitterRegistrar
    {
        public ValueTask RegisterAsync(SsfTransmitter transmitter, CancellationToken cancellationToken = default)
        {
            registered.Add("+" + transmitter.Settings.Issuer);
            return registry.RegisterAsync(transmitter, cancellationToken);
        }

        public ValueTask<SsfTransmitter?> UnregisterAsync(string issuer, CancellationToken cancellationToken = default)
        {
            registered.Add("-" + issuer);
            return registry.UnregisterAsync(issuer, cancellationToken);
        }
    }

    [Fact]
    public async Task RegistryInMemoryListsWhatIsRegistered()
    {
        InMemorySsfTransmitterRegistry registry = new();
        Assert.Empty(registry.All);
        await registry.RegisterAsync(_acme);
        await registry.RegisterAsync(_globex);
        Assert.Equal(2, registry.All.Count);
        Assert.Contains(_acme, registry.All);
        Assert.Contains(_globex, registry.All);
        // and so do the transmitters that are held in memory
        SsfTransmitters transmitters = SsfTransmitters.Of(_acme, _globex);
        Assert.Equal(2, transmitters.All.Count);
        await transmitters.UnregisterAsync(Acme);
        Assert.Equal([_globex], transmitters.All);
        await Assert.ThrowsAsync<ArgumentException>(async () => await registry.RegisterAsync(_acme));
        await registry.UnregisterAsync(Acme);
        Assert.Equal([_globex], registry.All);
    }

    /// <summary>
    /// The settings of a transmitter may write its issuer with the host in another case or with
    /// the port of its scheme: it is found as the endpoints ask for it, and registered once.
    /// </summary>
    [Fact]
    public async Task IssuerIsFoundWhicheverWayTheSettingsWriteItsHostAndPort()
    {
        await using SsfTransmitter written = Transmitter("https://SSF.Example:443/Tenants/Hooli/");
        SsfTransmitters transmitters = SsfTransmitters.Of(written);
        Assert.Same(written, await transmitters.ResolveAsync("https://ssf.example/Tenants/Hooli"));
        Assert.Same(written, await transmitters.ResolveAsync("https://ssf.example:443/Tenants/Hooli"));
        // the path is compared as it is
        Assert.Null(await transmitters.ResolveAsync("https://ssf.example/tenants/hooli"));
        Assert.Null(await transmitters.ResolveAsync("https://ssf.example:8443/Tenants/Hooli"));
        SsfTransmitterEndpoints endpoints = new(transmitters, Authenticator);
        Assert.Equal(200, (await CallAsync(endpoints, "GET", "https://ssf.example/Tenants/Hooli/jwks")).Status);
        await using SsfTransmitter again = Transmitter("https://ssf.example/Tenants/Hooli");
        await Assert.ThrowsAsync<ArgumentException>(async () => await transmitters.RegisterAsync(again));
        Assert.Same(written, await transmitters.UnregisterAsync("https://ssf.example/Tenants/Hooli"));
    }

    /// <summary>
    /// A registry several threads write: an issuer is registered once, whoever comes first.
    /// </summary>
    [Fact]
    public async Task IssuerIsRegisteredOnceWhenSeveralRegisterItAtTheSameMoment()
    {
        InMemorySsfTransmitterRegistry registry = new();
        // let go together, and without a thread of the pool held while they wait: a test that
        // blocks eight of them leaves the other tests of the run without one for a while
        TaskCompletionSource together = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int registered = 0;
        Task[] registering = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await together.Task;
            try
            {
                await registry.RegisterAsync(_acme);
                Interlocked.Increment(ref registered);
            }
            catch (ArgumentException)
            {
                // there already
            }
        }))];
        together.SetResult();
        await Task.WhenAll(registering);
        Assert.Equal(1, registered);
        Assert.Equal([_acme], registry.All);
    }

    [Fact]
    public void PathHasTheShapeOfAnEndpointWhateverTheTransmittersAre()
    {
        foreach (string path in new[]
        {
            "/.well-known/ssf-configuration", "/.well-known/ssf-configuration/tenants/acme", "/.well-known/sse-configuration", "/jwks",
            "/tenants/acme/streams", "/status", "/t/subjects/add", "/t/subjects/remove", "/verify", "/t/poll/stream-1",
        })
        {
            Assert.True(SsfTransmitterEndpoints.MayHandle(path), path);
        }
        foreach (string? path in new[] { null, "", "/", "/.well-known/ssf-configurations", "/tenants/acme", "/t/poll/", "/t/poll", "/api/orders/7" })
        {
            Assert.False(SsfTransmitterEndpoints.MayHandle(path), path);
        }
    }
}
