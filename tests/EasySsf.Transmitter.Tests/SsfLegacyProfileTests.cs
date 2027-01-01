using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// A transmitter with a receiver of SSF 1.0 and one of the legacy profile
/// (<see cref="SsfProfile.SseCaep"/>): what the legacy receiver gets that looks different, and
/// that the other one notices nothing of it.
/// </summary>
public sealed class SsfLegacyProfileTests : IAsyncLifetime
{
    private const string Issuer = "https://transmitter.example/tenants/one";

    private static readonly string LegacyPoll = SsfDeliveryMethod.Poll.LegacyUri();

    private readonly InMemorySsfReceiverRegistrationStore _registrations = new();

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    private readonly List<SsfTransmitter> _transmitters = [];

    public async Task InitializeAsync()
    {
        await _registrations.SaveAsync(new SsfReceiverRegistration("legacy") { Profile = SsfProfile.SseCaep });
    }

    public async Task DisposeAsync()
    {
        foreach (SsfTransmitter transmitter in _transmitters)
        {
            await transmitter.DisposeAsync();
        }
        _signer.Dispose();
    }

    private SsfTransmitter Transmitter(SsfProfile[] profiles, ISsfSetPusher? pusher = null)
    {
        SsfTransmitter transmitter = new(new SsfTransmitterSettings(Issuer) { Profiles = profiles }, _signer,
            new SsfTransmitterParts { Registrations = _registrations, Pusher = pusher });
        _transmitters.Add(transmitter);
        return transmitter;
    }

    private static SsfTransmitterEndpoints Endpoints(SsfTransmitter transmitter)
    {
        return new SsfTransmitterEndpoints(transmitter, SsfReceiverAuthenticators.AnyOf(
            new FixedTokenSsfReceiverAuthenticator("legacy", "legacy"), new FixedTokenSsfReceiverAuthenticator("current", "current")));
    }

    private static Task<SsfEndpointResponse> CallAsync(SsfTransmitterEndpoints endpoints, string method, string path, string token, string body)
    {
        return endpoints.HandleAsync(new SsfEndpointRequest(method, new Uri(Issuer + path), "Bearer " + token, Encoding.UTF8.GetBytes(body)));
    }

    private static string Delivery(string method, string? endpoint = null)
    {
        JsonObject delivery = new() { ["method"] = method };
        if (endpoint is not null)
        {
            delivery["endpoint_url"] = endpoint;
        }
        return new JsonObject { ["delivery"] = delivery }.ToJsonString();
    }

    private static JsonElement Claims(string set)
    {
        string payload = set.Split('.')[1].Replace('-', '+').Replace('_', '/');
        return SsfJson.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
    }

    private static JsonElement Event(JsonElement set, string type)
    {
        return set.GetProperty("events").GetProperty("https://schemas.openid.net/secevent/caep/event-type/" + type);
    }

    private static async Task<List<JsonElement>> PollAsync(SsfTransmitterEndpoints endpoints, string receiver, string streamId)
    {
        SsfEndpointResponse polled = await CallAsync(endpoints, "POST", "/poll/" + streamId, receiver, "{}");
        Assert.Equal(200, polled.Status);
        return [.. SsfJson.Parse(polled.Body!).GetProperty("sets").EnumerateObject().Select(set => Claims(set.Value.GetString()!))];
    }

    private static ISsfEvent SessionRevoked()
    {
        return SsfCaepEvent.Of("CaepSessionRevoked", SsfJson.Parse("{\"event_timestamp\":1798000000}"))!;
    }

    [Fact]
    public async Task TransmitterThatDoesNotSpeakTheLegacyProfileHasNothingOfIt()
    {
        SsfTransmitter current = Transmitter([SsfProfile.Ssf10]);
        SsfTransmitterEndpoints endpoints = Endpoints(current);
        Uri legacyMetadata = new("https://transmitter.example/.well-known/sse-configuration/tenants/one");
        Assert.False(await endpoints.HandlesAsync(legacyMetadata));
        Assert.Equal(404, (await endpoints.HandleAsync(new SsfEndpointRequest("GET", legacyMetadata, null, null))).Status);
        Assert.Null(current.SseMetadata);
        // also not for a receiver that is registered with it
        Assert.Equal(400, (await CallAsync(endpoints, "POST", "/streams", "legacy", Delivery(LegacyPoll))).Status);
    }

