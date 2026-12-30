using System.Text.RegularExpressions;

using EasySsf.Core.Data;
using EasySsf.Core.Support;

namespace EasySsf.Receiver.Data;

/// <summary>
/// The tables of the database stores. The same statements, with the default table prefix, are in
/// <c>schema.sql</c> of this assembly (<see cref="SchemaSql"/>) to create the tables with a
/// migration tool, and the changes are numbered migrations, see <see cref="VersionedMigrations"/>.
/// The tables are those of the Java library easyssf: an application of either can share them.
/// <para>
/// The tables keep identifiers: the issuer and the <c>jti</c> of a SET, the id of a session, a
/// subject. These are compared exactly, a <c>jti</c> is case-sensitive (RFC 7519, section 4.1.7).
/// A database whose default collation compares without regard to case or accents, as MySQL's does,
/// would take two of them for one, see <see cref="ComparesIdentifiersExactlyAsync"/>;
/// <see cref="ExactIdentifierStatements"/> are the statements that change that on MySQL and on
/// MariaDB, which <see cref="MySqlSchemaSql"/> and <see cref="MariaDbSchemaSql"/> hold for the
/// default table prefix.
/// </para>
/// </summary>
public static partial class DbSsfSchema
{
    /// <summary>
    /// The default prefix of the table names.
    /// </summary>
    public const string DefaultTablePrefix = "EASYSSF_";

    /// <summary>
    /// Where the statements are, for messages: the embedded <c>schema.sql</c> of the
    /// <c>EasySsf.Receiver.Data</c> assembly, see <see cref="SchemaSql"/>.
    /// </summary>
    public const string SchemaLocation = "schema.sql of EasySsf.Receiver.Data (DbSsfSchema.SchemaSql)";

    /// <summary>
    /// Where the migration scripts are, named for Flyway and plain SQL for any other tool.
    /// <c>V1__baseline.sql</c> is the schema of release 0.9.0, where the schema got its versions,
    /// and every change since is a numbered script, with a variant for a database where its SQL
    /// differs; <see cref="MigrateAsync"/> applies them and <see cref="MigrationScript"/> returns
    /// their text. The scripts named by a release (<c>V0_1_0__...sql</c> to <c>V0_4_0__...sql</c>,
    /// <see cref="Migrations"/>) are the way from the first release to that baseline.
    /// </summary>
    public const string MigrationLocation = "migration/ of EasySsf.Receiver.Data (DbSsfSchema.MigrationScript)";

    /// <summary>
    /// Where the statements are that make MySQL compare the identifiers exactly, to run after those
    /// of <see cref="SchemaLocation"/>.
    /// </summary>
    public const string MySqlSchemaLocation = "schema-mysql.sql of EasySsf.Receiver.Data (DbSsfSchema.MySqlSchemaSql)";

    /// <summary>
    /// Where the statements are that make MariaDB compare the identifiers exactly, to run after
    /// those of <see cref="SchemaLocation"/>.
    /// </summary>
    public const string MariaDbSchemaLocation = "schema-mariadb.sql of EasySsf.Receiver.Data (DbSsfSchema.MariaDbSchemaSql)";

    /// <summary>
    /// Where the schema for Oracle Database is, in place of <see cref="SchemaLocation"/>.
    /// </summary>
    public const string OracleSchemaLocation = "schema-oracle.sql of EasySsf.Receiver.Data (DbSsfSchema.OracleSchemaSql)";

    /// <summary>
    /// Where the schema for Microsoft SQL Server is, in place of <see cref="SchemaLocation"/>.
    /// </summary>
    public const string SqlServerSchemaLocation = "schema-sqlserver.sql of EasySsf.Receiver.Data (DbSsfSchema.SqlServerSchemaSql)";

    private const string ProcessedSet = "PROCESSED_SET";

    private const string Revocation = "REVOCATION";

    private const string PollAck = "POLL_ACK";

    private const string MySql = "MySQL";

    private const string MariaDb = "MariaDB";

    /// <summary>
    /// What the rows of the receiver are marked with in the version table.
    /// </summary>
    public const string Component = DbSsfMigrator.Receiver;

    /// <summary>
    /// The migrations in their order, by the name of their script without the suffix. A new one is
    /// added at the end and never changed after its release.
    /// </summary>
    private static readonly string[] VersionedMigrationNames = ["V1__baseline", "V2__exact_identifiers"];

    private static readonly string[] MigrationNames =
    [
        "V0_1_0__processed_sets_and_revocations.sql",
        "V0_3_0__dedup_state_and_poll_acks.sql",
        "V0_4_0__state_changed_at.sql",
    ];

    private static readonly Lazy<string> Schema = new(() => Resource("schema.sql"));

    private static readonly Lazy<string> MySqlSchema = new(() => Resource("schema-mysql.sql"));

    private static readonly Lazy<string> MariaDbSchema = new(() => Resource("schema-mariadb.sql"));

    private static readonly Lazy<string> OracleSchema = new(() => Resource("schema-oracle.sql"));

    private static readonly Lazy<string> SqlServerSchema = new(() => Resource("schema-sqlserver.sql"));

