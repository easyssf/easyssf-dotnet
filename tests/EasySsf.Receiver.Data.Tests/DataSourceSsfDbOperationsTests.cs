using System.Data.Common;

using EasySsf.Core.Data;

using Microsoft.Data.Sqlite;

namespace EasySsf.Receiver.Data.Tests;

public sealed class DataSourceSsfDbOperationsTests
{
    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task ReportsDuplicateKeysMissingTablesAndOtherFailures(string database)
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(database);
        ISsfDbOperations jdbc = db.Db;
        Assert.False(await jdbc.TableExistsAsync("T"));
        await jdbc.ExecuteAsync("CREATE TABLE T (ID VARCHAR(10) PRIMARY KEY, N INT)");
        Assert.True(await jdbc.TableExistsAsync("T"));
        Assert.Equal(1, await jdbc.UpdateAsync("INSERT INTO T (ID, N) VALUES (?, ?)", ["a", 1]));
        await Assert.ThrowsAsync<SsfDbDuplicateKeyException>(() => jdbc.UpdateAsync("INSERT INTO T (ID, N) VALUES (?, ?)", ["a", 2]).AsTask());
        Assert.Equal([1], await jdbc.QueryAsync("SELECT N FROM T WHERE ID = ?", reader => Convert.ToInt32(reader.GetValue(0)), ["a"]));
        SsfDbException ex = await Assert.ThrowsAsync<SsfDbException>(() => jdbc.UpdateAsync("INSERT INTO NOWHERE VALUES (1)", []).AsTask());
        Assert.IsNotType<SsfDbDuplicateKeyException>(ex);
        Assert.IsAssignableFrom<DbException>(ex.InnerException);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.All), MemberType = typeof(TestDatabase))]
    public async Task LimitsRowsBindsNullsAndRejectsMismatchedPlaceholders(string database)
    {
        await using TestDatabase db = await TestDatabase.OpenAsync(database);
        ISsfDbOperations jdbc = db.Db;
        await jdbc.ExecuteAsync("CREATE TABLE T (ID VARCHAR(10) PRIMARY KEY, NOTE VARCHAR(10))");
        await jdbc.UpdateAsync("INSERT INTO T (ID, NOTE) VALUES (?, ?)", ["a", null]);
        await jdbc.UpdateAsync("INSERT INTO T (ID, NOTE) VALUES (?, ?)", ["b", "note"]);
        await jdbc.UpdateAsync("INSERT INTO T (ID, NOTE) VALUES (?, ?)", ["c", "note"]);
        Assert.Equal(["a", "b"], await jdbc.QueryAsync("SELECT ID FROM T ORDER BY ID", 2, reader => reader.GetString(0), []));
        Assert.Equal(["a", "b", "c"], await jdbc.QueryAsync("SELECT ID FROM T ORDER BY ID", 0, reader => reader.GetString(0), []));
        Assert.Equal(["a"], await jdbc.QueryAsync("SELECT ID FROM T WHERE NOTE IS NULL", reader => reader.GetString(0), []));
        await Assert.ThrowsAsync<ArgumentException>(() => jdbc.UpdateAsync("INSERT INTO T (ID, NOTE) VALUES (?, ?)", ["d"]).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => jdbc.UpdateAsync("INSERT INTO T (ID, NOTE) VALUES (?, ?)", ["d", "e", "f"]).AsTask());
    }

    /// <summary>
    /// Operations that note what they are asked to run, of a database the stores do not know.
    /// </summary>
    private sealed class NotingDb(List<string> run) : ISsfDbOperations
    {
        public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
        {
            run.Add("update " + sql + " [" + string.Join(", ", args) + "]");
            return ValueTask.FromResult(3);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            run.Add("query " + sql + " at most " + maxRows);
            return ValueTask.FromResult<IReadOnlyList<T>>([]);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
                CancellationToken cancellationToken = default)
        {
            run.Add("query " + sql + " [" + string.Join(", ", args) + "]");
            return ValueTask.FromResult<IReadOnlyList<T>>([]);
        }

        public ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default)
        {
            run.Add("execute " + sql);
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(table == "THERE");
        }

        public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<string?>("EnterpriseDB");
        }
    }

    [Fact]
    public async Task OperationsUnderAnotherNameRunEverythingAsTheOnesTheyAreOf()
    {
        List<string> run = [];
        ISsfDbOperations database = new NotingDb(run);
        ISsfDbOperations named = database.WithDatabase(SsfDbDatabase.PostgreSql);
        Assert.Equal("PostgreSQL", await named.DatabaseProductNameAsync());
        Assert.Equal("EnterpriseDB", await database.DatabaseProductNameAsync());
        Assert.Equal(3, await named.UpdateAsync("U", [1, "a"]));
        await named.QueryAsync("Q", reader => reader.GetString(0), [2]);
        // with the limit of the database, not cut after all rows were read
        await named.QueryAsync("L", 5, reader => reader.GetString(0), []);
        await named.ExecuteAsync("E");
        Assert.True(await named.TableExistsAsync("THERE"));
        Assert.False(await named.TableExistsAsync("ELSEWHERE"));
        Assert.Equal(["update U [1, a]", "query Q [2]", "query L at most 5", "execute E"], run);
        // named once more, it is the database under the new name, and under none its own
        Assert.Equal("MySQL", await named.WithDatabase(SsfDbDatabase.MySql).DatabaseProductNameAsync());
        Assert.Same(database, named.WithDatabase(null));
        Assert.Same(database, database.WithDatabase(null));
    }

    [Fact]
    public void DatabasesAreKnownByTheNamesOfTheirProductsInAnyCase()
    {
        Assert.Equal(SsfDbDatabase.SqlServer, SsfDbDatabases.Of("microsoft sql server"));
        Assert.Equal("Microsoft SQL Server", SsfDbDatabase.SqlServer.ProductName());
        Assert.Equal(SsfDbDatabase.PostgreSql, SsfDbDatabases.Of("PostgreSQL"));
        Assert.Null(SsfDbDatabases.Of("EnterpriseDB"));
        Assert.Null(SsfDbDatabases.Of(null));
        // every one of them by its own name, which is the one the scripts and the dialects go by
        Assert.All(Enum.GetValues<SsfDbDatabase>(), database => Assert.Equal(database, SsfDbDatabases.Of(database.ProductName())));
        Assert.Equal("mariadb", DbSsfScripts.Database(SsfDbDatabase.MariaDb.ProductName()));
        Assert.Equal("mysql", DbSsfScripts.Database(SsfDbDatabase.MySql.ProductName()));
        Assert.Throws<ArgumentOutOfRangeException>(() => ((SsfDbDatabase)99).ProductName());
    }

    [Fact]
    public void TellsEmbeddedDatabasesApart()
    {
        Assert.True(new DataSourceSsfDbOperations(() => new SqliteConnection("Data Source=:memory:")).IsEmbeddedDatabase());
        Assert.False(new DataSourceSsfDbOperations(() => new Npgsql.NpgsqlConnection()).IsEmbeddedDatabase());
    }

    [Fact]
    public void RecognisesTheMessagesOfTheCommonDatabases()
    {
        Assert.True(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("SQLite Error 19: 'UNIQUE constraint failed: T.ID'.", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("Duplicate entry 'a' for key 'T.PRIMARY'", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("Violation of PRIMARY KEY constraint 'PK'. Cannot insert duplicate key", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("anything", "23505")));
        Assert.False(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("UNIQUE constraint failed", "42P01")));
        Assert.False(DataSourceSsfDbOperations.DefaultIsDuplicateKey(new TestDbException("database is locked", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsMissingTable(new TestDbException("SQLite Error 1: 'no such table: T'.", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsMissingTable(new TestDbException("Invalid object name 'T'.", null)));
        Assert.True(DataSourceSsfDbOperations.DefaultIsMissingTable(new TestDbException("Table 'db.T' doesn't exist", "42S02")));
        Assert.True(DataSourceSsfDbOperations.DefaultIsMissingTable(new TestDbException("relation \"t\" does not exist", "42P01")));
        Assert.False(DataSourceSsfDbOperations.DefaultIsMissingTable(new TestDbException("connection refused", "08001")));
    }

    private sealed class TestDbException(string message, string? sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }
}
