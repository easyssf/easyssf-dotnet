using System.Diagnostics;
using System.Text.RegularExpressions;

namespace EasySsf.Core.Data;

/// <summary>
/// A step from one version of a schema to the next.
/// </summary>
public sealed record DbSsfVersionedMigration
{
    /// <param name="version">its number, 1 for the first</param>
    /// <param name="description">a few words on what it does</param>
    /// <param name="statements">what it runs, in this order; none if <see langword="null"/></param>
    /// <param name="patience">how long another node waits for it, <see langword="null"/> for the patience of the migrator</param>
    public DbSsfVersionedMigration(int version, string description, IEnumerable<string>? statements, TimeSpan? patience = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (patience is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero, nameof(patience));
        }
        Version = version;
        Description = description;
        Statements = (statements is null) ? [] : Array.AsReadOnly(statements.ToArray());
        Patience = patience;
    }

    /// <summary>
    /// Its number, 1 for the first.
    /// </summary>
    public int Version { get; }

    /// <summary>
    /// A few words on what it does, kept in the version table.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// What it runs, in this order.
    /// </summary>
    public IReadOnlyList<string> Statements { get; }

    /// <summary>
    /// How long a node waits for another one that applies this migration, <see langword="null"/>
    /// for the patience of the migrator.
    /// </summary>
    public TimeSpan? Patience { get; }

    /// <summary>
    /// Migrations are the same if they have the same number, words, statements and patience.
    /// </summary>
    public bool Equals(DbSsfVersionedMigration? other)
    {
        return other is not null && Version == other.Version && Description == other.Description && Patience == other.Patience
            && Statements.SequenceEqual(other.Statements, StringComparer.Ordinal);
    }

    /// <summary>
    /// A hash of the number and the words.
    /// </summary>
    public override int GetHashCode()
    {
        return HashCode.Combine(Version, Description);
    }
}

/// <summary>
/// Brings the tables of a set of stores to the schema their release needs, one numbered migration
/// after the other, and remembers in a version table which ones ran. The table is shared: each row
/// names the component its migration belongs to, and a migrator is one component's. The Java
/// library easyssf keeps the same table, so that an application of either finds what the other
/// applied. A slim stand-in for a migration tool, for an application that has none: one that has
/// runs the same scripts with its tool and leaves this aside.
/// <para>
/// A migration is a number, a few words and its statements: a new table or column, another type for
/// a column, an index. Migrations are applied in the order of their numbers, each once. Of several
/// nodes that start at the same time one applies a migration and the others wait for it: the node
/// that writes the row of a version first is the one. A node therefore decides nothing by the
/// tables it finds before it has that row, see the applier of
/// <see cref="MigrateAsync(IEnumerable{DbSsfVersionedMigration}, Func{DbSsfVersionedMigration, CancellationToken, ValueTask{bool}}, CancellationToken)"/>.
/// </para>
/// <para>
/// Most databases do not undo the statements of a schema change when a later one fails. So a
/// migration that fails stays noted as started and not finished, and every later start refuses with
/// its number, until somebody has looked at the tables, finished or undone what it did, and removed
/// its row from the version table.
/// </para>
/// </summary>
public sealed partial class DbSsfMigrator
{
    /// <summary>
    /// The component of what a receiver and a transmitter share.
    /// </summary>
    public const string Common = "common";

    /// <summary>
    /// The component of the stores of a receiver.
    /// </summary>
    public const string Receiver = "receiver";

    /// <summary>
    /// The component of the stores of a transmitter.
    /// </summary>
    public const string Transmitter = "transmitter";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly ISsfDbOperations _db;

    private readonly string _versionTable;

    private readonly string _component;

    private readonly TimeProvider _timeProvider;

    private TimeSpan _patience = TimeSpan.FromMinutes(2);