    private static readonly Lazy<IReadOnlyList<DbSsfMigration>> MigrationScripts = new(() =>
        MigrationNames.Select(name => new DbSsfMigration(name, Resource("migration/" + name))).ToArray());

    /// <summary>
    /// The statements that create the tables of this release, with the default table prefix, as a
    /// script: <c>schema.sql</c>.
    /// </summary>
    public static string SchemaSql => Schema.Value;

    /// <summary>
    /// The statements that make MySQL compare the identifiers exactly, with the default table
    /// prefix, as a script to run after <see cref="SchemaSql"/> and on the tables of an installation
    /// that exists: <c>schema-mysql.sql</c>. They rebuild the tables.
    /// </summary>
    public static string MySqlSchemaSql => MySqlSchema.Value;

    /// <summary>
    /// The statements that make MariaDB compare the identifiers exactly, with the default table
    /// prefix, as a script to run after <see cref="SchemaSql"/> and on the tables of an installation
    /// that exists: <c>schema-mariadb.sql</c>. They rebuild the tables.
    /// </summary>
    public static string MariaDbSchemaSql => MariaDbSchema.Value;

    /// <summary>
    /// The schema for Oracle Database, for an installation that creates its tables by hand:
    /// <c>schema-oracle.sql</c>, in place of <see cref="SchemaSql"/>. A <c>VARCHAR2</c> has its
    /// length in characters and a <c>NUMBER(19)</c> keeps what is a <c>BIGINT</c> elsewhere.
    /// </summary>
    public static string OracleSchemaSql => OracleSchema.Value;

    /// <summary>
    /// The schema for Microsoft SQL Server, for an installation that creates its tables by hand:
    /// <c>schema-sqlserver.sql</c>, in place of <see cref="SchemaSql"/>. Its identifiers have a
    /// binary collation and hold a character more than elsewhere, which the stores write behind
    /// each: whoever reads or writes these tables by other means has to do the same.
    /// </summary>
    public static string SqlServerSchemaSql => SqlServerSchema.Value;

    /// <summary>
    /// Where the schema for a database is, for messages: the one of its own for Oracle Database
    /// and Microsoft SQL Server, <see cref="SchemaLocation"/> for any other.
    /// </summary>
    /// <param name="databaseProductName">the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be <see langword="null"/></param>
    public static string SchemaLocationOf(string? databaseProductName)
    {
        return SsfDbDatabases.Of(databaseProductName) switch
        {
            SsfDbDatabase.Oracle => OracleSchemaLocation,
            SsfDbDatabase.SqlServer => SqlServerSchemaLocation,
            _ => SchemaLocation,
        };
    }

    /// <summary>
    /// The statements that create a table, with the types of a database that has others than the
    /// ones the statements are written with.
    /// <list type="bullet">
    /// <item>Oracle Database: <c>VARCHAR2</c> with its length in characters, as a <c>VARCHAR2</c>
    /// counts bytes otherwise, and <c>NUMBER(19)</c> for a <c>BIGINT</c>. It compares a
    /// <c>VARCHAR2</c> exactly.</item>
    /// <item>Microsoft SQL Server: <c>NVARCHAR</c>, which keeps all of Unicode. The identifiers
    /// have a binary collation, as the default one takes <c>A</c> for <c>a</c>, and a character
    /// more, for what the stores put behind each so that trailing spaces count. The primary key is
    /// not clustered: a clustered one may be 900 bytes long, which two identifiers exceed.</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> ForDatabase(IReadOnlyList<string> statements, string? databaseProductName)
    {
        return SsfDbDatabases.Of(databaseProductName) switch
        {
            SsfDbDatabase.Oracle => [.. statements.Select(statement => VarcharLength().Replace(statement, "VARCHAR2($1 CHAR)")
                .Replace("BIGINT", "NUMBER(19)", StringComparison.Ordinal))],
            SsfDbDatabase.SqlServer => [.. statements.Select(statement => PlainVarchar().Replace(
                    IdentifierColumn().Replace(statement, "$1 NVARCHAR(256) COLLATE Latin1_General_100_BIN2"), "NVARCHAR($1)")
                .Replace("PRIMARY KEY (", "PRIMARY KEY NONCLUSTERED (", StringComparison.Ordinal))],
            _ => statements,
        };
    }

    [GeneratedRegex(@"VARCHAR\((\d+)\)")]
    private static partial Regex VarcharLength();

    [GeneratedRegex(@"\b(ISSUER|JTI|ID) VARCHAR\(255\)")]
    private static partial Regex IdentifierColumn();

    [GeneratedRegex(@"(?<!N)VARCHAR\((\d+)\)")]
    private static partial Regex PlainVarchar();

    /// <summary>
    /// The migration scripts of the releases before the schema had versions, oldest first: they
    /// lead from the first release to the baseline, version 1 of <see cref="VersionedMigrations"/>.
    /// An installation of such a release runs those it has not run yet, or leaves it to
    /// <see cref="MigrateAsync"/>.
    /// </summary>
    public static IReadOnlyList<DbSsfMigration> Migrations => MigrationScripts.Value;

