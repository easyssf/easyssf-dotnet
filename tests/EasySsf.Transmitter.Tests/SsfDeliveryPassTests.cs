using System.Collections.Concurrent;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// One look through the outbox: in which order SETs go out, to how many receivers at once, for
/// how long, and what becomes of a SET nobody takes.
/// </summary>
public sealed class SsfDeliveryPassTests
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private static async Task<SsfTransmitter> StartAsync(SsfSetSigner signer, ISsfSetPusher pusher, TestClock clock, SsfOutboxSettings outbox,
            params string[] receivers)
    {
        SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"], TimeProvider = clock, Outbox = outbox },
            signer, new SsfTransmitterParts { Pusher = pusher });
        foreach (string receiver in receivers)
        {
            await transmitter.CreateStreamAsync(receiver,
                SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://" + receiver + ".example/push\"}}"));
        }
        return transmitter;
    }

    private static async Task PublishAsync(SsfTransmitter transmitter, TestClock clock, int count)
    {
        for (int i = 0; i < count; i++)
        {
            // queued one after another, a moment apart
            clock.Advance(TimeSpan.FromMilliseconds(10));
            await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        }
    }

    private static string Jti(string set)
    {
        return TransmitterFixture.Claims(set)["jti"]!.GetValue<string>();
    }

    // ---- what is held back

    [Fact]
    public async Task ReceiverThatIsDownIsTriedOnceInALookAndNothingGoesOutBeforeWhatWasQueuedFirst()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        Scripted pusher = new();
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock,
            new SsfOutboxSettings { Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)] }, "receiver");
        await PublishAsync(transmitter, clock, 3);
        string[] queued = [.. (await transmitter.Outbox.ListAsync()).Select(entry => entry.Jti)];

        pusher.Fail = true;
        Assert.Equal(0, await transmitter.DeliverDueAsync());
        // once, not once for every SET
        Assert.Equal([queued[0]], pusher.Pushed.Select(push => Jti(push.Set)));
        IReadOnlyList<SsfOutboxEntry> entries = await transmitter.Outbox.ListAsync();
        Assert.Equal([1, 0, 0], entries.Select(entry => entry.Attempts));
        Assert.All(entries, entry => Assert.Equal(SsfOutboxStatus.Pending, entry.Status));

        // the second and the third are due, the first is not yet: they go out, as an older SET that waits for its next attempt holds up nobody
        pusher.Fail = false;
        Assert.Equal(2, await transmitter.DeliverDueAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.Equal([queued[0], queued[1], queued[2], queued[0]], pusher.Pushed.Select(push => Jti(push.Set)));
    }

    [Fact]
    public async Task LookThatUsedUpItsBudgetLeavesTheRestToTheNext()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        // every push takes two seconds
        Scripted pusher = new() { OnPush = () => clock.Advance(TimeSpan.FromSeconds(2)) };
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings { TickBudget = TimeSpan.FromSeconds(3) }, "receiver");
        await PublishAsync(transmitter, clock, 5);
        // two pushes fit: the third would start after the budget is used up
        Assert.Equal(2, await transmitter.DeliverDueAsync());
        Assert.Equal(3, (await transmitter.Outbox.ListAsync()).Count(entry => entry.Status == SsfOutboxStatus.Pending && entry.Attempts == 0));
        Assert.Equal(2, await transmitter.DeliverDueAsync());
        Assert.Equal(1, await transmitter.DeliverDueAsync());

        // the first SET is pushed whatever the budget, so that every look gets somewhere
        await using SsfTransmitter hurried = await StartAsync(signer, pusher, clock, new SsfOutboxSettings { TickBudget = TimeSpan.Zero }, "receiver");
        await PublishAsync(hurried, clock, 2);
        Assert.Equal(1, await hurried.DeliverDueAsync());
        Assert.Equal(1, await hurried.DeliverDueAsync());
    }

    /// <summary>
    /// The default backoff has eight delays, of which the last, a day, is waited as well: nine
    /// attempts within about 31 hours, and not eight within seven.
    /// </summary>
    [Fact]
    public async Task ReceiverThatIsGoneIsGivenUpAfterEveryDelayOfTheBackoffWasWaited()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        Scripted pusher = new() { Fail = true };
        SsfOutboxSettings outbox = new();
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, outbox, "receiver");
        Assert.Equal(8, outbox.Backoff.Count);
        Assert.Equal(TimeSpan.FromHours(24), outbox.Backoff[^1]);
        await PublishAsync(transmitter, clock, 1);
        DateTimeOffset queuedAt = clock.GetUtcNow();
        await transmitter.DeliverDueAsync();
        foreach (TimeSpan delay in outbox.Backoff)
        {
            Assert.Equal(SsfOutboxStatus.Pending, Assert.Single(await transmitter.Outbox.ListAsync()).Status);
            clock.Advance(delay);
            await transmitter.DeliverDueAsync();
        }
        SsfOutboxEntry dead = Assert.Single(await transmitter.Outbox.ListAsync());
        Assert.Equal(SsfOutboxStatus.Dead, dead.Status);
        Assert.Equal(9, dead.Attempts);
        Assert.Equal(9, pusher.Pushed.Count);
        Assert.InRange(clock.GetUtcNow() - queuedAt, TimeSpan.FromHours(31), TimeSpan.FromHours(32));
    }

    /// <summary>
    /// A publisher that read its stream before the stream was paused, or before it was polled,
    /// queues for the stream as it was. What it queued is put right when it turns up, and is no
    /// work for the looks that follow.
    /// </summary>
    [Fact]
    public async Task SetQueuedForAStreamAsItWasIsPutRightWhenItTurnsUp()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        Scripted pusher = new();
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings(), "paused", "polled");
        IReadOnlyList<EasySsf.Transmitter.Stream.SsfEventStream> streams = await transmitter.StreamAdministration.GetStreamsAsync();
        string paused = streams[0].StreamId;
        string polled = streams[1].StreamId;
        await transmitter.StreamAdministration.UpdateStatusAsync(paused, EasySsf.Core.Stream.SsfStreamState.Paused);
        await transmitter.UpdateStreamAsync("polled", SsfJson.Parse("{\"stream_id\":\"" + polled + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"), false);
        await transmitter.DeliverDueAsync();
        int pushedBefore = pusher.Pushed.Count;
        DateTimeOffset now = clock.GetUtcNow();
        // as a publisher that read the streams before would have queued: pending, to push
        foreach (string streamId in new[] { paused, polled })
        {
            await transmitter.Outbox.AddAsync(new SsfOutboxEntry(streamId, "late", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
                SsfOutboxStatus.Pending, 0, now, null, now, null, true));
        }
        Assert.Equal(0, await transmitter.DeliverDueAsync());
        Assert.Equal(pushedBefore, pusher.Pushed.Count);
        SsfOutboxEntry held = (await transmitter.Outbox.FindAsync(paused, "late"))!;
        Assert.Equal(SsfOutboxStatus.Held, held.Status);
        SsfOutboxEntry fetched = (await transmitter.Outbox.FindAsync(polled, "late"))!;
        Assert.Equal(SsfOutboxStatus.Pending, fetched.Status);
        Assert.False(fetched.Pushed);
        // nothing of it is due any more
        Assert.Empty(await transmitter.Outbox.DueAsync(clock.GetUtcNow(), 10));
        // and the stream that is enabled again gets what was held for it
        await transmitter.StreamAdministration.UpdateStatusAsync(paused, EasySsf.Core.Stream.SsfStreamState.Enabled);
        await transmitter.DeliverDueAsync();
        Assert.Contains(pusher.Pushed, push => push.Set == "a.b.c");
    }

    /// <summary>
    /// A pusher that does something while a push is under way, and answers as a test says.
    /// </summary>
    private sealed class WhilePushing : ISsfSetPusher
    {
        public Func<Task>? Then { get; set; }

        public SsfPushResult Answer { get; set; } = new(SsfPushOutcome.Failed, "The receiver answered with status 503", TimeSpan.FromDays(30));

        public int Pushes { get; private set; }

        public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Pushes++;
            if (Then is { } then)
            {
                Then = null;
                await then();
            }
            return Answer;
        }
    }

    /// <summary>
    /// A push fails, and its stream became a polled one while it was under way. The rules of a
    /// push are not for that SET: with a single attempt allowed, and a receiver that asks for more
    /// patience than a SET may wait, it would be given up and never be there to be fetched. It is
    /// handed over, and no attempt is counted. A SET the receiver refused is given up all the
    /// same: the receiver has seen it.
    /// </summary>
    [Fact]
    public async Task PushThatFailsForAStreamThatBecamePolledMeanwhileHandsTheSetOverAndCostsNoAttempt()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        foreach (bool refused in new[] { true, false })
        {
            WhilePushing pusher = new();
            await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings { Backoff = [] }, "receiver");
            string streamId = (await transmitter.StreamAdministration.GetStreamsAsync())[0].StreamId;
            await transmitter.DeliverDueAsync();
            await PublishAsync(transmitter, clock, 1);
            pusher.Then = () => transmitter.UpdateStreamAsync("receiver",
                SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"), false);
            if (refused)
            {
                pusher.Answer = new SsfPushResult(SsfPushOutcome.Rejected, "The receiver refused the SET with invalid_key", null);
            }

            Assert.Equal(0, await transmitter.DeliverDueAsync());
            Assert.Null(pusher.Then);
            SsfOutboxEntry set = Assert.Single(await transmitter.Outbox.ListAsync(), entry => entry.EventType == SsfEventTypes.CaepSessionRevoked);
            if (refused)
            {
                Assert.Equal((SsfOutboxStatus.Dead, 1, SsfOutboxDeadLetterCause.Handler), (set.Status, set.Attempts, set.DeadLetterCause!.Value));
                continue;
            }
            Assert.Equal((SsfOutboxStatus.Pending, 0, false), (set.Status, set.Attempts, set.Pushed));
            System.Text.Json.Nodes.JsonObject polled = await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
            Assert.Contains(set.Jti, polled["sets"]!.AsObject().Select(handedOut => handedOut.Key));
            // and nothing pushes it any more
            int pushes = pusher.Pushes;
            await transmitter.DeliverDueAsync();
            Assert.Equal(pushes, pusher.Pushes);
        }
    }

    /// <summary>
    /// A push fails while its stream is paused. The push was made while the stream was enabled, so
    /// it counts as any other attempt: the SET is held with the next look and tried again when the
    /// stream is enabled, or given up if that was its last attempt, as it would have been without
    /// the pause.
    /// </summary>
    [Fact]
    public async Task PushThatFailsWhileItsStreamIsPausedCountsAsAnAttempt()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        foreach (bool lastAttempt in new[] { true, false })
        {
            WhilePushing pusher = new() { Answer = new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null) };
            await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock,
                new SsfOutboxSettings { Backoff = lastAttempt ? [] : [TimeSpan.FromSeconds(1)] }, "receiver");
            string streamId = (await transmitter.StreamAdministration.GetStreamsAsync())[0].StreamId;
            await transmitter.DeliverDueAsync();
            await PublishAsync(transmitter, clock, 1);
            pusher.Then = () => transmitter.StreamAdministration.UpdateStatusAsync(streamId, EasySsf.Core.Stream.SsfStreamState.Paused);

            await transmitter.DeliverDueAsync();
            Assert.Null(pusher.Then);
            SsfOutboxEntry set = Assert.Single(await transmitter.Outbox.ListAsync(), entry => entry.EventType == SsfEventTypes.CaepSessionRevoked);
            if (lastAttempt)
            {
                Assert.Equal((SsfOutboxStatus.Dead, 1, SsfOutboxDeadLetterCause.AttemptsExhausted), (set.Status, set.Attempts, set.DeadLetterCause!.Value));
                continue;
            }
            Assert.Equal((SsfOutboxStatus.Pending, 1), (set.Status, set.Attempts));
            // the look that finds it for a paused stream holds it, and pushes nothing
            clock.Advance(TimeSpan.FromSeconds(2));
            await transmitter.DeliverDueAsync();
            SsfOutboxEntry held = (await transmitter.Outbox.FindAsync(streamId, set.Jti))!;
            Assert.Equal((SsfOutboxStatus.Held, 1), (held.Status, held.Attempts));
            // and it goes out when the stream is enabled
            pusher.Answer = new SsfPushResult(SsfPushOutcome.Delivered, null, null);
            await transmitter.StreamAdministration.UpdateStatusAsync(streamId, EasySsf.Core.Stream.SsfStreamState.Enabled);
            await transmitter.DeliverDueAsync();
            SsfOutboxEntry delivered = (await transmitter.Outbox.FindAsync(streamId, set.Jti))!;
            Assert.Equal((SsfOutboxStatus.Delivered, 2), (delivered.Status, delivered.Attempts));
        }
    }

    /// <summary>
    /// A push is under way, its stream becomes a polled one and its receiver polls before the
    /// push is answered. The poll does not hand out the SET that is being pushed: the receiver
    /// takes the push, and would have the SET a second time.
    /// </summary>
    [Fact]
    public async Task PollDoesNotHandOutASetWhosePushIsUnderWay()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        WhilePushing pusher = new() { Answer = new SsfPushResult(SsfPushOutcome.Delivered, null, null) };
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings(), "receiver");
        string streamId = (await transmitter.StreamAdministration.GetStreamsAsync())[0].StreamId;
        await transmitter.DeliverDueAsync();
        await PublishAsync(transmitter, clock, 1);
        string jti = Assert.Single(await transmitter.Outbox.ListAsync(), entry => entry.EventType == SsfEventTypes.CaepSessionRevoked).Jti;
        List<string> polledMeanwhile = [];
        pusher.Then = async () =>
        {
            await transmitter.UpdateStreamAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"), false);
            System.Text.Json.Nodes.JsonObject polled = await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
            polledMeanwhile.AddRange(polled["sets"]!.AsObject().Select(set => set.Key));
        };

        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.Null(pusher.Then);
        Assert.DoesNotContain(jti, polledMeanwhile);
        Assert.Equal(SsfOutboxStatus.Delivered, (await transmitter.Outbox.FindAsync(streamId, jti))!.Status);
        // and not afterwards either
        System.Text.Json.Nodes.JsonObject later = await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
        Assert.DoesNotContain(jti, later["sets"]!.AsObject().Select(set => set.Key));
    }

    // ---- several receivers

    [Fact]
    public async Task SetsOfAStreamGoOutInTheOrderTheyWereQueuedWhileSeveralStreamsArePushedToAtOnce()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        Scripted pusher = new();
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings { DeliveryConcurrency = 4 },
            "one", "two", "three", "four", "five");
        await PublishAsync(transmitter, clock, 6);
        Dictionary<string, string[]> queued = (await transmitter.Outbox.ListAsync()).GroupBy(entry => entry.StreamId)
            .ToDictionary(stream => stream.Key, stream => stream.Select(entry => entry.Jti).ToArray());
        Assert.Equal(30, await transmitter.DeliverDueAsync());
        Assert.Equal(5, queued.Count);
        Dictionary<string, string[]> pushed = pusher.Pushed.GroupBy(push => push.Endpoint)
            .ToDictionary(endpoint => endpoint.Key, endpoint => endpoint.Select(push => Jti(push.Set)).ToArray());
        Assert.Equal(5, pushed.Count);
        // to each receiver in the order of its stream
        Assert.All(pushed.Values, jtis => Assert.Contains(queued.Values, ofStream => ofStream.SequenceEqual(jtis)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfOutboxSettings { DeliveryConcurrency = 0 });
    }

    [Fact]
    public async Task ReceiverThatIsSlowDoesNotHoldUpTheOthers()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        Scripted pusher = new() { Slow = "https://slow.example/push" };
        await using SsfTransmitter transmitter = await StartAsync(signer, pusher, clock, new SsfOutboxSettings { DeliveryConcurrency = 2 }, "slow", "quick");
        await PublishAsync(transmitter, clock, 2);
        Task<int> look = transmitter.DeliverDueAsync();
        // both SETs of the quick receiver are there while the slow one has not answered its first
        await Eventually.UntilAsync(() => pusher.Pushed.Count(push => push.Endpoint == "https://quick.example/push") == 2);
        Assert.False(look.IsCompleted);
        Assert.Equal(1, pusher.Started.Count(endpoint => endpoint == "https://slow.example/push"));
        pusher.Release.Release(2);
        Assert.Equal(4, await look);
    }

    // ---- what nobody takes

    [Fact]
    public async Task SetThatWaitedTooLongForItsReceiverIsGivenUp()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        await using SsfTransmitter transmitter = new(
            new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"], TimeProvider = clock },
            signer);
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!;
        await PublishAsync(transmitter, clock, 1);
        clock.Advance(TimeSpan.FromDays(2));
        await PublishAsync(transmitter, clock, 1);
        await transmitter.DeliverDueAsync();
        Assert.All(await transmitter.Outbox.ListAsync(), entry => Assert.Equal(SsfOutboxStatus.Pending, entry.Status));

        // three days by default: the first is past them, the second is not
        clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
        await transmitter.DeliverDueAsync();
        IReadOnlyList<SsfOutboxEntry> entries = await transmitter.Outbox.ListAsync();
        Assert.Equal([SsfOutboxStatus.Dead, SsfOutboxStatus.Pending], entries.Select(entry => entry.Status));
        Assert.Contains("Waited longer than", entries[0].LastError);
        Assert.NotNull(entries[0].SettledAt);
        // the receiver that comes back gets what is left
        Assert.Single((await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{}")))["sets"]!.AsObject());
        Assert.Single(await transmitter.OutboxAdministration.DeadLettersAsync(10));
    }

    [Fact]
    public async Task SetWaitsForAsLongAsItTakesWhereNoAgeIsSet()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        TestClock clock = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://tx.example")
        {
            EventsSupported = ["CaepSessionRevoked"],
            TimeProvider = clock,
            Outbox = new SsfOutboxSettings { PendingMaxAge = null },
        }, signer);
        await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"));
        await PublishAsync(transmitter, clock, 1);
        clock.Advance(TimeSpan.FromDays(400));
        await transmitter.DeliverDueAsync();
        Assert.Equal(SsfOutboxStatus.Pending, Assert.Single(await transmitter.Outbox.ListAsync()).Status);
    }

    /// <summary>
    /// A pusher that does as a test says, and may be called from several threads.
    /// </summary>
    private sealed class Scripted : ISsfSetPusher
    {
        public ConcurrentQueue<(string Endpoint, string Set)> Pushed { get; } = new();

        public ConcurrentQueue<string> Started { get; } = new();

        public SemaphoreSlim Release { get; } = new(0);

        public volatile bool Fail;

        public string? Slow { get; init; }

        public Action? OnPush { get; init; }

        public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Started.Enqueue(endpoint.ToString());
            if (endpoint.ToString() == Slow)
            {
                await Release.WaitAsync(cancellationToken);
            }
            OnPush?.Invoke();
            Pushed.Enqueue((endpoint.ToString(), set));
            return Fail ? new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null) : new SsfPushResult(SsfPushOutcome.Delivered, null, null);
        }
    }
}
