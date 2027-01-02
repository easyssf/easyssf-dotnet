using System.Text.Json.Nodes;
using System.Transactions;

using EasySsf.Core.Caep;
using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Receiver.Data;
using EasySsf.Receiver.Data.Tests;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Data.Tests;

/// <summary>
/// The stores of the transmitter on a database: SQLite always, PostgreSQL, MySQL and MariaDB with
/// <c>EASYSSF_DATABASE_TESTS</c>.
/// </summary>
public sealed class DbSsfTransmitterStoresTests
{
    private const string Issuer = "https://tx.example/tenants/acme";

    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    public static TheoryData<string> Databases => TestDatabase.All;

    private static async Task<TestDatabase> OpenAsync(string kind)
    {
        TestDatabase database = await TestDatabase.OpenAsync(kind);
        await DbSsfTransmitterSchema.MigrateAsync(database.Db);
        return database;
    }

    private static SsfOutboxEntry Entry(string streamId, string jti, bool pushed = true, SsfOutboxStatus status = SsfOutboxStatus.Pending,
            string eventType = SsfEventTypes.CaepSessionRevoked, DateTimeOffset? at = null, long generation = 0)
    {
        DateTimeOffset when = at ?? T0;
        return new SsfOutboxEntry(streamId, jti, "header.claims.signature-of-" + jti, eventType, eventType == SsfEventTypes.SsfStreamUpdated, generation,
            status, 0, when, null, when, null, pushed);
    }

    /// <summary>
    /// Gives up the SETs that waited too long, the ones that are pushed and the ones that wait for a poll.
    /// </summary>
    private static async Task<IReadOnlyList<SsfOutboxEntry>> GiveUpAsync(ISsfOutboxStore outbox, DateTimeOffset createdBefore, DateTimeOffset now, string reason)
    {
        return [.. await outbox.GiveUpWaitingAsync(SsfOutboxKinds.Push, createdBefore, now, reason),
            .. await outbox.GiveUpWaitingAsync(SsfOutboxKinds.Poll, createdBefore, now, reason)];
    }

    private static async Task PurgeAsync(ISsfOutboxStore outbox, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore)
    {
        await outbox.PurgeAsync(SsfOutboxKinds.Push, deliveredBefore, deadBefore);
        await outbox.PurgeAsync(SsfOutboxKinds.Poll, deliveredBefore, deadBefore);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;

        public override DateTimeOffset GetUtcNow()
        {
            return Now;
        }
    }

    // ---- the schema

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SchemaIsCreatedOnceAndNotedAsTheTransmitters(string kind)
    {
        await using TestDatabase database = await TestDatabase.OpenAsync(kind);
        // an installation that may not change its tables is told that they are not there
        Assert.Contains("EASYSSF_SCHEMA_VERSION", await DbSsfTransmitterSchema.MismatchAsync(database.Db));
        Assert.Equal([1, 2, 3, 4], (await DbSsfTransmitterSchema.MigrateAsync(database.Db)).Select(migration => migration.Version));
        Assert.Empty(await DbSsfTransmitterSchema.MigrateAsync(database.Db));
        Assert.Null(await DbSsfTransmitterSchema.MismatchAsync(database.Db));
        Assert.Equal(["transmitter", "transmitter", "transmitter", "transmitter"], await database.QueryAsync(
            "SELECT COMPONENT FROM EASYSSF_SCHEMA_VERSION ORDER BY VERSION", reader => reader.GetString(0)));
        // the generation of a stream came with version 2
        Assert.Equal(0, await database.CountAsync("EASYSSF_STREAM WHERE GENERATION IS NOT NULL"));
        // the index for what was settled long enough ago to be removed came with version 3: it is there
        await Assert.ThrowsAnyAsync<Exception>(
            () => database.ExecuteAsync("CREATE INDEX EASYSSF_OUTBOX_SETTLED ON EASYSSF_OUTBOX (KIND, STATUS, SETTLED_AT)").AsTask());
        // and so is the one for the entries of one issuer, which came with version 4
        await Assert.ThrowsAnyAsync<Exception>(
            () => database.ExecuteAsync("CREATE INDEX EASYSSF_OUTBOX_ISSUER ON EASYSSF_OUTBOX (KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)").AsTask());
        // a receiver in the same database keeps its versions next to them
        await DbSsfSchema.MigrateAsync(database.Db, DbSsfSchema.DefaultTablePrefix);
        Assert.Empty(await DbSsfTransmitterSchema.MigrateAsync(database.Db));
        Assert.Contains("receiver", await database.QueryAsync("SELECT COMPONENT FROM EASYSSF_SCHEMA_VERSION", reader => reader.GetString(0)));
    }

    /// <summary>
    /// An installation that has the tables of version 2 gets the indexes of versions 3 and 4 and
    /// nothing else, and what is in its outbox stays.
    /// </summary>
    private const string Webhooks = "orders-webhook";

