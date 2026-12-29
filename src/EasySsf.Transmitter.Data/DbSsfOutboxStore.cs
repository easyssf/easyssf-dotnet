using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Data;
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
/// Several nodes: <see cref="DueAsync"/> hands a SET to one node at a time. A node claims the rows
/// it was handed for <see cref="ClaimLease"/>; a node that dies with a claim leaves the SET to the
/// others once the lease is over, so a SET may be pushed twice, and a receiver knows it by its
/// <c>jti</c>.
/// </para>
/// </summary>
public sealed class DbSsfOutboxStore : ISsfOutboxStore
{
    private const string Columns = "OWNER_NAME, CORRELATION_ID, PAYLOAD, ENTRY_TYPE, METADATA, STATUS, ATTEMPTS, NEXT_ATTEMPT_AT, LAST_ERROR, CREATED_AT, SETTLED_AT, KIND";

    private const string PushKind = "SET_PUSH";

    private const string PollKind = "SET_POLL";

    private const int MaxErrorLength = 2048;

    private static long _sequence;

    private readonly ISsfDbOperations _db;

    private readonly string _issuer;

    private readonly string _issuerKey;

    private readonly string _table;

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
        _table = DbSsfTransmitterSchema.Table(tablePrefix, "OUTBOX");
        _timeProvider = timeProvider ?? TimeProvider.System;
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
        long created = entry.CreatedAt.ToUnixTimeMilliseconds();
        // ordered by the time and, within a millisecond, by the order of this node
        string id = created.ToString("x12", CultureInfo.InvariantCulture) + "-" + (Interlocked.Increment(ref _sequence) & 0xFFFFFFFF).ToString("x8", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..14];
        try
        {
            // a time that is not known is written as NULL in the statement: as a parameter it has no
            // type, which PostgreSQL does not take for a number
            await _db.UpdateAsync($"INSERT INTO {_table} (ID, KIND, ISSUER_KEY, ISSUER, OWNER_KEY, OWNER_NAME, DEDUP_KEY, CORRELATION_ID, ENTRY_TYPE, STATUS, PAYLOAD,"
                + " METADATA, ATTEMPTS, NEXT_ATTEMPT_AT, LAST_ERROR, CREATED_AT, SETTLED_AT) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, "
                + ((entry.SettledAt is null) ? "NULL" : "?") + ")",
                WithTime(
                [
                    id, Kind(entry), _issuerKey, _issuer, DbSsfKeys.OfText(entry.StreamId), entry.StreamId, DedupKey(entry.StreamId, entry.Jti), entry.Jti,
                    entry.EventType, Status(entry.Status), entry.Set, Metadata(entry), entry.Attempts, entry.NextAttemptAt.ToUnixTimeMilliseconds(),
                    Error(entry.LastError), created,
                ], entry.SettledAt), cancellationToken).ConfigureAwait(false);
            return true;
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
        return (await _db.QueryAsync($"SELECT ATTEMPTS FROM {_table} WHERE DEDUP_KEY = ?", 1, reader => reader.GetInt32(0), [DedupKey(streamId, jti)],
            cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        // claims are made by the clock of the store: the caller's may be one a test moves
        long due = now.ToUnixTimeMilliseconds();
        long clock = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        IReadOnlyList<(string Id, SsfOutboxEntry Entry)> candidates = await _db.QueryAsync(
            $"SELECT ID, {Columns} FROM {_table} WHERE KIND = ? AND STATUS = ? AND NEXT_ATTEMPT_AT <= ? AND ISSUER_KEY = ?"
            + " AND (CLAIMED_UNTIL IS NULL OR CLAIMED_UNTIL <= ?) ORDER BY NEXT_ATTEMPT_AT, ID", limit,
            reader => (reader.GetString(0), Read(reader, 1)), [PushKind, Status(SsfOutboxStatus.Pending), due, _issuerKey, clock], cancellationToken).ConfigureAwait(false);
        string token = Guid.NewGuid().ToString();
        List<SsfOutboxEntry> claimed = [];
        foreach ((string id, SsfOutboxEntry entry) in candidates)
        {
            // one node gets the row: the others find it claimed
            if (await _db.UpdateAsync($"UPDATE {_table} SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID = ? AND STATUS = ? AND (CLAIMED_UNTIL IS NULL OR CLAIMED_UNTIL <= ?)",
                    [token, clock + (long)ClaimLease.TotalMilliseconds, id, Status(SsfOutboxStatus.Pending), clock], cancellationToken).ConfigureAwait(false) == 1)
            {
                claimed.Add(entry);
            }
        }
        return claimed;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        return _db.QueryAsync($"SELECT {Columns} FROM {_table} WHERE ISSUER_KEY = ? AND OWNER_KEY = ? AND STATUS IN (?, ?) ORDER BY CREATED_AT, ID",
            (limit == int.MaxValue) ? 0 : limit, reader => Read(reader, 0),
            [_issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held)], cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // what became of it, and it is nobody's any more
        await _db.UpdateAsync($"UPDATE {_table} SET KIND = ?, STATUS = ?, ATTEMPTS = ?, NEXT_ATTEMPT_AT = ?, LAST_ERROR = ?, METADATA = ?,"
            + " CLAIM_TOKEN = NULL, CLAIMED_UNTIL = NULL, SETTLED_AT = " + ((entry.SettledAt is null) ? "NULL" : "?") + " WHERE DEDUP_KEY = ?",
            [
                .. WithTime(
                [
                    Kind(entry), Status(entry.Status), entry.Attempts, entry.NextAttemptAt.ToUnixTimeMilliseconds(), Error(entry.LastError), Metadata(entry),
                ], entry.SettledAt),
                DedupKey(entry.StreamId, entry.Jti),
            ], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        await _db.UpdateAsync($"DELETE FROM {_table} WHERE DEDUP_KEY = ?", [DedupKey(streamId, jti)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
    {
        await _db.UpdateAsync($"UPDATE {_table} SET KIND = ? WHERE ISSUER_KEY = ? AND OWNER_KEY = ? AND STATUS IN (?, ?)",
            [pushed ? PushKind : PollKind, _issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held)], cancellationToken)
            .ConfigureAwait(false);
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
        await _db.UpdateAsync($"UPDATE {_table} SET STATUS = ? WHERE ISSUER_KEY = ? AND OWNER_KEY = ? AND STATUS = ? AND ENTRY_TYPE <> ?",
            [Status(to), _issuerKey, DbSsfKeys.OfText(streamId), Status(from), SsfEventTypes.SsfStreamUpdated], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default)
    {
        if (everything)
        {
            await _db.UpdateAsync($"DELETE FROM {_table} WHERE ISSUER_KEY = ? AND OWNER_KEY = ?", [_issuerKey, DbSsfKeys.OfText(streamId)], cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        await _db.UpdateAsync($"DELETE FROM {_table} WHERE ISSUER_KEY = ? AND OWNER_KEY = ? AND STATUS IN (?, ?) AND ENTRY_TYPE <> ?",
            [_issuerKey, DbSsfKeys.OfText(streamId), Status(SsfOutboxStatus.Pending), Status(SsfOutboxStatus.Held), SsfEventTypes.SsfStreamUpdated], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask PurgeAsync(DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default)
    {
        await _db.UpdateAsync($"DELETE FROM {_table} WHERE ISSUER_KEY = ? AND STATUS = ? AND SETTLED_AT < ?",
            [_issuerKey, Status(SsfOutboxStatus.Delivered), deliveredBefore.ToUnixTimeMilliseconds()], cancellationToken).ConfigureAwait(false);
        await _db.UpdateAsync($"DELETE FROM {_table} WHERE ISSUER_KEY = ? AND STATUS = ? AND SETTLED_AT < ?",
            [_issuerKey, Status(SsfOutboxStatus.Dead), deadBefore.ToUnixTimeMilliseconds()], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        return _db.QueryAsync($"SELECT {Columns} FROM {_table} WHERE ISSUER_KEY = ? ORDER BY CREATED_AT, ID", reader => Read(reader, 0), [_issuerKey], cancellationToken);
    }

    private static SsfOutboxEntry Read(DbDataReader reader, int at)
    {
        JsonElement metadata = reader.IsDBNull(at + 4) ? SsfJson.EmptyObject : SsfJson.Parse(reader.GetString(at + 4));
        return new SsfOutboxEntry(reader.GetString(at), reader.GetString(at + 1), reader.GetString(at + 2), reader.GetString(at + 3),
            metadata.Member("about_stream") is { ValueKind: JsonValueKind.True },
            (metadata.Member("generation") is { ValueKind: JsonValueKind.Number } generation && generation.TryGetInt64(out long value)) ? value : 0,
            Status(reader.GetString(at + 5)), reader.GetInt32(at + 6), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 7)),
            reader.IsDBNull(at + 8) ? null : reader.GetString(at + 8), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 9)),
            reader.IsDBNull(at + 10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(at + 10)), reader.GetString(at + 11) == PushKind);
    }

    private static object?[] WithTime(object?[] args, DateTimeOffset? time)
    {
        return (time is { } value) ? [.. args, value.ToUnixTimeMilliseconds()] : args;
    }

    private static string Kind(SsfOutboxEntry entry)
    {
        return entry.Pushed ? PushKind : PollKind;
    }

    private static string Metadata(SsfOutboxEntry entry)
    {
        return new JsonObject { ["generation"] = entry.Generation, ["about_stream"] = entry.AboutStream }.ToJsonString();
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
