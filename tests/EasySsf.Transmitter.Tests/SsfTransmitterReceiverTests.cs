using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The receiver of this repository against the transmitter: both sides of the protocol, with the
/// types of the core read and written by code that does not share an implementation.
/// </summary>
public sealed class SsfTransmitterReceiverTests : IAsyncLifetime
{
    private const string Issuer = "https://tx.example/tenants/acme";

    private const string Token = "receiver-token";

    private static readonly Uri PushEndpoint = new("https://receiver.example/ssf/push");

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    private readonly ReceiverPushEndpoint _pushEndpoint = new();

    private readonly SsfTransmitter _transmitter;

    private readonly HttpClient _http;

    private readonly HttpClient _pushHttp;

    private readonly SsfTransmitterMetadataResolver _metadata;

    private readonly SsfStreamClient _streamClient;

    private readonly SsfReceiverStream _receiverStream = new();

    private readonly JwtSsfSetVerifier _verifier;

    private readonly List<string> _handled = [];

    private readonly SsfSetProcessor _processor;

    public SsfTransmitterReceiverTests()
    {
        _pushHttp = new HttpClient(_pushEndpoint);
        _transmitter = new SsfTransmitter(new SsfTransmitterSettings(Issuer) { EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"] },
            _signer, new SsfTransmitterParts { Pusher = new HttpSsfSetPusher(_pushHttp) });
        _http = new HttpClient(new SsfTransmitterHttpMessageHandler(new SsfTransmitterEndpoints(_transmitter,
            new FixedTokenSsfReceiverAuthenticator("receiver", Token))));
        // the receiver finds everything from the issuer: the metadata, and through it the keys and the endpoints
        _metadata = new SsfTransmitterMetadataResolver(Issuer, null, _http);
        _streamClient = new SsfStreamClient(_http, SsfTransmitterTokenProviders.Fixed(Token), _metadata);
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add("receiver");
        _verifier = new JwtSsfSetVerifier(Issuer, async cancellationToken => (await _metadata.ResolveAsync(cancellationToken)).JwksUri!, _http, options);
        _processor = new SsfSetProcessor(_verifier, new InMemorySsfJtiDedupStore(100), [SsfEventHandler.ForEvents<SsfCaepEvent>((caepEvent, context, _) =>
        {
            _handled.Add(caepEvent.Alias() + " of " + context.Subject.Subject + " in " + context.EventToken.Txn);
            return Task.CompletedTask;
        })]);
        _pushEndpoint.Handler = new SsfPushHandler(_processor, "Bearer push-secret");
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _transmitter.DisposeAsync();
        _verifier.Dispose();
        _http.Dispose();
        _pushHttp.Dispose();
        _signer.Dispose();
    }

    [Fact]
    public async Task ReceiverThatIsNotKnownIsRefusedByTheTransmitter()
    {
        SsfStreamClient stranger = new(_http, SsfTransmitterTokenProviders.Fixed("another-token"), _metadata);
        SsfStreamException ex = await Assert.ThrowsAsync<SsfStreamException>(() => stranger.GetStreamsAsync());
        Assert.Equal(401, ex.StatusCode);
    }

    [Fact]
    public async Task SetThatIsNotForTheReceiverIsRefusedAndNotPushedAgain()
    {
        // a receiver that expects another audience than the transmitter writes
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add("someone-else");
        using JwtSsfSetVerifier strict = new(Issuer, (await _metadata.ResolveAsync()).JwksUri!, _http, options);
        _pushEndpoint.Handler = new SsfPushHandler(new SsfSetProcessor(strict, null, []), "Bearer push-secret");
        await _streamClient.CreateStreamAsync(SsfStreamRequest.Push(PushEndpoint, "Bearer push-secret", ["CaepSessionRevoked"], null));
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);

        Assert.Equal(0, await _transmitter.DeliverDueAsync());

        SsfOutboxEntry dead = Assert.Single(await _transmitter.Outbox.ListAsync());
        Assert.Equal(SsfOutboxStatus.Dead, dead.Status);
        // RFC 8935, section 2.4: the code of the receiver, kept without the rest of its answer
        Assert.Equal("The receiver refused the SET with invalid_audience", dead.LastError);
        await _transmitter.DeliverDueAsync();
        Assert.Equal(1, _pushEndpoint.Requests);
    }

