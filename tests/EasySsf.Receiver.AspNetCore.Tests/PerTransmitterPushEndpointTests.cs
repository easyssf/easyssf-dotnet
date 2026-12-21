using System.Net;
using System.Text.Json.Nodes;

using EasySsf.Receiver.Event;
using EasySsf.Testing;

using Microsoft.Extensions.DependencyInjection;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.AspNetCore.Tests;

/// <summary>
/// A receiver with a push endpoint for every transmitter next to the one for all of them
/// (<c>Push:Endpoints=Both</c>): two transmitters that push, each with a header of its own, and one
/// that is polled.
/// </summary>
public sealed class PerTransmitterPushEndpointTests : IAsyncLifetime
{
    private readonly TestTransmitter _keycloak = new();

    private readonly TestTransmitter _okta = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "okta.example");

    private readonly TestTransmitter _polled = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "polled.example");

    private readonly List<string> _handled = [];

    private ReceiverApp _app = null!;

    public async Task InitializeAsync()
    {
        _app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _keycloak.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Push:ExpectedAuthHeader"] = "Bearer keycloak-secret",
            ["EasySsf:Receiver:Push:Endpoints"] = "Both",
            ["EasySsf:Receiver:Transmitters:okta:TransmitterIssuer"] = _okta.Issuer,
            ["EasySsf:Receiver:Transmitters:okta:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Transmitters:okta:Push:ExpectedAuthHeader"] = "Bearer okta-secret",
            ["EasySsf:Receiver:Transmitters:polled:TransmitterIssuer"] = _polled.Issuer,
            ["EasySsf:Receiver:Transmitters:polled:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Transmitters:polled:DeliveryMethod"] = "Poll",
            ["EasySsf:Receiver:Transmitters:polled:Poll:EndpointUrl"] = _polled.PollUri,
            ["EasySsf:Receiver:Transmitters:polled:Poll:AutoStartup"] = "false",
        }, configure: builder => builder.Services.AddSingleton(SsfEventHandler.Of((context, _) =>
        {
            lock (_handled)
            {
                _handled.Add(context.EventToken.Iss);
            }
            return Task.CompletedTask;
        })), transmitters: [_keycloak, _okta, _polled]);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _keycloak.Dispose();
        _okta.Dispose();
        _polled.Dispose();
    }

    [Fact]
    public async Task NameThatIsNotATransmitterThatPushesIsNotFound()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _app.PushAsync(Set(_keycloak), "Bearer keycloak-secret", "/ssf/push/auth0")).StatusCode);
        // a transmitter that is polled has no push endpoint
        Assert.Equal(HttpStatusCode.NotFound, (await _app.PushAsync(Set(_polled), null, "/ssf/push/polled")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _app.PushAsync(Set(_keycloak), "Bearer keycloak-secret", "/ssf/push/okta/more")).StatusCode);
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task EndpointOfATransmitterRejectsTheSetOfAnotherTransmitter()
    {
        // a valid SET of the other transmitter, with the header of the other one
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(Set(_okta), "Bearer okta-secret", "/ssf/push/default")).StatusCode);
        // and with the header of the endpoint
        using HttpResponseMessage response = await _app.PushAsync(Set(_okta), "Bearer keycloak-secret", "/ssf/push/default");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonObject error = (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("invalid_issuer", error["err"]!.GetValue<string>());
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task EndpointOfATransmitterChecksItsHeaderBeforeItReadsTheBody()
    {
        // a body that is too large: the caller that is not the transmitter is told so first, 401
        // and not 413
        string tooLarge = new('x', 256 * 1024 + 1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(tooLarge, "Bearer wrong", "/ssf/push/okta")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(tooLarge, null, "/ssf/push/okta")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(tooLarge, "Bearer keycloak-secret", "/ssf/push/okta")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _app.PushAsync(tooLarge, "Bearer okta-secret", "/ssf/push/okta")).StatusCode);
        // the shared endpoint of several transmitters cannot tell without the SET
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _app.PushAsync(tooLarge, "Bearer wrong")).StatusCode);
    }

    [Fact]
    public async Task EndpointOfATransmitterAcceptsItsSets()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _app.PushAsync(Set(_keycloak), "Bearer keycloak-secret", "/ssf/push/default")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _app.PushAsync(Set(_okta), "Bearer okta-secret", "/ssf/push/okta")).StatusCode);
        Assert.Equal([_keycloak.Issuer, _okta.Issuer], _handled);
    }

    [Fact]
    public async Task SharedEndpointServesAllTransmittersAsBefore()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _app.PushAsync(Set(_keycloak), "Bearer keycloak-secret")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _app.PushAsync(Set(_okta), "Bearer okta-secret")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(Set(_okta), "Bearer keycloak-secret")).StatusCode);
    }

    [Fact]
    public async Task EndpointOfATransmitterOnlyTakesPost()
    {
        using HttpResponseMessage response = await _app.Client.GetAsync("/ssf/push/okta");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Contains("POST", response.Content.Headers.Allow);
    }

    private static string Set(TestTransmitter transmitter)
    {
        return transmitter.Set("CaepSessionRevoked", Opaque("session-1"));
    }
}

/// <summary>
/// A receiver whose transmitters each push to an endpoint of their own and to none other
/// (<c>Push:Endpoints=PerTransmitter</c>), with a path of its own.
/// </summary>
public sealed class PerTransmitterPushEndpointOnlyTests : IAsyncLifetime
{
    private readonly TestTransmitter _transmitter = new();

    private readonly List<string> _handled = [];

    private ReceiverApp _app = null!;

    public async Task InitializeAsync()
    {
        _app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:Push:Endpoints"] = "PerTransmitter",
            ["EasySsf:Receiver:Push:EndpointPath"] = "/events/",
            ["EasySsf:Receiver:Transmitters:acme:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:Transmitters:acme:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Transmitters:acme:Push:ExpectedAuthHeader"] = "Bearer acme-secret",
        }, configure: builder => builder.Services.AddSingleton(SsfEventHandler.Of((context, _) =>
        {
            _handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        })), transmitters: _transmitter);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _transmitter.Dispose();
    }

    [Fact]
    public async Task SharedEndpointDoesNotExist()
    {
        string set = _transmitter.Set("CaepSessionRevoked", Opaque("session-1"));
        Assert.Equal(HttpStatusCode.NotFound, (await _app.PushAsync(set, "Bearer acme-secret", "/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _app.PushAsync(set, "Bearer acme-secret", "/ssf/push")).StatusCode);
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task TransmitterPushesToTheEndpointWithItsName()
    {
        string set = _transmitter.Set("CaepSessionRevoked", Opaque("session-1"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.PushAsync(set, "Bearer wrong", "/events/acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _app.PushAsync(set, "Bearer acme-secret", "/events/acme")).StatusCode);
        Assert.Single(_handled);
    }
}
