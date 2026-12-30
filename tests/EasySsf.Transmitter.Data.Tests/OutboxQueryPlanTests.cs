using System.Diagnostics;
using System.Globalization;
using System.Text;

using EasySsf.Receiver.Data.Tests;

namespace EasySsf.Transmitter.Data.Tests;

/// <summary>
/// A theory that only runs when <c>EASYSSF_DATABASE_PERFORMANCE_TESTS</c> is set: it loads a large
/// table into PostgreSQL, MySQL and MariaDB in Docker and takes a while.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DatabasePerformanceTheoryAttribute : TheoryAttribute
{
    public const string Variable = "EASYSSF_DATABASE_PERFORMANCE_TESTS";

    public DatabasePerformanceTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable}=true to load a large outbox into the databases in Docker and look at their query plans";
        }
    }
}

/// <summary>
/// How the databases plan the statements of the outbox when the table is large: none of the
/// statements a look through the outbox runs may read the whole table. The outbox is loaded with
/// what a busy transmitter has, most of it delivered and kept for a while, some of it waiting, a
/// little claimed and given up, for many streams. The plans and how long the statements take are
/// written to <c>outbox-query-plans-&lt;database&gt;.txt</c> next to the test assembly, for a
/// person to read: the times say nothing by themselves, they differ with the machine.
/// <para>
/// No build runs it. The number of entries is <c>EASYSSF_TEST_OUTBOX_ENTRIES</c>, 200000 by
/// default. Run it when a statement of the outbox or one of its indexes changes.
/// </para>
/// </summary>
public sealed class OutboxQueryPlanTests
{
    private const string Table = "EASYSSF_OUTBOX";

    /// <summary>the streams the entries are for, of both kinds</summary>
    private const int Owners = 400;

    private const long Now = 1_800_000_000_000L;

    private static readonly int Entries = int.TryParse(Environment.GetEnvironmentVariable("EASYSSF_TEST_OUTBOX_ENTRIES"), out int entries) ? entries : 200_000;

