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
/// <c>EASYSSF_DATABASE_TESTS</c> is set, so a normal <c>dotnet test</c> needs no Docker. Microsoft
/// SQL Server and Oracle Database are two more, on a server somebody started, in a build that has
/// their drivers (<c>EASYSSF_EXTERNAL_DATABASE_TESTS=true</c>).
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public const string Sqlite = "sqlite";

    public const string Postgres = "postgres";

    public const string MySql = "mysql";

    public const string MariaDb = "mariadb";

    /// <summary>
    /// Microsoft SQL Server, on a server somebody started: <c>EASYSSF_TEST_SQLSERVER</c> is the
    /// connection string of a login that may create databases. Only in a build with
    /// <c>EASYSSF_EXTERNAL_DATABASE_TESTS=true</c>, which references the driver.
    /// </summary>
    public const string SqlServer = "sqlserver";

    /// <summary>
    /// Oracle Database, on a server somebody started: <c>EASYSSF_TEST_ORACLE</c> is the connection
    /// string of a user that may create users. Only in a build with
    /// <c>EASYSSF_EXTERNAL_DATABASE_TESTS=true</c>, which references the driver.
    /// </summary>
    public const string Oracle = "oracle";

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
            // on a database somebody started, in a build that has their drivers
            if (HasExternal(SqlServer))
            {
                all.Add(SqlServer);
            }
            if (HasExternal(Oracle))
            {
                all.Add(Oracle);
            }
            return all;
        }
    }

    /// <summary>
    /// The variable that says where the database of a kind is that somebody started, for
    /// <see cref="SqlServer"/> and <see cref="Oracle"/>.
    /// </summary>
    public static string ExternalVariable(string kind)
    {
        return (kind == SqlServer) ? SqlServerVariable : OracleVariable;
    }

    /// <summary>
    /// Whether this build has the driver of an external database and was told where the database
    /// is.
    /// </summary>
    public static bool HasExternal(string kind)
    {
#if EXTERNAL_DATABASES
        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ExternalVariable(kind)));
#else
        return false;
