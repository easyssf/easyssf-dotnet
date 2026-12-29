using System.Text.RegularExpressions;

namespace EasySsf.Receiver.Data;

/// <summary>
/// The tables of the database stores. The same statements, with the default table prefix, are in
/// <c>schema.sql</c> of this assembly (<see cref="SchemaSql"/>) to create the tables with a
/// migration tool, and the changes release by release are in <see cref="Migrations"/>. The tables
/// are those of the Java library easyssf: an application of either can share them.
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
    /// What the rows of the receiver are marked with in the version table.
    /// </summary>
    public const string Component = DbSsfMigrator.Receiver;

    /// <summary>
    /// The migrations in their order, by the name of their script without the suffix. A new one is
    /// added at the end and never changed after its release.
    /// </summary>
    private static readonly string[] VersionedMigrationNames = ["V1__baseline"];

    private static readonly string[] MigrationNames =
    [
        "V0_1_0__processed_sets_and_revocations.sql",
        "V0_3_0__dedup_state_and_poll_acks.sql",
        "V0_4_0__state_changed_at.sql",
    ];

    private static readonly Lazy<string> Schema = new(() => Resource("schema.sql"));

    private static readonly Lazy<IReadOnlyList<DbSsfMigration>> MigrationScripts = new(() =>
        MigrationNames.Select(name => new DbSsfMigration(name, Resource("migration/" + name))).ToArray());

    /// <summary>
    /// The statements that create the tables of this release, with the default table prefix, as a
    /// script: <c>schema.sql</c>.
    /// </summary>
    public static string SchemaSql => Schema.Value;

    /// <summary>
    /// The migration scripts of the releases before the schema had versions, oldest first: they
    /// lead from the first release to the baseline, version 1 of <see cref="VersionedMigrations"/>.
    /// An installation of such a release runs those it has not run yet, or leaves it to
    /// <see cref="MigrateAsync"/>.
    /// </summary>
    public static IReadOnlyList<DbSsfMigration> Migrations => MigrationScripts.Value;

    /// <summary>
    /// The names of the numbered migration scripts in their order, without the suffix:
    /// <c>V1__baseline</c>. <see cref="MigrationScript"/> returns the text of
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
        return ValidPrefix(tablePrefix) + "SCHEMA_VERSION";
    }

    /// <summary>
    /// The migrations of this release in their order, read from the numbered scripts.
    /// <list type="number">
    /// <item><description>The tables as release 0.9.0 has them.</description></item>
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
    /// does. What came after that is applied as for any other database.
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
            await PrepareTableAsync(db, ProcessedSetTable(tablePrefix), CreateProcessedSetTable(tablePrefix), ProcessedSetUpgrades(tablePrefix), true,
                null, cancellation).ConfigureAwait(false);
            await PrepareTableAsync(db, RevocationTable(tablePrefix), CreateRevocationTable(tablePrefix), true, null, cancellation).ConfigureAwait(false);
            await PrepareTableAsync(db, PollAckTable(tablePrefix), CreatePollAckTable(tablePrefix), true, null, cancellation).ConfigureAwait(false);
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
        return ValidPrefix(tablePrefix) + "PROCESSED_SET";
    }

    /// <summary>
    /// The name of the table of the <see cref="DbSsfTokenRevocationStore"/>.
    /// </summary>
    public static string RevocationTable(string tablePrefix)
    {
        return ValidPrefix(tablePrefix) + "REVOCATION";
    }

    /// <summary>
    /// The name of the table of the <see cref="DbSsfPollAckStore"/>.
    /// </summary>
    public static string PollAckTable(string tablePrefix)
    {
        return ValidPrefix(tablePrefix) + "POLL_ACK";
    }

    /// <summary>
    /// The statements that create the table of the <see cref="DbSsfJtiDedupStore"/>.
    /// </summary>
    public static IReadOnlyList<string> CreateProcessedSetTable(string tablePrefix)
    {
        string table = ProcessedSetTable(tablePrefix);
        string name = table.Replace('.', '_');
        return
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
        ];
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
        string table = RevocationTable(tablePrefix);
        string name = table.Replace('.', '_');
        return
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
        ];
    }

    /// <summary>
    /// The statements that create the table of the <see cref="DbSsfPollAckStore"/>.
    /// </summary>
    public static IReadOnlyList<string> CreatePollAckTable(string tablePrefix)
    {
        string table = PollAckTable(tablePrefix);
        string name = table.Replace('.', '_');
        return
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
        ];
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
    /// Makes sure a table exists and has the columns of this release.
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
                    + SchemaLocation + orElse + ".");
            }
            foreach (string statement in createStatements)
            {
                await db.ExecuteAsync(statement, cancellationToken).ConfigureAwait(false);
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
        return CommentLine().Replace(script, "")
            .Split(';')
            .Select(statement => Whitespace().Replace(statement, " ").Trim())
            .Where(statement => statement.Length > 0)
            .ToArray();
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

    [GeneratedRegex("^--.*$", RegexOptions.Multiline)]
    private static partial Regex CommentLine();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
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