    [DatabasePerformanceTheory]
    [InlineData(TestDatabase.Postgres)]
    [InlineData(TestDatabase.MySql)]
    [InlineData(TestDatabase.MariaDb)]
    public async Task StatementsOfALookThroughTheOutboxDoNotReadTheWholeOutbox(string kind)
    {
        await using TestDatabase database = await TestDatabase.OpenAsync(kind);
        await DbSsfTransmitterSchema.MigrateAsync(database.Db);
        await LoadAsync(database);
        // what the planner goes by
        await database.ExecuteAsync((kind == TestDatabase.Postgres) ? "ANALYZE " + Table : "ANALYZE TABLE " + Table);
        SsfTransmitterDbStatements sql = await SsfTransmitterDbStatements.OfAsync(database.Db);
        string issuer = Pad("issuer-1");
        string owner = Pad("owner-7");
        List<(string Name, string Sql, object?[] Args)> statements =
        [
            ("due", sql.OutboxSelectDue, ["SET_PUSH", "PENDING", Now, issuer, Now]),
            ("heldStreams", sql.OutboxSelectHeldStreams, ["SET_POLL", "HELD", issuer]),
            ("waitingOfStream", sql.OutboxSelectWaiting, [issuer, owner, "PENDING", "HELD"]),
            ("giveUpWaiting", sql.OutboxGiveUpWaiting, ["DEAD", "too old", Now, "SET_POLL", "PENDING", issuer, Now - 86_400_000L, Now]),
            ("purge", sql.OutboxPurge, ["SET_PUSH", issuer, "DELIVERED", Now - 3_600_000L]),
            ("holdOfStream", sql.OutboxChangeStatus, ["HELD", issuer, owner, "PENDING", "urn:none"]),
            ("retargetOfStream", sql.OutboxRetarget, ["SET_POLL", issuer, owner, "PENDING", "HELD"]),
            ("deadLetters", sql.OutboxSelectByStatus, [issuer, "DEAD"]),
            ("byDedupKey", sql.OutboxSelectByDedupKey, [Pad("dedup-4711")]),
            ("count", sql.OutboxCount, ["SET_PUSH", issuer]),
        ];
        if (sql.OutboxClaimDue(100) is { } claimDue)
        {
            statements.Insert(1, ("claimDue", claimDue, ["another-look", Now + 30_000, "SET_PUSH", "PENDING", Now, issuer, Now]));
        }
        StringBuilder report = new();
        report.Append(CultureInfo.InvariantCulture, $"{kind}, {Entries} entries, {Owners} streams\n");
        foreach (string count in await database.QueryAsync(
            "SELECT KIND, STATUS, COUNT(*) FROM " + Table + " GROUP BY KIND, STATUS ORDER BY KIND, STATUS",
            reader => reader.GetString(0) + " " + reader.GetString(1) + " " + Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)))
        {
            report.Append(count).Append('\n');
        }
        report.Append('\n');
        List<string> wholeTable = [];
        foreach ((string name, string text, object?[] args) in statements)
        {
            IReadOnlyList<Dictionary<string, string>> plan = await database.QueryAsync("EXPLAIN " + text, reader =>
            {
                Dictionary<string, string> row = new(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (!reader.IsDBNull(i))
                    {
                        row[reader.GetName(i)] = Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";
                    }
                }
                return row;
            }, args);
            bool scan = ReadsTheWholeTable(kind, plan);
            report.Append("== ").Append(name).Append(scan ? "   <-- reads the whole table" : "").Append('\n').Append(text).Append('\n');
            foreach (Dictionary<string, string> row in plan)
            {
                report.Append("   ").AppendJoin(", ", row.Select(column => column.Key + "=" + column.Value)).Append('\n');
            }
            if (text.StartsWith("SELECT", StringComparison.Ordinal))
            {
                report.Append(CultureInfo.InvariantCulture, $"   {await MillisAsync(database, text, args)} ms (median of 5)\n");
            }
            report.Append('\n');
            if (scan)
            {
                wholeTable.Add(name);
            }
        }
        string file = Path.Combine(AppContext.BaseDirectory, "outbox-query-plans-" + kind + ".txt");
        await File.WriteAllTextAsync(file, report.ToString());
        // the count for the metrics reads every entry by what it asks, and is asked every ten
        // seconds at most; everything else finds its entries by an index
        Assert.True(wholeTable.All(name => name == "count"),
            "Statements that read the whole outbox on " + kind + ": " + string.Join(", ", wholeTable) + ", see " + file + "\n" + report);
    }

    /// <summary>
    /// Entries by their number: nine in ten delivered, of the rest most waiting, some held, a few
    /// given up, and of those that wait one in fifty claimed by another look.
    /// </summary>
    private static async Task LoadAsync(TestDatabase database)
    {
        const string digits = "(SELECT 0 AS d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4"
            + " UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9)";
        const string numbers = "(SELECT a.d + 10 * b.d + 100 * c.d + 1000 * e.d + 10000 * f.d + 100000 * g.d AS n FROM " + digits + " a CROSS JOIN "
            + digits + " b CROSS JOIN " + digits + " c CROSS JOIN " + digits + " e CROSS JOIN " + digits + " f CROSS JOIN " + digits + " g) numbers";
        const string status = "CASE WHEN MOD(n, 100) < 90 THEN 'DELIVERED' WHEN MOD(n, 100) < 97 THEN 'PENDING' WHEN MOD(n, 100) < 99 THEN 'HELD' ELSE 'DEAD' END";
        const string claimed = "MOD(n, 100) >= 90 AND MOD(n, 100) < 97 AND MOD(n, 5000) < 100";
        static string n(long value) => value.ToString(CultureInfo.InvariantCulture);
        await database.ExecuteAsync("INSERT INTO " + Table + " (ID, KIND, ISSUER_KEY, ISSUER, OWNER_KEY, OWNER_NAME, DEDUP_KEY, CORRELATION_ID, ENTRY_TYPE,"
            + " STATUS, PAYLOAD, ATTEMPTS, NEXT_ATTEMPT_AT, CREATED_AT, SETTLED_AT, CLAIM_TOKEN, CLAIMED_UNTIL) SELECT CONCAT('id-', n),"
            + " CASE WHEN MOD(n, 2) = 0 THEN 'SET_PUSH' ELSE 'SET_POLL' END,"
            + " RPAD(CONCAT('issuer-', MOD(n, 3), '-'), 64, 'x'), CONCAT('https://issuer.example/', MOD(n, 3)),"
            + " RPAD(CONCAT('owner-', MOD(n, " + n(Owners) + "), '-'), 64, 'x'), CONCAT('stream-', MOD(n, " + n(Owners) + ")),"
            + " RPAD(CONCAT('dedup-', n, '-'), 64, 'x'), CONCAT('jti-', n), 'CaepSessionRevoked', " + status + ","
            + " RPAD('set', 900, 'x'), 0, " + n(Now - 1000) + " + MOD(n, 7) * 400, " + n(Now - 7_200_000L) + " + n,"
            + " CASE WHEN MOD(n, 100) < 90 THEN " + n(Now - 3_700_000L) + " + n * (3600000 / " + n(Entries) + ") ELSE NULL END,"
            + " CASE WHEN " + claimed + " THEN 'another-look' ELSE NULL END,"
            + " CASE WHEN " + claimed + " THEN " + n(Now + 30_000) + " ELSE NULL END FROM " + numbers + " WHERE n < " + n(Entries));
    }

    private static string Pad(string key)
    {
        return (key + "-" + new string('x', 64))[..64];
    }

    /// <summary>
    /// PostgreSQL says <c>Seq Scan</c> for a table it reads as a whole; MySQL and MariaDB say
    /// <c>ALL</c> in the column <c>type</c>, and <c>index</c> for an index they read as a whole,
    /// which is as much.
    /// </summary>
    private static bool ReadsTheWholeTable(string kind, IReadOnlyList<Dictionary<string, string>> plan)
    {
        if (kind == TestDatabase.Postgres)
        {
            return plan.Any(row => row.Values.Any(value => value.Contains("Seq Scan", StringComparison.Ordinal)));
        }
        return plan.Any(row => row.TryGetValue("type", out string? type)
            && (type.Equals("ALL", StringComparison.OrdinalIgnoreCase) || type.Equals("index", StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<long> MillisAsync(TestDatabase database, string sql, object?[] args)
    {
        long[] taken = new long[5];
        for (int i = 0; i < taken.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            // as a look does: a batch, and no more of the result
            await database.Db.QueryAsync(sql, 100, reader => reader.GetValue(0), args);
            taken[i] = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(taken);
        return taken[taken.Length / 2];
    }
}
