using System.Collections.Concurrent;

namespace EasySsf.Receiver.Revocation;

/// <summary>
/// <see cref="ISsfTokenRevocationStore"/> that keeps revocations in memory for a fixed time. Its
/// content is lost on restart and not shared between instances.
/// <para>
/// An expired revocation is no longer answered from the moment it expires. It is removed from
/// memory with a revocation that follows, at most once a minute: going through all revocations with
/// every new one would make a burst of them slow.
/// </para>
/// </summary>
public class InMemorySsfTokenRevocationStore : ISsfTokenRevocationStore
{
    private static readonly TimeSpan MaxCleanupInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(string Issuer, string Id), DateTimeOffset> _sessionExpirations = new();

    private readonly ConcurrentDictionary<(string Issuer, string Id), SubjectRevocation> _subjectRevocations = new();

    private readonly TimeSpan _ttl;

    private readonly TimeSpan _cleanupInterval;

    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// When expired revocations are removed next, in ticks (UTC). Racy on purpose: two threads that
    /// both clean up do no harm.
    /// </summary>
    private long _nextCleanupTicks;

    /// <param name="ttl">how long a revocation is remembered, at least the maximum token lifetime</param>
    /// <param name="timeProvider">the clock, the system clock if <see langword="null"/></param>
    public InMemorySsfTokenRevocationStore(TimeSpan ttl, TimeProvider? timeProvider = null)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "ttl must be positive");
        }
        _ttl = ttl;
        _cleanupInterval = (ttl < MaxCleanupInterval) ? ttl : MaxCleanupInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _nextCleanupTicks = (_timeProvider.GetUtcNow() + _cleanupInterval).UtcTicks;
    }

    /// <summary>
    /// How long a revocation is remembered.
    /// </summary>
    public TimeSpan Ttl => _ttl;

    /// <summary>
    /// The number of revocations in memory, the expired ones that were not removed yet included.
    /// </summary>
    public int Count => _sessionExpirations.Count + _subjectRevocations.Count;

    public ValueTask RevokeSessionAsync(string issuer, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        RemoveExpired(now);
        _sessionExpirations[(issuer, sessionId)] = now + _ttl;
        return ValueTask.CompletedTask;
    }

    public ValueTask RevokeSubjectAsync(string issuer, string subject, DateTimeOffset revokedAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        RemoveExpired(now);
        SubjectRevocation revocation = new(revokedAt, now + _ttl);
        _subjectRevocations.AddOrUpdate((issuer, subject), revocation, (_, existing) => Merge(existing, revocation, now));
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> IsSessionRevokedAsync(string issuer, string sessionId, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(_sessionExpirations.TryGetValue((issuer, sessionId), out DateTimeOffset expiresAt)
            && expiresAt > _timeProvider.GetUtcNow());
    }

    public ValueTask<DateTimeOffset?> GetSubjectRevokedAtAsync(string issuer, string subject, CancellationToken cancellationToken = default)
    {
        DateTimeOffset? revokedAt = (_subjectRevocations.TryGetValue((issuer, subject), out SubjectRevocation? revocation)
            && revocation.ExpiresAt > _timeProvider.GetUtcNow()) ? revocation.RevokedAt : null;
        return ValueTask.FromResult(revokedAt);
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        if (now.UtcTicks < Volatile.Read(ref _nextCleanupTicks))
        {
            return;
        }
        Volatile.Write(ref _nextCleanupTicks, (now + _cleanupInterval).UtcTicks);
        // the entry as it was seen, not whatever is under its key by now: a session or subject that
        // is revoked again meanwhile has a new revocation there, which stays
        foreach (KeyValuePair<(string Issuer, string Id), DateTimeOffset> entry in _sessionExpirations)
        {
            if (entry.Value <= now)
            {
                _sessionExpirations.TryRemove(entry);
            }
        }
        foreach (KeyValuePair<(string Issuer, string Id), SubjectRevocation> entry in _subjectRevocations)
        {
            if (entry.Value.ExpiresAt <= now)
            {
                _subjectRevocations.TryRemove(entry);
            }
        }
    }

    /// <summary>
    /// Decides what the store keeps for a subject that has a revocation and is revoked again. By
    /// default the later time of revocation with the expiry of the new one: an event delivered late
    /// must not shorten a more recent revocation. A revocation that is expired does not count; it is
    /// only still there because expired ones are not removed with every revocation. May be called
    /// more than once for a revocation when several threads revoke the same subject.
    /// </summary>
    /// <param name="existing">the revocation of the subject in the store, which may be expired</param>
    /// <param name="added">the new revocation</param>
    /// <param name="now">the time of the new revocation, to tell whether the existing one is expired</param>
    /// <returns>the revocation to keep</returns>
    protected virtual SubjectRevocation Merge(SubjectRevocation existing, SubjectRevocation added, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(added);
        bool existingCounts = existing.ExpiresAt > now && existing.RevokedAt > added.RevokedAt;
        return existingCounts ? new SubjectRevocation(existing.RevokedAt, added.ExpiresAt) : added;
    }

    /// <summary>
    /// The revocation of a subject.
    /// </summary>
    /// <param name="RevokedAt">the time up to which the tokens of the subject are revoked</param>
    /// <param name="ExpiresAt">when the store forgets the revocation</param>
    protected sealed record SubjectRevocation(DateTimeOffset RevokedAt, DateTimeOffset ExpiresAt);
}
