using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

using EasySsf.Core.Event;
using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Metrics;

/// <summary>
/// <see cref="ISsfTransmitterMetrics"/> that records to a <see cref="Meter"/> named
/// <see cref="MeterName"/>, with the names of the Java library's Micrometer metrics. Every
/// instrument has the tag <c>transmitter</c>, the issuer:
/// <list type="bullet">
/// <item><c>easyssf.transmitter.events</c>: SETs made for a stream, tagged with <c>receiver</c>,
/// <c>delivery</c> (<c>push</c>, <c>poll</c>) and <c>event</c> (for example
/// <c>CaepSessionRevoked</c>)</item>
/// <item><c>easyssf.transmitter.events.suppressed</c>: events a stream did not get, tagged with
/// <c>receiver</c> and <c>reason</c> (<c>stream_disabled</c>, <c>event_not_requested</c>,
/// <c>subject</c>, <c>duplicate</c>)</item>
/// <item><c>easyssf.transmitter.push</c>: push requests and how long receivers took, in seconds,
/// tagged with <c>receiver</c> and <c>outcome</c> (<c>delivered</c>, <c>refused</c>,
/// <c>retry</c>, <c>orphaned</c>)</item>
/// <item><c>easyssf.transmitter.dead.letters</c>: SETs that were given up, tagged with
/// <c>receiver</c>, <c>delivery</c> and <c>cause</c></item>
/// <item><c>easyssf.transmitter.poll.requests</c>, <c>.poll.served</c>,
/// <c>.poll.acknowledged</c>, <c>.poll.rejected</c>: poll requests, and the SETs they fetched,
/// acknowledged and reported an error for, tagged with <c>receiver</c></item>
/// <item><c>easyssf.transmitter.verifications</c>: verification events, and requests for one that
/// were refused, tagged with <c>receiver</c> and <c>outcome</c> (<c>requested</c>,
/// <c>refused</c>)</item>
/// <item><c>easyssf.transmitter.outbox.entries</c>: entries of the outbox right now, tagged with
/// <c>delivery</c> and <c>status</c> (<c>pending</c>, <c>held</c>, <c>delivered</c>,
/// <c>dead_letter</c>)</item>
/// </list>
/// The gauge asks the outbox, which is a query on a database: it is asked in the background and
/// the answer is kept for <see cref="OutboxCountsMaxAge"/>, ten seconds, so a reading may be that
/// old, and the first one is empty.
/// </summary>
public sealed class MeterSsfTransmitterMetrics : ISsfTransmitterMetrics
{
    /// <summary>
    /// The name of the <see cref="Meter"/>, to listen to or export.
    /// </summary>
    public const string MeterName = "EasySsf.Transmitter";

    private readonly Counter<long> _events;

    private readonly Counter<long> _suppressed;

    private readonly Histogram<double> _push;

    private readonly Counter<long> _deadLetters;

    private readonly Counter<long> _pollRequests;

    private readonly Counter<long> _pollServed;

    private readonly Counter<long> _pollAcknowledged;

    private readonly Counter<long> _pollRejected;

    private readonly Counter<long> _verifications;

    private readonly ConcurrentDictionary<string, OutboxCounts> _outboxes = new(StringComparer.Ordinal);

    private readonly TimeProvider _timeProvider;

    /// <param name="meterFactory">creates the meter, as registered with <c>AddMetrics()</c></param>
    /// <param name="timeProvider">tells how old the counts of the outbox are, the system clock if <see langword="null"/></param>
    public MeterSsfTransmitterMetrics(IMeterFactory meterFactory, TimeProvider? timeProvider = null)
        : this((meterFactory ?? throw new ArgumentNullException(nameof(meterFactory))).Create(MeterName), timeProvider)
    {
    }

    /// <param name="meter">the meter to record to; the caller owns it</param>
    /// <param name="timeProvider">tells how old the counts of the outbox are, the system clock if <see langword="null"/></param>
    public MeterSsfTransmitterMetrics(Meter meter, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(meter);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _events = meter.CreateCounter<long>("easyssf.transmitter.events", description: "SETs made for a stream");
        _suppressed = meter.CreateCounter<long>("easyssf.transmitter.events.suppressed", description: "Events a stream did not get");
        _push = meter.CreateHistogram<double>("easyssf.transmitter.push", unit: "s", description: "Push requests and how long receivers took");
        _deadLetters = meter.CreateCounter<long>("easyssf.transmitter.dead.letters", description: "SETs that were given up");
        _pollRequests = meter.CreateCounter<long>("easyssf.transmitter.poll.requests", description: "Poll requests");
        _pollServed = meter.CreateCounter<long>("easyssf.transmitter.poll.served", description: "SETs handed out to polls");
        _pollAcknowledged = meter.CreateCounter<long>("easyssf.transmitter.poll.acknowledged", description: "SETs polls acknowledged");
        _pollRejected = meter.CreateCounter<long>("easyssf.transmitter.poll.rejected", description: "SETs polls reported an error for");
        _verifications = meter.CreateCounter<long>("easyssf.transmitter.verifications", description: "Verification events and refused requests for one");
        meter.CreateObservableGauge("easyssf.transmitter.outbox.entries", ObserveOutboxes, description: "Entries of the outbox right now");
    }

