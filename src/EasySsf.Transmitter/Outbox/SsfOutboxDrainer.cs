using EasySsf.Core.Support;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// What became of the delivery of one entry, and with it what the <see cref="SsfOutboxDrainer"/>
/// does with the entry.
/// </summary>
public enum SsfOutboxOutcome
{
    /// <summary>
    /// The destination took it: the entry is <see cref="SsfOutboxStatus.Delivered"/>.
    /// </summary>
    Delivered,

    /// <summary>
    /// The attempt failed and another one is worth it: the attempt is counted and the entry is
    /// due again after the next step of the backoff (<see cref="SsfOutboxSettings.Backoff"/>), or
    /// later if the destination said when to come back, or given up when the attempts are used up.
    /// Nothing more of its owner is delivered in this look.
    /// </summary>
    Retry,

    /// <summary>
    /// Nothing was tried: the entry is due again after the delay the result names, at once if it
    /// names none, and no attempt is counted. What bounds putting off for ever is the age an
    /// entry may reach (<see cref="SsfOutboxSettings.PendingMaxAge"/>). Nothing more of its owner
    /// is delivered in this look.
    /// </summary>
    Defer,

    /// <summary>
    /// The destination will not take it, now or later: the entry is given up at once, and the
    /// attempt is counted.
    /// </summary>
    DeadLetter,

    /// <summary>
    /// The destination is gone: the entry is given up without an attempt, and told apart so that
    /// entries that are left behind show.
    /// </summary>
    Orphaned,

    /// <summary>
    /// The handler has dealt with the entry itself, removed it, held it or made it one of another
    /// kind: the drainer records nothing.
    /// </summary>
    Released,
}

/// <summary>
/// The result of delivering one entry.
/// </summary>
/// <param name="Outcome">what became of it</param>
/// <param name="Message">
/// what went wrong or why it was put off, kept with the entry for whoever operates the
/// transmitter: no secrets, and nothing a destination answered as it is
/// </param>
/// <param name="Delay">
/// for <see cref="SsfOutboxOutcome.Defer"/> how long to wait from now; for
/// <see cref="SsfOutboxOutcome.Retry"/> how long the destination asked to be left alone
/// (<c>Retry-After</c>), which is waited if it is longer than the step of the backoff
/// </param>
public sealed record SsfOutboxResult(SsfOutboxOutcome Outcome, string? Message = null, TimeSpan? Delay = null)
{
    /// <summary>
    /// The destination took the entry.
    /// </summary>
    public static SsfOutboxResult Delivered { get; } = new(SsfOutboxOutcome.Delivered);

    /// <summary>
    /// The handler has dealt with the entry itself.
    /// </summary>
    public static SsfOutboxResult Released { get; } = new(SsfOutboxOutcome.Released);

    /// <summary>
    /// The attempt failed and is worth another.
    /// </summary>
    /// <param name="message">what went wrong</param>
    /// <param name="retryAfter">how long the destination asked to be left alone, if it said</param>
    public static SsfOutboxResult Retry(string? message, TimeSpan? retryAfter = null)
    {
        return new SsfOutboxResult(SsfOutboxOutcome.Retry, message, retryAfter);
    }

    /// <summary>
    /// Nothing was tried, the entry is looked at again later.
    /// </summary>
    /// <param name="delay">how long to wait, <see langword="null"/> for not at all: the entry is due as it was</param>
    /// <param name="reason">why it was put off, kept with the entry; <see langword="null"/> to keep what is there</param>
    public static SsfOutboxResult Defer(TimeSpan? delay = null, string? reason = null)
    {
        return new SsfOutboxResult(SsfOutboxOutcome.Defer, reason, delay);
    }

    /// <summary>
    /// The destination will not take the entry.
    /// </summary>
    public static SsfOutboxResult DeadLetter(string? message)
    {
        return new SsfOutboxResult(SsfOutboxOutcome.DeadLetter, message);
    }

    /// <summary>
    /// The destination is gone.
    /// </summary>
    public static SsfOutboxResult Orphaned(string? message)
    {
        return new SsfOutboxResult(SsfOutboxOutcome.Orphaned, message);
    }
}

/// <summary>
/// Knows how the entries of one kind reach their destination. The <see cref="SsfOutboxDrainer"/>
/// knows nothing about destinations: for every entry it was handed it asks the handler to deliver
/// it, and records what the result says.
/// <para>
/// A delivery has to end well within the time a node may hold an entry, by a timeout of its own:
/// one that takes longer may be repeated by another node. Delivery is at least once, so a
/// destination has to know an entry it got before, by its correlation identifier.
/// </para>
/// </summary>
public interface ISsfOutboxDeliveryHandler
{
    /// <summary>
    /// The kind of the entries this handler delivers, see <see cref="SsfOutboxEntry.Kind"/>.
    /// </summary>
    string Kind { get; }