    [Fact]
    public async Task PushWithoutTheHeaderTheReceiverAskedForIsTriedAgain()
    {
        // the receiver expects another header than the stream was created with
        _pushEndpoint.Handler = new SsfPushHandler(_processor, "Bearer changed");
        await _streamClient.CreateStreamAsync(SsfStreamRequest.Push(PushEndpoint, "Bearer push-secret", ["CaepSessionRevoked"], null));
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        Assert.Equal(0, await _transmitter.DeliverDueAsync());
        SsfOutboxEntry waiting = Assert.Single(await _transmitter.Outbox.ListAsync());
        Assert.Equal(SsfOutboxStatus.Pending, waiting.Status);
        Assert.Equal("The receiver answered with status 401", waiting.LastError);
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task ReceiverRegistersAStreamAndIsPushedTheEventsOfItsSubjects()
    {
        using SsfStreamRegistrar registrar = SsfStreamRegistrar.ForManagedStream(_streamClient, _receiverStream,
            SsfStreamRequest.Push(PushEndpoint, "Bearer push-secret", ["CaepSessionRevoked"], "easyssf-dotnet"));
        SsfStreamConfiguration stream = await registrar.RegisterAsync();
        Assert.Equal(Issuer, stream.Issuer);
        Assert.Equal(["receiver"], stream.Audience);
        Assert.Equal(TimeSpan.FromSeconds(60), stream.MinVerificationInterval);
        // registering again finds the stream; the header is not returned, so the delivery is sent again
        using SsfStreamRegistrar again = SsfStreamRegistrar.ForManagedStream(_streamClient, _receiverStream,
            SsfStreamRequest.Push(PushEndpoint, "Bearer push-secret", ["CaepSessionRevoked"], "easyssf-dotnet"));
        Assert.Equal(stream.StreamId, (await again.RegisterAsync()).StreamId);
        Assert.Single(await _streamClient.GetStreamsAsync());

        Assert.Equal(1, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication("txn-1", "logout-1")));
        // not an event the stream asked for
        Assert.Equal(0, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", null)!, Alice));
        Assert.Equal(1, await _transmitter.DeliverDueAsync());
        Assert.Equal(["CaepSessionRevoked of alice in txn-1"], _handled);
        Assert.Equal(SsfOutboxStatus.Delivered, Assert.Single(await _transmitter.Outbox.ListAsync()).Status);

        // the receiver pauses its stream, and is pushed nothing meanwhile
        Assert.True((await _streamClient.UpdateStatusAsync(stream.StreamId!, SsfStreamStatus.Paused, "maintenance")).IsPaused);
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication("txn-2"));
        Assert.Equal(0, await _transmitter.DeliverDueAsync());
        Assert.True((await _streamClient.UpdateStatusAsync(stream.StreamId!, SsfStreamStatus.Enabled, null)).IsEnabled);
        Assert.Equal(1, await _transmitter.DeliverDueAsync());
        Assert.Equal(2, _handled.Count);

        await _streamClient.DeleteStreamAsync(stream.StreamId!);
        Assert.Empty(await _streamClient.GetStreamsAsync());
        Assert.Empty(await _transmitter.Outbox.ListAsync());
    }

