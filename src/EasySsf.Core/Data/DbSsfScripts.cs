using System.Globalization;
using System.Text.RegularExpressions;

namespace EasySsf.Core.Data;

/// <summary>
/// Reads the migrations of a schema from SQL scripts that are named as Flyway names them:
/// <c>V2__what_it_does.sql</c>, with a variant for a database where its SQL differs,
/// <c>V2__what_it_does.mysql.sql</c>. A script holds statements that end with a semicolon and
/// comments on lines of their own that start with <c>--</c>; no statement holds a semicolon.
/// <para>
/// A script that takes long says how long other nodes wait for it, see
/// <see cref="DbSsfVersionedMigration.Patience"/>, in a comment line with an ISO 8601 duration:
/// <c>-- patience: PT30M</c>.
/// </para>
/// </summary>
public static partial class DbSsfScripts
{
    private static readonly string[] KnownDatabases = ["oracle", "postgresql", "mariadb", "mysql", "sqlite", "h2"];

    /// <summary>
    /// Makes migrations of scripts.
    /// </summary>
    /// <param name="names">
    /// the migrations in their order, by the name of their script without the suffix:
    /// <c>V1__baseline</c>
    /// </param>
    /// <param name="databaseProductName">
    /// the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>, which
    /// chooses the variant of a script where there is one, see <see cref="Database"/>; may be
    /// <see langword="null"/>
    /// </param>
    /// <param name="reader">
    /// returns the text of a script by its file name (<c>V1__baseline.mysql.sql</c>) and
    /// <see langword="null"/> if there is none
    /// </param>
    /// <param name="statement">what becomes of each statement, to put a table prefix in for instance</param>
    /// <returns>
    /// the migrations: the number and the words of the name, and the statements of the variant for
    /// the database or else of the script for all
    /// </returns>
    /// <exception cref="ArgumentException">if a name is not one of a migration or a migration has no script</exception>
    public static IReadOnlyList<DbSsfVersionedMigration> Migrations(IEnumerable<string> names, string? databaseProductName, Func<string, string?> reader,
            Func<string, string> statement)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(statement);
        string database = Database(databaseProductName);
        List<DbSsfVersionedMigration> migrations = [];
        foreach (string name in names)
        {
            Match parts = MigrationName().Match(name);
            if (!parts.Success)
            {
                throw new ArgumentException("not the name of a migration: " + name, nameof(names));
            }
            // the script for this database, or the one for all
            string script = reader(name + "." + database + ".sql") ?? reader(name + ".sql")
                ?? throw new ArgumentException("the script is missing: " + name + ".sql", nameof(names));
            Match patience = PatienceLine().Match(script);
            migrations.Add(new DbSsfVersionedMigration(int.Parse(parts.Groups[1].Value, CultureInfo.InvariantCulture),
                parts.Groups[2].Value.Replace('_', ' '), Statements(script).Select(statement),
                patience.Success ? Duration(patience.Groups[1].Value) : null));
        }
        return migrations;
    }

    /// <summary>
    /// The name the variant of a script carries for a database.
    /// </summary>
    /// <param name="databaseProductName">
    /// the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be
    /// <see langword="null"/>
    /// </param>
    /// <returns>
    /// <c>postgresql</c>, <c>mysql</c>, <c>mariadb</c>, <c>sqlite</c>, <c>oracle</c>,
    /// <c>sqlserver</c> or <c>h2</c>; <c>unknown</c> for any other
    /// </returns>
    public static string Database(string? databaseProductName)
    {
        string name = databaseProductName?.ToLowerInvariant() ?? "";
        if (name.Contains("sql server", StringComparison.Ordinal))
        {
            return "sqlserver";
        }
        foreach (string known in KnownDatabases)
        {
            if (name.Contains(known, StringComparison.Ordinal))
            {
                return known;
            }
        }
        return "unknown";
    }

    /// <summary>
    /// Gives the names in a statement of a script the prefix of an installation. A script names
    /// everything with the default prefix; a prefix may carry a schema (<c>ssf.EASYSSF_</c>), which
    /// a table takes and the name of a constraint or an index does not: PostgreSQL and others refuse
    /// a qualified name there, and an index is in the schema of its table anyway. Such a name gets
    /// the prefix with <c>_</c> in place of the dot, which keeps it apart from the same name in
    /// another schema where the database wants that.
    /// </summary>
    /// <param name="statement">a statement of a script</param>
    /// <param name="defaultPrefix">the prefix the script names its tables with</param>
    /// <param name="tablePrefix">the prefix of the installation</param>
    public static string Prefixed(string statement, string defaultPrefix, string tablePrefix)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultPrefix);
        ArgumentNullException.ThrowIfNull(tablePrefix);
        string namePrefix = tablePrefix.Replace('.', '_');
        Regex names = new(@"(\b(?:CONSTRAINT|INDEX)(?:\s+IF\s+(?:NOT\s+)?EXISTS)?\s+)?" + Regex.Escape(defaultPrefix),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return names.Replace(statement, match => match.Groups[1].Success ? match.Groups[1].Value + namePrefix : tablePrefix);
    }

    /// <summary>
    /// Reads an ISO 8601 duration of days, hours, minutes and seconds: <c>PT30M</c>, <c>P1DT12H</c>.
    /// </summary>
    private static TimeSpan Duration(string text)
    {
        Match parts = IsoDuration().Match(text);
        if (!parts.Success || text.Length < 3)
        {
            throw new ArgumentException("not a duration of days, hours, minutes and seconds (PT30M): " + text);
        }
        return new TimeSpan(Number(parts.Groups[1]), Number(parts.Groups[2]), Number(parts.Groups[3]), Number(parts.Groups[4]));
    }

    private static int Number(Group group)
    {
        return group.Success ? int.Parse(group.Value, CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>
    /// Splits a script into its statements: comments removed, separated at <c>;</c>, whitespace
    /// normalised.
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

    /// <summary>
    /// The prefix of the table names of an installation, if it is one: letters, digits, <c>_</c>
    /// and <c>.</c>, as it becomes part of every statement.
    /// </summary>
    /// <exception cref="ArgumentException">if the prefix is anything else</exception>
    public static string ValidTablePrefix(string tablePrefix)
    {
        if (tablePrefix is null || !TablePrefix().IsMatch(tablePrefix))
        {
            throw new ArgumentException("The table prefix may only consist of letters, digits, '_' and '.'", nameof(tablePrefix));
        }
        return tablePrefix;
    }

    /// <summary>
    /// The name of the table the versions of the schema are noted in, by component, which a
    /// receiver and a transmitter in one database share.
    /// </summary>
    public static string SchemaVersionTable(string tablePrefix)
    {
        return ValidTablePrefix(tablePrefix) + "SCHEMA_VERSION";
    }

    [GeneratedRegex("^[A-Za-z0-9_.]*$")]
    private static partial Regex TablePrefix();

    [GeneratedRegex("^--.*$", RegexOptions.Multiline)]
    private static partial Regex CommentLine();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$")]
    private static partial Regex IsoDuration();

    [GeneratedRegex(@"^--\s*patience:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex PatienceLine();

    [GeneratedRegex(@"^V(\d+)__(\w+)$")]
    private static partial Regex MigrationName();
}
