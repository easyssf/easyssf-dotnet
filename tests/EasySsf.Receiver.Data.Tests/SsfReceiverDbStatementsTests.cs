using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Hosting;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Revocation;
using EasySsf.Receiver.Set;
using EasySsf.Testing;

using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// The SQL of the stores of the receiver is in one place, where an installation replaces a
/// statement, and the stores run nothing else.
/// </summary>
public sealed class SsfReceiverDbStatementsTests
{
    private const string Issuer = "https://tx.example";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    /// <summary>
    /// The statements of an installation: each with a comment of its own, and noted when a store
    /// asks for it.
    /// </summary>
    private sealed class NotedStatements(string tablePrefix) : SsfReceiverDbStatements(tablePrefix)
    {
        public HashSet<string> Asked { get; } = [];

        private string Noted(string name, string sql)
        {
            lock (Asked)
            {
                Asked.Add(name);
            }
            return sql + " /* acme " + name + " */";
        }

        public override string ProcessedSetInsert => Noted(nameof(ProcessedSetInsert), base.ProcessedSetInsert);

        public override string ProcessedSetSelect => Noted(nameof(ProcessedSetSelect), base.ProcessedSetSelect);

        public override string ProcessedSetMoveClaim => Noted(nameof(ProcessedSetMoveClaim), base.ProcessedSetMoveClaim);

        public override string ProcessedSetMarkProcessed => Noted(nameof(ProcessedSetMarkProcessed), base.ProcessedSetMarkProcessed);

        public override string ProcessedSetDelete => Noted(nameof(ProcessedSetDelete), base.ProcessedSetDelete);

        public override string ProcessedSetDeleteExpired => Noted(nameof(ProcessedSetDeleteExpired), base.ProcessedSetDeleteExpired);

        public override string PollAckInsert => Noted(nameof(PollAckInsert), base.PollAckInsert);

        public override string PollAckSelect => Noted(nameof(PollAckSelect), base.PollAckSelect);

        public override string PollAckDelete(int jtis)
        {
            return Noted(nameof(PollAckDelete), base.PollAckDelete(jtis));
        }

        public override string PollAckCount => Noted(nameof(PollAckCount), base.PollAckCount);

        public override string PollAckDeleteExpired => Noted(nameof(PollAckDeleteExpired), base.PollAckDeleteExpired);

        public override string RevocationInsert => Noted(nameof(RevocationInsert), base.RevocationInsert);

        public override string RevocationUpdate => Noted(nameof(RevocationUpdate), base.RevocationUpdate);

        public override string RevocationExtend => Noted(nameof(RevocationExtend), base.RevocationExtend);

        public override string RevocationSelectRow => Noted(nameof(RevocationSelectRow), base.RevocationSelectRow);

        public override string RevocationSelectRevokedAt => Noted(nameof(RevocationSelectRevokedAt), base.RevocationSelectRevokedAt);

        public override string RevocationSelect(int identifiers)
        {
            return Noted(nameof(RevocationSelect), base.RevocationSelect(identifiers));
        }

        public override string RevocationDeleteExpired => Noted(nameof(RevocationDeleteExpired), base.RevocationDeleteExpired);
    }

    /// <summary>
    /// Refuses every statement that is not one of the installation.
    /// </summary>
    private sealed class OnlyNoted(ISsfDbOperations db) : ISsfDbOperations
    {
        private static string Checked(string sql)
        {
            Assert.Contains("/* acme ", sql);
            return sql;
        }