    /// <param name="db">runs the statements</param>
    /// <param name="versionTable">
    /// the name of the table that says which migrations ran; created when it is missing. Several
    /// sets of stores in one database share it
    /// </param>
    /// <param name="component">
    /// whose migrations these are, in lower case: <see cref="Receiver"/>, <see cref="Transmitter"/>
    /// or <see cref="Common"/>. Each has version numbers of its own, and a migrator sees and writes
    /// the rows of its component only, so that a receiver and a transmitter in one database do not
    /// take the migrations of the other for theirs
    /// </param>
    /// <param name="timeProvider">the clock of the times noted in the table, the system clock if <see langword="null"/></param>
    public DbSsfMigrator(ISsfDbOperations db, string versionTable, string component, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (versionTable is null || !TableName().IsMatch(versionTable))
        {
            throw new ArgumentException("versionTable may only consist of letters, digits, '_' and '.'", nameof(versionTable));
        }
        if (component is null || !ComponentName().IsMatch(component))
        {
            throw new ArgumentException("component has to be up to 32 lower-case letters, digits and underscores, starting with a letter",
                nameof(component));
        }
        _db = db;
        _versionTable = versionTable;
        _component = component;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// How long to wait for a migration another node has started, 2 minutes by default. After that
    /// the migration counts as failed. A migration that is known to take longer says so itself, see
    /// <see cref="DbSsfVersionedMigration.Patience"/>.
    /// </summary>
    public TimeSpan Patience
    {
        get => _patience;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _patience = value;
        }
    }

