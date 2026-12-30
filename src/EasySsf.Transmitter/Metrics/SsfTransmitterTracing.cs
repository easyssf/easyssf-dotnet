using System.Diagnostics;

namespace EasySsf.Transmitter.Metrics;

/// <summary>
/// The trace of an event through a transmitter, as activities of <c>System.Diagnostics</c>: an
/// event leaves the task that publishes it, its SETs wait in the outbox and are pushed later,
/// perhaps by another node, and a tracer follows it all the same. Nothing is traced, and nothing
/// kept with a SET, unless something listens to the source <see cref="ActivitySourceName"/>, as
/// OpenTelemetry does with <c>AddSource(SsfTransmitterTracing.ActivitySourceName)</c>.
/// <para>
/// The names are those of the observations of the Java library. Every activity has the tags
/// <c>event</c> (the alias of the event type), <c>issuer</c> and, but for
/// <see cref="Publish"/>, <c>receiver</c>, <c>stream</c> and <c>jti</c>;
/// <see cref="Enqueue"/> and <see cref="Deliver"/> have an <c>outcome</c>.
/// </para>
/// <para>
/// Not traced: a poll request, the requests of stream management, and a SET that is fetched by
/// poll after it was queued.
/// </para>
/// </summary>
public static class SsfTransmitterTracing
{
    /// <summary>
    /// The name of the activity source of a transmitter.
    /// </summary>
    public const string ActivitySourceName = "EasySsf.Transmitter";

    /// <summary>
    /// Around the publication of an event: finding its streams, and signing and queueing a SET
    /// for each. Not a push, which follows by itself.
    /// </summary>
    public const string Publish = "easyssf.transmitter.publish";

    /// <summary>
    /// Around the queueing of one SET, of kind producer, inside <see cref="Publish"/> if the event
    /// was published by the application: a SET about a stream itself, such as a verification
    /// event, is queued without. Its context is kept with the SET. The <c>outcome</c> is
    /// <c>queued</c>, <c>duplicate</c> for a SET its stream had already, or <c>suppressed</c> for
    /// one its receiver is not to get.
    /// </summary>
    public const string Enqueue = "easyssf.transmitter.enqueue";

    /// <summary>
    /// Around one push of a SET, of kind consumer, with the <see cref="Enqueue"/> of the SET as
    /// its parent: a push that is tried again an hour later on another node belongs to the trace
    /// of its publication. The <c>outcome</c> is <c>delivered</c>, <c>retry</c>, <c>refused</c>
    /// or <c>dead</c>.
    /// </summary>
    public const string Deliver = "easyssf.transmitter.deliver";

    /// <summary>
    /// Around the request of a push to a receiver that continues the trace of the transmitter, of
    /// kind client: only where the registration of the receiver says that its pushes carry the
    /// trace context (<c>SsfReceiverRegistration.TracePropagation</c>).
    /// </summary>
    public const string Send = "easyssf.transmitter.send";

    internal static readonly ActivitySource Source = new(ActivitySourceName);
}

/// <summary>
/// What links the push of a SET to its publication, kept with the SET while it waits: the trace
/// context as W3C Trace Context writes it.
/// </summary>
/// <param name="TraceParent">the <c>traceparent</c> of the activity the SET was queued in</param>
/// <param name="TraceState">its <c>tracestate</c>, may be <see langword="null"/></param>
public sealed record SsfTraceContext(string TraceParent, string? TraceState = null)
{
    /// <summary>
    /// The context of an activity, <see langword="null"/> without one or for one that does not
    /// identify itself as W3C Trace Context does.
    /// </summary>
    public static SsfTraceContext? Of(Activity? activity)
    {
        return (activity is { IdFormat: ActivityIdFormat.W3C, Id: { } id })
            ? new SsfTraceContext(id, string.IsNullOrEmpty(activity.TraceStateString) ? null : activity.TraceStateString) : null;
    }

    /// <summary>
    /// The context as the parent of an activity; <see langword="false"/> for one that cannot be
    /// read, which a push is then traced without.
    /// </summary>
    public bool TryParse(out ActivityContext context)
    {
        return ActivityContext.TryParse(TraceParent, TraceState, true, out context);
    }
}
