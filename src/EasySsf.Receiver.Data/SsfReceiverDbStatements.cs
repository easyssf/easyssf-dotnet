namespace EasySsf.Receiver.Data;

/// <summary>
/// The SQL of the stores of the receiver, a member for every statement, each with the statement
/// the stores run when nobody says otherwise. An installation that needs another statement
/// overrides its member: a hint for the optimizer, a table that is partitioned or has columns of
/// its own. The stores are given the statements, and <c>AddDatabaseStores()</c> takes a service of
/// this type. As <c>SsfReceiverJdbcStatements</c> of easyssf for Java, whose tables these are.
/// <para>
/// <b>What a statement has to keep.</b> The stores bind the parameters by position, in the order
/// the member names them, and read the rows of a query by position, in the order of the columns
/// the member names. An insert has to be refused for a row that is there, as the stores tell a
/// second delivery and a second instance by that. A statement that changes rows names the state a
/// row has to be in, in its <c>WHERE</c>: the stores go by the number of rows that were changed to
/// tell whether a claim still is theirs, and which of two revocations is the more recent. Leave
/// those conditions in.
/// </para>
/// <para>
/// The statements are the same for every database the stores are tested with. What creates the
/// tables, and what checks them, is <see cref="DbSsfSchema"/> and not part of this.
/// </para>
/// </summary>
public class SsfReceiverDbStatements
{
    /// <summary>
    /// The state of a SET whose handlers are running.
    /// </summary>
    public const string StateInProgress = "IN_PROGRESS";

    /// <summary>
    /// The state of a SET whose handlers are done.
    /// </summary>
    public const string StateProcessed = "PROCESSED";

    /// <param name="tablePrefix">the prefix of the table names, <c>EASYSSF_</c> by default</param>
    /// <exception cref="ArgumentException">if the prefix is no part of a name</exception>
    public SsfReceiverDbStatements(string tablePrefix = DbSsfSchema.DefaultTablePrefix)
    {
        // refused here if it is not a name, and not with the first statement
        _ = DbSsfSchema.ProcessedSetTable(tablePrefix);
        TablePrefix = tablePrefix;
    }

    /// <summary>
    /// The prefix of the table names.
    /// </summary>
    public string TablePrefix { get; }

    /// <summary>
    /// The name of the table of the processed SETs.
    /// </summary>
    public virtual string ProcessedSetTable => DbSsfSchema.ProcessedSetTable(TablePrefix);

    /// <summary>
    /// The name of the table of the acknowledgements of polled SETs.
    /// </summary>
    public virtual string PollAckTable => DbSsfSchema.PollAckTable(TablePrefix);

    /// <summary>
    /// The name of the table of the revocations.
    /// </summary>
    public virtual string RevocationTable => DbSsfSchema.RevocationTable(TablePrefix);

    /// <summary>
    /// That many placeholders, as in <c>?, ?, ?</c>.
    /// </summary>
    public static string Placeholders(int count)
    {
        return string.Join(", ", Enumerable.Repeat("?", count));
    }

    // ---- the processed sets

    /// <summary>
    /// Claims a SET, or records one as processed; refused by the primary key when the SET is there
    /// already, which is how a second delivery is told.
    /// <para>Parameters: ISSUER, JTI, STATE, STATE_CHANGED_AT.</para>
    /// </summary>
    public virtual string ProcessedSetInsert => "INSERT INTO " + ProcessedSetTable + " (ISSUER, JTI, STATE, STATE_CHANGED_AT) VALUES (?, ?, ?, ?)";

    /// <summary>
    /// The state of a SET and since when it has it: two columns, <c>STATE</c> and
    /// <c>STATE_CHANGED_AT</c>.
    /// <para>Parameters: ISSUER, JTI.</para>
    /// </summary>
    public virtual string ProcessedSetSelect => "SELECT STATE, STATE_CHANGED_AT FROM " + ProcessedSetTable + " WHERE ISSUER = ? AND JTI = ?";

