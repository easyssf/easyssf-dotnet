using EasySsf.Core.Event;
using EasySsf.Transmitter.Metrics;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// What became of a SET in the outbox.
/// </summary>
public enum SsfOutboxStatus
{
    /// <summary>
    /// Waits to be pushed or polled.
    /// </summary>
    Pending,

    /// <summary>
    /// Waits for its stream, which is paused, to be enabled again (SSF 1.0, section 8.1.2).
    /// </summary>
    Held,

    /// <summary>
    /// The receiver took it: a push was accepted, or a poll acknowledged it.
    /// </summary>
    Delivered,

    /// <summary>
    /// Given up after the last attempt, or refused by its receiver with an error, which is not
    /// sent again. Kept for a while for whoever operates the transmitter.
    /// </summary>
    Dead,
}

/// <summary>
/// A signed SET in the outbox and what became of it.
/// </summary>
/// <param name="StreamId">the stream the SET is for</param>
/// <param name="Jti">the <c>jti</c> of the SET, unique for its stream</param>
/// <param name="Set">the SET as a JWS in compact serialization</param>
/// <param name="EventType">the type of its event</param>
/// <param name="AboutStream">
/// whether the event is about the stream itself and goes out whatever the status of the stream
/// is, neither held nor dropped with the others: the stream updated event (SSF 1.0, section
/// 8.1.5), and a verification event for a receiver that is registered with
/// <c>VerificationRegardlessOfStatus</c>
/// </param>
/// <param name="Generation">the generation of the stream the publisher read, see <c>SsfEventStream.Generation</c></param>
/// <param name="Status">what became of it</param>
/// <param name="Attempts">how often a push was tried</param>
/// <param name="NextAttemptAt">when a push is due</param>
/// <param name="LastError">why the last attempt failed, or why the SET is dead; no secrets</param>
/// <param name="CreatedAt">when it was queued</param>
/// <param name="SettledAt">when it was delivered or given up</param>
/// <param name="Pushed">
/// whether the SET is pushed, as its stream was when it was queued or changed last; one that is
/// not waits for the poll of its receiver and is no work for the delivery
/// </param>
/// <param name="Trace">
/// what links a push of the SET to its publication, <see langword="null"/> if nothing was traced
/// when it was queued; see <see cref="SsfTransmitterTracing"/>
/// </param>
public sealed record SsfOutboxEntry(string StreamId, string Jti, string Set, string EventType, bool AboutStream, long Generation,
        SsfOutboxStatus Status, int Attempts, DateTimeOffset NextAttemptAt, string? LastError, DateTimeOffset CreatedAt, DateTimeOffset? SettledAt,
        bool Pushed = false, SsfTraceContext? Trace = null)
{
    /// <summary>
    /// The claim the entry was handed out under by <see cref="ISsfOutboxStore.DueAsync"/> of a store
    /// that several nodes share, <see langword="null"/> for an entry nobody holds. An entry that is
    /// written back with it is written only while the claim is the one the store has for it, see
    /// <see cref="ISsfOutboxStore.UpdateAsync"/>. No secret, and of no meaning outside the store.
    /// </summary>
    public string? ClaimToken { get; init; }

    /// <summary>
    /// Why the entry was given up, for one that is <see cref="SsfOutboxStatus.Dead"/>;
    /// <see langword="null"/> for every other, and for one that was given up before the cause
    /// was kept.
    /// </summary>
    public SsfOutboxDeadLetterCause? DeadLetterCause { get; init; }

    /// <summary>
    /// The entry without its SET, which is signed and may hold personal data: what a log or
    /// whoever shows entries to people gets.
    /// </summary>
    public override string ToString()
    {
        return "SsfOutboxEntry[stream " + StreamId + ", jti " + Jti + ", " + SsfEventTypes.AliasOf(EventType) + ", " + (Pushed ? "push" : "poll") + ", " + Status
            + ", " + Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " attempt(s)" + ((LastError is null) ? "" : ", " + LastError) + "]";
    }
}

