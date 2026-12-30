using System.Text.Json;

using EasySsf.Core.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The stream management API (SSF 1.0, section 8.1).
/// </summary>
public sealed class SsfStreamManagementTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private readonly TransmitterFixture _fixture = new();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        return _fixture.DisposeAsync().AsTask();
    }

    [Fact]
    public async Task RequestThatCannotBeReadIsRefusedWithTheMemberItFailsOn()
    {
        foreach ((string body, string member) in new[]
        {
            ("{\"delivery\":\"poll\"}", "delivery"),
            ("{\"delivery\":{}}", "delivery.method"),
            ("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\"}}", "delivery.endpoint_url"),
            ("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"/push\"}}", "delivery.endpoint_url"),
            ("{\"events_requested\":\"CaepSessionRevoked\"}", "events_requested"),
            ("{\"description\":1}", "description"),
            ("{\"delivery\":{\"method\":\"urn:example:other\"}}", "delivery.method"),
            ("[]", "request"),
        })
        {
            (int status, JsonElement? error, _) = await _fixture.CallAsync("POST", "/streams", Token, body);
            Assert.Equal(400, status);
            Assert.Contains(member, error!.Value.GetProperty("error_description").GetString());
        }
        Assert.Empty((await _fixture.Transmitter.GetStreamsAsync("receiver")));
    }

    [Fact]
    public async Task PushEndpointWithoutTlsIsRefusedUnlessItIsNamedForDevelopment()
    {
        // RFC 8935, section 5.1; not concluded from the issuer or from a loopback address
        foreach (string endpoint in new[] { "http://receiver.example/push", "http://localhost:8081/push", "http://127.0.0.1/push", "ftp://receiver.example/push" })
        {
            (int status, JsonElement? error, _) = await _fixture.CallAsync("POST", "/streams", Token,
                "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + endpoint + "\"}}");
            Assert.Equal(400, status);
            Assert.Contains("delivery.endpoint_url", error!.Value.GetProperty("error_description").GetString());
        }
        await using TransmitterFixture development = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            InsecurePushEndpointPatterns = ["http://localhost:8081/*"],
        });
        Assert.Equal(201, (await development.CallAsync("POST", "/streams", Token,
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://localhost:8081/push\"}}")).Status);
        Assert.Equal(400, (await development.CallAsync("POST", "/streams", TransmitterFixture.OtherToken,
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://localhost:9999/push\"}}")).Status);
    }

    [Fact]
    public async Task ReceiverHasOneStreamUnlessConfiguredOtherwise()
    {
        await _fixture.CreateStreamAsync();
        Assert.Equal(409, (await _fixture.CallAsync("POST", "/streams", Token, "{}")).Status);
        // another receiver has its own
        await _fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken);

        await using TransmitterFixture two = new(settings => new SsfTransmitterSettings(settings.Issuer) { MaxStreamsPerReceiver = 2 });
        await two.CreateStreamAsync();
        await two.CreateStreamAsync();
        Assert.Equal(409, (await two.CallAsync("POST", "/streams", Token, "{}")).Status);
    }

    [Fact]
    public async Task UpdateThatChangesWhatTheTransmitterSuppliesIsRefused()
    {
        string streamId = await _fixture.CreateStreamAsync();
        string id = "{\"stream_id\":\"" + streamId + "\"";
        foreach (string member in new[] { "\"iss\":\"https://other.example\"", "\"aud\":\"someone\"", "\"events_supported\":[]", "\"events_delivered\":[\"x\"]" })
        {
            foreach (string method in new[] { "PATCH", "PUT" })
            {
                (int status, JsonElement? error, _) = await _fixture.CallAsync(method, "/streams", Token, id + "," + member + "}");
                Assert.Equal(400, status);
                Assert.Contains("supplied by the transmitter", error!.Value.GetProperty("error_description").GetString());
            }
        }
        Assert.Equal(400, (await _fixture.CallAsync("PATCH", "/streams", Token, "{\"description\":\"no stream\"}")).Status);
        Assert.Equal(404, (await _fixture.CallAsync("PATCH", "/streams", Token, "{\"stream_id\":\"nothing\"}")).Status);
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/status", Token, id + ",\"status\":\"suspended\"}")).Status);
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/status", Token, id + "}")).Status);
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/subjects/add", Token, id + ",\"subject\":\"alice\"}")).Status);
        Assert.Equal(400, (await _fixture.CallAsync("DELETE", "/streams", Token)).Status);
    }

    [Fact]
    public async Task StreamIsCreatedReadUpdatedReplacedAndDeleted()
    {
        (int status, JsonElement? created, _) = await _fixture.CallAsync("POST", "/streams", Token,
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\",\"authorization_header\":\"Bearer push-secret\"},"
            + "\"events_requested\":[\"https://schemas.openid.net/secevent/caep/event-type/session-revoked\",\"urn:example:unsupported\"],\"description\":\"first\"}");
        Assert.Equal(201, status);
        SsfStreamConfiguration stream = new(created);
        string streamId = stream.StreamId!;
        Assert.Equal(TransmitterFixture.Issuer, stream.Issuer);
        Assert.Equal(["receiver"], stream.Audience);
        Assert.True(stream.StreamDelivery!.IsPush);
        // the header is a secret of the receiver and not returned
        Assert.DoesNotContain("push-secret", created!.Value.GetRawText());
        Assert.Equal(2, stream.EventsRequested.Count);
        // what was asked for and is supported
        Assert.Equal(["https://schemas.openid.net/secevent/caep/event-type/session-revoked"], stream.EventsDelivered);
        Assert.Equal(TimeSpan.FromSeconds(60), stream.MinVerificationInterval);

        Assert.Equal(streamId, (await _fixture.CallAsync("GET", "/streams", Token)).Body!.Value[0].GetProperty("stream_id").GetString());
        Assert.Equal("first", (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token)).Body!.Value.GetProperty("description").GetString());

        // an update changes what it names
        SsfStreamConfiguration updated = new((await _fixture.CallAsync("PATCH", "/streams", Token,
            "{\"stream_id\":\"" + streamId + "\",\"description\":\"second\",\"iss\":\"" + TransmitterFixture.Issuer + "\"}")).Body);
        Assert.Equal("second", updated.Description);
        Assert.True(updated.StreamDelivery!.IsPush);
        Assert.Single(updated.EventsDelivered);

        // a replace puts the request in place of what was there
        SsfStreamConfiguration replaced = new((await _fixture.CallAsync("PUT", "/streams", Token,
            "{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}")).Body);
        Assert.Null(replaced.Description);
        Assert.True(replaced.StreamDelivery!.IsPoll);
        Assert.Equal(new Uri(TransmitterFixture.Issuer + "/poll/" + streamId), replaced.DeliveryEndpointUrl);
        Assert.Equal(2, replaced.EventsDelivered.Count);

        Assert.Equal("paused", (await _fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"paused\",\"reason\":\"lunch\"}"))
            .Body!.Value.GetProperty("status").GetString());
        JsonElement read = (await _fixture.CallAsync("GET", "/status?stream_id=" + streamId, Token)).Body!.Value;
        Assert.Equal("lunch", read.GetProperty("reason").GetString());

        Assert.Equal(204, (await _fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, Token)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, Token)).Status);
    }

    [Fact]
    public async Task VerificationIsRefusedBeforeTheIntervalIsOver()
    {
        string streamId = await _fixture.CreateStreamAsync();
        string body = "{\"stream_id\":\"" + streamId + "\",\"state\":\"state-1\"}";
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, body)).Status);
        (int status, _, IReadOnlyDictionary<string, string> headers) = await _fixture.CallAsync("POST", "/verify", Token, body);
        Assert.Equal(429, status);
        Assert.Equal("60", headers["Retry-After"]);
        _fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, body)).Status);

        (int polled, JsonElement? response, _) = await _fixture.CallAsync("POST", "/poll/" + streamId, Token, "{}");
        Assert.Equal(200, polled);
        List<JsonProperty> sets = response!.Value.GetProperty("sets").EnumerateObject().ToList();
        Assert.Equal(2, sets.Count);
        System.Text.Json.Nodes.JsonObject claims = TransmitterFixture.Claims(sets[0].Value.GetString()!);
        Assert.Equal("state-1", claims["events"]!["https://schemas.openid.net/secevent/ssf/event-type/verification"]!["state"]!.GetValue<string>());
        // SSF 1.0, section 8.1.4.1: the subject of the event is the stream
        Assert.Equal(streamId, claims["sub_id"]!["id"]!.GetValue<string>());
        Assert.Equal("opaque", claims["sub_id"]!["format"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChangeOfTheStreamsWaitsForTheLockAnotherNodeHoldsAndIsRefusedWhenItIsNotGivenBack()
    {
        // two transmitters of one issuer in one process share the lock of the process
        await using TransmitterFixture other = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            StreamLockTimeout = TimeSpan.FromMilliseconds(200),
        });
        string name = SsfTransmitterLocks.StreamsOf(other.Settings.Issuer);
        Assert.True(await SsfTransmitterLocks.Local.TryAcquireAsync(name, "another-node", TimeSpan.FromSeconds(30)));
        try
        {
            (int status, _, IReadOnlyDictionary<string, string> headers) = await other.CallAsync("POST", "/streams", Token, "{}");
            Assert.Equal(503, status);
            Assert.Equal("1", headers["Retry-After"]);
            Assert.Empty(await other.Transmitter.GetStreamsAsync("receiver"));
            // reading needs no lock
            Assert.Equal(200, (await other.CallAsync("GET", "/streams", Token)).Status);
        }
        finally
        {
            await SsfTransmitterLocks.Local.ReleaseAsync(name, "another-node");
        }
        Assert.Equal(201, (await other.CallAsync("POST", "/streams", Token, "{}")).Status);
        // and gives it back: the next one has it
        Assert.True(await SsfTransmitterLocks.Local.TryAcquireAsync(name, "another-node", TimeSpan.FromSeconds(30)));
        await SsfTransmitterLocks.Local.ReleaseAsync(name, "another-node");
    }
}