    /// <summary>
    /// The registration of a receiver may say the drafts where the transmitter does not speak
    /// them, one that is kept in a store and outlives a change of the settings for instance. Its
    /// SETs are the ones of SSF 1.0: a SET without sub_id is one of the drafts and nothing a
    /// transmitter of SSF 1.0 sends.
    /// </summary>
    [Fact]
    public async Task TransmitterThatDoesNotSpeakTheLegacyProfileSendsNoSetInItsShape()
    {
        SsfTransmitter current = Transmitter([SsfProfile.Ssf10]);
        SsfTransmitterEndpoints endpoints = Endpoints(current);
        SsfEndpointResponse created = await CallAsync(endpoints, "POST", "/streams", "legacy", Delivery(SsfDeliveryMethods.PollUri));
        Assert.Equal(201, created.Status);
        await current.PublishAsync(SessionRevoked(), SsfSubject.ForEmail("alice@example.com"), new SsfPublication(Txn: "txn-1"));
        JsonElement set = Assert.Single(await PollAsync(endpoints, "legacy", SsfJson.Parse(created.Body!).GetProperty("stream_id").GetString()!));
        Assert.True(set.TryGetProperty("sub_id", out _));
        Assert.Equal("txn-1", set.GetProperty("txn").GetString());
        Assert.False(Event(set, "session-revoked").TryGetProperty("subject", out _));
    }

    [Fact]
    public async Task ReceiverOfSsfDoesNotGetTheNamesOfTheDrafts()
    {
        SsfTransmitterEndpoints endpoints = Endpoints(Transmitter([SsfProfile.Ssf10, SsfProfile.SseCaep]));
        SsfEndpointResponse refused = await CallAsync(endpoints, "POST", "/streams", "current", Delivery(LegacyPoll));
        Assert.Equal(400, refused.Status);
        Assert.Contains("urn:ietf:rfc:8936", refused.Body);
    }

    [Fact]
    public async Task LegacyMetadataIsTheMetadataWithoutWhatTheDraftsDidNotHave()
    {
        SsfTransmitter transmitter = Transmitter([SsfProfile.Ssf10, SsfProfile.SseCaep]);
        SsfTransmitterEndpoints endpoints = Endpoints(transmitter);
        Uri location = new("https://transmitter.example/.well-known/sse-configuration/tenants/one");
        Assert.True(await endpoints.HandlesAsync(location));
        SsfEndpointResponse response = await endpoints.HandleAsync(new SsfEndpointRequest("GET", location, null, null));
        Assert.Equal(200, response.Status);
        JsonElement legacy = SsfJson.Parse(response.Body!);
        foreach (string ofSsf in new[] { "spec_version", "status_endpoint", "authorization_schemes", "default_subjects" })
        {
            Assert.False(legacy.TryGetProperty(ofSsf, out _), ofSsf);
        }
        Assert.Equal(Issuer, legacy.GetProperty("issuer").GetString());
        Assert.Equal(Issuer + "/jwks", legacy.GetProperty("jwks_uri").GetString());
        Assert.Equal(Issuer + "/streams", legacy.GetProperty("configuration_endpoint").GetString());
        Assert.Equal(Issuer + "/verify", legacy.GetProperty("verification_endpoint").GetString());
        Assert.Equal(["https://schemas.openid.net/secevent/risc/delivery-method/push", "https://schemas.openid.net/secevent/risc/delivery-method/poll"],
            legacy.GetProperty("delivery_methods_supported").EnumerateArray().Select(method => method.GetString()));
        // a public document like the other one: a page of another origin may read it
        Assert.True(await endpoints.PermitsCrossOriginAsync(location));
        // and the metadata of SSF 1.0 is what it was
        JsonElement current = transmitter.Metadata.Claims;
        foreach (string ofSsf in new[] { "spec_version", "status_endpoint", "authorization_schemes", "default_subjects" })
        {
            Assert.True(current.TryGetProperty(ofSsf, out _), ofSsf);
        }
        Assert.Equal(["urn:ietf:rfc:8935", "urn:ietf:rfc:8936"], current.GetProperty("delivery_methods_supported").EnumerateArray().Select(method => method.GetString()));
    }

