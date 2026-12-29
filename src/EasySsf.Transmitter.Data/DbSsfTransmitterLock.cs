using EasySsf.Core.Data;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// <see cref="ISsfTransmitterLock"/> as a row of the table <c>EASYSSF_LOCK</c>: the lock the nodes
/// on one database share. A lock is taken for a time; a node that dies with it leaves it to the
/// others when that time is over.
/// <para>
/// The nodes compare the time of the lock with their own clocks, which have to agree within a
/// fraction of the lease.
/// </para>
/// </summary>
public sealed class DbSsfTransmitterLock : ISsfTransmitterLock
{
    private readonly ISsfDbOperations _db;

    private readonly string _table;

    private readonly TimeProvider _timeProvider;

    /// <param name="db">runs the statements; not one that is bound to a transaction of the application, which would keep the lock to itself until its commit</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    /// <param name="timeProvider">tells the time, for a test that lets it pass</param>
    public DbSsfTransmitterLock(ISsfDbOperations db, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        _table = DbSsfTransmitterSchema.Table(tablePrefix, "LOCK");
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> TryAcquireAsync(string name, string holder, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        if (lease <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "lease must be positive");
        }
        long now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        long until = now + (long)lease.TotalMilliseconds;
        string key = DbSsfKeys.Of(name);
        // free, run out, or the holder's own: one statement, which only one node wins
        if (await _db.UpdateAsync($"UPDATE {_table} SET HOLDER = ?, LOCKED_UNTIL = ? WHERE NAME_KEY = ? AND (HOLDER = ? OR LOCKED_UNTIL <= ?)",
                [holder, until, key, holder, now], cancellationToken).ConfigureAwait(false) == 1)
        {
            return true;
        }
        // nobody ever had it
        try
        {
            return await _db.UpdateAsync($"INSERT INTO {_table} (NAME_KEY, NAME, HOLDER, LOCKED_UNTIL) VALUES (?, ?, ?, ?)",
                [key, name, holder, until], cancellationToken).ConfigureAwait(false) == 1;
        }
        catch (SsfDbDuplicateKeyException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async ValueTask ReleaseAsync(string name, string holder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        // free from now on, and still the row of the lock
        await _db.UpdateAsync($"UPDATE {_table} SET LOCKED_UNTIL = 0 WHERE NAME_KEY = ? AND HOLDER = ?", [DbSsfKeys.Of(name), holder], cancellationToken)
            .ConfigureAwait(false);
    }
}
