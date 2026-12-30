namespace EasySsf.Transmitter.Data;

/// <summary>
/// What differs between databases in the SQL of the stores: two statements, of which only one is
/// needed.
/// <para>
/// <b>The insert that does nothing when the row is there already.</b> Most databases need nothing
/// special for it. They refuse a duplicate and undo that one statement, which the stores take for
/// "there already": MySQL, MariaDB, Oracle Database, SQL Server and SQLite do, and
/// <see cref="Standard"/> is for them. PostgreSQL gives up the whole transaction of the caller on a
/// refused statement and has <see cref="PostgreSql"/>.
/// </para>
/// <para>
/// <b>The claim that passes over locked rows</b> (<c>SKIP LOCKED</c>), for nodes that look through
/// the outbox at the same time. A dialect without it makes the outbox claim in two steps, which is
/// as safe and slower when many nodes go for the same entries. PostgreSQL and SQL Server have it.
/// MySQL and MariaDB do not, on purpose, as in the Java library: InnoDB locks the rows an update
/// reads, and such claims ran into deadlocks with the statements that record a delivery.
/// </para>
/// <para>
/// An application with another database, or other wishes, derives from this and gives it to the
/// stores, or hands out statements of its own from <see cref="Statements"/>.
/// </para>
/// </summary>
public abstract class SsfDbDialect
{
    /// <summary>
    /// A plain <c>INSERT</c>. A duplicate makes the database refuse the statement, which the
    /// stores take for "there already". Not for a database that gives up the transaction of the
    /// caller on a refused statement, as PostgreSQL does. No claim that passes over locked rows.
    /// <para>
    /// Also the dialect for MySQL and MariaDB. Their <c>INSERT IGNORE</c> ignores more than
    /// duplicates: it turns a value that does not fit its column into a warning and stores it cut
    /// off, and a SET that is cut off must not be stored.
    /// </para>
    /// </summary>
    public static SsfDbDialect Standard { get; } = new StandardDialect();

    /// <summary>
    /// <c>INSERT ... ON CONFLICT DO NOTHING</c>: a duplicate is no error, so a transaction of the
    /// caller goes on. Claims with
    /// <c>UPDATE ... WHERE ID IN (SELECT ... FOR UPDATE SKIP LOCKED)</c>. A value that is compared
    /// with a key is said to be <c>CHAR(64)</c>, see <see cref="KeyParameter"/>.
    /// </summary>
    public static SsfDbDialect PostgreSql { get; } = new PostgreSqlDialect();

    /// <summary>
    /// Microsoft SQL Server. A plain <c>INSERT</c>; a refused duplicate does not end the
    /// transaction of the caller. Claims with the hints of a queue: the rows to take are locked
    /// for the update and rows another claim has locked are passed over
    /// (<c>UPDLOCK, READPAST</c>), as the Java library has it, and with the isolation level said,
    /// as a connection from a pool of .NET may still have the one of a <c>TransactionScope</c>.
    /// The statements that look through the outbox pass over locked rows, see
    /// <see cref="PassingOverLockedRows"/> and <see cref="SqlServerWith"/>.
    /// </summary>
    public static SsfDbDialect SqlServer { get; } = new SqlServerDialect(true);

    /// <summary>
    /// Microsoft SQL Server, with or without statements that pass over locked rows when they look
    /// through the outbox, see <see cref="PassingOverLockedRows"/>; <see cref="SqlServer"/> is the
    /// one with.
    /// </summary>
    /// <param name="passOverLockedRows">
    /// <see langword="false"/> for statements without a hint, which wait for a row another
    /// transaction wrote and has not committed, or read a snapshot where the database has
    /// <c>READ_COMMITTED_SNAPSHOT</c> on
    /// </param>
    public static SsfDbDialect SqlServerWith(bool passOverLockedRows)
    {
        return passOverLockedRows ? SqlServer : new SqlServerDialect(false);
    }

    /// <summary>
    /// The dialect for a database, <see cref="Standard"/> for one without a dialect of its own.
    /// </summary>
    /// <param name="databaseProductName">the name of the database as its provider reports it, may be <see langword="null"/></param>
    public static SsfDbDialect Of(string? databaseProductName)
    {
        string name = databaseProductName ?? "";
        if (name.Contains("postgres", StringComparison.OrdinalIgnoreCase))
        {
            return PostgreSql;
        }
        if (name.Contains("sql server", StringComparison.OrdinalIgnoreCase))
        {
            return SqlServer;
        }
        return Standard;
    }

    /// <summary>
    /// An insert that affects no row, or is refused as a duplicate, when a row with that key
    /// exists.
    /// </summary>
    /// <param name="table">the table</param>
    /// <param name="columns">the columns of the row, each of which gets a <c>?</c></param>
    /// <param name="keyColumns">the columns of the unique key a duplicate violates</param>
    public abstract string InsertIgnoringDuplicates(string table, IReadOnlyList<string> columns, IReadOnlyList<string> keyColumns);