        public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            return db.UpdateAsync(Checked(sql), args, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            return db.QueryAsync(Checked(sql), maxRows, mapper, args, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            return db.QueryAsync(Checked(sql), mapper, args, cancellationToken);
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

    private static SsfEventToken Set(string jti)
    {
        return new SsfEventToken(jti, Issuer, Now, null, [], null, null, SsfJson.EmptyObject);
    }

    [Fact]
    public void StatementsNameTheirTablesAndRefuseAPrefixThatIsNoName()
    {
        Assert.Throws<ArgumentException>(() => new SsfReceiverDbStatements("X; DROP TABLE Y;"));
        SsfReceiverDbStatements standard = new();
        SsfReceiverDbStatements acme = new("ACME_");
        Assert.Equal(("EASYSSF_PROCESSED_SET", "EASYSSF_POLL_ACK", "EASYSSF_REVOCATION"), (standard.ProcessedSetTable, standard.PollAckTable, standard.RevocationTable));
        Assert.Equal("ACME_", acme.TablePrefix);
        Assert.Equal("?, ?, ?", SsfReceiverDbStatements.Placeholders(3));
        // as the statements of the Java library, whose tables these are
        Assert.Equal("INSERT INTO ACME_PROCESSED_SET (ISSUER, JTI, STATE, STATE_CHANGED_AT) VALUES (?, ?, ?, ?)", acme.ProcessedSetInsert);
        Assert.Equal("UPDATE ACME_PROCESSED_SET SET STATE = 'PROCESSED', STATE_CHANGED_AT = ? WHERE ISSUER = ? AND JTI = ? AND STATE = 'IN_PROGRESS'"
            + " AND STATE_CHANGED_AT = ?", acme.ProcessedSetMarkProcessed);
        Assert.Equal("DELETE FROM ACME_POLL_ACK WHERE ISSUER = ? AND JTI IN (?, ?)", acme.PollAckDelete(2));
        Assert.Equal("SELECT KIND, REVOKED_AT FROM ACME_REVOCATION WHERE EXPIRES_AT > ? AND ISSUER = ? AND ((KIND = ? AND ID = ?) OR (KIND = ? AND ID = ?))",
            acme.RevocationSelect(2));
        // which of two revocations a statement is for is said by the statement
        Assert.EndsWith(" AND REVOKED_AT <= ?", acme.RevocationUpdate);
        Assert.EndsWith(" AND REVOKED_AT > ? AND EXPIRES_AT < ?", acme.RevocationExtend);
        // and neither keeps a revocation for less long than it is kept
        Assert.Contains("EXPIRES_AT = CASE WHEN EXPIRES_AT > ? THEN EXPIRES_AT ELSE ? END", acme.RevocationUpdate);
        Assert.Equal("SELECT REVOKED_AT, EXPIRES_AT FROM ACME_REVOCATION WHERE KIND = ? AND ISSUER = ? AND ID = ?", acme.RevocationSelectRow);
    }

    /// <summary>
    /// Every statement the stores run is one of the statements they were given: an installation
    /// that overrides a member has its statement run, and no store has SQL of its own.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task StoresRunTheStatementsOfAnInstallationAndNoOther(string database)
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(database);
        await DbSsfSchema.MigrateAsync(db.Db, DbSsfSchema.DefaultTablePrefix);
        NotedStatements statements = new(DbSsfSchema.DefaultTablePrefix);
        OnlyNoted only = new(db.Db);
        TestClock clock = new(Now);
        DbSsfJtiDedupStore dedup = new(only, statements, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfPollAckStore acks = new(only, statements, clock) { Retention = TimeSpan.FromDays(1) };
        DbSsfTokenRevocationStore revocations = new(only, TimeSpan.FromMinutes(10), statements, clock);
        Assert.Equal((statements.ProcessedSetTable, statements.PollAckTable, statements.RevocationTable), (dedup.Table, acks.Table, revocations.Table));

        SsfJtiClaim claim = await dedup.ClaimAsync(Set("jti-1"));
        Assert.Same(SsfJtiClaim.InProgress, await dedup.ClaimAsync(Set("jti-1")));
        await dedup.ProcessedAsync(Set("jti-1"), (await dedup.RenewAsync(Set("jti-1"), claim))!);
        await dedup.ForgetAsync(Set("jti-2"), await dedup.ClaimAsync(Set("jti-2")));
        await acks.RecordAsync(Issuer, SsfPendingAck.Ack("jti-1"));
        Assert.Single(await acks.PendingAsync(Issuer, 10));
        Assert.Equal(1, await acks.CountAsync(Issuer));
        await acks.RemoveAsync(Issuer, ["jti-1"]);
        await revocations.RevokeSessionAsync(Issuer, "session-1");
        await revocations.RevokeSubjectAsync(Issuer, "alice", Now);
        // an event delivered late, which extends what is more recent
        await revocations.RevokeSubjectAsync(Issuer, "alice", Now.AddMinutes(-5));
        Assert.Equal(Now, await revocations.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.True(await revocations.IsRevokedAsync(Issuer, "session-1", "alice", Now));
        clock.Advance(TimeSpan.FromDays(2));
        await dedup.PurgeExpiredAsync();
        await acks.PurgeExpiredAsync();
        await revocations.PurgeExpiredAsync();

        // every member there is was asked for by a store
        string[] members = [.. typeof(SsfReceiverDbStatements).GetMembers().Where(member => member.DeclaringType == typeof(SsfReceiverDbStatements)
            && member is System.Reflection.PropertyInfo { GetMethod.IsVirtual: true } or System.Reflection.MethodInfo { IsVirtual: true, IsSpecialName: false })
            .Select(member => member.Name).Where(name => !name.EndsWith("Table", StringComparison.Ordinal)).Order()];
        Assert.Equal(18, members.Length);
        Assert.Equal(members, statements.Asked.Order());
    }

    [Fact]
    public async Task HostRunsTheStatementsTheApplicationRegistered()
    {
        using TestTransmitter transmitter = new();
        await using TestDatabase db = await TestDatabase.OpenAsync(TestDatabase.Sqlite);
        await DbSsfSchema.MigrateAsync(db.Db, DbSsfSchema.DefaultTablePrefix);
        NotedStatements statements = new(DbSsfSchema.DefaultTablePrefix);
        ServiceCollection services = new();
        services.AddSingleton<SsfReceiverDbStatements>(statements);
        services.AddReceiver(ReceiverServices.Settings(transmitter), transmitter).AddDatabaseStores(_ => db.Db);
        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<ISsfTokenRevocationStore>().RevokeSessionAsync(Issuer, "session-1");
        Assert.Contains(nameof(SsfReceiverDbStatements.RevocationInsert), statements.Asked);
        Assert.Equal(1, await db.CountAsync("EASYSSF_REVOCATION"));

        // statements for other tables than the configuration names stop the start
        ServiceCollection other = new();
        other.AddSingleton(new SsfReceiverDbStatements("OTHER_"));
        other.AddReceiver(ReceiverServices.Settings(transmitter), transmitter).AddDatabaseStores(_ => db.Db);
        await using ServiceProvider mismatched = other.BuildServiceProvider();
        SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(() => mismatched.GetRequiredService<DbSsfStores>());
        Assert.Equal("EasySsf:Receiver:Data:TablePrefix", ex.Key);
    }
}
