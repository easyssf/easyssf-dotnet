using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What becomes of a stream whose receiver went quiet (<c>inactivity_timeout</c>, SSF 1.0,
/// section 8.1.1).
/// </summary>
public sealed class SsfStreamInactivityTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private readonly List<TransmitterFixture> _fixtures = [];

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (TransmitterFixture fixture in _fixtures)
        {
            await fixture.DisposeAsync();
        }
    }

    private TransmitterFixture Fixture(TimeSpan? timeout, SsfInactivityAction action = SsfInactivityAction.Pause, ISsfStreamStore? streams = null)
    {
        TransmitterFixture fixture = new(_ => new SsfTransmitterSettings(TransmitterFixture.Issuer)
        {
            TimeProvider = _.TimeProvider,
            EventsSupported = ["CaepSessionRevoked"],
            InactivityTimeout = timeout,
            InactivityAction = action,
        }, streams: streams);
        _fixtures.Add(fixture);
        return fixture;
    }

    private static async Task<SsfEventStream> StreamAsync(TransmitterFixture fixture, string streamId)
    {
        return (await fixture.Transmitter.StreamAdministration.FindStreamAsync(streamId))!;
    }

    private static async Task<List<JsonObject>> PolledAsync(TransmitterFixture fixture, string streamId, string token = Token)
    {
        (_, JsonElement? body, _) = await fixture.CallAsync("POST", "/poll/" + streamId, token, "{}");
        return [.. body!.Value.GetProperty("sets").EnumerateObject().Select(set => TransmitterFixture.Claims(set.Value.GetString()!))];
    }

    /// <summary>
    /// Counts how often the receiver of a stream is noted as seen.
    /// </summary>
    private sealed class CountingStreamStore : ISsfStreamStore
    {
        private readonly InMemorySsfStreamStore _store = new();

        public int Touches { get; private set; }

        public ValueTask<SsfEventStream?> FindAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _store.FindAsync(streamId, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfEventStream>> ListAsync(string? receiver = null, CancellationToken cancellationToken = default)
        {
            return _store.ListAsync(receiver, cancellationToken);
        }

        public ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
        {
            return _store.SaveAsync(stream, cancellationToken);
        }

        public ValueTask TouchAsync(string streamId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            Touches++;
            return _store.TouchAsync(streamId, at, cancellationToken);
        }

        public ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _store.DeleteAsync(streamId, cancellationToken);
        }
    }

    // ---- what is refused, and what is left alone

    [Fact]
    public void TimeoutShorterThanASecondIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfTransmitterSettings(TransmitterFixture.Issuer) { InactivityTimeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfTransmitterSettings(TransmitterFixture.Issuer) { InactivityTimeout = TimeSpan.FromMilliseconds(999) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfReceiverRegistration("receiver") { InactivityTimeout = TimeSpan.FromMilliseconds(999) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfReceiverRegistration("receiver") { InactivityTimeout = TimeSpan.FromSeconds(-1) });
        // zero is never, for a receiver
        Assert.Equal(TimeSpan.Zero, new SsfReceiverRegistration("receiver") { InactivityTimeout = TimeSpan.Zero }.InactivityTimeout);
        Assert.Null(new SsfTransmitterSettings(TransmitterFixture.Issuer).InactivityTimeout);
    }

    [Fact]
    public async Task StreamOfATransmitterWithoutATimeoutNeverExpiresAndIsNotWrittenForBeingSeen()
    {
        CountingStreamStore store = new();
        TransmitterFixture fixture = Fixture(null, streams: store);
        string streamId = await fixture.CreateStreamAsync();
        (_, JsonElement? configuration, _) = await fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token);
        Assert.False(configuration!.Value.TryGetProperty("inactivity_timeout", out _));
        fixture.Clock.Advance(TimeSpan.FromDays(400));
        await fixture.PollAsync(streamId);
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        Assert.Equal(SsfStreamState.Enabled, (await StreamAsync(fixture, streamId)).Status);
        Assert.Equal(0, store.Touches);
    }

    [Theory]
    [InlineData("poll")]
    [InlineData("configuration")]
    [InlineData("all")]
    [InlineData("status")]
    [InlineData("verify")]
    public async Task StreamWhoseReceiverWasSeenInTimeIsLeftAsItIs(string activity)
    {
        TransmitterFixture fixture = Fixture(Timeout);
        string streamId = await fixture.CreateStreamAsync();
        fixture.Clock.Advance(Timeout - TimeSpan.FromSeconds(1));
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        int status = activity switch
        {
            "poll" => (await fixture.CallAsync("POST", "/poll/" + streamId, Token, "{}")).Status,
            "configuration" => (await fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token)).Status,
            "all" => (await fixture.CallAsync("GET", "/streams", Token)).Status,
            "status" => (await fixture.CallAsync("GET", "/status?stream_id=" + streamId, Token)).Status,
            _ => (await fixture.CallAsync("POST", "/verify", Token, "{\"stream_id\":\"" + streamId + "\"}")).Status,
        };
        Assert.InRange(status, 200, 204);
        fixture.Clock.Advance(Timeout - TimeSpan.FromSeconds(1));
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        Assert.Equal(SsfStreamState.Enabled, (await StreamAsync(fixture, streamId)).Status);
    }

    [Fact]
    public async Task SomebodyElseAskingForTheStreamIsNoActivityOfItsReceiver()
    {
        TransmitterFixture fixture = Fixture(Timeout);
        string streamId = await fixture.CreateStreamAsync();
        fixture.Clock.Advance(Timeout - TimeSpan.FromSeconds(1));
        // another receiver, nobody, and whoever operates the transmitter
        Assert.Equal(404, (await fixture.CallAsync("POST", "/poll/" + streamId, TransmitterFixture.OtherToken, "{}")).Status);
        Assert.Equal(401, (await fixture.CallAsync("POST", "/poll/" + streamId, null, "{}")).Status);
        await fixture.Transmitter.StreamAdministration.FindStreamAsync(streamId);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([streamId], (await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync()).Select(stream => stream.StreamId));
    }

    [Fact]
    public async Task StreamItsReceiverPausedOrThatIsDisabledIsNotPausedForBeingQuiet()
    {
        TransmitterFixture fixture = Fixture(Timeout);
        string paused = await fixture.CreateStreamAsync();
        string disabled = await fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken);
        Assert.Equal(200, (await fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + paused + "\",\"status\":\"paused\",\"reason\":\"mine\"}")).Status);
        await fixture.Transmitter.StreamAdministration.UpdateStatusAsync(disabled, SsfStreamState.Disabled, "by hand");
        fixture.Clock.Advance(Timeout * 3);
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        Assert.Equal((SsfStreamState.Paused, "mine"), ((await StreamAsync(fixture, paused)).Status, (await StreamAsync(fixture, paused)).Reason));
        Assert.Equal((SsfStreamState.Disabled, "by hand"), ((await StreamAsync(fixture, disabled)).Status, (await StreamAsync(fixture, disabled)).Reason));
    }

    [Fact]
    public async Task ReceiverRegisteredWithZeroNeverExpiresWhateverTheTransmitterSays()
    {
        TransmitterFixture fixture = Fixture(Timeout);
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { InactivityTimeout = TimeSpan.Zero });
        string streamId = await fixture.CreateStreamAsync();
        string other = await fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken);
        (_, JsonElement? configuration, _) = await fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token);
        Assert.False(configuration!.Value.TryGetProperty("inactivity_timeout", out _));
        fixture.Clock.Advance(Timeout * 2);
        Assert.Equal([other], (await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync()).Select(stream => stream.StreamId));
        Assert.Equal(SsfStreamState.Enabled, (await StreamAsync(fixture, streamId)).Status);
    }

    // ---- what becomes of a quiet stream

    [Fact]
    public async Task QuietStreamIsPausedItsReceiverIsToldAndItKeepsWhatIsPublished()
    {
        TransmitterFixture fixture = Fixture(Timeout);
        string streamId = await fixture.CreateStreamAsync();
        (_, JsonElement? configuration, _) = await fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token);
        Assert.Equal(600, configuration!.Value.GetProperty("inactivity_timeout").GetInt64());
        Assert.Equal(Timeout, new SsfStreamConfiguration(configuration.Value).InactivityTimeout);

        fixture.Clock.Advance(Timeout);
        SsfEventStream expired = Assert.Single(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        // as it was before
        Assert.Equal((streamId, SsfStreamState.Enabled), (expired.StreamId, expired.Status));
        SsfEventStream now = await StreamAsync(fixture, streamId);
        Assert.Equal((SsfStreamState.Paused, "No activity of the receiver for 600 seconds"), (now.Status, now.Reason));
        // looked at again, nothing more happens to it
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());

        Assert.Equal(1, await fixture.Transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!,
            SsfSubject.ForIssSub("https://idp.example", "alice")));
        JsonObject updated = Assert.Single(await PolledAsync(fixture, streamId));
        JsonObject payload = updated["events"]![SsfEventTypes.SsfStreamUpdated]!.AsObject();
        Assert.Equal("paused", payload["status"]!.GetValue<string>());
        Assert.Equal("No activity of the receiver for 600 seconds", payload["reason"]!.GetValue<string>());
        // enabled by its receiver, it delivers what was kept
        Assert.Equal(200, (await fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}")).Status);
        Assert.Contains(await PolledAsync(fixture, streamId), set => set["events"]!.AsObject().ContainsKey(SsfEventTypes.CaepSessionRevoked));
    }

    [Fact]
    public async Task QuietStreamIsDisabledWhereTheTransmitterSaysSoAndKeepsNothing()
    {
        TransmitterFixture fixture = Fixture(Timeout, SsfInactivityAction.Disable);
        string streamId = await fixture.CreateStreamAsync();
        // a stream its receiver paused is disabled as well
        Assert.Equal(200, (await fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"paused\"}")).Status);
        Assert.Equal(1, await fixture.Transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!,
            SsfSubject.ForIssSub("https://idp.example", "alice")));
        fixture.Clock.Advance(Timeout);
        Assert.Single(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        Assert.Equal(SsfStreamState.Disabled, (await StreamAsync(fixture, streamId)).Status);
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        JsonObject updated = Assert.Single(await PolledAsync(fixture, streamId));
        Assert.Equal("disabled", updated["events"]![SsfEventTypes.SsfStreamUpdated]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task QuietStreamIsDeletedWhereTheTransmitterSaysSoWithWhatWaitsForIt()
    {
        TransmitterFixture fixture = Fixture(Timeout, SsfInactivityAction.Delete);
        string streamId = await fixture.CreateStreamAsync();
        Assert.Equal(1, await fixture.Transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!,
            SsfSubject.ForIssSub("https://idp.example", "alice")));
        fixture.Clock.Advance(Timeout);
        Assert.Single(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        Assert.Null(await fixture.Transmitter.StreamAdministration.FindStreamAsync(streamId));
        Assert.Empty(await fixture.Transmitter.Outbox.ListAsync());
        Assert.Equal(404, (await fixture.CallAsync("POST", "/poll/" + streamId, Token, "{}")).Status);
        // and its receiver may create another
        await fixture.CreateStreamAsync();
    }

    [Fact]
    public async Task TimeoutOfARegistrationHoldsInPlaceOfTheTransmitters()
    {
        TransmitterFixture fixture = Fixture(null);
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { InactivityTimeout = TimeSpan.FromMinutes(1) });
        string streamId = await fixture.CreateStreamAsync();
        string other = await fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken);
        (_, JsonElement? configuration, _) = await fixture.CallAsync("GET", "/streams?stream_id=" + streamId, Token);
        Assert.Equal(60, configuration!.Value.GetProperty("inactivity_timeout").GetInt64());
        fixture.Clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty(await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync());
        fixture.Clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal([streamId], (await fixture.Transmitter.StreamAdministration.ExpireInactiveStreamsAsync()).Select(stream => stream.StreamId));
        Assert.Equal(SsfStreamState.Enabled, (await StreamAsync(fixture, other)).Status);
    }

    [Fact]
    public async Task ReceiverThatPollsOftenIsWrittenATenthOfTheTimeoutApart()
    {
        CountingStreamStore store = new();
        TransmitterFixture fixture = Fixture(Timeout, streams: store);
        string streamId = await fixture.CreateStreamAsync();
        DateTimeOffset created = (await StreamAsync(fixture, streamId)).LastActivityAt;
        for (int second = 0; second < 119; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await fixture.PollAsync(streamId);
        }
        // a minute is a tenth of ten: once after 60 seconds, not again within the next 59
        Assert.Equal(1, store.Touches);
        SsfEventStream stream = await StreamAsync(fixture, streamId);
        Assert.Equal(TimeSpan.FromSeconds(60), stream.LastActivityAt - created);
        // kept to the second
        Assert.Equal(0, stream.LastActivityAt.Millisecond);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.PollAsync(streamId);
        Assert.Equal(2, store.Touches);
    }

    [Fact]
    public async Task ChangeOfAStreamDoesNotSetBackWhenItsReceiverWasSeen()
    {
        InMemorySsfStreamStore store = new();
        SsfEventStream stream = new("stream-1", "receiver", SsfStreamRequest.Poll([], null), [], SsfStreamState.Enabled, null, 0,
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        Assert.Equal(stream.CreatedAt, stream.LastActivityAt);
        await store.SaveAsync(stream);
        await store.TouchAsync("stream-1", DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_090_500));
        await store.TouchAsync("no-such-stream", DateTimeOffset.FromUnixTimeSeconds(1_800_000_090));
        // by whoever read the stream before its receiver was seen
        await store.SaveAsync(stream with { Status = SsfStreamState.Paused });
        SsfEventStream read = (await store.FindAsync("stream-1"))!;
        Assert.Equal((SsfStreamState.Paused, DateTimeOffset.FromUnixTimeSeconds(1_800_000_090)), (read.Status, read.LastActivityAt));
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task StartedTransmitterLooksForQuietStreamsItself()
    {
        TransmitterFixture fixture = Fixture(TimeSpan.FromSeconds(1));
        string streamId = await fixture.CreateStreamAsync();
        fixture.Transmitter.Start();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        SsfStreamState? status = null;
        await Eventually.UntilAsync(() =>
        {
            ValueTask<SsfEventStream?> found = fixture.Transmitter.StreamAdministration.FindStreamAsync(streamId);
            status = found.IsCompletedSuccessfully ? found.Result?.Status : null;
            return status == SsfStreamState.Paused;
        });
        await fixture.Transmitter.StopAsync();
    }
}