    [Fact]
    public async Task ReceiverPollsItsStreamVerifiesItAndAcknowledgesWhatItHandled()
    {
        using SsfStreamRegistrar registrar = SsfStreamRegistrar.ForManagedStream(_streamClient, _receiverStream,
            SsfStreamRequest.Poll(["CaepSessionRevoked", "CaepCredentialChange"], null));
        SsfStreamConfiguration stream = await registrar.RegisterAsync();
        Assert.Equal(new Uri(Issuer + "/poll/" + stream.StreamId), stream.DeliveryEndpointUrl);
        Assert.Equal(SsfStreamState.Enabled, (await _streamClient.GetStatusAsync(stream.StreamId!)).State);
        using SsfPoller poller = new(_http, SsfTransmitterTokenProviders.Fixed(Token), () => _receiverStream.Configuration?.DeliveryEndpointUrl, _processor);

        // SSF 1.0, section 8.1.4: the receiver asks for a verification event and gets its state back
        List<string> states = [];
        SsfSetProcessor verifying = new(_verifier, null, [SsfEventHandler.ForEvents<SsfStreamEvent>((streamEvent, context, _) =>
        {
            states.Add(streamEvent.State + " for " + context.Subject.OpaqueId);
            return Task.CompletedTask;
        })]);
        using SsfPoller verificationPoller = new(_http, SsfTransmitterTokenProviders.Fixed(Token), () => _receiverStream.Configuration?.DeliveryEndpointUrl, verifying);
        await _streamClient.RequestVerificationAsync(stream.StreamId!, "state-1");
        Assert.Equal(1, await verificationPoller.PollNowAsync());
        Assert.Equal(["state-1 for " + stream.StreamId], states);
        // too soon for another one
        SsfStreamException tooSoon = await Assert.ThrowsAsync<SsfStreamException>(() => _streamClient.RequestVerificationAsync(stream.StreamId!, "state-2"));
        Assert.Equal(429, tooSoon.StatusCode);

        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, new SsfPublication("txn-1"));
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", null)!, Alice, new SsfPublication("txn-1"));
        Assert.Equal(2, await poller.PollNowAsync());
        Assert.Equal(["CaepSessionRevoked of alice in txn-1", "CaepCredentialChange of alice in txn-1"], _handled);
        Assert.Equal(0, await poller.PollNowAsync());
        Assert.Equal(0, poller.PendingAckCount);
        Assert.All(await _transmitter.Outbox.ListAsync(), entry => Assert.Equal(SsfOutboxStatus.Delivered, entry.Status));

        // the receiver leaves a subject out, and adds it again
        await _streamClient.RemoveSubjectAsync(stream.StreamId!, SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"));
        Assert.Equal(0, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        await _streamClient.AddSubjectAsync(stream.StreamId!, SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"), true);
        Assert.Equal(1, await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await poller.PollNowAsync());

        // the application disables the stream: the receiver is told, and reads the status
        await _transmitter.SetStreamStatusAsync(stream.StreamId!, SsfStreamState.Disabled, "account closed");
        List<string> updates = [];
        using SsfPoller statusPoller = new(_http, SsfTransmitterTokenProviders.Fixed(Token), () => _receiverStream.Configuration?.DeliveryEndpointUrl,
            new SsfSetProcessor(_verifier, null, [SsfEventHandler.ForEvents<SsfStreamEvent>((streamEvent, _, _) =>
            {
                updates.Add(streamEvent.Status + ": " + streamEvent.Reason);
                return Task.CompletedTask;
            })]));
        Assert.Equal(1, await statusPoller.PollNowAsync());
        Assert.Equal(["disabled: account closed"], updates);
        Assert.True((await _streamClient.GetStatusAsync(stream.StreamId!)).IsDisabled);
    }

    /// <summary>
    /// The push endpoint of the receiver, as an HTTP server would hand a request to its handler.
    /// </summary>
    private sealed class ReceiverPushEndpoint : HttpMessageHandler
    {
        public SsfPushHandler? Handler { get; set; }

        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(PushEndpoint, request.RequestUri);
            Assert.Equal("application/secevent+jwt", request.Content!.Headers.ContentType!.MediaType);
            string? authorization = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values) ? values.First() : null;
            SsfPushResponse response = await Handler!.HandleAsync(authorization, await request.Content.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
            HttpResponseMessage answer = new((HttpStatusCode)response.Status);
            if (response.Body is not null)
            {
                answer.Content = new StringContent(response.Body, Encoding.UTF8, "application/json");
            }
            return answer;
        }
    }
}
