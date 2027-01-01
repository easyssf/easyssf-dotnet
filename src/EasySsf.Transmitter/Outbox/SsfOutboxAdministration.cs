using EasySsf.Transmitter.Auth;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// The outbox of a transmitter as whoever operates it sees it: how much waits, which SETs were
/// given up and why, and what to do about them.
/// <para>
/// An entry is a signed SET, which may hold personal data: <see cref="SsfOutboxEntry.ToString"/>
/// leaves the SET out, and so should whatever shows entries to people. Who may look and who may
/// change is for what calls this to decide: in an ASP.NET Core application the authorization of
/// the endpoints that are mapped for it, and the <see cref="ISsfTransmitterAuthorizer"/> of the
/// transmitter, which is asked before anything is done or returned.
/// </para>
/// </summary>
public sealed class SsfOutboxAdministration
{
    private readonly ISsfOutboxStore _outbox;

    private readonly Action _requeued;

    private readonly TimeProvider _timeProvider;

    private readonly ISsfTransmitterAuthorizer _authorizer;

    private readonly string _issuer;

    /// <summary>
    /// The outbox of a transmitter, with nobody asked who may operate it.
    /// </summary>
    /// <param name="outbox">the outbox</param>
    /// <param name="requeued">
    /// is run when an entry was queued anew, to have it delivered at once and not when the outbox
    /// is next looked through; nothing if <see langword="null"/>
    /// </param>
    /// <param name="timeProvider">the clock, the one of the system by default</param>
    public SsfOutboxAdministration(ISsfOutboxStore outbox, Action? requeued = null, TimeProvider? timeProvider = null)
        : this(outbox, SsfTransmitterAuthorizers.AllowAll, "", requeued, timeProvider)
    {
    }

    /// <summary>
    /// The outbox of a transmitter, with an authorizer that is asked before anything is done or
    /// returned.
    /// </summary>
    /// <param name="outbox">the outbox</param>
    /// <param name="authorizer">says whether the caller may do an operation</param>
    /// <param name="issuer">the issuer of the transmitter, which the authorizer is told</param>
    /// <param name="requeued">
    /// is run when an entry was queued anew, to have it delivered at once and not when the outbox
    /// is next looked through; nothing if <see langword="null"/>
    /// </param>
    /// <param name="timeProvider">the clock, the one of the system by default</param>
    /// <param name="receiverOf">
    /// the name of the receiver of a stream, which the authorizer is told for an operation on an
    /// entry; <see langword="null"/> if it is told the stream only
    /// </param>
    public SsfOutboxAdministration(ISsfOutboxStore outbox, ISsfTransmitterAuthorizer authorizer, string issuer, Action? requeued = null,
            TimeProvider? timeProvider = null, Func<string, CancellationToken, ValueTask<string?>>? receiverOf = null)
    {
        _receiverOf = receiverOf;
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(authorizer);
        ArgumentNullException.ThrowIfNull(issuer);
        _outbox = outbox;
        _authorizer = authorizer;
        _issuer = issuer;
        _requeued = requeued ?? (() => { });
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private readonly Func<string, CancellationToken, ValueTask<string?>>? _receiverOf;

    private async ValueTask CheckAsync(SsfTransmitterOperation operation, string? streamId, CancellationToken cancellationToken)
    {
        // the receiver of the stream an entry is of, where the stream is there still
        string? receiver = (streamId is not null && _receiverOf is not null) ? await _receiverOf(streamId, cancellationToken).ConfigureAwait(false) : null;
        await _authorizer.CheckAsync(operation, new SsfAuthorizationContext(_issuer, receiver, streamId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How many entries the transmitter has of each kind of delivery in each status; a status
    /// without entries is missing.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long>> CountsAsync(CancellationToken cancellationToken = default)
    {
        await CheckAsync(SsfTransmitterOperation.OutboxRead, null, cancellationToken).ConfigureAwait(false);
        return await _outbox.CountAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The SETs that were given up, oldest first, each with the error of its last attempt.
    /// </summary>
    /// <param name="limit">how many entries to return at most</param>
    /// <param name="cancellationToken">cancels the call</param>
    public ValueTask<IReadOnlyList<SsfOutboxEntry>> DeadLettersAsync(int limit, CancellationToken cancellationToken = default)
    {
        return EntriesAsync(SsfOutboxStatus.Dead, limit, cancellationToken);
    }

    /// <summary>
    /// The entries of the transmitter in a status, oldest first.
    /// </summary>
    /// <param name="status">the status of the entries</param>
    /// <param name="limit">how many entries to return at most</param>
    /// <param name="cancellationToken">cancels the call</param>
    public async ValueTask<IReadOnlyList<SsfOutboxEntry>> EntriesAsync(SsfOutboxStatus status, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await CheckAsync(SsfTransmitterOperation.OutboxRead, null, cancellationToken).ConfigureAwait(false);
        return await _outbox.FindByStatusAsync(status, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The entry of a stream with a <c>jti</c>, <see langword="null"/> if the transmitter has none.
    /// </summary>
    public async ValueTask<SsfOutboxEntry?> EntryAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(jti);
        // before the answer: whoever may not look does not learn whether it is there
        await CheckAsync(SsfTransmitterOperation.OutboxRead, streamId, cancellationToken).ConfigureAwait(false);
        return await _outbox.FindAsync(streamId, jti, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues an entry anew that was given up or delivered: it is tried as if it had just been
    /// queued, with all its attempts. What is pushed is pushed at once; what is polled is there
    /// for the next poll request. An entry that still waits is left as it is, and so is the SET:
    /// it is the one that was signed, with the <c>jti</c> a receiver may know already.
    /// </summary>
    /// <returns>whether the entry was queued anew</returns>
    public async ValueTask<bool> RetryAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(jti);
        await CheckAsync(SsfTransmitterOperation.OutboxRetry, streamId, cancellationToken).ConfigureAwait(false);
        if (await _outbox.FindAsync(streamId, jti, cancellationToken).ConfigureAwait(false) is not { Status: SsfOutboxStatus.Dead or SsfOutboxStatus.Delivered } entry)
        {
            return false;
        }
        await _outbox.UpdateAsync(entry with
        {
            Status = SsfOutboxStatus.Pending,
            Attempts = 0,
            NextAttemptAt = _timeProvider.GetUtcNow(),
            LastError = null,
            SettledAt = null,
            DeadLetterCause = null,
        }, cancellationToken).ConfigureAwait(false);
        _requeued();
        return true;
    }

    /// <summary>
    /// Removes an entry for good.
    /// </summary>
    /// <returns>whether there was such an entry</returns>
    public async ValueTask<bool> DeleteAsync(string streamId, string jti, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(jti);
        await CheckAsync(SsfTransmitterOperation.OutboxDelete, streamId, cancellationToken).ConfigureAwait(false);
        if (await _outbox.FindAsync(streamId, jti, cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }
        await _outbox.RemoveAsync(streamId, jti, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