    /// <summary>
    /// Delivers an entry. What this throws counts as <see cref="SsfOutboxResult.Retry"/>, with
    /// the type of what was thrown as its message.
    /// </summary>
    /// <param name="entry">the entry, held by the look that asks</param>
    /// <param name="cancellationToken">cancels the delivery</param>
    ValueTask<SsfOutboxResult> DeliverAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>
/// A handler and the settings its entries are delivered with.
/// </summary>
/// <param name="Handler">delivers the entries of its kind</param>
/// <param name="Settings">
/// how: the batch, the backoff, how long an entry may wait and how long a settled one is kept;
/// <see langword="null"/> for those of the transmitter
/// </param>
public sealed record SsfOutboxHandlerRegistration(ISsfOutboxDeliveryHandler Handler, SsfOutboxSettings? Settings = null);

/// <summary>
/// Delivers the entries of one kind: it looks through the outbox for what is due, asks the
/// <see cref="ISsfOutboxDeliveryHandler"/> of the kind to deliver each entry, records what the
/// result says, gives up what waited too long and removes what was settled long enough ago. The
/// transmitter has one for the SETs it pushes, one for those that wait for a poll, which has no
/// handler and only gives up and removes, and one for every handler of the application.
/// <para>
/// Of every owner the oldest entry that is due is delivered, and the next one of an owner once
/// the one before it was: the entries of one owner one after another, in the order they were
/// queued, and with one node at a time; those of different owners at the same time, as many as
/// <see cref="SsfOutboxSettings.DeliveryConcurrency"/> says.
/// </para>
/// </summary>
public sealed class SsfOutboxDrainer
{
    /// <summary>
    /// How many owners one look gives up on before it ends: each is named to the store with the
    /// next round.
    /// </summary>
    private const int MaxTriedOwners = 500;

    private readonly ISsfOutboxStore _store;

    private readonly ISsfOutboxDeliveryHandler? _handler;

    private readonly SsfOutboxSettings _settings;

    private readonly TimeProvider _timeProvider;

    private readonly ISsfOutboxListener _listener;

    private readonly ILogger _logger;

    /// <param name="store">the outbox</param>
    /// <param name="kind">the kind of the entries</param>
    /// <param name="handler">
    /// delivers them; <see langword="null"/> for a kind nobody delivers, whose entries a
    /// destination fetches: a look then only gives up what waited too long and removes what was
    /// settled
    /// </param>
    /// <param name="settings">the batch, the backoff, and how long entries wait and are kept</param>
    /// <param name="timeProvider">the clock, the one of the system by default</param>
    /// <param name="listener">is told what becomes of the entries, nobody by default</param>
    /// <param name="logger">logs what a look gave up, nothing by default</param>
    public SsfOutboxDrainer(ISsfOutboxStore store, string kind, ISsfOutboxDeliveryHandler? handler, SsfOutboxSettings settings,
            TimeProvider? timeProvider = null, ISsfOutboxListener? listener = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        kind = SsfOutboxKinds.Of(kind);
        ArgumentNullException.ThrowIfNull(settings);
        if (handler is not null && SsfOutboxKinds.Of(handler.Kind) != kind)
        {
            throw new ArgumentException("The handler delivers entries of the kind " + handler.Kind + ", not " + kind, nameof(handler));
        }
        _store = store;
        Kind = kind;
        _handler = handler;
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        // guarded: what a listener throws is logged and changes nothing
        _listener = SsfOutboxListeners.Composite(_logger, listener ?? SsfOutboxListeners.None);
    }

    /// <summary>
    /// The kind of the entries this drainer delivers.
    /// </summary>
    public string Kind { get; }

    private sealed class Counters
    {
        internal int Claimed;

        internal int Delivered;

        internal int Retried;

        internal int Deferred;

        internal int DeadLettered;

        internal int Expired;
    }

    /// <summary>
    /// Looks through the outbox once.
    /// </summary>
    /// <returns>what the look did; what it throws, a store that is away, ends it, and the listener is told of a look that failed</returns>
    public async Task<SsfOutboxTickSummary> TickAsync(CancellationToken cancellationToken = default)
    {
        _listener.OnTickStart(Kind);
        Counters counters = new();
        long began = _timeProvider.GetTimestamp();
        bool failed = true;
        try
        {
            if (_handler is not null)
            {
                await DeliverAsync(_handler, counters, began, cancellationToken).ConfigureAwait(false);
            }
            await GiveUpAndPurgeAsync(counters, cancellationToken).ConfigureAwait(false);
            failed = false;
            return Summary(counters, began, false);
        }
        finally
        {
            if (failed)
            {
                _listener.OnTickEnd(Summary(counters, began, true));
            }
        }
    }

