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
/// What one look of a <see cref="SsfOutboxDrainer"/> through the outbox did.
/// </summary>
/// <param name="Kind">the kind of the entries</param>
/// <param name="Claimed">how many entries it was handed to deliver</param>
/// <param name="Delivered">how many of them were delivered</param>
/// <param name="Retried">how many failed and are tried again</param>
/// <param name="Deferred">how many were put off without an attempt</param>
/// <param name="DeadLettered">how many were given up: refused by their destination, orphaned, or after the last attempt</param>
/// <param name="Released">
/// how many it let go of without recording anything: handed back when its time was up, dealt with
/// by the handler itself, or another node's by the time it was done
/// </param>
/// <param name="Expired">how many entries were given up for their age</param>
/// <param name="Duration">how long the look took</param>
/// <param name="Failed">whether the look ended with an error; what it counted until then is in the other members</param>
public sealed record SsfOutboxTickSummary(string Kind, int Claimed, int Delivered, int Retried, int Deferred, int DeadLettered, int Released, int Expired,
        TimeSpan Duration, bool Failed = false);

/// <summary>
/// Is told what becomes of the entries of the outbox, the SETs and the entries of an application,
/// each with its <see cref="SsfOutboxEntry.Kind"/>: for metrics of an application, and to raise
/// an alarm about what was given up. Every method does nothing by default.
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
    /// A look through the outbox for the entries of a kind begins.
    /// </summary>
    /// <param name="kind">the kind, see <see cref="SsfOutboxKinds"/></param>
    void OnTickStart(string kind)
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
    /// An entry was put off without an attempt being counted.
    /// </summary>
    /// <param name="entry">the entry</param>
    /// <param name="notBefore">when it is due again</param>
    /// <param name="reason">why, if whoever delivers said</param>
    void OnDeferred(SsfOutboxEntry entry, DateTimeOffset notBefore, string? reason)
    {
    }

    /// <summary>
    /// An entry was given up.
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

        public void OnTickStart(string kind) => Each(listener => listener.OnTickStart(kind));

        public void OnTickEnd(SsfOutboxTickSummary summary) => Each(listener => listener.OnTickEnd(summary));

        public void OnDelivered(SsfOutboxEntry entry) => Each(listener => listener.OnDelivered(entry));

        public void OnRetryScheduled(SsfOutboxEntry entry, DateTimeOffset nextAttemptAt, string? reason) =>
            Each(listener => listener.OnRetryScheduled(entry, nextAttemptAt, reason));

        public void OnDeferred(SsfOutboxEntry entry, DateTimeOffset notBefore, string? reason) =>
            Each(listener => listener.OnDeferred(entry, notBefore, reason));

        public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) =>
            Each(listener => listener.OnDeadLetter(entry, cause, reason));
    }
}
