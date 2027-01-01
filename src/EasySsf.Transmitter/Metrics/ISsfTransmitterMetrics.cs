using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Metrics;

/// <summary>
/// Why a stream did not get an event.
/// </summary>
public enum SsfSuppressReason
{
    /// <summary>The stream is disabled.</summary>
    StreamDisabled,

    /// <summary>The stream does not deliver the event type: it did not ask for it, or its receiver may not get it.</summary>
    EventNotRequested,

    /// <summary>The stream does not follow the subject, its receiver removed it, or the receiver is not to hear of it.</summary>
    Subject,

    /// <summary>The event was published before under its key, and the stream has its SET.</summary>
    Duplicate,

    /// <summary>
    /// The filter of the application refused the event for the stream
    /// (<c>ISsfStreamEventFilter</c>).
    /// </summary>
    Filter,
}

/// <summary>
/// What became of a push.
/// </summary>
public enum SsfPushMetricOutcome
{
    /// <summary>The receiver took the SET.</summary>
    Delivered,

    /// <summary>The receiver has the SET and refuses it; it is not sent again.</summary>
    Refused,

    /// <summary>The push failed and is tried again, or was given up after the last attempt.</summary>
    Retry,

    /// <summary>The stream of the SET is gone or was disabled meanwhile; the SET is dropped.</summary>
    Orphaned,
}

/// <summary>
/// Is told what a transmitter does, to count and time it. Every method does nothing by default;
/// <see cref="MeterSsfTransmitterMetrics"/> records with <c>System.Diagnostics.Metrics</c>.
/// <para>
/// A transmitter is named by its issuer and a receiver by its name, which become tags: the number
/// of series grows with the number of receivers.
/// </para>
/// </summary>
public interface ISsfTransmitterMetrics
{
    /// <summary>
    /// A transmitter started: what waits in its outbox can be asked from now on.
    /// </summary>
    void TransmitterStarted(string issuer, ISsfOutboxStore outbox)
    {
    }

    /// <summary>
    /// A transmitter stopped.
    /// </summary>
    void TransmitterStopped(string issuer)
    {
    }

    /// <summary>
    /// A SET was made for a stream and queued.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    /// <param name="receiver">the receiver of the stream</param>
    /// <param name="pushed">whether the stream is pushed to or polled</param>
    /// <param name="eventType">the event type, as a URI</param>
    void EventQueued(string issuer, string receiver, bool pushed, string eventType)
    {
    }

    /// <summary>
    /// A stream did not get an event.
    /// </summary>
    void EventSuppressed(string issuer, string receiver, SsfSuppressReason reason)
    {
    }

    /// <summary>
    /// A SET was pushed, or would have been.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    /// <param name="receiver">the receiver of the stream</param>
    /// <param name="outcome">what became of it</param>
    /// <param name="duration">how long the receiver took to answer; zero where nothing was sent</param>
    void Pushed(string issuer, string receiver, SsfPushMetricOutcome outcome, TimeSpan duration)
    {
    }

    /// <summary>
    /// A SET was given up.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    /// <param name="receiver">the receiver of the stream</param>
    /// <param name="pushed">whether the stream is pushed to or polled</param>
    /// <param name="cause"><c>attempts</c>, <c>refused</c> or <c>reported</c>, by the receiver in a poll</param>
    void DeadLettered(string issuer, string receiver, bool pushed, string cause)
    {
    }

    /// <summary>
    /// A poll request was answered.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    /// <param name="receiver">the receiver that polled</param>
    /// <param name="served">how many SETs it was handed</param>
    /// <param name="acknowledged">how many it acknowledged</param>
    /// <param name="rejected">how many it reported an error for</param>
    void Polled(string issuer, string receiver, int served, int acknowledged, int rejected)
    {
    }

    /// <summary>
    /// A verification event was queued on the request of a receiver.
    /// </summary>
    void VerificationRequested(string issuer, string receiver)
    {
    }

    /// <summary>
    /// A request for a verification event was refused: asked for too often.
    /// </summary>
    void VerificationRefused(string issuer, string receiver)
    {
    }
}

/// <summary>
/// The metrics that record nothing.
/// </summary>
public sealed class NullSsfTransmitterMetrics : ISsfTransmitterMetrics
{
    /// <summary>
    /// The one instance.
    /// </summary>
    public static NullSsfTransmitterMetrics Instance { get; } = new();

    private NullSsfTransmitterMetrics()
    {
    }
}
