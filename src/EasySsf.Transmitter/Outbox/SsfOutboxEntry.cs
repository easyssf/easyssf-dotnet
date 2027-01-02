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
/// The kinds of entries the transmitter writes into the outbox. A kind names who delivers an
/// entry; an application that keeps entries of its own in the same outbox gives them a kind of
/// its own (<see cref="SsfOutboxEntry.Of"/>), which a drainer with a handler of that kind delivers.
/// </summary>
public static class SsfOutboxKinds
{
    /// <summary>
    /// A SET that is pushed to its receiver (RFC 8935).
    /// </summary>
    public const string Push = "SET_PUSH";

    /// <summary>
    /// A SET its receiver fetches (RFC 8936).
    /// </summary>
    public const string Poll = "SET_POLL";

    /// <summary>
    /// The longest name of a kind, which is what the column of a store on a database keeps.
    /// </summary>
    public const int MaxLength = 64;

    /// <summary>
    /// Whether entries of the kind are SETs of a stream, pushed or polled, and none of an
    /// application.
    /// </summary>
    public static bool IsSet(string kind)
    {
        return kind is Push or Poll;
    }

    /// <summary>
    /// Whether a name is one for a kind of the application as the outbox keeps it: one to
    /// <see cref="MaxLength"/> lower case letters of ASCII, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>, and no way of writing one of the kinds of the SETs in lower case. What
    /// <see cref="Of"/> returns for a kind of the application.
    /// </summary>
    public static bool IsApplicationKind(string? kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > MaxLength)
        {
            return false;
        }
        foreach (char character in kind)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-'))
            {
                return false;
            }
        }
        return !kind.Equals(Push, StringComparison.OrdinalIgnoreCase) && !kind.Equals(Poll, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A kind as the outbox keeps it. Whether <c>APP-MAIL</c> and <c>app-mail</c> are one kind or
    /// two is otherwise up to where the outbox is kept: one to a database that compares text
    /// without regard to case, as MySQL, MariaDB and SQL Server do unless told otherwise, and two
    /// to one that does not, and in memory. They are one everywhere: a kind of the application is
    /// kept in lower case, and a kind of the SETs as <see cref="Push"/> and <see cref="Poll"/>
    /// have it. Everything that takes a kind goes through here, so that a kind may be written
    /// either way.
    /// <para>
    /// A database may overlook more than case, accents and trailing spaces for instance, so a
    /// kind of the application is letters of ASCII, digits, <c>.</c>, <c>_</c> and <c>-</c>,
    /// <see cref="MaxLength"/> at most (<see cref="IsApplicationKind"/>): no two kinds that are
    /// taken differ in what a database may overlook.
    /// </para>
    /// </summary>
    /// <param name="kind">the kind as somebody wrote it</param>
    /// <returns>the kind as the outbox keeps it</returns>
    /// <exception cref="ArgumentException">for a kind that is empty, or has another character or more than <see cref="MaxLength"/></exception>
    public static string Of(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return Known(kind) ?? throw new ArgumentException("A kind of the application is letters of ASCII, digits, '.', '_' and '-', " + MaxLength
            + " at most", nameof(kind));
    }

    /// <summary>
    /// An entry as a store keeps it: under its kind as <see cref="Of"/> has it. What a store is
    /// given to queue or to write back goes through here.
    /// </summary>
    /// <exception cref="ArgumentException">for an entry of what is no kind</exception>
    public static SsfOutboxEntry Kept(SsfOutboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string kind = Of(entry.Kind);
        return (kind == entry.Kind) ? entry : entry with { Kind = kind };
    }

    /// <summary>
    /// The kind as the outbox keeps it, <see langword="null"/> for what is no kind.
    /// </summary>
    internal static string? Known(string kind)
    {
        if (kind.Equals(Push, StringComparison.OrdinalIgnoreCase))
        {
            return Push;
        }
        if (kind.Equals(Poll, StringComparison.OrdinalIgnoreCase))
        {
            return Poll;
        }
        if (kind.Length > MaxLength)
        {
            return null;
        }
        // of ASCII only: what is no letter of it stays, and is refused
        string lower = kind.ToLowerInvariant();
        return IsApplicationKind(lower) ? lower : null;
    }
}