    /// <summary>
    /// The statement that claims entries of the outbox and passes over the rows another claim is
    /// taking.
    /// </summary>
    /// <param name="table">the table of the outbox</param>
    /// <param name="candidates">
    /// a query for the identifiers of the entries to claim, the first to take first:
    /// <c>SELECT o.ID FROM &lt;table&gt; o WHERE ... ORDER BY ...</c>, with <c>?</c> placeholders
    /// of its own
    /// </param>
    /// <param name="limit">how many entries to claim at most</param>
    /// <returns>
    /// an update that sets <c>CLAIM_TOKEN</c> and <c>CLAIMED_UNTIL</c>, in that order and before
    /// the placeholders of the query, on the first <paramref name="limit"/> entries of the query
    /// that no other statement has locked; <see langword="null"/> if the database cannot do that
    /// in one statement, which is the default
    /// </returns>
    public virtual string? ClaimSkippingLocked(string table, string candidates, int limit)
    {
        return null;
    }

    /// <summary>
    /// What follows the name of a table in a statement that passes over the rows another
    /// transaction has locked instead of waiting for them, with the blank before it. For a
    /// database on which a statement waits for a row that was written and not committed: with its
    /// default isolation Microsoft SQL Server does, and a SET an application queued in a
    /// transaction of its own is such a row, which a look through the outbox, a poll and the
    /// counts would wait for until that transaction ends
    /// (<c>WITH (READCOMMITTEDLOCK, READPAST)</c>). A row another statement of the stores is
    /// changing at that instant is passed over as well, and is found with the next look. Most
    /// databases read what was committed and need nothing, which is this default.
    /// </summary>
    public virtual string PassingOverLockedRows => "";

    /// <summary>
    /// A placeholder for a value that is compared with a column ending in <c>_KEY</c>, which is
    /// <c>CHAR(64)</c>: <c>?</c> unless the database needs to be told the type. PostgreSQL does
    /// (<see cref="PostgreSql"/>): its .NET provider sends a string as <c>text</c>, and a
    /// <c>CHAR</c> column that is compared with <c>text</c> is compared as text, by which no index
    /// on the column is used and every look-up by a key reads the whole table.
    /// </summary>
    public virtual string KeyParameter => "?";

    /// <summary>
    /// The statements of the stores for this dialect: every statement the stores run, by name. By
    /// default the statements of the library, which ask this dialect for the two that differ
    /// between databases. A dialect of an installation overrides this to hand out statements of
    /// its own, and so is the one place where its SQL is decided.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    public virtual SsfTransmitterDbStatements Statements(string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix)
    {
        return new SsfTransmitterDbStatements(this, tablePrefix);
    }

    /// <summary>
    /// <c>INSERT INTO table (columns) VALUES (?, ...)</c> and what follows it.
    /// </summary>
    protected static string Insert(string table, IReadOnlyList<string> columns, string suffix = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(columns);
        return "INSERT INTO " + table + " (" + string.Join(", ", columns) + ") VALUES (" + string.Join(", ", Enumerable.Repeat("?", columns.Count)) + ")"
            + suffix;
    }

    private sealed class StandardDialect : SsfDbDialect
    {
        public override string InsertIgnoringDuplicates(string table, IReadOnlyList<string> columns, IReadOnlyList<string> keyColumns)
        {
            return Insert(table, columns);
        }
    }

    private sealed class PostgreSqlDialect : SsfDbDialect
    {
        public override string KeyParameter => "CAST(? AS CHAR(64))";

        public override string InsertIgnoringDuplicates(string table, IReadOnlyList<string> columns, IReadOnlyList<string> keyColumns)
        {
            ArgumentNullException.ThrowIfNull(keyColumns);
            return Insert(table, columns, " ON CONFLICT (" + string.Join(", ", keyColumns) + ") DO NOTHING");
        }

        public override string? ClaimSkippingLocked(string table, string candidates, int limit)
        {
            return "UPDATE " + table + " SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID IN (" + candidates + " LIMIT "
                + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + " FOR UPDATE OF o SKIP LOCKED)";
        }
    }

    private sealed class SqlServerDialect(bool passOverLockedRows) : SsfDbDialect
    {
        // READCOMMITTEDLOCK: READPAST alone is refused where the database reads a snapshot
        // (READ_COMMITTED_SNAPSHOT)
        public override string PassingOverLockedRows => passOverLockedRows ? " WITH (READCOMMITTEDLOCK, READPAST)" : "";

        public override string InsertIgnoringDuplicates(string table, IReadOnlyList<string> columns, IReadOnlyList<string> keyColumns)
        {
            return Insert(table, columns);
        }

        public override string? ClaimSkippingLocked(string table, string candidates, int limit)
        {
            ArgumentNullException.ThrowIfNull(candidates);
            string from = "SELECT o.ID FROM " + table + " o";
            if (!candidates.StartsWith(from, StringComparison.Ordinal))
            {
                return null;
            }
            // READPAST is refused under SERIALIZABLE, and a connection that comes from the pool may
            // still have the isolation level of a transaction of the application that used it
            // before: that of a TransactionScope is SERIALIZABLE unless it says otherwise. The
            // claim is no part of such a transaction and says the level it needs
            return "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; UPDATE " + table
                + " WITH (READPAST) SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID IN (SELECT TOP ("
                + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + ") o.ID FROM " + table + " o WITH (UPDLOCK, READPAST, ROWLOCK)"
                + candidates[from.Length..] + ")";
        }
    }
}
