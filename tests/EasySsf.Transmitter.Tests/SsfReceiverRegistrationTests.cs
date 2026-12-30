using System.Text.Json;

using EasySsf.Core;
using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What a transmitter knows of a receiver apart from its streams, and what follows from it for
/// the streams of that receiver.
/// </summary>
public sealed class SsfReceiverRegistrationTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private const string SessionRevoked = SsfEventTypes.CaepSessionRevoked;

    private const string PollStream = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly TransmitterFixture _fixture = new();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        return _fixture.DisposeAsync().AsTask();
    }

    private ValueTask RegisterAsync(SsfReceiverRegistration registration)
    {
        return _fixture.Transmitter.Registrations.SaveAsync(registration);
    }

    private static string PushStream(string endpoint)
    {
        return "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + endpoint + "\"}}";
    }

    // ---- what is refused

    [Fact]
    public async Task DeliveryMethodTheReceiverMayNotAskForIsRefused()
    {
        await RegisterAsync(new SsfReceiverRegistration("receiver") { DeliveryMethods = new HashSet<SsfDeliveryMethod> { SsfDeliveryMethod.Poll } });
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/streams", Token, PushStream("https://receiver.example/push"))).Status);
        string streamId = await _fixture.CreateStreamAsync(PollStream);
        // nor by changing the stream it has
        Assert.Equal(400, (await _fixture.CallAsync("PATCH", "/streams", Token,
            "{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}")).Status);
        // another receiver is not held to it
        Assert.Equal(201, (await _fixture.CallAsync("POST", "/streams", TransmitterFixture.OtherToken, PushStream("https://other.example/push"))).Status);
    }

    [Fact]
    public async Task PushEndpointThatWasNotAgreedWithTheReceiverIsRefused()
    {
        await RegisterAsync(new SsfReceiverRegistration("receiver") { PushEndpointPatterns = ["https://receiver.example/ssf/*"] });
        foreach (string elsewhere in new[] { "https://attacker.example/ssf/push", "https://receiver.example/other", "https://receiver.example.attacker.example/ssf/push" })
        {
            (int status, JsonElement? body, _) = await _fixture.CallAsync("POST", "/streams", Token, PushStream(elsewhere));
            Assert.Equal(400, status);
            Assert.Contains("endpoint_url", body!.Value.GetProperty("error_description").GetString());
        }
        // and what the transmitter does not push to at all stays refused, whatever the receiver is registered with
        await RegisterAsync(new SsfReceiverRegistration("receiver") { PushEndpointPatterns = ["http://receiver.example/*"] });
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/streams", Token, PushStream("http://receiver.example/push"))).Status);

        await RegisterAsync(new SsfReceiverRegistration("receiver") { PushEndpointPatterns = ["https://receiver.example/ssf/*"] });
        Assert.Equal(201, (await _fixture.CallAsync("POST", "/streams", Token, PushStream("https://receiver.example/ssf/push"))).Status);
    }

    [Fact]
    public async Task ReceiverThatMayOnlyReadDoesNotManageWhateverItsCredentialsAllow()
    {
        string streamId = await _fixture.CreateStreamAsync(PollStream);
        await RegisterAsync(new SsfReceiverRegistration("receiver") { Access = SsfReceiverAccess.Read });
        Assert.Equal(403, (await _fixture.CallAsync("POST", "/streams", Token, PollStream)).Status);
        Assert.Equal(403, (await _fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, Token)).Status);
        Assert.Equal(200, (await _fixture.CallAsync("GET", "/streams", Token)).Status);
        Assert.Equal(200, (await _fixture.CallAsync("POST", "/poll/" + streamId, Token, "{}")).Status);
        // the registration is taken away: a receiver as every other again
        Assert.True(await _fixture.Transmitter.Registrations.DeleteAsync("receiver"));
        Assert.Equal(204, (await _fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, Token)).Status);
    }

    [Fact]
    public async Task EventTheReceiverMayNotGetIsNeitherOfferedNorDelivered()
    {
        await RegisterAsync(new SsfReceiverRegistration("receiver") { Events = ["CaepSessionRevoked"] });
        (int status, JsonElement? created, _) = await _fixture.CallAsync("POST", "/streams", Token,
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"" + SessionRevoked + "\",\"" + SsfEventTypes.CaepCredentialChange + "\"]}");
        Assert.Equal(201, status);
        SsfStreamConfiguration stream = new(created);
        Assert.Equal([SessionRevoked], stream.EventsSupported);
        Assert.Equal([SessionRevoked], stream.EventsDelivered);
        Assert.Equal(1, await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(0, await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", null)!, Alice));

        // taken away later: a stream that still names the event does not get it any more
        await RegisterAsync(new SsfReceiverRegistration("receiver") { Events = ["CaepCredentialChange"] });
        Assert.Equal(0, await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal([SsfEventTypes.CaepCredentialChange],
            new SsfStreamConfiguration((await _fixture.CallAsync("GET", "/streams?stream_id=" + stream.StreamId, Token)).Body).EventsSupported);
    }

    [Fact]
    public async Task VerificationIsAskedForAsOftenAsTheReceiverIsRegisteredWith()
    {
        string streamId = await _fixture.CreateStreamAsync(PollStream);
        string verify = "{\"stream_id\":\"" + streamId + "\"}";
        await RegisterAsync(new SsfReceiverRegistration("receiver") { MinVerificationInterval = TimeSpan.FromMinutes(10) });
        Assert.Equal(TimeSpan.FromMinutes(10), new SsfStreamConfiguration((await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token)).Body).MinVerificationInterval);
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        // the interval of the transmitter, a minute, is over, the one of the receiver is not
        _fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(429, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        // no limit
        await RegisterAsync(new SsfReceiverRegistration("receiver") { MinVerificationInterval = TimeSpan.Zero });
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfReceiverRegistration("receiver") { MinVerificationInterval = TimeSpan.FromSeconds(-1) });
    }

    // ---- what a receiver gets

    [Fact]
    public async Task SetsOfAReceiverHaveTheAudienceItIsRegisteredWith()
    {
        await RegisterAsync(new SsfReceiverRegistration("receiver") { Audience = ["https://receiver.example", "urn:example:tenant-1"] });
        (_, JsonElement? created, _) = await _fixture.CallAsync("POST", "/streams", Token, PollStream);
        SsfStreamConfiguration stream = new(created);
        Assert.Equal(["https://receiver.example", "urn:example:tenant-1"], stream.Audience);
        await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        (_, JsonElement? polled, _) = await _fixture.CallAsync("POST", "/poll/" + stream.StreamId, Token, "{}");
        string set = polled!.Value.GetProperty("sets").EnumerateObject().Single().Value.GetString()!;
        Assert.Equal(["https://receiver.example", "urn:example:tenant-1"], TransmitterFixture.Claims(set)["aud"]!.AsArray().Select(aud => aud!.GetValue<string>()));
    }

    [Fact]
    public async Task StreamOfAReceiverStartsInTheStatusItIsRegisteredWith()
    {
        await RegisterAsync(new SsfReceiverRegistration("receiver") { DefaultStreamStatus = SsfStreamState.Paused });
        string streamId = await _fixture.CreateStreamAsync(PollStream);
        Assert.Equal("paused", (await _fixture.CallAsync("GET", "/status?stream_id=" + streamId, Token)).Body!.Value.GetProperty("status").GetString());
        // what is published meanwhile is kept, and handed out once the stream is enabled
        Assert.Equal(1, await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
        Assert.Equal(200, (await _fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}")).Status);
        Assert.Contains((await _fixture.PollAsync(streamId)).Jtis, jti => jti.Length > 0);
    }

    // ---- the registration itself

    [Fact]
    public void RegistrationIsKeptAsJsonAndReadBack()
    {
        SsfReceiverRegistration registration = new("receiver")
        {
            ClientId = "client-1",
            Description = "Tëst",
            Audience = ["https://receiver.example"],
            Events = ["CaepSessionRevoked", SsfEventTypes.CaepSessionRevoked, "CaepCredentialChange"],
            DeliveryMethods = new HashSet<SsfDeliveryMethod> { SsfDeliveryMethod.Push },
            Access = SsfReceiverAccess.Read,
            PushEndpointPatterns = ["https://receiver.example/*"],
            MinVerificationInterval = TimeSpan.FromSeconds(30),
            DefaultStreamStatus = SsfStreamState.Disabled,
            InactivityTimeout = TimeSpan.FromHours(1),
            VerifyStreamAfterCreation = true,
            VerificationRegardlessOfStatus = false,
            TracePropagation = true,
            Attributes = SsfJson.Parse("{\"tenant\":\"acme\",\"plan\":{\"seats\":5}}"),
        };
        // an alias and its URI are one event type
        Assert.Equal([SessionRevoked, SsfEventTypes.CaepCredentialChange], registration.Events);
        string json = registration.ToJsonObject().ToJsonString();
        SsfReceiverRegistration read = SsfReceiverRegistration.Parse(SsfJson.Parse(json));
        Assert.Equal(json, read.ToJsonObject().ToJsonString());
        Assert.Equal("client-1", read.ClientId);
        Assert.Equal(SsfReceiverAccess.Read, read.Access);
        Assert.Equal(SsfStreamState.Disabled, read.DefaultStreamStatus);
        Assert.Equal((TimeSpan.FromHours(1), true, false), (read.InactivityTimeout, read.VerifyStreamAfterCreation, read.VerificationRegardlessOfStatus));
        Assert.True(read.TracePropagation);
        Assert.Equal(5, read.Attributes.GetProperty("plan").GetProperty("seats").GetInt32());
        // what says nothing is nothing, and members this library does not have are passed over
        SsfReceiverRegistration plain = SsfReceiverRegistration.Parse(SsfJson.Parse(
            "{\"name\":\"r\",\"profile\":\"SSF_1_0\",\"trace_propagation\":1,\"inactivity_timeout\":60,\"verify_stream_after_creation\":\"yes\"}"));
        // as the Java library writes it, in seconds
        Assert.Equal(TimeSpan.FromSeconds(60), plain.InactivityTimeout);
        Assert.Null(plain.VerifyStreamAfterCreation);
        Assert.Null(plain.VerificationRegardlessOfStatus);
        Assert.Null(plain.TracePropagation);
        Assert.Null(plain.Events);
        Assert.Null(plain.DeliveryMethods);
        Assert.Null(plain.MinVerificationInterval);
        Assert.Equal(SsfReceiverAccess.Manage, plain.Access);
        Assert.True(plain.AllowsPushEndpoint(new Uri("https://anywhere.example/push")));
        Assert.Throws<ArgumentException>(() => SsfReceiverRegistration.Parse(SsfJson.Parse("{}")));
        Assert.Throws<ArgumentException>(() => new SsfReceiverRegistration(" "));
        Assert.Throws<ArgumentException>(() => new SsfReceiverRegistration("r") { Attributes = SsfJson.Parse("[]") });
        // neither audience nor attributes
        Assert.Equal("SsfReceiverRegistration[receiver, client client-1]", registration.ToString());
    }
}
