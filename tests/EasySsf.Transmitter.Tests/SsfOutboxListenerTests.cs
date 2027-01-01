using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;

using Microsoft.Extensions.Logging;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What a listener of the outbox is told, and that it can change nothing.
/// </summary>
public sealed class SsfOutboxListenerTests : IAsyncLifetime
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    private readonly TestClock _clock = new();

    private readonly RecordingPusher _pusher = new();

    private readonly Noting _listener = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _signer.Dispose();
        return Task.CompletedTask;
    }

    private SsfTransmitter Transmitter(ISsfOutboxListener listener, SsfOutboxSettings? outbox = null, ISsfOutboxStore? store = null, ILogger<SsfTransmitter>? logger = null)
    {
        return new SsfTransmitter(
            new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"], TimeProvider = _clock, Outbox = outbox ?? new SsfOutboxSettings() },
            _signer, new SsfTransmitterParts { Pusher = _pusher, OutboxListener = listener, OutboxStore = store ?? new InMemorySsfOutboxStore(), Logger = logger });
    }

    private static async Task<string> PushedStreamAsync(SsfTransmitter transmitter, string receiver = "receiver")
    {
        return (await transmitter.CreateStreamAsync(receiver,
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://" + receiver + ".example/push\"}}"))).StreamId!;
    }

    private static Task PublishAsync(SsfTransmitter transmitter)
    {
        return transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
    }

    /// <summary>
    /// Notes what it is told, as a line each.
    /// </summary>
    private sealed class Noting : ISsfOutboxListener
    {
        public List<string> Told { get; } = [];

        public List<SsfOutboxTickSummary> Ticks { get; } = [];

        public List<SsfOutboxEntry> Entries { get; } = [];

        // the look for the SETs that are pushed, unless a test listens to another kind
        public string Kind { get; init; } = SsfOutboxKinds.Push;

        public List<SsfOutboxTickSummary> OtherTicks { get; } = [];

        public void OnTickStart(string kind)
        {
            if (kind == Kind)
            {
                Told.Add("start");
            }
        }

        public void OnTickEnd(SsfOutboxTickSummary summary)
        {
            if (summary.Kind != Kind)
            {
                OtherTicks.Add(summary);
                return;
            }
            Told.Add("end");
            Ticks.Add(summary);
        }

        public void OnDeferred(SsfOutboxEntry entry, DateTimeOffset notBefore, string? reason) => Note("deferred: " + reason, entry);

        public void OnDelivered(SsfOutboxEntry entry) => Note("delivered", entry);

        public void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason) =>
            Note("retry " + entry.Attempts + " in " + (nextAttemptAt - entry.CreatedAt).TotalSeconds + " s: " + reason, entry);

        public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) => Note("dead " + cause + ": " + reason, entry);

        private void Note(string what, SsfOutboxEntry entry)
        {
            Told.Add(what);
            Entries.Add(entry);
        }
    }

    private sealed class Throwing : ISsfOutboxListener
    {
        public int Calls { get; private set; }

        private InvalidOperationException Fail()
        {
            Calls++;
            return new InvalidOperationException("Host=db.internal;Password=s3cr3t is away");
        }

        public void OnTickStart(string kind) => throw Fail();

        public void OnDeferred(SsfOutboxEntry entry, DateTimeOffset notBefore, string? reason) => throw Fail();

        public void OnTickEnd(SsfOutboxTickSummary summary) => throw Fail();

        public void OnDelivered(SsfOutboxEntry entry) => throw Fail();

        public void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason) => throw Fail();

        public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) => throw Fail();
    }

    private sealed class Lines : ILogger<SsfTransmitter>
    {
        public List<string> Logged { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Logged.Add(formatter(state, exception) + exception);
        }
    }

    // ---- what a listener cannot do

    /// <summary>
    /// What a listener throws changes nothing: the SET is delivered, the next listener is told,
    /// and the log names the type of what was thrown and none of its text.
    /// </summary>
    [Fact]
    public async Task ListenerThatThrowsChangesNothingAndIsLoggedByItsType()
    {
        Throwing throwing = new();
        Lines log = new();
        await using SsfTransmitter transmitter = Transmitter(SsfOutboxListeners.Composite(log, throwing, _listener));
        string streamId = await PushedStreamAsync(transmitter);
        _pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "503", null));
        await PublishAsync(transmitter);

        Assert.Equal(0, await transmitter.DeliverDueAsync());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await transmitter.DeliverDueAsync());

        Assert.Equal(SsfOutboxStatus.Delivered, Assert.Single(await transmitter.Outbox.ListAsync(), entry => entry.StreamId == streamId && !entry.AboutStream).Status);
        Assert.Contains("delivered", _listener.Told);
        Assert.True(throwing.Calls >= 6);
        Assert.Contains(log.Logged, line => line.Contains("listener of the outbox", StringComparison.Ordinal) && line.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Logged, line => line.Contains("db.internal", StringComparison.Ordinal) || line.Contains("s3cr3t", StringComparison.Ordinal));
    }

    /// <summary>
    /// A transition that was not stored is none: a node whose claim ended while it pushed, and
    /// whose SET another node took since, tells its listener nothing of that SET.
    /// </summary>
    [Fact]
    public async Task ListenerIsNotToldOfATransitionThatWasNotStored()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener, store: new TakenByAnother());
        await PushedStreamAsync(transmitter);
        await PublishAsync(transmitter);
        _listener.Told.Clear();

        await transmitter.DeliverDueAsync();
        Assert.NotEmpty(_pusher.Pushes);
        Assert.Equal(["start", "end"], _listener.Told);
        SsfOutboxTickSummary summary = Assert.Single(_listener.Ticks);
        Assert.Equal((0, 0, 0), (summary.Delivered, summary.Retried, summary.DeadLettered));
        Assert.Equal(summary.Claimed, summary.Released);
    }

    /// <summary>
    /// An outbox whose entries another node settles while this one pushes: what this node says of
    /// a SET it holds is not recorded.
    /// </summary>
    private sealed class TakenByAnother : ISsfOutboxStore
    {
        private readonly InMemorySsfOutboxStore _store = new();

        public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default) => _store.AddAsync(entry, cancellationToken);

        public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.ContainsAsync(streamId, jti, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptStreams = null,
            CancellationToken cancellationToken = default) => _store.ClaimDueAsync(kind, now, limit, exceptStreams, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default) =>
            _store.WaitingAsync(streamId, limit, cancellationToken);

        public async ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            return entry.Status == SsfOutboxStatus.Pending && await _store.UpdateAsync(entry, cancellationToken);
        }

        public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.RemoveAsync(streamId, jti, cancellationToken);

        public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default) => _store.RetargetAsync(streamId, pushed, cancellationToken);

        public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default) => _store.HoldAsync(streamId, cancellationToken);

        public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default) => _store.ReleaseAsync(streamId, cancellationToken);

        public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default) => _store.DiscardAsync(streamId, everything, cancellationToken);

        public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default) =>
            _store.PurgeAsync(kind, deliveredBefore, deadBefore, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default) => _store.ListAsync(cancellationToken);
    }

    /// <summary>
    /// A look that ends with an error says so in its summary, and the error is the caller's still.
    /// </summary>
    [Fact]
    public async Task LookThatFailsEndsWithASummaryThatSaysSo()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transmitter.DeliverDueAsync(cancelled.Token));
        Assert.Equal(["start", "end"], _listener.Told);
        Assert.True(Assert.Single(_listener.Ticks).Failed);
    }

    // ---- what a listener is told

    [Fact]
    public async Task ListenerIsToldOfEveryAttemptAndOfTheSetThatIsGivenUpAfterTheLast()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener, new SsfOutboxSettings { Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)] });
        await PushedStreamAsync(transmitter);
        await PublishAsync(transmitter);
        for (int i = 0; i < 3; i++)
        {
            _pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "503", null));
        }
        DateTimeOffset queuedAt = _clock.GetUtcNow();
        for (int i = 0; i < 3; i++)
        {
            await transmitter.DeliverDueAsync();
            _clock.Advance(TimeSpan.FromSeconds(6));
        }

        Assert.Equal(
        [
            "start", "retry 1 in 1 s: 503", "end",
            "start", "retry 2 in 11 s: 503", "end",
            "start", "dead AttemptsExhausted: 503", "end",
        ], _listener.Told);
        // as it is stored: the entry a listener is given is the one in the outbox
        SsfOutboxEntry dead = _listener.Entries[^1];
        Assert.Equal((SsfOutboxStatus.Dead, 3, SsfOutboxDeadLetterCause.AttemptsExhausted), (dead.Status, dead.Attempts, dead.DeadLetterCause!.Value));
        Assert.Equal(dead.DeadLetterCause, (await transmitter.Outbox.FindAsync(dead.StreamId, dead.Jti))!.DeadLetterCause);
        Assert.Equal([(1, 0, 1, 0), (1, 0, 1, 0), (1, 0, 0, 1)], _listener.Ticks.Select(tick => (tick.Claimed, tick.Delivered, tick.Retried, tick.DeadLettered)));
        Assert.All(_listener.Ticks, tick => Assert.False(tick.Failed));
        Assert.True(queuedAt <= dead.SettledAt);

        // queued anew by an operator: no cause any more
        Assert.True(await transmitter.OutboxAdministration.RetryAsync(dead.StreamId, dead.Jti));
        Assert.Null((await transmitter.Outbox.FindAsync(dead.StreamId, dead.Jti))!.DeadLetterCause);
    }

    [Fact]
    public async Task ListenerIsToldOfASetItsReceiverTookAndOfOneItRefused()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener, new SsfOutboxSettings { DeliveryConcurrency = 1 });
        await PushedStreamAsync(transmitter, "takes");
        await PushedStreamAsync(transmitter, "refuses");
        await transmitter.DeliverDueAsync();
        _listener.Told.Clear();
        _listener.Ticks.Clear();
        _pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Delivered, null, null));
        _pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Rejected, "400 invalid_key", null));
        await PublishAsync(transmitter);

        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.Equal(["start", "delivered", "dead Handler: 400 invalid_key", "end"], _listener.Told);
        SsfOutboxTickSummary summary = Assert.Single(_listener.Ticks);
        Assert.Equal((SsfOutboxKinds.Push, 2, 1, 0, 0, 1, 0, 0),
            (summary.Kind, summary.Claimed, summary.Delivered, summary.Retried, summary.Deferred, summary.DeadLettered, summary.Released, summary.Expired));
    }

    [Fact]
    public async Task ListenerIsToldOfASetThatWaitedTooLongPushedOrPolled()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener, new SsfOutboxSettings { PendingMaxAge = TimeSpan.FromHours(1) });
        string polled = (await transmitter.CreateStreamAsync("polling", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"))).StreamId!;
        await PublishAsync(transmitter);
        _clock.Advance(TimeSpan.FromHours(2));
        _listener.Told.Clear();

        await transmitter.DeliverDueAsync();
        // by the look for the SETs that wait for a poll, which delivers nothing
        Assert.Equal(["start", "end", "dead PendingMaxAge: Waited longer than 01:00:00 for its receiver"], _listener.Told);
        Assert.Equal(polled, _listener.Entries[^1].StreamId);
        SsfOutboxTickSummary ofThePoll = Assert.Single(_listener.OtherTicks);
        Assert.Equal((SsfOutboxKinds.Poll, 0, 1), (ofThePoll.Kind, ofThePoll.Claimed, ofThePoll.Expired));
    }

    [Fact]
    public async Task ListenerIsToldOfWhatAPollAcknowledgesAndOfWhatItReports()
    {
        await using SsfTransmitter transmitter = Transmitter(_listener);
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"))).StreamId!;
        await PublishAsync(transmitter);
        await PublishAsync(transmitter);
        JsonObject polled = await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
        string[] jtis = [.. polled["sets"]!.AsObject().Select(set => set.Key)];
        Assert.Equal(2, jtis.Length);
        Assert.Empty(_listener.Told);

        await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true,\"ack\":[\"" + jtis[0] + "\"],\"setErrs\":{\"" + jtis[1]
            + "\":{\"err\":\"invalid_key\",\"description\":\"s3cr3t text of the receiver\"}}}"));
        Assert.Equal(["delivered", "dead ReceiverError: The receiver reported invalid_key"], _listener.Told);
        Assert.Equal(jtis, _listener.Entries.Select(entry => entry.Jti));
        Assert.Equal(SsfOutboxDeadLetterCause.ReceiverError, (await transmitter.Outbox.FindAsync(streamId, jtis[1]))!.DeadLetterCause);

        // acknowledged again: nothing that waits, nothing to tell
        await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true,\"ack\":[\"" + jtis[0] + "\"]}"));
        Assert.Equal(2, _listener.Told.Count);
    }

    [Fact]
    public void ListenerOfSeveralTellsEachInItsOrderAndNobodyIsNoListener()
    {
        Noting first = new();
        Noting second = new();
        ISsfOutboxListener both = SsfOutboxListeners.Composite(null, first, SsfOutboxListeners.None, second);
        both.OnTickStart(SsfOutboxKinds.Push);
        both.OnTickEnd(new SsfOutboxTickSummary(SsfOutboxKinds.Push, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(["start", "end"], first.Told);
        Assert.Equal(first.Told, second.Told);
        // every method does nothing by default
        ISsfOutboxListener nobody = SsfOutboxListeners.None;
        nobody.OnTickStart(SsfOutboxKinds.Poll);
        nobody.OnDeferred(null!, default, null);
        nobody.OnRetryScheduled(null!, default, null);
        SsfOutboxListeners.Composite(null).OnDelivered(null!);
    }
}
