using System.Data.Common;
using System.Security.Cryptography;

using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// The tests of the database stores, on SQLite and, with <c>EASYSSF_DATABASE_TESTS</c> set, on
/// PostgreSQL, MySQL and MariaDB containers, see <see cref="TestDatabase"/>.
/// </summary>
public sealed class DbSsfStoresTests
{
    private const string Issuer = "https://idp.example";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    private const string Prefix = DbSsfSchema.DefaultTablePrefix;

    [Fact]
    public void SchemaFileMatchesTheStatementsThatCreateTheTables()
    {
        List<string> expected = [.. DbSsfSchema.CreateProcessedSetTable(Prefix), .. DbSsfSchema.CreateRevocationTable(Prefix), .. DbSsfSchema.CreatePollAckTable(Prefix)];
        Assert.Equal(expected.Select(Normalize), DbSsfSchema.Statements(DbSsfSchema.SchemaSql));
        Assert.Equal(["V0_1_0__processed_sets_and_revocations.sql", "V0_3_0__dedup_state_and_poll_acks.sql", "V0_4_0__state_changed_at.sql"],
            DbSsfSchema.Migrations.Select(migration => migration.Name));
    }

    /// <summary>
    /// Oracle Database and Microsoft SQL Server have types of their own: the scripts for them are
    /// the statements the library makes for them, in the migration and in the schema an
    /// installation creates by hand.
    /// </summary>
    [Fact]
    public void ScriptsForOracleAndSqlServerAreTheStatementsMadeForThem()
    {
        foreach ((string product, string schema, string file) in new[]
        {
            ("Oracle", DbSsfSchema.OracleSchemaSql, "schema-oracle.sql"),
            ("Microsoft SQL Server", DbSsfSchema.SqlServerSchemaSql, "schema-sqlserver.sql"),
        })
        {
            List<string> expected =
            [
                .. DbSsfSchema.CreateProcessedSetTable(Prefix, product), .. DbSsfSchema.CreateRevocationTable(Prefix, product),
                .. DbSsfSchema.CreatePollAckTable(Prefix, product),
            ];
            Assert.Equal(expected.Select(Normalize), DbSsfSchema.Statements(schema).Select(Normalize));
            IReadOnlyList<DbSsfVersionedMigration> migrations = DbSsfSchema.VersionedMigrations(Prefix, product);
            Assert.Equal(expected.Select(Normalize), migrations[0].Statements.Select(Normalize));
            // identifiers are exact from the first version on
            Assert.Empty(migrations[1].Statements);
            Assert.Contains(file, DbSsfSchema.SchemaLocationOf(product));
        }
        string oracle = DbSsfSchema.CreateProcessedSetTable(Prefix, "Oracle")[0];
        Assert.Contains("VARCHAR2(255 CHAR)", oracle);
        Assert.Contains("NUMBER(19)", oracle);
        Assert.DoesNotContain("BIGINT", oracle);
        string sqlServer = DbSsfSchema.CreateRevocationTable(Prefix, "Microsoft SQL Server")[0];
        Assert.Contains("ID NVARCHAR(256) COLLATE Latin1_General_100_BIN2 NOT NULL", sqlServer);
        Assert.Contains("KIND NVARCHAR(16) NOT NULL", sqlServer);
        Assert.Contains("PRIMARY KEY NONCLUSTERED", sqlServer);
        Assert.Equal(DbSsfSchema.SchemaLocation, DbSsfSchema.SchemaLocationOf("PostgreSQL"));
        Assert.Equal(DbSsfSchema.SchemaLocation, DbSsfSchema.SchemaLocationOf(null));
        // any other database gets the statements as they are written
        Assert.Equal(DbSsfSchema.CreatePollAckTable(Prefix), DbSsfSchema.CreatePollAckTable(Prefix, "PostgreSQL"));
    }

