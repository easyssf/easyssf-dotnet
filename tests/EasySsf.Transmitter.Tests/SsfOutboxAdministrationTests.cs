using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The outbox as whoever operates a transmitter sees it.
/// </summary>
public sealed class SsfOutboxAdministrationTests : IAsyncLifetime
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly TransmitterFixture _fixture = new(settings => new SsfTransmitterSettings(settings.Issuer)
    {
        TimeProvider = settings.TimeProvider,
        EventsSupported = settings.EventsSupported,
        // given up after the first attempt that fails
        Outbox = new SsfOutboxSettings { Backoff = [] },
    });

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        return _fixture.DisposeAsync().AsTask();
    }

    private SsfOutboxAdministration Outbox => _fixture.Transmitter.OutboxAdministration;

    private async Task<SsfOutboxEntry> GiveUpOneAsync()
    {
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
        await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await _fixture.Transmitter.DeliverDueAsync();
        return Assert.Single(await Outbox.DeadLettersAsync(10));
    }

    [Fact]
    public async Task EntryThatStillWaitsOrIsNotThereIsNotQueuedAnew()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        SsfOutboxEntry waiting = Assert.Single(await Outbox.EntriesAsync(SsfOutboxStatus.Pending, 10));
        Assert.False(await Outbox.RetryAsync(streamId, waiting.Jti));
        Assert.False(await Outbox.RetryAsync(streamId, "unknown"));
        Assert.False(await Outbox.RetryAsync("another-stream", waiting.Jti));
        Assert.False(await Outbox.DeleteAsync(streamId, "unknown"));
        Assert.Null(await Outbox.EntryAsync(streamId, "unknown"));
        Assert.Equal(waiting, await Outbox.EntryAsync(streamId, waiting.Jti));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Outbox.DeadLettersAsync(0).AsTask());
    }

    [Fact]
    public async Task EntryIsShownWithoutItsSet()
    {
        await _fixture.CreatePushStreamAsync();
        SsfOutboxEntry dead = await GiveUpOneAsync();
        string shown = dead.ToString();
        Assert.DoesNotContain(dead.Set, shown);
        Assert.DoesNotContain(dead.Set.Split('.')[1], shown);
        Assert.Contains("jti " + dead.Jti, shown);
        Assert.Contains("CaepSessionRevoked, push, Dead, 1 attempt(s), The receiver answered with status 503", shown);
    }

    [Fact]
    public async Task SetThatWasGivenUpIsTriedAgainWithAllItsAttemptsAndIsTheSetItWas()
    {
        string streamId = await _fixture.CreatePushStreamAsync();
        SsfOutboxEntry dead = await GiveUpOneAsync();
        Assert.Equal(1, (await Outbox.CountsAsync())[(true, SsfOutboxStatus.Dead)]);

        Assert.True(await Outbox.RetryAsync(streamId, dead.Jti));
        SsfOutboxEntry queued = (await Outbox.EntryAsync(streamId, dead.Jti))!;
        Assert.Equal(SsfOutboxStatus.Pending, queued.Status);
        Assert.Equal(0, queued.Attempts);
        Assert.Null(queued.LastError);
        Assert.Null(queued.SettledAt);
        // not signed again: a receiver that has it knows it by its jti
        Assert.Equal(dead.Set, queued.Set);
        Assert.Empty(await Outbox.DeadLettersAsync(10));

        Assert.Equal(1, await _fixture.Transmitter.DeliverDueAsync());
        Assert.Equal(dead.Set, _fixture.Pusher.Pushes[^1].Set);
        Assert.Equal(SsfOutboxStatus.Delivered, (await Outbox.EntryAsync(streamId, dead.Jti))!.Status);
        // a SET that was delivered goes out once more if whoever operates the transmitter says so
        Assert.True(await Outbox.RetryAsync(streamId, dead.Jti));
        Assert.Equal(1, await _fixture.Transmitter.DeliverDueAsync());
        Assert.Equal(3, _fixture.Pusher.Pushes.Count);
    }

    [Fact]
    public async Task SetThatWasGivenUpIsRemovedForGood()
    {
        string streamId = await _fixture.CreatePushStreamAsync();
        SsfOutboxEntry dead = await GiveUpOneAsync();
        await GiveUpOneAsync2();
        Assert.Equal(2, (await Outbox.DeadLettersAsync(10)).Count);
        // the oldest first, and no more than asked for
        Assert.Equal(dead.Jti, Assert.Single(await Outbox.DeadLettersAsync(1)).Jti);
        Assert.True(await Outbox.DeleteAsync(streamId, dead.Jti));
        Assert.False(await Outbox.DeleteAsync(streamId, dead.Jti));
        Assert.Single(await Outbox.DeadLettersAsync(10));

        async Task GiveUpOneAsync2()
        {
            _fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
            await _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
            await _fixture.Transmitter.DeliverDueAsync();
        }
    }
}
