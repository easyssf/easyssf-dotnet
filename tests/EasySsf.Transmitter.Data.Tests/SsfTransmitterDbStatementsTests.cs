using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Receiver.Data.Tests;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Data.Tests;

/// <summary>
/// The SQL of the stores: what differs between databases, and statements of an installation.
/// </summary>
public sealed class SsfTransmitterDbStatementsTests
{
    private const string Issuer = "https://tx.example";

    public static TheoryData<string> Databases => TestDatabase.All;

    [Fact]
    public void PrefixThatIsNoPartOfANameIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new SsfTransmitterDbStatements(SsfDbDialect.Standard, "EASYSSF; DROP TABLE X; --"));
        Assert.Throws<ArgumentException>(() => SsfDbDialect.PostgreSql.Statements("no prefix"));
    }

    [Theory]
    [InlineData("PostgreSQL", "postgresql")]
    [InlineData("Microsoft SQL Server", "sqlserver")]
    [InlineData("MySQL", "standard")]
    [InlineData("MariaDB", "standard")]
    [InlineData("SQLite", "standard")]
    [InlineData("Oracle", "standard")]
    [InlineData(null, "standard")]
    public void DialectIsChosenByTheNameOfTheDatabase(string? database, string expected)
    {
        SsfDbDialect dialect = SsfDbDialect.Of(database);
        Assert.Same(expected switch { "postgresql" => SsfDbDialect.PostgreSql, "sqlserver" => SsfDbDialect.SqlServer, _ => SsfDbDialect.Standard }, dialect);
    }

    [Fact]
    public void DialectsDifferInTheInsertAndTheClaim()
    {
        string[] columns = ["A", "B"];
        Assert.Equal("INSERT INTO T (A, B) VALUES (?, ?)", SsfDbDialect.Standard.InsertIgnoringDuplicates("T", columns, ["A"]));
        Assert.Equal("INSERT INTO T (A, B) VALUES (?, ?) ON CONFLICT (A) DO NOTHING", SsfDbDialect.PostgreSql.InsertIgnoringDuplicates("T", columns, ["A"]));
        Assert.Equal("INSERT INTO T (A, B) VALUES (?, ?)", SsfDbDialect.SqlServer.InsertIgnoringDuplicates("T", columns, ["A"]));

        string candidates = "SELECT o.ID FROM T o WHERE o.KIND = ? ORDER BY o.ID";
        // MySQL and MariaDB claim in two steps, on purpose
        Assert.Null(SsfDbDialect.Standard.ClaimSkippingLocked("T", candidates, 10));
        Assert.Equal("UPDATE T SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID IN (" + candidates + " LIMIT 10 FOR UPDATE OF o SKIP LOCKED)",
            SsfDbDialect.PostgreSql.ClaimSkippingLocked("T", candidates, 10));
        Assert.Equal("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; UPDATE T WITH (READPAST) SET CLAIM_TOKEN = ?, CLAIMED_UNTIL = ? WHERE ID IN (SELECT TOP (10) o.ID FROM T o WITH (UPDLOCK, READPAST, ROWLOCK)"
            + " WHERE o.KIND = ? ORDER BY o.ID)", SsfDbDialect.SqlServer.ClaimSkippingLocked("T", candidates, 10));
        // a query of an installation the hints cannot be put into
        Assert.Null(SsfDbDialect.SqlServer.ClaimSkippingLocked("T", "SELECT ID FROM T", 10));
    }

    /// <summary>
    /// With its default isolation SQL Server has a statement wait for a row another transaction
    /// wrote and has not committed, a SET an application queued in a transaction of its own for
    /// instance: the statements that look through the outbox pass over such rows there, and
    /// nowhere else, where nothing waits.
    /// </summary>
    [Fact]
    public void StatementsThatLookThroughTheOutboxPassOverLockedRowsOnSqlServerOnly()
    {
        const string hint = " WITH (READCOMMITTEDLOCK, READPAST)";
        SsfTransmitterDbStatements sqlServer = SsfDbDialect.SqlServer.Statements("T_");
        Assert.Equal(hint, SsfDbDialect.SqlServer.PassingOverLockedRows);
        Assert.Equal("T_OUTBOX" + hint, sqlServer.OutboxRead);
        foreach (string looking in new[]
        {
            sqlServer.OutboxSelectWaiting, sqlServer.OutboxSelectPending, sqlServer.OutboxSelectAll, sqlServer.OutboxSelectHeldStreams,
            sqlServer.OutboxSelectByStatus, sqlServer.OutboxCount,
        })
        {
            Assert.Contains(" FROM T_OUTBOX" + hint + " WHERE ", looking);
        }
        // what a look gives up and removes is no row a transaction still holds
        Assert.Contains(" FROM T_OUTBOX" + hint + " WHERE ", sqlServer.OutboxSelectWaitingTooLong);
        // one entry, by its ID
        Assert.DoesNotContain("READPAST", sqlServer.OutboxGiveUpWaiting);
        Assert.StartsWith("DELETE FROM T_OUTBOX" + hint + " WHERE ", sqlServer.OutboxPurge);
        // not what is about one entry, by its key, or changes what waits for a stream: those meet every entry there is
        foreach (string exact in new[]
        {
            sqlServer.OutboxSelectByDedupKey, sqlServer.OutboxSelectOne, sqlServer.OutboxClaim, sqlServer.OutboxDelete, sqlServer.OutboxChangeStatus,
            sqlServer.OutboxRetarget, sqlServer.OutboxDeleteOfStream, sqlServer.OutboxDeleteWaitingOfStream, sqlServer.OutboxUpdate(true),
        })
        {
            Assert.DoesNotContain("READPAST", exact);
        }
        // the dialect without the hints, for a database that reads a snapshot and for whoever wants the statements to wait
        SsfDbDialect plain = SsfDbDialect.SqlServerWith(false);
        Assert.Equal("", plain.PassingOverLockedRows);
        Assert.DoesNotContain("READPAST", plain.Statements("T_").OutboxSelectWaiting);
        Assert.Contains("READPAST", plain.ClaimSkippingLocked("T", "SELECT o.ID FROM T o WHERE o.KIND = ?", 5));
        Assert.Same(SsfDbDialect.SqlServer, SsfDbDialect.SqlServerWith(true));
        // and no other database
        foreach (SsfDbDialect other in new[] { SsfDbDialect.Standard, SsfDbDialect.PostgreSql })
        {
            Assert.Equal("", other.PassingOverLockedRows);
            Assert.Equal("T_OUTBOX", other.Statements("T_").OutboxRead);
        }
    }

    [Fact]
    public void StatementsAskTheDialectForWhatDiffersAndNameTheirTables()
    {
        SsfTransmitterDbStatements standard = new();
        SsfTransmitterDbStatements postgres = SsfDbDialect.PostgreSql.Statements("ACME_");
        Assert.Equal("EASYSSF_OUTBOX", standard.OutboxTable);
        Assert.Equal("ACME_STREAM_SUBJECT", postgres.StreamSubjectTable);
        Assert.DoesNotContain("ON CONFLICT", standard.OutboxInsert(false));
        Assert.EndsWith(" ON CONFLICT (DEDUP_KEY) DO NOTHING", postgres.OutboxInsert(false));
        Assert.EndsWith(" ON CONFLICT (ISSUER_KEY, STREAM_ID) DO NOTHING", postgres.StreamInsert);
        Assert.EndsWith(" ON CONFLICT (ISSUER_KEY, SUBJECT_KEY, STREAM_ID) DO NOTHING", postgres.SubjectInsert);
        Assert.EndsWith(" ON CONFLICT (NAME_KEY) DO NOTHING", postgres.LockInsert);
        // an entry that is settled has one parameter more
        Assert.Equal(standard.OutboxInsert(false).Count(c => c == '?') + 1, standard.OutboxInsert(true).Count(c => c == '?'));
        Assert.Null(standard.OutboxClaimHeads(0, 10));
        Assert.Contains("SKIP LOCKED", postgres.OutboxClaimHeads(0, 10));
        Assert.StartsWith("UPDATE ACME_OUTBOX ", postgres.OutboxClaimHeads(0, 10));
        // a stream that is left out is one parameter more
        Assert.Equal(standard.OutboxSelectHeads(0).Count(c => c == '?') + 3, standard.OutboxSelectHeads(3).Count(c => c == '?'));
    }

    /// <summary>
    /// The stores run what they are given: tables of another prefix, and a statement of the
    /// installation in the place of the one of the library.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StoresRunTheStatementsOfAnInstallation(string kind)
    {
        await using TestDatabase database = await TestDatabase.OpenAsync(kind);
        await DbSsfTransmitterSchema.MigrateAsync(database.Db, "ACME_");
        Recording statements = new(SsfDbDialect.Of(await database.Db.DatabaseProductNameAsync()), "ACME_");
        DbSsfStreamStore streams = new(database.Db, Issuer, statements);
        DbSsfOutboxStore outbox = new(database.Db, Issuer, statements);
        DbSsfTransmitterLock transmitterLock = new(database.Db, statements);

        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        await streams.SaveAsync(new SsfEventStream("stream-1", "receiver", SsfStreamRequest.Poll([], null), [SsfEventTypes.CaepSessionRevoked],
            SsfStreamState.Enabled, null, 0, now, now, null));
        Assert.NotNull(await streams.FindAsync("stream-1"));
        SsfOutboxEntry entry = new("stream-1", "jti-1", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0, SsfOutboxStatus.Pending, 0, now, null, now, null, true);
        Assert.True(await outbox.AddAsync(entry));
        Assert.False(await outbox.AddAsync(entry));
        // the statement of the installation, with its hint
        Assert.Equal("jti-1", Assert.Single(await outbox.ListAsync()).Jti);
        Assert.Equal(1, statements.Listed);
        Assert.Equal("jti-1", Assert.Single(await outbox.DueAsync(now, 10)).Jti);
        Assert.Empty(await outbox.DueAsync(now, 10));
        Assert.True(await transmitterLock.TryAcquireAsync("streams", "node-1", TimeSpan.FromSeconds(30)));
        Assert.False(await transmitterLock.TryAcquireAsync("streams", "node-2", TimeSpan.FromSeconds(30)));

        Assert.Equal(1, await database.CountAsync("ACME_OUTBOX"));
        Assert.Equal(1, await database.CountAsync("ACME_STREAM"));
        Assert.Equal(1, await database.CountAsync("ACME_LOCK"));
        Assert.False(await database.Db.TableExistsAsync("EASYSSF_OUTBOX"));
    }

    private sealed class Recording(SsfDbDialect dialect, string tablePrefix) : SsfTransmitterDbStatements(dialect, tablePrefix)
    {
        public int Listed { get; private set; }

        public override string OutboxSelectAll
        {
            get
            {
                Listed++;
                return "SELECT /* all of one transmitter */ " + OutboxColumns + " FROM " + OutboxTable + " WHERE ISSUER_KEY = ? ORDER BY CREATED_AT, ID";
            }
        }
    }
}
