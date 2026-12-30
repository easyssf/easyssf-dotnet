using EasySsf.Core.Data;
using EasySsf.Core.Support;
using EasySsf.Receiver.Revocation;

namespace EasySsf.Receiver.Data;

/// <summary>
/// <see cref="ISsfTokenRevocationStore"/> that keeps revocations in a database table, so that all
/// instances of an application reject the access tokens and cookies of a revoked session or
/// subject, whichever instance received the event. Sessions and subjects are keyed by the issuer of
/// their tokens. An issuer or an id a column cannot keep, one longer than 255 characters for
/// instance, is kept as its SHA-256, so that it is revoked like any other; the column <c>KIND</c>
/// says which of the two a row holds that way.
/// <para>
/// Checking a token takes one query on the primary key of the table. Revocations are removed after
/// the time to live: the store deletes them when it is written to, and
/// <see cref="PurgeExpiredAsync"/> does so on demand, see <see cref="DbSsfStoreCleanup"/>. The
/// table is checked or created with <see cref="PrepareTableAsync"/>; the constructor does not touch
/// the database.
/// </para>
/// </summary>
/// <seealso cref="DbSsfSchema"/>
public sealed class DbSsfTokenRevocationStore : ISsfTokenRevocationStore, IDbSsfExpiringStore
{
    private const string Session = "SESSION";

    private const string Subject = "SUBJECT";

    /// <summary>
    /// The length of the columns <c>ISSUER</c> and <c>ID</c>.
    /// </summary>
    private const int MaxLength = 255;

    /// <summary>
    /// Added to the kind of a row whose issuer is kept as its SHA-256.
    /// </summary>
    private const string IssuerHashed = "/ISS";

    /// <summary>
    /// Added to the kind of a row whose id is kept as its SHA-256.
    /// </summary>
    private const string IdHashed = "/ID";

    /// <summary>
    /// Added to the kind of a row whose issuer and id are kept as their SHA-256.
    /// </summary>
    private const string BothHashed = "/ISS+ID";

    private readonly ISsfDbOperations _db;

    private readonly string _tablePrefix;

    private readonly SsfReceiverDbStatements _sql;

    private readonly TimeSpan _ttl;

    private readonly TimeProvider _timeProvider;

    /// <param name="db">runs the statements</param>
    /// <param name="ttl">
    /// how long a revocation is kept, at least the maximum token or cookie lifetime
    /// </param>
    /// <param name="tablePrefix">the prefix of the table name, see <see cref="DbSsfSchema.DefaultTablePrefix"/></param>
    /// <param name="timeProvider">the clock, the system clock if <see langword="null"/></param>
    public DbSsfTokenRevocationStore(ISsfDbOperations db, TimeSpan ttl, string tablePrefix = DbSsfSchema.DefaultTablePrefix,
            TimeProvider? timeProvider = null)
        : this(db, ttl, new SsfReceiverDbStatements(tablePrefix), timeProvider)
    {
    }

