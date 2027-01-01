using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The filter of the application for the events of a stream: which receiver may learn of which
/// subject is the application's to say.
/// </summary>
public sealed class SsfStreamEventFilterTests : IAsyncLifetime
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private static readonly SsfSubject Bob = SsfSubject.ForIssSub("https://idp.example", "bob");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    private readonly OnlyAliceForAcme _filter = new();

    private readonly Counted _metrics = new();

    private readonly SsfTransmitter _transmitter;

    public SsfStreamEventFilterTests()
    {
        _transmitter = new SsfTransmitter(new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"] },
            _signer, new SsfTransmitterParts { EventFilter = _filter, Metrics = _metrics });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _transmitter.DisposeAsync();
        _signer.Dispose();
    }

    private async Task<string> StreamAsync(string receiver, string events = "\"" + SsfEventTypes.CaepSessionRevoked + "\"")
    {
        return (await _transmitter.CreateStreamAsync(receiver,
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[" + events + "]}"))).StreamId!;
    }

    private async Task<int> WaitingAsync(string streamId)
    {
        return (await _transmitter.Outbox.WaitingAsync(streamId, 100)).Count(entry => !entry.AboutStream);
    }

    /// <summary>
    /// The receiver acme may learn of alice only; every other receiver of everybody.
    /// </summary>
    private sealed class OnlyAliceForAcme : ISsfStreamEventFilter
    {
        public List<string> Asked { get; } = [];

        public bool Fails { get; set; }

        public ValueTask<bool> AcceptsAsync(EasySsf.Transmitter.Stream.SsfEventStream stream, string eventType, SsfSubject subject, CancellationToken cancellationToken = default)
        {
            Asked.Add(stream.Receiver + " " + SsfEventTypes.AliasOf(eventType) + " " + subject.Subject);
            if (Fails && stream.Receiver == "zeta")
            {
                throw new InvalidOperationException("the directory is away");
            }
            return ValueTask.FromResult(stream.Receiver != "acme" || subject.Subject == "alice");
        }
    }

    private sealed class Counted : ISsfTransmitterMetrics
    {
        public List<string> Suppressed { get; } = [];

        public void EventPublished(string issuer, string receiver, string eventType, bool pushed)
        {
        }

        public void EventSuppressed(string issuer, string receiver, SsfSuppressReason reason) => Suppressed.Add(receiver + " " + reason);

        public void Pushed(string issuer, string receiver, SsfPushMetricOutcome outcome, TimeSpan duration)
        {
        }

        public void Polled(string issuer, string receiver, int handedOut, int acknowledged, int rejected)
        {
        }

        public void DeadLettered(string issuer, string receiver, bool pushed, string reason)
        {
        }
    }

    // ---- what a stream does not get

    /// <summary>
    /// A stream the filter refuses does not get the event, whatever its receiver registered, and
    /// the stream next to it does.
    /// </summary>
    [Fact]
    public async Task StreamTheFilterRefusesDoesNotGetTheEventWhateverItsReceiverRegistered()
    {
        string acme = await StreamAsync("acme");
        string globex = await StreamAsync("globex");
        // the receiver asks for bob in so many words
        await _transmitter.AddSubjectAsync("acme", SsfJson.Parse("{\"stream_id\":\"" + acme + "\",\"subject\":{\"format\":\"iss_sub\",\"iss\":\"https://idp.example\",\"sub\":\"bob\"}}"));

        Assert.Equal(1, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Bob));
        Assert.Equal((0, 1), (await WaitingAsync(acme), await WaitingAsync(globex)));
        Assert.Contains("acme Filter", _metrics.Suppressed);

        Assert.Equal(2, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal((1, 2), (await WaitingAsync(acme), await WaitingAsync(globex)));
    }

    /// <summary>
    /// A filter that cannot say fails the publication, and no stream is left with the event where
    /// another is without it.
    /// </summary>
    [Fact]
    public async Task FilterThatFailsFailsThePublicationAndLeavesNoStreamWithTheEvent()
    {
        string acme = await StreamAsync("acme");
        string zeta = await StreamAsync("zeta");
        _filter.Fails = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal((0, 0), (await WaitingAsync(acme), await WaitingAsync(zeta)));
    }

    // ---- what the filter is asked for

    [Fact]
    public async Task FilterIsAskedOnlyForAStreamThatWouldGetTheEvent()
    {
        string disabled = await StreamAsync("disabled");
        await _transmitter.StreamAdministration.UpdateStatusAsync(disabled, SsfStreamState.Disabled);
        await StreamAsync("other-events", "\"" + SsfEventTypes.CaepCredentialChange + "\"");
        string acme = await StreamAsync("acme");
        _filter.Asked.Clear();

        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        Assert.Equal(["acme CaepSessionRevoked alice"], _filter.Asked);
        // an event about the stream itself is nobody's to filter
        _filter.Asked.Clear();
        await _transmitter.VerifyAsync("acme", SsfJson.Parse("{\"stream_id\":\"" + acme + "\"}"));
        Assert.True(await _transmitter.StreamAdministration.SendVerificationAsync(acme));
        Assert.Empty(_filter.Asked);
        Assert.Contains(await _transmitter.Outbox.ListAsync(), entry => entry.StreamId == acme && entry.EventType == SsfEventTypes.SsfStreamVerification);
    }
}
