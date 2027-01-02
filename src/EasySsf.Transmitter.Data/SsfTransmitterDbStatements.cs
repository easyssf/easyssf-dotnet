using EasySsf.Core.Data;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// The SQL of the stores of the transmitter, a member for every statement, each with the statement
/// the stores run when nobody says otherwise. An installation that needs another statement
/// overrides its member: a hint for the optimizer, another way to lock, a table that is
/// partitioned or has columns of its own. The stores are given the statements, and
/// <c>AddSsfTransmitter()</c> stores an application registers are built with whatever statements
/// the application gives them.
/// <para>
/// <b>What a statement has to keep.</b> The stores bind the parameters by position, in the order
/// the member names them, and read the rows of a query by position, in the order of the columns
/// the statement of the library selects (<see cref="OutboxColumns"/>, <see cref="StreamColumns"/>).
/// A statement that changes rows names the state a row has to be in, in its <c>WHERE</c>: the
/// stores go by the number of rows that were changed to tell whether they won against another
/// node. Leave those conditions in.
/// </para>
/// <para>
/// <b>What differs between databases</b> is in the <see cref="Dialect"/>: the insert that does
/// nothing for a row that is there, and the claim that passes over locked rows. The statements of
/// this type ask the dialect for those two; everything else is SQL every database the library is
/// tested with runs. A dialect in turn hands out its statements
/// (<see cref="SsfDbDialect.Statements"/>), so that a dialect of an installation can bring
/// statements of its own.
/// </para>
/// </summary>
public class SsfTransmitterDbStatements
{
    /// <summary>
    /// The columns an entry of the outbox is read from, in the order the stores read them.
    /// </summary>
    public const string OutboxColumns = "OWNER_NAME, CORRELATION_ID, PAYLOAD, ENTRY_TYPE, METADATA, STATUS, ATTEMPTS, NEXT_ATTEMPT_AT, LAST_ERROR, CREATED_AT,"
        + " SETTLED_AT, KIND, DEAD_LETTER_CAUSE";

    /// <summary>
    /// The columns a stream is read from, in the order the stores read them.
    /// </summary>
    public const string StreamColumns = "STREAM_ID, RECEIVER, STATUS, STATUS_REASON, CONFIGURATION, REQUEST, ATTRIBUTES, CREATED_AT, UPDATED_AT, GENERATION,"
        + " LAST_ACTIVITY_AT";

    /// <summary>
    /// The kinds of the entries of a transmitter, pushed and polled, as a list for <c>KIND IN</c>.
    /// Every index of the outbox begins with the kind: a statement that is for both says so, or
    /// the database reads every entry to find the few it is asked for.
    /// </summary>
    public const string OutboxKinds = "('SET_PUSH', 'SET_POLL')";

    private static readonly string[] OutboxInsertColumns =
    [
        "ID", "KIND", "ISSUER_KEY", "ISSUER", "OWNER_KEY", "OWNER_NAME", "DEDUP_KEY", "CORRELATION_ID", "ENTRY_TYPE", "STATUS", "PAYLOAD", "METADATA",
        "ATTEMPTS", "NEXT_ATTEMPT_AT", "LAST_ERROR", "DEAD_LETTER_CAUSE", "CREATED_AT",
    ];

    private static readonly string[] StreamInsertColumns =
    [
        "RECEIVER", "RECEIVER_KEY", "STATUS", "STATUS_REASON", "CONFIGURATION", "REQUEST", "ATTRIBUTES", "CREATED_AT", "UPDATED_AT", "GENERATION",
        "ISSUER_KEY", "STREAM_ID", "ISSUER", "LAST_ACTIVITY_AT",
    ];

    /// <param name="dialect">the SQL that differs between databases, <see cref="SsfDbDialect.Standard"/> if <see langword="null"/></param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <exception cref="ArgumentException">if the prefix is no part of a name</exception>
    public SsfTransmitterDbStatements(SsfDbDialect? dialect = null, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix)
    {
        Dialect = dialect ?? SsfDbDialect.Standard;
        // refused here if it is not a name, and not with the first statement
        _ = DbSsfTransmitterSchema.Table(tablePrefix, "OUTBOX");
        TablePrefix = tablePrefix;
    }

