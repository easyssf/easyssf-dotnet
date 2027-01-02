using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// <see cref="ISsfOutboxStore"/> on a database, the table <c>EASYSSF_OUTBOX</c>: the SETs that wait
/// for delivery and what became of them, so that they survive a restart and several nodes deliver
/// from one outbox.
/// <para>
/// A transactional outbox: with an <see cref="ISsfDbOperations"/> that is bound to the transaction
/// of the application, a SET is queued in the transaction of what caused it, seen by nobody before
/// the commit and gone after a rollback. The transmitter does not see such a transaction; the
/// application calls <c>SsfTransmitter.WakeUp()</c> once it has committed, or the SET goes out
/// with the next look through the outbox.
/// </para>
/// <para>
/// Several nodes: <see cref="ClaimDueAsync"/> hands a SET to one node at a time. A node claims the rows
/// it was handed for <see cref="ClaimLease"/>; a node that dies with a claim leaves the SET to the
/// others once the lease is over, so a SET may be pushed twice, and a receiver knows it by its
/// <c>jti</c>.
/// </para>
/// </summary>
public sealed class DbSsfOutboxStore : ISsfOutboxStore
{
    private const string PushKind = SsfOutboxKinds.Push;

    private const string PollKind = SsfOutboxKinds.Poll;

    private static readonly string[] Kinds = [PushKind, PollKind];

    private const int MaxErrorLength = 2048;

    private static long _sequence;

    private readonly ISsfDbOperations _db;

    private readonly string _issuer;

    private readonly string _issuerKey;

    private readonly string _tablePrefix;

    private SsfTransmitterDbStatements? _statements;

    private readonly TimeProvider _timeProvider;