#endif
    }

    public string Kind { get; }

    public DataSourceSsfDbOperations Db { get; }

    /// <summary>
    /// The same database through a connection that counts the rows a statement changed and not
    /// the ones it matched (<c>UseAffectedRows</c> of MySqlConnector): an update that sets a row
    /// to what it has says zero there. On MySQL and MariaDB, <see langword="null"/> elsewhere.
    /// </summary>
    public DataSourceSsfDbOperations? DbCountingChangedRows { get; private init; }

    public static async Task<TestDatabase> OpenAsync(string kind)
    {
        return kind switch
        {
            Sqlite => await OpenSqliteAsync(),
            Postgres => await OpenPostgresAsync(),
            MySql => await OpenMySqlAsync(MySql, (await MySqlContainer.Value).GetConnectionString()),
            MariaDb => await OpenMySqlAsync(MariaDb, (await MariaDbContainer.Value).GetConnectionString()),
#if EXTERNAL_DATABASES
            SqlServer => await OpenSqlServerAsync(),
            Oracle => await OpenOracleAsync(),
#endif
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
    /// Whether a release before the schema had versions had tables for this database: the tests
    /// about tables of such a release are for the others only.
    /// </summary>
    public bool HadTablesBeforeTheSchemaHadVersions => HadTablesBeforeTheSchemaHadVersionsOn(Kind);

    /// <summary>
    /// The same for a kind of database, before a test opens one.
    /// </summary>
    public static bool HadTablesBeforeTheSchemaHadVersionsOn(string kind)
    {
        return kind is not (SqlServer or Oracle);
    }

    /// <summary>
    /// An identifier as the stores write it into a column of this database: on Microsoft SQL
    /// Server with what makes trailing spaces count.
    /// </summary>
    public string Stored(string identifier)
    {
        return (Kind == SqlServer) ? identifier + "|" : identifier;
    }

    /// <summary>
    /// The identifier a column of this database keeps.
    /// </summary>
    public string Read(string stored)
    {
        return (Kind == SqlServer && stored.EndsWith('|')) ? stored[..^1] : stored;
    }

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
        // the default collation of SQL Server, which is without regard to case
        SqlServer => ["NVARCHAR(256) COLLATE SQL_Latin1_General_CP1_CI_AS"],
        // Oracle Database compares a VARCHAR2 exactly in the configuration it comes with
        Oracle => [],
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

    private const string SqlServerVariable = "EASYSSF_TEST_SQLSERVER";

    private const string OracleVariable = "EASYSSF_TEST_ORACLE";

#if EXTERNAL_DATABASES
    /// <summary>
    /// A database of its own on the SQL Server somebody started, dropped when the test is over.
    /// </summary>
    private static async Task<TestDatabase> OpenSqlServerAsync()
    {
        string admin = Environment.GetEnvironmentVariable(SqlServerVariable)
            ?? throw new InvalidOperationException(SqlServerVariable + " is not set");
        string database = "t_" + Guid.NewGuid().ToString("N");
        await using (Microsoft.Data.SqlClient.SqlConnection connection = new(admin))
        {
            await connection.OpenAsync();
            await using DbCommand create = connection.CreateCommand();
            create.CommandText = "CREATE DATABASE " + database;
            await create.ExecuteNonQueryAsync();
        }
        string connectionString = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(admin) { InitialCatalog = database }.ConnectionString;
        DataSourceSsfDbOperations db = new(() => new Microsoft.Data.SqlClient.SqlConnection(connectionString));
        return new TestDatabase(SqlServer, db, async () =>
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
                    await using Microsoft.Data.SqlClient.SqlConnection connection = new(admin);
                    await connection.OpenAsync();
                    await using DbCommand drop = connection.CreateCommand();
                    drop.CommandText = "ALTER DATABASE " + database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + database;
                    await drop.ExecuteNonQueryAsync();
                    return;
                }
                catch (DbException) when (attempt < 20)
                {
                    // a connection of the test that took part in a transaction is still closing,
                    // and took the place of the single user
                    await Task.Delay(250);
                }
            }
        });
    }

    /// <summary>
    /// A user of its own, which is a schema, on the Oracle Database somebody started, dropped with
    /// what it has when the test is over.
    /// </summary>
    private static async Task<TestDatabase> OpenOracleAsync()
    {
        string admin = Environment.GetEnvironmentVariable(OracleVariable)
            ?? throw new InvalidOperationException(OracleVariable + " is not set");
        string user = "T_" + Guid.NewGuid().ToString("N")[..20].ToUpperInvariant();
        string password = "p" + Guid.NewGuid().ToString("N")[..16];
        await using (global::Oracle.ManagedDataAccess.Client.OracleConnection connection = new(admin))
        {
            await connection.OpenAsync();
            foreach (string statement in new[]
            {
                "CREATE USER " + user + " IDENTIFIED BY " + password + " QUOTA UNLIMITED ON USERS",
                "GRANT CREATE SESSION, CREATE TABLE TO " + user,
            })
            {
                await using DbCommand create = connection.CreateCommand();
                create.CommandText = statement;
                await create.ExecuteNonQueryAsync();
            }
        }
        string connectionString = new global::Oracle.ManagedDataAccess.Client.OracleConnectionStringBuilder(admin) { UserID = user, Password = password }.ConnectionString;
        // Oracle names its parameters with a colon
        DataSourceSsfDbOperations db = new(() => new global::Oracle.ManagedDataAccess.Client.OracleConnection(connectionString)) { ParameterPrefix = ":" };
        return new TestDatabase(Oracle, db, async () =>
        {
            global::Oracle.ManagedDataAccess.Client.OracleConnection.ClearAllPools();
            await using global::Oracle.ManagedDataAccess.Client.OracleConnection connection = new(admin);
            await connection.OpenAsync();
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (attempt > 1)
                    {
                        // a connection that took part in a transaction of a test may still be open
                        List<string> sessions = [];
                        await using (DbCommand find = connection.CreateCommand())
                        {
                            find.CommandText = "SELECT SID || ',' || SERIAL# FROM V$SESSION WHERE USERNAME = '" + user + "'";
                            await using DbDataReader reader = await find.ExecuteReaderAsync();
                            while (await reader.ReadAsync())
                            {
                                sessions.Add(reader.GetString(0));
                            }
                        }
                        foreach (string session in sessions)
                        {
                            await using DbCommand kill = connection.CreateCommand();
                            kill.CommandText = "ALTER SYSTEM KILL SESSION '" + session + "' IMMEDIATE";
                            await kill.ExecuteNonQueryAsync();
                        }
                    }
                    await using DbCommand drop = connection.CreateCommand();
                    drop.CommandText = "DROP USER " + user + " CASCADE";
                    await drop.ExecuteNonQueryAsync();
                    return;
                }
                catch (DbException) when (attempt < 50)
                {
                    // ORA-01940: a connection of the test that was returned to its pool is still closing
                    await Task.Delay(100);
                }
            }
        });
    }
#endif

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
        MySqlDataSource changedRows = new(new MySqlConnectionStringBuilder(builder.ConnectionString) { UseAffectedRows = true }.ConnectionString);
        return new TestDatabase(kind, new DataSourceSsfDbOperations(dataSource), async () =>
        {
            await changedRows.DisposeAsync();
            await dataSource.DisposeAsync();
            await using MySqlDataSource admin = new(root.ConnectionString);
            await using System.Data.Common.DbCommand drop = admin.CreateCommand("DROP DATABASE " + database);
            await drop.ExecuteNonQueryAsync();
        })
        {
            DbCountingChangedRows = new DataSourceSsfDbOperations(changedRows),
        };
    }
}