    /// <summary>
    /// The names of the numbered migration scripts in their order, without the suffix:
    /// <c>V1__baseline</c>, <c>V2__exact_identifiers</c>. <see cref="MigrationScript"/> returns the text of
    /// <c>&lt;name&gt;.sql</c> and, where a database has a variant, of
    /// <c>&lt;name&gt;.&lt;database&gt;.sql</c>, see <see cref="DbSsfScripts.Database"/>.
    /// </summary>
    public static IReadOnlyList<string> VersionedMigrationScripts { get; } = Array.AsReadOnly(VersionedMigrationNames);

    /// <summary>
    /// The text of a migration script, with the default table prefix, for an installation that
    /// applies the scripts with a migration tool.
    /// </summary>
    /// <param name="fileName">the name of the file, <c>V1__baseline.sql</c></param>
    /// <returns>the script, <see langword="null"/> if there is none of that name</returns>
    public static string? MigrationScript(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        using System.IO.Stream? stream = typeof(DbSsfSchema).Assembly.GetManifestResourceStream("migration/" + fileName);
        if (stream is null)
        {
            return null;
        }
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The name of the table that says which migrations a database has seen. The rows of the
    /// receiver in it are the ones of the component <see cref="Component"/>: a transmitter in the
    /// same database, under the same prefix, has its own rows there, and neither applies a migration
    /// of the other. The Java library easyssf keeps the same table.
    /// </summary>
    public static string SchemaVersionTable(string tablePrefix)
    {
        return DbSsfScripts.SchemaVersionTable(tablePrefix);
    }

    /// <summary>
    /// The migrations of this release in their order, read from the numbered scripts.
    /// <list type="number">
    /// <item><description>The tables as release 0.9.0 has them.</description></item>
    /// <item><description>
    /// The identifiers are compared exactly: the statements of
    /// <see cref="ExactIdentifierStatements"/> for MySQL and MariaDB, which rebuild the tables;
    /// nothing for a database that compares exactly by default.
    /// </description></item>
    /// </list>
    /// A migration is never changed once it is released: what changes later is one more.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="databaseProductName">
    /// the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>, which
    /// chooses the statements where they differ; may be <see langword="null"/>
    /// </param>
    public static IReadOnlyList<DbSsfVersionedMigration> VersionedMigrations(string tablePrefix, string? databaseProductName)
    {
        // refuses a prefix that is no part of a name
        ValidPrefix(tablePrefix);
        return DbSsfScripts.Migrations(VersionedMigrationNames, databaseProductName, MigrationScript,
            statement => DbSsfScripts.Prefixed(statement, DefaultTablePrefix, tablePrefix));
    }

    /// <summary>
    /// Brings the tables of the stores to the schema of this release: creates them in a database
    /// that is new, and applies the migrations a database has not seen. Safe to call from every node
    /// on every start; of several that call it at once, one does the work, see
    /// <see cref="DbSsfMigrator"/>.
    /// <para>
    /// Tables that are there without rows of the receiver in the version table are from a release
    /// before the schema had versions. They are brought to where release 0.9.0 left them, which is
    /// version 1: a table that is missing is created and a column an older release lacks is added,
    /// as <see cref="PrepareTableAsync(ISsfDbOperations, string, IReadOnlyList{string}, IReadOnlyList{DbSsfSchemaUpgrade}, bool, string?, CancellationToken)"/>
    /// does. What came after that is applied as for any other database. On MySQL and MariaDB that is
    /// the migration that makes the tables compare identifiers exactly: it rebuilds them, which
    /// takes as long as they are large, and fails on a table whose rows are the same once they are
    /// compared exactly.
    /// </para>
    /// </summary>
    /// <param name="db">runs the statements</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the migrations that were applied by this call</returns>
    /// <exception cref="SsfDbException">if a migration fails or one that was started has not finished</exception>
    public static async ValueTask<IReadOnlyList<DbSsfVersionedMigration>> MigrateAsync(ISsfDbOperations db, string tablePrefix,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        IReadOnlyList<DbSsfVersionedMigration> migrations = VersionedMigrations(tablePrefix,
            await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false));
        DbSsfMigrator migrator = new(db, SchemaVersionTable(tablePrefix), Component);
        // decided by the node that applies version 1 and by no other: one that looked before would
        // take the tables another node is just creating for old ones
        return await migrator.MigrateAsync(migrations, async (migration, cancellation) =>
        {
            if (migration.Version != 1)
            {
                return false;
            }
            bool any = false;
            foreach (string table in new[] { ProcessedSetTable(tablePrefix), RevocationTable(tablePrefix), PollAckTable(tablePrefix) })
            {
                any |= await db.TableExistsAsync(table, cancellation).ConfigureAwait(false);
            }
            if (!any)
            {
                return false;
            }
            // a table that is missing is created in the types of the database, as a schema that
            // is created as a whole is
            string? database = await db.DatabaseProductNameAsync(cancellation).ConfigureAwait(false);
            await PrepareTableAsync(db, ProcessedSetTable(tablePrefix), CreateProcessedSetTable(tablePrefix, database),
                ProcessedSetUpgrades(tablePrefix), true, null, cancellation).ConfigureAwait(false);
            await PrepareTableAsync(db, RevocationTable(tablePrefix), CreateRevocationTable(tablePrefix, database), true, null, cancellation)
                .ConfigureAwait(false);
            await PrepareTableAsync(db, PollAckTable(tablePrefix), CreatePollAckTable(tablePrefix, database), true, null, cancellation)
                .ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Says whether the tables are at the schema of this release, without changing anything: for an
    /// installation that applies the scripts by other means.
    /// </summary>
    /// <param name="db">runs the queries</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>
    /// what is wrong, in a sentence; <see langword="null"/> if nothing is, and also if the version
    /// table has no row of the receiver, as a migration tool keeps the versions in a table of its own
    /// </returns>
    public static async ValueTask<string?> MismatchAsync(ISsfDbOperations db, string tablePrefix, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        DbSsfMigrator migrator = new(db, SchemaVersionTable(tablePrefix), Component);
        if (!await migrator.StartedAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        return await migrator.MismatchAsync(VersionedMigrations(tablePrefix, await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The name of the table of the <see cref="DbSsfJtiDedupStore"/>.
    /// </summary>
    public static string ProcessedSetTable(string tablePrefix)
    {
        return ValidPrefix(tablePrefix) + ProcessedSet;
    }

    /// <summary>
    /// The name of the table of the <see cref="DbSsfTokenRevocationStore"/>.
    /// </summary>
    public static string RevocationTable(string tablePrefix)
    {
        return ValidPrefix(tablePrefix) + Revocation;
    }

    /// <summary>
    /// The name of the table of the <see cref="DbSsfPollAckStore"/>.
    /// </summary>
    public static string PollAckTable(string tablePrefix)
    {
        return ValidPrefix(tablePrefix) + PollAck;
    }

    /// <summary>
    /// The statements that create the table of the <see cref="DbSsfJtiDedupStore"/>.
    /// </summary>
    public static IReadOnlyList<string> CreateProcessedSetTable(string tablePrefix)
    {
        return CreateProcessedSetTable(tablePrefix, null);
    }

    /// <summary>
    /// The same for a database: with the types of Oracle Database and of Microsoft SQL Server
    /// where it is one of them.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="databaseProductName">the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be <see langword="null"/></param>
    public static IReadOnlyList<string> CreateProcessedSetTable(string tablePrefix, string? databaseProductName)
    {
        string table = ProcessedSetTable(tablePrefix);
        string name = table.Replace('.', '_');
        return ForDatabase(
        [
            $"""
            CREATE TABLE {table} (
                ISSUER VARCHAR(255) NOT NULL,
                JTI VARCHAR(255) NOT NULL,
                STATE VARCHAR(16) NOT NULL,
                STATE_CHANGED_AT BIGINT NOT NULL,
                CONSTRAINT {name}_PK PRIMARY KEY (ISSUER, JTI)
            )
            """,
            $"CREATE INDEX {name}_IX1 ON {table} (STATE_CHANGED_AT)",
        ], databaseProductName);
    }

    /// <summary>
    /// The columns later releases added to the table of the <see cref="DbSsfJtiDedupStore"/>:
    /// <c>STATE</c> in 0.3.0, and <c>STATE_CHANGED_AT</c> in 0.4.0, which is <c>PROCESSED_AT</c>
    /// renamed because it records the claim as well as the completion.
    /// </summary>
    public static IReadOnlyList<DbSsfSchemaUpgrade> ProcessedSetUpgrades(string tablePrefix)
    {
        string table = ProcessedSetTable(tablePrefix);
        return
        [
            new DbSsfSchemaUpgrade("STATE", "ALTER TABLE " + table + " ADD STATE VARCHAR(16) DEFAULT 'PROCESSED' NOT NULL"),
            new DbSsfSchemaUpgrade("STATE_CHANGED_AT", "ALTER TABLE " + table + " RENAME COLUMN PROCESSED_AT TO STATE_CHANGED_AT"),
        ];
    }

    /// <summary>
    /// The statements that create the table of the <see cref="DbSsfTokenRevocationStore"/>.
    /// </summary>
    public static IReadOnlyList<string> CreateRevocationTable(string tablePrefix)
    {
        return CreateRevocationTable(tablePrefix, null);
    }

    /// <summary>
    /// The same for a database: with the types of Oracle Database and of Microsoft SQL Server
    /// where it is one of them.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="databaseProductName">the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be <see langword="null"/></param>
    public static IReadOnlyList<string> CreateRevocationTable(string tablePrefix, string? databaseProductName)
    {
        string table = RevocationTable(tablePrefix);
        string name = table.Replace('.', '_');
        return ForDatabase(
        [
            $"""
            CREATE TABLE {table} (
                KIND VARCHAR(16) NOT NULL,
                ISSUER VARCHAR(255) NOT NULL,
                ID VARCHAR(255) NOT NULL,
                REVOKED_AT BIGINT NOT NULL,
                EXPIRES_AT BIGINT NOT NULL,
                CONSTRAINT {name}_PK PRIMARY KEY (KIND, ISSUER, ID)
            )
            """,
            $"CREATE INDEX {name}_IX1 ON {table} (EXPIRES_AT)",
        ], databaseProductName);
    }

    /// <summary>
    /// The statements that create the table of the <see cref="DbSsfPollAckStore"/>.
    /// </summary>
    public static IReadOnlyList<string> CreatePollAckTable(string tablePrefix)
    {
        return CreatePollAckTable(tablePrefix, null);
    }

    /// <summary>
    /// The same for a database: with the types of Oracle Database and of Microsoft SQL Server
    /// where it is one of them.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="databaseProductName">the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be <see langword="null"/></param>
    public static IReadOnlyList<string> CreatePollAckTable(string tablePrefix, string? databaseProductName)
    {
        string table = PollAckTable(tablePrefix);
        string name = table.Replace('.', '_');
        return ForDatabase(
        [
            $"""
            CREATE TABLE {table} (
                ISSUER VARCHAR(255) NOT NULL,
                JTI VARCHAR(255) NOT NULL,
                ERROR_CODE VARCHAR(64),
                ERROR_DESCRIPTION VARCHAR(1024),
                RECORDED_AT BIGINT NOT NULL,
                CONSTRAINT {name}_PK PRIMARY KEY (ISSUER, JTI)
            )
            """,
            $"CREATE INDEX {name}_IX1 ON {table} (RECORDED_AT)",
        ], databaseProductName);
    }

    /// <summary>
    /// Makes sure a table exists.
    /// </summary>
    /// <param name="db">runs the statements</param>
    /// <param name="table">the name of the table</param>
    /// <param name="createStatements">the statements that create it</param>
    /// <param name="create">whether to create the table if it does not exist</param>
    /// <param name="hint">
    /// what else the application could do, appended to the message of the exception, may be
    /// <see langword="null"/>
    /// </param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="InvalidOperationException">if the table does not exist and is not to be created</exception>
    public static ValueTask PrepareTableAsync(ISsfDbOperations db, string table, IReadOnlyList<string> createStatements, bool create,
            string? hint, CancellationToken cancellationToken = default)
    {
        return PrepareTableAsync(db, table, createStatements, [], create, hint, cancellationToken);
    }

    /// <summary>
    /// Makes sure a table exists and has the columns of this release. A table it creates gets the
    /// statements of <see cref="ExactIdentifierStatements"/> as well; one that exists is not
    /// rebuilt, the store reports it, see <see cref="RequireExactIdentifiersAsync"/>.
    /// </summary>
    /// <param name="db">runs the statements</param>
    /// <param name="table">the name of the table</param>
    /// <param name="createStatements">the statements that create it</param>
    /// <param name="upgrades">the columns older releases lack and the statements that add them</param>
    /// <param name="create">
    /// whether to create a missing table, and to add missing columns to an existing one
    /// </param>
    /// <param name="hint">
    /// what else the application could do, appended to the message of the exception, may be
    /// <see langword="null"/>
    /// </param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="InvalidOperationException">
    /// if the table does not exist or lacks a column and is not to be changed; the message carries
    /// the statements to run
    /// </exception>
    public static async ValueTask PrepareTableAsync(ISsfDbOperations db, string table, IReadOnlyList<string> createStatements,
            IReadOnlyList<DbSsfSchemaUpgrade> upgrades, bool create, string? hint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(createStatements);
        ArgumentNullException.ThrowIfNull(upgrades);
        string orElse = string.IsNullOrWhiteSpace(hint) ? "" : ", " + hint;
        if (!await db.TableExistsAsync(table, cancellationToken).ConfigureAwait(false))
        {
            if (!create)
            {
                throw new InvalidOperationException($"The table {table} of the easyssf receiver does not exist. Create it with the statements in "
                    + SchemaLocationOf(await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false)) + orElse + ".");
            }
            foreach (string statement in createStatements)
            {
                await db.ExecuteAsync(statement, cancellationToken).ConfigureAwait(false);
            }
            if (IsStoreTable(table))
            {
                string? database = await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false);
                foreach (string statement in ExactIdentifierStatements(table, database))
                {
                    await db.ExecuteAsync(statement, cancellationToken).ConfigureAwait(false);
                }
            }
            return;
        }
        IReadOnlyList<DbSsfSchemaUpgrade> missing = await MissingUpgradesAsync(db, table, upgrades, cancellationToken).ConfigureAwait(false);
        if (missing.Count == 0)
        {
            return;
        }
        if (!create)
        {
            throw new InvalidOperationException(PredatesMessage(table, missing) + orElse + ".");
        }
        foreach (DbSsfSchemaUpgrade upgrade in missing)
        {
            try
            {
                await db.ExecuteAsync(upgrade.Statement, cancellationToken).ConfigureAwait(false);
            }
            catch (SsfDbException)
            {
                // another instance starting at the same time may have added the column
                if (!await ColumnExistsAsync(db, table, upgrade.Column, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// The statements that make a table compare its identifiers exactly, for a database that does
    /// not by default.
    /// </summary>
    /// <param name="table">
    /// the name of a table of the stores, see <see cref="ProcessedSetTable"/>,
    /// <see cref="RevocationTable"/> and <see cref="PollAckTable"/>
    /// </param>
    /// <param name="databaseProductName">
    /// the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>
    /// </param>
    /// <returns>
    /// the statement that gives the identifier columns the character set <c>utf8mb4</c>, which keeps
    /// all of Unicode, and a collation that compares by code point and does not ignore trailing
    /// spaces, and the description of an error in the table of the acknowledgements the same
    /// character set; it rebuilds the table: for <c>MySQL</c> <c>utf8mb4_0900_bin</c> (MySQL 8.0 or
    /// newer), for <c>MariaDB</c> <c>utf8mb4_nopad_bin</c> (MariaDB 10.2 or newer); none for any
    /// other database
    /// </returns>
    /// <exception cref="ArgumentException">if the table is none of the stores</exception>
    public static IReadOnlyList<string> ExactIdentifierStatements(string table, string? databaseProductName)
    {
        string id = IdColumn(table);
        string? collation = IdentifierCollation(databaseProductName);
        if (collation is null)
        {
            return [];
        }
        string characters = " CHARACTER SET utf8mb4 COLLATE " + collation;
        string type = "VARCHAR(255)" + characters + " NOT NULL";
        // a table of an installation whose default character set is not Unicode keeps neither a jti
        // outside of it nor a description that quotes one
        string description = table.EndsWith(PollAck, StringComparison.Ordinal) ? ", MODIFY ERROR_DESCRIPTION VARCHAR(1024)" + characters : "";
        return [$"ALTER TABLE {table} MODIFY ISSUER {type}, MODIFY {id} {type}{description}"];
    }

    private static string? IdentifierCollation(string? databaseProductName)
    {
        if (MySql.Equals(databaseProductName, StringComparison.OrdinalIgnoreCase))
        {
            return "utf8mb4_0900_bin";
        }
        return MariaDb.Equals(databaseProductName, StringComparison.OrdinalIgnoreCase) ? "utf8mb4_nopad_bin" : null;
    }

    /// <summary>
    /// Checks the table of a store when the store is prepared. Only a new table gets
    /// database-specific DDL during setup; an existing installation can schedule a table rebuild
    /// separately, so a table that exists is reported and not changed.
    /// </summary>
    /// <param name="db">runs the probe</param>
    /// <param name="table">the name of a table of the stores</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="InvalidOperationException">
    /// if the table treats distinct identifiers as equal; the message carries the statements to run
    /// where there are any
    /// </exception>
    /// <exception cref="SsfDbException">if the probe fails, including on an unsupported character set</exception>
    public static async ValueTask RequireExactIdentifiersAsync(ISsfDbOperations db, string table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        try
        {
            if (await ComparesIdentifiersExactlyAsync(db, table, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (SsfDbException ex)
        {
            throw new SsfDbException("Could not check Unicode support in " + table + ". " + ex.Message + " For character set errors see "
                + ExactSchemaLocations(await db.DatabaseProductNameAsync(CancellationToken.None).ConfigureAwait(false)) + ".", ex.SqlState, ex);
        }
        // the statements for this table, which the scripts hold for the default prefix
        string? database = await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> statements = ExactIdentifierStatements(table, database);
        throw new InvalidOperationException("The table " + table + " must compare ISSUER and " + IdColumn(table)
            + " exactly, including case, accents and trailing spaces. " + ((statements.Count == 0) ? "" : "Run: " + string.Join("; ", statements) + "; ")
            + "See " + ExactSchemaLocations(database) + ".");
    }

    /// <summary>
    /// Where the columns are as they have to be: in the schema of the database for Oracle Database
    /// and Microsoft SQL Server, in the scripts for MySQL and MariaDB for any other, where a
    /// collation is what makes a table compare inexactly.
    /// </summary>
    private static string ExactSchemaLocations(string? databaseProductName)
    {
        return (SsfDbDatabases.Of(databaseProductName) is SsfDbDatabase.Oracle or SsfDbDatabase.SqlServer)
            ? SchemaLocationOf(databaseProductName) : MySqlSchemaLocation + " or " + MariaDbSchemaLocation;
    }

    /// <summary>
    /// Inserts a temporary row to check how the database compares both keys. A <c>jti</c> is
    /// case-sensitive (RFC 7519, section 4.1.7). Accents, canonical equivalence, trailing spaces and
    /// zero-width spaces are checked as well. The probe includes a supplementary character to check
    /// that the columns can store it, including the error description.
    /// </summary>
    /// <param name="db">runs the probe</param>
    /// <param name="table">the name of a table of the stores</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>whether the database distinguishes the probe from every variant</returns>
    /// <exception cref="SsfDbException">if the probe cannot be stored or queried</exception>
    public static async ValueTask<bool> ComparesIdentifiersExactlyAsync(ISsfDbOperations db, string table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        string id = IdColumn(table);
        // as the stores write them: on Microsoft SQL Server with what makes trailing spaces count
        DbSsfIdentifiers identifiers = await DbSsfIdentifiers.OfAsync(db, cancellationToken).ConfigureAwait(false);
        // with an accent, written as one character, and a character outside of the Basic
        // Multilingual Plane, which utf8mb3 of MySQL and MariaDB does not keep
        string tail = "-\uD83D\uDD11-" + Guid.NewGuid();
        string probe = "easyssf-prob\u00e9" + tail;
        // the second differs in the case of letters of ASCII only, which is all some collations
        // ignore (NOCASE of SQLite), the third in the case of the accented letter only
        string[] others =
        [
            probe.ToUpperInvariant(), "EASYSSF-PROB\u00e9" + tail, "easyssf-prob\u00c9" + tail, "easyssf-probe" + tail, "easyssf-probe\u0301" + tail, probe + " ",
            "easyssf-\u200Bprob\u00e9" + tail,
        ];
        probe = identifiers.Stored(probe);
        others = [.. others.Select(identifiers.Stored)];
        await InsertProbeAsync(db, table, probe, cancellationToken).ConfigureAwait(false);
        try
        {
            string count = "SELECT COUNT(*) FROM " + table + " WHERE ";
            long found = (await db.QueryAsync(count + "ISSUER = ? AND " + id + " = ?", reader => DbSsfJtiDedupStore.Int64(reader, 0), [probe, probe],
                cancellationToken).ConfigureAwait(false))[0];
            if (found != 1)
            {
                throw new InvalidOperationException("Could not tell how the table " + table
                    + " of the easyssf receiver compares identifiers: the row inserted to find out is gone");
            }
            string @in = " IN (" + string.Join(", ", Enumerable.Repeat("?", others.Length)) + ")";
            object?[] arguments = [probe, .. others, .. others, probe];
            return (await db.QueryAsync(count + "(ISSUER = ? AND " + id + @in + ") OR (ISSUER" + @in + " AND " + id + " = ?)",
                reader => DbSsfJtiDedupStore.Int64(reader, 0), arguments, cancellationToken).ConfigureAwait(false))[0] == 0;
        }
        finally
        {
            // also when the caller gave up: the probe is no row of the store
            await db.UpdateAsync("DELETE FROM " + table + " WHERE ISSUER = ? AND " + id + " = ?", [probe, probe], CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask InsertProbeAsync(ISsfDbOperations db, string table, string probe, CancellationToken cancellationToken)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (table.EndsWith(ProcessedSet, StringComparison.Ordinal))
        {
            await db.UpdateAsync("INSERT INTO " + table + " (ISSUER, JTI, STATE, STATE_CHANGED_AT) VALUES (?, ?, 'PROCESSED', ?)", [probe, probe, now],
                cancellationToken).ConfigureAwait(false);
        }
        else if (table.EndsWith(Revocation, StringComparison.Ordinal))
        {
            await db.UpdateAsync("INSERT INTO " + table + " (KIND, ISSUER, ID, REVOKED_AT, EXPIRES_AT) VALUES ('PROBE', ?, ?, ?, ?)",
                [probe, probe, now, now + 60_000], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await db.UpdateAsync("INSERT INTO " + table + " (ISSUER, JTI, ERROR_CODE, ERROR_DESCRIPTION, RECORDED_AT) VALUES (?, ?, 'invalid_request', ?, ?)",
                [probe, probe, probe, now], cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsStoreTable(string? table)
    {
        return table is not null && (table.EndsWith(ProcessedSet, StringComparison.Ordinal) || table.EndsWith(Revocation, StringComparison.Ordinal)
            || table.EndsWith(PollAck, StringComparison.Ordinal));
    }

    /// <summary>
    /// The column that holds the identifier next to the issuer.
    /// </summary>
    private static string IdColumn(string? table)
    {
        if (!IsStoreTable(table))
        {
            throw new ArgumentException("Not a table of the easyssf receiver: " + table, nameof(table));
        }
        return table!.EndsWith(Revocation, StringComparison.Ordinal) ? "ID" : "JTI";
    }

    /// <summary>
    /// The upgrades whose column the existing table lacks.
    /// </summary>
    public static async ValueTask<IReadOnlyList<DbSsfSchemaUpgrade>> MissingUpgradesAsync(ISsfDbOperations db, string table,
            IReadOnlyList<DbSsfSchemaUpgrade> upgrades, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(upgrades);
        List<DbSsfSchemaUpgrade> missing = [];
        foreach (DbSsfSchemaUpgrade upgrade in upgrades)
        {
            if (!await ColumnExistsAsync(db, table, upgrade.Column, cancellationToken).ConfigureAwait(false))
            {
                missing.Add(upgrade);
            }
        }
        return missing;
    }

    /// <summary>
    /// The message that a table predates this release, with the statements to run.
    /// </summary>
    internal static string PredatesMessage(string table, IReadOnlyList<DbSsfSchemaUpgrade> missing)
    {
        return $"The table {table} of the easyssf receiver predates this release and lacks the column(s) ["
            + string.Join(", ", missing.Select(upgrade => upgrade.Column)) + "]. Run ["
            + string.Join(", ", missing.Select(upgrade => upgrade.Statement)) + "] or the migration scripts in " + MigrationLocation;
    }

    /// <summary>
    /// Splits a script (<see cref="SchemaSql"/>, a migration) into its statements: comments
    /// removed, separated at <c>;</c>, whitespace normalised.
    /// </summary>
    public static IReadOnlyList<string> Statements(string script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return DbSsfScripts.Statements(script);
    }

    private static async ValueTask<bool> ColumnExistsAsync(ISsfDbOperations db, string table, string column, CancellationToken cancellationToken)
    {
        try
        {
            await db.QueryAsync("SELECT " + column + " FROM " + table + " WHERE 1 = 0", reader => reader.GetValue(0), [], cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (SsfDbException)
        {
            return false;
        }
    }

    /// <summary>
    /// The most characters the columns <c>ISSUER</c>, <c>JTI</c> and <c>ID</c> keep.
    /// </summary>
    public const int MaxIdentifierLength = 255;

    /// <summary>
    /// Refuses an issuer, or what a poller is known by in its place, that the column
    /// <c>ISSUER</c> cannot keep, and says so: the database would refuse the row with an error that
    /// names neither the limit nor the table, or keep the start of it only, as MySQL does outside
    /// of its strict mode, which would be the issuer of another row.
    /// <para>
    /// PostgreSQL, MySQL, MariaDB and Oracle Database count a character outside of the Basic Multilingual Plane as
    /// one for a <c>VARCHAR</c>, which a .NET string has as two: an issuer of
    /// <see cref="MaxIdentifierLength"/> characters with such a character is kept by them and not
    /// refused. Any other database is taken to count as .NET does, and is asked which it is only
    /// for an issuer between the two counts.
    /// </para>
    /// <para>
    /// The message does not quote the issuer: for a poller it may be its poll endpoint, a URL that
    /// may hold a secret in its query, and the message is logged and kept as the last error of the
    /// poller. That is why an issuer is not left to a database to refuse either, whose error may
    /// quote the value.
    /// </para>
    /// <para>
    /// The stores ask this with every access and offer it as
    /// <c>RequireStorableIssuerAsync(issuer)</c>, which an integration calls when it starts.
    /// </para>
    /// </summary>
    /// <param name="db">says which database it is</param>
    /// <param name="issuer">the issuer of a transmitter, or the name or poll endpoint a poller keeps its acknowledgements under</param>
    /// <param name="table">the table it is to be kept in</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the issuer</returns>
    /// <exception cref="ArgumentException">if it has more than <see cref="MaxIdentifierLength"/> characters as the database counts them</exception>
    public static async ValueTask<string> RequireStorableIssuerAsync(ISsfDbOperations db, string issuer, string table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(issuer);
        if (issuer.Length <= MaxIdentifierLength)
        {
            return issuer;
        }
        int characters = issuer.EnumerateRunes().Count();
        if (characters <= MaxIdentifierLength)
        {
            string? database = await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false);
            if (SsfDbDatabases.Of(database) is SsfDbDatabase.PostgreSql or SsfDbDatabase.MySql or SsfDbDatabase.MariaDb or SsfDbDatabase.Oracle)
            {
                return issuer;
            }
        }
        throw new ArgumentException($"An issuer of {characters} characters"
            + ((characters != issuer.Length) ? $", {issuer.Length} as .NET counts them," : "")
            + $" cannot be kept in the table {table}, which keeps {MaxIdentifierLength}: a transmitter with such an issuer, or a poller that is known"
            + " by such a poll endpoint, cannot use the database stores of the receiver", nameof(issuer));
    }

    private static string ValidPrefix(string tablePrefix)
    {
        if (tablePrefix is null || !TablePrefix().IsMatch(tablePrefix))
        {
            throw new ArgumentException("The table prefix may only consist of letters, digits, '_' and '.'", nameof(tablePrefix));
        }
        return tablePrefix;
    }

    private static string Resource(string name)
    {
        using System.IO.Stream? stream = typeof(DbSsfSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("The resource " + name + " is missing from " + typeof(DbSsfSchema).Assembly.GetName().Name);
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex("^[A-Za-z0-9_.]*$")]
    private static partial Regex TablePrefix();

}

/// <summary>
/// A column a current table has and the statement that adds it to a table of an older release.
/// </summary>
/// <param name="Column">the name of the column</param>
/// <param name="Statement">the <c>ALTER TABLE</c> that adds it, with a default for the rows that exist</param>
public sealed record DbSsfSchemaUpgrade(string Column, string Statement);

/// <summary>
/// A migration script: the schema changes of one release.
/// </summary>
/// <param name="Name">the file name, <c>V&lt;release&gt;__&lt;topic&gt;.sql</c> as Flyway expects it</param>
/// <param name="Sql">the script, see <see cref="DbSsfSchema.Statements"/></param>
public sealed record DbSsfMigration(string Name, string Sql);
