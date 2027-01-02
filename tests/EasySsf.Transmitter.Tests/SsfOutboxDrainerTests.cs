using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The drainer of a kind of the application: what it makes of the results of a handler, and that
/// the entries of an application and the SETs of the transmitter are each their own.
/// </summary>
public sealed class SsfOutboxDrainerTests
{
    private const string Webhooks = "orders-webhook";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly TestClock _clock = new();

    private readonly InMemorySsfOutboxStore _outbox = new();

    private readonly Scripted _handler = new(Webhooks);

    private readonly Noted _listener = new();

    private SsfOutboxDrainer Drainer(SsfOutboxSettings? settings = null, ISsfOutboxDeliveryHandler? handler = null)
    {
        return new SsfOutboxDrainer(_outbox, Webhooks, handler ?? _handler, settings ?? new SsfOutboxSettings(), _clock, _listener);
    }

    private async Task QueueAsync(string owner, string id, string kind = Webhooks)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(await _outbox.AddAsync(SsfOutboxEntry.Of(kind, owner, id, "order.created", "payload of " + id, _clock.GetUtcNow())));
    }

    private async Task<SsfOutboxEntry> EntryAsync(string owner, string id)
    {
        return (await _outbox.FindAsync(owner, id))!;
    }

    /// <summary>
    /// A handler that answers as a test says, by the correlation identifier of the entry.
    /// </summary>
    private sealed class Scripted(string kind) : ISsfOutboxDeliveryHandler
    {
        public string Kind => kind;

        public Dictionary<string, Queue<Func<SsfOutboxResult>>> Answers { get; } = [];

        public List<string> Asked { get; } = [];

        public void Answer(string id, params Func<SsfOutboxResult>[] answers)
        {
            Answers[id] = new Queue<Func<SsfOutboxResult>>(answers);
        }

        public ValueTask<SsfOutboxResult> DeliverAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            lock (Asked)
            {
                Asked.Add(entry.Owner + "/" + entry.CorrelationId);
            }
            return ValueTask.FromResult(Answers.TryGetValue(entry.CorrelationId, out Queue<Func<SsfOutboxResult>>? answers) && answers.TryDequeue(out Func<SsfOutboxResult>? answer)
                ? answer() : SsfOutboxResult.Delivered);
        }
    }

    private sealed class Noted : ISsfOutboxListener
    {
        public List<string> Told { get; } = [];

        public List<SsfOutboxTickSummary> Ticks { get; } = [];

        public void OnTickEnd(SsfOutboxTickSummary summary) => Ticks.Add(summary);

        public void OnDelivered(SsfOutboxEntry entry) => Told.Add("delivered " + entry.CorrelationId);

        public void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason) => Told.Add("retry " + entry.CorrelationId + ": " + reason);

        public void OnDeferred(SsfOutboxEntry entry, DateTimeOffset notBefore, string? reason) => Told.Add("deferred " + entry.CorrelationId + ": " + reason);

        public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) => Told.Add("dead " + entry.CorrelationId + " " + cause + ": " + reason);
    }

    // ---- what is refused, and what goes wrong

    [Fact]
    public void DrainerTakesTheHandlerOfItsKindAndATransmitterNoneForItsSets()
    {
        Assert.Throws<ArgumentException>(() => new SsfOutboxDrainer(_outbox, "mail", _handler, new SsfOutboxSettings()));
        Assert.Throws<ArgumentException>(() => new SsfOutboxDrainer(_outbox, " ", null, new SsfOutboxSettings()));
        using SsfSetSigner signer = SsfSetSigner.Generate();
        SsfTransmitterSettings settings = new("https://tx.example");
        // the SETs are the transmitter's to deliver
        foreach (string kind in new[] { SsfOutboxKinds.Push, SsfOutboxKinds.Poll })
        {
            ArgumentException refused = Assert.Throws<ArgumentException>(() => new SsfTransmitter(settings, signer,
                new SsfTransmitterParts { OutboxHandlers = [new SsfOutboxHandlerRegistration(new Scripted(kind))] }));
            Assert.Contains(kind, refused.Message);
        }
        // and a kind has one handler
        Assert.Throws<ArgumentException>(() => new SsfTransmitter(settings, signer,
            new SsfTransmitterParts { OutboxHandlers = [new SsfOutboxHandlerRegistration(_handler), new SsfOutboxHandlerRegistration(new Scripted(Webhooks))] }));
    }

    /// <summary>
    /// What a handler throws is an attempt that failed: the entry is tried again and given up
    /// after the last attempt, and what is kept with it names the type of what was thrown and
    /// none of its text.
    /// </summary>
    [Fact]
    public async Task HandlerThatThrowsIsAnAttemptThatFailedAndQuotedByItsTypeOnly()
    {
        SsfOutboxDrainer drainer = Drainer(new SsfOutboxSettings { Backoff = [TimeSpan.FromSeconds(1)] });
        _handler.Answer("order-1",
            () => throw new InvalidOperationException("https://user:s3cr3t@shop.example/hook refused"),
            () => throw new InvalidOperationException("again s3cr3t"));
        await QueueAsync("shop-a", "order-1");

        SsfOutboxTickSummary first = await drainer.TickAsync();
        Assert.Equal((Webhooks, 1, 0, 1, 0), (first.Kind, first.Claimed, first.Delivered, first.Retried, first.DeadLettered));
        SsfOutboxEntry failed = await EntryAsync("shop-a", "order-1");
        Assert.Equal((SsfOutboxStatus.Pending, 1, "System.InvalidOperationException"), (failed.Status, failed.Attempts, failed.LastError));
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromSeconds(1), failed.NextAttemptAt);

        // not before its time
        Assert.Equal(0, (await drainer.TickAsync()).Claimed);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await drainer.TickAsync()).DeadLettered);
        SsfOutboxEntry dead = await EntryAsync("shop-a", "order-1");
        Assert.Equal((SsfOutboxStatus.Dead, 2, SsfOutboxDeadLetterCause.AttemptsExhausted), (dead.Status, dead.Attempts, dead.DeadLetterCause!.Value));
        Assert.Equal(["retry order-1: System.InvalidOperationException", "dead order-1 AttemptsExhausted: System.InvalidOperationException"], _listener.Told);
        Assert.DoesNotContain(_listener.Told, line => line.Contains("s3cr3t", StringComparison.Ordinal));
    }

    /// <summary>
    /// A destination that is down is tried once in a look, and nothing of it goes out before what
    /// was queued first; the other owners go on.
    /// </summary>
    [Fact]
    public async Task OwnerWhoseEntryFailedGetsNothingMoreInThatLookAndTheOthersGoOn()
    {
        SsfOutboxDrainer drainer = Drainer();
        _handler.Answer("a-1", () => SsfOutboxResult.Retry("503"));
        await QueueAsync("shop-a", "a-1");
        await QueueAsync("shop-a", "a-2");
        await QueueAsync("shop-b", "b-1");
        await QueueAsync("shop-b", "b-2");

        SsfOutboxTickSummary summary = await drainer.TickAsync();
        Assert.Equal(["shop-a/a-1", "shop-b/b-1", "shop-b/b-2"], _handler.Asked);
        Assert.Equal((3, 2, 1), (summary.Claimed, summary.Delivered, summary.Retried));
        Assert.Equal(SsfOutboxStatus.Pending, (await EntryAsync("shop-a", "a-2")).Status);

        // once a-1 is through, a-2 follows it
        _clock.Advance(TimeSpan.FromSeconds(2));
        await drainer.TickAsync();
        Assert.Equal(["shop-a/a-1", "shop-a/a-2"], _handler.Asked.Skip(3));
    }

    [Fact]
    public async Task EntryThatIsPutOffCostsNoAttemptAndOneThatIsRefusedOrOrphanedIsGivenUpAtOnce()
    {
        SsfOutboxDrainer drainer = Drainer();
        _handler.Answer("put-off", () => SsfOutboxResult.Defer(TimeSpan.FromMinutes(5), "the shop is closed"), () => SsfOutboxResult.Defer());
        _handler.Answer("refused", () => SsfOutboxResult.DeadLetter("410"));
        _handler.Answer("orphaned", () => SsfOutboxResult.Orphaned("the shop is gone"));
        _handler.Answer("nothing", () => null!);
        await QueueAsync("shop-a", "put-off");
        await QueueAsync("shop-b", "refused");
        await QueueAsync("shop-c", "orphaned");
        await QueueAsync("shop-d", "nothing");

        SsfOutboxTickSummary summary = await drainer.TickAsync();
        Assert.Equal((4, 0, 1, 1, 2, 0), (summary.Claimed, summary.Delivered, summary.Retried, summary.Deferred, summary.DeadLettered, summary.Released));
        SsfOutboxEntry putOff = await EntryAsync("shop-a", "put-off");
        Assert.Equal((SsfOutboxStatus.Pending, 0, "the shop is closed"), (putOff.Status, putOff.Attempts, putOff.LastError));
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(5), putOff.NextAttemptAt);
        SsfOutboxEntry refused = await EntryAsync("shop-b", "refused");
        Assert.Equal((SsfOutboxStatus.Dead, 1, SsfOutboxDeadLetterCause.Handler, "410"), (refused.Status, refused.Attempts, refused.DeadLetterCause!.Value, refused.LastError));
        SsfOutboxEntry orphaned = await EntryAsync("shop-c", "orphaned");
        Assert.Equal((SsfOutboxStatus.Dead, 0, SsfOutboxDeadLetterCause.Orphaned), (orphaned.Status, orphaned.Attempts, orphaned.DeadLetterCause!.Value));
        // a handler that answers nothing has not delivered
        Assert.Equal((SsfOutboxStatus.Pending, 1), ((await EntryAsync("shop-d", "nothing")).Status, (await EntryAsync("shop-d", "nothing")).Attempts));
        Assert.Contains("deferred put-off: the shop is closed", _listener.Told);

        // put off without a delay: due as it was, and what was kept with it stays
        _clock.Advance(TimeSpan.FromMinutes(6));
        DateTimeOffset dueAt = putOff.NextAttemptAt;
        await drainer.TickAsync();
        putOff = await EntryAsync("shop-a", "put-off");
        Assert.Equal((0, "the shop is closed", dueAt), (putOff.Attempts, putOff.LastError, putOff.NextAttemptAt));
    }

    /// <summary>
    /// A handler that dealt with an entry itself has the last word: the drainer records nothing.
    /// </summary>
    [Fact]
    public async Task EntryAHandlerDealtWithItselfIsLeftAsTheHandlerLeftIt()
    {
        SsfOutboxDrainer drainer = Drainer();
        _handler.Answer("gone", () =>
        {
            _outbox.RemoveAsync("shop-a", "gone").AsTask().GetAwaiter().GetResult();
            return SsfOutboxResult.Released;
        });
        await QueueAsync("shop-a", "gone");
        await QueueAsync("shop-a", "next");

        SsfOutboxTickSummary summary = await drainer.TickAsync();
        Assert.Null(await _outbox.FindAsync("shop-a", "gone"));
        // and the next entry of its owner goes out in the same look
        Assert.Equal((2, 1, 1), (summary.Claimed, summary.Delivered, summary.Released));
        Assert.Equal(["delivered next"], _listener.Told);
    }

    /// <summary>
    /// A look with many entries takes longer than an entry may be held: each delivery takes a few
    /// seconds, and the last of a hundred is more than five minutes after the first. What was
    /// delivered is recorded all the same, as nobody else took it, and is not delivered again.
    /// </summary>
    [Fact]
    public async Task DeliveriesOfALookThatOutlastsTheLeaseAreRecordedAndNotRepeated()
    {
        InMemorySsfOutboxStore outbox = new(_clock);
        Slow handler = new(_clock, TimeSpan.FromSeconds(4));
        SsfOutboxDrainer drainer = new(outbox, Webhooks, handler, new SsfOutboxSettings(), _clock);
        for (int i = 0; i < 100; i++)
        {
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of(Webhooks, "shop-" + i, "order-" + i, "order.created", "ok", _clock.GetUtcNow())));
        }

        await drainer.TickAsync();
        await drainer.TickAsync();

        Assert.Equal(100, handler.Sent.Count);
        Assert.Equal(100, handler.Sent.Distinct().Count());
        Assert.All(await outbox.ListAsync(), entry => Assert.Equal(SsfOutboxStatus.Delivered, entry.Status));
    }

    /// <summary>
    /// A look holds no entry it cannot start to deliver: with one delivery at a time it is handed
    /// one entry at a time, so that nothing waits in a look while its claim runs out and another
    /// node takes it.
    /// </summary>
    [Fact]
    public async Task LookIsHandedNoMoreEntriesThanItCanStartToDeliver()
    {
        Asked store = new();
        foreach (int deliveries in new[] { 1, 3 })
        {
            store.Limits.Clear();
            for (int i = 0; i < 7; i++)
            {
                await store.AddAsync(SsfOutboxEntry.Of(Webhooks, "shop-" + deliveries + "-" + i, "order-" + i, "order.created", "ok", _clock.GetUtcNow()));
            }
            SsfOutboxDrainer drainer = new(store, Webhooks, new Slow(_clock, TimeSpan.Zero), new SsfOutboxSettings { DeliveryConcurrency = deliveries }, _clock);
            Assert.Equal(7, (await drainer.TickAsync()).Delivered);
            Assert.All(store.Limits, limit => Assert.InRange(limit, 1, deliveries));
        }
    }

    private sealed class Slow(TestClock clock, TimeSpan each) : ISsfOutboxDeliveryHandler
    {
        public string Kind => Webhooks;

        public List<string> Sent { get; } = [];

        public ValueTask<SsfOutboxResult> DeliverAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add(entry.Owner + "/" + entry.CorrelationId);
            }
            clock.Advance(each);
            return ValueTask.FromResult(SsfOutboxResult.Delivered);
        }
    }

    /// <summary>
    /// An outbox that notes how many entries a look asks for.
    /// </summary>
    private sealed class Asked : ISsfOutboxStore
    {
        private readonly InMemorySsfOutboxStore _store = new();

        public List<int> Limits { get; } = [];

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptOwners = null,
            CancellationToken cancellationToken = default)
        {
            lock (Limits)
            {
                Limits.Add(limit);
            }
            return _store.ClaimDueAsync(kind, now, limit, exceptOwners, cancellationToken);
        }

        public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default) => _store.AddAsync(entry, cancellationToken);

        public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.ContainsAsync(streamId, jti, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default) =>
            _store.WaitingAsync(streamId, limit, cancellationToken);

        public ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default) => _store.UpdateAsync(entry, cancellationToken);

        public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.RemoveAsync(streamId, jti, cancellationToken);

        public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default) => _store.RetargetAsync(streamId, pushed, cancellationToken);

        public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default) => _store.HoldAsync(streamId, cancellationToken);

        public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default) => _store.ReleaseAsync(streamId, cancellationToken);

        public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default) => _store.DiscardAsync(streamId, everything, cancellationToken);

        public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default) =>
            _store.PurgeAsync(kind, deliveredBefore, deadBefore, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default) => _store.ListAsync(cancellationToken);
    }

    // ---- what a drainer does

    [Fact]
    public async Task DestinationThatSaysWhenToComeBackIsWaitedForAsLongAsTheSettingsAllow()
    {
        SsfOutboxDrainer drainer = Drainer(new SsfOutboxSettings { MaxRetryAfter = TimeSpan.FromHours(1) });
        _handler.Answer("patient", () => SsfOutboxResult.Retry("429", TimeSpan.FromMinutes(10)));
        _handler.Answer("too-patient", () => SsfOutboxResult.Retry("429", TimeSpan.FromDays(2)));
        _handler.Answer("hasty", () => SsfOutboxResult.Retry("429", TimeSpan.FromMilliseconds(1)));
        await QueueAsync("shop-a", "patient");
        await QueueAsync("shop-b", "too-patient");
        await QueueAsync("shop-c", "hasty");
        await drainer.TickAsync();
        DateTimeOffset now = _clock.GetUtcNow();
        Assert.Equal(now + TimeSpan.FromMinutes(10), (await EntryAsync("shop-a", "patient")).NextAttemptAt);
        Assert.Equal(now + TimeSpan.FromHours(1), (await EntryAsync("shop-b", "too-patient")).NextAttemptAt);
        // never sooner than the backoff
        Assert.Equal(now + TimeSpan.FromSeconds(1), (await EntryAsync("shop-c", "hasty")).NextAttemptAt);
    }

    [Fact]
    public async Task DrainerWithoutAHandlerGivesUpWhatWaitedTooLongAndRemovesWhatWasSettled()
    {
        SsfOutboxDrainer housekeeping = new(_outbox, Webhooks, null,
            new SsfOutboxSettings { PendingMaxAge = TimeSpan.FromHours(1), DeadLetterRetention = TimeSpan.FromHours(2) }, _clock, _listener);
        await QueueAsync("shop-a", "order-1");
        await QueueAsync("shop-a", "mail-1", "mail");

        Assert.Equal((0, 0), ((await housekeeping.TickAsync()).Claimed, _listener.Ticks[^1].Expired));
        _clock.Advance(TimeSpan.FromMinutes(90));
        Assert.Equal(1, (await housekeeping.TickAsync()).Expired);
        Assert.Equal(SsfOutboxDeadLetterCause.PendingMaxAge, (await EntryAsync("shop-a", "order-1")).DeadLetterCause);
        // of its kind only
        Assert.Equal(SsfOutboxStatus.Pending, (await EntryAsync("shop-a", "mail-1")).Status);
        _clock.Advance(TimeSpan.FromHours(3));
        await housekeeping.TickAsync();
        Assert.Null(await _outbox.FindAsync("shop-a", "order-1"));
        Assert.NotNull(await _outbox.FindAsync("shop-a", "mail-1"));
        Assert.Empty(_handler.Asked);
    }

    [Fact]
    public async Task OwnersAreDeliveredToAtTheSameTimeAndEachInTheOrderOfItsEntries()
    {
        SsfOutboxDrainer drainer = Drainer(new SsfOutboxSettings { DeliveryConcurrency = 3 });
        foreach (string shop in new[] { "shop-a", "shop-b", "shop-c" })
        {
            for (int i = 1; i <= 4; i++)
            {
                await QueueAsync(shop, shop + "-" + i);
            }
        }
        Assert.Equal(12, (await drainer.TickAsync()).Delivered);
        foreach (string shop in new[] { "shop-a", "shop-b", "shop-c" })
        {
            Assert.Equal(Enumerable.Range(1, 4).Select(i => shop + "/" + shop + "-" + i), _handler.Asked.Where(asked => asked.StartsWith(shop, StringComparison.Ordinal)));
        }
    }

    /// <summary>
    /// The transmitter looks through the outbox for the entries of the application with every
    /// look of its own. A receiver is never pushed or handed an entry of the application, and the
    /// handler of the application is never given a SET.
    /// </summary>
    [Fact]
    public async Task TransmitterDeliversTheEntriesOfTheApplicationAndKeepsThemApartFromItsSets()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        RecordingPusher pusher = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"], TimeProvider = _clock },
            signer, new SsfTransmitterParts
            {
                OutboxStore = _outbox,
                Pusher = pusher,
                OutboxListener = _listener,
                OutboxHandlers = [new SsfOutboxHandlerRegistration(_handler, new SsfOutboxSettings { Backoff = [] })],
            });
        string pushed = (await transmitter.CreateStreamAsync("pushed",
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"))).StreamId!;
        string polled = (await transmitter.CreateStreamAsync("polled", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"))).StreamId!;
        await transmitter.DeliverDueAsync();
        pusher.Pushes.Clear();
        _listener.Told.Clear();

        // the owners have the names of the streams, which nothing keeps an application from
        await QueueAsync(pushed, "order-1");
        await QueueAsync(polled, "order-2");
        _handler.Answer("order-2", () => SsfOutboxResult.Retry("503"));
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);

        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.Equal([pushed + "/order-1", polled + "/order-2"], _handler.Asked);
        string set = Assert.Single(pusher.Pushes).Set;
        Assert.Equal(3, set.Split('.').Length);
        JsonObject poll = await transmitter.PollAsync("polled", polled, SsfJson.Parse("{\"returnImmediately\":true}"));
        string jti = Assert.Single(poll["sets"]!.AsObject()).Key;
        Assert.NotEqual("order-2", jti);
        // with the settings of its registration: one attempt, and given up
        Assert.Contains("dead order-2 AttemptsExhausted: 503", _listener.Told);
        Assert.Contains("delivered order-1", _listener.Told);

        // a receiver cannot acknowledge an entry of the application, nor report an error for it
        SsfOutboxEntry order = await EntryAsync(polled, "order-2");
        await transmitter.Outbox.UpdateAsync(order with { Status = SsfOutboxStatus.Pending, SettledAt = null, DeadLetterCause = null, NextAttemptAt = _clock.GetUtcNow().AddDays(1) });
        await transmitter.PollAsync("polled", polled, SsfJson.Parse("{\"returnImmediately\":true,\"ack\":[\"order-2\"],\"setErrs\":{\"order-2\":{\"err\":\"invalid_key\"}}}"));
        Assert.Equal(SsfOutboxStatus.Pending, (await EntryAsync(polled, "order-2")).Status);
        Assert.Equal([Webhooks], transmitter.OutboxDrainers.Select(drainer => drainer.Kind));
    }
}
