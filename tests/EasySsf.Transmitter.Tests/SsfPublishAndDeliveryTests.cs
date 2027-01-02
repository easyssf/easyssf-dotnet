using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Outbox;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Publishing, the outbox, and what a stream that is paused or disabled does to what waits.
/// </summary>
public sealed class SsfPublishAndDeliveryTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly TransmitterFixture _fixture = new();

    private SsfTransmitter Transmitter => _fixture.Transmitter;

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        return _fixture.DisposeAsync().AsTask();
    }

    private static ISsfEvent SessionRevoked()
    {
        return SsfCaepEvent.Of("CaepSessionRevoked", EasySsf.Core.Support.SsfJson.Parse("{\"event_timestamp\":1700000000}"))!;
    }

    private Task SetStatusAsync(string streamId, string status)
    {
        return _fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"" + status + "\"}");
    }

    private async Task<List<SsfOutboxEntry>> EntriesAsync()
    {
        return [.. await Transmitter.Outbox.ListAsync()];
    }

    // ---- what must not be delivered

    [Fact]
    public async Task EventTheTransmitterDoesNotSupportOrWithoutASubjectIsRefused()
    {
        await _fixture.CreateStreamAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Transmitter.PublishAsync(SsfGenericEvent.Of("https://events.example/custom", null), Alice));
        await Assert.ThrowsAsync<ArgumentException>(() => Transmitter.PublishAsync(SessionRevoked(), SsfSubject.Empty));
        Assert.Empty(await EntriesAsync());
    }

    [Fact]
    public async Task EventGoesOnlyToTheStreamsThatHaveTheSubjectAndTheEventType()
    {
        string all = await _fixture.CreateStreamAsync();
        string credentialsOnly = await _fixture.CreateStreamAsync(
            "{\"events_requested\":[\"https://schemas.openid.net/secevent/caep/event-type/credential-change\"]}", TransmitterFixture.OtherToken);
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice));
        Assert.Equal([all], (await EntriesAsync()).Select(entry => entry.StreamId));
        Assert.Empty((await _fixture.PollAsync(credentialsOnly, token: TransmitterFixture.OtherToken)).Jtis);

        // a subject that was removed is left out, others are not
        await _fixture.CallAsync("POST", "/subjects/remove", Token, "{\"stream_id\":\"" + all + "\",\"subject\":" + Alice.Raw.GetRawText() + "}");
        Assert.Equal(0, await Transmitter.PublishAsync(SessionRevoked(), Alice));
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), SsfSubject.ForIssSub("https://idp.example", "bob")));
        await _fixture.CallAsync("POST", "/subjects/add", Token, "{\"stream_id\":\"" + all + "\",\"subject\":" + Alice.Raw.GetRawText() + "}");
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice));
    }

    [Fact]
    public async Task StreamOfATransmitterWithoutDefaultSubjectsGetsOnlyWhatItsReceiverAdded()
    {
        await using TransmitterFixture none = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            DefaultSubjects = SsfTransmitterSettings.DefaultSubjectsNone,
        });
        string streamId = await none.CreateStreamAsync();
        Assert.Equal(0, await none.Transmitter.PublishAsync(SessionRevoked(), Alice));
        await none.CallAsync("POST", "/subjects/add", Token, "{\"stream_id\":\"" + streamId + "\",\"subject\":" + Alice.Raw.GetRawText() + "}");
        Assert.Equal(1, await none.Transmitter.PublishAsync(SessionRevoked(), Alice));
        // a stream that follows a user is told of an event about a session of that user
        Assert.Equal(1, await none.Transmitter.PublishAsync(SessionRevoked(),
            SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"), SsfSubjectIdentifiers.Opaque("session-1"))));
        Assert.Equal(0, await none.Transmitter.PublishAsync(SessionRevoked(), SsfSubject.ForIssSub("https://idp.example", "bob")));
        Assert.Equal("NONE", none.Transmitter.Metadata.DefaultSubjects);
    }

    [Fact]
    public async Task SetTheReceiverReportsAnErrorForIsNotSentAgain()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        List<string> jtis = (await _fixture.PollAsync(streamId)).Jtis;
        Assert.Equal(2, jtis.Count);
        // not acknowledged: handed out again
        Assert.Equal(jtis, (await _fixture.PollAsync(streamId)).Jtis);

        (List<string> left, _) = await _fixture.PollAsync(streamId,
            "{\"ack\":[\"" + jtis[0] + "\"],\"setErrs\":{\"" + jtis[1] + "\":{\"err\":\"invalid_key\",\"description\":\"<script>\"}}}");
        Assert.Empty(left);
        List<SsfOutboxEntry> entries = await EntriesAsync();
        Assert.Equal(SsfOutboxStatus.Delivered, entries.Single(entry => entry.Jti == jtis[0]).Status);
        SsfOutboxEntry refused = entries.Single(entry => entry.Jti == jtis[1]);
        Assert.Equal(SsfOutboxStatus.Dead, refused.Status);
        // the code of the receiver, not what else it sent
        Assert.Equal("The receiver reported invalid_key", refused.LastError);
    }

    [Fact]
    public async Task PollRequestThatCannotBeReadAcknowledgesNothing()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        string jti = Assert.Single((await _fixture.PollAsync(streamId)).Jtis);
        // read to its end before anything is acknowledged; a maxEvents that only looks good as an int
        foreach (string body in new[]
        {
            "{\"ack\":[\"" + jti + "\"],\"maxEvents\":1.5}",
            "{\"ack\":[\"" + jti + "\"],\"maxEvents\":1e400}",
            "{\"ack\":[\"" + jti + "\"],\"maxEvents\":-1}",
            "{\"ack\":[\"" + jti + "\"],\"maxEvents\":\"1\"}",
            "{\"ack\":[\"" + jti + "\"],\"returnImmediately\":\"yes\"}",
            "{\"ack\":[\"" + jti + "\"],\"setErrs\":[]}",
            "{\"ack\":[\"" + jti + "\",1]}",
            "{\"ack\":\"" + jti + "\"}",
            "[]",
        })
        {
            Assert.Equal(400, (await _fixture.CallAsync("POST", "/poll/" + streamId, Token, body)).Status);
        }
        Assert.Equal([jti], (await _fixture.PollAsync(streamId)).Jtis);
    }

    [Fact]
    public async Task SetQueuedForAStreamAsItWasBeforeItWasDisabledIsNotDeliveredAfterItIsEnabledAgain()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await SetStatusAsync(streamId, "disabled");
        await SetStatusAsync(streamId, "enabled");
        // a publisher that read the stream before it was disabled queues its SET afterwards: the
        // SET carries the generation of the stream as it was read
        SsfOutboxEntry late = new(streamId, "late", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, _fixture.Clock.GetUtcNow(), null, _fixture.Clock.GetUtcNow(), null);
        Assert.True(await Transmitter.Outbox.AddAsync(late));
        await Transmitter.PublishAsync(SessionRevoked(), Alice);

        (List<string> handedOut, bool more) = await _fixture.PollAsync(streamId, "{\"maxEvents\":1}");
        // the one of the stream as it is, and no place lost to the one that was dropped
        Assert.Single(handedOut);
        Assert.DoesNotContain("late", handedOut);
        Assert.False(more);
        Assert.DoesNotContain(await EntriesAsync(), entry => entry.Jti == "late");
    }

    /// <summary>
    /// A stream that is disabled and enabled again between the reads of a poll: the answer is made
    /// of what the last read found, the SETs of the stream as it is, all of them and no other.
    /// </summary>
    [Fact]
    public async Task PollThatReadsAgainAnswersWithTheSetsOfTheStreamAsItIs()
    {
        ChangingOutbox outbox = new();
        EasySsf.Transmitter.Stream.InMemorySsfStreamStore streams = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings(TransmitterFixture.Issuer) { EventsSupported = ["CaepSessionRevoked"] },
            _fixture.Signer, new SsfTransmitterParts { OutboxStore = outbox, StreamStore = streams });
        string streamId = (await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{}"))).StreamId!;
        await transmitter.PublishAsync(SessionRevoked(), Alice);
        string before = Assert.Single(await outbox.ListAsync()).Jti;
        // after the poll has read the SETs that wait, and before it looks at the stream
        outbox.AfterRead(1, async () =>
        {
            await transmitter.UpdateStatusAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"disabled\"}"));
            await transmitter.UpdateStatusAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}"));
            // the publisher of the first SET, late
            await outbox.AddAsync(new SsfOutboxEntry(streamId, "late", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
                SsfOutboxStatus.Pending, 0, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, null));
            await transmitter.PublishAsync(SessionRevoked(), Alice);
            await transmitter.PublishAsync(SessionRevoked(), Alice);
        });

        JsonObject response = await transmitter.PollAsync("receiver", streamId, EasySsf.Core.Support.SsfJson.Parse("{\"maxEvents\":5}"));

        List<string> handedOut = response["sets"]!.AsObject().Select(set => set.Key).ToList();
        List<string> ofTheStreamAsItIs = (await outbox.ListAsync()).Select(entry => entry.Jti).ToList();
        Assert.Equal(2, handedOut.Count);
        Assert.Equal(ofTheStreamAsItIs, handedOut);
        Assert.DoesNotContain(before, handedOut);
        Assert.DoesNotContain("late", handedOut);
        Assert.False(response["moreAvailable"]!.GetValue<bool>());
        Assert.True(outbox.Reads >= 2);
    }

    /// <summary>
    /// A receiver that polls a stream with a backlog: the poll reads what it acknowledges and what
    /// it hands out, and one SET more to say whether there is more, not everything that waits.
    /// </summary>
    [Fact]
    public async Task PollReadsWhatItSettlesAndHandsOutAndNotAllThatWaits()
    {
        ChangingOutbox outbox = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings(TransmitterFixture.Issuer) { EventsSupported = ["CaepSessionRevoked"] },
            _fixture.Signer, new SsfTransmitterParts { OutboxStore = outbox });
        string streamId = (await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{}"))).StreamId!;
        for (int i = 0; i < 50; i++)
        {
            await transmitter.PublishAsync(SessionRevoked(), Alice);
        }
        List<string> jtis = (await outbox.ListAsync()).Select(entry => entry.Jti).ToList();
        outbox.EntriesRead = 0;

        // a request that only acknowledges (RFC 8936, section 2.4.2)
        JsonObject acknowledged = await transmitter.PollAsync("receiver", streamId,
            EasySsf.Core.Support.SsfJson.Parse("{\"maxEvents\":0,\"ack\":[\"" + jtis[0] + "\",\"" + jtis[1] + "\",\"nobody-waits-for-this\"]}"));
        Assert.Empty(acknowledged["sets"]!.AsObject());
        Assert.True(acknowledged["moreAvailable"]!.GetValue<bool>());
        // the two it settled, and one to know that there is more
        Assert.InRange(outbox.EntriesRead, 1, 3);
        Assert.Equal(48, (await outbox.ListAsync()).Count(entry => entry.Status == SsfOutboxStatus.Pending));

        outbox.EntriesRead = 0;
        JsonObject some = await transmitter.PollAsync("receiver", streamId, EasySsf.Core.Support.SsfJson.Parse("{\"maxEvents\":3}"));
        Assert.Equal(jtis.Skip(2).Take(3), some["sets"]!.AsObject().Select(set => set.Key));
        Assert.True(some["moreAvailable"]!.GetValue<bool>());
        Assert.InRange(outbox.EntriesRead, 3, 4);
    }

    /// <summary>
    /// A publication looks at the SET it queued, not at everything that waits for the stream: the
    /// stream may have changed since the publisher read it, and only that SET can be wrong for it.
    /// </summary>
    [Fact]
    public async Task PublicationPutsItsOwnSetRightAgainstTheStreamAndReadsNoOther()
    {
        ChangingOutbox outbox = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings(TransmitterFixture.Issuer) { EventsSupported = ["CaepSessionRevoked"] },
            _fixture.Signer, new SsfTransmitterParts { OutboxStore = outbox });
        string streamId = (await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{}"))).StreamId!;
        for (int i = 0; i < 20; i++)
        {
            await transmitter.PublishAsync(SessionRevoked(), Alice);
        }
        outbox.EntriesRead = 0;
        await transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.InRange(outbox.EntriesRead, 0, 1);
        HashSet<string> before = [.. (await outbox.ListAsync()).Select(entry => entry.Jti)];

        // the stream is paused after the publisher read it and before its SET is queued: held with the others
        outbox.BeforeNextAdd(() => transmitter.UpdateStatusAsync("receiver",
            EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"paused\"}")));
        await transmitter.PublishAsync(SessionRevoked(), Alice);
        SsfOutboxEntry late = Assert.Single(await outbox.ListAsync(), entry => !before.Contains(entry.Jti) && !entry.AboutStream);
        Assert.Equal(SsfOutboxStatus.Held, late.Status);

        // and disabled: the SET of the stream as it was is dropped
        await transmitter.UpdateStatusAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"enabled\"}"));
        before = [.. (await outbox.ListAsync()).Select(entry => entry.Jti)];
        outbox.BeforeNextAdd(() => transmitter.UpdateStatusAsync("receiver",
            EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"status\":\"disabled\"}")));
        await transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.DoesNotContain(await outbox.ListAsync(), entry => !entry.AboutStream);
    }

    private const string ToPoll = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}";

    private const string ToPush = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}";

    /// <summary>
    /// A transmitter with one pushed stream and a SET that waits to be pushed for it though the
    /// stream is polled by now, as a SET that was queued in a transaction which committed after
    /// the change of the stream: the change did not see it.
    /// </summary>
    private async Task<(SsfTransmitter Transmitter, string StreamId, string Jti)> WithASetToPushForAStreamThatIsPolledAsync(ChangingOutbox outbox,
        RecordingPusher pusher)
    {
        SsfTransmitter transmitter = new(
            new SsfTransmitterSettings(TransmitterFixture.Issuer)
            {
                EventsSupported = ["CaepSessionRevoked"],
                // a single attempt: one that is counted gives the SET up
                Outbox = new SsfOutboxSettings { Backoff = [] },
            },
            _fixture.Signer, new SsfTransmitterParts { OutboxStore = outbox, Pusher = pusher });
        string streamId = (await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse(ToPush))).StreamId!;
        await transmitter.UpdateStreamAsync("receiver", WithStreamId(ToPoll, streamId), false);
        await transmitter.DeliverDueAsync();
        pusher.Pushes.Clear();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await outbox.AddAsync(new SsfOutboxEntry(streamId, "late", "a.b.c", EasySsf.Core.Event.SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, now, null, now, null, true));
        return (transmitter, streamId, "late");
    }

    private static JsonElement WithStreamId(string request, string streamId)
    {
        return EasySsf.Core.Support.SsfJson.Parse("{\"stream_id\":\"" + streamId + "\"," + request[1..]);
    }

    /// <summary>
    /// The hand-over to the poll may fail, a store that is away for a moment. That is no attempt
    /// to push: with a single attempt allowed the SET would be given up without ever having been
    /// pushed, and nothing would move it to the poll afterwards. The look goes on, and what it
    /// logs quotes no text of the store.
    /// </summary>
    [Fact]
    public async Task HandOverToThePollThatFailsCostsNoAttemptAndGivesNoSetUp()
    {
        ChangingOutbox outbox = new();
        RecordingPusher pusher = new();
        (SsfTransmitter transmitter, string streamId, string jti) = await WithASetToPushForAStreamThatIsPolledAsync(outbox, pusher);
        await using SsfTransmitter disposed = transmitter;

        outbox.FailNextRetarget = true;
        Assert.Equal(0, await transmitter.DeliverDueAsync());
        Assert.False(outbox.FailNextRetarget);
        SsfOutboxEntry waiting = (await outbox.FindAsync(streamId, jti))!;
        Assert.Equal(SsfOutboxStatus.Pending, waiting.Status);
        Assert.Equal(0, waiting.Attempts);
        Assert.Empty(pusher.Pushes);

        // the store is back: the next look hands the SET over, and a poll has it
        Assert.Equal(0, await transmitter.DeliverDueAsync());
        Assert.Empty(pusher.Pushes);
        JsonObject polled = await transmitter.PollAsync("receiver", streamId, EasySsf.Core.Support.SsfJson.Parse("{\"returnImmediately\":true}"));
        Assert.Equal([jti], polled["sets"]!.AsObject().Select(set => set.Key));
    }

    /// <summary>
    /// The SET is handed over for the stream as it is under the lock of the streams, not as the
    /// look read it: a stream that is pushed to again by then keeps its SET to push, and no SET
    /// waits for a poll nobody makes.
    /// </summary>
    [Fact]
    public async Task SetIsHandedOverForTheStreamAsItIsThenAndNotAsTheLookReadIt()
    {
        ChangingOutbox outbox = new();
        RecordingPusher pusher = new();
        (SsfTransmitter transmitter, string streamId, string jti) = await WithASetToPushForAStreamThatIsPolledAsync(outbox, pusher);
        await using SsfTransmitter disposed = transmitter;

        // after the look read the stream as polled and let go of the SET, before it hands it over
        outbox.AfterNextUpdate = async () => await transmitter.UpdateStreamAsync("receiver", WithStreamId(ToPush, streamId), false);
        await transmitter.DeliverDueAsync();
        Assert.Null(outbox.AfterNextUpdate);
        SsfOutboxEntry waiting = (await outbox.FindAsync(streamId, jti))!;
        Assert.True(waiting.Pushed || waiting.Status == SsfOutboxStatus.Delivered);
        await transmitter.DeliverDueAsync();
        Assert.Contains(pusher.Pushes, push => push.Set == "a.b.c");
    }

    /// <summary>
    /// An outbox that lets a test do something right after one of its reads, and counts what a
    /// poll read of it.
    /// </summary>
    private sealed class ChangingOutbox : ISsfOutboxStore
    {
        private readonly InMemorySsfOutboxStore _store = new();

        private int _at;

        private Func<Task>? _then;

        public int Reads { get; private set; }

        /// <summary>
        /// How many entries the transmitter was given by the reads of a poll.
        /// </summary>
        public int EntriesRead { get; set; }

        public void AfterRead(int read, Func<Task> then)
        {
            _at = Reads + read;
            _then = then;
        }

        public async ValueTask<IReadOnlyList<SsfOutboxEntry>> WaitingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<SsfOutboxEntry> waiting = await _store.WaitingAsync(streamId, limit, cancellationToken);
            EntriesRead += waiting.Count;
            if (++Reads == _at && _then is { } then)
            {
                _then = null;
                await then();
            }
            return waiting;
        }

        public async ValueTask<IReadOnlyList<SsfOutboxEntry>> PendingAsync(string streamId, int limit, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<SsfOutboxEntry> pending = await _store.PendingAsync(streamId, limit, cancellationToken);
            EntriesRead += pending.Count;
            if (++Reads == _at && _then is { } then)
            {
                _then = null;
                await then();
            }
            return pending;
        }

        /// <summary>
        /// Does something once, before the next entry is looked up.
        /// </summary>
        public Func<Task>? BeforeNextFind { get; set; }

        public async ValueTask<SsfOutboxEntry?> FindAsync(string streamId, string jti, CancellationToken cancellationToken = default)
        {
            if (BeforeNextFind is { } first)
            {
                BeforeNextFind = null;
                await first();
            }
            SsfOutboxEntry? entry = await _store.FindAsync(streamId, jti, cancellationToken);
            EntriesRead += (entry is null) ? 0 : 1;
            return entry;
        }

        private Func<Task>? _beforeAdd;

        /// <summary>
        /// Does something once, after a publisher read its stream and before its SET is queued.
        /// </summary>
        public void BeforeNextAdd(Func<Task> first)
        {
            _beforeAdd = first;
        }

        public async ValueTask<bool> AddAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            if (!entry.AboutStream && Interlocked.Exchange(ref _beforeAdd, null) is { } first)
            {
                await first();
            }
            return await _store.AddAsync(entry, cancellationToken);
        }

        public ValueTask<bool> ContainsAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.ContainsAsync(streamId, jti, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ClaimDueAsync(string kind, DateTimeOffset now, int limit, IReadOnlyCollection<string>? exceptStreams = null, CancellationToken cancellationToken = default) => _store.ClaimDueAsync(kind, now, limit, exceptStreams, cancellationToken);

        /// <summary>
        /// Does something once, right after the next entry was written back.
        /// </summary>
        public Func<Task>? AfterNextUpdate { get; set; }

        public async ValueTask<bool> UpdateAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            bool updated = await _store.UpdateAsync(entry, cancellationToken);
            if (AfterNextUpdate is { } then)
            {
                AfterNextUpdate = null;
                await then();
            }
            return updated;
        }

        public ValueTask RemoveAsync(string streamId, string jti, CancellationToken cancellationToken = default) => _store.RemoveAsync(streamId, jti, cancellationToken);

        /// <summary>
        /// Whether the next move of what waits for a stream fails, as with a store that is away.
        /// </summary>
        public bool FailNextRetarget { get; set; }

        public ValueTask RetargetAsync(string streamId, bool pushed, CancellationToken cancellationToken = default)
        {
            if (FailNextRetarget)
            {
                FailNextRetarget = false;
                throw new InvalidOperationException("Host=db.internal;Database=outbox is away");
            }
            return _store.RetargetAsync(streamId, pushed, cancellationToken);
        }

        public ValueTask HoldAsync(string streamId, CancellationToken cancellationToken = default) => _store.HoldAsync(streamId, cancellationToken);

        public ValueTask ReleaseAsync(string streamId, CancellationToken cancellationToken = default) => _store.ReleaseAsync(streamId, cancellationToken);

        public ValueTask DiscardAsync(string streamId, bool everything, CancellationToken cancellationToken = default) => _store.DiscardAsync(streamId, everything, cancellationToken);

        public ValueTask PurgeAsync(string kind, DateTimeOffset deliveredBefore, DateTimeOffset deadBefore, CancellationToken cancellationToken = default) => _store.PurgeAsync(kind, deliveredBefore, deadBefore, cancellationToken);

        public ValueTask<IReadOnlyList<SsfOutboxEntry>> ListAsync(CancellationToken cancellationToken = default) => _store.ListAsync(cancellationToken);
    }

    [Fact]
    public async Task SetOfAnEarlierGenerationIsNotPushedEither()
    {
        string streamId = await _fixture.CreatePushStreamAsync();
        await SetStatusAsync(streamId, "disabled");
        await SetStatusAsync(streamId, "enabled");
        await Transmitter.Outbox.AddAsync(new SsfOutboxEntry(streamId, "late", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, _fixture.Clock.GetUtcNow(), null, _fixture.Clock.GetUtcNow(), null, true));
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.Equal(1, await Transmitter.DeliverDueAsync());
        Assert.DoesNotContain(_fixture.Pusher.Pushes, push => push.Set == "a.b.c");
        Assert.Single(_fixture.Pusher.Pushes);
        Assert.Single(await EntriesAsync());
    }

    [Fact]
    public async Task DisabledStreamKeepsNothingAndGetsNothing()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await SetStatusAsync(streamId, "disabled");
        // SSF 1.0, section 8.1.2: what waited is dropped, and what happens meanwhile is not kept
        Assert.Empty(await EntriesAsync());
        Assert.Equal(0, await Transmitter.PublishAsync(SessionRevoked(), Alice));
        await SetStatusAsync(streamId, "enabled");
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice));
        Assert.Single((await _fixture.PollAsync(streamId)).Jtis);
    }

    [Fact]
    public async Task PausedStreamHoldsItsEventsUntilItIsEnabledAgain()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await SetStatusAsync(streamId, "paused");
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
        Assert.All(await EntriesAsync(), entry => Assert.Equal(SsfOutboxStatus.Held, entry.Status));
        await SetStatusAsync(streamId, "enabled");
        Assert.Equal(2, (await _fixture.PollAsync(streamId)).Jtis.Count);
    }

    [Fact]
    public async Task StreamThatIsPausedOrDisabledHandsOutOnlyTheEventsAboutTheStream()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        // the application pauses the stream and the receiver is told (SSF 1.0, section 8.1.5)
        await Transmitter.SetStreamStatusAsync(streamId, SsfStreamState.Paused, "maintenance");
        string updated = Assert.Single((await _fixture.PollAsync(streamId)).Jtis);
        SsfOutboxEntry entry = (await EntriesAsync()).Single(e => e.Jti == updated);
        JsonObject claims = TransmitterFixture.Claims(entry.Set);
        JsonNode updatedEvent = claims["events"]![SsfEventTypes.SsfStreamUpdated]!;
        Assert.Equal("paused", updatedEvent["status"]!.GetValue<string>());
        Assert.Equal("maintenance", updatedEvent["reason"]!.GetValue<string>());
        Assert.Equal(streamId, claims["sub_id"]!["id"]!.GetValue<string>());

        // a receiver that changes its stream before it fetched still learns of the status
        await _fixture.CallAsync("PATCH", "/streams", Token, "{\"stream_id\":\"" + streamId + "\",\"description\":\"changed\"}");
        Assert.Equal([updated], (await _fixture.PollAsync(streamId)).Jtis);

        await Transmitter.SetStreamStatusAsync(streamId, SsfStreamState.Disabled, null);
        List<string> whileDisabled = (await _fixture.PollAsync(streamId)).Jtis;
        // both events about the stream, and not the session revoked that was held
        Assert.Equal(2, whileDisabled.Count);
        Assert.All(await EntriesAsync(), e => Assert.True(e.AboutStream));
        // a verification for a disabled stream gets none
        Assert.Equal(204, (await _fixture.CallAsync("POST", "/verify", Token, "{\"stream_id\":\"" + streamId + "\"}")).Status);
        Assert.Equal(2, (await _fixture.PollAsync(streamId)).Jtis.Count);
    }

    // ---- publishing

    [Fact]
    public async Task EventPublishedUnderAnIdempotencyKeyIsTheSameSetHoweverOftenItIsPublished()
    {
        string streamId = await _fixture.CreateStreamAsync();
        SsfPublication publication = new("txn-1", "order-4711");
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice, publication));
        Assert.Equal(0, await Transmitter.PublishAsync(SessionRevoked(), Alice, publication));
        string jti = Assert.Single((await _fixture.PollAsync(streamId)).Jtis);
        // also once it was delivered
        await _fixture.PollAsync(streamId, "{\"ack\":[\"" + jti + "\"]}");
        Assert.Equal(0, await Transmitter.PublishAsync(SessionRevoked(), Alice, publication));
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
        // another key is another SET, and without a key every publication is one
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice, new SsfPublication(IdempotencyKey: "order-4712")));
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice));
        Assert.Equal(64, jti.Length);
    }

    [Fact]
    public async Task SetIsSignedAndCarriesIssuerAudienceSubjectAndTxn()
    {
        string streamId = await _fixture.CreateStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice, new SsfPublication("txn-7"));
        await Transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", null)!, Alice, new SsfPublication("txn-7"));
        List<SsfOutboxEntry> entries = await EntriesAsync();
        Assert.Equal(2, entries.Count);
        string set = entries[0].Set;
        JsonObject header = (JsonObject)JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(set.Split('.')[0]))!;
        // RFC 8417, section 2.3
        Assert.Equal("secevent+jwt", header["typ"]!.GetValue<string>());
        Assert.Equal("RS256", header["alg"]!.GetValue<string>());
        Assert.Equal(_fixture.Signer.JwkSet()["keys"]![0]!["kid"]!.GetValue<string>(), header["kid"]!.GetValue<string>());
        SsfEventToken token = SsfEventToken.Parse(EasySsf.Core.Support.SsfJson.ToElement(TransmitterFixture.Claims(set)));
        Assert.Equal(TransmitterFixture.Issuer, token.Iss);
        Assert.Equal(["receiver"], token.Aud);
        Assert.Equal("txn-7", token.Txn);
        Assert.Equal("alice", SsfSubject.From(token.SubjectId).Subject);
        Assert.Equal(1700000000, token.Events[SsfEventTypes.CaepSessionRevoked].GetProperty("event_timestamp").GetInt64());
        // the events of one occurrence have one txn
        Assert.Equal("txn-7", TransmitterFixture.Claims(entries[1].Set)["txn"]!.GetValue<string>());
        Assert.NotEqual(entries[0].Jti, entries[1].Jti);
        Assert.NotNull(streamId);
    }

    [Fact]
    public async Task PollHandsOutAsManyAsAreAskedForAndSaysWhenThereAreMore()
    {
        string streamId = await _fixture.CreateStreamAsync();
        for (int i = 0; i < 3; i++)
        {
            await Transmitter.PublishAsync(SessionRevoked(), Alice);
        }
        (List<string> first, bool more) = await _fixture.PollAsync(streamId, "{\"maxEvents\":2,\"returnImmediately\":true}");
        Assert.Equal(2, first.Count);
        Assert.True(more);
        (List<string> second, more) = await _fixture.PollAsync(streamId, new JsonObject { ["ack"] = new JsonArray(first[0], first[1]) }.ToJsonString());
        Assert.Single(second);
        Assert.False(more);
        // only acknowledging
        (List<string> none, _) = await _fixture.PollAsync(streamId, "{\"maxEvents\":0,\"ack\":[\"" + second[0] + "\"]}");
        Assert.Empty(none);
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
    }

    // ---- push

    [Fact]
    public async Task PushThatFailsIsTriedAgainWithABackoffAndGivenUpInTheEnd()
    {
        await using TransmitterFixture fixture = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            TimeProvider = settings.TimeProvider,
            Outbox = new SsfOutboxSettings { Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)] },
        });
        string streamId = await fixture.CreatePushStreamAsync();
        for (int i = 0; i < 4; i++)
        {
            fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
        }
        await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.Equal(0, await fixture.Transmitter.DeliverDueAsync());
        Assert.Single(fixture.Pusher.Pushes);
        Assert.Equal(new Uri("https://receiver.example/ssf/push"), fixture.Pusher.Pushes[0].Endpoint);
        Assert.Equal("Bearer push-secret", fixture.Pusher.Pushes[0].Authorization);
        // not before the backoff is over
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Single(fixture.Pusher.Pushes);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(2, fixture.Pusher.Pushes.Count);
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(2, fixture.Pusher.Pushes.Count);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(3, fixture.Pusher.Pushes.Count);
        // the last delay is waited as well: one attempt more than there are delays
        Assert.Equal(SsfOutboxStatus.Pending, Assert.Single(await fixture.Transmitter.Outbox.ListAsync()).Status);
        fixture.Clock.Advance(TimeSpan.FromSeconds(29));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(3, fixture.Pusher.Pushes.Count);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(4, fixture.Pusher.Pushes.Count);
        // given up after the last attempt, and kept for a while
        SsfOutboxEntry dead = Assert.Single(await fixture.Transmitter.Outbox.ListAsync());
        Assert.Equal(SsfOutboxStatus.Dead, dead.Status);
        Assert.Equal(4, dead.Attempts);
        Assert.Equal("The receiver answered with status 503", dead.LastError);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(4, fixture.Pusher.Pushes.Count);
        Assert.Single(await fixture.Transmitter.Outbox.ListAsync());
        fixture.Clock.Advance(TimeSpan.FromDays(7));
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Empty(await fixture.Transmitter.Outbox.ListAsync());
        Assert.NotNull(streamId);
    }

    [Fact]
    public async Task ReceiverThatAnswersRetryAfterIsWaitedFor()
    {
        await _fixture.CreatePushStreamAsync();
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 429", TimeSpan.FromMinutes(10)));
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await Transmitter.DeliverDueAsync();
        _fixture.Clock.Advance(TimeSpan.FromMinutes(9));
        await Transmitter.DeliverDueAsync();
        Assert.Single(_fixture.Pusher.Pushes);
        _fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await Transmitter.DeliverDueAsync());
        Assert.Equal(SsfOutboxStatus.Delivered, Assert.Single(await EntriesAsync()).Status);
    }

    [Fact]
    public async Task SetTheReceiverRefusesWhenItIsPushedIsNotPushedAgain()
    {
        await _fixture.CreatePushStreamAsync();
        _fixture.Pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Rejected, "The receiver refused the SET with invalid_audience", null));
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await Transmitter.DeliverDueAsync();
        _fixture.Clock.Advance(TimeSpan.FromDays(1));
        await Transmitter.DeliverDueAsync();
        Assert.Single(_fixture.Pusher.Pushes);
        SsfOutboxEntry dead = Assert.Single(await EntriesAsync());
        Assert.Equal(SsfOutboxStatus.Dead, dead.Status);
        Assert.Contains("invalid_audience", dead.LastError);
    }

    [Fact]
    public async Task PausedStreamIsNotPushedToAndAStreamThatIsPolledNowIsNotEither()
    {
        string streamId = await _fixture.CreatePushStreamAsync();
        await Transmitter.PublishAsync(SessionRevoked(), Alice);
        await SetStatusAsync(streamId, "paused");
        await Transmitter.DeliverDueAsync();
        Assert.Empty(_fixture.Pusher.Pushes);
        await SetStatusAsync(streamId, "enabled");
        // the receiver asks for polling: what waits is handed to its poll
        await _fixture.CallAsync("PATCH", "/streams", Token, "{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        await Transmitter.DeliverDueAsync();
        Assert.Empty(_fixture.Pusher.Pushes);
        Assert.Single((await _fixture.PollAsync(streamId)).Jtis);
    }

    [Fact]
    public async Task SetsThatWaitForAPollDoNotKeepThePushedOnesFromBeingPushed()
    {
        await using TransmitterFixture fixture = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            TimeProvider = settings.TimeProvider,
            Outbox = new SsfOutboxSettings { BatchSize = 3 },
        });
        string polled = await fixture.CreateStreamAsync();
        for (int i = 0; i < 5; i++)
        {
            await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        }
        JsonObject push = new() { ["delivery"] = new JsonObject { ["method"] = "urn:ietf:rfc:8935", ["endpoint_url"] = "https://other.example/push" } };
        string pushed = await fixture.CreateStreamAsync(push.ToJsonString(), TransmitterFixture.OtherToken);
        await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        // five SETs wait for a poll, more than a batch: the one that is pushed is pushed all the same
        Assert.Equal(1, await fixture.Transmitter.DeliverDueAsync());
        Assert.Single(fixture.Pusher.Pushes);
        Assert.Equal(6, (await fixture.PollAsync(polled)).Jtis.Count);
        Assert.NotNull(pushed);
    }

    // ---- publishing inside a transaction of the application

    [Fact]
    public async Task SetPublishedInATransactionThatIsRolledBackIsNeverDelivered()
    {
        string streamId = await _fixture.CreateStreamAsync();
        using (TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice, new SsfPublication(IdempotencyKey: "order-1")));
            // not before the commit
            Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
            Assert.Empty(await EntriesAsync());
        }
        Assert.Empty((await _fixture.PollAsync(streamId)).Jtis);
        Assert.Empty(await EntriesAsync());
        // and the key is free again
        Assert.Equal(1, await Transmitter.PublishAsync(SessionRevoked(), Alice, new SsfPublication(IdempotencyKey: "order-1")));
    }

    [Fact]
    public async Task SetPublishedInATransactionIsPushedAfterTheCommitAndNotBefore()
    {
        // a transmitter that looks through its outbox once an hour: what pushes the SET is the
        // commit, and not a look that happens to come by. No bound on how soon, which a machine
        // that is busy would miss
        await using TransmitterFixture fixture = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            TimeProvider = settings.TimeProvider,
            EventsSupported = settings.EventsSupported,
            Outbox = new SsfOutboxSettings { Interval = TimeSpan.FromHours(1) },
        });
        await fixture.CreatePushStreamAsync();
        fixture.Transmitter.Start();
        using (TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
            await fixture.Transmitter.DeliverDueAsync();
            await Eventually.DuringAsync(() => fixture.Pusher.Pushes.Count == 0, TimeSpan.FromMilliseconds(200));
            scope.Complete();
        }
        // after the commit, without a look of the hour
        await Eventually.UntilAsync(() => fixture.Pusher.Pushes.Count >= 1, TimeSpan.FromSeconds(30));
        await fixture.Transmitter.StopAsync();
        Assert.Single(fixture.Pusher.Pushes);
    }

    /// <summary>
    /// A transmitter that was stopped is done with its stores: what it does in the background
    /// after a publication, putting the SET right against its stream, is over when
    /// <c>StopAsync</c> returns, and no statement of it runs against a database that is being
    /// closed or a file that is being removed.
    /// </summary>
    [Fact]
    public async Task TransmitterThatWasStoppedIsDoneWithWhatFollowsAPublication()
    {
        ChangingOutbox outbox = new();
        SsfTransmitter transmitter = new(new SsfTransmitterSettings(TransmitterFixture.Issuer) { EventsSupported = ["CaepSessionRevoked"] },
            _fixture.Signer, new SsfTransmitterParts { OutboxStore = outbox });
        await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse("{}"));
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource mayGoOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // what follows the publication reads the SET it queued, and is held up there
        outbox.BeforeNextFind = async () =>
        {
            reading.SetResult();
            await mayGoOn.Task;
        };
        await transmitter.PublishAsync(SessionRevoked(), Alice);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        foreach (Task stopping in new[] { transmitter.StopAsync(), transmitter.DisposeAsync().AsTask() })
        {
            await Task.Delay(100);
            Assert.False(stopping.IsCompleted);
        }
        mayGoOn.SetResult();
        await transmitter.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task WhatFollowsTheCommitIsPickedUpByTheNextLookShouldItFail()
    {
        // nothing looked at the stream after the commit, and the outbox is not what the stream is:
        // the next look through it puts that right
        string streamId = await _fixture.CreatePushStreamAsync();
        await Transmitter.Outbox.AddAsync(new SsfOutboxEntry(streamId, "jti-1", "a.b.c", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Held, 0, _fixture.Clock.GetUtcNow(), null, _fixture.Clock.GetUtcNow(), null));
        // held for a stream that is enabled: put right, and pushed
        Assert.Equal(1, await Transmitter.DeliverDueAsync());
        Assert.Equal("a.b.c", Assert.Single(_fixture.Pusher.Pushes).Set);
        // and a SET to push for a stream that is gone is dropped when it turns up
        await Transmitter.Outbox.AddAsync(new SsfOutboxEntry("gone", "jti-2", "d.e.f", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, _fixture.Clock.GetUtcNow(), null, _fixture.Clock.GetUtcNow(), null, true));
        // one nobody fetches any more waits as long as a SET may wait, and is given up then
        await Transmitter.Outbox.AddAsync(new SsfOutboxEntry("gone-too", "jti-3", "g.h.i", SsfEventTypes.CaepSessionRevoked, false, 0,
            SsfOutboxStatus.Pending, 0, _fixture.Clock.GetUtcNow(), null, _fixture.Clock.GetUtcNow(), null));
        await Transmitter.DeliverDueAsync();
        Assert.DoesNotContain(await EntriesAsync(), entry => entry.StreamId == "gone");
        Assert.Single(_fixture.Pusher.Pushes);
        Assert.Equal(SsfOutboxStatus.Pending, Assert.Single(await EntriesAsync(), entry => entry.StreamId == "gone-too").Status);
        _fixture.Clock.Advance(TimeSpan.FromDays(3).Add(TimeSpan.FromMinutes(1)));
        await Transmitter.DeliverDueAsync();
        Assert.Equal(SsfOutboxStatus.Dead, Assert.Single(await EntriesAsync(), entry => entry.StreamId == "gone-too").Status);
    }

    [Fact]
    public async Task TransmitterPushesOverHttpsOnlyAlsoWhereAStreamIsStoredWithAnotherUrl()
    {
        // asked again before every push: the setting that allowed the URL may be gone
        await using TransmitterFixture development = new(settings => new SsfTransmitterSettings(settings.Issuer)
        {
            TimeProvider = settings.TimeProvider,
            InsecurePushEndpointPatterns = ["http://*"],
        });
        string streamId = await development.CreatePushStreamAsync("http://receiver.internal/push");
        await development.Transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.Equal(1, await development.Transmitter.DeliverDueAsync());

        EasySsf.Transmitter.Stream.InMemorySsfStreamStore streams = new();
        RecordingPusher pusher = new();
        await using SsfTransmitter strict = new(new SsfTransmitterSettings(TransmitterFixture.Issuer), development.Signer,
            new SsfTransmitterParts { StreamStore = streams, Pusher = pusher });
        await streams.SaveAsync(new EasySsf.Transmitter.Stream.SsfEventStream(streamId, "receiver",
            SsfStreamRequest.Push(new Uri("http://receiver.internal/push"), null, [], null), [SsfEventTypes.CaepSessionRevoked],
            SsfStreamState.Enabled, null, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        Assert.Equal(1, await strict.PublishAsync(SessionRevoked(), Alice));
        Assert.Equal(0, await strict.DeliverDueAsync());
        Assert.Empty(pusher.Pushes);
        Assert.Contains("may not push", Assert.Single(await strict.Outbox.ListAsync()).LastError);
    }
}
