using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The trace of an event through a transmitter. A listener is of the whole process: every test
/// here has an issuer of its own and looks at the activities of that issuer only, and the tests
/// of this class, the only one that listens, run one after another.
/// </summary>
public sealed class SsfTransmitterTracingTests : IAsyncLifetime
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private static int _issuers;

    private readonly string _issuer = "https://tx.example/tracing/" + Interlocked.Increment(ref _issuers);

    private readonly List<Activity> _activities = [];

    private readonly List<IAsyncDisposable> _fixtures = [];

    private ActivityListener? _listener;

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _listener?.Dispose();
        foreach (IAsyncDisposable fixture in _fixtures)
        {
            await fixture.DisposeAsync();
        }
    }

    private TransmitterFixture Fixture()
    {
        TransmitterFixture fixture = new(issuer: _issuer);
        _fixtures.Add(fixture);
        return fixture;
    }

    private void Listen()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SsfTransmitterTracing.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (_activities)
                {
                    _activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>
    /// The activities of this test's transmitter that have ended, by name.
    /// </summary>
    private List<Activity> Stopped(string name)
    {
        lock (_activities)
        {
            return [.. _activities.Where(activity => activity.OperationName == name && (string?)activity.GetTagItem("issuer") == _issuer)];
        }
    }

    /// <summary>
    /// A pusher that notes the activity it was called in.
    /// </summary>
    private sealed class ActivityNotingPusher : ISsfSetPusher
    {
        public List<Activity?> CalledIn { get; } = [];

        public Queue<SsfPushResult> Results { get; } = new();

        public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            CalledIn.Add(Activity.Current);
            return Task.FromResult(Results.TryDequeue(out SsfPushResult? result) ? result : new SsfPushResult(SsfPushOutcome.Delivered, null, null));
        }
    }

    private async Task<(SsfTransmitter Transmitter, ActivityNotingPusher Pusher, TestClock Clock)> PushingAsync(SsfReceiverRegistration? registration = null,
            ISsfSetPusher? pusher = null, string endpoint = "https://receiver.example/ssf/push", IReadOnlyList<string>? insecure = null)
    {
        TestClock clock = new();
        ActivityNotingPusher noting = new();
        SsfSetSigner signer = SsfSetSigner.Generate();
        SsfTransmitter transmitter = new(new SsfTransmitterSettings(_issuer)
        {
            TimeProvider = clock,
            EventsSupported = ["CaepSessionRevoked"],
            InsecurePushEndpointPatterns = insecure ?? [],
        }, signer, new SsfTransmitterParts { Pusher = pusher ?? noting });
        _fixtures.Add(transmitter);
        if (registration is not null)
        {
            await transmitter.Registrations.SaveAsync(registration);
        }
        await transmitter.CreateStreamAsync("receiver",
            EasySsf.Core.Support.SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + endpoint + "\"}}"));
        return (transmitter, noting, clock);
    }

    // ---- what is not traced, and what a receiver is not told

    [Fact]
    public async Task NothingIsTracedAndNothingKeptWithASetWhenNobodyListens()
    {
        (SsfTransmitter transmitter, ActivityNotingPusher pusher, _) = await PushingAsync();
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Null(Assert.Single(await transmitter.Outbox.ListAsync()).Trace);
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.Null(Assert.Single(pusher.CalledIn));
    }

    [Fact]
    public async Task ReceiverIsToldNothingOfATraceUnlessItsRegistrationSaysSo()
    {
        Listen();
        (SsfTransmitter transmitter, ActivityNotingPusher pusher, _) = await PushingAsync();
        // whatever the application traces itself
        using Activity mine = new Activity("application").Start();
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        // traced, and the pusher was called without an activity an HttpClient would tell of
        Assert.Single(Stopped(SsfTransmitterTracing.Deliver));
        Assert.Null(Assert.Single(pusher.CalledIn));
        Assert.Empty(Stopped(SsfTransmitterTracing.Send));
        // the caller has its own back
        Assert.Same(mine, Activity.Current);

        await transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { TracePropagation = false });
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Assert.All(pusher.CalledIn, Assert.Null);
    }

    [Fact]
    public async Task RequestOfAPushCarriesNoTraceContextUnlessTheRegistrationSaysSo()
    {
        Listen();
        await using HeaderRecordingServer server = new();
        using HttpClient http = new();
        (SsfTransmitter transmitter, _, _) = await PushingAsync(pusher: new HttpSsfSetPusher(http), endpoint: server.Url, insecure: ["http://*"]);
        using Activity mine = new Activity("application").Start();
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        string request = Assert.Single(server.Requests);
        Assert.Contains("application/secevent+jwt", request);
        Assert.DoesNotContain("traceparent", request, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tracestate", request, StringComparison.OrdinalIgnoreCase);

        // and with it, the receiver continues the trace of the publication
        await transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { TracePropagation = true });
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Activity sending = Assert.Single(Stopped(SsfTransmitterTracing.Send));
        Assert.Contains("traceparent: 00-" + sending.TraceId + "-", server.Requests[1], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(mine.TraceId, sending.TraceId);
    }

    // ---- what is traced

    [Fact]
    public async Task PushOfASetBelongsToTheTraceOfItsPublicationHoweverMuchLater()
    {
        Listen();
        (SsfTransmitter transmitter, ActivityNotingPusher pusher, TestClock clock) = await PushingAsync();
        pusher.Results.Enqueue(new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status 503", null));
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));

        Activity publishing = Assert.Single(Stopped(SsfTransmitterTracing.Publish));
        Activity queueing = Assert.Single(Stopped(SsfTransmitterTracing.Enqueue));
        SsfOutboxEntry entry = Assert.Single(await transmitter.Outbox.ListAsync());
        Assert.Equal(ActivityKind.Producer, queueing.Kind);
        Assert.Equal(publishing.SpanId, queueing.ParentSpanId);
        Assert.Equal(("CaepSessionRevoked", "receiver", entry.StreamId, entry.Jti, "queued"), (queueing.GetTagItem("event"), queueing.GetTagItem("receiver"),
            queueing.GetTagItem("stream"), queueing.GetTagItem("jti"), queueing.GetTagItem("outcome")));
        Assert.Equal("CaepSessionRevoked", publishing.GetTagItem("event"));
        Assert.Null(publishing.GetTagItem("receiver"));
        // kept with the SET, as W3C Trace Context writes it
        Assert.Equal(queueing.Id, entry.Trace!.TraceParent);
        Assert.StartsWith("00-" + publishing.TraceId + "-" + queueing.SpanId + "-", entry.Trace.TraceParent);

        // pushed by whoever looks through the outbox, which has no activity of the publication
        Assert.Null(Activity.Current);
        Assert.Equal(0, await transmitter.DeliverDueAsync());
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        List<Activity> delivering = Stopped(SsfTransmitterTracing.Deliver);
        Assert.Equal(["retry", "delivered"], delivering.Select(activity => activity.GetTagItem("outcome")));
        Assert.Equal([ActivityStatusCode.Error, ActivityStatusCode.Unset], delivering.Select(activity => activity.Status));
        Assert.All(delivering, activity =>
        {
            Assert.Equal(ActivityKind.Consumer, activity.Kind);
            Assert.Equal(publishing.TraceId, activity.TraceId);
            Assert.Equal(queueing.SpanId, activity.ParentSpanId);
            Assert.Equal(entry.Jti, activity.GetTagItem("jti"));
            // what the receiver said is with the entry, not with the trace
            Assert.Null(activity.StatusDescription);
        });
        Assert.Null(Activity.Current);
    }

    [Fact]
    public async Task PusherOfAReceiverThatContinuesTheTraceIsCalledInsideAnActivityOfKindClient()
    {
        Listen();
        (SsfTransmitter transmitter, ActivityNotingPusher pusher, _) = await PushingAsync(new SsfReceiverRegistration("receiver") { TracePropagation = true });
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(1, await transmitter.DeliverDueAsync());
        Activity calledIn = Assert.Single(pusher.CalledIn)!;
        Activity sending = Assert.Single(Stopped(SsfTransmitterTracing.Send));
        Assert.Same(sending, calledIn);
        Assert.Equal(ActivityKind.Client, sending.Kind);
        Assert.Equal(Assert.Single(Stopped(SsfTransmitterTracing.Deliver)).SpanId, sending.ParentSpanId);
        Assert.Equal(Assert.Single(Stopped(SsfTransmitterTracing.Publish)).TraceId, sending.TraceId);
    }

    [Fact]
    public async Task SetAStreamHadAlreadyAndAnEventAboutAStreamAreTracedAsWhatTheyAre()
    {
        Listen();
        (SsfTransmitter transmitter, _, _) = await PushingAsync();
        SsfPublication once = new(IdempotencyKey: "order-1");
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, once));
        Assert.Equal(0, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice, once));
        Assert.Equal(["queued", "duplicate"], Stopped(SsfTransmitterTracing.Enqueue).Select(activity => activity.GetTagItem("outcome")));
        Assert.Equal(2, Stopped(SsfTransmitterTracing.Publish).Count);

        // a verification event is queued without a publication
        string streamId = Assert.Single(await transmitter.StreamAdministration.GetStreamsAsync()).StreamId;
        Assert.True(await transmitter.StreamAdministration.SendVerificationAsync(streamId));
        Activity verification = Stopped(SsfTransmitterTracing.Enqueue)[2];
        Assert.Equal(("SsfStreamVerification", default(ActivitySpanId)), (verification.GetTagItem("event"), verification.ParentSpanId));
        Assert.Equal(2, Stopped(SsfTransmitterTracing.Publish).Count);

        // an event the transmitter does not support is refused inside no activity of its own that stays open
        await Assert.ThrowsAsync<ArgumentException>(() => transmitter.PublishAsync(SsfCaepEvent.Of("CaepCredentialChange", null)!, Alice));
        Assert.Null(Activity.Current);
    }

    /// <summary>
    /// Answers every request with 202 and keeps its head: what an <see cref="HttpClient"/> puts on
    /// a request by itself only shows on a socket.
    /// </summary>
    private sealed class HeaderRecordingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        private readonly CancellationTokenSource _stopping = new();

        private readonly Task _serving;

        public HeaderRecordingServer()
        {
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/ssf/push";
            _serving = Task.Run(ServeAsync);
        }

        public string Url { get; }

        public List<string> Requests { get; } = [];

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                    await using NetworkStream stream = client.GetStream();
                    StringBuilder head = new();
                    byte[] one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, _stopping.Token) == 1)
                    {
                        head.Append((char)one[0]);
                    }
                    Requests.Add(head.ToString());
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stopping.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _serving;
            _listener.Stop();
            _stopping.Dispose();
        }
    }
}
