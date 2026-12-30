using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// A theory for Oracle Database and Microsoft SQL Server, which are not started by the tests and
/// are part of no build, the CI included: running them takes accepting a license, which is for
/// whoever runs them to do. It is skipped unless the tests were built with the drivers
/// (<c>EASYSSF_EXTERNAL_DATABASE_TESTS=true</c>) and told where a database is
/// (<c>EASYSSF_TEST_SQLSERVER</c>, <c>EASYSSF_TEST_ORACLE</c>: the connection string of a user that
/// may create databases, or users); a case whose database was not named does nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ExternalDatabaseTheoryAttribute : TheoryAttribute
{
    public ExternalDatabaseTheoryAttribute()
    {
        if (!TestDatabase.HasExternal(TestDatabase.SqlServer) && !TestDatabase.HasExternal(TestDatabase.Oracle))
        {
            Skip = "Build with EASYSSF_EXTERNAL_DATABASE_TESTS=true and set " + TestDatabase.ExternalVariable(TestDatabase.SqlServer) + " or "
                + TestDatabase.ExternalVariable(TestDatabase.Oracle) + " to the connection string of a database that runs";
        }
    }
}

/// <summary>
/// The stores on Oracle Database and Microsoft SQL Server, which have types of their own, and of
/// which SQL Server compares text without its trailing spaces. Each test has a database, or a
/// user, of its own, which is dropped when it is over.
/// </summary>
public sealed class ExternalDatabaseStoresTests
{
    private const string Issuer = "https://tx.example";

    private const string Prefix = DbSsfSchema.DefaultTablePrefix;

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    private static SsfEventToken Set(string jti, string issuer = Issuer)
    {
        return new SsfEventToken(jti, issuer, Now, null, [], null, null, SsfJson.EmptyObject);
    }

