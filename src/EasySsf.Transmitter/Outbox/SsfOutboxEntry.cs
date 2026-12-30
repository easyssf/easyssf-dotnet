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
/// whether the event is about the stream itself, the stream updated event: it goes out whatever
/// the status of the stream is, and is neither held nor dropped with the others (SSF 1.0,
/// section 8.1.5)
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
public sealed record SsfOutboxEntry(string StreamId, string Jti, string Set, string EventType, bool AboutStream, long Generation,
        SsfOutboxStatus Status, int Attempts, DateTimeOffset NextAttemptAt, string? LastError, DateTimeOffset CreatedAt, DateTimeOffset? SettledAt,
        bool Pushed = false);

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
    /// The pending SETs that are pushed and whose push is due, oldest first. What waits for a poll
    /// is not among them: it would take the places of a batch and never leave them. A store that
    /// several nodes share hands a SET to one of them at a time.
    /// </summary>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The SETs of a stream that wait, pending and held, oldest first.
    /// </summary>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes an entry back, in place of the one with its stream and <c>jti</c>; does nothing if
    /// that one is gone.
    /// </summary>
    ValueTask UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default);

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
    /// How many entries there are of each kind of delivery in each status, for the metrics. By
    /// default counted from <see cref="ListAsync"/>; a store on a database asks it to count.
    /// </summary>
    async ValueTask<IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long>> CountAsync(CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).GroupBy(entry => (entry.Pushed, entry.Status))
            .ToDictionary(group => group.Key, group => (long)group.Count());
    }
}