    private SsfOutboxTickSummary Summary(Counters counters, long began, bool failed)
    {
        int settled = counters.Delivered + counters.Retried + counters.Deferred + counters.DeadLettered;
        SsfOutboxTickSummary summary = new(Kind, counters.Claimed, counters.Delivered, counters.Retried, counters.Deferred, counters.DeadLettered,
            Math.Max(0, counters.Claimed - settled), counters.Expired, _timeProvider.GetElapsedTime(began), failed);
        if (!failed)
        {
            _listener.OnTickEnd(summary);
        }
        return summary;
    }

    private async Task DeliverAsync(ISsfOutboxDeliveryHandler handler, Counters counters, long began, CancellationToken cancellationToken)
    {
        bool first = true;
        int remaining = _settings.BatchSize;
        int concurrency = Math.Max(1, _settings.DeliveryConcurrency);
        bool OverBudget() => !first && _settings.TickBudget is { } budget && _timeProvider.GetElapsedTime(began) >= budget;
        // the owners a delivery failed for: a destination that is down is tried once in a look,
        // not once for every entry, and what was queued after an entry does not go out before it
        HashSet<string> tried = new(StringComparer.Ordinal);
        // the owners this look holds an entry of, which the store is not asked for another of
        HashSet<string> held = new(StringComparer.Ordinal);
        Queue<SsfOutboxEntry> ready = new();
        // each with its entry: a task alone does not tell, as the runtime hands out one and the
        // same task for every call that ended at once with the same outcome
        List<Task<(SsfOutboxEntry Entry, bool GoOn)>> running = [];
        async Task<(SsfOutboxEntry Entry, bool GoOn)> RunAsync(SsfOutboxEntry entry)
        {
            return (entry, await DeliverAsync(handler, entry, counters, cancellationToken).ConfigureAwait(false));
        }
        bool lookAgain = true;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (ready.Count > 0 && running.Count < concurrency)
                {
                    SsfOutboxEntry next = ready.Dequeue();
                    if (OverBudget())
                    {
                        // nobody's again, as it was: tried with the next look
                        await _store.UpdateAsync(next, cancellationToken).ConfigureAwait(false);
                        held.Remove(next.Owner);
                        tried.Add(next.Owner);
                        continue;
                    }
                    // the first entry is delivered whatever the budget, so that every look gets somewhere
                    first = false;
                    running.Add(RunAsync(next));
                }
                // no more than can be started at once: an entry that waited in a look for the ones
                // before it would be held while nothing is done with it, and with enough of them
                // its claim runs out before its turn, so that another node takes it meanwhile
                int free = Math.Min(remaining, concurrency - running.Count);
                if (ready.Count == 0 && lookAgain && free > 0 && tried.Count < MaxTriedOwners && !OverBudget())
                {
                    lookAgain = false;
                    IReadOnlyList<SsfOutboxEntry> heads = await _store.ClaimDueAsync(Kind, _timeProvider.GetUtcNow(), free, [.. tried, .. held], cancellationToken)
                        .ConfigureAwait(false);
                    remaining -= heads.Count;
                    counters.Claimed += heads.Count;
                    foreach (SsfOutboxEntry head in heads)
                    {
                        held.Add(head.Owner);
                        ready.Enqueue(head);
                    }
                    if (heads.Count > 0)
                    {
                        continue;
                    }
                }
                if (running.Count == 0)
                {
                    break;
                }
                Task<(SsfOutboxEntry Entry, bool GoOn)> done = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(done);
                (SsfOutboxEntry entry, bool goOn) = await done.ConfigureAwait(false);
                held.Remove(entry.Owner);
                if (!goOn)
                {
                    tried.Add(entry.Owner);
                }
                // the next entry of that owner may be due now
                lookAgain = true;
            }
        }
        finally
        {
            // a look that ends with an error leaves no delivery behind that still runs
            if (running.Count > 0)
            {
                await Task.WhenAll(running.Select(async task =>
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // the first error is the one that is thrown
                    }
                })).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Delivers one entry and records what became of it.
    /// </summary>
    /// <returns>whether the next entry of its owner may go out in this look</returns>
    private async Task<bool> DeliverAsync(ISsfOutboxDeliveryHandler handler, SsfOutboxEntry entry, Counters counters, CancellationToken cancellationToken)
    {
        SsfOutboxResult result;
        try
        {
            result = await handler.DeliverAsync(entry, cancellationToken).ConfigureAwait(false)
                ?? SsfOutboxResult.Retry("The handler gave no result");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // by what it is: the text of what a handler throws is the application's
            result = SsfOutboxResult.Retry(SsfUris.ReasonOf(ex));
        }
        DateTimeOffset now = _timeProvider.GetUtcNow();
        int attempts = entry.Attempts + 1;
        SsfOutboxEntry settled;
        bool goOn = true;
        switch (result.Outcome)
        {
            case SsfOutboxOutcome.Released:
                return true;
            case SsfOutboxOutcome.Delivered:
                settled = entry with { Status = SsfOutboxStatus.Delivered, Attempts = attempts, LastError = null, SettledAt = now };
                break;
            case SsfOutboxOutcome.DeadLetter:
                // the destination has the entry and refuses it: the same entry would be refused again
                settled = GivenUp(entry, attempts, result.Message, now, SsfOutboxDeadLetterCause.Handler);
                break;
            case SsfOutboxOutcome.Orphaned:
                settled = GivenUp(entry, entry.Attempts, result.Message, now, SsfOutboxDeadLetterCause.Orphaned);
                break;
            case SsfOutboxOutcome.Defer:
                goOn = false;
                settled = entry with
                {
                    LastError = result.Message ?? entry.LastError,
                    NextAttemptAt = (result.Delay is { } delay && delay > TimeSpan.Zero) ? now + delay : entry.NextAttemptAt,
                };
                break;
            default:
                goOn = false;
                if (_settings.IsLastAttempt(attempts))
                {
                    settled = GivenUp(entry, attempts, result.Message, now, SsfOutboxDeadLetterCause.AttemptsExhausted);
                    break;
                }
                TimeSpan wait = _settings.Backoff[attempts - 1];
                if (result.Delay is { } retryAfter && retryAfter > wait)
                {
                    // a destination that says when to come back is waited for
                    wait = (retryAfter < _settings.MaxRetryAfter) ? retryAfter : _settings.MaxRetryAfter;
                }
                settled = entry with { Attempts = attempts, LastError = result.Message, NextAttemptAt = now + wait };
                break;
        }
        if (!await _store.UpdateAsync(settled, cancellationToken).ConfigureAwait(false))
        {
            // the delivery took longer than the claim of this node held, and another node took
            // the entry since, or the handler let go of it: what becomes of it is not this
            // look's to say, and a destination that got an entry twice knows it
            _logger.LogInformation("Entry {CorrelationId} of {Owner} ({Kind}) is not this node's any more, what became of its delivery is not recorded",
                entry.CorrelationId, entry.Owner, Kind);
            return goOn;
        }
        // told once the transition is stored, and by the node that stored it
        if (settled.Status == SsfOutboxStatus.Delivered)
        {
            Interlocked.Increment(ref counters.Delivered);
            _listener.OnDelivered(settled);
        }
        else if (settled.DeadLetterCause is { } cause)
        {
            Interlocked.Increment(ref counters.DeadLettered);
            _listener.OnDeadLetter(settled, cause, settled.LastError);
        }
        else if (result.Outcome == SsfOutboxOutcome.Defer)
        {
            Interlocked.Increment(ref counters.Deferred);
            _listener.OnDeferred(settled, settled.NextAttemptAt, result.Message);
        }
        else
        {
            Interlocked.Increment(ref counters.Retried);
            _listener.OnRetryScheduled(settled, settled.NextAttemptAt, settled.LastError);
        }
        return goOn;
    }

