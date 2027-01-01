using System.Transactions;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// <see cref="ISsfOutboxStore"/> in memory. A SET that is queued inside a
/// <see cref="TransactionScope"/> is enlisted in that transaction: it is not seen before the
/// commit and is gone after a rollback, as a row of a database outbox would be.
/// </summary>
public sealed class InMemorySsfOutboxStore : ISsfOutboxStore
{
    private readonly Lock _lock = new();

    private readonly List<SsfOutboxEntry> _entries = [];

    /// <summary>
    /// Queued in a transaction that has not committed yet: counted as taken, seen by nobody.
    /// </summary>
    private readonly List<SsfOutboxEntry> _uncommitted = [];

    /// <inheritdoc/>
    public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Transaction? transaction = Transaction.Current;
        lock (_lock)
        {
            if (Has(entry.StreamId, entry.Jti))
            {
                return ValueTask.FromResult(false);
            }
            (transaction is null ? _entries : _uncommitted).Add(entry);
        }
        transaction?.EnlistVolatile(new Enlistment(this, entry), EnlistmentOptions.None);
        return ValueTask.FromResult(true);
    }

    private bool Has(string streamId, string jti)
    {
        return _entries.Exists(e => e.StreamId == streamId && e.Jti == jti) || _uncommitted.Exists(e => e.StreamId == streamId && e.Jti == jti);
    }

    /// <inheritdoc/>
    public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(Has(streamId, jti));
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptOwners = null,
            CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        lock (_lock)
        {
            // the oldest of each stream: the entries are in the order they were queued. This
            // store is one process's and hands out no claims
            HashSet<string> seen = new(exceptOwners ?? [], StringComparer.Ordinal);
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(
                _entries.Where(e => e.Kind == kind && e.Status == SsfOutboxStatus.Pending && e.NextAttemptAt <= now && seen.Add(e.StreamId)).Take(limit).ToArray());
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(
                _entries.Where(e => e.IsSet && e.StreamId == streamId && e.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held).Take(limit).ToArray());
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> PendingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(
                _entries.Where(e => e.IsSet && e.StreamId == streamId && e.Status == SsfOutboxStatus.Pending).Take(limit).ToArray());
        }
    }

    /// <inheritdoc/>
    public ValueTask<SsfOutboxEntry?> FindAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(_entries.Find(e => e.StreamId == streamId && e.Jti == jti));
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_lock)
        {
            int index = _entries.FindIndex(e => e.StreamId == entry.StreamId && e.Jti == entry.Jti);
            if (index >= 0)
            {
                // this store hands out no claims: one of another store means nothing here
                _entries[index] = (entry.ClaimToken is null) ? entry : entry with { ClaimToken = null };
            }
            return ValueTask.FromResult(index >= 0);
        }
    }

    /// <inheritdoc/>
    public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.StreamId == streamId && e.Jti == jti);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                SsfOutboxEntry entry = _entries[i];
                if (entry.IsSet && entry.StreamId == streamId && entry.Pushed != pushed && entry.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held)
                {
                    _entries[i] = entry with { Pushed = pushed };
                }
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default)
    {
        Change(streamId, SsfOutboxStatus.Pending, SsfOutboxStatus.Held);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default)
    {
        Change(streamId, SsfOutboxStatus.Held, SsfOutboxStatus.Pending);
        return ValueTask.CompletedTask;
    }

    private void Change(string streamId, SsfOutboxStatus from, SsfOutboxStatus to)
    {
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                SsfOutboxEntry entry = _entries[i];
                if (entry.IsSet && entry.StreamId == streamId && entry.Status == from && !entry.AboutStream)
                {
                    _entries[i] = entry with { Status = to };
                }
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.IsSet && e.StreamId == streamId
                && (everything || (!e.AboutStream && e.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held)));
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.Kind == kind && ((e.Status == SsfOutboxStatus.Delivered && e.SettledAt < deliveredBefore)
                || (e.Status == SsfOutboxStatus.Dead && e.SettledAt < deadBefore)));
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(_entries.ToArray());
        }
    }

    private void Settle(SsfOutboxEntry entry, bool committed)
    {
        lock (_lock)
        {
            if (_uncommitted.Remove(entry) && committed)
            {
                _entries.Add(entry);
            }
        }
    }

    /// <summary>
    /// The SET of a transaction: seen once the transaction has committed, gone if it has not.
    /// </summary>
    private sealed class Enlistment(InMemorySsfOutboxStore store, SsfOutboxEntry entry) : IEnlistmentNotification
    {
        public void Prepare(PreparingEnlistment preparingEnlistment)
        {
            preparingEnlistment.Prepared();
        }

        public void Commit(System.Transactions.Enlistment enlistment)
        {
            store.Settle(entry, true);
            enlistment.Done();
        }

        public void Rollback(System.Transactions.Enlistment enlistment)
        {
            store.Settle(entry, false);
            enlistment.Done();
        }

        public void InDoubt(System.Transactions.Enlistment enlistment)
        {
            store.Settle(entry, false);
            enlistment.Done();
        }
    }
}