/// <summary>
/// The SETs that wait for delivery and what became of them. In memory by default; a database
/// store, a transactional outbox, is a later step.
/// </summary>
public interface ISsfOutboxStore
{
    /// <summary>
    /// Queues a SET. With an ambient <see cref="System.Transactions.Transaction"/> the SET is
    /// queued with it: nobody sees it before the commit, and a rollback takes it away.
    /// </summary>
    /// <returns><see langword="false"/> if the stream has a SET with that <c>jti</c> already, which is kept</returns>
    ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the stream has a SET with the <c>jti</c>, whatever became of it: a repeated
    /// publication under an idempotency key is not signed again.
    /// </summary>
    ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default);

    /// <summary>
    /// Of every stream the oldest pending SET that is pushed and whose push is due, the oldest of
    /// them first: the SETs of a stream go out in the order they were queued, one after another.
    /// What waits for a poll is not among them: it would take the places of a batch and never
    /// leave them. A SET that waits for its next attempt holds up nobody, so what was queued after
    /// it and is due is the oldest then.
    /// <para>
    /// A store that several nodes share hands a SET to one of them at a time, for a while, and
    /// says so on the entry (<see cref="SsfOutboxEntry.ClaimToken"/>). It hands out nothing of a
    /// stream of which a SET is with a node: a stream is with one node at a time, and its SETs
    /// keep their order whichever node pushes them.
    /// </para>
    /// </summary>
    /// <param name="now">the time a push is due by</param>
    /// <param name="limit">how many SETs to hand out at most, each of another stream</param>
    /// <param name="exceptStreams">streams to hand out nothing of: the ones a look through the outbox has tried in vain; none if <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> DueAsync(DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptStreams = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The SETs of a stream that wait, pending and held, oldest first.
    /// </summary>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The pending SETs of a stream, oldest first, without those that are held: what a poll hands
    /// out, which asks for as many as it answers with and one more. By default taken from
    /// <see cref="WaitingAsync"/>, which reads all that waits; a store reads no more than is asked for.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="limit">how many entries to return at most</param>
    /// <param name="cancellationToken">cancels the call</param>
    async ValueTask<IReadOnlyList<SsfOutboxEntry>> PendingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        return (await WaitingAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false))
            .Where(entry => entry.Status == SsfOutboxStatus.Pending).Take(limit).ToArray();
    }

    /// <summary>
    /// Writes an entry back, in place of the one with its stream and <c>jti</c>; does nothing if
    /// that one is gone. An entry that was handed out under a claim
    /// (<see cref="SsfOutboxEntry.ClaimToken"/>) is written only while it is pending and the claim
    /// is still the one the store has for it, and is nobody's then: a node whose claim ended while
    /// it pushed does not undo what the node that took the SET after it made of it. An entry
    /// without a claim, of a poll or of whoever operates the transmitter, is written whoever holds
    /// it.
    /// </summary>
    /// <returns><see langword="false"/> if nothing was written: the entry is gone, or was another node's by then</returns>
    ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops a SET.
    /// </summary>
    ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default);

    /// <summary>
    /// Says of what waits for a stream whether it is pushed now, after the receiver changed the
    /// delivery of the stream.
    /// </summary>
    ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default);

    /// <summary>
    /// Holds what is pending for a stream that was paused, but for the events about the stream.
    /// </summary>
    ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes pending again what was held for a stream that is enabled again.
    /// </summary>
    ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops what waits for a stream that was disabled, pending and held, but for the events about
    /// the stream; everything, with what was settled, for a stream that was deleted.
    /// </summary>
    ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes what was settled longer ago than it is kept.
    /// </summary>
    ValueTask PurgeAsync(DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default);

    /// <summary>
    /// All entries, for whoever operates the transmitter, and for tests.
    /// </summary>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The streams entries are held for: what a look through the outbox puts right against its
    /// stream, so that nothing stays held for a stream that was enabled meanwhile. By default read
    /// off <see cref="ListAsync"/>; a store on a database asks it.
    /// </summary>
    async ValueTask<IReadOnlyList<string>> HeldStreamsAsync(CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(entry => entry.Status == SsfOutboxStatus.Held).Select(entry => entry.StreamId)
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Gives up what waited too long for its receiver: pending or held, and queued before a time.
    /// By default one entry after another; a store on a database does it in one statement, and
    /// leaves alone what a node holds right now.
    /// </summary>
    /// <param name="createdBefore">what was queued before this is given up</param>
    /// <param name="now">when it is given up</param>
    /// <param name="reason">why, kept as the last error of each entry; no secrets</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>how many entries were given up</returns>
    async ValueTask<IReadOnlyList<SsfOutboxEntry>> GiveUpWaitingAsync(DateTimeOffset createdBefore, DateTimeOffset now, string reason,
        CancellationToken cancellationToken = default)
    {
        List<SsfOutboxEntry> givenUp = [];
        foreach (SsfOutboxEntry entry in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (entry.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held && entry.CreatedAt < createdBefore)
            {
                SsfOutboxEntry dead = entry with
                {
                    Status = SsfOutboxStatus.Dead,
                    LastError = reason,
                    SettledAt = now,
                    DeadLetterCause = SsfOutboxDeadLetterCause.PendingMaxAge,
                };
                await UpdateAsync(dead, cancellationToken).ConfigureAwait(false);
                givenUp.Add(dead);
            }
        }
        return givenUp;
    }

    /// <summary>
    /// The entry of a stream with a <c>jti</c>, <see langword="null"/> if there is none. By
    /// default looked for in <see cref="ListAsync"/>; a store on a database asks it.
    /// </summary>
    async ValueTask<SsfOutboxEntry?> FindAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(entry => entry.StreamId == streamId && entry.Jti == jti);
    }

    /// <summary>
    /// The entries in a status, oldest first, for whoever operates the transmitter. By default
    /// taken from <see cref="ListAsync"/>; a store on a database asks it.
    /// </summary>
    /// <param name="status">the status of the entries</param>
    /// <param name="limit">how many entries to return at most</param>
    /// <param name="cancellationToken">cancels the call</param>
    async ValueTask<IReadOnlyList<SsfOutboxEntry>> FindByStatusAsync(SsfOutboxStatus status, int limit, CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).Where(entry => entry.Status == status).Take(limit).ToArray();
    }

    /// <summary>
    /// How many entries there are of each kind of delivery in each status, for the metrics. By
    /// default counted from <see cref="ListAsync"/>; a store on a database asks it to count.
    /// </summary>
    async ValueTask<IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long>> CountAsync(CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).GroupBy(entry => (entry.Pushed, entry.Status))
            .ToDictionary(group => group.Key, group => (long)group.Count());
    }
}