/// <summary>
/// An entry of the outbox and what became of it: a signed SET of a stream, or an entry of a kind
/// of the application (<see cref="Of"/>). The members are named for a SET, which is what the
/// transmitter queues; <see cref="Kind"/>, <see cref="Owner"/>, <see cref="CorrelationId"/>,
/// <see cref="Type"/> and <see cref="Payload"/> are what they are for an entry of any kind.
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
    private readonly string? _kind;

    /// <summary>
    /// The kind of the entry, which names who delivers it: <see cref="SsfOutboxKinds.Push"/> or
    /// <see cref="SsfOutboxKinds.Poll"/> for a SET, as <see cref="Pushed"/> says, or the kind of
    /// an application, in lower case however it was written (<see cref="SsfOutboxKinds.Of"/>).
    /// </summary>
    public string Kind
    {
        get => _kind ?? (Pushed ? SsfOutboxKinds.Push : SsfOutboxKinds.Poll);
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (value.Length > SsfOutboxKinds.MaxLength)
            {
                throw new ArgumentException("A kind has " + SsfOutboxKinds.MaxLength + " characters at most", nameof(value));
            }
            // as the outbox keeps it, however it is written; what is no kind stays as it is, for
            // an entry that is read from a table, and no store takes it
            string kind = SsfOutboxKinds.Known(value) ?? value;
            // a SET says how it is delivered with Pushed, so that the two cannot disagree
            _kind = SsfOutboxKinds.IsSet(kind) ? null : kind;
            if (kind == SsfOutboxKinds.Push)
            {
                Pushed = true;
            }
            else if (kind == SsfOutboxKinds.Poll)
            {
                Pushed = false;
            }
        }
    }

    /// <summary>
    /// Whether the entry is a SET of a stream, and none of an application.
    /// </summary>
    public bool IsSet => _kind is null;

    /// <summary>
    /// Whose entry it is, the destination entries of its kind go to: the stream of a SET. The
    /// entries of one owner are delivered in the order they were queued and by one node at a time.
    /// </summary>
    public string Owner => StreamId;

    /// <summary>
    /// What tells the entry from the others of its owner, whatever their kind: the <c>jti</c> of
    /// a SET. An entry is queued once under it.
    /// </summary>
    public string CorrelationId => Jti;

    /// <summary>
    /// The type of the entry: the event type of a SET, or whatever the application tells its
    /// entries apart by.
    /// </summary>
    public string Type => EventType;

    /// <summary>
    /// What is delivered: the SET, or the payload of the application. It may hold personal data
    /// and is left out of <see cref="ToString"/>.
    /// </summary>
    public string Payload => Set;

    /// <summary>
    /// What an application keeps with an entry of its own besides the payload, as text;
    /// <see langword="null"/> for none, and for a SET, which has <see cref="AboutStream"/>,
    /// <see cref="Generation"/> and <see cref="Trace"/> instead.
    /// </summary>
    public string? Metadata { get; init; }

    /// <summary>
    /// An entry of a kind of the application, pending and due at once.
    /// </summary>
    /// <param name="kind">
    /// the kind, which a handler of the application delivers: none of the kinds of the SETs. It
    /// is kept in lower case, see <see cref="SsfOutboxKinds.Of"/>
    /// </param>
    /// <param name="owner">whose entry it is: the destination, whose entries are delivered in the order they were queued</param>
    /// <param name="correlationId">what tells the entry from the others of its owner; an owner has one entry under it</param>
    /// <param name="type">the type of the entry</param>
    /// <param name="payload">what is delivered</param>
    /// <param name="now">when it is queued</param>
    /// <param name="metadata">what else is kept with it, may be <see langword="null"/></param>
    /// <exception cref="ArgumentException">for a kind of the SETs of the transmitter, which are queued by a publication only</exception>
    public static SsfOutboxEntry Of(string kind, string owner, string correlationId, string type, string payload, DateTimeOffset now, string? metadata = null)
    {
        kind = SsfOutboxKinds.Of(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(payload);
        if (SsfOutboxKinds.IsSet(kind))
        {
            throw new ArgumentException("An entry of the application has a kind of its own: " + kind + " is one of the SETs of the transmitter", nameof(kind));
        }
        return new SsfOutboxEntry(owner, correlationId, payload, type, false, 0, SsfOutboxStatus.Pending, 0, now, null, now, null)
        {
            Kind = kind,
            Metadata = metadata,
        };
    }

    /// <summary>
    /// The claim the entry was handed out under by <see cref="ISsfOutboxStore.ClaimDueAsync"/> of a store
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
        if (!IsSet)
        {
            return "SsfOutboxEntry[" + Kind + ", owner " + Owner + ", " + CorrelationId + ", " + Type + ", " + Status + ", "
                + Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " attempt(s)" + ((LastError is null) ? "" : ", " + LastError) + "]";
        }
        return "SsfOutboxEntry[stream " + StreamId + ", jti " + Jti + ", " + SsfEventTypes.AliasOf(EventType) + ", " + (Pushed ? "push" : "poll") + ", " + Status
            + ", " + Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " attempt(s)" + ((LastError is null) ? "" : ", " + LastError) + "]";
    }
}

