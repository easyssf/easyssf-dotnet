using System.Data.Common;

using EasySsf.Core.Data;

using Microsoft.Data.Sqlite;

using MySqlConnector;

using Npgsql;

using Testcontainers.MariaDb;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// An empty database for one test: none of the tables of the stores exist. SQLite is a file in the
/// temporary directory, PostgreSQL, MySQL and MariaDB a database of its own in a Testcontainers
/// container shared by the test run. These three cases only exist when
/// <c>EASYSSF_DATABASE_TESTS</c> is set, so a normal <c>dotnet test</c> needs no Docker.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public const string Sqlite = "sqlite";

    public const string Postgres = "postgres";

    public const string MySql = "mysql";

    public const string MariaDb = "mariadb";

    private const string PostgresImage = "postgres:18.4";

    private const string MySqlImage = "mysql:8.4";

    private const string MariaDbImage = "mariadb:11.8";

    private static readonly Lazy<Task<PostgreSqlContainer>> PostgresContainer = new(async () =>
    {
        PostgreSqlContainer container = new PostgreSqlBuilder(PostgresImage).Build();
        await container.StartAsync();
        return container;
    });

    private static readonly Lazy<Task<MySqlContainer>> MySqlContainer = new(async () =>
    {
        MySqlContainer container = new MySqlBuilder(MySqlImage).Build();
        await container.StartAsync();
        return container;
    });

    private static readonly Lazy<Task<MariaDbContainer>> MariaDbContainer = new(async () =>
    {
        MariaDbContainer container = new MariaDbBuilder(MariaDbImage).Build();
        await container.StartAsync();
        return container;
    });

    private readonly Func<ValueTask> _dispose;

    private TestDatabase(string kind, DataSourceSsfDbOperations db, Func<ValueTask> dispose)
    {
        Kind = kind;
        Db = db;
        _dispose = dispose;
    }

    /// <summary>
    /// The databases the tests run against, for <c>[MemberData]</c>.
    /// </summary>
    public static TheoryData<string> All
    {
        get
        {
            TheoryData<string> all = new() { Sqlite };
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EASYSSF_DATABASE_TESTS")))
            {
                all.Add(Postgres);
                all.Add(MySql);
                all.Add(MariaDb);
            }
            return all;
        }
    }

    public string Kind { get; }

    public DataSourceSsfDbOperations Db { get; }

    public static async Task<TestDatabase> OpenAsync(string kind)
    {
        return kind switch
        {
            Sqlite => await OpenSqliteAsync(),
            Postgres => await OpenPostgresAsync(),
            MySql => await OpenMySqlAsync(MySql, (await MySqlContainer.Value).GetConnectionString()),
            MariaDb => await OpenMySqlAsync(MariaDb, (await MariaDbContainer.Value).GetConnectionString()),
            _ => throw new ArgumentException("Unknown database " + kind, nameof(kind)),
        };
    }

    /// <summary>
    /// Whether the database compares the identifiers of a table as it creates it without regard to
    /// case, so that the tables get statements of their own, see
    /// <see cref="DbSsfSchema.ExactIdentifierStatements"/>.
    /// </summary>
    public bool IsMySqlOrMariaDb => Kind is MySql or MariaDb;

    /// <summary>
    /// The types of a column that keeps 255 characters and takes two different texts for the same:
    /// the first without regard to case, as the default collation of MySQL does, the others in what
    /// else the database has to offer.
    /// </summary>
    public IReadOnlyList<string> TypesThatCompareInexactly => Kind switch
    {
        // without regard to the case of ASCII letters, and without regard to trailing spaces
        Sqlite => ["VARCHAR(255) COLLATE NOCASE", "VARCHAR(255) COLLATE RTRIM"],
        // PostgreSQL compares exactly unless a column is given a collation that does not: one
        // without regard to case, and one that is sensitive to case and accents but takes the two
        // ways to write a letter with an accent for the same
        Postgres => ["VARCHAR(255) COLLATE EASYSSF_IGNORES_CASE", "VARCHAR(255) COLLATE EASYSSF_UNICODE"],
        // the default collation of MySQL 8, named so that the test does not depend on the one of
        // the server; the binary one of MySQL 5.7, which ignores trailing spaces; one that is
        // sensitive to case and accents, but takes the two ways to write a letter with an accent for
        // the same; and the character sets of an old installation, which do not keep every
        // identifier: latin1 cannot be compared with one outside of it, ascii does not keep the
        // accent of the probe, utf8mb3 no character outside of the Basic Multilingual Plane
        MySql =>
        [
            "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci", "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin",
            "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_as_cs", "VARCHAR(255) CHARACTER SET latin1 COLLATE latin1_bin",
            "VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin", "VARCHAR(255) CHARACTER SET utf8mb3 COLLATE utf8mb3_bin",
        ],
        // the default collation of MariaDB before 11.5; the binary one, which ignores trailing
        // spaces; one that is sensitive to case and accents and does not pad, but takes the two ways
        // to write a letter with an accent for the same; and the character sets as for MySQL
        _ =>
        [
            "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci", "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin",
            "VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_uca1400_nopad_as_cs", "VARCHAR(255) CHARACTER SET latin1 COLLATE latin1_bin",
            "VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin", "VARCHAR(255) CHARACTER SET utf8mb3 COLLATE utf8mb3_nopad_bin",
        ],
    };

    public ValueTask DisposeAsync()
    {
        return _dispose();
    }

    public ValueTask ExecuteAsync(string sql)
    {
        return Db.ExecuteAsync(sql);
    }

    public ValueTask<int> UpdateAsync(string sql, params object?[] args)
    {
        return Db.UpdateAsync(sql, args);
    }

    public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> mapper, params object?[] args)
    {
        return Db.QueryAsync(sql, 0, mapper, args);
    }

    public async Task<long> CountAsync(string table)
    {
        return (await QueryAsync("SELECT COUNT(*) FROM " + table, reader => Convert.ToInt64(reader.GetValue(0))))[0];
    }

    private static async Task<TestDatabase> OpenSqliteAsync()
    {
        string file = Path.Combine(Path.GetTempPath(), "easyssf-" + Guid.NewGuid().ToString("N") + ".db");
        string connectionString = new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        DataSourceSsfDbOperations db = new(() => new SqliteConnection(connectionString));
        // several connections write at the same time in the tests of the shared stores
        await db.ExecuteAsync("PRAGMA journal_mode=WAL");
        return new TestDatabase(Sqlite, db, () =>
        {
            SqliteConnection.ClearAllPools();
            foreach (string suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(file + suffix);
            }
            return ValueTask.CompletedTask;
        });
    }

    private static async Task<TestDatabase> OpenPostgresAsync()
    {
        PostgreSqlContainer container = await PostgresContainer.Value;
        string database = "t_" + Guid.NewGuid().ToString("N");
        await using (NpgsqlDataSource admin = NpgsqlDataSource.Create(container.GetConnectionString()))
        {
            await using NpgsqlCommand create = admin.CreateCommand("CREATE DATABASE " + database);
            await create.ExecuteNonQueryAsync();
        }
        NpgsqlConnectionStringBuilder builder = new(container.GetConnectionString()) { Database = database };
        NpgsqlDataSource dataSource = NpgsqlDataSource.Create(builder);
        DataSourceSsfDbOperations db = new(dataSource);
        await db.ExecuteAsync("CREATE COLLATION IF NOT EXISTS EASYSSF_IGNORES_CASE (provider = icu, locale = 'und-u-ks-level1', deterministic = false)");
        await db.ExecuteAsync("CREATE COLLATION IF NOT EXISTS EASYSSF_UNICODE (provider = icu, locale = 'und', deterministic = false)");
        return new TestDatabase(Postgres, db, async () =>
        {
            await dataSource.DisposeAsync();
            await using NpgsqlDataSource admin = NpgsqlDataSource.Create(container.GetConnectionString());
            await using NpgsqlCommand drop = admin.CreateCommand("DROP DATABASE " + database + " WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        });
    }

    /// <summary>
    /// A database of its own on a MySQL or MariaDB server, as its root user: the user of the
    /// container may not create one.
    /// </summary>
    private static async Task<TestDatabase> OpenMySqlAsync(string kind, string connectionString)
    {
        MySqlConnectionStringBuilder root = new(connectionString) { UserID = "root", Database = "" };
        string database = "t_" + Guid.NewGuid().ToString("N");
        await using (MySqlDataSource admin = new(root.ConnectionString))
        {
            await using System.Data.Common.DbCommand create = admin.CreateCommand("CREATE DATABASE " + database);
            await create.ExecuteNonQueryAsync();
        }
        MySqlConnectionStringBuilder builder = new(root.ConnectionString) { Database = database };
        MySqlDataSource dataSource = new(builder.ConnectionString);
        return new TestDatabase(kind, new DataSourceSsfDbOperations(dataSource), async () =>
        {
            await dataSource.DisposeAsync();
            await using MySqlDataSource admin = new(root.ConnectionString);
            await using System.Data.Common.DbCommand drop = admin.CreateCommand("DROP DATABASE " + database);
            await drop.ExecuteNonQueryAsync();
        });
    }
}