    /// <summary>
    /// Takes a claim over or renews it: both move the token of the claim, its
    /// <c>STATE_CHANGED_AT</c>, forward, and only if it still is the one that is named.
    /// <para>Parameters: the new STATE_CHANGED_AT, ISSUER, JTI, the STATE_CHANGED_AT until now.</para>
    /// </summary>
    public virtual string ProcessedSetMoveClaim => "UPDATE " + ProcessedSetTable + " SET STATE_CHANGED_AT = ? WHERE ISSUER = ? AND JTI = ? AND STATE = '"
        + StateInProgress + "' AND STATE_CHANGED_AT = ?";

    /// <summary>
    /// Records that the handlers of a SET are done, if the claim still is the one that is named.
    /// <para>Parameters: the new STATE_CHANGED_AT, ISSUER, JTI, the STATE_CHANGED_AT of the claim.</para>
    /// </summary>
    public virtual string ProcessedSetMarkProcessed => "UPDATE " + ProcessedSetTable + " SET STATE = '" + StateProcessed
        + "', STATE_CHANGED_AT = ? WHERE ISSUER = ? AND JTI = ? AND STATE = '" + StateInProgress + "' AND STATE_CHANGED_AT = ?";

    /// <summary>
    /// Forgets a claim whose handlers failed, so that the SET is handled when it is delivered
    /// again; only if the claim still is the one that is named.
    /// <para>Parameters: ISSUER, JTI, the STATE_CHANGED_AT of the claim.</para>
    /// </summary>
    public virtual string ProcessedSetDelete => "DELETE FROM " + ProcessedSetTable + " WHERE ISSUER = ? AND JTI = ? AND STATE = '" + StateInProgress
        + "' AND STATE_CHANGED_AT = ?";

    /// <summary>
    /// Removes what was kept for the retention time.
    /// <para>Parameters: the STATE_CHANGED_AT they have to be older than.</para>
    /// </summary>
    public virtual string ProcessedSetDeleteExpired => "DELETE FROM " + ProcessedSetTable + " WHERE STATE_CHANGED_AT < ?";

    // ---- the acknowledgements of polled sets

    /// <summary>
    /// Notes a SET to acknowledge, or to report an error for, with the next poll request (RFC
    /// 8936, section 2.4); refused by the primary key when it is noted already.
    /// <para>Parameters: ISSUER, JTI, ERROR_CODE, ERROR_DESCRIPTION, RECORDED_AT.</para>
    /// </summary>
    public virtual string PollAckInsert => "INSERT INTO " + PollAckTable + " (ISSUER, JTI, ERROR_CODE, ERROR_DESCRIPTION, RECORDED_AT) VALUES (?, ?, ?, ?, ?)";

    /// <summary>
    /// What is to be acknowledged to a transmitter, the oldest first: three columns, <c>JTI</c>,
    /// <c>ERROR_CODE</c> and <c>ERROR_DESCRIPTION</c>. The store limits the rows by reading no
    /// further, as the SQL for a limit differs between databases.
    /// <para>Parameters: ISSUER.</para>
    /// </summary>
    public virtual string PollAckSelect => "SELECT JTI, ERROR_CODE, ERROR_DESCRIPTION FROM " + PollAckTable + " WHERE ISSUER = ? ORDER BY RECORDED_AT, JTI";

    /// <summary>
    /// Removes what a transmitter was told.
    /// <para>Parameters: ISSUER, a JTI for each acknowledgement.</para>
    /// </summary>
    /// <param name="jtis">how many acknowledgements the statement removes</param>
    public virtual string PollAckDelete(int jtis)
    {
        return "DELETE FROM " + PollAckTable + " WHERE ISSUER = ? AND JTI IN (" + Placeholders(jtis) + ")";
    }

    /// <summary>
    /// How much waits to be acknowledged to a transmitter: one row, one number.
    /// <para>Parameters: ISSUER.</para>
    /// </summary>
    public virtual string PollAckCount => "SELECT COUNT(*) FROM " + PollAckTable + " WHERE ISSUER = ?";

    /// <summary>
    /// Removes what was never acknowledged and was kept for the retention time.
    /// <para>Parameters: the RECORDED_AT they have to be older than.</para>
    /// </summary>
    public virtual string PollAckDeleteExpired => "DELETE FROM " + PollAckTable + " WHERE RECORDED_AT < ?";

    // ---- the revocations