    /// <param name="db">runs the statements</param>
    /// <param name="ttl">
    /// how long a revocation is kept, at least the maximum token or cookie lifetime
    /// </param>
    /// <param name="statements">the SQL the store runs, in the place of the statements of the library</param>
    /// <param name="timeProvider">the clock, the system clock if <see langword="null"/></param>
    public DbSsfTokenRevocationStore(ISsfDbOperations db, TimeSpan ttl, SsfReceiverDbStatements statements, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        _db = db;
        _ttl = ttl;
        _sql = statements;
        _tablePrefix = statements.TablePrefix;
        Table = statements.RevocationTable;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// The name of the table.
    /// </summary>
    public string Table { get; }

    /// <summary>
    /// Makes sure the table exists, see
    /// <see cref="DbSsfSchema.PrepareTableAsync(ISsfDbOperations, string, IReadOnlyList{string}, bool, string?, CancellationToken)"/>,
    /// and that it tells an identifier from one that differs in case, accents or trailing spaces,
    /// see <see cref="DbSsfSchema.RequireExactIdentifiersAsync"/>.
    /// </summary>
    /// <param name="create">whether to create a missing table</param>
    /// <param name="hint">what else the application could do, for the message, may be <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="InvalidOperationException">
    /// if the table is missing and is not to be created, or if it does not compare identifiers
    /// exactly, which is never changed on a table that exists
    /// </exception>
    public async ValueTask PrepareTableAsync(bool create, string? hint = null, CancellationToken cancellationToken = default)
    {
        // with the types of the database, where it has others
        string? database = await _db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false);
        await DbSsfSchema.PrepareTableAsync(_db, Table, DbSsfSchema.CreateRevocationTable(_tablePrefix, database), create, hint, cancellationToken)
            .ConfigureAwait(false);
        await DbSsfSchema.RequireExactIdentifiersAsync(_db, Table, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RevokeSessionAsync(string issuer, string sessionId, CancellationToken cancellationToken = default)
    {
        return RevokeAsync(Session, issuer, sessionId, _timeProvider.GetUtcNow(), cancellationToken);
    }

    public ValueTask RevokeSubjectAsync(string issuer, string subject, DateTimeOffset revokedAt, CancellationToken cancellationToken = default)
    {
        return RevokeAsync(Subject, issuer, subject, revokedAt, cancellationToken);
    }

    public ValueTask<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        return _db.UpdateAsync(_sql.RevocationDeleteExpired, [_timeProvider.GetUtcNow().ToUnixTimeMilliseconds()], cancellationToken);
    }

    public ValueTask<bool> IsSessionRevokedAsync(string issuer, string sessionId, CancellationToken cancellationToken = default)
    {
        return IsRevokedAsync(issuer, sessionId, null, null, cancellationToken);
    }

    public async ValueTask<DateTimeOffset?> GetSubjectRevokedAtAsync(string issuer, string subject, CancellationToken cancellationToken = default)
    {
        if (issuer is null || subject is null)
        {
            return null;
        }
        Kept keptIssuer = Kept.Of(issuer);
        Kept keptSubject = Kept.Of(subject);
        DbSsfIdentifiers ids = await IdentifiersAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<long> revokedAt = await _db.QueryAsync(
            _sql.RevocationSelectRevokedAt,
            reader => DbSsfJtiDedupStore.Int64(reader, 0),
            [Kind(Subject, keptIssuer, keptSubject), ids.Stored(keptIssuer.Text), ids.Stored(keptSubject.Text), _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()],
            cancellationToken).ConfigureAwait(false);
        return (revokedAt.Count == 0) ? null : DateTimeOffset.FromUnixTimeMilliseconds(revokedAt[0]);
    }

    /// <summary>
    /// Whether a token was revoked, with one query for the session and the subject.
    /// </summary>
    public async ValueTask<bool> IsRevokedAsync(string? issuer, string? sessionId, string? subject, DateTimeOffset? issuedAt,
            CancellationToken cancellationToken = default)
    {
        if (issuer is null || (sessionId is null && subject is null))
        {
            return false;
        }
        int identifiers = 0;
        Kept keptIssuer = Kept.Of(issuer);
        DbSsfIdentifiers ids = await IdentifiersAsync(cancellationToken).ConfigureAwait(false);
        List<object?> arguments = [_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ids.Stored(keptIssuer.Text)];
        if (sessionId is not null)
        {
            Kept keptSession = Kept.Of(sessionId);
            identifiers++;
            arguments.Add(Kind(Session, keptIssuer, keptSession));
            arguments.Add(ids.Stored(keptSession.Text));
        }
        if (subject is not null)
        {
            Kept keptSubject = Kept.Of(subject);
            identifiers++;
            arguments.Add(Kind(Subject, keptIssuer, keptSubject));
            arguments.Add(ids.Stored(keptSubject.Text));
        }
        string query = _sql.RevocationSelect(identifiers);
        long? issuedAtMillis = issuedAt?.ToUnixTimeMilliseconds();
        IReadOnlyList<bool> revoked = await _db.QueryAsync(query,
            reader => reader.GetString(0).StartsWith(Session, StringComparison.Ordinal) || issuedAtMillis is null || issuedAtMillis <= DbSsfJtiDedupStore.Int64(reader, 1),
            arguments.ToArray(), cancellationToken).ConfigureAwait(false);
        return revoked.Contains(true);
    }

    private async ValueTask RevokeAsync(string kind, string issuer, string id, DateTimeOffset revokedAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Kept keptIssuer = Kept.Of(issuer);
        Kept keptId = Kept.Of(id);
        kind = Kind(kind, keptIssuer, keptId);
        DbSsfIdentifiers ids = await IdentifiersAsync(cancellationToken).ConfigureAwait(false);
        issuer = ids.Stored(keptIssuer.Text);
        id = ids.Stored(keptId.Text);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        await PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
        long revokedAtMillis = revokedAt.ToUnixTimeMilliseconds();
        long expiresAt = (now + _ttl).ToUnixTimeMilliseconds();
        // a row that is there is updated, one that is not is inserted, and whichever of the two
        // another instance got in the way of is tried again: it inserted the row meanwhile, or
        // removed one that had expired
        for (int attempt = 1; ; attempt++)
        {
            if (await UpdateAsync(kind, issuer, id, revokedAtMillis, expiresAt, cancellationToken).ConfigureAwait(false)
                || await IsRecordedAsync(kind, issuer, id, revokedAtMillis, expiresAt, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            try
            {
                await _db.UpdateAsync(_sql.RevocationInsert,
                    [kind, issuer, id, revokedAtMillis, expiresAt], cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SsfDbDuplicateKeyException) when (attempt < MaxAttempts)
            {
                // revoked by another instance at the same time: its row is updated with the next round
            }
            catch (SsfDbDuplicateKeyException ex)
            {
                // not recorded: the handler fails and the SET is delivered again
                throw new SsfDbException("The revocation could not be recorded, as other instances kept changing it; it is tried again when the SET"
                    + " is delivered again", null, ex);
            }
        }
    }

    /// <summary>
    /// How often a revocation is tried that another instance got in the way of.
    /// </summary>
    private const int MaxAttempts = 10;

    /// <summary>
    /// How an identifier is written into a column of this database, asked once.
    /// </summary>
    private async ValueTask<DbSsfIdentifiers> IdentifiersAsync(CancellationToken cancellationToken)
    {
        return _identifiers ??= await DbSsfIdentifiers.OfAsync(_db, cancellationToken).ConfigureAwait(false);
    }

    private DbSsfIdentifiers? _identifiers;

    /// <summary>
    /// Writes a revocation into its row if there is one: the time of the revocation if the row has
    /// an older one, and only how long it is kept if the row has a more recent one, which an event
    /// delivered late must not set back. Each statement says which of the two rows it is for, so
    /// that a row another instance inserts between them is taken for neither by mistake: one with
    /// an older time would otherwise be kept as if it were the more recent. Neither keeps a
    /// revocation for less long than it is kept.
    /// </summary>
    /// <returns>
    /// whether a row was changed. <see langword="false"/> does not say that there is no row: one
    /// that has the revocation already, or a more recent one that is kept for as long, is not
    /// changed, see <see cref="IsRecordedAsync"/>
    /// </returns>
    private async ValueTask<bool> UpdateAsync(string kind, string issuer, string id, long revokedAt, long expiresAt, CancellationToken cancellationToken)
    {
        // an older revocation, or one of the same time, moves to this one, and is kept for as long as the longer of the two
        if (await _db.UpdateAsync(_sql.RevocationUpdate, [revokedAt, expiresAt, expiresAt, kind, issuer, id, revokedAt], cancellationToken)
                .ConfigureAwait(false) > 0)
        {
            return true;
        }
        // an event delivered late does not shorten a more recent revocation, which is only kept for longer, never for less long
        return await _db.UpdateAsync(_sql.RevocationExtend, [expiresAt, kind, issuer, id, revokedAt, expiresAt], cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Whether the row there is has what was to be recorded: a revocation of this time or a more
    /// recent one, kept for as long at least. That is the row neither update changes, and also a
    /// row an update did set to what it has, with a driver that counts the rows whose values
    /// changed and not the ones that matched.
    /// </summary>
    private async ValueTask<bool> IsRecordedAsync(string kind, string issuer, string id, long revokedAt, long expiresAt, CancellationToken cancellationToken)
    {
        IReadOnlyList<(long RevokedAt, long ExpiresAt)> rows = await _db.QueryAsync(_sql.RevocationSelectRow, 1,
            reader => (reader.GetInt64(0), reader.GetInt64(1)), [kind, issuer, id], cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 && rows[0].RevokedAt >= revokedAt && rows[0].ExpiresAt >= expiresAt;
    }

    /// <summary>
    /// The kind of a row, which also says what the row keeps as a SHA-256, see <see cref="Kept"/>:
    /// <c>SESSION</c>, <c>SESSION/ID</c>, <c>SESSION/ISS</c> or <c>SESSION/ISS+ID</c>. A row with
    /// text as it is and one with a SHA-256 are of different kinds that way, so that no text is
    /// taken for the SHA-256 of another one, whatever it looks like, and the rows of earlier
    /// releases, which kept all text as it is, are found as before.
    /// </summary>
    private static string Kind(string kind, Kept issuer, Kept id)
    {
        if (issuer.Hashed)
        {
            return kind + (id.Hashed ? BothHashed : IssuerHashed);
        }
        return id.Hashed ? kind + IdHashed : kind;
    }

    /// <summary>
    /// What the table keeps for an issuer or an id: the text itself, or its SHA-256 where a column
    /// cannot keep the text, as it is longer than 255 characters, holds U+0000, which PostgreSQL
    /// takes in no text column, or is not Unicode, a surrogate without its pair. A revocation that
    /// could not be written would not take effect, and its SET would be delivered again for good.
    /// Neither the id of a session nor a subject has a length limit (OpenID Connect Core 1.0,
    /// section 2, limits a <c>sub</c> to 255 ASCII characters, other identifiers of a subject are
    /// not limited).
    /// </summary>
    /// <param name="Text">the text or the SHA-256 in hexadecimal digits</param>
    /// <param name="Hashed">whether it is the SHA-256</param>
    private readonly record struct Kept(string Text, bool Hashed)
    {
        internal static Kept Of(string value)
        {
            if (value.Length <= MaxLength && !value.Contains('\0') && SsfUnicode.IsWellFormed(value))
            {
                return new Kept(value, false);
            }
            // the characters as they are, two bytes each, as the Java library hashes them: an
            // encoding would turn every surrogate without its pair into the same replacement
            byte[] characters = new byte[value.Length * 2];
            for (int i = 0; i < value.Length; i++)
            {
                characters[2 * i] = (byte)(value[i] >> 8);
                characters[(2 * i) + 1] = (byte)value[i];
            }
            return new Kept(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(characters)), true);
        }
    }
}