    private static SsfOutboxEntry GivenUp(SsfOutboxEntry entry, int attempts, string? message, DateTimeOffset now, SsfOutboxDeadLetterCause cause)
    {
        return entry with { Status = SsfOutboxStatus.Dead, Attempts = attempts, LastError = message, SettledAt = now, DeadLetterCause = cause };
    }

    private async Task GiveUpAndPurgeAsync(Counters counters, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_settings.PendingMaxAge is { } maxAge)
        {
            IReadOnlyList<SsfOutboxEntry> expired = await _store.GiveUpWaitingAsync(Kind, now - maxAge, now,
                "Waited longer than " + maxAge + " for its receiver", cancellationToken).ConfigureAwait(false);
            counters.Expired = expired.Count;
            foreach (SsfOutboxEntry dead in expired)
            {
                _listener.OnDeadLetter(dead, SsfOutboxDeadLetterCause.PendingMaxAge, dead.LastError);
            }
            if (expired.Count > 0)
            {
                _logger.LogWarning("Gave up {Count} entries of the outbox ({Kind}) that waited longer than {MaxAge}", expired.Count, Kind, maxAge);
            }
        }
        await _store.PurgeAsync(Kind, now - _settings.DeliveredRetention, now - _settings.DeadLetterRetention, cancellationToken).ConfigureAwait(false);
    }
}