    /// <summary>
    /// Records that a session or the tokens of a subject are revoked; refused by the primary key
    /// when there is a revocation already.
    /// <para>Parameters: KIND, ISSUER, ID, REVOKED_AT, EXPIRES_AT.</para>
    /// </summary>
    public virtual string RevocationInsert => "INSERT INTO " + RevocationTable + " (KIND, ISSUER, ID, REVOKED_AT, EXPIRES_AT) VALUES (?, ?, ?, ?, ?)";

    /// <summary>
    /// Moves a revocation that is there and is not more recent to a later time; an event that was
    /// delivered late changes no row and so does not shorten a more recent revocation. The
    /// revocation is kept until the later of the two times it and the row have for that: an
    /// instance that began before another one must not shorten what the other one wrote.
    /// <para>Parameters: REVOKED_AT, EXPIRES_AT, EXPIRES_AT, KIND, ISSUER, ID, REVOKED_AT.</para>
    /// </summary>
    public virtual string RevocationUpdate => "UPDATE " + RevocationTable
        + " SET REVOKED_AT = ?, EXPIRES_AT = CASE WHEN EXPIRES_AT > ? THEN EXPIRES_AT ELSE ? END"
        + " WHERE KIND = ? AND ISSUER = ? AND ID = ? AND REVOKED_AT <= ?";

    /// <summary>
    /// Keeps a revocation that is more recent for longer, without changing since when it counts,
    /// and never for less long than it is kept already. A row that is older, of the same time, or
    /// kept for as long already is not changed: a row another instance inserted in between, with
    /// an earlier time, is none for this statement and is taken by <see cref="RevocationUpdate"/>
    /// with the next round. That no row changed therefore does not say that there is none: the
    /// store asks with <see cref="RevocationSelectRow"/>.
    /// <para>Parameters: EXPIRES_AT, KIND, ISSUER, ID, REVOKED_AT, EXPIRES_AT.</para>
    /// </summary>
    public virtual string RevocationExtend => "UPDATE " + RevocationTable
        + " SET EXPIRES_AT = ? WHERE KIND = ? AND ISSUER = ? AND ID = ? AND REVOKED_AT > ? AND EXPIRES_AT < ?";

    /// <summary>
    /// The revocation there is for a session or a subject, whether it still counts or not: two
    /// columns, <c>REVOKED_AT</c> and <c>EXPIRES_AT</c>. For the store to tell, when neither update
    /// changed a row, whether the row has what was to be recorded already, a row that is the same
    /// included, which some drivers do not count as changed (MySqlConnector with
    /// <c>UseAffectedRows</c>).
    /// <para>Parameters: KIND, ISSUER, ID.</para>
    /// </summary>
    public virtual string RevocationSelectRow => "SELECT REVOKED_AT, EXPIRES_AT FROM " + RevocationTable + " WHERE KIND = ? AND ISSUER = ? AND ID = ?";

    /// <summary>
    /// Since when the tokens of a subject are revoked: one column, <c>REVOKED_AT</c>.
    /// <para>Parameters: KIND, ISSUER, ID, now.</para>
    /// </summary>
    public virtual string RevocationSelectRevokedAt => "SELECT REVOKED_AT FROM " + RevocationTable + " WHERE KIND = ? AND ISSUER = ? AND ID = ? AND EXPIRES_AT > ?";

    /// <summary>
    /// The revocations that count for a token, by its session, its subject or both: two columns,
    /// <c>KIND</c> and <c>REVOKED_AT</c>. This runs for every request a resource server checks.
    /// <para>Parameters: now, ISSUER, then KIND and ID for each of the identifiers, one or two.</para>
    /// </summary>
    /// <param name="identifiers">how many identifiers the token is asked about by, one or two</param>
    public virtual string RevocationSelect(int identifiers)
    {
        return "SELECT KIND, REVOKED_AT FROM " + RevocationTable + " WHERE EXPIRES_AT > ? AND ISSUER = ? AND ("
            + string.Join(" OR ", Enumerable.Repeat("(KIND = ? AND ID = ?)", identifiers)) + ")";
    }

    /// <summary>
    /// Removes the revocations that no token can be affected by any more.
    /// <para>Parameters: now.</para>
    /// </summary>
    public virtual string RevocationDeleteExpired => "DELETE FROM " + RevocationTable + " WHERE EXPIRES_AT <= ?";
}
