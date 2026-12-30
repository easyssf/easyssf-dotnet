namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// Tells whether the outbox of a transmitter can be reached, for the health check of an
/// application: a transmitter whose outbox is a database queues and delivers nothing while that
/// database is away.
/// <para>
/// The check looks one entry up by its key, which is cheap, and its answer is kept for ten seconds
/// by default: a health endpoint that is asked every second by a load balancer and an
/// orchestrator does not ask the database every time.
/// </para>
/// <para>
/// How many SETs wait or were given up is not health: an instance that is restarted for it
/// delivers them no better. That is what the metrics are for.
/// </para>
/// </summary>
public sealed class SsfOutboxHealth
{
    /// <summary>the stream and the jti that are looked up; no entry has them</summary>
    private const string Probe = "health";

    private readonly ISsfOutboxStore _outbox;

    private readonly TimeSpan _maxAge;

    private readonly TimeProvider _timeProvider;

    private Checked? _last;

    /// <param name="outbox">the outbox of the transmitter</param>
    /// <param name="maxAge">for how long an answer is given again without asking the outbox, ten seconds if <see langword="null"/>; zero to ask every time</param>
    /// <param name="timeProvider">tells how old an answer is, the system clock if <see langword="null"/></param>
    public SsfOutboxHealth(ISsfOutboxStore outbox, TimeSpan? maxAge = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        if (maxAge is { } age)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero, nameof(maxAge));
        }
        _outbox = outbox;
        _maxAge = maxAge ?? TimeSpan.FromSeconds(10);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Why the outbox cannot be reached, <see langword="null"/> if it can. The exception is for a
    /// log; its message may quote what a database said and is not for a health endpoint.
    /// </summary>
    public async ValueTask<Exception?> FailureAsync(CancellationToken cancellationToken = default)
    {
        Checked? last = Volatile.Read(ref _last);
        long now = _timeProvider.GetTimestamp();
        if (last is not null && _timeProvider.GetElapsedTime(last.At, now) < _maxAge)
        {
            return last.Failure;
        }
        Exception? failure = null;
        try
        {
            await _outbox.ContainsAsync(Probe, Probe, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = ex;
        }
        Volatile.Write(ref _last, new Checked(failure, now));
        return failure;
    }

    private sealed record Checked(Exception? Failure, long At);
}
