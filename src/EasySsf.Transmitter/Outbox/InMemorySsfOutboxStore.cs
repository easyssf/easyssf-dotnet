using System.Transactions;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// <see cref="ISsfOutboxStore"/> in memory. A SET that is queued inside a
/// <see cref="TransactionScope"/> is enlisted in that transaction: it is not seen before the
/// commit and is gone after a rollback, as a row of a database outbox would be.
/// <para>
/// An entry that was handed out to be delivered is held by whoever was handed it
/// (<see cref="SsfOutboxEntry.ClaimToken"/>), as in a store on a database, though this one is one
/// process's: while a push is under way its stream may be paused, become a polled one or be
/// polled, and the entry is left to the look that delivers it. It is nobody's again when that
/// look writes it back, or after <see cref="ClaimLease"/>.
/// </para>
/// </summary>
public sealed class InMemorySsfOutboxStore : ISsfOutboxStore
{
    private readonly Lock _lock = new();

    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Who holds which entry, and until when: by the owner and the correlation identifier of the entry.
    /// </summary>
    private readonly Dictionary<(string Owner, string CorrelationId), (string Token, DateTimeOffset Until)> _claims = [];

    /// <param name="timeProvider">the clock the claims are told by, the one of the system by default</param>
    public InMemorySsfOutboxStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// How long an entry that was handed out is held at most: a look that never writes it back,
    /// one that was cancelled for instance, leaves it to the next look after that. Five minutes
    /// by default, as in the store on a database.
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// An entry that is queued again under the owner and the correlation identifier of one that
    /// was removed is nobody's. Called under the lock.
    /// </summary>
    private void ForgetClaimsOfWhatIsGone()
    {
        if (_claims.Count == 0)
        {
            return;
        }
        foreach ((string Owner, string CorrelationId) key in _claims.Keys.ToArray())
        {
            if (!_entries.Exists(e => e.StreamId == key.Owner && e.Jti == key.CorrelationId))
            {
                _claims.Remove(key);
            }
        }
    }

    /// <summary>
    /// Whether an entry is with a look right now. Called under the lock.
    /// </summary>
    private bool IsClaimed(SsfOutboxEntry entry, DateTimeOffset now)
    {
        return _claims.TryGetValue((entry.StreamId, entry.Jti), out (string Token, DateTimeOffset Until) claim) && claim.Until > now;
    }

    private readonly List<SsfOutboxEntry> _entries = [];

    /// <summary>
    /// Queued in a transaction that has not committed yet: counted as taken, seen by nobody.
    /// </summary>
    private readonly List<SsfOutboxEntry> _uncommitted = [];

    /// <inheritdoc/>
    public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        SsfOutboxKinds.Require(entry.Kind, nameof(entry));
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
        SsfOutboxKinds.Require(kind, nameof(kind));
        DateTimeOffset clock = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            // nothing of an owner of which an entry is with a look: an owner is with one look at
            // a time, and its entries keep their order
            HashSet<string> seen = new(exceptOwners ?? [], StringComparer.Ordinal);
            foreach (SsfOutboxEntry held in _entries)
            {
                if (held.Kind == kind && IsClaimed(held, clock))
                {
                    seen.Add(held.StreamId);
                }
            }
            // the oldest of each owner that is due: the entries are in the order they were queued
            SsfOutboxEntry[] heads = [.. _entries.Where(e => e.Kind == kind && e.Status == SsfOutboxStatus.Pending && e.NextAttemptAt <= now
                && seen.Add(e.StreamId)).Take(Math.Max(0, limit))];
            string token = Guid.NewGuid().ToString();
            foreach (SsfOutboxEntry head in heads)
            {
                _claims[(head.StreamId, head.Jti)] = (token, clock + ClaimLease);
            }
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>([.. heads.Select(head => head with { ClaimToken = token })]);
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
        DateTimeOffset clock = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(
                _entries.Where(e => e.IsSet && e.StreamId == streamId && e.Status == SsfOutboxStatus.Pending && !IsClaimed(e, clock)).Take(limit).ToArray());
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
        // as when it was queued: no kind a database may take for another, however the entry was made
        SsfOutboxKinds.Require(entry.Kind, nameof(entry));
        lock (_lock)
        {
            int index = _entries.FindIndex(e => e.StreamId == entry.StreamId && e.Jti == entry.Jti);
            if (index < 0)
            {
                return ValueTask.FromResult(false);
            }
            (string Owner, string CorrelationId) key = (entry.StreamId, entry.Jti);
            if (entry.ClaimToken is { } token)
            {
                // of a look that was handed it: only while it is that look's and pending still, or
                // a look whose claim ended would undo what the next one made of the entry. A
                // claim that has run out is the look's still as long as nobody else took the
                // entry, whose token it would carry then: a look that took long records what it
                // delivered, and does not deliver it again
                if (!_claims.TryGetValue(key, out (string Token, DateTimeOffset Until) claim) || claim.Token != token
                        || _entries[index].Status != SsfOutboxStatus.Pending)
                {
                    return ValueTask.FromResult(false);
                }
            }
            // what became of it, and it is nobody's any more
            _claims.Remove(key);
            _entries[index] = (entry.ClaimToken is null) ? entry : entry with { ClaimToken = null };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.StreamId == streamId && e.Jti == jti);
            _claims.Remove((streamId, jti));
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
    {
        DateTimeOffset clock = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                SsfOutboxEntry entry = _entries[i];
                // not what a look holds: a push that is under way is recorded when it is over
                if (entry.IsSet && entry.StreamId == streamId && entry.Pushed != pushed && !IsClaimed(entry, clock) && entry.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held)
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
        DateTimeOffset clock = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                SsfOutboxEntry entry = _entries[i];
                // not what a look holds: a push that went well is delivered, and is not held
                if (entry.IsSet && entry.StreamId == streamId && entry.Status == from && !entry.AboutStream && !IsClaimed(entry, clock))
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
            ForgetClaimsOfWhatIsGone();
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default)
    {
        SsfOutboxKinds.Require(kind, nameof(kind));
        lock (_lock)
        {
            _entries.RemoveAll(e => e.Kind == kind && ((e.Status == SsfOutboxStatus.Delivered && e.SettledAt < deliveredBefore)
                || (e.Status == SsfOutboxStatus.Dead && e.SettledAt < deadBefore)));
            ForgetClaimsOfWhatIsGone();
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

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> GiveUpWaitingAsync(string kind, DateTimeOffset createdBefore, DateTimeOffset now, string reason,
        CancellationToken cancellationToken = default)
    {
        SsfOutboxKinds.Require(kind, nameof(kind));
        DateTimeOffset clock = _timeProvider.GetUtcNow();
        List<SsfOutboxEntry> givenUp = [];
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                SsfOutboxEntry entry = _entries[i];
                // not what a look holds right now: what becomes of it is that look's to say
                if (entry.Kind == kind && entry.Status is SsfOutboxStatus.Pending or SsfOutboxStatus.Held && entry.CreatedAt < createdBefore && !IsClaimed(entry, clock))
                {
                    _entries[i] = entry with { Status = SsfOutboxStatus.Dead, LastError = reason, SettledAt = now, DeadLetterCause = SsfOutboxDeadLetterCause.PendingMaxAge };
                    _claims.Remove((entry.StreamId, entry.Jti));
                    givenUp.Add(_entries[i]);
                }
            }
        }
        return ValueTask.FromResult<IReadOnlyList<SsfOutboxEntry>>(givenUp);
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