/// <summary>
/// The entries that wait for delivery and what became of them: the SETs of the streams of a
/// transmitter, and the entries of the kinds of an application. In memory by default;
/// <c>EasySsf.Transmitter.Data</c> has a store on a database, a transactional outbox.
/// <para>
/// A store is one transmitter's. An entry is known by its owner and its correlation identifier,
/// whatever its kind: the members that take a stream and a <c>jti</c> find an entry of the
/// application by its owner and its correlation identifier as well. The members that are about
/// what waits for a stream (<see cref="WaitingAsync"/>, <see cref="PendingAsync"/>,
/// <see cref="RetargetAsync"/>, <see cref="HoldAsync"/>, <see cref="ReleaseAsync"/>,
/// <see cref="DiscardAsync"/>, <see cref="HeldStreamsAsync"/>) and the ones for whoever operates
/// the transmitter (<see cref="FindByStatusAsync"/>, <see cref="CountAsync"/>) are about SETs
/// only, and never touch an entry of another kind.
/// </para>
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
    /// Of every owner the oldest pending entry of a kind that is due, the oldest of them first:
    /// the entries of an owner, the SETs of a stream, go out in the order they were queued, one
    /// after another. An entry that waits for its next attempt holds up nobody, so what was
    /// queued after it and is due is the oldest then.
    /// <para>
    /// A store that several nodes share hands an entry to one of them at a time, for a while, and
    /// says so on the entry (<see cref="SsfOutboxEntry.ClaimToken"/>). It hands out nothing of an
    /// owner of which an entry is with a node: an owner is with one node at a time, and its
    /// entries keep their order whichever node delivers them.
    /// </para>
    /// </summary>
    /// <param name="kind">the kind of the entries, <see cref="SsfOutboxKinds.Push"/> for the SETs that are pushed</param>
    /// <param name="now">the time a delivery is due by</param>
    /// <param name="limit">how many entries to hand out at most, each of another owner</param>
    /// <param name="exceptOwners">owners to hand out nothing of: the ones a look through the outbox has tried in vain; none if <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptOwners = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The SETs of a stream that wait, pending and held, oldest first.
    /// </summary>
    ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The pending SETs of a stream, oldest first, without those that are held and without what
    /// a node holds right now, for which a push is under way: what a poll hands
    /// out, which asks for as many as it answers with and one more. By default taken from
    /// <see cref="WaitingAsync"/>, which reads all that waits; a store reads no more than is asked for.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="limit">how many entries to return at most</param>
    /// <param name="cancellationToken">cancels the call</param>
    async ValueTask<IReadOnlyList<SsfOutboxEntry>> PendingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        return (await WaitingAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false))
            .Where(entry => entry.IsSet && entry.Status == SsfOutboxStatus.Pending).Take(limit).ToArray();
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
    /// An entry a look holds stays pending and that look's, as for <see cref="RetargetAsync"/>:
    /// a push that is under way is recorded when it is over, and the SET is not pushed again when
    /// the stream is enabled. If the push fails, the attempt counts as any other: the SET is held
    /// with the next look at it, for as long as the stream is paused, or given up if that was its
    /// last attempt.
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
    /// Removes the entries of a kind that were settled longer ago than they are kept.
    /// </summary>
    /// <param name="kind">the kind of the entries</param>
    /// <param name="deliveredBefore">delivered entries that were settled before this go</param>
    /// <param name="deadBefore">entries that were given up and settled before this go</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default);

    /// <summary>
    /// All entries of every kind, for tests and for the members a store does not have a better
    /// answer to.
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
            .Where(entry => entry.IsSet && entry.Status == SsfOutboxStatus.Held).Select(entry => entry.StreamId)
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Gives up the entries of a kind that waited too long: pending or held, and queued before a
    /// time. By default one entry after another; a store on a database leaves alone what a node
    /// holds right now.
    /// </summary>
    /// <param name="kind">the kind of the entries</param>
    /// <param name="createdBefore">what was queued before this is given up</param>
    /// <param name="now">when it is given up</param>
    /// <param name="reason">why, kept as the last error of each entry; no secrets</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the entries that were given up, as they are now</returns>
    async ValueTask<IReadOnlyList<SsfOutboxEntry>> GiveUpWaitingAsync(string kind, DateTimeOffset createdBefore, DateTimeOffset now, string reason,
        CancellationToken cancellationToken = default)
    {
        List<SsfOutboxEntry> givenUp = [];
        foreach (SsfOutboxEntry entry in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (entry.Kind == kind && entry.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held && entry.CreatedAt < createdBefore)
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
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).Where(entry => entry.IsSet && entry.Status == status).Take(limit).ToArray();
    }

    /// <summary>
    /// How many entries there are of each kind of delivery in each status, for the metrics. By
    /// default counted from <see cref="ListAsync"/>; a store on a database asks it to count.
    /// </summary>
    async ValueTask<IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long>> CountAsync(CancellationToken cancellationToken = default)
    {
        return (await ListAsync(cancellationToken).ConfigureAwait(false)).Where(entry => entry.IsSet).GroupBy(entry => (entry.Pushed, entry.Status))
            .ToDictionary(group => group.Key, group => (long)group.Count());
    }
}

/// <summary>
/// What is asked of an outbox in the words of the SETs.
/// </summary>
public static class SsfOutboxStoreExtensions
{
    /// <summary>
    /// Of every stream the oldest pending SET that is pushed and whose push is due:
    /// <see cref="ISsfOutboxStore.ClaimDueAsync"/> for <see cref="SsfOutboxKinds.Push"/>. What
    /// waits for a poll is not among them.
    /// </summary>
    /// <param name="store">the outbox</param>
    /// <param name="now">the time a push is due by</param>
    /// <param name="limit">how many SETs to hand out at most, each of another stream</param>
    /// <param name="exceptStreams">streams to hand out nothing of; none if <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    public static ValueTask<IReadOnlyList<SsfOutboxEntry>> DueAsync(this ISsfOutboxStore store, DateTimeOffset now, int limit,
        IReadOnlyCollection<string>? exceptStreams = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.ClaimDueAsync(SsfOutboxKinds.Push, now, limit, exceptStreams, cancellationToken);
    }
}