    [ExternalDatabaseTheory]
    [InlineData(TestDatabase.SqlServer)]
    [InlineData(TestDatabase.Oracle)]
    public async Task TablesAreCreatedByTheMigrationsAndCompareIdentifiersExactly(string kind)
    {
        if (!TestDatabase.HasExternal(kind))
        {
            return;
        }
        await using TestDatabase db = await TestDatabase.OpenAsync(kind);
        string? product = await db.Db.DatabaseProductNameAsync();
        Assert.Equal((kind == TestDatabase.SqlServer) ? SsfDbDatabase.SqlServer : SsfDbDatabase.Oracle, SsfDbDatabases.Of(product));
        Assert.Contains("EASYSSF_SCHEMA_VERSION", await DbSsfSchema.MismatchAsync(db.Db, Prefix));
        Assert.Equal([1, 2], (await DbSsfSchema.MigrateAsync(db.Db, Prefix)).Select(migration => migration.Version));
        Assert.Empty(await DbSsfSchema.MigrateAsync(db.Db, Prefix));
        Assert.Null(await DbSsfSchema.MismatchAsync(db.Db, Prefix));
        TestClock clock = new(Now);
        DbSsfJtiDedupStore dedup = new(db.Db, Prefix, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfPollAckStore acks = new(db.Db, Prefix, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfTokenRevocationStore revocations = new(db.Db, TimeSpan.FromMinutes(10), Prefix, clock);
        // the tables as the migration made them are the ones the stores take
        await dedup.PrepareTableAsync(false);
        await acks.PrepareTableAsync(false);
        await revocations.PrepareTableAsync(false);
        foreach (string table in new[] { DbSsfSchema.ProcessedSetTable(Prefix), DbSsfSchema.RevocationTable(Prefix), DbSsfSchema.PollAckTable(Prefix) })
        {
            Assert.True(await DbSsfSchema.ComparesIdentifiersExactlyAsync(db.Db, table), table);
            // the probe is no row of a store
            Assert.Equal(0, await db.CountAsync(table));
        }

        // RFC 7519, section 4.1.7: a jti is compared as it is
        // with the two ways to write a letter with an accent, and a character outside of the Basic Multilingual Plane
        foreach (string jti in new[] { "jti-a", "jti-a ", "jti-a  ", "JTI-A", " jti-a", "jti-\u00e4", "jti-a\u0308", "jti-\uD83D\uDD11" })
        {
            Assert.True((await dedup.ClaimAsync(Set(jti))).IsNew, "'" + jti + "'");
        }
        Assert.False((await dedup.ClaimAsync(Set("jti-a "))).IsNew);
        // and so is an issuer
        Assert.True((await dedup.ClaimAsync(Set("jti-a", Issuer + " "))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("jti-a", Issuer.ToUpperInvariant()))).IsNew);

        // a claim is renewed, completed and forgotten
        SsfEventToken set = Set("jti-b ");
        SsfJtiClaim claim = await dedup.ClaimAsync(set);
        Assert.Same(SsfJtiClaim.InProgress, await dedup.ClaimAsync(set));
        SsfJtiClaim renewed = (await dedup.RenewAsync(set, claim))!;
        await dedup.ProcessedAsync(set, renewed);
        Assert.Same(SsfJtiClaim.Processed, await dedup.ClaimAsync(set));
        SsfEventToken forgotten = Set("jti-c ");
        await dedup.ForgetAsync(forgotten, await dedup.ClaimAsync(forgotten));
        Assert.True((await dedup.ClaimAsync(forgotten)).IsNew);
        // an abandoned claim is taken over after the lease
        SsfEventToken abandoned = Set("jti-d");
        await dedup.ClaimAsync(abandoned);
        clock.Advance(dedup.Lease + TimeSpan.FromSeconds(1));
        Assert.True((await dedup.ClaimAsync(abandoned)).IsNew);

        // acknowledgements are read back as they were given
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-a", null, null));
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-a", null, null));
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-a ", "invalid_request", "T\u00ebst \uD83D\uDD11"));
        await acks.RecordAsync(Issuer, new SsfPendingAck("jti-e|", null, null));
        IReadOnlyList<SsfPendingAck> pending = await acks.PendingAsync(Issuer, 10);
        Assert.Equal(["jti-a", "jti-a ", "jti-e|"], pending.Select(ack => ack.Jti).Order(StringComparer.Ordinal));
        Assert.Equal("T\u00ebst \uD83D\uDD11", pending.Single(ack => ack.Jti == "jti-a ").ErrorDescription);
        Assert.Single(await acks.PendingAsync(Issuer, 1));
        Assert.Equal(3, await acks.CountAsync(Issuer));
        Assert.Equal(0, await acks.CountAsync(Issuer + " "));
        await acks.RemoveAsync(Issuer, ["jti-a ", "jti-e|"]);
        Assert.Equal(["jti-a"], (await acks.PendingAsync(Issuer, 10)).Select(ack => ack.Jti));

        // revocations, also of an identifier the column keeps as its SHA-256
        await revocations.RevokeSessionAsync(Issuer, "session-1 ");
        await revocations.RevokeSessionAsync(Issuer, "session-1 ");
        Assert.True(await revocations.IsRevokedAsync(Issuer, "session-1 ", null, null));
        Assert.False(await revocations.IsRevokedAsync(Issuer, "session-1", null, null));
        Assert.False(await revocations.IsRevokedAsync(Issuer, "SESSION-1 ", null, null));
        string longSession = new('s', 300);
        await revocations.RevokeSessionAsync(Issuer, longSession);
        Assert.True(await revocations.IsRevokedAsync(Issuer, longSession, null, null));
        Assert.False(await revocations.IsRevokedAsync(Issuer, longSession + "s", null, null));
        await revocations.RevokeSubjectAsync(Issuer, "alice ", Now);
        Assert.Equal(Now, await revocations.GetSubjectRevokedAtAsync(Issuer, "alice "));
        Assert.Null(await revocations.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.True(await revocations.IsRevokedAsync(Issuer, null, "alice ", Now.AddMinutes(-1)));
        Assert.False(await revocations.IsRevokedAsync(Issuer, null, "alice ", Now.AddMinutes(1)));

        // what a column cannot keep is said by the store, not by the database
        await Assert.ThrowsAsync<ArgumentException>(() => dedup.ClaimAsync(Set("jti-f", "https://tx.example/" + new string('i', 250))).AsTask());
        // 255 characters with one outside of the Basic Multilingual Plane, which .NET has as 256:
        // Oracle Database counts characters, SQL Server what .NET counts
        string supplementary = "https://tx.example/\uD83D\uDD11" + new string('i', 255 - 20);
        Assert.Equal(256, supplementary.Length);
        if (kind == TestDatabase.Oracle)
        {
            Assert.True((await dedup.ClaimAsync(Set("jti-g", supplementary))).IsNew);
        }
        else
        {
            await Assert.ThrowsAsync<ArgumentException>(() => dedup.ClaimAsync(Set("jti-g", supplementary)).AsTask());
        }
        // an issuer and a jti of the most the columns keep
        Assert.True((await dedup.ClaimAsync(Set(new string('j', 255), "https://tx.example/" + new string('i', 255 - 19)))).IsNew);

        // what has expired is removed
        clock.Advance(TimeSpan.FromDays(2));
        Assert.True(await dedup.PurgeExpiredAsync() > 0);
        Assert.Equal(1, await acks.PurgeExpiredAsync());
        Assert.True(await revocations.PurgeExpiredAsync() > 0);
        Assert.Equal(0, await db.CountAsync(DbSsfSchema.ProcessedSetTable(Prefix)));
        Assert.Equal(0, await db.CountAsync(DbSsfSchema.RevocationTable(Prefix)));
    }

    /// <summary>
    /// A table an installation made with a collation that takes two identifiers for one is refused
    /// by the stores and not rebuilt, with the schema of the database named.
    /// </summary>
    [ExternalDatabaseTheory]
    [InlineData(TestDatabase.SqlServer)]
    public async Task TableThatComparesInexactlyIsRefusedWithTheSchemaOfTheDatabase(string kind)
    {
        if (!TestDatabase.HasExternal(kind))
        {
            return;
        }
        await using TestDatabase db = await TestDatabase.OpenAsync(kind);
        string? product = await db.Db.DatabaseProductNameAsync();
        foreach (string type in db.TypesThatCompareInexactly)
        {
            foreach (string statement in DbSsfSchema.CreateProcessedSetTable(Prefix, product))
            {
                await db.ExecuteAsync(System.Text.RegularExpressions.Regex.Replace(statement, @"(ISSUER|JTI) NVARCHAR\(256\) COLLATE \w+ NOT NULL",
                    "$1 " + type + " NOT NULL"));
            }
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new DbSsfJtiDedupStore(db.Db, Prefix).PrepareTableAsync(true).AsTask());
            Assert.Contains("schema-sqlserver.sql", ex.Message);
            Assert.Equal(0, await db.CountAsync(DbSsfSchema.ProcessedSetTable(Prefix)));
            await db.ExecuteAsync("DROP TABLE " + DbSsfSchema.ProcessedSetTable(Prefix));
        }
        // a store whose table is missing creates it with the types of the database
        DbSsfJtiDedupStore dedup = new(db.Db, Prefix);
        await dedup.PrepareTableAsync(true);
        Assert.True((await dedup.ClaimAsync(Set("jti-a"))).IsNew);
        Assert.True((await dedup.ClaimAsync(Set("jti-a "))).IsNew);
        // and one that may not create it names the schema of the database
        InvalidOperationException missing = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DbSsfPollAckStore(db.Db, Prefix).PrepareTableAsync(false).AsTask());
        Assert.Contains("schema-sqlserver.sql", missing.Message);
    }
}