    /// <param name="db">runs the statements; one that is bound to a transaction of the application makes a SET part of it</param>
    /// <param name="issuer">the issuer of the transmitter the SETs are of</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="timeProvider">the clock claims are made by, the system clock if <see langword="null"/></param>
    public DbSsfOutboxStore(ISsfDbOperations db, string issuer, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        _db = db;
        _issuer = issuer;
        _issuerKey = DbSsfKeys.OfText(issuer);
        // refused here if it is no part of a name
        _ = DbSsfTransmitterSchema.Table(tablePrefix, "OUTBOX");
        _tablePrefix = tablePrefix;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <param name="db">runs the statements; one that is bound to a transaction of the application makes a SET part of it</param>
    /// <param name="issuer">the issuer of the transmitter the SETs are of</param>
    /// <param name="statements">the SQL the store runs, in the place of the statements of the library for the database</param>
    /// <param name="timeProvider">the clock claims are made by, the system clock if <see langword="null"/></param>
    public DbSsfOutboxStore(ISsfDbOperations db, string issuer, SsfTransmitterDbStatements statements, TimeProvider? timeProvider = null)
        : this(db, issuer, (statements ?? throw new ArgumentNullException(nameof(statements))).TablePrefix, timeProvider)
    {
        _statements = statements;
    }

    private async ValueTask<SsfTransmitterDbStatements> StatementsAsync(CancellationToken cancellationToken)
    {
        // those of the database the store is on, asked once
        return _statements ??= await SsfTransmitterDbStatements.OfAsync(_db, _tablePrefix, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How long a node keeps the SETs it was handed for itself. Longer than a look through the
    /// outbox takes: a batch of pushes with their timeouts.
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(5);

    private string DedupKey(string streamId, string jti)
    {
        return DbSsfKeys.Of(_issuer, streamId, jti);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // as every store: a kind the database may take for another is not kept
        SsfOutboxKinds.Require(entry.Kind, nameof(entry));
        long created = entry.CreatedAt.ToUnixTimeMilliseconds();
        // ordered by the time and, within a millisecond, by the order of this node
        string id = created.ToString("x12", CultureInfo.InvariantCulture) + "-" + (Interlocked.Increment(ref _sequence) & 0xFFFFFFFF).ToString("x8", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..14];
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // no row for a SET the stream has, whether the database says so or refuses the statement
            return await _db.UpdateAsync(statements.OutboxInsert(entry.SettledAt is not null),
                WithTime(
                [
                    id, Kind(entry), _issuerKey, _issuer, DbSsfKeys.OfText(entry.StreamId), entry.StreamId, DedupKey(entry.StreamId, entry.Jti), entry.Jti,
                    entry.EventType, Status(entry.Status), entry.Set, Metadata(entry), entry.Attempts, entry.NextAttemptAt.ToUnixTimeMilliseconds(),
                    Error(entry.LastError), entry.DeadLetterCause?.Value(), created,
                ], entry.SettledAt), cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (SsfDbDuplicateKeyException)
        {
            // the stream has a SET with that jti, which is kept
            return false;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return (await _db.QueryAsync(statements.OutboxSelectByDedupKey, 1, reader => reader.GetInt32(0), [DedupKey(streamId, jti)],
            cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    /// <summary>
    /// The most streams a claim leaves out by name: each is a parameter of the statement.
    /// </summary>
    public const int MaxExceptStreams = 500;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptOwners = null,
            CancellationToken cancellationToken = default)
    {
        SsfOutboxKinds.Require(kind, nameof(kind));
        if (limit <= 0)
        {
            return [];
        }
        // claims are made by the clock of the store: the caller's may be one a test moves
        long due = now.ToUnixTimeMilliseconds();
        long clock = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        long until = clock + (long)ClaimLease.TotalMilliseconds;
        string pending = Status(SsfOutboxStatus.Pending);
        string token = Guid.NewGuid().ToString();
        object?[] except = [.. (exceptOwners ?? []).Distinct(StringComparer.Ordinal).Take(MaxExceptStreams).Select(streamId => (object?)DbSsfKeys.OfText(streamId))];
        object?[] heads = [kind, pending, due, _issuerKey, clock, .. except, clock, due];
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        if (limit < int.MaxValue && statements.OutboxClaimHeads(except.Length, limit) is { } claimHeads)
        {
            // in one statement, which passes over what another node is taking right now
            if (await UpdateAsync(claimHeads, [token, until, .. heads], cancellationToken).ConfigureAwait(false) == 0)
            {
                return [];
            }
        }
        else
        {
            IReadOnlyList<string> candidates = await _db.QueryAsync(statements.OutboxSelectHeads(except.Length), (limit == int.MaxValue) ? 0 : limit,
                reader => reader.GetString(0), heads, cancellationToken).ConfigureAwait(false);
            int claimed = 0;
            foreach (string id in candidates)
            {
                // one node gets the row: the others find it claimed
                claimed += await UpdateAsync(statements.OutboxClaim, [token, until, id, kind, pending, due, clock], cancellationToken).ConfigureAwait(false);
            }
            if (claimed == 0)
            {
                return [];
            }
        }
        IReadOnlyList<SsfOutboxEntry> taken = await _db.QueryAsync(statements.OutboxSelectClaimedBy, reader => Read(reader, 0) with { ClaimToken = token },
            [token, until, _issuerKey], cancellationToken).ConfigureAwait(false);
        return await WithoutOwnersClaimedElsewhereAsync(statements, kind, token, taken, clock, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives back what was claimed of an owner another claim has taken an entry of at the same
    /// time. Two claims can take different entries of one owner when an entry that was put off
    /// becomes due between their reads: each saw another oldest entry, and neither saw the claim
    /// of the other. So a claim looks again once its own is stored. Of two claims at least the one
    /// that was stored later sees the other, and whoever sees another one yields; if both do, the
    /// owner waits for the next claim, where its oldest due entry is the only one that can be
    /// taken.
    /// </summary>
    private async ValueTask<IReadOnlyList<SsfOutboxEntry>> WithoutOwnersClaimedElsewhereAsync(SsfTransmitterDbStatements statements, string kind, string token,
            IReadOnlyList<SsfOutboxEntry> claimed, long now, CancellationToken cancellationToken)
    {
        if (claimed.Count == 0)
        {
            return claimed;
        }
        HashSet<string> busy;
        try
        {
            busy = [.. await _db.QueryAsync(statements.OutboxSelectBusyOwners, reader => reader.GetString(0),
                [kind, Status(SsfOutboxStatus.Pending), _issuerKey, token, now], cancellationToken).ConfigureAwait(false)];
        }
        catch (SsfDbException)
        {
            // not known who else has claimed: nothing of this claim is delivered, and what it
            // took is given back for the next look
            foreach (string owner in claimed.Select(entry => entry.StreamId).Distinct(StringComparer.Ordinal))
            {
                await UpdateAsync(statements.OutboxReleaseClaim, [token, _issuerKey, DbSsfKeys.OfText(owner)], cancellationToken).ConfigureAwait(false);
            }
            return [];
        }
        if (busy.Count == 0)
        {
            return claimed;
        }
        List<SsfOutboxEntry> kept = [];
        foreach (SsfOutboxEntry entry in claimed)
        {
            string ownerKey = DbSsfKeys.OfText(entry.StreamId);
            if (busy.Contains(ownerKey))
            {
                await UpdateAsync(statements.OutboxReleaseClaim, [token, _issuerKey, ownerKey], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                kept.Add(entry);
            }
        }
        return kept;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.QueryAsync(statements.OutboxSelectWaiting, (limit == int.MaxValue) ? 0 : limit, reader => Read(reader, 0),
            [_issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> PendingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.QueryAsync(statements.OutboxSelectPending, (limit == int.MaxValue) ? 0 : limit, reader => Read(reader, 0),
            [_issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // as when it was queued: no kind the database may take for another, however the entry was made
        SsfOutboxKinds.Require(entry.Kind, nameof(entry));
        // what became of it, and it is nobody's any more
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        object?[] written =
        [
            .. WithTime(
            [
                Kind(entry), Status(entry.Status), entry.Attempts, entry.NextAttemptAt.ToUnixTimeMilliseconds(), Error(entry.LastError),
                entry.DeadLetterCause?.Value(), Metadata(entry),
            ], entry.SettledAt),
            DedupKey(entry.StreamId, entry.Jti),
        ];
        if (entry.ClaimToken is { } token)
        {
            // of a node that claimed it: only while the claim is that node's, or a node whose
            // claim ended while it pushed would undo what the next one made of the SET
            return await UpdateAsync(statements.OutboxSettle(entry.SettledAt is not null), [.. written, token, Status(SsfOutboxStatus.Pending)],
                cancellationToken).ConfigureAwait(false) > 0;
        }
        return await UpdateAsync(statements.OutboxUpdate(entry.SettledAt is not null), written, cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(statements.OutboxDelete, [DedupKey(streamId, jti)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(statements.OutboxRetarget,
            [
                pushed ? PushKind : PollKind, _issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held),
                // a claim is told by the clock of the store, as it was made
                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            ], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default)
    {
        return ChangeAsync(streamId, SsfOutboxStatus.Pending, SsfOutboxStatus.Held, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default)
    {
        return ChangeAsync(streamId, SsfOutboxStatus.Held, SsfOutboxStatus.Pending, cancellationToken);
    }

    /// <summary>
    /// The events about a stream are told by their type, which is a column: the stream updated
    /// event is the one that goes out whatever the status is (SSF 1.0, section 8.1.5).
    /// </summary>
    private async ValueTask ChangeAsync(string streamId, SsfOutboxStatus from, SsfOutboxStatus to, CancellationToken cancellationToken)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(statements.OutboxChangeStatus,
            [
                Status(to), _issuerKey, DbSsfKeys.OfText(streamId), Status(from), SsfEventTypes.SsfStreamUpdated,
                // a claim is told by the clock of the store, as it was made
                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            ], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        if (everything)
        {
            await UpdateAsync(statements.OutboxDeleteOfStream, [_issuerKey, DbSsfKeys.OfText(streamId)], cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        await UpdateAsync(statements.OutboxDeleteWaitingOfStream,
            [_issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held), SsfEventTypes.SsfStreamUpdated], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default)
    {
        SsfOutboxKinds.Require(kind, nameof(kind));
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(statements.OutboxPurge, [kind, _issuerKey, Status(SsfOutboxStatus.Delivered), deliveredBefore.ToUnixTimeMilliseconds()],
            cancellationToken).ConfigureAwait(false);
        await UpdateAsync(statements.OutboxPurge, [kind, _issuerKey, Status(SsfOutboxStatus.Dead), deadBefore.ToUnixTimeMilliseconds()],
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.QueryAsync(statements.OutboxSelectAll, reader => Read(reader, 0), [_issuerKey], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<string>> HeldStreamsAsync(CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        HashSet<string> streams = new(StringComparer.Ordinal);
        // each kind by itself, which is what the indexes of the outbox begin with
        foreach (string kind in Kinds)
        {
            streams.UnionWith(await _db.QueryAsync(statements.OutboxSelectHeldStreams, reader => reader.GetString(0),
                [kind, Status(SsfOutboxStatus.Held), _issuerKey], cancellationToken).ConfigureAwait(false));
        }
        return [.. streams];
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> GiveUpWaitingAsync(string kind, DateTimeOffset createdBefore, DateTimeOffset now, string reason,
        CancellationToken cancellationToken = default)
    {
        SsfOutboxKinds.Require(kind, nameof(kind));
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        // a claim is told by the clock of the store, as it was made
        long clock = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        List<SsfOutboxEntry> givenUp = [];
        string cause = SsfOutboxDeadLetterCause.PendingMaxAge.Value();
        {
            foreach (SsfOutboxStatus waiting in new[] { SsfOutboxStatus.Pending, SsfOutboxStatus.Held })
            {
                // found first and given up one by one: few wait that long, and an update that looks
                // for them would wait for an entry a transaction of the application has not committed
                foreach ((string id, SsfOutboxEntry entry) in await _db.QueryAsync(statements.OutboxSelectWaitingTooLong, reader => (reader.GetString(0), Read(reader, 1)),
                    [kind, Status(waiting), _issuerKey, createdBefore.ToUnixTimeMilliseconds(), clock], cancellationToken).ConfigureAwait(false))
                {
                    if (await UpdateAsync(statements.OutboxGiveUpWaiting,
                        [Status(SsfOutboxStatus.Dead), Error(reason), cause, now.ToUnixTimeMilliseconds(), id, Status(waiting), clock], cancellationToken)
                        .ConfigureAwait(false) > 0)
                    {
                        givenUp.Add(entry with
                        {
                            Status = SsfOutboxStatus.Dead,
                            LastError = Error(reason),
                            SettledAt = now,
                            DeadLetterCause = SsfOutboxDeadLetterCause.PendingMaxAge,
                        });
                    }
                }
            }
        }
        return givenUp;
    }

    /// <inheritdoc/>
    public async ValueTask<SsfOutboxEntry?> FindAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(jti);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        // compared here as well: the key is a hash, and the row says what it is of
        return (await _db.QueryAsync(statements.OutboxSelectOne, reader => Read(reader, 0), [DedupKey(streamId, jti)], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(entry => entry.StreamId == streamId && entry.Jti == jti);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> FindByStatusAsync(SsfOutboxStatus status, int limit, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.QueryAsync(statements.OutboxSelectByStatus, (limit == int.MaxValue) ? 0 : limit, reader => Read(reader, 0),
            [_issuerKey, Status(status)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long>> CountAsync(CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<(bool Pushed, SsfOutboxStatus Status), long> counts = [];
        foreach (string kind in Kinds)
        {
            foreach ((string status, long count) in await _db.QueryAsync(statements.OutboxCount,
                reader => (reader.GetString(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)), [kind, _issuerKey], cancellationToken)
                .ConfigureAwait(false))
            {
                (bool, SsfOutboxStatus) key = (kind == PushKind, Status(status));
                counts[key] = counts.GetValueOrDefault(key) + count;
            }
        }
        return counts;
    }

    private static SsfOutboxEntry Read(DbDataReader reader, int at)
    {
        string kind = reader.GetString(at + 11);
        string? text = reader.IsDBNull(at + 4) ? null : reader.GetString(at + 4);
        bool set = SsfOutboxKinds.IsSet(kind);
        // of a SET the store wrote it; of an entry of the application it is the application's text
        JsonElement metadata = (set && text is not null) ? SsfJson.Parse(text) : SsfJson.EmptyObject;
        SsfOutboxEntry entry = new(reader.GetString(at), reader.GetString(at + 1), reader.GetString(at + 2), reader.GetString(at + 3),
            metadata.Member("about_stream") is { ValueKind: JsonValueKind.True },
            (metadata.Member("generation") is { ValueKind: JsonValueKind.Number } generation && generation.TryGetInt64(out long value)) ? value : 0,
            Status(reader.GetString(at + 5)), reader.GetInt32(at + 6), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 7)),
            reader.IsDBNull(at + 8) ? null : reader.GetString(at + 8), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 9)),
            reader.IsDBNull(at + 10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 10)), kind == PushKind,
            // as the Java library keeps it: the headers a tracer handed over, of which this one reads the two of W3C Trace Context
            (metadata.Member("trace") is { ValueKind: JsonValueKind.Object } trace && trace.StringMember("traceparent") is { Length: > 0 } traceParent)
                ? new SsfTraceContext(traceParent, trace.StringMember("tracestate")) : null)
        {
            DeadLetterCause = reader.IsDBNull(at + 12) ? null : SsfOutboxDeadLetterCauses.From(reader.GetString(at + 12)),
        };
        return set ? entry : entry with { Kind = kind, Metadata = text };
    }

    /// <summary>
    /// Runs a statement of the store, again if the database ended it to break a deadlock: it
    /// undid that one statement, and running it again is what it asks for. The statements of two
    /// nodes that look through the outbox at the same moment can wait for each other where a
    /// database locks the rows a statement reads (seen on MySQL). Not in a transaction of the
    /// caller, which a deadlock ends: that is the caller's to run again. A SET is queued without
    /// this for the same reason.
    /// </summary>
    private async ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await _db.UpdateAsync(sql, args, cancellationToken).ConfigureAwait(false);
            }
            catch (SsfDbException ex) when (ex is not SsfDbDuplicateKeyException && attempt < DeadlockAttempts && IsDeadlock(ex)
                && System.Transactions.Transaction.Current is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds((10 * attempt) + Random.Shared.Next(20)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// How often a statement is run that the database ended to break a deadlock.
    /// </summary>
    private const int DeadlockAttempts = 5;

    /// <summary>
    /// SQLSTATE class 40 is a transaction that was rolled back, 40001 because of a deadlock or a
    /// serialization failure (ISO/IEC 9075, MySQL, MariaDB, PostgreSQL, SQL Server); Oracle
    /// reports ORA-00060 under 61000.
    /// </summary>
    private static bool IsDeadlock(SsfDbException ex)
    {
        if (ex.SqlState is { } state)
        {
            return state.StartsWith("40", StringComparison.Ordinal) || state == "61000";
        }
        // operations of the application that do not pass the state on
        return ex.Message.Contains("deadlock", StringComparison.OrdinalIgnoreCase);
    }

    private static object?[] WithTime(object?[] args, DateTimeOffset? time)
    {
        return (time is { } value) ? [.. args, value.ToUnixTimeMilliseconds()] : args;
    }

    private static string Kind(SsfOutboxEntry entry)
    {
        return entry.Kind;
    }

    private static string? Metadata(SsfOutboxEntry entry)
    {
        if (!entry.IsSet)
        {
            // of the application, as it is
            return entry.Metadata;
        }
        JsonObject metadata = new() { ["generation"] = entry.Generation, ["about_stream"] = entry.AboutStream };
        if (entry.Trace is { } trace)
        {
            JsonObject carried = new() { ["traceparent"] = trace.TraceParent };
            if (trace.TraceState is not null)
            {
                carried["tracestate"] = trace.TraceState;
            }
            metadata["trace"] = carried;
        }
        return metadata.ToJsonString();
    }

    private static string Status(SsfOutboxStatus status)
    {
        return status switch
        {
            SsfOutboxStatus.Pending => "PENDING",
            SsfOutboxStatus.Held => "HELD",
            SsfOutboxStatus.Delivered => "DELIVERED",
            _ => "DEAD",
        };
    }

    private static SsfOutboxStatus Status(string status)
    {
        return status switch
        {
            "PENDING" => SsfOutboxStatus.Pending,
            "HELD" => SsfOutboxStatus.Held,
            "DELIVERED" => SsfOutboxStatus.Delivered,
            _ => SsfOutboxStatus.Dead,
        };
    }

    /// <summary>
    /// An error as the column takes it: text a database keeps, and no longer than it is wide.
    /// </summary>
    private static string? Error(string? error)
    {
        string? storable = SsfUnicode.Storable(error);
        if (storable is null || storable.Length <= MaxErrorLength)
        {
            return storable;
        }
        // not in the middle of a pair
        return storable[..(char.IsHighSurrogate(storable[MaxErrorLength - 1]) ? MaxErrorLength - 1 : MaxErrorLength)];
    }
}