    /// <summary>
    /// The version the schema is at: the highest migration that finished.
    /// </summary>
    /// <returns>the version, <see langword="null"/> if no migration finished or there is no version table</returns>
    public async ValueTask<int?> VersionAsync(CancellationToken cancellationToken = default)
    {
        if (!await _db.TableExistsAsync(_versionTable, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        SortedDictionary<int, long?> rows = await RowsAsync(cancellationToken).ConfigureAwait(false);
        int? version = null;
        foreach ((int number, long? finishedAt) in rows)
        {
            if (finishedAt is not null)
            {
                version = number;
            }
        }
        return version;
    }

    /// <summary>
    /// Whether the version table has a row of this component, finished or not. Without one the
    /// tables of the component are new, or older than their versions, or kept by other means.
    /// </summary>
    public async ValueTask<bool> StartedAsync(CancellationToken cancellationToken = default)
    {
        return await _db.TableExistsAsync(_versionTable, cancellationToken).ConfigureAwait(false)
            && (await RowsAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    /// <summary>
    /// Says whether the schema is where the given migrations bring it, without changing anything:
    /// for an application that changes its schema by other means and wants to know at startup that
    /// it did.
    /// </summary>
    /// <param name="migrations">the migrations of the release</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>what is wrong, in a sentence; <see langword="null"/> if nothing is</returns>
    public async ValueTask<string?> MismatchAsync(IEnumerable<DbSsfVersionedMigration> migrations, CancellationToken cancellationToken = default)
    {
        List<DbSsfVersionedMigration> ordered = Ordered(migrations);
        if (!await _db.TableExistsAsync(_versionTable, cancellationToken).ConfigureAwait(false))
        {
            return "there is no table " + _versionTable;
        }
        SortedDictionary<int, long?> rows = await RowsAsync(cancellationToken).ConfigureAwait(false);
        foreach (DbSsfVersionedMigration migration in ordered)
        {
            if (!rows.TryGetValue(migration.Version, out long? finishedAt))
            {
                return "migration " + Name(migration) + " was not applied";
            }
            if (finishedAt is null)
            {
                return "migration " + Name(migration) + " was started and did not finish";
            }
        }
        return null;
    }

    /// <summary>
    /// Notes migrations as applied without running them: for tables that were created before there
    /// was a version table, or by a script that brings a schema to that version at once. A version
    /// that is noted already is left as it is.
    /// </summary>
    /// <param name="migrations">the migrations the tables are at</param>
    /// <param name="cancellationToken">cancels the call</param>
    public async ValueTask BaselineAsync(IEnumerable<DbSsfVersionedMigration> migrations, CancellationToken cancellationToken = default)
    {
        List<DbSsfVersionedMigration> ordered = Ordered(migrations);
        await CreateVersionTableAsync(cancellationToken).ConfigureAwait(false);
        SortedDictionary<int, long?> rows = await RowsAsync(cancellationToken).ConfigureAwait(false);
        foreach (DbSsfVersionedMigration migration in ordered)
        {
            if (rows.ContainsKey(migration.Version))
            {
                continue;
            }
            long now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            try
            {
                await _db.UpdateAsync("INSERT INTO " + _versionTable + " (COMPONENT, VERSION, DESCRIPTION, STARTED_AT, FINISHED_AT) VALUES (?, ?, ?, ?, ?)",
                    [_component, migration.Version, Description(migration), now, now], cancellationToken).ConfigureAwait(false);
            }
            catch (SsfDbDuplicateKeyException)
            {
                // another node noted it
            }
        }
    }

    /// <summary>
    /// Applies the migrations that have not run yet, in the order of their versions.
    /// </summary>
    /// <param name="migrations">all migrations of the release; the ones that ran are passed over</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the migrations this call applied</returns>
    /// <exception cref="SsfDbException">
    /// if a migration fails, or one that was started earlier or elsewhere has not finished: nothing
    /// after it is applied
    /// </exception>
    public ValueTask<IReadOnlyList<DbSsfVersionedMigration>> MigrateAsync(IEnumerable<DbSsfVersionedMigration> migrations,
            CancellationToken cancellationToken = default)
    {
        return MigrateAsync(migrations, (_, _) => ValueTask.FromResult(false), cancellationToken);
    }

    /// <summary>
    /// Applies the migrations that have not run yet, in the order of their versions, each by the
    /// given applier or, where that declines, by its statements.
    /// <para>
    /// What depends on the state of the database belongs into the applier and not before this call:
    /// several nodes that look at a database at the same time see the tables one of them is just
    /// creating.
    /// </para>
    /// </summary>
    /// <param name="migrations">all migrations of the release; the ones that ran are passed over</param>
    /// <param name="applier">
    /// brings the schema to a migration in another way than by its statements, where the state of
    /// the database asks for it: tables that are there from a release before the schema had
    /// versions, for example. Called by the node that applies the migration and by no other, after
    /// it noted the migration as started: what it finds in the database is not changed by another
    /// node meanwhile. Returns whether the schema is where the migration leaves it now;
    /// <see langword="false"/> to have the statements of the migration run
    /// </param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the migrations whose statements this call ran; not the ones the applier found the schema at</returns>
    /// <exception cref="SsfDbException">
    /// if a migration fails, or one that was started earlier or elsewhere has not finished: nothing
    /// after it is applied
    /// </exception>
    public async ValueTask<IReadOnlyList<DbSsfVersionedMigration>> MigrateAsync(IEnumerable<DbSsfVersionedMigration> migrations,
            Func<DbSsfVersionedMigration, CancellationToken, ValueTask<bool>> applier, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applier);
        List<DbSsfVersionedMigration> ordered = Ordered(migrations);
        await CreateVersionTableAsync(cancellationToken).ConfigureAwait(false);
        List<DbSsfVersionedMigration> applied = [];
        foreach (DbSsfVersionedMigration migration in ordered)
        {
            SortedDictionary<int, long?> rows = await RowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.TryGetValue(migration.Version, out long? finishedAt))
            {
                if (finishedAt is null)
                {
                    await AwaitFinishedAsync(migration, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }
            if (!await ClaimAsync(migration, cancellationToken).ConfigureAwait(false))
            {
                // another node was faster
                await AwaitFinishedAsync(migration, cancellationToken).ConfigureAwait(false);
                continue;
            }
            bool there;
            try
            {
                there = await applier(migration, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SsfDbException("Migration " + Name(migration) + " failed: " + ex.Message + ". " + Repair(migration),
                    (ex as SsfDbException)?.SqlState, ex);
            }
            foreach (string statement in there ? [] : migration.Statements)
            {
                try
                {
                    await _db.ExecuteAsync(statement, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new SsfDbException("Migration " + Name(migration) + " failed at: " + FirstLine(statement) + ". " + Repair(migration),
                        (ex as SsfDbException)?.SqlState, ex);
                }
            }
            await _db.UpdateAsync("UPDATE " + _versionTable + " SET FINISHED_AT = ? WHERE COMPONENT = ? AND VERSION = ?",
                [_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), _component, migration.Version], cancellationToken).ConfigureAwait(false);
            if (!there)
            {
                applied.Add(migration);
            }
        }
        return applied;
    }

    private async ValueTask<bool> ClaimAsync(DbSsfVersionedMigration migration, CancellationToken cancellationToken)
    {
        try
        {
            return await _db.UpdateAsync("INSERT INTO " + _versionTable + " (COMPONENT, VERSION, DESCRIPTION, STARTED_AT) VALUES (?, ?, ?, ?)",
                [_component, migration.Version, Description(migration), _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()], cancellationToken)
                .ConfigureAwait(false) == 1;
        }
        catch (SsfDbDuplicateKeyException)
        {
            return false;
        }
    }

    private async ValueTask AwaitFinishedAsync(DbSsfVersionedMigration migration, CancellationToken cancellationToken)
    {
        // real time: another node is waited for, which no clock of a test moves
        TimeSpan patience = migration.Patience ?? _patience;
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            SortedDictionary<int, long?> rows = await RowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.TryGetValue(migration.Version, out long? finishedAt) && finishedAt is not null)
            {
                return;
            }
            if (Stopwatch.GetElapsedTime(started) >= patience)
            {
                throw new SsfDbException("Migration " + Name(migration) + " was started and did not finish. " + Repair(migration), null, null);
            }
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private string Repair(DbSsfVersionedMigration migration)
    {
        return "Look at what it left behind, finish or undo it, and remove the row of version " + migration.Version + " of the component '"
            + _component + "' from " + _versionTable + " to have it applied again, or set its FINISHED_AT if the schema is as the migration leaves it";
    }

    /// <summary>
    /// The versions that were started, each with when it finished or <see langword="null"/>.
    /// </summary>
    private async ValueTask<SortedDictionary<int, long?>> RowsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<KeyValuePair<int, long?>> read = await _db.QueryAsync("SELECT VERSION, FINISHED_AT FROM " + _versionTable + " WHERE COMPONENT = ?",
            reader => new KeyValuePair<int, long?>((int)Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(1) ? null : Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture)),
            [_component], cancellationToken).ConfigureAwait(false);
        SortedDictionary<int, long?> rows = [];
        foreach ((int version, long? finishedAt) in read)
        {
            rows[version] = finishedAt;
        }
        return rows;
    }

    private async ValueTask CreateVersionTableAsync(CancellationToken cancellationToken)
    {
        if (await _db.TableExistsAsync(_versionTable, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        string name = (await _db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false))?.ToLowerInvariant() ?? "";
        // the two types the databases do not share a name for
        string time = name.Contains("oracle", StringComparison.Ordinal) ? "NUMBER(19)" : "BIGINT";
        string text = name.Contains("oracle", StringComparison.Ordinal) ? "VARCHAR2(255 CHAR)"
            : name.Contains("sql server", StringComparison.Ordinal) ? "NVARCHAR(255)" : "VARCHAR(255)";
        try
        {
            await _db.ExecuteAsync("CREATE TABLE " + _versionTable + " (COMPONENT VARCHAR(32) NOT NULL, VERSION INTEGER NOT NULL, DESCRIPTION " + text
                + " NOT NULL, STARTED_AT " + time + " NOT NULL, FINISHED_AT " + time + ", CONSTRAINT " + _versionTable.Replace('.', '_')
                + "_PK PRIMARY KEY (COMPONENT, VERSION))", cancellationToken).ConfigureAwait(false);
        }
        catch (SsfDbException)
        {
            // another node created it at the same moment
            if (!await _db.TableExistsAsync(_versionTable, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    private static List<DbSsfVersionedMigration> Ordered(IEnumerable<DbSsfVersionedMigration> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        List<DbSsfVersionedMigration> ordered = migrations.OrderBy(migration => migration.Version).ToList();
        for (int index = 1; index < ordered.Count; index++)
        {
            if (ordered[index].Version == ordered[index - 1].Version)
            {
                throw new ArgumentException("two migrations have the version " + ordered[index].Version, nameof(migrations));
            }
        }
        return ordered;
    }

    private string Name(DbSsfVersionedMigration migration)
    {
        return migration.Version + " of '" + _component + "' (" + migration.Description + ")";
    }

    private static string Description(DbSsfVersionedMigration migration)
    {
        string description = migration.Description;
        return (description.Length > 255) ? description[..255] : description;
    }

    private static string FirstLine(string statement)
    {
        string line = statement.Trim().Split('\n', 2)[0].TrimEnd();
        return (line.Length > 120) ? line[..120] + "..." : line;
    }

    [GeneratedRegex("^[A-Za-z0-9_.]+$")]
    private static partial Regex TableName();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}$")]
    private static partial Regex ComponentName();
}