    /// <summary>
    /// For how long the counts of an outbox are given again without asking it, ten seconds by
    /// default; zero to ask with every reading.
    /// </summary>
    public TimeSpan OutboxCountsMaxAge { get; set; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    public void TransmitterStarted(string issuer, ISsfOutboxStore outbox)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentNullException.ThrowIfNull(outbox);
        _outboxes[issuer] = new OutboxCounts(outbox);
    }

    /// <inheritdoc/>
    public void TransmitterStopped(string issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        _outboxes.TryRemove(issuer, out _);
    }

    /// <inheritdoc/>
    public void EventQueued(string issuer, string receiver, bool pushed, string eventType)
    {
        _events.Add(1, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("delivery", Delivery(pushed)), Tag("event", SsfEventTypes.AliasOf(eventType)));
    }

    /// <inheritdoc/>
    public void EventSuppressed(string issuer, string receiver, SsfSuppressReason reason)
    {
        _suppressed.Add(1, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("reason", reason switch
        {
            SsfSuppressReason.StreamDisabled => "stream_disabled",
            SsfSuppressReason.EventNotRequested => "event_not_requested",
            SsfSuppressReason.Subject => "subject",
            SsfSuppressReason.Filter => "filter",
            _ => "duplicate",
        }));
    }

    /// <inheritdoc/>
    public void Pushed(string issuer, string receiver, SsfPushMetricOutcome outcome, TimeSpan duration)
    {
        _push.Record(duration.TotalSeconds, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("outcome", outcome switch
        {
            SsfPushMetricOutcome.Delivered => "delivered",
            SsfPushMetricOutcome.Refused => "refused",
            SsfPushMetricOutcome.Orphaned => "orphaned",
            _ => "retry",
        }));
    }

    /// <inheritdoc/>
    public void DeadLettered(string issuer, string receiver, bool pushed, string cause)
    {
        _deadLetters.Add(1, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("delivery", Delivery(pushed)), Tag("cause", cause));
    }

    /// <inheritdoc/>
    public void Polled(string issuer, string receiver, int served, int acknowledged, int rejected)
    {
        KeyValuePair<string, object?>[] tags = [Tag("transmitter", issuer), Tag("receiver", receiver)];
        _pollRequests.Add(1, tags);
        _pollServed.Add(served, tags);
        _pollAcknowledged.Add(acknowledged, tags);
        _pollRejected.Add(rejected, tags);
    }

    /// <inheritdoc/>
    public void VerificationRequested(string issuer, string receiver)
    {
        _verifications.Add(1, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("outcome", "requested"));
    }

    /// <inheritdoc/>
    public void VerificationRefused(string issuer, string receiver)
    {
        _verifications.Add(1, Tag("transmitter", issuer), Tag("receiver", receiver), Tag("outcome", "refused"));
    }

    private IEnumerable<Measurement<long>> ObserveOutboxes()
    {
        List<Measurement<long>> measurements = [];
        long now = _timeProvider.GetTimestamp();
        foreach ((string issuer, OutboxCounts counts) in _outboxes)
        {
            counts.RefreshIfOlderThan(OutboxCountsMaxAge, now, _timeProvider);
            foreach (((bool pushed, SsfOutboxStatus status), long count) in counts.Last)
            {
                measurements.Add(new Measurement<long>(count, Tag("transmitter", issuer), Tag("delivery", Delivery(pushed)), Tag("status", status switch
                {
                    SsfOutboxStatus.Pending => "pending",
                    SsfOutboxStatus.Held => "held",
                    SsfOutboxStatus.Delivered => "delivered",
                    _ => "dead_letter",
                })));
            }
        }
        return measurements;
    }

    private static string Delivery(bool pushed)
    {
        return pushed ? "push" : "poll";
    }

    private static KeyValuePair<string, object?> Tag(string name, string value)
    {
        return new KeyValuePair<string, object?>(name, value);
    }

    /// <summary>
    /// The counts of one outbox as they were last read. A reading does not wait for the outbox:
    /// it starts the next read and gives what the last one found.
    /// </summary>
    private sealed class OutboxCounts(ISsfOutboxStore outbox)
    {
        private long _readAt = long.MinValue;

        private int _reading;

        public IReadOnlyDictionary<(bool Pushed, SsfOutboxStatus Status), long> Last { get; private set; } =
            new Dictionary<(bool Pushed, SsfOutboxStatus Status), long>();

        public void RefreshIfOlderThan(TimeSpan maxAge, long now, TimeProvider timeProvider)
        {
            long readAt = Volatile.Read(ref _readAt);
            if (readAt != long.MinValue && timeProvider.GetElapsedTime(readAt, now) < maxAge)
            {
                return;
            }
            if (Interlocked.Exchange(ref _reading, 1) == 1)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    Last = await outbox.CountAsync().ConfigureAwait(false);
                    Volatile.Write(ref _readAt, timeProvider.GetTimestamp());
                }
                catch (Exception)
                {
                    // the outbox is away: the health check says so, the gauge keeps what it had
                    Volatile.Write(ref _readAt, timeProvider.GetTimestamp());
                }
                finally
                {
                    Volatile.Write(ref _reading, 0);
                }
            });
        }
    }
}
