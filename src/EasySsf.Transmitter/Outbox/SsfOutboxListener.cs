using Microsoft.Extensions.Logging;

namespace EasySsf.Transmitter.Outbox;

/// <summary>
/// Why an entry of the outbox was given up. Kept with the entry, under the names the Java library
/// keeps it (<see cref="SsfOutboxDeadLetterCauses.Value"/>).
/// </summary>
public enum SsfOutboxDeadLetterCause
{
    /// <summary>
    /// The last attempt the backoff allows failed (<see cref="SsfOutboxSettings.Backoff"/>).
    /// </summary>
    AttemptsExhausted,

    /// <summary>
    /// Whoever delivers said so: the destination refused the entry, a receiver that answered a
    /// push with an error of RFC 8935, section 2.4.
    /// </summary>
    Handler,

    /// <summary>
    /// The destination is gone. Not given by this transmitter, which drops the SETs of a stream
    /// that is gone or disabled; read from an entry the Java library wrote.
    /// </summary>
    Orphaned,

    /// <summary>
    /// The entry waited longer than <see cref="SsfOutboxSettings.PendingMaxAge"/>.
    /// </summary>
    PendingMaxAge,

    /// <summary>
    /// The receiver reported an error for the entry when it fetched it (RFC 8936, section 2.4,
    /// <c>setErrs</c>). A look through the outbox does not come by it: the poll that takes the
    /// report tells the listener.
    /// </summary>
    ReceiverError,
}

/// <summary>
/// The names the causes are kept under.
/// </summary>
public static class SsfOutboxDeadLetterCauses
{
    /// <summary>
    /// The name a cause is kept under, <c>ATTEMPTS_EXHAUSTED</c> for instance.
    /// </summary>
    public static string Value(this SsfOutboxDeadLetterCause cause)
    {
        return cause switch
        {
            SsfOutboxDeadLetterCause.AttemptsExhausted => "ATTEMPTS_EXHAUSTED",
            SsfOutboxDeadLetterCause.Handler => "HANDLER",
            SsfOutboxDeadLetterCause.Orphaned => "ORPHANED",
            SsfOutboxDeadLetterCause.PendingMaxAge => "PENDING_MAX_AGE",
            SsfOutboxDeadLetterCause.ReceiverError => "RECEIVER_ERROR",
            _ => throw new ArgumentOutOfRangeException(nameof(cause)),
        };
    }

    /// <summary>
    /// The cause of a name.
    /// </summary>
    /// <returns>the cause, <see langword="null"/> for no name and for one this version does not know</returns>
    public static SsfOutboxDeadLetterCause? From(string? value)
    {
        return value switch
        {
            "ATTEMPTS_EXHAUSTED" => SsfOutboxDeadLetterCause.AttemptsExhausted,
            "HANDLER" => SsfOutboxDeadLetterCause.Handler,
            "ORPHANED" => SsfOutboxDeadLetterCause.Orphaned,
            "PENDING_MAX_AGE" => SsfOutboxDeadLetterCause.PendingMaxAge,
            "RECEIVER_ERROR" => SsfOutboxDeadLetterCause.ReceiverError,
            _ => null,
        };
    }
}

/// <summary>
/// What one look through the outbox did (<see cref="SsfTransmitter.DeliverDueAsync(CancellationToken)"/>).
/// </summary>
/// <param name="Claimed">how many SETs it was handed to push</param>
/// <param name="Delivered">how many of them were pushed and taken</param>
/// <param name="Retried">how many failed and are tried again</param>
/// <param name="DeadLettered">how many were given up: refused by their receiver, or after the last attempt</param>
/// <param name="Released">how many it let go of without an attempt to push: handed back, held, handed over to the poll or dropped</param>
/// <param name="Expired">how many SETs were given up for their age, pushed or polled</param>
/// <param name="Duration">how long the look took</param>
/// <param name="Failed">whether the look ended with an error; what it counted until then is in the other members</param>
public sealed record SsfOutboxTickSummary(int Claimed, int Delivered, int Retried, int DeadLettered, int Released, int Expired, TimeSpan Duration,
        bool Failed = false);

/// <summary>
/// Is told what becomes of the entries of the outbox: for metrics of an application, and to raise
/// an alarm about SETs that were given up. Every method does nothing by default.
/// <para>
/// A method about an entry is called after the transition was stored, with the entry as it is
/// then, and only by the node that stored it. What a listener throws is logged by its type and
/// changes nothing. A listener is called on the path of a delivery or of a poll and has to
/// return quickly.
/// </para>
/// </summary>
public interface ISsfOutboxListener
{
    /// <summary>
    /// A look through the outbox begins.
    /// </summary>
    void OnTickStart()
    {
    }

    /// <summary>
    /// A look through the outbox ended.
    /// </summary>
    /// <param name="summary">what it did</param>
    void OnTickEnd(SsfOutboxTickSummary summary)
    {
    }

    /// <summary>
    /// A SET reached its receiver: a push was taken, or the receiver acknowledged it with a poll.
    /// </summary>
    void OnDelivered(SsfOutboxEntry entry)
    {
    }

    /// <summary>
    /// A push failed and the SET is tried again.
    /// </summary>
    /// <param name="entry">the entry; its attempts include the failed one</param>
    /// <param name="nextAttemptAt">when it is due again</param>
    /// <param name="reason">what went wrong, as it is kept with the entry</param>
    void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason)
    {
    }

    /// <summary>
    /// A SET was given up.
    /// </summary>
    /// <param name="entry">the entry</param>
    /// <param name="cause">why</param>
    /// <param name="reason">what is kept with the entry</param>
    void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason)
    {
    }
}

/// <summary>
/// Listeners of the outbox.
/// </summary>
public static class SsfOutboxListeners
{
    /// <summary>
    /// A listener that does nothing.
    /// </summary>
    public static ISsfOutboxListener None { get; } = new Nothing();

    /// <summary>
    /// A listener that tells all of the given ones, in that order; one that throws does not keep
    /// the others from being told, and is logged by the type of what it threw.
    /// </summary>
    /// <param name="logger">logs a listener that failed, may be <see langword="null"/></param>
    /// <param name="listeners">the listeners</param>
    public static ISsfOutboxListener Composite(ILogger? logger, params ISsfOutboxListener[] listeners)
    {
        ArgumentNullException.ThrowIfNull(listeners);
        ISsfOutboxListener[] all = [.. listeners.Where(listener => listener is not null and not Nothing and not Guarded { IsEmpty: true })];
        return new Guarded(all, logger);
    }

    private sealed class Nothing : ISsfOutboxListener;

    private sealed class Guarded(ISsfOutboxListener[] listeners, ILogger? logger) : ISsfOutboxListener
    {
        internal bool IsEmpty => listeners.Length == 0;

        private void Each(Action<ISsfOutboxListener> call)
        {
            foreach (ISsfOutboxListener listener in listeners)
            {
                try
                {
                    call(listener);
                }
                catch (Exception ex)
                {
                    // by its type only: what a listener of the application throws is its text
                    logger?.LogWarning("A listener of the outbox failed: {Reason}", ex.GetType().Name);
                }
            }
        }

        public void OnTickStart() => Each(listener => listener.OnTickStart());

        public void OnTickEnd(SsfOutboxTickSummary summary) => Each(listener => listener.OnTickEnd(summary));

        public void OnDelivered(SsfOutboxEntry entry) => Each(listener => listener.OnDelivered(entry));

        public void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason) =>
            Each(listener => listener.OnRetryScheduled(entry, nextAttemptAt, reason));

        public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) =>
            Each(listener => listener.OnDeadLetter(entry, cause, reason));
    }
}
