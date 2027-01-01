using System.Diagnostics.Metrics;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What a transmitter records with <c>System.Diagnostics.Metrics</c>, and the health of its
/// outbox.
/// </summary>
public sealed class SsfTransmitterMetricsTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly Meter _meter = new("EasySsf.Transmitter.Tests." + Guid.NewGuid().ToString("N"));

    private readonly MeterListener _listener = new();

    private readonly List<string> _recorded = [];

    private readonly MeterSsfTransmitterMetrics _metrics;

    private readonly TransmitterFixture _fixture;

    public SsfTransmitterMetricsTests()
    {
        _metrics = new MeterSsfTransmitterMetrics(_meter) { OutboxCountsMaxAge = TimeSpan.Zero };
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == _meter)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value.ToString(), tags));
        _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, "t", tags));
        _listener.Start();
        _fixture = new TransmitterFixture(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            TimeProvider = settings.TimeProvider,
            EventsSupported = settings.EventsSupported,
            Outbox = new SsfOutboxSettings { Backoff = [TimeSpan.FromSeconds(1)] },
        }, metrics: _metrics);
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        _listener.Dispose();
        _meter.Dispose();
    }

    private void Record(Instrument instrument, string value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        List<string> said = [];
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            // every instrument names its transmitter, which is not repeated here
            if (tag.Key == "transmitter")
            {
                Assert.Equal(TransmitterFixture.Issuer, tag.Value);
            }
            else
            {
                said.Add(tag.Key + "=" + tag.Value);
            }
        }
        lock (_recorded)
        {
            _recorded.Add(instrument.Name["easyssf.transmitter.".Length..] + " " + value + " " + string.Join(",", said));
        }
    }

    private string[] Recorded()
    {
        lock (_recorded)
        {
            string[] recorded = [.. _recorded];
            _recorded.Clear();
            return recorded;
        }
    }

    private Task<int> PublishAsync(string eventType = "CaepSessionRevoked", string? key = null)
    {
        return _fixture.Transmitter.PublishAsync(SsfCaepEvent.Of(eventType, null)!, Alice, new SsfPublication(IdempotencyKey: key));
    }

    [Fact]
    public async Task EventsThatAreQueuedAndTheOnesAStreamDoesNotGetAreCounted()
    {
        string streamId = await _fixture.CreateStreamAsync(
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\"]}");
        await PublishAsync(key: "logout-1");
        Assert.Equal(["events 1 receiver=receiver,delivery=poll,event=CaepSessionRevoked"], Recorded());
        // the same event under its key, an event the stream did not ask for, a subject it left out
        await PublishAsync(key: "logout-1");
        await PublishAsync("CaepCredentialChange");
        await _fixture.CallAsync("POST", "/subjects/remove", Token, "{\"stream_id\":\"" + streamId + "\",\"subject\":" + Alice.Raw.GetRawText() + "}");
        await PublishAsync();
        Assert.Equal(["events.suppressed 1 receiver=receiver,reason=duplicate", "events.suppressed 1 receiver=receiver,reason=event_not_requested",
            "events.suppressed 1 receiver=receiver,reason=subject"], Recorded());
        await _fixture.CallAsync("POST", "/subjects/add", Token, "{\"stream_id\":\"" + streamId + "\",\"subject\":" + Alice.Raw.GetRawText() + "}");
        await _fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"disabled\"}");
        Recorded();
        await PublishAsync();
        Assert.Equal(["events.suppressed 1 receiver=receiver,reason=stream_disabled"], Recorded());
    }

    [Fact]
    public async Task PushesAreTimedByTheirOutcomeAndWhatIsGivenUpIsCounted()
    {
        await _fixture.CreatePushStreamAsync();
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Delivered, null, null));
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Rejected, "The receiver answered with invalid_request", null));
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
        await PublishAsync();
        await _fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(["events 1 receiver=receiver,delivery=push,event=CaepSessionRevoked", "push t receiver=receiver,outcome=delivered"], Recorded());
        await PublishAsync();
        await _fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(["push t receiver=receiver,outcome=refused", "dead.letters 1 receiver=receiver,delivery=push,cause=refused"], Recorded()[1..]);
        await PublishAsync();
        await _fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(["push t receiver=receiver,outcome=retry"], Recorded()[1..]);
        // the last attempt
        _fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await _fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(["push t receiver=receiver,outcome=retry", "dead.letters 1 receiver=receiver,delivery=push,cause=attempts"], Recorded());
    }

    [Fact]
    public async Task PollsAndVerificationsAreCounted()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await PublishAsync();
        await PublishAsync();
        Recorded();
        (List<string> jtis, _) = await _fixture.PollAsync(streamId);
        Assert.Equal(["poll.requests 1 receiver=receiver", "poll.served 2 receiver=receiver", "poll.acknowledged 0 receiver=receiver",
            "poll.rejected 0 receiver=receiver"], Recorded());
        // what was settled is counted, not what the request names: nobody waits for "unknown"
        await _fixture.PollAsync(streamId, "{\"ack\":[\"" + jtis[0] + "\",\"unknown\"],\"setErrs\":{\"" + jtis[1] + "\":{\"err\":\"invalid_key\"}}}");
        Assert.Equal(["dead.letters 1 receiver=receiver,delivery=poll,cause=reported", "poll.requests 1 receiver=receiver", "poll.served 0 receiver=receiver",
            "poll.acknowledged 1 receiver=receiver", "poll.rejected 1 receiver=receiver"], Recorded());

        string verify = "{\"stream_id\":\"" + streamId + "\"}";
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        Assert.Equal(429, (await _fixture.CallAsync("POST", "/verify", Token, verify)).Status);
        Assert.Equal(["events 1 receiver=receiver,delivery=poll,event=SsfStreamVerification", "verifications 1 receiver=receiver,outcome=requested",
            "verifications 1 receiver=receiver,outcome=refused"], Recorded());
    }

    [Fact]
    public async Task EntriesOfTheOutboxAreCountedWhileTheTransmitterRuns()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await PublishAsync();
        await PublishAsync();
        (List<string> jtis, _) = await _fixture.PollAsync(streamId);
        await _fixture.PollAsync(streamId, "{\"ack\":[\"" + jtis[0] + "\"]}");
        Recorded();
        // not before it was started, and not after it was stopped
        _listener.RecordObservableInstruments();
        Assert.Empty(Recorded());
        _fixture.Transmitter.Start();
        // the outbox is asked in the background: a reading gives what the last one found
        await Eventually.UntilAsync(() =>
        {
            _listener.RecordObservableInstruments();
            return Recorded().Order().SequenceEqual(["outbox.entries 1 delivery=poll,status=delivered", "outbox.entries 1 delivery=poll,status=pending"]);
        });
        await _fixture.Transmitter.StopAsync();
        _listener.RecordObservableInstruments();
        Assert.Empty(Recorded());
    }

    [Fact]
    public async Task OutboxThatCannotBeReadIsNotHealthyAndIsNotAskedEveryTime()
    {
        TestClock clock = new();
        Unreachable outbox = new();
        SsfOutboxHealth health = new(outbox, TimeSpan.FromSeconds(10), clock);
        Assert.Null(await health.FailureAsync());
        outbox.Away = true;
        // the answer of before, for ten seconds
        Assert.Null(await health.FailureAsync());
        Assert.Equal(1, outbox.Asked);
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.IsType<IOException>(await health.FailureAsync());
        Assert.IsType<IOException>(await health.FailureAsync());
        Assert.Equal(2, outbox.Asked);
        outbox.Away = false;
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Null(await health.FailureAsync());
        // asked every time
        SsfOutboxHealth eager = new(outbox, TimeSpan.Zero, clock);
        await eager.FailureAsync();
        await eager.FailureAsync();
        Assert.Equal(5, outbox.Asked);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfOutboxHealth(outbox, TimeSpan.FromSeconds(-1)));
    }

    /// <summary>
    /// An outbox whose database is away.
    /// </summary>
    internal sealed class Unreachable : ISsfOutboxStore
    {
        private readonly InMemorySsfOutboxStore _outbox = new();

        public bool Away { get; set; }

        public int Asked { get; private set; }

        public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default)
        {
            Asked++;
            return Away ? throw new IOException("connection to db.internal:5432 refused for user ssf") : _outbox.ContainsAsync(streamId, jti, cancellationToken);
        }

        public ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            return _outbox.AddAsync(entry, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptStreams = null, CancellationToken cancellationToken = default)
        {
            return _outbox.ClaimDueAsync(kind, now, limit, exceptStreams, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
        {
            return _outbox.WaitingAsync(streamId, limit, cancellationToken);
        }

        public ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            return _outbox.UpdateAsync(entry, cancellationToken);
        }

        public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default)
        {
            return _outbox.RemoveAsync(streamId, jti, cancellationToken);
        }

        public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
        {
            return _outbox.RetargetAsync(streamId, pushed, cancellationToken);
        }

        public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _outbox.HoldAsync(streamId, cancellationToken);
        }

        public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _outbox.ReleaseAsync(streamId, cancellationToken);
        }

        public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default)
        {
            return _outbox.DiscardAsync(streamId, everything, cancellationToken);
        }

        public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default)
        {
            return _outbox.PurgeAsync(kind, deliveredBefore, deadBefore, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            return _outbox.ListAsync(cancellationToken);
        }
    }
}
