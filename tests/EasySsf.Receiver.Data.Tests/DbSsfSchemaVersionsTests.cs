using System.Data.Common;

using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Poll;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// The numbered migrations of the schema and the version table that says which ones ran.
/// </summary>
public sealed class DbSsfSchemaVersionsTests
{
    private const string Issuer = "https://idp.example";

    private const string Prefix = DbSsfSchema.DefaultTablePrefix;

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    [Fact]
    public void MigratorRefusesNamesThatAreNoPartOfAStatementAndVersionsThatAreTakenTwice()
    {
        ISsfDbOperations db = new InterceptedDb(null!, (_, _) => Task.CompletedTask);
        Assert.Throws<ArgumentException>(() => new DbSsfMigrator(db, "X; DROP TABLE Y", DbSsfMigrator.Receiver));
        Assert.Throws<ArgumentException>(() => new DbSsfMigrator(db, "EASYSSF_SCHEMA_VERSION", "Receiver"));
        Assert.Throws<ArgumentException>(() => new DbSsfMigrator(db, "EASYSSF_SCHEMA_VERSION", "a' OR '1'='1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DbSsfVersionedMigration(0, "none", []));
        Assert.Throws<ArgumentException>(() => new DbSsfVersionedMigration(1, " ", []));
        Assert.Throws<ArgumentException>(() => DbSsfSchema.VersionedMigrations("X; DROP TABLE Y;", null));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MigrationThatFailsStaysStartedAndEveryLaterStartRefusesWithItsNumber(string database)
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(database);
        DbSsfMigrator migrator = new(db.Db, "EASYSSF_SCHEMA_VERSION", "transmitter") { Patience = TimeSpan.FromMilliseconds(300) };
        DbSsfVersionedMigration[] migrations =
        [
            new(1, "one", ["CREATE TABLE EASYSSF_ONE (ID INTEGER)"]),
            new(2, "broken", ["ALTER TABLE NO_SUCH_TABLE_OF_OURS ADD X INTEGER"]),
            new(3, "three", ["CREATE TABLE EASYSSF_THREE (ID INTEGER)"]),
        ];
        await Assert.ThrowsAsync<ArgumentException>(() => migrator.MigrateAsync([migrations[0], new DbSsfVersionedMigration(1, "again", [])]).AsTask());

        SsfDbException failed = await Assert.ThrowsAsync<SsfDbException>(() => migrator.MigrateAsync(migrations).AsTask());
        Assert.Contains("2 of 'transmitter' (broken)", failed.Message);
        Assert.Contains("ALTER TABLE NO_SUCH_TABLE_OF_OURS", failed.Message);
        Assert.Contains("EASYSSF_SCHEMA_VERSION", failed.Message);
        Assert.Equal(1, await migrator.VersionAsync());
        Assert.Equal("migration 2 of 'transmitter' (broken) was started and did not finish", await migrator.MismatchAsync(migrations));
        // nothing after it was applied, and nothing is until somebody has looked
        Assert.False(await db.Db.TableExistsAsync("EASYSSF_THREE"));
        SsfDbException again = await Assert.ThrowsAsync<SsfDbException>(() => migrator.MigrateAsync(migrations).AsTask());
        Assert.Contains("was started and did not finish", again.Message);
        Assert.False(await db.Db.TableExistsAsync("EASYSSF_THREE"));

        // its row removed, it is applied again
        await db.UpdateAsync("DELETE FROM EASYSSF_SCHEMA_VERSION WHERE COMPONENT = ? AND VERSION = ?", "transmitter", 2);
        migrations[1] = new DbSsfVersionedMigration(2, "mended", ["CREATE TABLE EASYSSF_TWO (ID INTEGER)"]);
        Assert.Equal([2, 3], (await migrator.MigrateAsync(migrations)).Select(migration => migration.Version));
        Assert.Null(await migrator.MismatchAsync(migrations));
        Assert.Equal(3, await migrator.VersionAsync());
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MismatchSaysWhatIsMissingAndBaselineNotesWithoutRunning(string database)
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(database);
        DbSsfMigrator migrator = new(db.Db, "EASYSSF_SCHEMA_VERSION", DbSsfMigrator.Common);
        DbSsfVersionedMigration[] migrations = [new(1, "one", ["CREATE TABLE EASYSSF_ONE (ID INTEGER)"]), new(2, "two", [])];
        Assert.Null(await migrator.VersionAsync());
        Assert.False(await migrator.StartedAsync());
        Assert.Equal("there is no table EASYSSF_SCHEMA_VERSION", await migrator.MismatchAsync(migrations));

        await migrator.BaselineAsync([migrations[0]]);
        Assert.True(await migrator.StartedAsync());
        Assert.False(await db.Db.TableExistsAsync("EASYSSF_ONE"));
        Assert.Equal("migration 2 of 'common' (two) was not applied", await migrator.MismatchAsync(migrations));
        // noted once
        await migrator.BaselineAsync(migrations);
        Assert.Equal(2, await db.CountAsync("EASYSSF_SCHEMA_VERSION"));
        Assert.Empty(await migrator.MigrateAsync(migrations));
        Assert.Equal(2, await migrator.VersionAsync());
    }

    [Fact]
    public void MigrationsAreReadFromTheNumberedScriptsAndAreWhatTheStoresCreate()
    {
        IReadOnlyList<DbSsfVersionedMigration> onAny = DbSsfSchema.VersionedMigrations(Prefix, "PostgreSQL");
        Assert.Equal([1, 2], onAny.Select(migration => migration.Version));
        Assert.Equal(["baseline", "exact identifiers"], onAny.Select(migration => migration.Description));
        Assert.Equal(["V1__baseline", "V2__exact_identifiers"], DbSsfSchema.VersionedMigrationScripts);
        Assert.NotNull(DbSsfSchema.MigrationScript("V2__exact_identifiers.mariadb.sql"));
        Assert.NotNull(DbSsfSchema.MigrationScript("V1__baseline.sql"));
        Assert.Null(DbSsfSchema.MigrationScript("V1__baseline.db2.sql"));
        // the baseline is the tables as the stores create them
        List<string> tables = [.. DbSsfSchema.CreateProcessedSetTable(Prefix), .. DbSsfSchema.CreateRevocationTable(Prefix), .. DbSsfSchema.CreatePollAckTable(Prefix)];
        Assert.Equal(tables.Select(Normalize), onAny[0].Statements);
        // nothing to run where identifiers are compared exactly by default
        Assert.Empty(onAny[1].Statements);
        Assert.Empty(DbSsfSchema.VersionedMigrations(Prefix, "SQLite")[1].Statements);
        Assert.Empty(DbSsfSchema.VersionedMigrations(Prefix, null)[1].Statements);
        foreach (string database in new[] { "MySQL", "MariaDB" })
        {
            DbSsfVersionedMigration exact = DbSsfSchema.VersionedMigrations(Prefix, database)[1];
            List<string> statements = [];
            foreach (string table in new[] { DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.PollAckTable(Prefix) })
            {
                statements.AddRange(DbSsfSchema.ExactIdentifierStatements(table, database));
            }
            Assert.Equal(statements, exact.Statements);
            // it rebuilds the tables: the nodes that wait for it wait longer
            Assert.Equal(TimeSpan.FromMinutes(30), exact.Patience);
        }
        // and with the prefix of the installation
        Assert.All(DbSsfSchema.VersionedMigrations("MY_", "MySQL"), migration =>
        {
            Assert.NotEmpty(migration.Statements);
            Assert.All(migration.Statements, statement =>
            {
                Assert.Contains("MY_", statement);
                Assert.DoesNotContain("EASYSSF_", statement);
            });
        });
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task NewDatabaseIsBroughtToTheSchemaOfTheReleaseByItsMigrations(string database)
    {
        await using TestDatabase fresh = await TestDatabase.OpenAsync(database);
        Assert.Null(await DbSsfSchema.MismatchAsync(fresh.Db, Prefix));
        Assert.Equal(AllVersions, (await DbSsfSchema.MigrateAsync(fresh.Db, Prefix)).Select(migration => migration.Version));
        Assert.Equal(AllVersions[^1], await Versions(fresh).VersionAsync());
        Assert.Null(await DbSsfSchema.MismatchAsync(fresh.Db, Prefix));
        await AssertStoresWorkAsync(fresh.Db, Prefix);
        // and every later start finds nothing to do
        Assert.Empty(await DbSsfSchema.MigrateAsync(fresh.Db, Prefix));
    }

    /// <summary>
    /// Two nodes start on a new database. The second looks at the version table before the first
    /// has noted anything there, and goes on when the first has created its first table: it must
    /// not take that table for one of a release before the schema had versions and create the
    /// others, as the first node then fails on them and leaves its migration started and never
    /// finished.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task NodeThatStartsWhileAnotherCreatesTheTablesWaitsForIt(string database)
    {
        await using TestDatabase fresh = await TestDatabase.OpenAsync(database);
        // makes the version table, so that both nodes read it and neither creates it
        await Versions(fresh).BaselineAsync([]);
        TaskCompletionSource secondLooked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCreatedATable = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callsOfTheSecond = 0;
        bool secondDone = false;
        InterceptedDb first = new(fresh.Db, async (method, phase) =>
        {
            if (method == "execute" && phase == "after" && firstCreatedATable.TrySetResult())
            {
                // gives the second node the time to do what it does with that table
                int seen = Volatile.Read(ref callsOfTheSecond);
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (!Volatile.Read(ref secondDone) && Volatile.Read(ref callsOfTheSecond) < seen + 3 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5);
                }
            }
        });
        InterceptedDb second = new(fresh.Db, async (method, phase) =>
        {
            if (phase != "after")
            {
                return;
            }
            Interlocked.Increment(ref callsOfTheSecond);
            if (method == "query" && secondLooked.TrySetResult())
            {
                // it has read the versions and found none: now the first node starts
                await firstCreatedATable.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        });
        Task secondNode = Task.Run(async () =>
        {
            try
            {
                await DbSsfSchema.MigrateAsync(second, Prefix);
            }
            finally
            {
                Volatile.Write(ref secondDone, true);
            }
        });
        await secondLooked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Task firstNode = Task.Run(async () => await DbSsfSchema.MigrateAsync(first, Prefix));
        await firstNode.WaitAsync(TimeSpan.FromSeconds(30));
        await secondNode.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await DbSsfSchema.MismatchAsync(fresh.Db, Prefix));
        Assert.Equal(AllVersions[^1], await Versions(fresh).VersionAsync());
        await AssertStoresWorkAsync(fresh.Db, Prefix);
    }

    /// <summary>
    /// A prefix that names a schema, <c>SSFQ.EASYSSF_</c>: the tables are in that schema, and a
    /// constraint and an index are not named with it, which PostgreSQL refuses.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TablesAreCreatedInTheSchemaAPrefixNames(string database)
    {
        if (database is TestDatabase.Sqlite or TestDatabase.Oracle)
        {
            // a schema of SQLite is another database file that is attached per connection, and
            // one of Oracle Database is a user
            return;
        }
        await using TestDatabase fresh = await TestDatabase.OpenAsync(database);
        try
        {
            await fresh.ExecuteAsync("DROP SCHEMA IF EXISTS SSFQ CASCADE");
        }
        catch (SsfDbException)
        {
            // MySQL and MariaDB have no CASCADE there, and no schema to drop on a first run
        }
        await fresh.ExecuteAsync("CREATE SCHEMA SSFQ");
        try
        {
            const string prefix = "SSFQ." + Prefix;
            Assert.Equal(AllVersions, (await DbSsfSchema.MigrateAsync(fresh.Db, prefix)).Select(migration => migration.Version));
            Assert.Null(await DbSsfSchema.MismatchAsync(fresh.Db, prefix));
            Assert.True(await fresh.Db.TableExistsAsync("SSFQ." + DbSsfSchema.ProcessedSetTable(Prefix)));
            // and none outside of it
            Assert.False(await fresh.Db.TableExistsAsync(DbSsfSchema.ProcessedSetTable(Prefix)));
            await AssertStoresWorkAsync(fresh.Db, prefix);
            Assert.Empty(await DbSsfSchema.MigrateAsync(fresh.Db, prefix));
        }
        finally
        {
            // on MySQL and MariaDB a schema is a database, which outlives the one of the test
            foreach (string table in new[] { "PROCESSED_SET", "REVOCATION", "POLL_ACK", "SCHEMA_VERSION" })
            {
                await fresh.ExecuteAsync("DROP TABLE IF EXISTS SSFQ." + Prefix + table);
            }
            await fresh.ExecuteAsync("DROP SCHEMA SSFQ");
        }
    }

    /// <summary>
    /// Tables that are there without a version are taken for those of an earlier release, and the
    /// ones that are missing are created: in the types of the database, as a schema that is
    /// created as a whole is.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task MissingTablesUseTheTypesOfTheDatabaseWhenAdoptingAPartialSchema(string database)
    {
        await using TestDatabase partial = await TestDatabase.OpenAsync(database);
        string? product = await partial.Db.DatabaseProductNameAsync();
        foreach (string statement in DbSsfSchema.CreateProcessedSetTable(Prefix, product))
        {
            await partial.ExecuteAsync(statement);
        }
        await DbSsfSchema.MigrateAsync(partial.Db, Prefix);
        Assert.Null(await DbSsfSchema.MismatchAsync(partial.Db, Prefix));
        // the stores take the tables, also the two that were made for them
        await new DbSsfJtiDedupStore(partial.Db, Prefix).PrepareTableAsync(false);
        DbSsfTokenRevocationStore revocations = new(partial.Db, TimeSpan.FromMinutes(10), Prefix);
        await revocations.PrepareTableAsync(false);
        await new DbSsfPollAckStore(partial.Db, Prefix).PrepareTableAsync(false);
        await revocations.RevokeSessionAsync("https://tx.example", "session-1 ");
        Assert.True(await revocations.IsRevokedAsync("https://tx.example", "session-1 ", null, null));
        Assert.False(await revocations.IsRevokedAsync("https://tx.example", "session-1", null, null));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TablesOfRelease0dot9dot0AreTakenForTheBaselineAndMigratedFromThere(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using TestDatabase old = await TestDatabase.OpenAsync(database);
        // as 0.9.0 created them: nothing said about how identifiers are compared, so that MySQL and
        // MariaDB take two that differ in case for one, which version 2 changes
        foreach (string statement in DbSsfSchema.Statements(DbSsfSchema.MigrationScript("V1__baseline.sql")!))
        {
            await old.ExecuteAsync(statement);
        }
        await old.UpdateAsync("INSERT INTO " + DbSsfSchema.ProcessedSetTable(Prefix) + " (ISSUER, JTI, STATE, STATE_CHANGED_AT) VALUES (?, ?, ?, ?)",
            Issuer, "kept", "PROCESSED", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        // the baseline is noted, not run: creating the tables again would fail
        Assert.Equal(AllVersions.Skip(1), (await DbSsfSchema.MigrateAsync(old.Db, Prefix)).Select(migration => migration.Version));
        Assert.Equal(AllVersions[^1], await Versions(old).VersionAsync());
        await AssertStoresWorkAsync(old.Db, Prefix);
        // with the rows it had
        Assert.Equal(2, await old.CountAsync(DbSsfSchema.ProcessedSetTable(Prefix)));
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task TablesOfTheFirstReleaseAreBroughtToTheBaselineFirst(string database)
    {
        if (!TestDatabase.HadTablesBeforeTheSchemaHadVersionsOn(database))
        {
            // no release before the schema had versions had tables for this database
            return;
        }
        await using TestDatabase first = await TestDatabase.OpenAsync(database);
        // 0.1.0: no state of a SET, and no table of acknowledgements
        foreach (string statement in DbSsfSchema.Statements(DbSsfSchema.Migrations[0].Sql))
        {
            await first.ExecuteAsync(statement);
        }
        Assert.False(await first.Db.TableExistsAsync(DbSsfSchema.PollAckTable(Prefix)));

        Assert.Equal(AllVersions.Skip(1), (await DbSsfSchema.MigrateAsync(first.Db, Prefix)).Select(migration => migration.Version));
        Assert.Empty(await DbSsfSchema.MissingUpgradesAsync(first.Db, DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.ProcessedSetUpgrades(Prefix)));
        await AssertStoresWorkAsync(first.Db, Prefix);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ReceiverAppliesItsOwnMigrationsAndLeavesTheOnesOfATransmitterAlone(string database)
    {
        await using TestDatabase shared = await TestDatabase.OpenAsync(database);
        // a transmitter in the same database, under the same prefix, with a migration of its own
        // that is at version 3 and one that failed
        DbSsfMigrator transmitter = new(shared.Db, DbSsfSchema.SchemaVersionTable(Prefix), DbSsfMigrator.Transmitter);
        await Assert.ThrowsAsync<SsfDbException>(() => transmitter.MigrateAsync(
        [
            new DbSsfVersionedMigration(1, "one", []),
            new DbSsfVersionedMigration(2, "two", []),
            new DbSsfVersionedMigration(3, "three", []),
            new DbSsfVersionedMigration(4, "broken", ["ALTER TABLE NO_SUCH_TABLE_OF_OURS ADD X INTEGER"]),
        ]).AsTask());

        // the receiver starts at its own version 1, and is not held up
        Assert.Equal(AllVersions, (await DbSsfSchema.MigrateAsync(shared.Db, Prefix)).Select(migration => migration.Version));
        Assert.Equal(AllVersions[^1], await Versions(shared).VersionAsync());
        Assert.Equal(3, await transmitter.VersionAsync());
        Assert.Null(await DbSsfSchema.MismatchAsync(shared.Db, Prefix));
        await AssertStoresWorkAsync(shared.Db, Prefix);
    }

    /// <summary>
    /// The versions of the migrations of this release.
    /// </summary>
    private static int[] AllVersions => DbSsfSchema.VersionedMigrations(Prefix, null).Select(migration => migration.Version).ToArray();

    private static DbSsfMigrator Versions(TestDatabase database)
    {
        return new DbSsfMigrator(database.Db, DbSsfSchema.SchemaVersionTable(Prefix), DbSsfSchema.Component);
    }

    /// <summary>
    /// The stores work on the tables, which on MySQL and MariaDB says that identifiers are compared
    /// exactly: a store refuses a table that does not.
    /// </summary>
    private static async Task AssertStoresWorkAsync(ISsfDbOperations db, string prefix)
    {
        DbSsfJtiDedupStore dedup = new(db, prefix);
        await dedup.PrepareTableAsync(false);
        Assert.True((await dedup.ClaimAsync(Set("jti-1"))).IsNew);
        DbSsfPollAckStore acks = new(db, prefix);
        await acks.PrepareTableAsync(false);
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("jti-1"));
        Assert.Equal(1, await acks.CountAsync(Issuer));
        DbSsfTokenRevocationStore revocations = new(db, TimeSpan.FromMinutes(1), prefix);
        await revocations.PrepareTableAsync(false);
        await revocations.RevokeSessionAsync(Issuer, "s");
    }

    private static SsfEventToken Set(string jti)
    {
        return new SsfEventToken(jti, Issuer, Now, null, [], null, null, SsfJson.EmptyObject);
    }

    private static string Normalize(string statement)
    {
        return System.Text.RegularExpressions.Regex.Replace(statement, @"\s+", " ").Trim();
    }

    /// <summary>
    /// The database as a node sees it, with a listener that is told of every call, before and after
    /// it: the method (<c>update</c>, <c>query</c>, <c>execute</c>, <c>tableExists</c>) and the
    /// phase (<c>before</c>, <c>after</c>).
    /// </summary>
    private sealed class InterceptedDb(ISsfDbOperations db, Func<string, string, Task> listener) : ISsfDbOperations
    {
        public async ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            await listener("update", "before");
            try
            {
                return await db.UpdateAsync(sql, args, cancellationToken);
            }
            finally
            {
                await listener("update", "after");
            }
        }

        public async ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            await listener("query", "before");
            try
            {
                return await db.QueryAsync(sql, maxRows, mapper, args, cancellationToken);
            }
            finally
            {
                await listener("query", "after");
            }
        }

        public async ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default)
        {
            await listener("execute", "before");
            try
            {
                await db.ExecuteAsync(sql, cancellationToken);
            }
            finally
            {
                await listener("execute", "after");
            }
        }

        public async ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
        {
            await listener("tableExists", "before");
            try
            {
                return await db.TableExistsAsync(table, cancellationToken);
            }
            finally
            {
                await listener("tableExists", "after");
            }
        }

        public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default)
        {
            return db.DatabaseProductNameAsync(cancellationToken);
        }
    }
}
