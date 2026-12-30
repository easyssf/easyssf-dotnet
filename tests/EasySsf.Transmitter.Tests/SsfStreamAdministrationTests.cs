using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The streams as whoever operates a transmitter sees them.
/// </summary>
public sealed class SsfStreamAdministrationTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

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

    private SsfStreamAdministration Streams => _fixture.Transmitter.StreamAdministration;

    private async Task<List<JsonObject>> PolledAsync(string streamId, string token = Token)
    {
        (_, System.Text.Json.JsonElement? body, _) = await _fixture.CallAsync("POST", "/poll/" + streamId, token, "{}");
        return [.. body!.Value.GetProperty("sets").EnumerateObject().Select(set => TransmitterFixture.Claims(set.Value.GetString()!))];
    }

    private static string? EventOf(JsonObject claims)
    {
        return claims["events"]!.AsObject().Single().Key;
    }

    // ---- what is refused

    [Fact]
    public async Task StreamThatIsNotThereIsNeitherChangedNorDeletedNorVerified()
    {
        Assert.Null(await Streams.FindStreamAsync("no-such-stream"));
        Assert.Equal(404, (await Assert.ThrowsAsync<SsfTransmitterException>(() => Streams.UpdateStatusAsync("no-such-stream", SsfStreamState.Paused))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<SsfTransmitterException>(() => Streams.DeleteStreamAsync("no-such-stream"))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<SsfTransmitterException>(() => Streams.SendVerificationAsync("no-such-stream"))).Status);
    }

    [Fact]
    public async Task StreamIsShownWithoutTheHeaderOfItsPushes()
    {
        string streamId = await _fixture.CreatePushStreamAsync(authorization: "Bearer push-secret");
        SsfEventStream stream = (await Streams.FindStreamAsync(streamId))!;
        Assert.Equal("receiver", stream.Receiver);
        Assert.DoesNotContain("push-secret", stream.ToString());
        Assert.Contains("authorizationHeader=(set)", stream.ToString());
    }

    // ---- what whoever operates the transmitter does

    [Fact]
    public async Task StreamsOfEveryReceiverAreSeen()
    {
        string first = await _fixture.CreateStreamAsync();
        string second = await _fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken);
        IReadOnlyList<SsfEventStream> streams = await Streams.GetStreamsAsync();
        Assert.Equal([first, second], streams.Select(stream => stream.StreamId));
        Assert.Equal(["receiver", "other"], streams.Select(stream => stream.Receiver));
    }

    [Fact]
    public async Task StatusChangedByTheTransmitterIsToldToTheReceiverAndAnUnchangedOneIsNot()
    {
        string streamId = await _fixture.CreateStreamAsync();
        SsfStreamStatus paused = await Streams.UpdateStatusAsync(streamId, SsfStreamState.Paused, "maintenance");
        Assert.Equal("paused", paused.Status);
        Assert.Equal("maintenance", paused.Reason);
        // the one event a paused stream still gets (SSF 1.0, section 8.1.5)
        JsonObject updated = Assert.Single(await PolledAsync(streamId));
        Assert.Equal(SsfEventTypes.SsfStreamUpdated, EventOf(updated));
        Assert.Equal("paused", updated["events"]![SsfEventTypes.SsfStreamUpdated]!["status"]!.GetValue<string>());
        Assert.Equal("maintenance", updated["events"]![SsfEventTypes.SsfStreamUpdated]!["reason"]!.GetValue<string>());

        // the status it has already: left as it is, and nothing to tell
        Assert.Equal("paused", (await Streams.UpdateStatusAsync(streamId, SsfStreamState.Paused, "again")).Status);
        Assert.Equal("maintenance", (await Streams.FindStreamAsync(streamId))!.Reason);
        Assert.Single(await _fixture.Transmitter.Outbox.ListAsync());

        // the receiver may enable what the transmitter paused (section 8.1.2.2)
        Assert.Equal(200, (await _fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}")).Status);
        Assert.Equal(SsfStreamState.Enabled, (await Streams.FindStreamAsync(streamId))!.Status);
    }

    [Fact]
    public async Task StreamIsDeletedWithWhatWaitsForItAndItsReceiverFindsItGone()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await Streams.DeleteStreamAsync(streamId);
        Assert.Empty(await Streams.GetStreamsAsync());
        Assert.Empty(await _fixture.Transmitter.Outbox.ListAsync());
        Assert.Equal(404, (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token)).Status);
        // and may create another
        await _fixture.CreateStreamAsync();
    }

    [Fact]
    public async Task VerificationNobodyAskedForHasNoStateAndIsNotHeldAgainstTheReceiver()
    {
        string streamId = await _fixture.CreateStreamAsync();
        Assert.True(await Streams.SendVerificationAsync(streamId));
        Assert.True(await Streams.SendVerificationAsync(streamId));
        List<JsonObject> sets = await PolledAsync(streamId);
        Assert.Equal(2, sets.Count);
        Assert.All(sets, set =>
        {
            Assert.Equal(SsfEventTypes.SsfStreamVerification, EventOf(set));
            Assert.Empty(set["events"]![SsfEventTypes.SsfStreamVerification]!.AsObject());
        });
        // the receiver may still ask for its own, at once
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, "{\"stream_id\":\"" + streamId + "\",\"state\":\"mine\"}")).Status);

        // a disabled stream gets none
        await Streams.UpdateStatusAsync(streamId, SsfStreamState.Disabled);
        Assert.False(await Streams.SendVerificationAsync(streamId));
    }
}