    /// <summary>
    /// An entry of the application is none of the SETs: what is asked about the SETs of a stream,
    /// and what changes them, passes it over, also where its owner has the name of a stream. A
    /// receiver is never handed the payload of the application, and a paused stream holds nothing
    /// of it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntryOfTheApplicationIsNoneOfTheSetsOfAStream(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            await outbox.DiscardAsync("stream-1", true);
            await outbox.RemoveAsync("stream-1", "order-1");
            // the owner has the name of a stream, which nothing keeps an application from
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of(Webhooks, "stream-1", "order-1", "order.created", "{\"order\":1}", T0, "{\"tenant\":\"acme\"}")));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "jti-1", pushed: false)));

            Assert.Equal(["jti-1"], (await outbox.WaitingAsync("stream-1", 10)).Select(entry => entry.Jti));
            Assert.Equal(["jti-1"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
            Assert.Empty(await outbox.DueAsync(T0, 10));
            SsfOutboxEntry set = Assert.Single(await outbox.ClaimDueAsync(SsfOutboxKinds.Poll, T0.AddDays(1), 10));
            Assert.Equal("jti-1", set.Jti);
            Assert.True(await outbox.UpdateAsync(set));

            await outbox.HoldAsync("stream-1");
            Assert.Equal(["stream-1"], await outbox.HeldStreamsAsync());
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("stream-1", "order-1"))!.Status);
            await outbox.ReleaseAsync("stream-1");
            await outbox.RetargetAsync("stream-1", true);
            Assert.Equal(Webhooks, (await outbox.FindAsync("stream-1", "order-1"))!.Kind);
            Assert.True((await outbox.FindAsync("stream-1", "jti-1"))!.Pushed);

            Assert.DoesNotContain(await outbox.FindByStatusAsync(SsfOutboxStatus.Pending, 10), entry => !entry.IsSet);
            Assert.Equal(1, (await outbox.CountAsync()).Values.Sum());
            Assert.Equal(["jti-1"], (await GiveUpAsync(outbox, T0.AddDays(1), T0.AddDays(1), "too old")).Select(entry => entry.Jti));
            await PurgeAsync(outbox, T0.AddDays(9), T0.AddDays(9));
            Assert.Null(await outbox.FindAsync("stream-1", "jti-1"));

            // the stream is deleted with everything of it: the entry of the application stays
            await outbox.DiscardAsync("stream-1", true);
            SsfOutboxEntry order = (await outbox.FindAsync("stream-1", "order-1"))!;
            Assert.Equal((Webhooks, "stream-1", "order-1", "order.created", "{\"order\":1}", "{\"tenant\":\"acme\"}", SsfOutboxStatus.Pending, false),
                (order.Kind, order.Owner, order.CorrelationId, order.Type, order.Payload, order.Metadata, order.Status, order.IsSet));
            Assert.DoesNotContain("order\":1", order.ToString());
            await outbox.RemoveAsync("stream-1", "order-1");
        }
        // an entry of the application has a kind of its own, which a column can keep
        Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of(SsfOutboxKinds.Push, "owner", "id", "type", "payload", T0));
        Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of(SsfOutboxKinds.Poll, "owner", "id", "type", "payload", T0));
        Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of(new string('k', 65), "owner", "id", "type", "payload", T0));
        Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of(" ", "owner", "id", "type", "payload", T0));
    }

    /// <summary>
    /// Whether two kinds that differ in case only are one kind is not for the place the outbox is
    /// kept to say, a database that compares text without regard to case, as MySQL, MariaDB and
    /// SQL Server do by default, or one that does not: a kind is kept in lower case, and is found
    /// however it is written. A kind of the SETs is itself however it is written.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task KindIsTheSameHoweverItIsWritten(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Assert.Equal("app-mail", SsfOutboxKinds.Of("APP-Mail"));
        Assert.Equal("app-mail", SsfOutboxEntry.Of("APP-Mail", "owner", "id", "type", "payload", T0).Kind);
        Assert.Equal("app-mail", new SsfOutboxDrainer(new InMemorySsfOutboxStore(), "App-MAIL", null, new SsfOutboxSettings()).Kind);
        Assert.Equal(SsfOutboxKinds.Push, SsfOutboxKinds.Of("set_push"));
        Assert.Equal(SsfOutboxKinds.Poll, SsfOutboxKinds.Of("Set_Poll"));
        // an entry of the application is none of the SETs, however the kind is written
        Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of("set_push", "owner", "id", "type", "payload", T0));
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            await outbox.RemoveAsync("shop-a", "m1");
            // however the entry was made
            SsfOutboxEntry written = SsfOutboxEntry.Of("app-mail", "shop-a", "m1", "welcome", "1", T0) with { Kind = "APP-Mail" };
            Assert.True(await outbox.AddAsync(written));
            Assert.Equal("app-mail", (await outbox.FindAsync("shop-a", "m1"))!.Kind);
            // one entry for the owner, not a second one of another kind
            Assert.False(await outbox.AddAsync(SsfOutboxEntry.Of("app-mail", "shop-a", "m1", "welcome", "2", T0)));
            Assert.Empty(await outbox.DueAsync(T0.AddMinutes(1), 10));
            foreach (string asked in new[] { "APP-MAIL", "App-Mail", "app-mail" })
            {
                SsfOutboxEntry claimed = Assert.Single(await outbox.ClaimDueAsync(asked, T0.AddMinutes(1), 10));
                Assert.Equal(("m1", "app-mail"), (claimed.CorrelationId, claimed.Kind));
                // written back under the kind as somebody wrote it: the same kind still
                Assert.True(await outbox.UpdateAsync(claimed with { Kind = asked }));
                Assert.Equal("app-mail", (await outbox.FindAsync("shop-a", "m1"))!.Kind);
            }
            Assert.Single(await outbox.GiveUpWaitingAsync("App-MAIL", T0.AddDays(1), T0.AddDays(1), "too old"));
            await outbox.PurgeAsync("APP-mail", T0.AddDays(9), T0.AddDays(9));
            Assert.Null(await outbox.FindAsync("shop-a", "m1"));
        }
    }

    /// <summary>
    /// A kind of the application is lower case letters of ASCII, digits and <c>. _ -</c> once it
    /// is in lower case. A database may overlook more than case, accents and trailing spaces for
    /// instance, and what it could take for another kind then is no kind: neither store takes or
    /// hands out one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task KindThatADatabaseMayTakeForAnotherIsRefused(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        string[] refused = ["mail ", " mail", "m\u00e4il", "M\u00c4IL", "orders webhook", "orders/webhook", "orders:webhook", " ", new string('k', 65)];
        foreach (string written in refused)
        {
            Assert.Throws<ArgumentException>(() => SsfOutboxKinds.Of(written));
            Assert.Throws<ArgumentException>(() => SsfOutboxEntry.Of(written, "owner", "id", "type", "payload", T0));
            Assert.Throws<ArgumentException>(() => new SsfOutboxDrainer(new InMemorySsfOutboxStore(), written, null, new SsfOutboxSettings()));
            Assert.False(SsfOutboxKinds.IsApplicationKind(written), written);
        }
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            await outbox.RemoveAsync("shop-a", "mail-1");
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of("mail", "shop-a", "mail-1", "welcome", "1", T0)));
            SsfOutboxEntry mail = Assert.Single(await outbox.ClaimDueAsync("mail", T0.AddMinutes(1), 10));
            foreach (string written in refused.Where(written => written.Trim().Length > 0 && written.Length <= 64))
            {
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.AddAsync(mail with { Jti = "other", Kind = written, ClaimToken = null }));
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.UpdateAsync(mail with { Kind = written }));
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.UpdateAsync(mail with { Kind = written, ClaimToken = null }));
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.ClaimDueAsync(written, T0.AddMinutes(1), 10));
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.GiveUpWaitingAsync(written, T0.AddDays(1), T0.AddDays(1), "too old"));
                await Assert.ThrowsAsync<ArgumentException>(async () => await outbox.PurgeAsync(written, T0.AddDays(9), T0.AddDays(9)));
            }
            // what is there is as it was
            Assert.Equal("mail", (await outbox.FindAsync("shop-a", "mail-1"))!.Kind);
            Assert.True(await outbox.UpdateAsync(mail));
            await outbox.RemoveAsync("shop-a", "mail-1");
        }
        foreach (string taken in new[] { "mail", "orders-webhook", "orders.webhook_v2", "a", new string('k', 64) })
        {
            Assert.True(SsfOutboxKinds.IsApplicationKind(taken), taken);
            Assert.Equal(taken, SsfOutboxEntry.Of(taken, "owner", "id", "type", "payload", T0).Kind);
        }
        Assert.False(SsfOutboxKinds.IsApplicationKind(SsfOutboxKinds.Push));
    }

    /// <summary>
    /// The entries of a kind of the application are handed out as the SETs are: of every owner the
    /// oldest that is due, each kind by itself, and given up and removed by their kind.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntriesOfAKindAreHandedOutGivenUpAndRemovedByTheirKind(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            foreach (string owner in new[] { "shop-a", "shop-b", "stream-1" })
            {
                await outbox.DiscardAsync(owner, true);
                foreach (string id in new[] { "order-1", "order-2", "mail-1" })
                {
                    await outbox.RemoveAsync(owner, id);
                }
            }
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of(Webhooks, "shop-a", "order-1", "order.created", "1", T0)));
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of(Webhooks, "shop-a", "order-2", "order.created", "2", T0.AddSeconds(1))));
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of(Webhooks, "shop-b", "order-1", "order.created", "3", T0.AddSeconds(2))));
            Assert.True(await outbox.AddAsync(SsfOutboxEntry.Of("mail", "shop-a", "mail-1", "welcome", "4", T0)));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "jti-1")));
            // once under its owner and its correlation identifier, whatever the kind
            Assert.False(await outbox.AddAsync(SsfOutboxEntry.Of("mail", "shop-a", "order-1", "welcome", "5", T0)));

            // the oldest of each owner, and nothing of an owner a look has tried
            IReadOnlyList<SsfOutboxEntry> heads = await outbox.ClaimDueAsync(Webhooks, T0.AddMinutes(1), 10);
            Assert.Equal([("shop-a", "order-1"), ("shop-b", "order-1")], heads.Select(entry => (entry.Owner, entry.CorrelationId)));
            Assert.All(heads, entry => Assert.Equal(Webhooks, entry.Kind));
            foreach (SsfOutboxEntry head in heads)
            {
                Assert.True(await outbox.UpdateAsync(head with { Status = SsfOutboxStatus.Delivered, Attempts = 1, SettledAt = T0.AddMinutes(1) }));
            }
            Assert.Empty(await outbox.ClaimDueAsync(Webhooks, T0.AddMinutes(1), 10, ["shop-a"]));
            SsfOutboxEntry next = Assert.Single(await outbox.ClaimDueAsync(Webhooks, T0.AddMinutes(1), 10));
            Assert.Equal("order-2", next.CorrelationId);
            Assert.True(await outbox.UpdateAsync(next));
            // the SETs and the other kind are each their own
            Assert.Equal(["jti-1"], (await outbox.DueAsync(T0.AddMinutes(1), 10)).Select(entry => entry.Jti));
            Assert.Equal(["mail-1"], (await outbox.ClaimDueAsync("mail", T0.AddMinutes(1), 10)).Select(entry => entry.CorrelationId));

            // given up by its kind
            await outbox.UpdateAsync((await outbox.FindAsync("shop-a", "mail-1"))!);
            await outbox.UpdateAsync((await outbox.FindAsync("stream-1", "jti-1"))!);
            SsfOutboxEntry old = Assert.Single(await outbox.GiveUpWaitingAsync(Webhooks, T0.AddHours(1), T0.AddHours(1), "too old"));
            Assert.Equal((Webhooks, "order-2", SsfOutboxDeadLetterCause.PendingMaxAge), (old.Kind, old.CorrelationId, old.DeadLetterCause!.Value));
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("shop-a", "mail-1"))!.Status);
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("stream-1", "jti-1"))!.Status);

            // and removed by its kind
            await outbox.PurgeAsync("mail", T0.AddDays(9), T0.AddDays(9));
            Assert.NotNull(await outbox.FindAsync("shop-a", "order-1"));
            await outbox.PurgeAsync(Webhooks, T0.AddDays(9), T0.AddDays(9));
            Assert.Null(await outbox.FindAsync("shop-a", "order-1"));
            Assert.Null(await outbox.FindAsync("shop-a", "order-2"));
            Assert.NotNull(await outbox.FindAsync("shop-a", "mail-1"));
        }
    }

    /// <summary>
    /// Why an entry was given up is kept with it, under the names the Java library keeps it, by a
    /// store in memory as by one on a database; an entry that is queued anew has none.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task CauseAnEntryWasGivenUpForIsKeptWithIt(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            await outbox.DiscardAsync("stream-1", true);
            Assert.True(await outbox.AddAsync(Entry("stream-1", "refused")));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "old", at: T0.AddDays(-5))));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "waits")));
            Assert.Null((await outbox.FindAsync("stream-1", "refused"))!.DeadLetterCause);

            foreach (SsfOutboxDeadLetterCause cause in Enum.GetValues<SsfOutboxDeadLetterCause>())
            {
                SsfOutboxEntry refused = (await outbox.FindAsync("stream-1", "refused"))!;
                Assert.True(await outbox.UpdateAsync(refused with { Status = SsfOutboxStatus.Dead, LastError = "refused", SettledAt = T0, DeadLetterCause = cause }));
                Assert.Equal(cause, (await outbox.FindAsync("stream-1", "refused"))!.DeadLetterCause);
                Assert.Equal(cause, SsfOutboxDeadLetterCauses.From(cause.Value()));
            }

            // given up for its age: handed back as it is then, and kept so
            SsfOutboxEntry old = Assert.Single(await GiveUpAsync(outbox, T0.AddDays(-3), T0, "Waited too long"));
            Assert.Equal(("old", SsfOutboxStatus.Dead, SsfOutboxDeadLetterCause.PendingMaxAge, "Waited too long"),
                (old.Jti, old.Status, old.DeadLetterCause!.Value, old.LastError));
            Assert.Equal(SsfOutboxDeadLetterCause.PendingMaxAge, (await outbox.FindAsync("stream-1", "old"))!.DeadLetterCause);
            Assert.Empty(await GiveUpAsync(outbox, T0.AddDays(-3), T0, "Waited too long"));
            Assert.Equal(2, (await outbox.FindByStatusAsync(SsfOutboxStatus.Dead, 10)).Count(entry => entry.DeadLetterCause is not null));

            // queued anew: no cause any more
            Assert.True(await outbox.UpdateAsync(old with { Status = SsfOutboxStatus.Pending, LastError = null, SettledAt = null, DeadLetterCause = null }));
            Assert.Null((await outbox.FindAsync("stream-1", "old"))!.DeadLetterCause);
        }
        Assert.Equal("ATTEMPTS_EXHAUSTED", SsfOutboxDeadLetterCause.AttemptsExhausted.Value());
        Assert.Equal("RECEIVER_ERROR", SsfOutboxDeadLetterCause.ReceiverError.Value());
        Assert.Null(SsfOutboxDeadLetterCauses.From("SOMETHING_NEWER"));
        Assert.Null(SsfOutboxDeadLetterCauses.From(null));
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TablesOfAnEarlierVersionAreBroughtToTheSchemaOfTheRelease(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore outbox = new(database.Db, Issuer);
        await outbox.AddAsync(Entry("stream-1", "kept"));
        // as it was before version 3
        // MySQL, MariaDB and SQL Server name the table of an index that is dropped
        bool named = database.IsMySqlOrMariaDb || database.Kind == TestDatabase.SqlServer;
        await database.ExecuteAsync(named ? "DROP INDEX EASYSSF_OUTBOX_SETTLED ON EASYSSF_OUTBOX" : "DROP INDEX EASYSSF_OUTBOX_SETTLED");
        await database.ExecuteAsync(named ? "DROP INDEX EASYSSF_OUTBOX_ISSUER ON EASYSSF_OUTBOX" : "DROP INDEX EASYSSF_OUTBOX_ISSUER");
        await database.UpdateAsync("DELETE FROM EASYSSF_SCHEMA_VERSION WHERE COMPONENT = ? AND VERSION >= ?", "transmitter", 3);
        Assert.NotNull(await DbSsfTransmitterSchema.MismatchAsync(database.Db));

        Assert.Equal([3, 4], (await DbSsfTransmitterSchema.MigrateAsync(database.Db)).Select(migration => migration.Version));
        Assert.Null(await DbSsfTransmitterSchema.MismatchAsync(database.Db));
        Assert.Equal("kept", Assert.Single(await outbox.ListAsync()).Jti);
        await Assert.ThrowsAnyAsync<Exception>(
            () => database.ExecuteAsync("CREATE INDEX EASYSSF_OUTBOX_SETTLED ON EASYSSF_OUTBOX (KIND, STATUS, SETTLED_AT)").AsTask());
        await Assert.ThrowsAnyAsync<Exception>(
            () => database.ExecuteAsync("CREATE INDEX EASYSSF_OUTBOX_ISSUER ON EASYSSF_OUTBOX (KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)").AsTask());
    }

    [Fact]
    public void ScriptsAreTheOnesOfTheJavaLibraryAndLeadToTheSchema()
    {
        string schema = DbSsfTransmitterSchema.SchemaSql;
        Assert.Contains("CREATE TABLE EASYSSF_OUTBOX", schema);
        Assert.Contains("GENERATION", schema);
        IReadOnlyList<DbSsfVersionedMigration> migrations = DbSsfTransmitterSchema.Migrations("TX_", null);
        Assert.Equal(4, migrations.Count);
        Assert.Contains(migrations[3].Statements,
            statement => statement.Contains("CREATE INDEX TX_OUTBOX_ISSUER ON TX_OUTBOX (KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)", StringComparison.Ordinal));
        Assert.Contains("CREATE INDEX EASYSSF_OUTBOX_ISSUER ON EASYSSF_OUTBOX (KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)", schema);
        Assert.Contains(migrations[2].Statements, statement => statement.Contains("CREATE INDEX TX_OUTBOX_SETTLED ON TX_OUTBOX", StringComparison.Ordinal));
        Assert.Contains("CREATE INDEX EASYSSF_OUTBOX_SETTLED ON EASYSSF_OUTBOX (KIND, STATUS, SETTLED_AT)", schema);
        Assert.All(migrations.SelectMany(migration => migration.Statements), statement => Assert.DoesNotContain("EASYSSF_", statement));
        Assert.Contains(migrations[1].Statements, statement => statement.Contains("TX_STREAM ADD GENERATION", StringComparison.Ordinal));
        Assert.NotNull(DbSsfTransmitterSchema.Resource("schema-oracle.sql"));
        Assert.Throws<ArgumentException>(() => DbSsfTransmitterSchema.Migrations("DROP TABLE x; --", null));
    }

    // ---- the outbox

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SetOfAStreamIsQueuedOnceAndIsNoneOfAnotherTransmitter(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore outbox = new(database.Db, Issuer);
        DbSsfOutboxStore other = new(database.Db, "https://tx.example/tenants/other");
        Assert.True(await outbox.AddAsync(Entry("stream-1", "jti-1")));
        Assert.False(await outbox.AddAsync(Entry("stream-1", "jti-1")));
        Assert.True(await outbox.ContainsAsync("stream-1", "jti-1"));
        // a jti is unique for its stream, and a stream for its transmitter
        Assert.True(await outbox.AddAsync(Entry("stream-2", "jti-1")));
        Assert.False(await other.ContainsAsync("stream-1", "jti-1"));
        Assert.True(await other.AddAsync(Entry("stream-1", "jti-1")));
        // and identifiers are compared exactly, whatever the collation
        Assert.False(await outbox.ContainsAsync("stream-1", "JTI-1"));
        Assert.True(await outbox.AddAsync(Entry("stream-1", "JTI-1")));
        Assert.Equal(3, (await outbox.ListAsync()).Count);
        Assert.Single(await other.ListAsync());
        Assert.Empty(await other.WaitingAsync("stream-2", int.MaxValue));
        await other.DiscardAsync("stream-1", true);
        Assert.Equal(3, (await outbox.ListAsync()).Count);
    }

    /// <summary>
    /// A look that claims the entries it found one by one claims an entry only while it is of the
    /// kind it delivers: one that went to the poll with its stream between being found and being
    /// claimed is not held by a look that pushes, which nothing would move while it is held.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntryThatChangedItsKindSinceItWasFoundIsNotClaimed(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore other = new(database.Db, Issuer, timeProvider: new Clock());
        SsfTransmitterDbStatements statements = await SsfTransmitterDbStatements.OfAsync(database.Db, DbSsfTransmitterSchema.DefaultTablePrefix);
        Assert.Contains(" AND KIND = ?", statements.OutboxClaim);
        BeforeStatement db = new(database.Db, statements.OutboxClaim, () => other.RetargetAsync("stream-1", false).AsTask());
        DbSsfOutboxStore outbox = new(db, Issuer, timeProvider: new Clock());
        await outbox.AddAsync(Entry("stream-1", "moved"));

        // every entry there is: a database that claims in one statement does not come by here
        IReadOnlyList<SsfOutboxEntry> claimed = await outbox.DueAsync(T0, int.MaxValue);
        Assert.True(db.Ran);
        Assert.Empty(claimed);
        Assert.False((await outbox.FindAsync("stream-1", "moved"))!.Pushed);
        // nobody holds it: it is handed out to a poll, and goes with its stream again
        Assert.Equal(["moved"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
        await outbox.RetargetAsync("stream-1", true);
        Assert.Equal(["moved"], (await other.DueAsync(T0, int.MaxValue)).Select(entry => entry.Jti));
    }

    /// <summary>
    /// An entry a look holds is left to that look when its stream is paused, becomes a polled one
    /// or is polled: a push is under way for it, and what the look says of it afterwards has to
    /// count. A pause that held it would have a push that went well recorded nowhere, and the SET
    /// pushed again once the stream is enabled; a poll that handed it out would deliver it twice.
    /// The store in memory holds to that as the one on a database does.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntryALookHoldsIsLeftToThatLookWhenItsStreamIsPausedOrPolled(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: new Clock()) })
        {
            await outbox.DiscardAsync("stream-1", true);
            await outbox.AddAsync(Entry("stream-1", "pushing"));
            SsfOutboxEntry held = Assert.Single(await outbox.DueAsync(T0, 10));
            Assert.NotNull(held.ClaimToken);
            await outbox.AddAsync(Entry("stream-1", "waiting", at: T0.AddSeconds(1)));
            // nothing more of a stream of which a SET is with a look
            Assert.Empty(await outbox.DueAsync(T0.AddMinutes(1), 10));

            // paused: what waits is held, what is being pushed is not
            await outbox.HoldAsync("stream-1");
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("stream-1", "pushing"))!.Status);
            Assert.Equal(SsfOutboxStatus.Held, (await outbox.FindAsync("stream-1", "waiting"))!.Status);
            // polled: what is being pushed is not handed out, and does not go to the poll
            await outbox.ReleaseAsync("stream-1");
            await outbox.RetargetAsync("stream-1", false);
            Assert.Equal(["waiting"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
            Assert.True((await outbox.FindAsync("stream-1", "pushing"))!.Pushed);
            // nor given up for its age while it is with a look
            Assert.DoesNotContain(await GiveUpAsync(outbox, T0.AddDays(1), T0.AddDays(1), "too old"), entry => entry.Jti == "pushing");

            // the push went well, and the look says so
            Assert.True(await outbox.UpdateAsync(held with { Status = SsfOutboxStatus.Delivered, Attempts = 1, SettledAt = T0 }));
            SsfOutboxEntry delivered = (await outbox.FindAsync("stream-1", "pushing"))!;
            Assert.Equal((SsfOutboxStatus.Delivered, 1), (delivered.Status, delivered.Attempts));
            Assert.Null(delivered.ClaimToken);
            // and says it once: what a look that is not its holder any more says changes nothing
            Assert.False(await outbox.UpdateAsync(held with { Status = SsfOutboxStatus.Pending, Attempts = 7 }));
            Assert.Equal(1, (await outbox.FindAsync("stream-1", "pushing"))!.Attempts);
        }
    }

    /// <summary>
    /// A stream is paused while a SET is pushed to it, and the receiver takes the push. The SET
    /// is delivered, and not pushed again when the stream is enabled.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SetThatWasPushedWhileItsStreamWasPausedIsNotPushedAgainWhenTheStreamIsEnabled(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        foreach (bool inMemory in new[] { true, false })
        {
            PausingPusher pusher = new();
            string issuer = "https://tx.example/paused-" + kind + "-" + inMemory;
            Clock clock = new();
            await using SsfTransmitter transmitter = new(new SsfTransmitterSettings(issuer) { EventsSupported = ["CaepSessionRevoked"], TimeProvider = clock }, signer,
                new SsfTransmitterParts
                {
                    Pusher = pusher,
                    OutboxStore = inMemory ? new InMemorySsfOutboxStore() : new DbSsfOutboxStore(database.Db, issuer, timeProvider: clock),
                    StreamStore = inMemory ? new InMemorySsfStreamStore() : new DbSsfStreamStore(database.Db, issuer),
                });
            string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(
                "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"))).StreamId!;
            await transmitter.DeliverDueAsync();
            await transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!, SsfSubject.ForIssSub("https://idp.example", "alice"));
            pusher.Sets.Clear();
            pusher.WhilePushing = () => transmitter.StreamAdministration.UpdateStatusAsync(streamId, SsfStreamState.Paused);

            await transmitter.DeliverDueAsync();
            SsfOutboxEntry entry = Assert.Single(await transmitter.Outbox.ListAsync(), queued => queued.EventType == SsfEventTypes.CaepSessionRevoked);
            string set = entry.Set;
            Assert.Equal(1, pusher.Sets.Count(pushed => pushed == set));
            Assert.Equal(SsfOutboxStatus.Delivered, entry.Status);

            await transmitter.StreamAdministration.UpdateStatusAsync(streamId, SsfStreamState.Enabled);
            // past the time a look may hold an entry
            clock.Now = clock.Now.AddMinutes(6);
            await transmitter.DeliverDueAsync();
            Assert.Equal(1, pusher.Sets.Count(pushed => pushed == set));
        }
    }

    private sealed class PausingPusher : ISsfSetPusher
    {
        public List<string> Sets { get; } = [];

        public Func<Task>? WhilePushing { get; set; }

        public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Sets.Add(set);
            if (WhilePushing is { } then)
            {
                WhilePushing = null;
                await then();
            }
            return new SsfPushResult(SsfPushOutcome.Delivered, null, null);
        }
    }

    /// <summary>
    /// A look that claims the entries it found one by one claims an entry only while it is due
    /// still: another node may have taken it in between, recorded a push that failed and put it
    /// off, and a look that held it now would push before the receiver is to be asked again.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntryThatWasPutOffSinceItWasFoundIsNotClaimedBeforeItIsDue(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore other = new(database.Db, Issuer, timeProvider: new Clock());
        SsfTransmitterDbStatements statements = await SsfTransmitterDbStatements.OfAsync(database.Db, DbSsfTransmitterSchema.DefaultTablePrefix);
        BeforeStatement db = new(database.Db, statements.OutboxClaim, async () =>
        {
            // the other node: takes it, fails, and puts it off for an hour
            SsfOutboxEntry taken = Assert.Single(await other.DueAsync(T0, int.MaxValue));
            Assert.True(await other.UpdateAsync(taken with { Attempts = 1, NextAttemptAt = T0.AddHours(1), LastError = "503" }));
        });
        DbSsfOutboxStore outbox = new(db, Issuer, timeProvider: new Clock());
        await outbox.AddAsync(Entry("stream-1", "put-off"));

        IReadOnlyList<SsfOutboxEntry> claimed = await outbox.DueAsync(T0, int.MaxValue);
        Assert.True(db.Ran);
        Assert.Empty(claimed);
        Assert.Empty(await outbox.DueAsync(T0.AddMinutes(59), int.MaxValue));
        SsfOutboxEntry due = Assert.Single(await outbox.DueAsync(T0.AddHours(1), int.MaxValue));
        Assert.Equal(("put-off", 1), (due.Jti, due.Attempts));
    }

    /// <summary>
    /// Two looks can take different entries of one owner when an entry that was put off becomes
    /// due between their reads: each saw another oldest entry, and neither saw the claim of the
    /// other. A look looks again once its own claim is stored and gives back what it took of an
    /// owner another look holds an entry of: an owner is with one look at a time, or its entries
    /// would go out next to each other and out of their order.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TwoLooksDoNotHoldEntriesOfOneOwnerWhenAnEarlierEntryBecomesDueBetweenTheirReads(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfOutboxStore second = new(database.Db, Issuer, timeProvider: clock);
        SsfTransmitterDbStatements statements = await SsfTransmitterDbStatements.OfAsync(database.Db, DbSsfTransmitterSchema.DefaultTablePrefix);
        DateTimeOffset at = T0;
        BeforeStatement db = new(database.Db, statements.OutboxClaim, async () =>
        {
            // the first look has found "newer". The retry of "older" is due now, and the other look takes it
            at = at.AddMilliseconds(2);
            SsfOutboxEntry taken = Assert.Single(await second.ClaimDueAsync("mail", at, int.MaxValue));
            Assert.Equal("older", taken.CorrelationId);
        });
        DbSsfOutboxStore first = new(db, Issuer, timeProvider: clock);
        Assert.True(await first.AddAsync(SsfOutboxEntry.Of("mail", "shop", "older", "send", "a", T0.AddMinutes(-1)) with { Attempts = 1, NextAttemptAt = T0.AddMilliseconds(1) }));
        Assert.True(await first.AddAsync(SsfOutboxEntry.Of("mail", "shop", "newer", "send", "b", T0)));

        IReadOnlyList<SsfOutboxEntry> claimed = await first.ClaimDueAsync("mail", T0, int.MaxValue);
        Assert.True(db.Ran);
        Assert.Empty(claimed);
        // what it gave back is nobody's: once the other look is done with the owner, it is handed out
        Assert.Empty(await first.ClaimDueAsync("mail", at, int.MaxValue));
        SsfOutboxEntry older = (await second.FindAsync("shop", "older"))!;
        Assert.True(await db.UpdateAsync(statements.OutboxUpdate(true),
            ["mail", "DELIVERED", 2, at.ToUnixTimeMilliseconds(), null, null, null, at.ToUnixTimeMilliseconds(), DbSsfKeys.Of(Issuer, "shop", "older")]) > 0);
        Assert.Equal("older", older.CorrelationId);
        Assert.Equal(["newer"], (await first.ClaimDueAsync("mail", at, int.MaxValue)).Select(entry => entry.CorrelationId));
    }

    /// <summary>
    /// A database that has something run right before a statement, once.
    /// </summary>
    private sealed class BeforeStatement(ISsfDbOperations db, string statement, Func<Task> before) : ISsfDbOperations
    {
        public bool Ran { get; private set; }

        public async ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            if (!Ran && sql == statement)
            {
                Ran = true;
                await before();
            }
            return await db.UpdateAsync(sql, args, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default) => db.QueryAsync(sql, maxRows, mapper, args, cancellationToken);

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default) => db.QueryAsync(sql, mapper, args, cancellationToken);

        public ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default) => db.ExecuteAsync(sql, cancellationToken);

        public ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default) => db.TableExistsAsync(table, cancellationToken);

        public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default) => db.DatabaseProductNameAsync(cancellationToken);
    }

    /// <summary>
    /// Ends the statements that begin with a text the way a database ends one to break a
    /// deadlock, a number of times.
    /// </summary>
    private sealed class DeadlockingDb(ISsfDbOperations db, string statement, string? sqlState, string message) : ISsfDbOperations
    {
        public int Deadlocks { get; set; }

        public int Ended { get; private set; }

        public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            if (sql.StartsWith(statement, StringComparison.Ordinal) && Deadlocks > 0)
            {
                Deadlocks--;
                Ended++;
                throw new SsfDbException("Could not run " + sql + ": " + message, sqlState, null);
            }
            return db.UpdateAsync(sql, args, cancellationToken);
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

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StatementTheDatabaseEndedToBreakADeadlockIsRunAgainButNotForEverAndNotInATransactionOfTheCaller(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        // as MySQL, MariaDB, PostgreSQL and SQL Server say it, as Oracle does, and as operations without a state do
        foreach ((string? state, string message) in new[] { ("40001", "try restarting transaction"), ("61000", "ORA-00060"), ((string?)null, "Deadlock found") })
        {
            DeadlockingDb db = new(database.Db, "UPDATE", state, message);
            DbSsfOutboxStore outbox = new(db, Issuer, timeProvider: new Clock());
            await outbox.DiscardAsync("stream-1", true);
            Assert.True(await outbox.AddAsync(Entry("stream-1", "jti-1", at: T0.AddDays(-5))));

            // given up although the database ended the statement, four times
            db.Deadlocks = 4;
            Assert.Single(await GiveUpAsync(outbox, T0.AddDays(-3), T0, "Waited too long"));
            Assert.Equal((0, 4), (db.Deadlocks, db.Ended));
            Assert.Equal(SsfOutboxStatus.Dead, (await outbox.FindAsync("stream-1", "jti-1"))!.Status);

            // not for ever: the fifth time is the caller's to know of
            db.Deadlocks = 5;
            SsfOutboxEntry entry = (await outbox.FindAsync("stream-1", "jti-1"))!;
            SsfDbException ex = await Assert.ThrowsAsync<SsfDbException>(() => outbox.UpdateAsync(entry with { Attempts = 7 }).AsTask());
            Assert.Equal(state, ex.SqlState);
            Assert.Equal((0, 9), (db.Deadlocks, db.Ended));
            Assert.Equal(0, (await outbox.FindAsync("stream-1", "jti-1"))!.Attempts);

            // a deadlock ends a transaction of the caller, who runs it again; the store does not go on in it
            db.Deadlocks = 1;
            using (TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled))
            {
                await Assert.ThrowsAsync<SsfDbException>(() => outbox.UpdateAsync(entry with { Attempts = 7 }).AsTask());
            }
            Assert.Equal((0, 10), (db.Deadlocks, db.Ended));
        }
        // any other error is no deadlock, and a key that is there is none either
        DeadlockingDb failing = new(database.Db, "UPDATE", "42000", "syntax error") { Deadlocks = 1 };
        await Assert.ThrowsAsync<SsfDbException>(() => new DbSsfOutboxStore(failing, Issuer).HoldAsync("stream-1").AsTask());
        Assert.Equal(1, failing.Ended);
        DeadlockingDb named = new(database.Db, "UPDATE", "23505", "deadlock") { Deadlocks = 1 };
        await Assert.ThrowsAsync<SsfDbException>(() => new DbSsfOutboxStore(named, Issuer).HoldAsync("stream-1").AsTask());
        Assert.Equal(1, named.Ended);
    }

    /// <summary>
    /// What links the push of a SET to its publication waits with the SET, in memory and in the
    /// database, where it is kept as the Java library keeps it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TraceOfASetIsKeptWithItUntilItIsPushed(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        SsfTraceContext trace = new("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", "vendor=value");
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer) })
        {
            Assert.True(await outbox.AddAsync(Entry("stream-1", "untraced")));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "traced") with { Trace = trace }));
            Assert.True(await outbox.AddAsync(Entry("stream-1", "without-state") with { Trace = trace with { TraceState = null } }));
            Assert.Equal([null, trace, trace with { TraceState = null }], (await outbox.WaitingAsync("stream-1", int.MaxValue)).Select(entry => entry.Trace));
            // still there after an attempt that failed, for the next
            SsfOutboxEntry tried = (await outbox.FindAsync("stream-1", "traced"))!;
            await outbox.UpdateAsync(tried with { Attempts = 1, LastError = "The receiver answered with status 503" });
            Assert.Equal((1, trace), ((await outbox.FindAsync("stream-1", "traced"))!.Attempts, (await outbox.FindAsync("stream-1", "traced"))!.Trace));
            Assert.True(trace.TryParse(out System.Diagnostics.ActivityContext context));
            Assert.Equal(("0af7651916cd43dd8448eb211c80319c", "b7ad6b7169203331", true), (context.TraceId.ToString(), context.SpanId.ToString(), context.IsRemote));
        }
        // a tracer of the Java library may have kept other headers, and what is no trace context is none
        await database.ExecuteAsync("UPDATE EASYSSF_OUTBOX SET METADATA = '{\"generation\":0,\"trace\":{\"b3\":\"1-2-3\"}}' WHERE CORRELATION_ID = 'untraced'");
        await database.ExecuteAsync("UPDATE EASYSSF_OUTBOX SET METADATA = '{\"generation\":0,\"trace\":{\"traceparent\":\"nonsense\"}}'"
            + " WHERE CORRELATION_ID = 'without-state'");
        DbSsfOutboxStore stored = new(database.Db, Issuer);
        Assert.Null((await stored.FindAsync("stream-1", "untraced"))!.Trace);
        Assert.False((await stored.FindAsync("stream-1", "without-state"))!.Trace!.TryParse(out _));
    }

    /// <summary>
    /// A SET that is being pushed when its stream becomes a polled one is left to the node that
    /// pushes it: it does not go to the poll with what else waits, and a poll does not hand it
    /// out, or a receiver that takes the push would get the SET a second time. What the node says
    /// of it afterwards counts. One whose node is gone, its claim run out, goes with the others.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SetThatIsBeingPushedIsLeftToItsNodeWhenItsStreamBecomesPolled(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfOutboxStore outbox = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        await outbox.AddAsync(Entry("stream-1", "pushing"));
        SsfOutboxEntry held = Assert.Single(await outbox.DueAsync(T0, 10));
        await outbox.AddAsync(Entry("stream-1", "waiting", at: T0.AddSeconds(1)));

        // the stream is polled now
        await outbox.RetargetAsync("stream-1", false);
        Assert.True((await outbox.FindAsync("stream-1", "pushing"))!.Pushed);
        Assert.False((await outbox.FindAsync("stream-1", "waiting"))!.Pushed);
        Assert.Equal(["waiting"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
        // the push went well, and the node says so
        Assert.True(await outbox.UpdateAsync(held with { Status = SsfOutboxStatus.Delivered, Attempts = 1, SettledAt = T0 }));
        Assert.Equal(SsfOutboxStatus.Delivered, (await outbox.FindAsync("stream-1", "pushing"))!.Status);
        Assert.Equal(["waiting"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));

        // a push that fails leaves the SET to be pushed; the look that finds it lets go of it,
        // and it goes to the poll then
        await outbox.RetargetAsync("stream-1", true);
        await outbox.AddAsync(Entry("stream-1", "failing", at: T0.AddSeconds(2)));
        SsfOutboxEntry failing = (await outbox.DueAsync(T0.AddSeconds(3), 10)).Single();
        Assert.Equal("waiting", failing.Jti);
        await outbox.RetargetAsync("stream-1", false);
        Assert.True(await outbox.UpdateAsync(failing with { Attempts = 1, LastError = "503" }));
        Assert.True((await outbox.FindAsync("stream-1", "waiting"))!.Pushed);
        await outbox.RetargetAsync("stream-1", false);
        Assert.Equal(["waiting", "failing"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));

        // a node that died: its claim runs out, and its SET goes with the others
        await outbox.RetargetAsync("stream-1", true);
        Assert.Single(await outbox.DueAsync(T0.AddSeconds(3), 10));
        await outbox.RetargetAsync("stream-1", false);
        Assert.Equal(["failing"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
        clock.Now = T0.AddSeconds(61);
        Assert.Equal(["waiting", "failing"], (await outbox.PendingAsync("stream-1", 10)).Select(entry => entry.Jti));
        await outbox.RetargetAsync("stream-1", false);
        Assert.False((await outbox.FindAsync("stream-1", "waiting"))!.Pushed);
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SetThatIsDueIsHandedToOneNodeAtATime(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfOutboxStore node1 = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        DbSsfOutboxStore node2 = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        await node1.AddAsync(Entry("stream-1", "due"));
        // of another stream: nothing of a stream is handed out while one of its SETs is with a node
        await node1.AddAsync(Entry("stream-2", "later", at: T0.AddMinutes(10)));
        await node1.AddAsync(Entry("stream-1", "polled", pushed: false));
        await node1.AddAsync(Entry("stream-1", "held", status: SsfOutboxStatus.Held));

        // not what is due later, waits for a poll or is held
        SsfOutboxEntry claimed = Assert.Single(await node1.DueAsync(T0, 10));
        Assert.Equal("due", claimed.Jti);
        Assert.True(claimed.Pushed);
        // the other node, and the same one, find it taken
        Assert.Empty(await node2.DueAsync(T0, 10));
        Assert.Empty(await node1.DueAsync(T0, 10));
        // a node that died leaves it to the others once its lease is over
        clock.Now = T0.AddSeconds(61);
        SsfOutboxEntry taken = Assert.Single(await node2.DueAsync(T0, 10));
        Assert.NotEqual(claimed.ClaimToken, taken.ClaimToken);
        // what became of it is written back, and it is nobody's any more
        Assert.True(await node2.UpdateAsync(taken with { Attempts = 1, NextAttemptAt = T0.AddMinutes(2), LastError = "The receiver answered with status 503" }));
        Assert.Empty(await node1.DueAsync(T0.AddMinutes(1), 10));
        SsfOutboxEntry again = Assert.Single(await node1.DueAsync(T0.AddMinutes(2), 10));
        Assert.Equal(1, again.Attempts);
        Assert.Equal("The receiver answered with status 503", again.LastError);
        // what was claimed and not written back is the claimer's until its lease is over
        Assert.Equal(["later"], (await node2.DueAsync(T0.AddMinutes(20), 10)).Select(entry => entry.Jti));
    }

    /// <summary>
    /// The SETs of a stream go out in the order they were queued, also from several nodes: a
    /// node is handed the oldest SET of a stream that is due, and none of a stream of which a SET
    /// is with a node, so that a stream is with one node at a time.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task OldestSetOfEachStreamIsHandedOutAndNoneOfAStreamThatIsWithANode(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfOutboxStore node1 = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        DbSsfOutboxStore node2 = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        await node1.AddAsync(Entry("stream-1", "a", at: T0));
        await node1.AddAsync(Entry("stream-1", "b", at: T0.AddMilliseconds(1)));
        await node1.AddAsync(Entry("stream-1", "c", at: T0.AddMilliseconds(2)));
        await node1.AddAsync(Entry("stream-2", "x", at: T0.AddMilliseconds(3)));
        await node1.AddAsync(Entry("stream-3", "later", at: T0.AddMinutes(30)));
        DateTimeOffset now = T0.AddSeconds(1);

        // of every stream its oldest SET, the oldest of them first
        IReadOnlyList<SsfOutboxEntry> first = await node1.DueAsync(now, 10);
        Assert.Equal(["a", "x"], first.Select(entry => entry.Jti));
        // nothing of a stream of which a SET is with a node, for another node and for the same
        Assert.Empty(await node2.DueAsync(now, 10));
        Assert.Empty(await node1.DueAsync(now, 10));

        // the next SET of a stream once the one before it is settled
        Assert.True(await node1.UpdateAsync(first[0] with { Status = SsfOutboxStatus.Delivered, Attempts = 1, SettledAt = now }));
        SsfOutboxEntry second = Assert.Single(await node2.DueAsync(now, 10));
        Assert.Equal("b", second.Jti);
        // a SET that failed waits for its next attempt and does not hold up what was queued after it
        Assert.True(await node2.UpdateAsync(second with { Attempts = 1, NextAttemptAt = now.AddMinutes(10), LastError = "The receiver answered with status 503" }));
        // but not in a look that has tried the stream in vain
        Assert.Empty(await node1.DueAsync(now, 10, ["stream-1"]));
        Assert.Equal("c", Assert.Single(await node1.DueAsync(now, 10)).Jti);

        // a node that died leaves its SET, and with it the stream, to the others once its lease is over
        Assert.Empty(await node2.DueAsync(now, 10));
        clock.Now = T0.AddSeconds(62);
        Assert.Equal(["c", "x"], (await node2.DueAsync(now, 10)).Select(entry => entry.Jti));
        // as many as are asked for, the oldest first
        clock.Now = T0.AddSeconds(124);
        Assert.Equal(["c"], (await node1.DueAsync(now, 1)).Select(entry => entry.Jti));
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task NodeWhoseClaimIsOverDoesNotUndoWhatTheNextNodeMadeOfTheSet(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfOutboxStore slow = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        DbSsfOutboxStore next = new(database.Db, Issuer, timeProvider: clock) { ClaimLease = TimeSpan.FromMinutes(1) };
        await slow.AddAsync(Entry("stream-1", "taken-over", at: T0.AddMilliseconds(-1)));
        await slow.AddAsync(Entry("stream-2", "delivered"));

        // a node whose push takes longer than its claim holds, and the node that takes its SETs then
        IReadOnlyList<SsfOutboxEntry> late = await slow.DueAsync(T0, 10);
        Assert.Equal(["taken-over", "delivered"], late.Select(entry => entry.Jti));
        clock.Now = T0.AddSeconds(61);
        IReadOnlyList<SsfOutboxEntry> taken = await next.DueAsync(T0, 10);
        Assert.Equal(["taken-over", "delivered"], taken.Select(entry => entry.Jti));
        Assert.True(await next.UpdateAsync(taken[1] with { Status = SsfOutboxStatus.Delivered, Attempts = 1, SettledAt = clock.Now }));

        // what the first node says of them now is of a claim that is over: the SET the next node
        // holds stays that node's, and the one it delivered stays delivered and is not pushed again
        Assert.False(await slow.UpdateAsync(late[0] with { Attempts = 1, NextAttemptAt = T0, LastError = "The receiver did not answer in time" }));
        Assert.False(await slow.UpdateAsync(late[1] with { Attempts = 1, NextAttemptAt = T0, LastError = "The receiver did not answer in time" }));
        Assert.Empty(await slow.DueAsync(clock.Now, 10));
        SsfOutboxEntry held = (await next.FindAsync("stream-1", "taken-over"))!;
        Assert.Equal(0, held.Attempts);
        Assert.Null(held.LastError);
        SsfOutboxEntry delivered = (await next.FindAsync("stream-2", "delivered"))!;
        Assert.Equal(SsfOutboxStatus.Delivered, delivered.Status);
        Assert.Null(delivered.LastError);

        // the node that holds the SET says what became of it
        Assert.True(await next.UpdateAsync(taken[0] with { Attempts = 1, NextAttemptAt = T0.AddMinutes(5), LastError = "The receiver answered with status 503" }));
        Assert.Equal("The receiver answered with status 503", (await next.FindAsync("stream-1", "taken-over"))!.LastError);
        // and whoever operates the transmitter, who holds no claim, is not kept from an entry by one
        SsfOutboxEntry again = Assert.Single(await slow.DueAsync(T0.AddMinutes(5), 10));
        Assert.True(await next.UpdateAsync(again with { ClaimToken = null, Status = SsfOutboxStatus.Dead, SettledAt = clock.Now }));
        Assert.Equal(SsfOutboxStatus.Dead, (await next.FindAsync("stream-1", "taken-over"))!.Status);
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task WhatWaitsForAStreamIsHeldReleasedRetargetedAndDroppedButForTheEventsAboutTheStream(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore outbox = new(database.Db, Issuer);
        await outbox.AddAsync(Entry("stream-1", "a", at: T0, generation: 3));
        await outbox.AddAsync(Entry("stream-1", "b", at: T0.AddMilliseconds(1)));
        await outbox.AddAsync(Entry("stream-1", "updated", eventType: SsfEventTypes.SsfStreamUpdated, at: T0.AddMilliseconds(2)));
        await outbox.AddAsync(Entry("stream-2", "other", at: T0));
        // in the order they were queued, with what was kept with them
        IReadOnlyList<SsfOutboxEntry> waiting = await outbox.WaitingAsync("stream-1", int.MaxValue);
        Assert.Equal(["a", "b", "updated"], waiting.Select(entry => entry.Jti));
        Assert.Equal(3, waiting[0].Generation);
        Assert.True(waiting[2].AboutStream);
        Assert.False(waiting[0].AboutStream);
        Assert.Equal("header.claims.signature-of-a", waiting[0].Set);
        Assert.Equal(T0, waiting[0].CreatedAt);
        Assert.Equal(["a", "b"], (await outbox.WaitingAsync("stream-1", 2)).Select(entry => entry.Jti));
        // what a poll hands out: as many as it asks for, the oldest first
        Assert.Equal(["a", "b"], (await outbox.PendingAsync("stream-1", 2)).Select(entry => entry.Jti));
        Assert.Equal(["a", "b", "updated"], (await outbox.PendingAsync("stream-1", int.MaxValue)).Select(entry => entry.Jti));
        Assert.Empty(await outbox.PendingAsync("stream-1", 0));

        await outbox.HoldAsync("stream-1");
        // and nothing that is held
        Assert.Equal(["updated"], (await outbox.PendingAsync("stream-1", 2)).Select(entry => entry.Jti));
        Assert.Equal([SsfOutboxStatus.Held, SsfOutboxStatus.Held, SsfOutboxStatus.Pending], (await outbox.WaitingAsync("stream-1", int.MaxValue)).Select(e => e.Status));
        Assert.Equal(SsfOutboxStatus.Pending, Assert.Single(await outbox.WaitingAsync("stream-2", int.MaxValue)).Status);
        await outbox.ReleaseAsync("stream-1");
        Assert.All(await outbox.WaitingAsync("stream-1", int.MaxValue), entry => Assert.Equal(SsfOutboxStatus.Pending, entry.Status));

        await outbox.RetargetAsync("stream-1", false);
        Assert.All(await outbox.WaitingAsync("stream-1", int.MaxValue), entry => Assert.False(entry.Pushed));
        Assert.Equal(["other"], (await outbox.DueAsync(T0.AddMinutes(1), 10)).Select(entry => entry.Jti));

        // delivered and dead are kept as long as they are, a dropped stream keeps the event about it
        await outbox.UpdateAsync(waiting[0] with { Status = SsfOutboxStatus.Delivered, SettledAt = T0.AddMinutes(1) });
        await outbox.DiscardAsync("stream-1", false);
        Assert.Equal(["a", "updated", "other"], (await outbox.ListAsync()).Select(entry => entry.Jti).OrderBy(jti => jti == "other").ThenBy(jti => jti));
        await PurgeAsync(outbox, T0.AddMinutes(1), T0);
        Assert.Contains(await outbox.ListAsync(), entry => entry.Jti == "a");
        await PurgeAsync(outbox, T0.AddMinutes(2), T0);
        Assert.DoesNotContain(await outbox.ListAsync(), entry => entry.Jti == "a");
        await outbox.RemoveAsync("stream-2", "other");
        await outbox.DiscardAsync("stream-1", true);
        Assert.Empty(await outbox.ListAsync());
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task ErrorACollumnCannotKeepIsMadeToFit(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfOutboxStore outbox = new(database.Db, Issuer);
        await outbox.AddAsync(Entry("stream-1", "a"));
        SsfOutboxEntry entry = Assert.Single(await outbox.WaitingAsync("stream-1", int.MaxValue));
        // longer than the column, with what PostgreSQL keeps in no text column, and a pair at the cut
        string error = "nul \0 " + new string('x', 2041) + "\U0001F600 and more";
        await outbox.UpdateAsync(entry with { Status = SsfOutboxStatus.Dead, LastError = error, SettledAt = T0 });
        string kept = Assert.Single(await outbox.ListAsync()).LastError!;
        Assert.Equal(2047, kept.Length);
        Assert.StartsWith("nul � xxx", kept);
        Assert.True(SsfUnicode.IsWellFormed(kept));
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntriesAreCountedByDeliveryAndStatus(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer) })
        {
            Assert.Empty(await outbox.CountAsync());
            await outbox.AddAsync(Entry("stream-1", "a"));
            await outbox.AddAsync(Entry("stream-1", "b"));
            await outbox.AddAsync(Entry("stream-2", "c", pushed: false));
            await outbox.AddAsync(Entry("stream-2", "d", pushed: false, status: SsfOutboxStatus.Held));
            await outbox.UpdateAsync(Entry("stream-1", "b") with { Status = SsfOutboxStatus.Dead, SettledAt = T0 });
            IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long> counts = await outbox.CountAsync();
            Assert.Equal(4, counts.Count);
            Assert.Equal(1, counts[(true, SsfOutboxStatus.Pending)]);
            Assert.Equal(1, counts[(true, SsfOutboxStatus.Dead)]);
            Assert.Equal(1, counts[(false, SsfOutboxStatus.Pending)]);
            Assert.Equal(1, counts[(false, SsfOutboxStatus.Held)]);
        }
        // of this transmitter only
        Assert.Empty(await new DbSsfOutboxStore(database.Db, "https://tx.example/tenants/other").CountAsync());
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StreamsSomethingIsHeldForAreKnownAndWhatWaitedTooLongIsGivenUp(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer, timeProvider: clock) })
        {
            Assert.Empty(await outbox.HeldStreamsAsync());
            Assert.Empty(await GiveUpAsync(outbox, T0, T0, "too old"));
            await outbox.AddAsync(Entry("stream-1", "old", at: T0));
            await outbox.AddAsync(Entry("stream-1", "new", at: T0.AddHours(2)));
            await outbox.AddAsync(Entry("stream-2", "held", pushed: false, status: SsfOutboxStatus.Held, at: T0));
            await outbox.AddAsync(Entry("stream-3", "done", at: T0));
            await outbox.UpdateAsync(Entry("stream-3", "done", at: T0) with { Status = SsfOutboxStatus.Delivered, SettledAt = T0 });
            await outbox.AddAsync(Entry("stream-2", "held-too", pushed: true, status: SsfOutboxStatus.Held, at: T0.AddHours(2)));
            // held, pushed or polled, and each stream once: not what is pending
            Assert.Equal(["stream-2"], await outbox.HeldStreamsAsync());

            // what was queued before the hour, pushed or polled, and nothing that is settled
            Assert.Equal(2, (await GiveUpAsync(outbox, T0.AddHours(1), T0.AddHours(3), "too old")).Count);
            Assert.Empty(await GiveUpAsync(outbox, T0.AddHours(1), T0.AddHours(3), "too old"));
            SsfOutboxEntry givenUp = (await outbox.FindAsync("stream-1", "old"))!;
            Assert.Equal(SsfOutboxStatus.Dead, givenUp.Status);
            Assert.Equal("too old", givenUp.LastError);
            Assert.Equal(T0.AddHours(3), givenUp.SettledAt);
            Assert.Equal(SsfOutboxStatus.Dead, (await outbox.FindAsync("stream-2", "held"))!.Status);
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("stream-1", "new"))!.Status);
            Assert.Equal(SsfOutboxStatus.Delivered, (await outbox.FindAsync("stream-3", "done"))!.Status);
            Assert.Equal(SsfOutboxStatus.Held, (await outbox.FindAsync("stream-2", "held-too"))!.Status);
            Assert.Equal(["stream-2"], await outbox.HeldStreamsAsync());
        }
        // what a node holds right now is left to it: given up once its claim is over
        DbSsfOutboxStore store = new(database.Db, Issuer, timeProvider: clock);
        Assert.Equal("new", Assert.Single(await store.DueAsync(T0.AddHours(3), 10)).Jti);
        // the one that is held for the other stream is given up, the one that is claimed is not
        Assert.Single(await GiveUpAsync(store, T0.AddHours(5), T0.AddHours(5), "too old"));
        Assert.Equal(SsfOutboxStatus.Dead, (await store.FindAsync("stream-2", "held-too"))!.Status);
        Assert.Equal(SsfOutboxStatus.Pending, (await store.FindAsync("stream-1", "new"))!.Status);
        Assert.Empty(await GiveUpAsync(store, T0.AddHours(5), T0.AddHours(5), "too old"));
        clock.Now += store.ClaimLease + TimeSpan.FromSeconds(1);
        Assert.Single(await GiveUpAsync(store, T0.AddHours(5), T0.AddHours(5), "too old"));
        // of this transmitter only
        Assert.Empty(await new DbSsfOutboxStore(database.Db, "https://tx.example/tenants/other").HeldStreamsAsync());
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EntriesAreFoundByTheirKeyAndByTheirStatus(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfOutboxStore outbox in new ISsfOutboxStore[] { new InMemorySsfOutboxStore(), new DbSsfOutboxStore(database.Db, Issuer) })
        {
            Assert.Null(await outbox.FindAsync("stream-1", "a"));
            Assert.Empty(await outbox.FindByStatusAsync(SsfOutboxStatus.Dead, 10));
            await outbox.AddAsync(Entry("stream-1", "a", at: T0));
            await outbox.AddAsync(Entry("stream-1", "b", at: T0.AddSeconds(1)));
            await outbox.AddAsync(Entry("stream-2", "a", at: T0.AddSeconds(2)));
            foreach (string jti in new[] { "a", "b" })
            {
                await outbox.UpdateAsync(Entry("stream-1", jti) with { Status = SsfOutboxStatus.Dead, LastError = "given up", SettledAt = T0.AddSeconds(5) });
            }
            SsfOutboxEntry found = (await outbox.FindAsync("stream-1", "a"))!;
            Assert.Equal(SsfOutboxStatus.Dead, found.Status);
            Assert.Equal("given up", found.LastError);
            Assert.Equal(SsfOutboxStatus.Pending, (await outbox.FindAsync("stream-2", "a"))!.Status);
            // the key is the stream and the jti, compared exactly
            Assert.Null(await outbox.FindAsync("stream-1", "A"));
            Assert.Null(await outbox.FindAsync("stream-3", "a"));
            // the oldest first, and no more than asked for
            Assert.Equal(["a", "b"], (await outbox.FindByStatusAsync(SsfOutboxStatus.Dead, 10)).Select(entry => entry.Jti));
            Assert.Equal(["a"], (await outbox.FindByStatusAsync(SsfOutboxStatus.Dead, 1)).Select(entry => entry.Jti));
            Assert.Equal("stream-2", Assert.Single(await outbox.FindByStatusAsync(SsfOutboxStatus.Pending, 10)).StreamId);
        }
        Assert.Null(await new DbSsfOutboxStore(database.Db, "https://tx.example/tenants/other").FindAsync("stream-1", "a"));
        Assert.Empty(await new DbSsfOutboxStore(database.Db, "https://tx.example/tenants/other").FindByStatusAsync(SsfOutboxStatus.Dead, 10));
    }

    // ---- the streams

    /// <summary>
    /// A push endpoint with user information is refused when a stream names it. A stream that was
    /// kept with one before that was so must not keep the store from reading the others, and
    /// with it the transmitter from delivering any event: its endpoint counts as not named.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StreamKeptWithUserInformationInItsEndpointDoesNotKeepTheOthersFromBeingRead(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfStreamStore streams = new(database.Db, Issuer);
        SsfStreamRequest request = SsfStreamRequest.CreateBuilder()
            .Delivery(SsfStreamDelivery.Push(new Uri("https://receiver.example/ssf/push")).WithAuthorizationHeader("Bearer push-secret"))
            .EventsRequested("CaepSessionRevoked")
            .Description("from before")
            .Build();
        SsfEventStream stream = new("stream-1", "receiver", request, [SsfEventTypes.CaepSessionRevoked], SsfStreamState.Enabled, null, 0,
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), null);
        await streams.SaveAsync(stream);
        await streams.SaveAsync(stream with { StreamId = "stream-2", Receiver = "other" });
        // as a release before this one stored it
        await database.ExecuteAsync("UPDATE EASYSSF_STREAM SET REQUEST = REPLACE(REQUEST, 'https://receiver.example', 'https://user:pw0rd@receiver.example')"
            + " WHERE RECEIVER = 'receiver'");

        IReadOnlyList<SsfEventStream> all = await streams.ListAsync();
        Assert.Equal(["stream-1", "stream-2"], all.Select(one => one.StreamId).Order());
        SsfEventStream kept = (await streams.FindAsync("stream-1"))!;
        Assert.True(kept.Delivery.IsPush);
        Assert.Null(kept.Delivery.EndpointUrl);
        Assert.Equal("Bearer push-secret", kept.Delivery.AuthorizationHeader);
        Assert.Equal("from before", kept.Request.Description);
        Assert.Equal(new Uri("https://receiver.example/ssf/push"), (await streams.FindAsync("stream-2"))!.Delivery.EndpointUrl);
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StreamIsReadBackAsItWasStored(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfStreamStore streams = new(database.Db, Issuer);
        DbSsfStreamStore other = new(database.Db, "https://tx.example/tenants/other");
        SsfStreamRequest request = SsfStreamRequest.CreateBuilder()
            .Delivery(SsfStreamDelivery.Push(new Uri("https://receiver.example/ssf/push")).WithAuthorizationHeader("Bearer push-secret")
                .WithProperty("https://vendor.example/batch", SsfJson.Parse("10")))
            .EventsRequested("CaepSessionRevoked")
            .Description("Tëst \U0001F600")
            .Property("https://vendor.example/priority", SsfJson.Parse("\"high\""))
            .Build();
        SsfEventStream stream = new("stream-1", "receiver", request, [SsfEventTypes.CaepSessionRevoked], SsfStreamState.Paused, "maintenance", 2,
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), DateTimeOffset.FromUnixTimeSeconds(1_800_000_060), "client-1");
        await streams.SaveAsync(stream);
        await streams.SaveAsync(stream with { StreamId = "stream-2", Receiver = "Receiver", Request = SsfStreamRequest.Poll([], null), Reason = null, ClientId = null });

        SsfEventStream read = (await streams.FindAsync("stream-1"))!;
        Assert.Equal(stream, read with { EventsDelivered = stream.EventsDelivered });
        Assert.Equal(stream.EventsDelivered, read.EventsDelivered);
        // with the header of the push and the additional properties
        Assert.Equal("Bearer push-secret", read.Delivery.AuthorizationHeader);
        Assert.Equal(request, read.Request);
        Assert.Equal("high", read.Request.AdditionalProperties["https://vendor.example/priority"].GetString());
        Assert.Equal(10, read.Delivery.AdditionalProperties["https://vendor.example/batch"].GetInt32());

        Assert.Null(await streams.FindAsync("stream-3"));
        Assert.Null(await streams.FindAsync("STREAM-1"));
        Assert.Null(await other.FindAsync("stream-1"));
        Assert.Equal(["stream-1", "stream-2"], (await streams.ListAsync()).Select(one => one.StreamId));
        // a receiver name is compared exactly
        Assert.Equal(["stream-1"], (await streams.ListAsync("receiver")).Select(one => one.StreamId));
        Assert.Equal(["stream-2"], (await streams.ListAsync("Receiver")).Select(one => one.StreamId));
        Assert.Empty(await other.ListAsync());

        // stored again, it is changed, not doubled
        await streams.SaveAsync(read with { Status = SsfStreamState.Enabled, Reason = null, Generation = 3 });
        SsfEventStream changed = (await streams.FindAsync("stream-1"))!;
        Assert.Equal((SsfStreamState.Enabled, (string?)null, 3L), (changed.Status, changed.Reason, changed.Generation));
        Assert.Equal(2, (await streams.ListAsync()).Count);
        Assert.True(await streams.DeleteAsync("stream-1"));
        Assert.False(await streams.DeleteAsync("stream-1"));
        Assert.Null(await streams.FindAsync("stream-1"));
    }

    /// <summary>
    /// When the receiver of a stream was seen, what an inactivity timeout counts from: the store
    /// in memory and the one on a database keep it the same.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task ReceiverBeingSeenIsNotedAndNotUndoneByAChangeOfTheStream(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        DbSsfStreamStore other = new(database.Db, "https://tx.example/tenants/other");
        foreach (ISsfStreamStore streams in new ISsfStreamStore[] { new InMemorySsfStreamStore(), new DbSsfStreamStore(database.Db, Issuer) })
        {
            DateTimeOffset created = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
            SsfEventStream stream = new("stream-1", "receiver", SsfStreamRequest.Poll([], null), [], SsfStreamState.Enabled, null, 0, created, created);
            // nothing to note for a stream that is not there
            await streams.TouchAsync("stream-1", created.AddSeconds(5));
            Assert.Null(await streams.FindAsync("stream-1"));

            await streams.SaveAsync(stream);
            await streams.SaveAsync(stream with { StreamId = "stream-2" });
            // not seen since it was created
            Assert.Equal(created, (await streams.FindAsync("stream-1"))!.LastActivityAt);

            // kept to the second
            await streams.TouchAsync("stream-1", created.AddMilliseconds(90_500));
            // not the one of another transmitter
            await other.TouchAsync("stream-2", created.AddSeconds(90));
            Assert.Equal(created.AddSeconds(90), (await streams.FindAsync("stream-1"))!.LastActivityAt);
            Assert.Equal(created, (await streams.FindAsync("stream-2"))!.LastActivityAt);

            // by whoever read the stream before its receiver was seen: the change is kept, and so is the receiver being seen
            await streams.SaveAsync(stream with { Status = SsfStreamState.Paused, Reason = "maintenance", UpdatedAt = created.AddSeconds(95) });
            SsfEventStream read = (await streams.FindAsync("stream-1"))!;
            Assert.Equal((SsfStreamState.Paused, "maintenance", created.AddSeconds(95), created.AddSeconds(90)),
                (read.Status, read.Reason, read.UpdatedAt, read.LastActivityAt));
            Assert.Equal([created.AddSeconds(90), created], (await streams.ListAsync()).Select(one => one.LastActivityAt));

            // a stream that is new is stored with when its receiver was seen
            await streams.SaveAsync(stream with { StreamId = "stream-3", LastActivityAt = created.AddSeconds(30) });
            Assert.Equal(created.AddSeconds(30), (await streams.FindAsync("stream-3"))!.LastActivityAt);
            foreach (string streamId in new[] { "stream-1", "stream-2", "stream-3" })
            {
                await streams.DeleteAsync(streamId);
            }
        }
    }

    /// <summary>
    /// The registrations of subjects, asked from the subject: the store in memory and the one on
    /// a database answer the same.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task StreamsAreFoundByTheSubjectsTheyFollowOrLeaveOut(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfStreamSubjectStore subjects in new ISsfStreamSubjectStore[] { new InMemorySsfStreamSubjectStore(), new DbSsfStreamSubjectStore(database.Db, Issuer) })
        {
            SsfSubject bob = SsfSubject.ForIssSub("https://idp.example", "bob");
            SsfSubject aliceInAnotherOrder = SsfSubject.From(SsfJson.Parse("{\"sub\":\"alice\",\"iss\":\"https://idp.example\",\"format\":\"iss_sub\"}"));
            // nothing said, nothing found
            Assert.Empty(await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Followed));
            Assert.Empty(await subjects.FindStreamsAsync([], SsfSubjectRegistration.Followed));
            Assert.False(await subjects.UnregisterAsync("stream-1", Alice));

            await subjects.RegisterAsync("stream-1", Alice, SsfSubjectRegistration.Followed);
            await subjects.RegisterAsync("stream-1", Alice, SsfSubjectRegistration.Followed);
            await subjects.RegisterAsync("stream-2", aliceInAnotherOrder, SsfSubjectRegistration.Followed);
            await subjects.RegisterAsync("stream-3", bob, SsfSubjectRegistration.Followed);
            await subjects.RegisterAsync("stream-4", Alice, SsfSubjectRegistration.Excluded);
            // however the members of the identifier were ordered when it was sent
            Assert.Equal(["stream-1", "stream-2"], (await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Followed)).Order());
            Assert.Equal(["stream-4"], await subjects.FindStreamsAsync([aliceInAnotherOrder], SsfSubjectRegistration.Excluded));
            Assert.Equal(["stream-1", "stream-2", "stream-3"], (await subjects.FindStreamsAsync([Alice, bob, Alice], SsfSubjectRegistration.Followed)).Order());
            // subjects are compared exactly, and as a whole
            Assert.Empty(await subjects.FindStreamsAsync([SsfSubject.ForIssSub("https://idp.example", "ALICE")], SsfSubjectRegistration.Followed));
            Assert.Empty(await subjects.FindStreamsAsync(
                [SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"), SsfSubjectIdentifiers.Opaque("s-1"))],
                SsfSubjectRegistration.Followed));
            // more subjects than one query asks for
            SsfSubject[] many = [.. Enumerable.Range(0, 250).Select(i => SsfSubject.ForOpaque("s-" + i)), bob];
            Assert.Equal(["stream-3"], await subjects.FindStreamsAsync(many, SsfSubjectRegistration.Followed));

            // one registration with a stream: the other kind takes its place
            await subjects.RegisterAsync("stream-1", Alice, SsfSubjectRegistration.Excluded);
            Assert.Equal(["stream-2"], await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Followed));
            Assert.Equal(["stream-1", "stream-4"], (await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Excluded)).Order());
            Assert.True(await subjects.UnregisterAsync("stream-1", Alice));
            Assert.False(await subjects.UnregisterAsync("stream-1", Alice));
            Assert.Equal(["stream-4"], await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Excluded));

            // gone with the stream, and with that stream only
            await subjects.RegisterAsync("stream-2", bob, SsfSubjectRegistration.Followed);
            await subjects.ClearAsync("stream-2");
            Assert.Empty(await subjects.FindStreamsAsync([Alice], SsfSubjectRegistration.Followed));
            Assert.Equal(["stream-3"], await subjects.FindStreamsAsync([bob], SsfSubjectRegistration.Followed));
        }
        // a row for each registration that is left, under the names the Java library has for the kinds
        Assert.Equal(["EXCLUDED", "FOLLOWED"], (await database.QueryAsync("SELECT KIND FROM EASYSSF_STREAM_SUBJECT", reader => reader.GetString(0))).Order());
        // and another transmitter on the same tables does not see them
        Assert.Empty(await new DbSsfStreamSubjectStore(database.Db, "https://tx.example/tenants/other").FindStreamsAsync([Alice], SsfSubjectRegistration.Excluded));
    }

    // ---- the receivers

    /// <summary>
    /// The registrations of receivers: the store in memory and the one on a database answer the
    /// same.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task ReceiversAreFoundByTheirNameAndByTheirClient(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        foreach (ISsfReceiverRegistrationStore receivers in new ISsfReceiverRegistrationStore[]
        {
            new InMemorySsfReceiverRegistrationStore(), new DbSsfReceiverRegistrationStore(database.Db, Issuer),
        })
        {
            Assert.Null(await receivers.FindByNameAsync("receiver"));
            Assert.Null(await receivers.FindByClientIdAsync("client-1"));
            Assert.Empty(await receivers.ListAsync());
            Assert.False(await receivers.DeleteAsync("receiver"));

            await receivers.SaveAsync(new SsfReceiverRegistration("receiver") { ClientId = "client-1", Description = "Tëst \U0001F600", Events = ["CaepSessionRevoked"] });
            await receivers.SaveAsync(new SsfReceiverRegistration("Receiver") { Audience = ["https://other.example"], Profile = EasySsf.Core.SsfProfile.SseCaep });
            await receivers.SaveAsync(new SsfReceiverRegistration("another"));
            SsfReceiverRegistration found = (await receivers.FindByNameAsync("receiver"))!;
            // the version of the protocol a receiver speaks is kept with it
            Assert.Equal(EasySsf.Core.SsfProfile.Ssf10, found.Profile);
            Assert.Equal(EasySsf.Core.SsfProfile.SseCaep, (await receivers.FindByNameAsync("Receiver"))!.Profile);
            Assert.Equal("Tëst \U0001F600", found.Description);
            Assert.Equal([SsfEventTypes.CaepSessionRevoked], found.Events);
            Assert.Equal("receiver", (await receivers.FindByClientIdAsync("client-1"))!.Name);
            // names and clients are compared exactly
            Assert.Equal(["https://other.example"], (await receivers.FindByNameAsync("Receiver"))!.Audience);
            Assert.Null(await receivers.FindByNameAsync("RECEIVER"));
            Assert.Null(await receivers.FindByClientIdAsync("CLIENT-1"));
            Assert.Equal(["Receiver", "another", "receiver"], (await receivers.ListAsync()).Select(one => one.Name).Order(StringComparer.Ordinal));

            // a client is one receiver
            await Assert.ThrowsAsync<ArgumentException>(() => receivers.SaveAsync(new SsfReceiverRegistration("another") { ClientId = "client-1" }).AsTask());
            await Assert.ThrowsAsync<ArgumentException>(() => receivers.SaveAsync(new SsfReceiverRegistration("new") { ClientId = "client-1" }).AsTask());
            Assert.Null(await receivers.FindByNameAsync("new"));
            Assert.Null((await receivers.FindByNameAsync("another"))!.ClientId);

            // a registration is replaced as a whole, its client with it
            await receivers.SaveAsync(new SsfReceiverRegistration("receiver") { ClientId = "client-2" });
            Assert.Null(await receivers.FindByClientIdAsync("client-1"));
            Assert.Null((await receivers.FindByClientIdAsync("client-2"))!.Events);
            await receivers.SaveAsync(new SsfReceiverRegistration("another") { ClientId = "client-1" });
            Assert.Equal("another", (await receivers.FindByClientIdAsync("client-1"))!.Name);

            Assert.True(await receivers.DeleteAsync("receiver"));
            Assert.False(await receivers.DeleteAsync("receiver"));
            Assert.Null(await receivers.FindByClientIdAsync("client-2"));
        }
        Assert.Equal(2, await database.CountAsync("EASYSSF_RECEIVER"));
        // another transmitter on the same table has its own receivers, and may know the same client
        DbSsfReceiverRegistrationStore other = new(database.Db, "https://tx.example/tenants/other");
        Assert.Empty(await other.ListAsync());
        await other.SaveAsync(new SsfReceiverRegistration("theirs") { ClientId = "client-1" });
        Assert.Equal("theirs", (await other.FindByClientIdAsync("client-1"))!.Name);
    }

    // ---- the lock

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task LockIsOneNodesAtATimeAndFreeAgainWhenItsLeaseIsOver(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        Clock clock = new();
        DbSsfTransmitterLock locks = new(database.Db, timeProvider: clock);
        TimeSpan lease = TimeSpan.FromSeconds(30);
        Assert.True(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-1", lease));
        Assert.False(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-2", lease));
        // the same holder may take a lock again that it has, and another lock is another
        Assert.True(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-1", lease));
        Assert.True(await locks.TryAcquireAsync("easyssf-streams:https://other.example", "node-2", lease));
        // a name is compared exactly
        Assert.True(await locks.TryAcquireAsync("EASYSSF-STREAMS:" + Issuer, "node-2", lease));
        // who does not have it does not give it back
        await locks.ReleaseAsync("easyssf-streams:" + Issuer, "node-2");
        Assert.False(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-2", lease));
        await locks.ReleaseAsync("easyssf-streams:" + Issuer, "node-1");
        Assert.True(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-2", lease));
        // a node that died with it leaves it to the others once its lease is over
        Assert.False(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-1", lease));
        clock.Now = T0.AddSeconds(31);
        Assert.True(await locks.TryAcquireAsync("easyssf-streams:" + Issuer, "node-1", lease));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => locks.TryAcquireAsync("x", "node-1", TimeSpan.Zero).AsTask());
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TwoNodesThatCreateTheStreamOfAReceiverAtTheSameMomentCreateOne(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        for (int round = 0; round < 5; round++)
        {
            string receiver = "receiver-" + round;
            await using SsfTransmitter node1 = Transmitter(database, signer);
            await using SsfTransmitter node2 = Transmitter(database, signer);
            await using SsfTransmitter node3 = Transmitter(database, signer);
            // a receiver has one stream: checked against streams nobody else is changing
            Task<bool>[] created = new[] { node1, node2, node3, node1, node2 }.Select(node => Task.Run(async () =>
            {
                try
                {
                    await node.CreateStreamAsync(receiver, SsfJson.Parse("{}"));
                    return true;
                }
                catch (SsfTransmitterException ex) when (ex.Status == 409)
                {
                    return false;
                }
            })).ToArray();
            Assert.Equal(1, (await Task.WhenAll(created)).Count(done => done));
            Assert.Single(await node1.GetStreamsAsync(receiver));
        }
        // and the lock is given back
        Assert.Equal(0, await database.CountAsync("EASYSSF_LOCK WHERE LOCKED_UNTIL > 0"));
    }

    // ---- a transmitter on the stores

    private static SsfTransmitter Transmitter(TestDatabase database, SsfSetSigner signer, ISsfSetPusher? pusher = null, ISsfSecretStore? secrets = null)
    {
        return new SsfTransmitter(new SsfTransmitterSettings(Issuer) { EventsSupported = ["CaepSessionRevoked"] }, signer, new SsfTransmitterParts
        {
            StreamStore = new DbSsfStreamStore(database.Db, Issuer),
            SubjectStore = new DbSsfStreamSubjectStore(database.Db, Issuer),
            Registrations = new DbSsfReceiverRegistrationStore(database.Db, Issuer),
            OutboxStore = new DbSsfOutboxStore(database.Db, Issuer),
            Lock = new DbSsfTransmitterLock(database.Db),
            Pusher = pusher,
            SecretStore = secrets ?? SsfSecretStores.Plain,
        });
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task HeaderOfThePushesIsNotInTheTableOfTheStreamsWithASecretStore(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        SealingSecretStore secrets = new();
        await using (SsfTransmitter transmitter = Transmitter(database, signer, null, secrets))
        {
            await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\","
                + "\"endpoint_url\":\"https://receiver.example/ssf/push\",\"authorization_header\":\"Bearer push-secret\"}}"));
        }
        string request = Assert.Single(await database.QueryAsync("SELECT REQUEST FROM EASYSSF_STREAM", reader => reader.GetString(0)));
        Assert.DoesNotContain("push-secret", request);
        Assert.Contains("sealed:", request);

        // another node, the same database and the same secret store: pushed with the header
        HeaderPusher pusher = new();
        await using SsfTransmitter secondNode = Transmitter(database, signer, pusher, secrets);
        Assert.Equal(1, await secondNode.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await secondNode.DeliverDueAsync());
        Assert.Equal(["Bearer push-secret"], pusher.Headers);
    }

    private sealed class SealingSecretStore : ISsfSecretStore
    {
        public ValueTask<string> StoreAsync(SsfSecretContext context, string secret, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult("sealed:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(context.StreamId + secret)));
        }

        public ValueTask<string> ResolveAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(reference["sealed:".Length..]))[context.StreamId.Length..]);
        }

        public ValueTask DeleteAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HeaderPusher : ISsfSetPusher
    {
        public List<string?> Headers { get; } = [];

        public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Headers.Add(authorizationHeader);
            return Task.FromResult(new SsfPushResult(SsfPushOutcome.Delivered, null, null));
        }
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TransmitterSurvivesARestartAndASecondNodeSharesItsStreams(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        string streamId;
        string first;
        await using (SsfTransmitter transmitter = Transmitter(database, signer))
        {
            streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!;
            // a stream that was disabled and enabled again: its generation is kept
            await transmitter.UpdateStatusAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"disabled\"}"));
            await transmitter.UpdateStatusAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}"));
            Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication(IdempotencyKey: "logout-1")));
            first = Assert.Single(await transmitter.Outbox.ListAsync()).Jti;
        }
        // another process, the same database
        await using SsfTransmitter restarted = Transmitter(database, signer);
        await using SsfTransmitter secondNode = Transmitter(database, signer);
        Assert.Equal(streamId, Assert.Single(await restarted.GetStreamsAsync("receiver")).StreamId);
        // the SET of before the restart is not queued again under its key, by either node
        Assert.Equal(0, await secondNode.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication(IdempotencyKey: "logout-1")));
        // a SET a publisher queued for the stream as it was before it was disabled is dropped, also after a restart
        await restarted.Outbox.AddAsync(new SsfOutboxEntry(streamId, "late", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, null));
        JsonObject polled = await secondNode.PollAsync("receiver", streamId, SsfJson.Parse("{}"));
        Assert.Equal([first], polled["sets"]!.AsObject().Select(set => set.Key));
        // acknowledged at one node, settled for the other
        await restarted.PollAsync("receiver", streamId, SsfJson.Parse("{\"ack\":[\"" + first + "\"]}"));
        Assert.Empty((await secondNode.PollAsync("receiver", streamId, SsfJson.Parse("{}")))["sets"]!.AsObject());
        Assert.Equal(SsfOutboxStatus.Delivered, Assert.Single(await secondNode.Outbox.ListAsync()).Status);
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task TwoNodesPushASetOnce(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        CountingPusher pusher = new();
        await using SsfTransmitter node1 = Transmitter(database, signer, pusher);
        await using SsfTransmitter node2 = Transmitter(database, signer, pusher);
        await node1.CreateStreamAsync("receiver", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"));
        for (int i = 0; i < 20; i++)
        {
            await ((i % 2 == 0) ? node1 : node2).PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        }
        int[] delivered = await Task.WhenAll(Task.Run(() => node1.DeliverDueAsync()), Task.Run(() => node2.DeliverDueAsync()),
            Task.Run(() => node1.DeliverDueAsync()), Task.Run(() => node2.DeliverDueAsync()));
        await node1.DeliverDueAsync();
        Assert.Equal(20, pusher.Sets.Count);
        Assert.Equal(20, pusher.Sets.Distinct().Count());
        Assert.True(delivered.Sum() <= 20);
        Assert.All(await node1.Outbox.ListAsync(), entry => Assert.Equal(SsfOutboxStatus.Delivered, entry.Status));
    }

    /// <summary>
    /// The outbox as a transactional outbox: with a provider that enlists its connections in a
    /// <see cref="TransactionScope"/>, a SET is queued with the transaction of the application.
    /// Microsoft.Data.Sqlite does not enlist, so this runs on the other databases.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task SetPublishedInATransactionOfTheApplicationIsQueuedWithIt(string kind)
    {
        if (kind == TestDatabase.Sqlite)
        {
            return;
        }
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        CountingPusher pusher = new();
        await using SsfTransmitter transmitter = Transmitter(database, signer, pusher);
        string streamId = (await transmitter.CreateStreamAsync("receiver",
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"))).StreamId!;
        using (TransactionScope rolledBack = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        }
        Assert.Empty(await transmitter.Outbox.ListAsync());
        using (TransactionScope committed = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
            // another connection does not see it before the commit
            using (TransactionScope outside = new(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                // nor does it wait for the transaction to end: not who lists the outbox or counts
                // it, not a poll, and not a look through the outbox, which delivers what else is due
                Task<int> look = Task.Run(async () =>
                {
                    Assert.Empty(await transmitter.Outbox.ListAsync());
                    Assert.Empty(await transmitter.Outbox.CountAsync());
                    Assert.Empty(await transmitter.Outbox.WaitingAsync(streamId, int.MaxValue));
                    return await transmitter.DeliverDueAsync();
                });
                Assert.Same(look, await Task.WhenAny(look, Task.Delay(TimeSpan.FromSeconds(10))));
                Assert.Equal(0, await look);
            }
            Assert.Empty(pusher.Sets);
            committed.Complete();
        }
        Assert.Single(await transmitter.Outbox.ListAsync());
        await transmitter.DeliverDueAsync();
        Assert.Single(pusher.Sets);
    }

    /// <summary>
    /// An event that is published a second time under its key is no error, and must not be one for
    /// the database either: PostgreSQL gives up the whole transaction of the caller on a statement
    /// it refuses, and with it what the application did in that transaction.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task EventPublishedAgainUnderItsKeyInATransactionLeavesTheTransactionAlone(string kind)
    {
        if (kind == TestDatabase.Sqlite)
        {
            return;
        }
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        await using SsfTransmitter transmitter = Transmitter(database, signer);
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!;
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication(IdempotencyKey: "logout-1")));
        using (TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(0, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication(IdempotencyKey: "logout-1")));
            // the transaction goes on: what the application does next is done
            Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication(IdempotencyKey: "logout-2")));
            // and so is a subject that is added a second time, and a stream that is saved again
            DbSsfStreamStore streams = new(database.Db, Issuer);
            DbSsfStreamSubjectStore subjects = new(database.Db, Issuer);
            await subjects.RegisterAsync(streamId, Alice, SsfSubjectRegistration.Excluded);
            await subjects.RegisterAsync(streamId, Alice, SsfSubjectRegistration.Excluded);
            await subjects.UnregisterAsync(streamId, Alice);
            await streams.SaveAsync((await streams.FindAsync(streamId))!);
            // another node may queue the SET between the look and the insert: the insert itself
            // finds the row there, which is no statement the database refuses
            DbSsfOutboxStore outbox = new(database.Db, Issuer);
            Assert.True(await outbox.AddAsync(Entry(streamId, "raced")));
            Assert.False(await outbox.AddAsync(Entry(streamId, "raced")));
            Assert.True(await outbox.AddAsync(Entry(streamId, "after")));
            scope.Complete();
        }
        Assert.Equal(4, (await transmitter.Outbox.ListAsync()).Count);
    }

    /// <summary>
    /// Several nodes that look through the outbox at the same moment push the SETs of a stream in
    /// the order they were queued: a stream is with one node at a time. A node that took a few
    /// SETs of a stream while another took the next few would push them next to each other.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task NodesThatDeliverAtTheSameMomentPushTheSetsOfAStreamInTheOrderTheyWereQueued(string kind)
    {
        await using TestDatabase database = await OpenAsync(kind);
        using SsfSetSigner signer = SsfSetSigner.Generate();
        OrderNotingPusher pusher = new();
        // a look takes few SETs, so that the nodes take turns at the stream
        SsfTransmitter Node() => new(new SsfTransmitterSettings(Issuer) { EventsSupported = ["CaepSessionRevoked"], Outbox = new SsfOutboxSettings { BatchSize = 3 } },
            signer, new SsfTransmitterParts
            {
                StreamStore = new DbSsfStreamStore(database.Db, Issuer),
                SubjectStore = new DbSsfStreamSubjectStore(database.Db, Issuer),
                Registrations = new DbSsfReceiverRegistrationStore(database.Db, Issuer),
                OutboxStore = new DbSsfOutboxStore(database.Db, Issuer),
                Lock = new DbSsfTransmitterLock(database.Db),
                Pusher = pusher,
            });
        await using SsfTransmitter node1 = Node();
        await using SsfTransmitter node2 = Node();
        await using SsfTransmitter node3 = Node();
        await node1.CreateStreamAsync("receiver", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"));
        for (int i = 0; i < 18; i++)
        {
            await node1.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        }
        // as the store hands them out: by the time they were queued, and by their identifier within one moment
        List<string> queued = [.. (await node1.Outbox.ListAsync()).Where(entry => !entry.AboutStream).Select(entry => entry.Set)];
        Assert.Equal(18, queued.Count);

        for (int round = 0; round < 12 && pusher.Sets.Count < queued.Count; round++)
        {
            await Task.WhenAll(Task.Run(() => node1.DeliverDueAsync()), Task.Run(() => node2.DeliverDueAsync()), Task.Run(() => node3.DeliverDueAsync()));
        }

        Assert.Equal(queued, pusher.Sets.Where(queued.Contains));
        Assert.Equal(1, pusher.MostAtOnce);
    }

    /// <summary>
    /// Notes the order of the pushes, and how many were under way at the same moment.
    /// </summary>
    private sealed class OrderNotingPusher : ISsfSetPusher
    {
        private int _underWay;

        private int _mostAtOnce;

        public System.Collections.Concurrent.ConcurrentQueue<string> Sets { get; } = new();

        public int MostAtOnce => _mostAtOnce;

        public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            int underWay = Interlocked.Increment(ref _underWay);
            int most;
            while (underWay > (most = Volatile.Read(ref _mostAtOnce)) && Interlocked.CompareExchange(ref _mostAtOnce, underWay, most) != most)
            {
            }
            Sets.Enqueue(set);
            // long enough for another node to come by
            await Task.Delay(15, cancellationToken);
            Interlocked.Decrement(ref _underWay);
            return new SsfPushResult(SsfPushOutcome.Delivered, null, null);
        }
    }

    private sealed class CountingPusher : ISsfSetPusher
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Sets { get; } = [];

        public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Sets.Add(set);
            await Task.Yield();
            return new SsfPushResult(SsfPushOutcome.Delivered, null, null);
        }
    }
}
