using EasySsf.Core.Data;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// The tables of the database stores of the transmitter: the outbox, the streams and their
/// subjects, as <c>schema.sql</c> of this assembly has them, which is the script of
/// <c>easyssf-transmitter-jdbc</c> of the Java library. The schema has versions, numbered scripts
/// under <c>migration/</c>, which <see cref="MigrateAsync"/> applies and notes in the version table
/// of <see cref="DbSsfMigrator"/> as the component <c>transmitter</c>; a receiver in the same
/// database keeps its versions there as <c>receiver</c>. In the project the scripts are in the
/// folder <c>schema/</c>; in the assembly a script is known without it, see <see cref="Resource"/>.
/// </summary>
public static class DbSsfTransmitterSchema
{
    /// <summary>
    /// The default prefix of the table names.
    /// </summary>
    public const string DefaultTablePrefix = "EASYSSF_";

    private static readonly string[] MigrationNames = ["V1__baseline", "V2__stream_generation", "V3__outbox_settled_index", "V4__outbox_issuer_index"];

    /// <summary>
    /// The statements that create the tables of this release in a database that is new, with the
    /// default table prefix: <c>schema.sql</c>.
    /// </summary>
    public static string SchemaSql => Resource("schema.sql") ?? throw new InvalidOperationException("schema.sql is missing from the assembly");

    /// <summary>
    /// A script of this assembly: <c>schema.sql</c>, <c>schema-oracle.sql</c>,
    /// <c>migration/V1__baseline.sql</c>.
    /// </summary>
    /// <returns>the script, <see langword="null"/> if there is none of that name</returns>
    public static string? Resource(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        using System.IO.Stream? stream = typeof(DbSsfTransmitterSchema).Assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return null;
        }
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The migrations of the schema, oldest first: version 1 is the tables as they were when the
    /// schema got its versions, version 2 the generation of a stream.
    /// </summary>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="databaseProductName">the name of the database, which chooses the script where they differ; may be <see langword="null"/></param>
    public static IReadOnlyList<DbSsfVersionedMigration> Migrations(string tablePrefix, string? databaseProductName)
    {
        // refuses a prefix that is no part of a name
        _ = DbSsfScripts.SchemaVersionTable(tablePrefix);
        return DbSsfScripts.Migrations(MigrationNames, databaseProductName, name => Resource("migration/" + name),
            statement => DbSsfScripts.Prefixed(statement, DefaultTablePrefix, tablePrefix));
    }

    /// <summary>
    /// Brings the tables to the schema of this release: creates them in a database that is new and
    /// applies the migrations a database has not seen. Safe to call from every node on every start;
    /// of several that call it at once, one does the work.
    /// </summary>
    /// <returns>the migrations that were applied by this call</returns>
    /// <exception cref="SsfDbException">if a migration fails or one that was started has not finished</exception>
    public static async ValueTask<IReadOnlyList<DbSsfVersionedMigration>> MigrateAsync(ISsfDbOperations db, string tablePrefix = DefaultTablePrefix,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        DbSsfMigrator migrator = new(db, DbSsfScripts.SchemaVersionTable(tablePrefix), DbSsfMigrator.Transmitter);
        return await migrator.MigrateAsync(Migrations(tablePrefix, await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false)), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Whether tables this library versioned are where this release needs them, without changing
    /// anything: for an installation that may not change its tables.
    /// </summary>
    /// <returns>what is wrong, <see langword="null"/> if nothing is</returns>
    public static ValueTask<string?> MismatchAsync(ISsfDbOperations db, string tablePrefix = DefaultTablePrefix, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return new DbSsfMigrator(db, DbSsfScripts.SchemaVersionTable(tablePrefix), DbSsfMigrator.Transmitter).MismatchAsync(Migrations(tablePrefix, null), cancellationToken);
    }

    internal static string Table(string tablePrefix, string name)
    {
        // the version table's name is checked there, and with it the prefix
        string versionTable = DbSsfScripts.SchemaVersionTable(tablePrefix);
        return versionTable[..^"SCHEMA_VERSION".Length] + name;
    }
}