    [Fact]
    public async Task LegacyReceiverGetsItsStreamAndItsSetsInTheShapeOfTheDrafts()
    {
        SsfTransmitter transmitter = Transmitter([SsfProfile.Ssf10, SsfProfile.SseCaep]);
        SsfTransmitterEndpoints endpoints = Endpoints(transmitter);
        // a receiver of the drafts sends what it thinks is its to say; iss and aud are the transmitter's all the same
        SsfEndpointResponse created = await CallAsync(endpoints, "POST", "/streams", "legacy",
            "{\"iss\":\"https://somebody.example\",\"aud\":\"somebody\",\"format\":\"iss_sub\",\"delivery\":{\"method\":\"" + LegacyPoll + "\"}}");
        Assert.Equal(201, created.Status);
        JsonElement legacyStream = SsfJson.Parse(created.Body!);
        Assert.Equal(Issuer, legacyStream.GetProperty("iss").GetString());
        Assert.Equal(["legacy"], legacyStream.GetProperty("aud").EnumerateArray().Select(aud => aud.GetString()));
        // the name it used is the name it gets back
        Assert.Equal(LegacyPoll, legacyStream.GetProperty("delivery").GetProperty("method").GetString());
        JsonElement currentStream = SsfJson.Parse((await CallAsync(endpoints, "POST", "/streams", "current", Delivery(SsfDeliveryMethods.PollUri))).Body!);

        await transmitter.PublishAsync(SessionRevoked(),
            SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"), SsfSubjectIdentifiers.Opaque("sid-1")),
            new SsfPublication(Txn: "txn-1"));
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", SsfJson.Parse("{\"credential_type\":\"password\",\"change_type\":\"update\"}"))!,
            SsfSubject.ForEmail("alice@example.com"));

        List<JsonElement> legacy = await PollAsync(endpoints, "legacy", legacyStream.GetProperty("stream_id").GetString()!);
        Assert.Equal(2, legacy.Count);
        foreach (JsonElement set in legacy)
        {
            Assert.False(set.TryGetProperty("sub_id", out _));
            Assert.False(set.TryGetProperty("txn", out _));
            Assert.Equal(Issuer, set.GetProperty("iss").GetString());
            Assert.True(set.TryGetProperty("jti", out _));
        }
        JsonElement revoked = Event(legacy[0], "session-revoked");
        Assert.Equal(1798000000, revoked.GetProperty("event_timestamp").GetInt64());
        // the members of a complex subject, side by side
        Assert.Equal(["session", "user"], revoked.GetProperty("subject").EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal("{\"format\":\"opaque\",\"id\":\"sid-1\"}", revoked.GetProperty("subject").GetProperty("session").GetRawText());
        JsonElement changed = Event(legacy[1], "credential-change");
        Assert.Equal("password", changed.GetProperty("credential_type").GetString());
        // a simple subject is the user
        Assert.Equal(["user"], changed.GetProperty("subject").EnumerateObject().Select(member => member.Name));
        Assert.Equal("{\"format\":\"email\",\"email\":\"alice@example.com\"}", changed.GetProperty("subject").GetProperty("user").GetRawText());

        // the receiver of SSF 1.0 got the same events as SSF 1.0 has them
        List<JsonElement> current = await PollAsync(endpoints, "current", currentStream.GetProperty("stream_id").GetString()!);
        Assert.Equal(2, current.Count);
        Assert.True(current[0].TryGetProperty("sub_id", out _));
        Assert.Equal("txn-1", current[0].GetProperty("txn").GetString());
        Assert.False(Event(current[0], "session-revoked").TryGetProperty("subject", out _));
    }

    [Fact]
    public async Task LegacyReceiverThatAsksToBePushedToIsPushedTo()
    {
        RecordingPusher pusher = new();
        SsfTransmitter pushing = Transmitter([SsfProfile.Ssf10, SsfProfile.SseCaep], pusher);
        SsfTransmitterEndpoints endpoints = Endpoints(pushing);
        string legacyPush = SsfDeliveryMethod.Push.LegacyUri();
        SsfEndpointResponse created = await CallAsync(endpoints, "POST", "/streams", "legacy", Delivery(legacyPush, "https://receiver.example/push"));
        Assert.Equal(201, created.Status);
        JsonElement stream = SsfJson.Parse(created.Body!);
        Assert.Equal(legacyPush, stream.GetProperty("delivery").GetProperty("method").GetString());
        string streamId = stream.GetProperty("stream_id").GetString()!;

        await pushing.PublishAsync(SessionRevoked(), SsfSubject.ForEmail("alice@example.com"));
        await pushing.DeliverDueAsync();
        // pushed, not left for a poll nobody makes
        (Uri endpoint, _, string set) = Assert.Single(pusher.Pushes);
        Assert.Equal(new Uri("https://receiver.example/push"), endpoint);
        Assert.False(Claims(set).TryGetProperty("sub_id", out _));
        Assert.Equal(404, (await CallAsync(endpoints, "POST", "/poll/" + streamId, "legacy", "{}")).Status);
    }

    /// <summary>
    /// The profile of a receiver is kept with its registration, in the words of the Java library,
    /// whose tables these are as well.
    /// </summary>
    [Fact]
    public void ProfileOfAReceiverIsKeptWithItsRegistration()
    {
        SsfReceiverRegistration legacy = new("legacy") { Profile = SsfProfile.SseCaep };
        Assert.Equal("SSE_CAEP", legacy.ToJsonObject()["profile"]!.GetValue<string>());
        Assert.Equal(SsfProfile.SseCaep, SsfReceiverRegistration.Parse(SsfJson.ToElement(legacy.ToJsonObject())).Profile);
        SsfReceiverRegistration current = new("current");
        Assert.Equal("SSF_1_0", current.ToJsonObject()["profile"]!.GetValue<string>());
        // one that was stored before there were profiles, or with one this library does not know
        Assert.Equal(SsfProfile.Ssf10, SsfReceiverRegistration.Parse(SsfJson.Parse("{\"name\":\"old\"}")).Profile);
        Assert.Equal(SsfProfile.Ssf10, SsfReceiverRegistration.Parse(SsfJson.Parse("{\"name\":\"other\",\"profile\":\"SSF_2_0\"}")).Profile);
        Assert.Throws<ArgumentException>(() => new SsfTransmitterSettings(Issuer) { Profiles = [] });
    }
}
