using EasySsf.Core.Data;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// The migrations read from scripts that are named as Flyway names them.
/// </summary>
public sealed class DbSsfScriptsTests
{
    private static readonly Dictionary<string, string> Scripts = new(StringComparer.Ordinal)
    {
        ["V1__baseline.sql"] = "-- the tables\nCREATE TABLE X_A (ID INT);\n\nCREATE INDEX X_A_ID\n    ON X_A (ID);\n",
        ["V2__larger_text.sql"] = "-- nothing to do here\n",
        ["V2__larger_text.mysql.sql"] = "-- patience: PT30M\nALTER TABLE X_A MODIFY ID BIGINT;\n",
    };

    private static IReadOnlyList<DbSsfVersionedMigration> Migrations(string? database)
    {
        return DbSsfScripts.Migrations(["V1__baseline", "V2__larger_text"], database, Scripts.GetValueOrDefault,
            statement => statement.Replace("X_", "MY_"));
    }

    [Fact]
    public void NameThatIsNotOneOfAMigrationIsRefused()
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => DbSsfScripts.Migrations(["baseline"], null, Scripts.GetValueOrDefault, s => s));
        Assert.Contains("baseline", ex.Message);
    }

    [Fact]
    public void MigrationWithoutAScriptIsRefused()
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => DbSsfScripts.Migrations(["V3__missing"], null, Scripts.GetValueOrDefault, s => s));
        Assert.Contains("V3__missing.sql", ex.Message);
    }

    [Fact]
    public void PatienceThatIsNoDurationIsRefused()
    {
        Dictionary<string, string> scripts = new() { ["V1__slow.sql"] = "-- patience: soon\nCREATE TABLE X_A (ID INT);\n" };
        ArgumentException ex = Assert.Throws<ArgumentException>(() => DbSsfScripts.Migrations(["V1__slow"], null, scripts.GetValueOrDefault, s => s));
        Assert.Contains("soon", ex.Message);
    }

    [Fact]
    public void ScriptsBecomeMigrationsWithTheirNumberWordsAndStatements()
    {
        IReadOnlyList<DbSsfVersionedMigration> migrations = Migrations("PostgreSQL");
        Assert.Equal([1, 2], migrations.Select(migration => migration.Version));
        Assert.Equal(["baseline", "larger text"], migrations.Select(migration => migration.Description));
        // statements are on one line here, see DbSsfSchema.Statements
        Assert.Equal(["CREATE TABLE MY_A (ID INT)", "CREATE INDEX MY_A_ID ON MY_A (ID)"], migrations[0].Statements);
        Assert.Empty(migrations[1].Statements);
        Assert.Null(migrations[0].Patience);
    }

    [Fact]
    public void VariantOfADatabaseTakesThePlaceOfTheScriptForAllAndSaysHowLongItTakes()
    {
        DbSsfVersionedMigration larger = Migrations("MySQL")[1];
        Assert.Equal(["ALTER TABLE MY_A MODIFY ID BIGINT"], larger.Statements);
        Assert.Equal(TimeSpan.FromMinutes(30), larger.Patience);
        // and no other database takes it
        Assert.Empty(Migrations("MariaDB")[1].Statements);
        Assert.Empty(Migrations(null)[1].Statements);
    }

    [Fact]
    public void SchemaOfAPrefixQualifiesTablesAndNotTheNamesOfConstraintsAndIndexes()
    {
        const string table = "CREATE TABLE EASYSSF_A (ID INT, CONSTRAINT EASYSSF_A_PK PRIMARY KEY (ID))";
        // PostgreSQL refuses a qualified name for either
        Assert.Equal("CREATE TABLE ssf.APP_A (ID INT, CONSTRAINT ssf_APP_A_PK PRIMARY KEY (ID))", DbSsfScripts.Prefixed(table, "EASYSSF_", "ssf.APP_"));
        Assert.Equal("create unique index if not exists ssf_EASYSSF_A_IX1 on ssf.EASYSSF_A (ID)",
            DbSsfScripts.Prefixed("create unique index if not exists EASYSSF_A_IX1 on EASYSSF_A (ID)", "EASYSSF_", "ssf.EASYSSF_"));
        Assert.Equal("ALTER TABLE ssf.EASYSSF_A ADD CONSTRAINT ssf_EASYSSF_A_UK UNIQUE (ID)",
            DbSsfScripts.Prefixed("ALTER TABLE EASYSSF_A ADD CONSTRAINT EASYSSF_A_UK UNIQUE (ID)", "EASYSSF_", "ssf.EASYSSF_"));
        // a prefix without a schema is the prefix of every name, as it was
        Assert.Equal("CREATE TABLE APP_A (ID INT, CONSTRAINT APP_A_PK PRIMARY KEY (ID))", DbSsfScripts.Prefixed(table, "EASYSSF_", "APP_"));
        Assert.Equal(table, DbSsfScripts.Prefixed(table, "EASYSSF_", "EASYSSF_"));
    }

    [Fact]
    public void DatabaseIsNamedAsTheVariantsOfScriptsAre()
    {
        Assert.Equal("sqlserver", DbSsfScripts.Database("Microsoft SQL Server"));
        Assert.Equal("oracle", DbSsfScripts.Database("Oracle"));
        Assert.Equal("postgresql", DbSsfScripts.Database("PostgreSQL"));
        Assert.Equal("mariadb", DbSsfScripts.Database("MariaDB"));
        Assert.Equal("mysql", DbSsfScripts.Database("MySQL"));
        Assert.Equal("sqlite", DbSsfScripts.Database("SQLite"));
        Assert.Equal("h2", DbSsfScripts.Database("H2"));
        Assert.Equal("unknown", DbSsfScripts.Database("DB2"));
        Assert.Equal("unknown", DbSsfScripts.Database(null));
    }
}
