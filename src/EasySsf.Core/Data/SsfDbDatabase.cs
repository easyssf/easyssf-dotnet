namespace EasySsf.Core.Data;

/// <summary>
/// The databases the stores have tables and statements for. The stores tell them apart by the
/// name of the product (<see cref="ISsfDbOperations.DatabaseProductNameAsync"/>), see
/// <see cref="SsfDbDatabases.ProductName"/>. A database that is compatible with one of them and
/// is known under a name of its own, or under none, is taken for that one with
/// <see cref="ISsfDbOperations.WithDatabase"/>.
/// </summary>
public enum SsfDbDatabase
{
    /// <summary>
    /// SQLite, the embedded database of the tests and of development.
    /// </summary>
    Sqlite,

    /// <summary>
    /// PostgreSQL, and what speaks its SQL.
    /// </summary>
    PostgreSql,

    /// <summary>
    /// MySQL 8.0 or newer.
    /// </summary>
    MySql,

    /// <summary>
    /// MariaDB, which does not know the collation the tables have on MySQL.
    /// </summary>
    MariaDb,

    /// <summary>
    /// Oracle Database.
    /// </summary>
    Oracle,

    /// <summary>
    /// Microsoft SQL Server, and Azure SQL.
    /// </summary>
    SqlServer,
}

/// <summary>
/// The names the databases of <see cref="SsfDbDatabase"/> are known by.
/// </summary>
public static class SsfDbDatabases
{
    /// <summary>
    /// The name of the product, as <see cref="ISsfDbOperations.DatabaseProductNameAsync"/> answers
    /// it and as the Java library reads it from a JDBC driver: <c>PostgreSQL</c>, <c>MySQL</c>,
    /// <c>MariaDB</c>, <c>SQLite</c>, <c>Microsoft SQL Server</c>, <c>Oracle</c>.
    /// </summary>
    public static string ProductName(this SsfDbDatabase database)
    {
        return database switch
        {
            SsfDbDatabase.Sqlite => "SQLite",
            SsfDbDatabase.PostgreSql => "PostgreSQL",
            SsfDbDatabase.MySql => "MySQL",
            SsfDbDatabase.MariaDb => "MariaDB",
            SsfDbDatabase.Oracle => "Oracle",
            SsfDbDatabase.SqlServer => "Microsoft SQL Server",
            _ => throw new ArgumentOutOfRangeException(nameof(database), database, "Not a database the stores know"),
        };
    }

    /// <summary>
    /// The database of a product name, in any case; <see langword="null"/> for a name of none of
    /// them, and for no name.
    /// </summary>
    public static SsfDbDatabase? Of(string? productName)
    {
        foreach (SsfDbDatabase database in Enum.GetValues<SsfDbDatabase>())
        {
            if (database.ProductName().Equals(productName, StringComparison.OrdinalIgnoreCase))
            {
                return database;
            }
        }
        return null;
    }
}

/// <summary>
/// The operations of another one under the name of a database that is given, see
/// <see cref="ISsfDbOperations.WithDatabase"/>.
/// </summary>
internal sealed class NamedSsfDbOperations(ISsfDbOperations operations, string databaseProductName) : ISsfDbOperations
{
    public ValueTask<int> UpdateAsync(string sql, object?[] args, CancellationToken cancellationToken = default)
    {
        return operations.UpdateAsync(sql, args, cancellationToken);
    }

    public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, int maxRows, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
            CancellationToken cancellationToken = default)
    {
        return operations.QueryAsync(sql, maxRows, mapper, args, cancellationToken);
    }

    public ValueTask<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> mapper, object?[] args,
            CancellationToken cancellationToken = default)
    {
        return operations.QueryAsync(sql, mapper, args, cancellationToken);
    }

    public ValueTask ExecuteAsync(string sql, CancellationToken cancellationToken = default)
    {
        return operations.ExecuteAsync(sql, cancellationToken);
    }

    public ValueTask<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
    {
        return operations.TableExistsAsync(table, cancellationToken);
    }

    public ValueTask<string?> DatabaseProductNameAsync(CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<string?>(databaseProductName);
    }

    public ISsfDbOperations WithDatabase(SsfDbDatabase? database)
    {
        // of the operations themselves, not a name over a name
        return operations.WithDatabase(database);
    }
}