    /// <summary>
    /// A <c>jti</c> is compared as it is (RFC 7519, section 4.1.7): two that differ in case or in
    /// trailing spaces are two SETs, on every database.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task SetsWhoseJtiDifferInCaseOrTrailingSpacesAreDifferentSets(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        await DiffersInCaseAndTrailingSpacesAsync(stores.DedupStore(), stores.AckStore(), stores.RevocationStore());
    }

    private static async Task DiffersInCaseAndTrailingSpacesAsync(DbSsfJtiDedupStore dedup, DbSsfPollAckStore acks, DbSsfTokenRevocationStore revocations)
    {
        foreach (string jti in new[] { "jti-a", "jti-a ", "jti-a  ", "JTI-A", " jti-a" })
        {
            Assert.True((await dedup.ClaimAsync(Set(jti))).IsNew, "'" + jti + "'");
        }
        Assert.False((await dedup.ClaimAsync(Set("jti-a "))).IsNew);
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-a", null, null));
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-a ", null, null));
        // read back as they were given
        Assert.Equal(["jti-a", "jti-a "], (await acks.PendingAsync(Issuer, 10)).Select(ack => ack.Jti).Order(StringComparer.Ordinal));
        Assert.Equal(2, await acks.CountAsync(Issuer));
        await acks.RemoveAsync(Issuer, ["jti-a "]);
        Assert.Equal(["jti-a"], (await acks.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
        await revocations.RevokeSessionAsync(Issuer, "session-1 ");
        Assert.True(await revocations.IsRevokedAsync(Issuer, "session-1 ", null, null));
        Assert.False(await revocations.IsRevokedAsync(Issuer, "session-1", null, null));
        await revocations.RevokeSubjectAsync(Issuer, "alice ", Now);
        Assert.NotNull(await revocations.GetSubjectRevokedAtAsync(Issuer, "alice "));
        Assert.Null(await revocations.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    /// <summary>
    /// Microsoft SQL Server compares text without its trailing spaces in every collation. The
    /// stores work around that by what they write, which is shown here without such a server: on
    /// columns of SQLite that compare the same way (<c>RTRIM</c>), which the stores refuse as they
    /// are and keep identifiers exactly in once the database is taken for SQL Server.
    /// </summary>
    [Fact]
    public async Task IdentifiersAreKeptWithAnEndWhereADatabaseComparesWithoutTrailingSpaces()
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(TestDatabase.Sqlite);
        foreach (string statement in new[] { DbSsfSchema.CreateProcessedSetTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix), DbSsfSchema.CreatePollAckTable(Prefix) }
            .SelectMany(statements => statements))
        {
            await db.ExecuteAsync(System.Text.RegularExpressions.Regex.Replace(statement, @"(ISSUER|JTI|ID) VARCHAR\(255\) NOT NULL",
                "$1 VARCHAR(256) COLLATE RTRIM NOT NULL"));
        }
        TestClock clock = new(Now);
        // as they are, the tables take "a" and "a " for one, and the stores say so
        Assert.False(await DbSsfSchema.ComparesIdentifiersExactlyAsync(db.Db, DbSsfSchema.ProcessedSetTable(Prefix)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DbSsfJtiDedupStore(db.Db, Prefix, clock).PrepareTableAsync(false).AsTask());

        ISsfDbOperations taken = db.Db.WithDatabase(SsfDbDatabase.SqlServer);
        DbSsfJtiDedupStore dedup = new(taken, Prefix, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfPollAckStore acks = new(taken, Prefix, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfTokenRevocationStore revocations = new(taken, TimeSpan.FromMinutes(10), Prefix, clock);
        foreach (string table in new[] { DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.PollAckTable(Prefix) })
        {
            Assert.True(await DbSsfSchema.ComparesIdentifiersExactlyAsync(taken, table), table);
            Assert.Equal(0, await db.CountAsync(table));
        }
        await dedup.PrepareTableAsync(false);
        await acks.PrepareTableAsync(false);
        await revocations.PrepareTableAsync(false);
        await DiffersInCaseAndTrailingSpacesAsync(dedup, acks, revocations);

        // what the columns keep: every identifier with the end, the issuer as well
        Assert.All(await db.QueryAsync("SELECT ISSUER, JTI FROM EASYSSF_PROCESSED_SET", reader => (reader.GetString(0), reader.GetString(1))), row =>
        {
            Assert.Equal(Issuer + "|", row.Item1);
            Assert.EndsWith("|", row.Item2);
        });
        Assert.Equal(["jti-a|"], await db.QueryAsync("SELECT JTI FROM EASYSSF_POLL_ACK", reader => reader.GetString(0)));
        Assert.Contains("session-1 |", await db.QueryAsync("SELECT ID FROM EASYSSF_REVOCATION", reader => reader.GetString(0)));
        // a claim is completed, renewed and forgotten under what was written
        SsfEventToken set = Set("jti-b ");
        SsfJtiClaim claim = await dedup.ClaimAsync(set);
        SsfJtiClaim renewed = (await dedup.RenewAsync(set, claim))!;
        await dedup.ProcessedAsync(set, renewed);
        Assert.Same(SsfJtiClaim.Processed, await dedup.ClaimAsync(set));
        Assert.True((await dedup.ClaimAsync(Set("jti-b"))).IsNew);
        SsfEventToken forgotten = Set("jti-c ");
        await dedup.ForgetAsync(forgotten, await dedup.ClaimAsync(forgotten));
        Assert.True((await dedup.ClaimAsync(forgotten)).IsNew);
        // an identifier that ends with the end itself is read back as it was
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-d|", null, null));
        Assert.Contains("jti-d|", (await acks.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MigrationScriptsLeadToTheCurrentSchema(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using TestDatabase fresh = await TestDatabase.OpenAsync(database);
        foreach (DbSsfMigration migration in DbSsfSchema.Migrations)
        {
            foreach (string statement in DbSsfSchema.Statements(migration.Sql))
            {
                await fresh.ExecuteAsync(statement);
            }
        }
        // what MySQL and MariaDB need on top, schema-mysql.sql and schema-mariadb.sql
        foreach (string table in new[] { DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.PollAckTable(Prefix) })
        {
            foreach (string statement in DbSsfSchema.ExactIdentifierStatements(table, await fresh.Db.DatabaseProductNameAsync()))
            {
                await fresh.ExecuteAsync(statement);
            }
        }
        // every table has every column of this release: nothing to create or upgrade
        await DbSsfSchema.PrepareTableAsync(fresh.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix),
            DbSsfSchema.ProcessedSetUpgrades(Prefix), false, null);
        await DbSsfSchema.PrepareTableAsync(fresh.Db, DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix), false, null);
        await DbSsfSchema.PrepareTableAsync(fresh.Db, DbSsfSchema.PollAckTable(Prefix), DbSsfSchema.CreatePollAckTable(Prefix), false, null);
        DbSsfJtiDedupStore dedup = new(fresh.Db, Prefix);
        await dedup.PrepareTableAsync(false);
        Assert.True((await dedup.ClaimAsync(Set("jti-1"))).IsNew);
        DbSsfPollAckStore acks = new(fresh.Db, Prefix);
        await acks.PrepareTableAsync(false);
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("jti-1"));
        Assert.Equal(1, await acks.CountAsync(Issuer));
        DbSsfTokenRevocationStore revocations = new(fresh.Db, TimeSpan.FromMinutes(1), Prefix);
        await revocations.PrepareTableAsync(false);
        await revocations.RevokeSessionAsync(Issuer, "s");
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MissingColumnsAreAddedWhereTablesMayBeCreatedAndReportedOtherwise(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        await db.ExecuteAsync("DROP TABLE EASYSSF_PROCESSED_SET");
        foreach (string statement in DbSsfSchema.Statements(DbSsfSchema.Migrations[0].Sql).Where(s => s.Contains("EASYSSF_PROCESSED_SET")))
        {
            await db.ExecuteAsync(statement);
        }
        IReadOnlyList<DbSsfSchemaUpgrade> upgrades = DbSsfSchema.ProcessedSetUpgrades(Prefix);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DbSsfSchema.PrepareTableAsync(db.Db,
            DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix), upgrades, false, "or else").AsTask());
        Assert.Contains("[STATE, STATE_CHANGED_AT]", ex.Message);
        Assert.Contains("ALTER TABLE EASYSSF_PROCESSED_SET ADD STATE", ex.Message);
        Assert.Contains("ALTER TABLE EASYSSF_PROCESSED_SET RENAME COLUMN PROCESSED_AT TO STATE_CHANGED_AT", ex.Message);
        Assert.Contains("migration/", ex.Message);
        Assert.Contains("or else", ex.Message);

        await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix), upgrades, true, null);
        // repeatable
        await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix), upgrades, true, null);
        await stores.MigrateIdentifiersAsync("EASYSSF_PROCESSED_SET");
        await stores.DedupStore().PrepareTableAsync(false);
        Assert.True((await stores.DedupStore().ClaimAsync(Set("jti-1"))).IsNew);
        // the index moved with the column: the retention purge still uses it
        Assert.Single(await db.QueryAsync("SELECT STATE_CHANGED_AT FROM EASYSSF_PROCESSED_SET", reader => Convert.ToInt64(reader.GetValue(0))));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TableOf0dot3dot0IsUpgradedByRenamingTheColumn(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        await db.ExecuteAsync("DROP TABLE EASYSSF_PROCESSED_SET");
        foreach (DbSsfMigration migration in DbSsfSchema.Migrations.Take(2))
        {
            foreach (string statement in DbSsfSchema.Statements(migration.Sql).Where(s => s.Contains("EASYSSF_PROCESSED_SET")))
            {
                await db.ExecuteAsync(statement);
            }
        }
        // a row of the old release keeps its timestamp under the new name (and within the retention)
        long processedAt = Now.AddSeconds(-60).ToUnixTimeMilliseconds();
        await db.UpdateAsync("INSERT INTO EASYSSF_PROCESSED_SET (ISSUER, JTI, STATE, PROCESSED_AT) VALUES (?, ?, ?, ?)", Issuer, "old", "PROCESSED", processedAt);
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stores.DedupStore().PrepareTableAsync(false).AsTask());
        Assert.Contains("[STATE_CHANGED_AT]", ex.Message);
        Assert.Contains("RENAME COLUMN PROCESSED_AT TO STATE_CHANGED_AT", ex.Message);
        await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix),
            DbSsfSchema.ProcessedSetUpgrades(Prefix), true, null);
        Assert.Equal([processedAt], await db.QueryAsync("SELECT STATE_CHANGED_AT FROM EASYSSF_PROCESSED_SET WHERE JTI = ?",
            reader => Convert.ToInt64(reader.GetValue(0)), "old"));
        await stores.MigrateIdentifiersAsync("EASYSSF_PROCESSED_SET");
        await stores.DedupStore().PrepareTableAsync(false);
        Assert.Equal(SsfJtiClaim.Processed, await stores.DedupStore().ClaimAsync(Set("old")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task PreparingTablesIsRepeatableAndReportsMissingTables(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        ISsfDbOperations db = stores.Database.Db;
        await DbSsfSchema.PrepareTableAsync(db, DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix), true, null);
        await DbSsfSchema.PrepareTableAsync(db, DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix), false, null);
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DbSsfSchema.PrepareTableAsync(db,
            DbSsfSchema.RevocationTable("OTHER_"), DbSsfSchema.CreateRevocationTable("OTHER_"), false, null).AsTask());
        Assert.Contains("OTHER_REVOCATION", ex.Message);
        // the schema of this database
        Assert.Contains(DbSsfSchema.SchemaLocationOf(await db.DatabaseProductNameAsync()), ex.Message);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TablePrefixIsConfigurableButRestricted(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        ISsfDbOperations db = stores.Database.Db;
        await DbSsfSchema.PrepareTableAsync(db, DbSsfSchema.ProcessedSetTable("APP_SSF_"),
            DbSsfSchema.CreateProcessedSetTable("APP_SSF_", await db.DatabaseProductNameAsync()), true, null);
        DbSsfJtiDedupStore store = new(db, "APP_SSF_");
        Assert.False(await SeenBeforeAsync(store, Set("jti-1")));
        Assert.Equal(1, await stores.Database.CountAsync("APP_SSF_PROCESSED_SET"));
        Assert.Throws<ArgumentException>(() => new DbSsfJtiDedupStore(db, "X; DROP TABLE Y;"));
        Assert.Throws<ArgumentException>(() => new DbSsfPollAckStore(db, "X Y"));
        Assert.Throws<ArgumentException>(() => new DbSsfTokenRevocationStore(db, TimeSpan.FromMinutes(1), "X-Y"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task IssuerThatTheColumnCannotKeepIsRefusedWithAMessageThatSaysSo(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        // as a poll endpoint with a secret in its query, which the message is not to show
        string longIssuer = "https://idp.example/poll?token=s3cret&pad=" + new string('t', 240);
        Assert.True(longIssuer.Length > 255);
        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => stores.DedupStore().ClaimAsync(Set(longIssuer, "jti-1")).AsTask());
        Assert.Contains("255", ex.Message);
        Assert.Contains(DbSsfSchema.ProcessedSetTable(Prefix), ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
        Assert.DoesNotContain("idp.example", ex.Message);
        DbSsfPollAckStore acks = stores.AckStore();
        ex = await Assert.ThrowsAsync<ArgumentException>(() => acks.RecordAsync(longIssuer, SsfPendingAck.Ack("jti-1")).AsTask());
        Assert.Contains("255", ex.Message);
        Assert.Contains(DbSsfSchema.PollAckTable(Prefix), ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
        Assert.DoesNotContain("idp.example", ex.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => acks.PendingAsync(longIssuer, 10).AsTask());
        // what an integration asks when it starts, through the interfaces of the stores
        ex = await Assert.ThrowsAsync<ArgumentException>(() => ((ISsfJtiDedupStore)stores.DedupStore()).RequireStorableIssuerAsync(longIssuer).AsTask());
        Assert.DoesNotContain("s3cret", ex.Message);
        ex = await Assert.ThrowsAsync<ArgumentException>(() => ((ISsfPollAckStore)acks).RequireStorableIssuerAsync(longIssuer).AsTask());
        Assert.DoesNotContain("s3cret", ex.Message);
        await ((ISsfJtiDedupStore)stores.DedupStore()).RequireStorableIssuerAsync("https://idp.example");
        await ((ISsfPollAckStore)new InMemorySsfPollAckStore()).RequireStorableIssuerAsync(longIssuer);
        await ((ISsfJtiDedupStore)new InMemorySsfJtiDedupStore(10)).RequireStorableIssuerAsync(longIssuer);
        await Assert.ThrowsAsync<ArgumentException>(() => acks.CountAsync(longIssuer).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => acks.RemoveAsync(longIssuer, ["jti-1"]).AsTask());
        // one of 255 characters is kept
        string longest = "https://idp.example/" + new string('t', 235);
        Assert.Equal(255, longest.Length);
        Assert.True((await stores.DedupStore().ClaimAsync(Set(longest, "jti-1"))).IsNew);
        await acks.RecordAsync(longest, SsfPendingAck.Ack("jti-1"));
        Assert.Equal(1, await acks.CountAsync(longest));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task IssuerOfAsManyCharactersAsTheColumnKeepsIsNotRefusedForACharacterThatIsTwoInDotNet(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        // 255 characters as PostgreSQL, MySQL, MariaDB and Oracle Database count them, and 256 for string.Length: a
        // key outside of the Basic Multilingual Plane; as a poll endpoint with a secret in its query
        string issuer = "https://idp.example/\U0001F511?token=s3cret&pad=" + new string('t', 216);
        Assert.Equal(255, issuer.EnumerateRunes().Count());
        Assert.Equal(256, issuer.Length);
        DbSsfPollAckStore acks = stores.AckStore();
        // SQL Server counts as .NET does, and SQLite is taken to
        if (database is not (TestDatabase.Sqlite or TestDatabase.SqlServer))
        {
            Assert.True((await stores.DedupStore().ClaimAsync(Set(issuer, "jti-1"))).IsNew);
            await acks.RecordAsync(issuer, SsfPendingAck.Ack("jti-1"));
            Assert.Single(await acks.PendingAsync(issuer, 10));
            return;
        }
        // any other database is not left to refuse it: its error may quote the value, and with it the secret
        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => stores.DedupStore().ClaimAsync(Set(issuer, "jti-1")).AsTask());
        Assert.Contains("255", ex.Message);
        Assert.Contains("256 as .NET counts them", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
        ex = await Assert.ThrowsAsync<ArgumentException>(() => acks.RecordAsync(issuer, SsfPendingAck.Ack("jti-1")).AsTask());
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task SetIsSeenBeforeOnceItWasRecorded(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore store = stores.DedupStore();
        Assert.False(await SeenBeforeAsync(store, Set("jti-1")));
        Assert.True(await SeenBeforeAsync(store, Set("jti-1")));
        Assert.False(await SeenBeforeAsync(store, Set("jti-2")));
        // a jti is only unique per issuer
        Assert.False(await SeenBeforeAsync(store, Set("https://other.example", "jti-1")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ProcessedSetsAreSharedBetweenInstances(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        Assert.False(await SeenBeforeAsync(stores.DedupStore(), Set("jti-1")));
        Assert.True(await SeenBeforeAsync(stores.DedupStore(), Set("jti-1")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ClaimTellsWhetherAnotherInstanceIsOnTheSet(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore a = stores.DedupStore();
        DbSsfJtiDedupStore b = stores.DedupStore();
        SsfJtiClaim first = await a.ClaimAsync(Set("jti-1"));
        Assert.True(first.IsNew);
        // handled right now by a: b leaves it alone
        Assert.Equal(SsfJtiClaim.InProgress, await b.ClaimAsync(Set("jti-1")));
        Assert.Equal(SsfJtiClaim.InProgress, await a.ClaimAsync(Set("jti-1")));
        await a.ProcessedAsync(Set("jti-1"), first);
        Assert.Equal(SsfJtiClaim.Processed, await b.ClaimAsync(Set("jti-1")));
        // a failed handler forgets the claim, the redelivery is handled
        SsfJtiClaim second = await a.ClaimAsync(Set("jti-2"));
        Assert.True(second.IsNew);
        await a.ForgetAsync(Set("jti-2"), second);
        Assert.True((await b.ClaimAsync(Set("jti-2"))).IsNew);
        Assert.Equal("PROCESSED", await stores.StateAsync("jti-1"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RenewedClaimOutlivesTheLease(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore holder = stores.DedupStore();
        DbSsfJtiDedupStore other = stores.DedupStore();
        holder.Lease = TimeSpan.FromSeconds(30);
        other.Lease = TimeSpan.FromSeconds(30);
        SsfJtiClaim claim = await holder.ClaimAsync(Set("jti-1"));
        stores.Clock.Advance(TimeSpan.FromSeconds(20));
        // the renewed claim carries the new STATE_CHANGED_AT as its token
        SsfJtiClaim renewed = Assert.IsType<SsfJtiClaim>(await holder.RenewAsync(Set("jti-1"), claim));
        Assert.True(renewed.IsNew);
        Assert.NotEqual(claim.Token, renewed.Token);
        // 40 seconds after the claim, 20 after the renewal: still held
        stores.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(SsfJtiClaim.InProgress, await other.ClaimAsync(Set("jti-1")));
        // the old token no longer renews or completes the claim, the renewed one does
        Assert.Null(await holder.RenewAsync(Set("jti-1"), claim));
        await holder.ProcessedAsync(Set("jti-1"), claim);
        Assert.Equal("IN_PROGRESS", await stores.StateAsync("jti-1"));
        // 30 seconds after the renewal: abandoned and taken over
        stores.Clock.Advance(TimeSpan.FromSeconds(10));
        SsfJtiClaim taker = await other.ClaimAsync(Set("jti-1"));
        Assert.True(taker.IsNew);
        Assert.Null(await holder.RenewAsync(Set("jti-1"), renewed));
        await holder.ProcessedAsync(Set("jti-1"), renewed);
        Assert.Equal("IN_PROGRESS", await stores.StateAsync("jti-1"));
        await other.ProcessedAsync(Set("jti-1"), taker);
        Assert.Equal("PROCESSED", await stores.StateAsync("jti-1"));
        Assert.Null(await other.RenewAsync(Set("jti-1"), taker));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task AbandonedClaimIsTakenOverAfterTheLease(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore crashed = stores.DedupStore();
        DbSsfJtiDedupStore survivor = stores.DedupStore();
        crashed.Lease = TimeSpan.FromSeconds(30);
        survivor.Lease = TimeSpan.FromSeconds(30);
        SsfJtiClaim abandoned = await crashed.ClaimAsync(Set("jti-1"));
        Assert.True(abandoned.IsNew);
        stores.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(SsfJtiClaim.InProgress, await survivor.ClaimAsync(Set("jti-1")));
        stores.Clock.Advance(TimeSpan.FromSeconds(1));
        SsfJtiClaim takenOver = await survivor.ClaimAsync(Set("jti-1"));
        Assert.True(takenOver.IsNew);
        Assert.NotEqual(abandoned.Token, takenOver.Token);
        // the take-over renewed the claim
        Assert.Equal(SsfJtiClaim.InProgress, await crashed.ClaimAsync(Set("jti-1")));
        await survivor.ProcessedAsync(Set("jti-1"), takenOver);
        Assert.Equal(SsfJtiClaim.Processed, await crashed.ClaimAsync(Set("jti-1")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task LateInstanceCanNeitherCompleteNorForgetAClaimTakenOverFromIt(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore late = stores.DedupStore();
        DbSsfJtiDedupStore current = stores.DedupStore();
        SsfJtiClaim lateClaim = await late.ClaimAsync(Set("jti-1"));
        stores.Clock.Advance(TimeSpan.FromSeconds(60));
        SsfJtiClaim currentClaim = await current.ClaimAsync(Set("jti-1"));
        Assert.True(currentClaim.IsNew);
        // the late instance's handlers succeed after the lease: the SET belongs to the current
        // holder, whose claim stays as it is
        await late.ProcessedAsync(Set("jti-1"), lateClaim);
        Assert.Equal("IN_PROGRESS", await stores.StateAsync("jti-1"));
        Assert.Equal(SsfJtiClaim.InProgress, await late.ClaimAsync(Set("jti-1")));
        // the late instance's handlers fail: the current claim is not deleted
        await late.ForgetAsync(Set("jti-1"), lateClaim);
        Assert.Equal("IN_PROGRESS", await stores.StateAsync("jti-1"));
        await current.ProcessedAsync(Set("jti-1"), currentClaim);
        Assert.Equal("PROCESSED", await stores.StateAsync("jti-1"));
        // and a processed SET is not forgotten by a stale failure either
        await late.ForgetAsync(Set("jti-1"), lateClaim);
        await current.ForgetAsync(Set("jti-1"), currentClaim);
        Assert.Equal("PROCESSED", await stores.StateAsync("jti-1"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ProcessedAfterThePurgeRecordsTheSetAgain(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore store = stores.DedupStore();
        SsfJtiClaim claim = await store.ClaimAsync(Set("jti-1"));
        await stores.Database.UpdateAsync("DELETE FROM EASYSSF_PROCESSED_SET");
        await store.ProcessedAsync(Set("jti-1"), claim);
        Assert.Equal(SsfJtiClaim.Processed, await store.ClaimAsync(Set("jti-1")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TableOfAnOldReleaseIsRejectedWithTheStatementsToRun(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        await db.ExecuteAsync("DROP TABLE EASYSSF_PROCESSED_SET");
        await db.ExecuteAsync("CREATE TABLE EASYSSF_PROCESSED_SET (ISSUER VARCHAR(255) NOT NULL, JTI VARCHAR(255) NOT NULL, "
            + "PROCESSED_AT BIGINT NOT NULL, CONSTRAINT EASYSSF_PROCESSED_SET_PK PRIMARY KEY (ISSUER, JTI))");
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stores.DedupStore().PrepareTableAsync(false).AsTask());
        Assert.Contains("ALTER TABLE EASYSSF_PROCESSED_SET ADD STATE", ex.Message);
        Assert.Contains("RENAME COLUMN PROCESSED_AT TO STATE_CHANGED_AT", ex.Message);
        Assert.Contains("migration/", ex.Message);
        await db.ExecuteAsync("ALTER TABLE EASYSSF_PROCESSED_SET ADD STATE VARCHAR(16) DEFAULT 'PROCESSED' NOT NULL");
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stores.DedupStore().PrepareTableAsync(false).AsTask());
        Assert.Contains("[STATE_CHANGED_AT]", ex.Message);
        await db.ExecuteAsync("ALTER TABLE EASYSSF_PROCESSED_SET RENAME COLUMN PROCESSED_AT TO STATE_CHANGED_AT");
        // what MySQL and MariaDB need on top
        await stores.MigrateIdentifiersAsync("EASYSSF_PROCESSED_SET");
        await stores.DedupStore().PrepareTableAsync(false);
        Assert.True((await stores.DedupStore().ClaimAsync(Set("jti-1"))).IsNew);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ForgottenSetIsNotSeenBefore(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore store = stores.DedupStore();
        SsfJtiClaim claim = await store.ClaimAsync(Set("jti-1"));
        await store.ForgetAsync(Set("jti-1"), claim);
        Assert.False(await SeenBeforeAsync(store, Set("jti-1")));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ProcessedSetsAreForgottenAfterTheRetentionTime(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore store = stores.DedupStore();
        await store.ProcessedAsync(Set("jti-1"), await store.ClaimAsync(Set("jti-1")));
        stores.Clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal(SsfJtiClaim.Processed, await store.ClaimAsync(Set("jti-1")));
        stores.Clock.Advance(TimeSpan.FromHours(2));
        Assert.True((await store.ClaimAsync(Set("jti-1"))).IsNew);
        Assert.Equal(1, await stores.Database.CountAsync("EASYSSF_PROCESSED_SET"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevokedSessionRevokesItsTokensWheneverTheyWereIssued(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        await store.RevokeSessionAsync(Issuer, "session-1");
        Assert.True(await store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.True(await store.IsRevokedAsync(Issuer, "session-1", "alice", Now.AddSeconds(60)));
        Assert.False(await store.IsRevokedAsync(Issuer, "session-2", "alice", Now.AddSeconds(-60)));
        Assert.False(await store.IsRevokedAsync(Issuer, null, null, Now));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevokedSubjectRevokesTokensIssuedUpToTheRevocation(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.True(await store.IsRevokedAsync(Issuer, "session-1", "alice", Now.AddSeconds(-60)));
        Assert.True(await store.IsRevokedAsync(Issuer, "session-1", "alice", Now));
        Assert.True(await store.IsRevokedAsync(Issuer, "session-1", "alice", null));
        Assert.False(await store.IsRevokedAsync(Issuer, "session-2", "alice", Now.AddSeconds(1)));
        Assert.False(await store.IsRevokedAsync(Issuer, "session-3", "bob", Now.AddSeconds(-60)));
        // a session and a subject may have the same identifier
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "alice"));
        // revocations are scoped to the issuer
        Assert.Null(await store.GetSubjectRevokedAtAsync("https://other.example", "alice"));
        Assert.False(await store.IsRevokedAsync("https://other.example", "session-1", "alice", Now.AddSeconds(-60)));
        Assert.False(await store.IsRevokedAsync(null, "session-1", "alice", Now.AddSeconds(-60)));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationsAreSharedBetweenInstances(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        await stores.RevocationStore().RevokeSessionAsync(Issuer, "session-1");
        await stores.RevocationStore().RevokeSubjectAsync(Issuer, "alice", Now);
        // through the interface, so that the one-query override is what a caller gets
        Revocation.ISsfTokenRevocationStore other = stores.RevocationStore();
        Assert.True(await other.IsRevokedAsync(Issuer, "session-1", "bob", Now));
        Assert.True(await other.IsRevokedAsync(Issuer, "session-2", "alice", Now.AddSeconds(-1)));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task EventDeliveredLateDoesNotShortenMoreRecentRevocation(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        await store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(-120));
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        await store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(30));
        Assert.Equal(Now.AddSeconds(30), await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.Equal(1, await stores.Database.CountAsync("EASYSSF_REVOCATION"));
    }

    /// <summary>
    /// Two instances get a revocation of the same subject at the same moment, the events of two
    /// sessions for instance. The one with the more recent time finds no row yet, and the other one
    /// writes its older row before the first goes on.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MoreRecentRevocationIsKeptWhenAnOlderOneIsWrittenBetweenItsStatements(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore other = stores.RevocationStore();
        DateTimeOffset older = Now.AddSeconds(-60);
        string update = new SsfReceiverDbStatements(Prefix).RevocationUpdate;
        bool interleaved = false;
        DbSsfTokenRevocationStore store = new(new Interleaving(stores.Database.Db, async (sql, updated) =>
        {
            if (sql == update && updated == 0 && !interleaved)
            {
                interleaved = true;
                await other.RevokeSubjectAsync(Issuer, "alice", older);
            }
            return updated;
        }), TimeSpan.FromMinutes(10), Prefix, stores.Clock);

        await store.RevokeSubjectAsync(Issuer, "alice", Now);

        Assert.True(interleaved);
        // a token issued between the two revocations is revoked: the older row alone would let it through
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.True(await store.IsRevokedAsync(Issuer, null, "alice", Now.AddSeconds(-30)));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationThatLosesTheInsertToAMoreRecentOneLeavesThatOne(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore other = stores.RevocationStore();
        DateTimeOffset later = Now.AddSeconds(60);
        string update = new SsfReceiverDbStatements(Prefix).RevocationUpdate;
        bool interleaved = false;
        DbSsfTokenRevocationStore store = new(new Interleaving(stores.Database.Db, async (sql, updated) =>
        {
            if (sql == update && updated == 0 && !interleaved)
            {
                interleaved = true;
                stores.Clock.Advance(TimeSpan.FromMinutes(1));
                await other.RevokeSubjectAsync(Issuer, "alice", later);
            }
            return updated;
        }), TimeSpan.FromMinutes(10), Prefix, stores.Clock);

        await store.RevokeSubjectAsync(Issuer, "alice", Now);

        Assert.True(interleaved);
        Assert.Equal(later, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        // the second instance recorded its revocation a minute later and keeps it for ten minutes:
        // the first, which began earlier, does not make that less
        stores.Clock.Advance(TimeSpan.FromSeconds(570));
        Assert.True(await store.IsRevokedAsync(Issuer, null, "alice", Now.AddSeconds(15)));
    }

    /// <summary>
    /// Some drivers count the rows an update changed and not the ones it matched (MySqlConnector
    /// with UseAffectedRows): a revocation that is there already, or a more recent one, then looks
    /// like no row. It is recorded all the same, and is not tried until the store gives up.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationThatChangesNothingIsRecordedWhateverTheDriverCounts(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        string table = DbSsfSchema.RevocationTable(Prefix);
        // as a driver that counts changed rows answers when nothing changed
        DbSsfTokenRevocationStore store = new(new Interleaving(stores.Database.Db,
            (sql, updated) => ValueTask.FromResult(sql.StartsWith("UPDATE " + table, StringComparison.Ordinal) ? 0 : updated)),
            TimeSpan.FromMinutes(10), Prefix, stores.Clock);
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        // the same again, and one that was delivered late
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        await store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(-60));
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));

        if (stores.Database.DbCountingChangedRows is { } changedRows)
        {
            // and a driver that does count that way
            DbSsfTokenRevocationStore counting = new(changedRows, TimeSpan.FromMinutes(10), Prefix, stores.Clock);
            await counting.RevokeSubjectAsync(Issuer, "bob", Now);
            await counting.RevokeSubjectAsync(Issuer, "bob", Now);
            await counting.RevokeSubjectAsync(Issuer, "bob", Now.AddSeconds(-60));
            Assert.Equal(Now, await counting.GetSubjectRevokedAtAsync(Issuer, "bob"));
        }
    }

    /// <summary>
    /// A revocation other instances keep getting in the way of is not taken for recorded: it
    /// fails after some attempts, its handler with it, and the SET is delivered again.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationThatCannotBeRecordedFailsAndSaysSo(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        await stores.RevocationStore().RevokeSubjectAsync(Issuer, "alice", Now);
        SsfReceiverDbStatements statements = new(Prefix);
        int rounds = 0;
        // a row that is there for the insert and older for every update that would move it, as
        // one that other instances remove and write again: the updates are not run
        DbSsfTokenRevocationStore store = new(new Interleaving(stores.Database.Db, (sql, run) =>
        {
            rounds += (sql == statements.RevocationUpdate) ? 1 : 0;
            return (sql == statements.RevocationUpdate || sql == statements.RevocationExtend) ? ValueTask.FromResult(0) : run();
        }), TimeSpan.FromMinutes(10), Prefix, stores.Clock);

        SsfDbException ex = await Assert.ThrowsAnyAsync<SsfDbException>(() => store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(60)).AsTask());

        Assert.IsNotType<SsfDbDuplicateKeyException>(ex);
        Assert.Contains("could not be recorded", ex.Message);
        Assert.DoesNotContain("alice", ex.Message);
        Assert.Equal(10, rounds);
    }

    /// <summary>
    /// The operations of a test, with something that happens right after a statement ran and
    /// that says how many rows the store is told it changed, or that runs in place of a statement:
    /// what another instance does between two statements of a store.
    /// </summary>
    private sealed class Interleaving(ISsfDbOperations db, Func<string, Func<ValueTask<int>>, ValueTask<int>> update) : ISsfDbOperations
    {
        public Interleaving(ISsfDbOperations db, Func<string, int, ValueTask<int>> afterUpdate)
            : this(db, async (sql, run) => await afterUpdate(sql, await run()))
        {
        }

        public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            return update(sql, () => db.UpdateAsync(sql, args, cancellationToken));
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            return db.QueryAsync(sql, maxRows, mapper, args, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            return db.QueryAsync(sql, mapper, args, cancellationToken);
        }

        public ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default)
        {
            return db.ExecuteAsync(sql, cancellationToken);
        }

        public ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
        {
            return db.TableExistsAsync(table, cancellationToken);
        }

        public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default)
        {
            return db.DatabaseProductNameAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Several instances that learn of revocations of one subject at the same moment, each with
    /// another time: the most recent one is what is kept, whoever writes last.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MostRecentOfRevocationsThatArriveAtTheSameMomentIsKept(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore[] instances = [.. Enumerable.Range(0, 8).Select(_ => stores.RevocationStore())];
        for (int round = 0; round < 10; round++)
        {
            string subject = "subject-" + round;
            using Barrier together = new(instances.Length);
            await Task.WhenAll(instances.Select((store, index) => Task.Run(async () =>
            {
                together.SignalAndWait(TimeSpan.FromSeconds(10));
                await store.RevokeSubjectAsync(Issuer, subject, Now.AddSeconds(index));
            })));
            Assert.Equal(Now.AddSeconds(instances.Length - 1), await instances[0].GetSubjectRevokedAtAsync(Issuer, subject));
        }
        Assert.Equal(10, await stores.Database.CountAsync("EASYSSF_REVOCATION"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationsExpireAndAreRemoved(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        await store.RevokeSessionAsync(Issuer, "session-1");
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        stores.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.True(await store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        stores.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Null(await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.False(await store.IsRevokedAsync(Issuer, "session-1", "alice", Now.AddSeconds(-60)));
        await store.RevokeSessionAsync(Issuer, "session-2");
        Assert.Equal(["session-2"], await stores.Database.QueryAsync("SELECT ID FROM EASYSSF_REVOCATION", reader => stores.Database.Read(reader.GetString(0))));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task AcknowledgementsWaitUntilRemovedAndAreSharedBetweenInstances(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("jti-1"));
        stores.Clock.Advance(TimeSpan.FromSeconds(1));
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-2", "invalid_request", "not a SET"));
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("jti-2"));
        await store.RecordAsync("https://other.example", SsfPendingAck.Ack("jti-1"));

        Assert.Equal(2, await stores.AckStore().CountAsync(Issuer));
        IReadOnlyList<SsfPendingAck> pending = await stores.AckStore().PendingAsync(Issuer, 10);
        Assert.Equal(["jti-1", "jti-2"], pending.Select(ack => ack.Jti));
        Assert.False(pending[0].IsError);
        Assert.Equal("invalid_request", pending[1].ErrorCode);
        Assert.Equal("not a SET", pending[1].ErrorDescription);
        Assert.Equal(["jti-1"], (await stores.AckStore().PendingAsync(Issuer, 1)).Select(ack => ack.Jti));

        await stores.AckStore().RemoveAsync(Issuer, ["jti-1", "jti-unknown"]);
        Assert.Equal(["jti-2"], (await stores.AckStore().PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
        Assert.Equal(1, await stores.AckStore().CountAsync("https://other.example"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ManyAcknowledgementsAreListedWithALimitAndRemovedInChunks(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        store.DeleteBatchSize = 50;
        for (int i = 0; i < 250; i++)
        {
            await store.RecordAsync(Issuer, SsfPendingAck.Ack($"jti-{i:000}"));
            stores.Clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal(250, await store.CountAsync(Issuer));
        IReadOnlyList<SsfPendingAck> pending = await store.PendingAsync(Issuer, 120);
        Assert.Equal(120, pending.Count);
        Assert.Equal("jti-000", pending[0].Jti);
        Assert.Equal("jti-119", pending[119].Jti);

        await store.RemoveAsync(Issuer, pending.Select(ack => ack.Jti));
        Assert.Equal(130, await store.CountAsync(Issuer));
        Assert.Equal("jti-120", (await store.PendingAsync(Issuer, 1))[0].Jti);
        await store.RemoveAsync(Issuer, []);
        Assert.Equal(130, await store.CountAsync(Issuer));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task LongErrorDescriptionsAreCut(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-1", "invalid_request", new string('x', 5000)));
        Assert.Equal(1024, (await store.PendingAsync(Issuer, 1))[0].ErrorDescription!.Length);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task AcknowledgementsAreForgottenAfterTheRetentionTime(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("old"));
        stores.Clock.Advance(TimeSpan.FromHours(12));
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("recent"));
        stores.Clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await store.PurgeExpiredAsync());
        Assert.Equal(["recent"], (await store.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
        // writing purges as well, at most once a minute
        stores.Clock.Advance(TimeSpan.FromDays(1));
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("newer"));
        Assert.Equal(["newer"], (await store.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task PurgeExpiredDeletesOnlyTheExpiredRows(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        // processed SETs are retained for a day in this test
        DbSsfJtiDedupStore dedupStore = stores.DedupStore();
        await SeenBeforeAsync(dedupStore, Set("old"));
        stores.Clock.Advance(TimeSpan.FromHours(12));
        await SeenBeforeAsync(dedupStore, Set("recent"));
        stores.Clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await dedupStore.PurgeExpiredAsync());
        Assert.Equal(["recent"], await stores.Database.QueryAsync("SELECT JTI FROM EASYSSF_PROCESSED_SET", reader => stores.Database.Read(reader.GetString(0))));
        Assert.Equal(0, await dedupStore.PurgeExpiredAsync());

        // revocations for ten minutes
        DbSsfTokenRevocationStore revocationStore = stores.RevocationStore();
        await revocationStore.RevokeSessionAsync(Issuer, "old-session");
        stores.Clock.Advance(TimeSpan.FromMinutes(5));
        await revocationStore.RevokeSessionAsync(Issuer, "recent-session");
        stores.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await revocationStore.PurgeExpiredAsync());
        Assert.Equal(["recent-session"], await stores.Database.QueryAsync("SELECT ID FROM EASYSSF_REVOCATION", reader => stores.Database.Read(reader.GetString(0))));
        Assert.Equal(0, await revocationStore.PurgeExpiredAsync());
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task CleanupPurgesAllStoresAndRunsOnlyWhenEnabled(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore dedupStore = stores.DedupStore();
        DbSsfTokenRevocationStore revocationStore = stores.RevocationStore();
        await SeenBeforeAsync(dedupStore, Set("old"));
        await revocationStore.RevokeSessionAsync(Issuer, "old-session");
        stores.Clock.Advance(TimeSpan.FromDays(2));

        using DbSsfStoreCleanup off = new([dedupStore, revocationStore], TimeSpan.Zero);
        Assert.False(off.IsEnabled);
        off.Start();
        Assert.False(off.IsRunning);
        Assert.Equal(2, await off.PurgeExpiredAsync());

        using DbSsfStoreCleanup cleanup = new([dedupStore, revocationStore], TimeSpan.FromMinutes(15));
        Assert.True(cleanup.IsEnabled);
        cleanup.Start();
        Assert.True(cleanup.IsRunning);
        await cleanup.StopAsync();
        Assert.False(cleanup.IsRunning);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task CleanupRunsPeriodicallyAndSurvivesAFailingStore(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore revocationStore = stores.RevocationStore();
        await revocationStore.RevokeSessionAsync(Issuer, "old-session");
        stores.Clock.Advance(TimeSpan.FromDays(2));
        // a store whose table is gone fails, the others are still purged
        DbSsfPollAckStore broken = new(stores.Database.Db, "MISSING_");
        using DbSsfStoreCleanup cleanup = new([broken, revocationStore], TimeSpan.FromMilliseconds(50));
        cleanup.Start();
        await Eventually.UntilAssertedAsync(async () => Assert.Equal(0, await stores.Database.CountAsync("EASYSSF_REVOCATION")));
        await cleanup.StopAsync();
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ExistingTablesRequireExplicitCollationChanges(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        string? product = await db.Db.DatabaseProductNameAsync();
        (string Name, IReadOnlyList<string> Create, Func<ValueTask> Prepare)[] tables =
        [
            (DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix, product), () => stores.DedupStore().PrepareTableAsync(true)),
            (DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix, product), () => stores.RevocationStore().PrepareTableAsync(true)),
            (DbSsfSchema.PollAckTable(Prefix), DbSsfSchema.CreatePollAckTable(Prefix, product), () => stores.AckStore().PrepareTableAsync(true)),
        ];
        // a database that has none in the configuration it comes with has nothing to tell
        if (database != TestDatabase.Oracle)
        {
            Assert.NotEmpty(db.TypesThatCompareInexactly);
        }
        string schema = database switch
        {
            TestDatabase.MariaDb => "schema-mariadb.sql",
            TestDatabase.Oracle => "schema-oracle.sql",
            TestDatabase.SqlServer => "schema-sqlserver.sql",
            _ => "schema-mysql.sql",
        };
        foreach (string type in db.TypesThatCompareInexactly)
        {
            foreach ((string name, IReadOnlyList<string> create, Func<ValueTask> prepare) in tables)
            {
                Assert.True(await DbSsfSchema.ComparesIdentifiersExactlyAsync(db.Db, name), name + " as created");
                await db.ExecuteAsync("DROP TABLE " + name);
                // the table as a database with such a collation creates it
                foreach (string statement in create)
                {
                    await db.ExecuteAsync(System.Text.RegularExpressions.Regex.Replace(statement,
                        @"(ISSUER|JTI|ID) N?VARCHAR2?\([^)]*\)( COLLATE \w+)? NOT NULL", "$1 " + type + " NOT NULL"));
                }
                // even with creation enabled, startup must not rebuild an existing table
                Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => prepare().AsTask());
                Assert.True(ex is InvalidOperationException or SsfDbException, name + " as " + type + ": " + ex);
                Assert.Contains(name, ex.Message);
                Assert.Contains(schema, ex.Message);
                // the statements as they are run, not as a list is printed
                Assert.DoesNotContain("[ALTER", ex.Message);
                if (db.IsMySqlOrMariaDb && ex is InvalidOperationException)
                {
                    Assert.Contains("Run: ALTER TABLE " + name + " MODIFY ISSUER", ex.Message);
                }
                Assert.Equal(0, await db.CountAsync(name));
                if (db.IsMySqlOrMariaDb)
                {
                    await stores.MigrateIdentifiersAsync(name);
                    Assert.True(await DbSsfSchema.ComparesIdentifiersExactlyAsync(db.Db, name), name + " as " + type + ", migrated");
                    await prepare();
                }
                else
                {
                    await db.ExecuteAsync("DROP TABLE " + name);
                    await prepare();
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ProbeThatFailsForAnotherReasonThanItsCharactersDoesNotPassForATableToChange(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        string table = DbSsfSchema.PollAckTable(Prefix);
        foreach (string failing in new[] { "INSERT", " IN (" })
        {
            FailingDb timingOut = new(stores.Database.Db, failing);
            await DbSsfSchema.PrepareTableAsync(timingOut, table, DbSsfSchema.CreatePollAckTable(Prefix), true, null);
            SsfDbException ex = await Assert.ThrowsAsync<SsfDbException>(() => DbSsfSchema.RequireExactIdentifiersAsync(timingOut, table).AsTask());
            Assert.Contains(table, ex.Message);
            Assert.Equal("HYT00", ex.SqlState);
            Assert.IsType<SsfDbException>(ex.InnerException);
            Assert.IsType<TimeoutException>(ex.InnerException.InnerException);
            // the probe leaves no row behind
            Assert.Equal(0, await stores.Database.CountAsync(table));
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task LegacyErrorDescriptionRequiresExplicitMigration(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        if (!stores.Database.IsMySqlOrMariaDb)
        {
            // only they have a character set per column
            return;
        }
        string table = DbSsfSchema.PollAckTable(Prefix);
        const string description = "The SET has the jti 'a\uFFFDb \u0436 \uD83D\uDE00'";
        // the identifiers were made exact by the statements of an earlier snapshot, the description
        // is as the installation created it
        await stores.Database.ExecuteAsync("ALTER TABLE " + table + " MODIFY ERROR_DESCRIPTION VARCHAR(1024) CHARACTER SET latin1");
        SsfDbException ex = await Assert.ThrowsAsync<SsfDbException>(() => stores.AckStore().PrepareTableAsync(true).AsTask());
        Assert.Contains(table, ex.Message);
        await stores.MigrateIdentifiersAsync(table);
        DbSsfPollAckStore store = stores.AckStore();
        await store.PrepareTableAsync(false);
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-\u0436", "invalid_request", description));
        Assert.Equal([new SsfPendingAck("jti-\u0436", "invalid_request", description)], await store.PendingAsync(Issuer, 10));
    }

    [Fact]
    public void SchemaFilesForMySqlAndMariaDbMatchTheStatementsThatMakeThemCompareIdentifiersExactly()
    {
        string[] tables = [DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.PollAckTable(Prefix)];
        foreach ((string database, string script) in new[] { ("MySQL", DbSsfSchema.MySqlSchemaSql), ("MariaDB", DbSsfSchema.MariaDbSchemaSql) })
        {
            List<string> expected = tables.SelectMany(table => DbSsfSchema.ExactIdentifierStatements(table, database)).ToList();
            Assert.Equal(expected, DbSsfSchema.Statements(script));
            Assert.Equal(3, expected.Count);
        }
        Assert.All(DbSsfSchema.Statements(DbSsfSchema.MySqlSchemaSql), statement => Assert.Contains("utf8mb4_0900_bin", statement));
        Assert.All(DbSsfSchema.Statements(DbSsfSchema.MariaDbSchemaSql), statement => Assert.Contains("utf8mb4_nopad_bin", statement));
        Assert.Empty(DbSsfSchema.ExactIdentifierStatements(tables[0], "PostgreSQL"));
        Assert.Empty(DbSsfSchema.ExactIdentifierStatements(tables[0], "SQLite"));
        Assert.Empty(DbSsfSchema.ExactIdentifierStatements(tables[0], null));
        Assert.Throws<ArgumentException>(() => DbSsfSchema.ExactIdentifierStatements("SOME_TABLE", "MySQL"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task SetsWhoseIdentifiersDifferOnlyInCaseOrAccentsAreDifferentSets(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore store = stores.DedupStore();
        // RFC 7519, section 4.1.7: a jti is a case-sensitive string
        Assert.True((await store.ClaimAsync(Set("order-A"))).IsNew);
        Assert.True((await store.ClaimAsync(Set("order-a"))).IsNew);
        Assert.True((await store.ClaimAsync(Set("ord\u00E9r-a"))).IsNew);
        Assert.True((await store.ClaimAsync(Set("https://IDP.example", "order-A"))).IsNew);
        Assert.Equal(4, await stores.Database.CountAsync("EASYSSF_PROCESSED_SET"));
        Assert.False((await store.ClaimAsync(Set("order-a"))).IsNew);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task AcknowledgementsWhoseIdentifiersDifferOnlyInCaseAreKeptAndRemovedApart(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("order-A"));
        await store.RecordAsync(Issuer, SsfPendingAck.Ack("order-a"));
        await store.RecordAsync("https://IDP.example", SsfPendingAck.Ack("order-A"));
        Assert.Equal(["order-A", "order-a"], (await store.PendingAsync(Issuer, 10)).Select(ack => ack.Jti).Order(StringComparer.Ordinal));
        await store.RemoveAsync(Issuer, ["order-A"]);
        Assert.Equal(["order-a"], (await store.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
        Assert.Equal(1, await store.CountAsync("https://IDP.example"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationOfASessionDoesNotRevokeOneWhoseIdDiffersOnlyInCase(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        await store.RevokeSessionAsync(Issuer, "session-A");
        await store.RevokeSubjectAsync(Issuer, "Alice", Now);
        Assert.True(await store.IsSessionRevokedAsync(Issuer, "session-A"));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "session-a"));
        Assert.False(await store.IsSessionRevokedAsync("https://IDP.example", "session-A"));
        Assert.Null(await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, "Alice"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task IdentifiersOutsideOfTheBasicMultilingualPlaneAreKept(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        // "one" and U+1F600, which utf8mb3 of MySQL and MariaDB does not keep
        const string jti = "one\uD83D\uDE00";
        Assert.True((await stores.DedupStore().ClaimAsync(Set(jti))).IsNew);
        Assert.False((await stores.DedupStore().ClaimAsync(Set(jti))).IsNew);
        await stores.AckStore().RecordAsync(Issuer, SsfPendingAck.Ack(jti));
        Assert.Equal([jti], (await stores.AckStore().PendingAsync(Issuer, 10)).Select(ack => ack.Jti));
        await stores.RevocationStore().RevokeSessionAsync(Issuer, jti);
        Assert.True(await stores.RevocationStore().IsSessionRevokedAsync(Issuer, jti));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task IdentifiersThatDifferInATrailingSpaceOrInTheWayAnAccentIsWrittenAreDifferentOnes(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfJtiDedupStore dedup = stores.DedupStore();
        // a jti is compared as it is, code point for code point (RFC 7519, section 4.1.7, and
        // section 7.1 on comparing strings: no Unicode Normalization)
        Assert.True((await dedup.ClaimAsync(Set("order-X"))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("order-X "))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("caf\u00E9"))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("cafe\u0301"))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("ca\u200Bf\u00E9"))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set(Issuer + " ", "order-X"))).IsNew);
        Assert.Equal(6, await stores.Database.CountAsync("EASYSSF_PROCESSED_SET"));
        Assert.False((await dedup.ClaimAsync(Set("order-X "))).IsNew);

        DbSsfPollAckStore acks = stores.AckStore();
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("order-X"));
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("order-X "));
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("caf\u00E9"));
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("cafe\u0301"));
        await acks.RemoveAsync(Issuer, ["order-X", "caf\u00E9"]);
        Assert.Equal(new[] { "order-X ", "cafe\u0301" }.Order(StringComparer.Ordinal),
            (await acks.PendingAsync(Issuer, 10)).Select(ack => ack.Jti).Order(StringComparer.Ordinal));

        DbSsfTokenRevocationStore revocations = stores.RevocationStore();
        await revocations.RevokeSessionAsync(Issuer, "session-X");
        await revocations.RevokeSessionAsync(Issuer, "caf\u00E9");
        Assert.False(await revocations.IsSessionRevokedAsync(Issuer, "session-X "));
        Assert.False(await revocations.IsSessionRevokedAsync(Issuer, "cafe\u0301"));
        Assert.True(await revocations.IsSessionRevokedAsync(Issuer, "caf\u00E9"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ErrorDescriptionADatabaseDoesNotKeepIsStoredWithTheCharactersReplaced(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        DbSsfPollAckStore store = stores.AckStore();
        // U+0000, which PostgreSQL takes in no text column, and a description cut in the middle of a
        // surrogate pair
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-1", "invalid_request", "The SET has the jti 'a\0b'"));
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-2", "invalid_request", new string('x', 1023) + "\uD83D\uDE00"));
        await store.RecordAsync(Issuer, SsfPendingAck.Error("jti-3", "invalid_request", "half \uD83D of a pair"));
        Dictionary<string, string?> pending = (await store.PendingAsync(Issuer, 10)).ToDictionary(ack => ack.Jti, ack => ack.ErrorDescription);
        Assert.Equal(3, pending.Count);
        Assert.Equal("The SET has the jti 'a\uFFFDb'", pending["jti-1"]);
        Assert.Equal(new string('x', 1023) + "\uFFFD", pending["jti-2"]);
        Assert.Equal("half \uFFFD of a pair", pending["jti-3"]);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task SessionWhoseIdLooksLikeTheHashOfAnotherIsNotRevokedWithIt(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        string longSession = new('s', 300);
        string hash = Sha256OfCharacters(longSession);
        Assert.Equal(64, hash.Length);
        await store.RevokeSessionAsync(Issuer, longSession);
        await store.RevokeSubjectAsync(Issuer, longSession, Now);
        Assert.Equal(["SESSION/ID", "SUBJECT/ID"],
            (await db.QueryAsync("SELECT KIND FROM EASYSSF_REVOCATION WHERE ID = ?", reader => reader.GetString(0), db.Stored(hash))).Order(StringComparer.Ordinal));
        // the text the row of the long id holds is the id of another session
        Assert.False(await store.IsSessionRevokedAsync(Issuer, hash));
        Assert.Null(await store.GetSubjectRevokedAtAsync(Issuer, hash));
        Assert.False(await store.IsRevokedAsync(Issuer, hash, hash, Now.AddSeconds(-1)));
        Assert.True(await store.IsSessionRevokedAsync(Issuer, longSession));
        Assert.True(await store.IsRevokedAsync(Issuer, longSession, null, Now.AddSeconds(60)));
        Assert.False(await store.IsRevokedAsync(Issuer, null, longSession, Now.AddSeconds(60)));
        // which can be revoked on its own
        await store.RevokeSessionAsync(Issuer, hash);
        Assert.True(await store.IsSessionRevokedAsync(Issuer, hash));
        Assert.Equal(3, await db.CountAsync("EASYSSF_REVOCATION"));
        // an issuer is kept the same way
        string longIssuer = "https://idp.example/" + new string('t', 300);
        await store.RevokeSessionAsync(longIssuer, "session-1");
        await store.RevokeSessionAsync(longIssuer, longSession);
        Assert.False(await store.IsSessionRevokedAsync(Sha256OfCharacters(longIssuer), "session-1"));
        Assert.False(await store.IsSessionRevokedAsync(longIssuer, hash));
        Assert.True(await store.IsSessionRevokedAsync(longIssuer, longSession));
        Assert.Equal(["SESSION/ISS", "SESSION/ISS+ID"],
            (await db.QueryAsync("SELECT KIND FROM EASYSSF_REVOCATION WHERE ISSUER = ?", reader => reader.GetString(0), db.Stored(Sha256OfCharacters(longIssuer))))
                .Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task RevocationsOfEarlierReleasesStayInEffectWhateverTheIdLooksLike(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        // 0.9.0 kept every id as it is, under the kinds SESSION and SUBJECT
        long expiresAt = Now.AddSeconds(3600).ToUnixTimeMilliseconds();
        string[] ids = ["ordinary", "easyssf:sha256:abc", "easyssf:sha256:" + new string('0', 64), new string('0', 64), "SESSION/ID"];
        foreach (string id in ids)
        {
            foreach (string kind in new[] { "SESSION", "SUBJECT" })
            {
                await db.UpdateAsync("INSERT INTO EASYSSF_REVOCATION (KIND, ISSUER, ID, REVOKED_AT, EXPIRES_AT) VALUES (?, ?, ?, ?, ?)",
                    kind, Issuer, id, Now.ToUnixTimeMilliseconds(), expiresAt);
            }
        }
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        foreach (string id in ids)
        {
            Assert.True(await store.IsSessionRevokedAsync(Issuer, id), id);
            Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, id));
            Assert.True(await store.IsRevokedAsync(Issuer, null, id, Now.AddSeconds(-1)), id);
        }
        // and are renewed in their row
        await store.RevokeSessionAsync(Issuer, "easyssf:sha256:abc");
        Assert.Equal(2 * ids.Length, await db.CountAsync("EASYSSF_REVOCATION"));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task SessionsAndSubjectsWhoseIdAColumnCannotKeepAreRevokedLikeAnyOther(string database)
    {
        await using Stores stores = await Stores.CreateAsync(database);
        TestDatabase db = stores.Database;
        DbSsfTokenRevocationStore store = stores.RevocationStore();
        // longer than the column, and U+0000, which PostgreSQL keeps in no text column
        string longSession = new('s', 300);
        const string nulSession = "session-\0-1";
        string longSubject = "https://idp.example/users/" + new string('u', 300);
        await store.RevokeSessionAsync(Issuer, longSession);
        await store.RevokeSessionAsync(Issuer, nulSession);
        await store.RevokeSubjectAsync(Issuer, longSubject, Now);
        // revoked again: the same row
        await store.RevokeSessionAsync(Issuer, longSession);
        Assert.Equal(3, await db.CountAsync("EASYSSF_REVOCATION"));

        Assert.True(await store.IsSessionRevokedAsync(Issuer, longSession));
        Assert.True(await store.IsSessionRevokedAsync(Issuer, nulSession));
        Assert.Equal(Now, await store.GetSubjectRevokedAtAsync(Issuer, longSubject));
        Assert.True(await store.IsRevokedAsync(Issuer, null, longSubject, Now.AddSeconds(-1)));
        // not the ones that share what a column would have kept of them
        Assert.False(await store.IsSessionRevokedAsync(Issuer, new string('s', 301)));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, new string('s', 255)));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "session-\0-2"));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "session-"));
        Assert.Null(await store.GetSubjectRevokedAtAsync(Issuer, longSubject + "x"));
        // an issuer is kept the same way
        string longIssuer = "https://idp.example/" + new string('t', 300);
        await store.RevokeSessionAsync(longIssuer, "session-1");
        Assert.True(await store.IsSessionRevokedAsync(longIssuer, "session-1"));
        Assert.False(await store.IsSessionRevokedAsync(longIssuer + "x", "session-1"));
        // an id of 255 characters is kept as it is
        await store.RevokeSessionAsync(Issuer, new string('k', 255));
        Assert.Single(await db.QueryAsync("SELECT ID FROM EASYSSF_REVOCATION WHERE ID = ?", reader => reader.GetString(0), db.Stored(new string('k', 255))));
        // text that is not Unicode, as the sid of an access token may be: revoked, and told apart
        await store.RevokeSessionAsync(Issuer, "\uD800");
        Assert.True(await store.IsSessionRevokedAsync(Issuer, "\uD800"));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "\uD801"));
        Assert.False(await store.IsSessionRevokedAsync(Issuer, "\uFFFD"));
        Assert.Single(await db.QueryAsync("SELECT KIND FROM EASYSSF_REVOCATION WHERE ID = ?", reader => reader.GetString(0), db.Stored(Sha256OfCharacters("\uD800"))));
    }

    /// <summary>
    /// What the revocation store keeps for an issuer or an id a column cannot keep: the SHA-256 of
    /// its characters, two bytes each, in lower-case hex, as the Java library does.
    /// </summary>
    private static string Sha256OfCharacters(string value)
    {
        byte[] characters = new byte[value.Length * 2];
        for (int i = 0; i < value.Length; i++)
        {
            characters[2 * i] = (byte)(value[i] >> 8);
            characters[(2 * i) + 1] = (byte)value[i];
        }
        return Convert.ToHexStringLower(SHA256.HashData(characters));
    }

    private static async Task<bool> SeenBeforeAsync(ISsfJtiDedupStore store, SsfEventToken set)
    {
        SsfJtiClaim claim = await store.ClaimAsync(set);
        if (!claim.IsNew)
        {
            return true;
        }
        await store.ProcessedAsync(set, claim);
        return false;
    }

    private static string Normalize(string statement)
    {
        return System.Text.RegularExpressions.Regex.Replace(statement, @"\s+", " ").Trim();
    }

    private static SsfEventToken Set(string jti)
    {
        return Set(Issuer, jti);
    }

    private static SsfEventToken Set(string issuer, string jti)
    {
        return new SsfEventToken(jti, issuer, Now, null, [], null, null, SsfJson.EmptyObject);
    }

    /// <summary>
    /// The stores of one test on a database with the three tables, and the clock they run on.
    /// </summary>
    private sealed class Stores : IAsyncDisposable
    {
        private Stores(TestDatabase database)
        {
            Database = database;
        }

        public TestDatabase Database { get; }

        public TestClock Clock { get; } = new(Now);

        public static async Task<Stores> CreateAsync(string database)
        {
            TestDatabase db = await TestDatabase.OpenAsync(database);
            await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.CreateProcessedSetTable(Prefix, await db.Db.DatabaseProductNameAsync()), true, null);
            await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.CreateRevocationTable(Prefix, await db.Db.DatabaseProductNameAsync()), true, null);
            await DbSsfSchema.PrepareTableAsync(db.Db, DbSsfSchema.PollAckTable(Prefix), DbSsfSchema.CreatePollAckTable(Prefix, await db.Db.DatabaseProductNameAsync()), true, null);
            return new Stores(db);
        }

        public DbSsfPollAckStore AckStore()
        {
            return new DbSsfPollAckStore(Database.Db, Prefix, Clock) { Retention = TimeSpan.FromDays(1) };
        }

        public DbSsfJtiDedupStore DedupStore()
        {
            return new DbSsfJtiDedupStore(Database.Db, Prefix, Clock) { Retention = TimeSpan.FromDays(1) };
        }

        public DbSsfTokenRevocationStore RevocationStore()
        {
            return new DbSsfTokenRevocationStore(Database.Db, TimeSpan.FromMinutes(10), Prefix, Clock);
        }

        /// <summary>
        /// Runs what makes a table of MySQL or MariaDB compare its identifiers exactly, nothing on
        /// another database.
        /// </summary>
        public async Task MigrateIdentifiersAsync(string table)
        {
            foreach (string statement in DbSsfSchema.ExactIdentifierStatements(table, await Database.Db.DatabaseProductNameAsync()))
            {
                await Database.ExecuteAsync(statement);
            }
        }

        public async Task<string> StateAsync(string jti)
        {
            return (await Database.QueryAsync("SELECT STATE FROM EASYSSF_PROCESSED_SET WHERE JTI = ?", reader => reader.GetString(0), Database.Stored(jti)))[0];
        }

        public ValueTask DisposeAsync()
        {
            return Database.DisposeAsync();
        }
    }

    /// <summary>
    /// A database whose statements time out when they contain a text, and which must not be
    /// changed.
    /// </summary>
    private sealed class FailingDb(ISsfDbOperations db, string failing) : ISsfDbOperations
    {
        public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            Fail(sql);
            return db.UpdateAsync(sql, args, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            Fail(sql);
            return db.QueryAsync(sql, maxRows, mapper, args, cancellationToken);
        }

        public ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The table must not be changed: " + sql);
        }

        public ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
        {
            return db.TableExistsAsync(table, cancellationToken);
        }

        public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<string?>("MySQL");
        }

        private void Fail(string sql)
        {
            if (sql.Contains(failing, StringComparison.Ordinal))
            {
                throw new SsfDbException("Could not run " + sql, "HYT00", new TimeoutException("Query timed out"));
            }
        }
    }
}