    /// <summary>
    /// The statements for a database: those of its dialect, see <see cref="SsfDbDialect.Of"/>.
    /// </summary>
    /// <param name="db">tells which database it is</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="cancellationToken">cancels the call</param>
    public static async ValueTask<SsfTransmitterDbStatements> OfAsync(ISsfDbOperations db, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return SsfDbDialect.Of(await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false)).Statements(tablePrefix);
    }

    /// <summary>
    /// The SQL that differs between databases.
    /// </summary>
    public SsfDbDialect Dialect { get; }

    /// <summary>
    /// The prefix of the table names, <c>EASYSSF_</c> by default.
    /// </summary>
    public string TablePrefix { get; }

    /// <summary>
    /// The placeholder of a value that is compared with a key, as the dialect has it
    /// (<see cref="SsfDbDialect.KeyParameter"/>). A statement of an installation uses it where the
    /// statements of the library do.
    /// </summary>
    protected string Key => Dialect.KeyParameter;

    /// <summary>
    /// The name of the outbox table.
    /// </summary>
    public virtual string OutboxTable => DbSsfTransmitterSchema.Table(TablePrefix, "OUTBOX");

    /// <summary>
    /// The name of the stream table.
    /// </summary>
    public virtual string StreamTable => DbSsfTransmitterSchema.Table(TablePrefix, "STREAM");

    /// <summary>
    /// The name of the table of the subjects of the streams.
    /// </summary>
    public virtual string StreamSubjectTable => DbSsfTransmitterSchema.Table(TablePrefix, "STREAM_SUBJECT");

    /// <summary>
    /// The name of the receiver table.
    /// </summary>
    public virtual string ReceiverTable => DbSsfTransmitterSchema.Table(TablePrefix, "RECEIVER");

    /// <summary>
    /// The name of the lock table.
    /// </summary>
    public virtual string LockTable => DbSsfTransmitterSchema.Table(TablePrefix, "LOCK");

    // ---- the outbox

    /// <summary>
    /// The table of the outbox in a statement that looks through it for the entries of a kind, a
    /// stream or a status: the table, and what the dialect has a statement pass over locked rows
    /// with (<see cref="SsfDbDialect.PassingOverLockedRows"/>). A SET that was queued in a
    /// transaction that is still open is such a row, and it is none of the entries that wait
    /// until that transaction ends.
    /// <para>
    /// Not for a statement that is about one entry, by its key, or that changes what waits for a
    /// stream whose status changes: those have to meet every entry there is.
    /// </para>
    /// </summary>
    public virtual string OutboxRead => OutboxTable + Dialect.PassingOverLockedRows;

    /// <summary>
    /// Queues an entry; does nothing, or is refused by the unique key, when the stream has an
    /// entry with that <c>jti</c> already.
    /// <para>
    /// Parameters: ID, KIND, ISSUER_KEY, ISSUER, OWNER_KEY, OWNER_NAME, DEDUP_KEY, CORRELATION_ID,
    /// ENTRY_TYPE, STATUS, PAYLOAD, METADATA, ATTEMPTS, NEXT_ATTEMPT_AT, LAST_ERROR,
    /// DEAD_LETTER_CAUSE, CREATED_AT, and SETTLED_AT if the entry is settled.
    /// </para>
    /// </summary>
    /// <param name="settled">
    /// whether the entry has a time it was settled at; one that has none gets no parameter for it,
    /// as a parameter that is <c>NULL</c> has no type, which PostgreSQL does not take for a number
    /// </param>
    public virtual string OutboxInsert(bool settled)
    {
        return Dialect.InsertIgnoringDuplicates(OutboxTable, settled ? [.. OutboxInsertColumns, "SETTLED_AT"] : OutboxInsertColumns, ["DEDUP_KEY"]);
    }

    /// <summary>
    /// Whether a stream has an entry with a <c>jti</c>: one column, a row if it has.
    /// <para>Parameters: DEDUP_KEY.</para>
    /// </summary>
    public virtual string OutboxSelectByDedupKey => "SELECT ATTEMPTS FROM " + OutboxTable + " WHERE DEDUP_KEY = " + Key;

    /// <summary>
    /// Takes one entry for a node if it is still due and unclaimed; of two that try, one changes a
    /// row.
    /// <para>
    /// The kind, as the entry was found before and may have gone the way of its stream since: a
    /// look that pushes would hold an entry that is to be fetched, which nothing moves while it
    /// is held.
    /// </para>
    /// <para>
    /// And while it is due still: another node may have taken the entry since it was found,
    /// recorded an attempt that failed and put it off, and let go of it. Whoever claimed it then
    /// would deliver before the backoff, or the patience its destination asked for, is over.
    /// </para>
    /// <para>Parameters: CLAIM_TOKEN, CLAIMED_UNTIL, ID, KIND, STATUS, the time it is due by, now.</para>
    /// </summary>
    public virtual string OutboxClaim => "UPDATE " + OutboxTable
        + " SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID = ? AND KIND = ? AND STATUS = ? AND NEXT_ATTEMPT_AT <= ?"
        + " AND (CLAIMED_UNTIL IS NULL OR CLAIMED_UNTIL <= ?)";

    /// <summary>
    /// The identifiers of the oldest due entry of each stream that has nothing under way, the
    /// oldest first, for nodes that look through the outbox at the same time: one column,
    /// <c>ID</c>, of the table under the alias <c>o</c>. Nothing of a stream of which an entry is
    /// claimed, and of the others the oldest due entry only: no older one that is due as well.
    /// What <see cref="OutboxClaimHeads"/> claims from.
    /// <para>
    /// Parameters: KIND, STATUS, the time they are due by, ISSUER_KEY, now, an OWNER_KEY for each
    /// stream that is left out, now, the time they are due by.
    /// </para>
    /// </summary>
    /// <param name="exceptStreams">how many streams are left out</param>
    public virtual string OutboxSelectHeads(int exceptStreams)
    {
        return "SELECT o.ID FROM " + OutboxTable
            + " o WHERE o.KIND = ? AND o.STATUS = ? AND o.NEXT_ATTEMPT_AT <= ? AND o.ISSUER_KEY = " + Key + " AND (o.CLAIMED_UNTIL IS NULL OR o.CLAIMED_UNTIL <= ?)"
            + ((exceptStreams > 0) ? " AND o.OWNER_KEY NOT IN (" + string.Join(", ", Enumerable.Repeat(Key, exceptStreams)) + ")" : "")
            + " AND NOT EXISTS (SELECT 1 FROM " + OutboxTable + " b WHERE b.KIND = o.KIND AND b.OWNER_KEY = o.OWNER_KEY AND b.STATUS = o.STATUS"
            + " AND b.ISSUER_KEY = o.ISSUER_KEY AND ((b.CLAIMED_UNTIL IS NOT NULL AND b.CLAIMED_UNTIL > ?) OR (b.NEXT_ATTEMPT_AT <= ?"
            + " AND (b.CREATED_AT < o.CREATED_AT OR (b.CREATED_AT = o.CREATED_AT AND b.ID < o.ID))))) ORDER BY o.CREATED_AT, o.ID";
    }

    /// <summary>
    /// Takes the entries of <see cref="OutboxSelectHeads"/> in one statement that passes over rows
    /// another claim is taking. <see langword="null"/>, which is what a database without such a
    /// statement answers, makes the store read the candidates and take them one by one with
    /// <see cref="OutboxClaim"/>.
    /// <para>Parameters: CLAIM_TOKEN, CLAIMED_UNTIL, then those of <see cref="OutboxSelectHeads"/>.</para>
    /// </summary>
    /// <param name="exceptStreams">how many streams are left out</param>
    /// <param name="limit">how many entries to claim at most</param>
    public virtual string? OutboxClaimHeads(int exceptStreams, int limit)
    {
        return Dialect.ClaimSkippingLocked(OutboxTable, OutboxSelectHeads(exceptStreams), limit);
    }

    /// <summary>
    /// The owners another node is delivering to: one column, <c>OWNER_KEY</c>. What a node asks
    /// once its own claim is stored, to give back what it took of an owner another node holds an
    /// entry of. Only an entry that waits is claimed, and every statement that changes the status
    /// takes the claim away: saying so lets the database look at the entries that wait alone.
    /// <para>Parameters: KIND, STATUS of an entry that waits, ISSUER_KEY, the token of the node that asks, now.</para>
    /// </summary>
    public virtual string OutboxSelectBusyOwners => "SELECT DISTINCT OWNER_KEY FROM " + OutboxRead
        + " WHERE KIND = ? AND STATUS = ? AND ISSUER_KEY = " + Key + " AND CLAIM_TOKEN IS NOT NULL AND CLAIM_TOKEN <> ? AND CLAIMED_UNTIL > ?";

    /// <summary>
    /// Gives back what a node claimed of an owner and does not deliver: nobody's again, due as
    /// before.
    /// <para>Parameters: CLAIM_TOKEN, ISSUER_KEY, OWNER_KEY.</para>
    /// </summary>
    public virtual string OutboxReleaseClaim => "UPDATE " + OutboxTable + " SET CLAIM_TOKEN = NULL, CLAIMED_UNTIL = NULL WHERE CLAIM_TOKEN = ?"
        + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key;

    /// <summary>
    /// What one claim took, the oldest first: <see cref="OutboxColumns"/>.
    /// <para>Parameters: CLAIM_TOKEN, CLAIMED_UNTIL, ISSUER_KEY.</para>
    /// </summary>
    public virtual string OutboxSelectClaimedBy => "SELECT " + OutboxColumns + " FROM " + OutboxTable
        + " WHERE CLAIM_TOKEN = ? AND CLAIMED_UNTIL = ? AND ISSUER_KEY = " + Key + " ORDER BY CREATED_AT, ID";

    /// <summary>
    /// The entries of a stream that wait, the oldest first: <see cref="OutboxColumns"/>.
    /// <para>Parameters: ISSUER_KEY, OWNER_KEY, the two statuses of an entry that waits.</para>
    /// </summary>
    public virtual string OutboxSelectWaiting => "SELECT " + OutboxColumns + " FROM " + OutboxRead
        + " WHERE KIND IN " + OutboxKinds + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key + " AND STATUS IN (?, ?) ORDER BY CREATED_AT, ID";

    /// <summary>
    /// The entries of a stream that are pending, the oldest first: <see cref="OutboxColumns"/>.
    /// What a poll hands out, which reads as many rows as it answers with and one more. Not what
    /// a node holds right now: a push is under way for it, and if the receiver takes that, the SET
    /// is not handed out as well.
    /// <para>Parameters: ISSUER_KEY, OWNER_KEY, the status of an entry that is pending, now.</para>
    /// </summary>
    public virtual string OutboxSelectPending => "SELECT " + OutboxColumns + " FROM " + OutboxRead
        + " WHERE KIND IN " + OutboxKinds + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key + " AND STATUS = ?"
        + " AND (CLAIM_TOKEN IS NULL OR CLAIMED_UNTIL <= ?) ORDER BY CREATED_AT, ID";

    /// <summary>
    /// Records what became of an entry, which is nobody's any more.
    /// <para>
    /// Parameters: KIND, STATUS, ATTEMPTS, NEXT_ATTEMPT_AT, LAST_ERROR, DEAD_LETTER_CAUSE, METADATA,
    /// SETTLED_AT if the entry is settled, DEDUP_KEY.
    /// </para>
    /// </summary>
    /// <param name="settled">whether the entry has a time it was settled at, see <see cref="OutboxInsert"/></param>
    public virtual string OutboxUpdate(bool settled)
    {
        return "UPDATE " + OutboxTable + " SET KIND = ?, STATUS = ?, ATTEMPTS = ?, NEXT_ATTEMPT_AT = ?, LAST_ERROR = ?, DEAD_LETTER_CAUSE = ?,"
            + " METADATA = ?,"
            + " CLAIM_TOKEN = NULL, CLAIMED_UNTIL = NULL, SETTLED_AT = " + (settled ? "?" : "NULL") + " WHERE DEDUP_KEY = " + Key;
    }

    /// <summary>
    /// Records what became of an entry a node claimed, as <see cref="OutboxUpdate"/> does, if the
    /// entry is still pending and the claim still that node's: a node whose claim ended, and whose
    /// entry another node took or settled since, changes nothing.
    /// <para>Parameters: those of <see cref="OutboxUpdate"/>, then CLAIM_TOKEN and the status of an entry that is pending.</para>
    /// </summary>
    /// <param name="settled">whether the entry has a time it was settled at, see <see cref="OutboxInsert"/></param>
    public virtual string OutboxSettle(bool settled)
    {
        return OutboxUpdate(settled) + " AND CLAIM_TOKEN = ? AND STATUS = ?";
    }

    /// <summary>
    /// Removes one entry.
    /// <para>Parameters: DEDUP_KEY.</para>
    /// </summary>
    public virtual string OutboxDelete => "DELETE FROM " + OutboxTable + " WHERE DEDUP_KEY = " + Key;

    /// <summary>
    /// Has what waits for a stream pushed or fetched, as the stream is delivered now, but for
    /// what a node holds right now: a push that is under way is noted when it is over, and the SET
    /// is not delivered a second time the other way. If that push fails, the look finds the SET
    /// for a stream that is not pushed to any more, lets go of it and has it handed over.
    /// <para>Parameters: KIND, ISSUER_KEY, OWNER_KEY, the two statuses of an entry that waits, now.</para>
    /// </summary>
    public virtual string OutboxRetarget => "UPDATE " + OutboxTable + " SET KIND = ? WHERE KIND IN " + OutboxKinds
        + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key + " AND STATUS IN (?, ?)"
        + " AND (CLAIM_TOKEN IS NULL OR CLAIMED_UNTIL <= ?)";

    /// <summary>
    /// Holds what waits for a stream, or lets it go again, but for the events of one type, and but
    /// for what a node holds right now: a push that is under way is recorded when it is over. One
    /// that went well is delivered, and a SET that was held meanwhile would have that recorded
    /// nowhere and be pushed again once its stream is enabled. One that failed counts as any other
    /// attempt, as the push was made while the stream was enabled: the SET stays pending, and the
    /// look that finds it for a paused stream holds it then, or it is given up if that was its
    /// last attempt.
    /// <para>Parameters: the new STATUS, ISSUER_KEY, OWNER_KEY, the STATUS it has, the ENTRY_TYPE that is left alone, now.</para>
    /// </summary>
    public virtual string OutboxChangeStatus => "UPDATE " + OutboxTable + " SET STATUS = ? WHERE KIND IN " + OutboxKinds
        + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key + " AND STATUS = ? AND ENTRY_TYPE <> ?"
        + " AND (CLAIM_TOKEN IS NULL OR CLAIMED_UNTIL <= ?)";

    /// <summary>
    /// Removes every entry of a stream.
    /// <para>Parameters: ISSUER_KEY, OWNER_KEY.</para>
    /// </summary>
    public virtual string OutboxDeleteOfStream => "DELETE FROM " + OutboxTable + " WHERE KIND IN " + OutboxKinds
        + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key;

    /// <summary>
    /// Removes what waits for a stream, but for the events of one type.
    /// <para>Parameters: ISSUER_KEY, OWNER_KEY, the two statuses of an entry that waits, the ENTRY_TYPE that is left alone.</para>
    /// </summary>
    public virtual string OutboxDeleteWaitingOfStream => "DELETE FROM " + OutboxTable
        + " WHERE KIND IN " + OutboxKinds + " AND ISSUER_KEY = " + Key + " AND OWNER_KEY = " + Key + " AND STATUS IN (?, ?) AND ENTRY_TYPE <> ?";

    /// <summary>
    /// Removes the entries of a kind and a status that were settled long enough ago. Asked with
    /// every look through the outbox, for each kind by itself: so the index on
    /// <c>(KIND, STATUS, SETTLED_AT)</c> is the one a database takes.
    /// <para>Parameters: KIND, ISSUER_KEY, STATUS, the time before which they were settled.</para>
    /// </summary>
    public virtual string OutboxPurge => "DELETE FROM " + OutboxRead + " WHERE KIND = ? AND ISSUER_KEY = " + Key + " AND STATUS = ? AND SETTLED_AT < ?";

    /// <summary>
    /// Every entry of a transmitter, the oldest first: <see cref="OutboxColumns"/>.
    /// <para>Parameters: ISSUER_KEY.</para>
    /// </summary>
    public virtual string OutboxSelectAll => "SELECT " + OutboxColumns + " FROM " + OutboxRead + " WHERE ISSUER_KEY = " + Key + " ORDER BY CREATED_AT, ID";

    /// <summary>
    /// The streams entries of a kind are held for: one column, <c>OWNER_NAME</c>. Asked with every
    /// look through the outbox, for each kind by itself.
    /// <para>Parameters: KIND, STATUS, ISSUER_KEY.</para>
    /// </summary>
    public virtual string OutboxSelectHeldStreams => "SELECT DISTINCT OWNER_NAME FROM " + OutboxRead + " WHERE KIND = ? AND STATUS = ? AND ISSUER_KEY = " + Key;

    /// <summary>
    /// The entries of a kind that waited too long and that no node holds right now: their
    /// <c>ID</c>, then <see cref="OutboxColumns"/>. Asked with every look through the outbox, for each kind and each status of an
    /// entry that waits by itself: a list of either has MariaDB read the whole table. A query and
    /// no update, as an update goes through the entries that wait and stops at one a transaction
    /// of the application queued and has not committed, on MySQL and MariaDB as on SQL Server.
    /// <para>
    /// Parameters: KIND, the STATUS it has, ISSUER_KEY, the time before which it was queued, now.
    /// </para>
    /// </summary>
    public virtual string OutboxSelectWaitingTooLong => "SELECT ID, " + OutboxColumns + " FROM " + OutboxRead + " WHERE KIND = ? AND STATUS = ? AND ISSUER_KEY = " + Key
        + " AND CREATED_AT < ? AND (CLAIMED_UNTIL IS NULL OR CLAIMED_UNTIL <= ?)";

    /// <summary>
    /// Gives up one entry of <see cref="OutboxSelectWaitingTooLong"/>, if it still waits and no
    /// node took it meanwhile.
    /// <para>
    /// Parameters: the STATUS of an entry that was given up, LAST_ERROR, DEAD_LETTER_CAUSE,
    /// SETTLED_AT, ID, the STATUS it has, now.
    /// </para>
    /// </summary>
    public virtual string OutboxGiveUpWaiting => "UPDATE " + OutboxTable + " SET STATUS = ?, LAST_ERROR = ?, DEAD_LETTER_CAUSE = ?, SETTLED_AT = ?,"
        + " CLAIM_TOKEN = NULL,"
        + " CLAIMED_UNTIL = NULL WHERE ID = ? AND STATUS = ? AND (CLAIMED_UNTIL IS NULL OR CLAIMED_UNTIL <= ?)";

    /// <summary>
    /// One entry: <see cref="OutboxColumns"/>.
    /// <para>Parameters: DEDUP_KEY.</para>
    /// </summary>
    public virtual string OutboxSelectOne => "SELECT " + OutboxColumns + " FROM " + OutboxTable + " WHERE DEDUP_KEY = " + Key;

    /// <summary>
    /// The entries of a transmitter in a status, the oldest first: <see cref="OutboxColumns"/>.
    /// <para>Parameters: ISSUER_KEY, STATUS.</para>
    /// </summary>
    public virtual string OutboxSelectByStatus => "SELECT " + OutboxColumns + " FROM " + OutboxRead + " WHERE KIND IN " + OutboxKinds
        + " AND ISSUER_KEY = " + Key + " AND STATUS = ? ORDER BY CREATED_AT, ID";

    /// <summary>
    /// How many entries of a kind a transmitter has in each status: <c>STATUS</c> and the number.
    /// For the metrics, every ten seconds at most. It reads the entries of its issuer, by the
    /// index of schema version 4 that has the issuer.
    /// <para>Parameters: KIND, ISSUER_KEY.</para>
    /// </summary>
    public virtual string OutboxCount => "SELECT STATUS, COUNT(*) FROM " + OutboxRead + " WHERE KIND = ? AND ISSUER_KEY = " + Key + " GROUP BY STATUS";

    // ---- the streams

    /// <summary>
    /// One stream: <see cref="StreamColumns"/>.
    /// <para>Parameters: ISSUER_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string StreamSelect => "SELECT " + StreamColumns + " FROM " + StreamTable + " WHERE ISSUER_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// The streams of a transmitter, the oldest first: <see cref="StreamColumns"/>.
    /// <para>Parameters: ISSUER_KEY.</para>
    /// </summary>
    public virtual string StreamSelectAll => "SELECT " + StreamColumns + " FROM " + StreamTable + " WHERE ISSUER_KEY = " + Key + " ORDER BY CREATED_AT, STREAM_ID";

    /// <summary>
    /// The streams of a receiver, the oldest first: <see cref="StreamColumns"/>.
    /// <para>Parameters: ISSUER_KEY, RECEIVER_KEY.</para>
    /// </summary>
    public virtual string StreamSelectOfReceiver => "SELECT " + StreamColumns + " FROM " + StreamTable
        + " WHERE ISSUER_KEY = " + Key + " AND RECEIVER_KEY = " + Key + " ORDER BY CREATED_AT, STREAM_ID";

    /// <summary>
    /// Stores a stream that is there. When its receiver was last seen is not part of it, see
    /// <see cref="StreamTouch"/>.
    /// <para>
    /// Parameters: RECEIVER, RECEIVER_KEY, STATUS, STATUS_REASON, CONFIGURATION, REQUEST,
    /// ATTRIBUTES, CREATED_AT, UPDATED_AT, GENERATION, ISSUER_KEY, STREAM_ID.
    /// </para>
    /// </summary>
    public virtual string StreamUpdate => "UPDATE " + StreamTable
        + " SET RECEIVER = ?, RECEIVER_KEY = " + Key + ", STATUS = ?, STATUS_REASON = ?, CONFIGURATION = ?, REQUEST = ?, ATTRIBUTES = ?,"
        + " CREATED_AT = ?, UPDATED_AT = ?, GENERATION = ? WHERE ISSUER_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// Stores a stream that is new; does nothing, or is refused by the key, when another node
    /// stored it in between.
    /// <para>Parameters: those of <see cref="StreamUpdate"/>, then ISSUER, LAST_ACTIVITY_AT.</para>
    /// </summary>
    public virtual string StreamInsert => Dialect.InsertIgnoringDuplicates(StreamTable, StreamInsertColumns, ["ISSUER_KEY", "STREAM_ID"]);

    /// <summary>
    /// Notes when the receiver of a stream was last seen (SSF 1.0, section 8.1.1), and nothing
    /// else of the stream.
    /// <para>Parameters: LAST_ACTIVITY_AT, ISSUER_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string StreamTouch => "UPDATE " + StreamTable + " SET LAST_ACTIVITY_AT = ? WHERE ISSUER_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// Removes a stream.
    /// <para>Parameters: ISSUER_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string StreamDelete => "DELETE FROM " + StreamTable + " WHERE ISSUER_KEY = " + Key + " AND STREAM_ID = ?";

    // ---- the subjects of the streams

    /// <summary>
    /// Removes the subjects of a stream.
    /// <para>Parameters: ISSUER_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string SubjectDeleteOfStream => "DELETE FROM " + StreamSubjectTable + " WHERE ISSUER_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// Says of a subject a stream knows whether it is followed or left out.
    /// <para>Parameters: KIND, ISSUER_KEY, SUBJECT_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string SubjectUpdate => "UPDATE " + StreamSubjectTable + " SET KIND = ? WHERE ISSUER_KEY = " + Key + " AND SUBJECT_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// Stores a subject a stream did not know; does nothing, or is refused by the key, when
    /// another node stored it in between.
    /// <para>Parameters: ISSUER_KEY, SUBJECT_KEY, STREAM_ID, KIND, SUBJECT.</para>
    /// </summary>
    public virtual string SubjectInsert => Dialect.InsertIgnoringDuplicates(StreamSubjectTable, ["ISSUER_KEY", "SUBJECT_KEY", "STREAM_ID", "KIND", "SUBJECT"],
        ["ISSUER_KEY", "SUBJECT_KEY", "STREAM_ID"]);

    /// <summary>
    /// Removes the registration of a subject with a stream.
    /// <para>Parameters: ISSUER_KEY, SUBJECT_KEY, STREAM_ID.</para>
    /// </summary>
    public virtual string SubjectDelete => "DELETE FROM " + StreamSubjectTable + " WHERE ISSUER_KEY = " + Key + " AND SUBJECT_KEY = " + Key + " AND STREAM_ID = ?";

    /// <summary>
    /// The streams some subjects are registered with in one way: one column, <c>STREAM_ID</c>.
    /// <para>Parameters: ISSUER_KEY, KIND, a SUBJECT_KEY for each subject.</para>
    /// </summary>
    /// <param name="subjects">how many subjects are asked for</param>
    public virtual string SubjectSelectStreams(int subjects)
    {
        return "SELECT DISTINCT STREAM_ID FROM " + StreamSubjectTable + " WHERE ISSUER_KEY = " + Key + " AND KIND = ? AND SUBJECT_KEY IN ("
            + string.Join(", ", Enumerable.Repeat(Key, subjects)) + ")";
    }

    // ---- the receivers

    /// <summary>
    /// The registration of a receiver: one column, <c>REGISTRATION</c>.
    /// <para>Parameters: ISSUER_KEY, NAME_KEY.</para>
    /// </summary>
    public virtual string ReceiverSelectByName => "SELECT REGISTRATION FROM " + ReceiverTable + " WHERE ISSUER_KEY = " + Key + " AND NAME_KEY = " + Key;

    /// <summary>
    /// The registration of the receiver that is a client: one column, <c>REGISTRATION</c>.
    /// <para>Parameters: ISSUER_KEY, CLIENT_KEY.</para>
    /// </summary>
    public virtual string ReceiverSelectByClient => "SELECT REGISTRATION FROM " + ReceiverTable + " WHERE ISSUER_KEY = " + Key + " AND CLIENT_KEY = " + Key;

    /// <summary>
    /// The registrations of a transmitter, by the name of the receiver: one column, <c>REGISTRATION</c>.
    /// <para>Parameters: ISSUER_KEY.</para>
    /// </summary>
    public virtual string ReceiverSelectAll => "SELECT REGISTRATION FROM " + ReceiverTable + " WHERE ISSUER_KEY = " + Key + " ORDER BY NAME";

    /// <summary>
    /// Stores the registration of a receiver that has one. Refused by the key of the clients if
    /// another receiver is that client.
    /// <para>Parameters: CLIENT_KEY, REGISTRATION, ISSUER_KEY, NAME_KEY.</para>
    /// </summary>
    public virtual string ReceiverUpdate => "UPDATE " + ReceiverTable + " SET CLIENT_KEY = " + Key + ", REGISTRATION = ? WHERE ISSUER_KEY = " + Key + " AND NAME_KEY = " + Key;

    /// <summary>
    /// Stores the registration of a receiver that had none; does nothing, or is refused by the
    /// key, when another node stored it in between.
    /// <para>Parameters: ISSUER_KEY, NAME_KEY, ISSUER, NAME, CLIENT_KEY, REGISTRATION.</para>
    /// </summary>
    public virtual string ReceiverInsert => Dialect.InsertIgnoringDuplicates(ReceiverTable,
        ["ISSUER_KEY", "NAME_KEY", "ISSUER", "NAME", "CLIENT_KEY", "REGISTRATION"], ["ISSUER_KEY", "NAME_KEY"]);

    /// <summary>
    /// Removes the registration of a receiver.
    /// <para>Parameters: ISSUER_KEY, NAME_KEY.</para>
    /// </summary>
    public virtual string ReceiverDelete => "DELETE FROM " + ReceiverTable + " WHERE ISSUER_KEY = " + Key + " AND NAME_KEY = " + Key;

    // ---- the lock

    /// <summary>
    /// Takes a lock that is free, has run out, or is the holder's own; of two that try, one
    /// changes a row.
    /// <para>Parameters: HOLDER, LOCKED_UNTIL, NAME_KEY, HOLDER, now.</para>
    /// </summary>
    public virtual string LockTake => "UPDATE " + LockTable + " SET HOLDER = ?, LOCKED_UNTIL = ? WHERE NAME_KEY = " + Key + " AND (HOLDER = ? OR LOCKED_UNTIL <= ?)";

    /// <summary>
    /// Takes a lock nobody ever had; does nothing, or is refused by the key, when another node
    /// took it in between.
    /// <para>Parameters: NAME_KEY, NAME, HOLDER, LOCKED_UNTIL.</para>
    /// </summary>
    public virtual string LockInsert => Dialect.InsertIgnoringDuplicates(LockTable, ["NAME_KEY", "NAME", "HOLDER", "LOCKED_UNTIL"], ["NAME_KEY"]);

    /// <summary>
    /// Gives a lock back: free from now on, and still the row of the lock.
    /// <para>Parameters: NAME_KEY, HOLDER.</para>
    /// </summary>
    public virtual string LockRelease => "UPDATE " + LockTable + " SET LOCKED_UNTIL = 0 WHERE NAME_KEY = " + Key + " AND HOLDER = ?";
}
