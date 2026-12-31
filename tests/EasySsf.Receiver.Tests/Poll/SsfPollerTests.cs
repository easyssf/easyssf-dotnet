using System.Net;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Metrics;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Tests.Set;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Poll;

public sealed class SsfPollerTests : IClassFixture<TestTransmitter>, IDisposable
{
    private readonly TestTransmitter _transmitter;

    private readonly HttpClient _http;

    private readonly List<string> _handled = [];

    private readonly Queue<Exception> _failures = new();

    /// <summary>runs after a SET was handled, before it is acknowledged</summary>
    private Action _afterHandling = () => { };

    private readonly RecordingMetrics _metrics = new();

    private readonly List<SsfPoller> _pollers = [];

    private readonly List<HttpClient> _pollClients = [];

    private readonly SsfPoller _poller;

    public SsfPollerTests(TestTransmitter transmitter)
    {
        _transmitter = transmitter;
        _transmitter.Reset();
        _http = transmitter.CreateHttpClient();
        _poller = Poller(() => new Uri(transmitter.PollUri), TestTransmitter.DefaultAccessToken);
    }

    public void Dispose()
    {
        foreach (SsfPoller poller in _pollers)
        {
            poller.StopAsync().GetAwaiter().GetResult();
            poller.Dispose();
        }
        _pollClients.ForEach(client => client.Dispose());
        _http.Dispose();
    }

    private SsfPoller Poller(Func<Uri?> endpoint, string accessToken, Action<SsfPollerOptions>? configure = null)
    {
        return Poller(endpoint, SsfTransmitterTokenProviders.Fixed(accessToken), configure);
    }

    private SsfPoller Poller(Func<Uri?> endpoint, ISsfTransmitterTokenProvider tokenProvider, Action<SsfPollerOptions>? configure = null)
    {
        return Poller(endpoint, tokenProvider, _http, configure);
    }

    /// <summary>
    /// A poller whose poll requests go to a client of their own, a scripted one for instance; the
    /// keys of the transmitter still come from the transmitter.
    /// </summary>
    private SsfPoller Poller(HttpMessageHandler pollHandler, Action<SsfPollerOptions>? configure = null)
    {
        HttpClient pollHttp = new(pollHandler);
        _pollClients.Add(pollHttp);
        return Poller(() => new Uri(_transmitter.PollUri), SsfTransmitterTokenProviders.Fixed("token"), pollHttp, configure);
    }

    private SsfPoller Poller(Func<Uri?> endpoint, ISsfTransmitterTokenProvider tokenProvider, HttpClient pollHttp,
            Action<SsfPollerOptions>? configure = null)
    {
        ISsfEventHandler handler = SsfEventHandler.Of((eventContext, _) =>
        {
            if (_failures.TryDequeue(out Exception? failure))
            {
                throw failure;
            }
            _handled.Add(eventContext.EventToken.Jti);
            _afterHandling();
            return Task.CompletedTask;
        });
        JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), _http);
        SsfSetProcessor processor = new(verifier, new InMemorySsfJtiDedupStore(100), [handler], new SsfSetProcessorOptions { Metrics = _metrics });
        SsfPollerOptions options = new() { Metrics = _metrics };
        configure?.Invoke(options);
        SsfPoller poller = new(pollHttp, tokenProvider, endpoint, processor, options);
        _pollers.Add(poller);
        return poller;
    }

    [Fact]
    public async Task StartIsIdempotentAndStopEndsThePolling()
    {
        _poller.Options.InitialDelay = TimeSpan.FromHours(1);
        _poller.Start();
        _poller.Start();
        Assert.True(_poller.IsRunning);
        await _poller.StopAsync();
        await _poller.StopAsync();
        Assert.False(_poller.IsRunning);
        Assert.Equal(0, _transmitter.PollRequests);
    }

    [Fact]
    public async Task HandlesAndAcknowledgesAvailableSets()
    {
        string first = Queue("session-1");
        string second = Queue("session-2");

        Assert.Equal(2, await _poller.PollNowAsync());

        Assert.Equal([first, second], _handled);
        Assert.Equal([first, second], _transmitter.AcknowledgedSets);
        Assert.Equal(0, await _poller.PollNowAsync());
        Assert.Equal(2, _metrics.Sets.Count(s => s.Delivery == SsfDeliveryMethod.Poll && s.Outcome == SsfSetOutcome.Handled));
        Assert.Equal(2, _metrics.Events.Count(e => e.Delivery == SsfDeliveryMethod.Poll && e.EventType == SsfEventTypes.CaepSessionRevoked));
        Assert.True(_metrics.Polls.Count(p => p.Success) >= 2);
        Assert.NotNull(_poller.LastPollAt);
        Assert.NotNull(_poller.LastSuccessfulPollAt);
        Assert.Null(_poller.LastPollError);
    }

    [Fact]
    public async Task FetchesAllSetsWhenMoreAreAvailableThanFitInOneRequest()
    {
        List<string> queued = [Queue("session-1"), Queue("session-2"), Queue("session-3")];
        _poller.Options.MaxEvents = 1;

        Assert.Equal(3, await _poller.PollNowAsync());

        Assert.Equal(queued, _handled);
        Assert.Equal(queued, _transmitter.AcknowledgedSets);
    }

    [Fact]
    public async Task ReportsInvalidSetToTheTransmitter()
    {
        string valid = Queue("session-1");
        _transmitter.QueueSet("broken", "not-a-set");

        Assert.Equal(2, await _poller.PollNowAsync());

        Assert.Equal([valid], _handled);
        Assert.Equal([valid], _transmitter.AcknowledgedSets);
        Assert.Equal(["broken"], _transmitter.ReportedErrors.Keys);
        Assert.Equal("invalid_request", _transmitter.ReportedErrors["broken"]!["err"]!.GetValue<string>());
        Assert.Equal(1, _metrics.Sets.Count(s => s.Delivery == SsfDeliveryMethod.Poll && s.Outcome == SsfSetOutcome.Invalid));
    }

    [Fact]
    public async Task ReportsSetWhoseJtiDiffersFromTheKeyItIsListedUnderWithoutHandlingIt()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        _transmitter.QueueSet("other-jti", _transmitter.SignSet(claims));
        string valid = Queue("session-2");

        Assert.Equal(2, await _poller.PollNowAsync());

        // the SET is not handled, and the error names the key so that the transmitter drops it
        Assert.Equal([valid], _handled);
        Assert.Equal([valid], _transmitter.AcknowledgedSets);
        Assert.Equal(["other-jti"], _transmitter.ReportedErrors.Keys);
        JsonNode error = _transmitter.ReportedErrors["other-jti"]!;
        Assert.Equal("invalid_request", error["err"]!.GetValue<string>());
        Assert.Contains(claims["jti"]!.GetValue<string>(), error["description"]!.GetValue<string>());
        Assert.Contains("other-jti", error["description"]!.GetValue<string>());
        Assert.Equal(1, _metrics.Sets.Count(s => s.Delivery == SsfDeliveryMethod.Poll && s.Outcome == SsfSetOutcome.Invalid));
    }

    /// <summary>
    /// A poll endpoint is a URL its transmitter chose and may hold a secret in its query, or a
    /// password before its host. What a failed poll says is logged, kept as the last error of the
    /// poller and shown as a detail of the health of the application: none of it has the secret.
    /// </summary>
    [Fact]
    public async Task FailedPollDoesNotTellWhatTheEndpointHasInItsQuery()
    {
        Uri secret = new(_transmitter.PollUri + "?token=s3cret&tenant=acme");
        foreach (HttpMessageHandler failing in new HttpMessageHandler[]
        {
            new ScriptedHttpMessageHandler().Respond(HttpStatusCode.InternalServerError, "down"),
            new ThrowingHandler(new HttpRequestException("no route")),
        })
        {
            HttpClient pollHttp = new(failing);
            _pollClients.Add(pollHttp);
            SsfPoller poller = Poller(() => secret, SsfTransmitterTokenProviders.Fixed("token"), pollHttp);
            SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
            foreach (string? said in new[] { ex.Message, poller.LastPollError })
            {
                Assert.DoesNotContain("s3cret", said);
                Assert.DoesNotContain("tenant=acme", said);
                // nor the endpoint at all, which is a URL of the transmitter
                Assert.DoesNotContain(new Uri(_transmitter.PollUri).Host, said);
                Assert.StartsWith("Poll request failed", said);
            }
        }
        // nor what the policy refuses of an endpoint
        foreach (string refused in new[] { "http://tx.example/poll?token=s3cret", "https://tx.example/poll?token=s3cret#frag", "https://user:s3cret@tx.example/poll" })
        {
            SsfPoller poller = Poller(() => new Uri(refused), TestTransmitter.DefaultAccessToken);
            // by the policy, or by the transmitter: whoever refuses says it without the secret
            Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => poller.PollNowAsync());
            Assert.DoesNotContain("s3cret", ex.Message);
            Assert.DoesNotContain("s3cret", poller.LastPollError);
            Assert.DoesNotContain("tx.example", poller.LastPollError);
            // what the policy says is what the health shows, not the name of a type
            Assert.StartsWith("The poll endpoint must ", poller.LastPollError);
        }
        // an endpoint with user information is refused, with any policy
        SsfPoller withPassword = Poller(() => new Uri("https://user:pw0rd@tx.example/poll"), TestTransmitter.DefaultAccessToken,
            options => options.UriPolicy = SsfTransmitterUriPolicy.Insecure);
        ArgumentException refusal = await Assert.ThrowsAsync<ArgumentException>(() => withPassword.PollNowAsync());
        Assert.Contains("must not have user information", refusal.Message);
        Assert.DoesNotContain("pw0rd", refusal.Message);
    }

    /// <summary>
    /// The acknowledgement store is asked under a key, which is the poll endpoint where the poller
    /// has no name of its transmitter. A store of the application may name that key in what it
    /// throws: what is kept as the last error is its type.
    /// </summary>
    [Fact]
    public async Task FailureOfAStoreIsKeptByItsTypeAndNotByItsMessage()
    {
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
            options.AckStore = new FailingAckStore { Pending = () => throw new InvalidOperationException("no acknowledgements for " + _transmitter.PollUri + "?token=s3cr3t") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => poller.PollNowAsync());
        Assert.Equal("System.InvalidOperationException", poller.LastPollError);
    }

    /// <summary>
    /// What a poll fails with is kept for the health of the application. A token provider of the
    /// application may name the URL it called in what it throws: it is named by its type.
    /// </summary>
    [Fact]
    public async Task ErrorOfTheLastPollNamesWhatATokenProviderOfTheApplicationThrewByItsType()
    {
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri),
            new FailingTokens("Could not obtain an access token from https://user:pw0rd@auth.example/token?key=s3cr3t"));
        await Assert.ThrowsAnyAsync<Exception>(() => poller.PollNowAsync());
        Assert.Equal("Poll request failed: EasySsf.Receiver.Transmitter.SsfTransmitterUnavailableException", poller.LastPollError);
    }

    private sealed class FailingTokens(string message) : ISsfTransmitterTokenProvider
    {
        public ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            throw new SsfTransmitterUnavailableException(message);
        }
    }

    private sealed class ThrowingHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw failure;
        }
    }

    [Fact]
    public async Task DoesNotSendTheAccessTokenToAPollEndpointWithoutTls()
    {
        // the in-process transmitter answers on any scheme and host, so a request that went out
        // would be counted
        Uri insecureEndpoint = new(_transmitter.PollUri.Replace("https://", "http://", StringComparison.Ordinal));
        SsfPoller insecure = Poller(() => insecureEndpoint, TestTransmitter.DefaultAccessToken);
        ArgumentException ex = await Assert.ThrowsAnyAsync<ArgumentException>(() => insecure.PollNowAsync());
        Assert.Contains("poll endpoint", ex.Message);
        Assert.Contains("must use https", ex.Message);
        Assert.Equal(0, _transmitter.PollRequests);
        Assert.Contains("must use https", insecure.LastPollError);

        // the insecure policy lets it through
        insecure.Options.UriPolicy = SsfTransmitterUriPolicy.Insecure;
        Assert.Equal(0, await insecure.PollNowAsync());
        Assert.Equal(1, _transmitter.PollRequests);
    }

    [Fact]
    public async Task DoesNotFlushAcknowledgementsOnStopToAPollEndpointWithoutTls()
    {
        // the endpoint moves to a host without TLS while acknowledgements are pending, as a changed
        // stream configuration could make it
        Uri endpoint = new(_transmitter.PollUri);
        InMemorySsfPollAckStore acks = new();
        SsfPoller poller = Poller(() => endpoint, TestTransmitter.DefaultAccessToken, options =>
        {
            options.AckStore = acks;
            options.InitialDelay = TimeSpan.FromHours(1);
        });
        poller.Start();
        Uri insecureEndpoint = new(_transmitter.PollUri.Replace("https://", "http://", StringComparison.Ordinal));
        endpoint = insecureEndpoint;
        await acks.RecordAsync(insecureEndpoint.ToString(), SsfPendingAck.Ack("jti-1"));
        Assert.Equal(1, await poller.GetPendingAckCountAsync());

        await poller.StopAsync();

        Assert.Equal(0, _transmitter.PollRequests);
        Assert.Equal(1, await acks.CountAsync(insecureEndpoint.ToString()));
    }

    [Fact]
    public async Task DoesNotAcknowledgeSetThatCouldNotBeHandledSoThatItIsDeliveredAgain()
    {
        string jti = Queue("session-1");
        _failures.Enqueue(new InvalidOperationException("store is down"));

        Assert.Equal(1, await _poller.PollNowAsync());
        Assert.Empty(_handled);
        Assert.Empty(_transmitter.AcknowledgedSets);

        Assert.Equal(1, await _poller.PollNowAsync());
        Assert.Equal([jti], _handled);
        Assert.Equal([jti], _transmitter.AcknowledgedSets);
    }

    [Fact]
    public async Task ObtainsNewAccessTokenWhenTheTransmitterRejectsTheCurrentOne()
    {
        using ClientCredentialsSsfTransmitterTokenProvider tokenProvider = new(_http, new Uri(_transmitter.TokenUri),
            TestTransmitter.ClientId, TestTransmitter.ClientSecret);
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), tokenProvider);
        Assert.Equal(0, await poller.PollNowAsync());
        string jti = Queue("session-1");

        _transmitter.ExpireAccessTokens();

        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal([jti], _transmitter.AcknowledgedSets);
    }

    [Fact]
    public async Task DoesNotPollWhileThePollEndpointIsUnknown()
    {
        Queue("session-1");
        Assert.Equal(0, await Poller(() => null, TestTransmitter.DefaultAccessToken).PollNowAsync());
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task PollsSoonAfterTheEndpointBecomesKnownInsteadOfWaitingTheInterval()
    {
        Uri? endpoint = null;
        SsfPoller waiting = Poller(() => endpoint, TestTransmitter.DefaultAccessToken, options =>
        {
            options.Interval = TimeSpan.FromHours(1);
            options.EndpointRetry = TimeSpan.FromMilliseconds(100);
        });
        string jti = Queue("session-1");
        waiting.Start();
        try
        {
            // the stream is still being registered: nothing is polled
            await Eventually.DuringAsync(() => _handled.Count == 0, TimeSpan.FromMilliseconds(300));
            // registered: the poller notices within the retry, not after the interval
            endpoint = new Uri(_transmitter.PollUri);
            await Eventually.UntilAssertedAsync(() => Assert.Equal([jti], _handled));
        }
        finally
        {
            await waiting.StopAsync();
        }
    }

    [Fact]
    public async Task WakeUpEndsThePauseAndPollsAtOnce()
    {
        _poller.Options.Interval = TimeSpan.FromHours(1);
        _poller.Start();
        try
        {
            await Eventually.UntilAsync(() => _transmitter.PollRequests == 1);
            string jti = Queue("session-1");
            await Eventually.DuringAsync(() => _handled.Count == 0, TimeSpan.FromMilliseconds(300));
            _poller.WakeUp();
            await Eventually.UntilAssertedAsync(() => Assert.Equal([jti], _handled));
        }
        finally
        {
            await _poller.StopAsync();
        }
    }

    [Fact]
    public async Task WakeUpDoesNothingWhileThePollerIsNotRunning()
    {
        Queue("session-1");
        _poller.WakeUp();
        await Eventually.DuringAsync(() => _transmitter.PollRequests == 0, TimeSpan.FromMilliseconds(300));
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task RejectedAccessTokenIsNotSentAgainWhenThereIsNoOther()
    {
        SsfPoller unauthenticated = Poller(() => new Uri(_transmitter.PollUri), "configured-token");
        int requests = _transmitter.Requests;
        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => unauthenticated.PollNowAsync());
        Assert.Contains("401", ex.Message);
        Assert.Equal(requests + 1, _transmitter.Requests);
    }

    /// <summary>
    /// RFC 8936, section 2.3: the response is a JSON document with the member <c>sets</c>, a JSON
    /// object that is empty if there are no SETs.
    /// </summary>
    [Fact]
    public async Task ResponseThatIsNotAPollResponseFailsThePoll()
    {
        string[] bodies = ["{\"sets\": []}", "{\"sets\": \"none\"}", "{\"sets\": null}", "{}", "{\"moreAvailable\": false}", "[]", "\"ok\"", "",
            "<html>Welcome</html>"];
        foreach (string body in bodies)
        {
            SsfPoller poller = Poller(new ScriptedHttpMessageHandler().Respond(HttpStatusCode.OK, body));
            SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
            // said as a poll request that failed, like any other failure of one
            Assert.StartsWith("Poll request failed: ", ex.Message);
            Assert.Contains("RFC 8936", ex.Message);
            Assert.Null(poller.LastSuccessfulPollAt);
            Assert.Equal(ex.Message, poller.LastPollError);
        }
        Assert.Equal(bodies.Length, _metrics.Polls.Count(poll => !poll.Success));
        Assert.DoesNotContain(_metrics.Polls, poll => poll.Success);
    }

    [Fact]
    public async Task EmptyResponseCountsAsNoSetsOnlyWhereTheReceiverWasToldSo()
    {
        foreach (string body in new[] { "", "  ", "{}", "{\"moreAvailable\": false}" })
        {
            SsfPoller poller = Poller(new ScriptedHttpMessageHandler().Respond(HttpStatusCode.OK, body), options => options.AllowEmptyResponse = true);
            Assert.Equal(0, await poller.PollNowAsync());
            Assert.NotNull(poller.LastSuccessfulPollAt);
            Assert.Null(poller.LastPollError);
        }
        // what is there has to be right all the same
        foreach (string body in new[] { "{\"sets\": []}", "{\"sets\": \"none\"}", "{\"sets\": null}", "[]", "\"ok\"", "<html>Welcome</html>" })
        {
            SsfPoller poller = Poller(new ScriptedHttpMessageHandler().Respond(HttpStatusCode.OK, body), options => options.AllowEmptyResponse = true);
            SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
            Assert.Contains("RFC 8936", ex.Message);
        }
    }

    [Fact]
    public async Task AcknowledgementsStayPendingWhenTheResponseIsNotAPollResponse()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        string jti = claims["jti"]!.GetValue<string>();
        ScriptedHttpMessageHandler scripted = new ScriptedHttpMessageHandler()
            .Respond(HttpStatusCode.OK, new JsonObject { ["sets"] = new JsonObject { [jti] = _transmitter.SignSet(claims) } }.ToJsonString())
            // the answer to the request that carries the acknowledgement
            .Respond(HttpStatusCode.OK, "{\"sets\": []}")
            .Respond(HttpStatusCode.OK, "{\"sets\": {}}");
        SsfPoller poller = Poller(scripted);

        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
        Assert.Contains("RFC 8936", ex.Message);
        Assert.Equal([jti], _handled);
        // whether the transmitter took the acknowledgement is not known: it is sent again
        Assert.Equal(1, poller.PendingAckCount);

        Assert.Equal(0, await poller.PollNowAsync());
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Contains(jti, scripted.Requests[2].Body);
        Assert.Null(poller.LastPollError);
    }

    [Fact]
    public async Task StopFlushesThePendingAcknowledgementsOfSeveralBatches()
    {
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
        {
            options.InitialDelay = TimeSpan.FromHours(1);
            options.MaxAckBatch = 2;
        });
        List<string> queued = [Queue("session-1"), Queue("session-2"), Queue("session-3"), Queue("session-4"), Queue("session-5")];
        _afterHandling = () => _transmitter.Available = false;
        await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
        Assert.Equal(5, poller.PendingAckCount);
        _transmitter.Available = true;

        poller.Start();
        await poller.StopAsync();

        Assert.Equal(queued, _transmitter.AcknowledgedSets);
        Assert.Equal(0, poller.PendingAckCount);
    }

    /// <summary>
    /// The flush on stop is best effort: a store that cannot be asked, a database that is gone
    /// during shutdown, must not keep the poller, and what is stopped after it, from stopping.
    /// </summary>
    [Fact]
    public async Task StopDoesNotFailWhenTheAckStoreDoes()
    {
        SsfPoller cannotCount = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
        {
            options.InitialDelay = TimeSpan.FromHours(1);
            options.AckStore = new FailingAckStore { Count = _ => throw new InvalidOperationException("database is shutting down") };
        });
        cannotCount.Start();
        await cannotCount.StopAsync();
        Assert.False(cannotCount.IsRunning);

        SsfPoller cannotRead = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
        {
            options.InitialDelay = TimeSpan.FromHours(1);
            options.AckStore = new FailingAckStore
            {
                Count = _ => 1,
                Pending = () => throw new InvalidOperationException("database is shutting down"),
            };
        });
        cannotRead.Start();
        await cannotRead.StopAsync();
        Assert.False(cannotRead.IsRunning);
    }

    /// <summary>
    /// A request of the flush on stop does not wait longer for its response than the time the flush
    /// has left, and that is the time for the response as a whole: a transmitter that sends the
    /// head and then no body holds the shutdown up as little as one that does not answer.
    /// </summary>
    [Fact]
    public async Task RequestsOfTheFlushOnStopAreGivenTheTimeTheFlushHasLeft()
    {
        foreach (bool headSent in new[] { false, true })
        {
            StallingHandler stalling = new(headSent);
            InMemorySsfPollAckStore store = new();
            await store.RecordAsync(_transmitter.Issuer, SsfPendingAck.Ack("jti-1"));
            SsfPoller poller = Poller(stalling, options =>
            {
                options.InitialDelay = TimeSpan.FromHours(1);
                options.AckStore = store;
                options.Transmitter = _transmitter.Issuer;
                options.FlushTimeout = TimeSpan.FromMilliseconds(300);
            });
            poller.Start();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            await poller.StopAsync();
            TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            Assert.Equal(1, stalling.Requests);
            // not before the flush had its time, less what a timer may fire early, and long before
            // the client would give up on the request, which is 100 seconds. The upper bound is
            // wide on purpose: a busy CI runner took 3 seconds where a laptop takes 0.3
            Assert.InRange(elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(30));
            // not acknowledged: sent with the next poll
            Assert.Equal(1, await store.CountAsync(_transmitter.Issuer));
        }
    }

    [Fact]
    public async Task StopGivesUpFlushingWhenTheTransmitterDoesNotTakeTheAcknowledgements()
    {
        // takes the first batch and fails on the second
        ScriptedHttpMessageHandler scripted = new ScriptedHttpMessageHandler()
            .Respond(HttpStatusCode.OK, "{\"sets\": {}}").Respond(HttpStatusCode.ServiceUnavailable, "");
        InMemorySsfPollAckStore store = new();
        foreach (string jti in new[] { "jti-1", "jti-2", "jti-3" })
        {
            await store.RecordAsync(_transmitter.Issuer, SsfPendingAck.Ack(jti));
        }
        SsfPoller poller = Poller(scripted, options =>
        {
            options.InitialDelay = TimeSpan.FromHours(1);
            options.MaxAckBatch = 1;
            options.AckStore = store;
            options.Transmitter = _transmitter.Issuer;
        });

        poller.Start();
        await poller.StopAsync();

        Assert.Equal(2, scripted.Requests.Count);
        Assert.Equal(2, poller.PendingAckCount);
    }

    [Fact]
    public async Task LongPollWaitsTheIntervalWhenNoSetCouldBeSettled()
    {
        // the transmitter returns a SET that was not acknowledged at once: without a pause the
        // failing handler and the transmitter are called back to back
        Queue("session-1");
        for (int i = 0; i < 1000; i++)
        {
            _failures.Enqueue(new InvalidOperationException("store is down"));
        }
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
        {
            options.LongPollingHold = TimeSpan.FromSeconds(5);
            options.Interval = TimeSpan.FromMinutes(5);
        });
        poller.Start();
        await Eventually.UntilAsync(() => _transmitter.PollRequests >= 1);
        await Eventually.DuringAsync(() => _transmitter.PollRequests == 1, TimeSpan.FromMilliseconds(500));
        await poller.StopAsync();
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task SetTheAckStoreFailsOnDoesNotKeepTheOthersFromBeingHandled()
    {
        string poison = Queue("session-1");
        string fine = Queue("session-2");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
            options.AckStore = new FailingAckStore
            {
                Record = ack =>
                {
                    if (ack.Jti == poison)
                    {
                        throw new InvalidOperationException("value too long for column JTI");
                    }
                },
            });
        Assert.True(await poller.PollNowAsync() >= 2);
        Assert.Contains(fine, _handled);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        // the poll succeeded, the SET that could not be processed shows all the same
        Assert.NotNull(poller.LastSuccessfulPollAt);
        Assert.Contains(poison, poller.LastPollError);
        // by its type: what a store throws are the words of the store
        Assert.EndsWith(": System.InvalidOperationException", poller.LastPollError);
    }

    /// <summary>
    /// A SET whose jti is longer than the stores keep is rejected, and the rejection has to reach
    /// the transmitter although a store cannot keep it either: the database stores have a column of
    /// 255 characters for the jti. Left unreported, the transmitter delivers the SET again for good.
    /// </summary>
    [Fact]
    public async Task SetWithAJtiTheStoresCannotKeepIsReportedAndNotDeliveredAgain()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        string oversized = new('j', 256);
        claims["jti"] = oversized;
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        string fine = Queue("session-2");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
            options.AckStore = new FailingAckStore
            {
                // as a database with a column of 255 characters does
                Record = ack =>
                {
                    if (ack.Jti.Length > 255)
                    {
                        throw new InvalidOperationException("value too long for type character varying(255)");
                    }
                },
            });

        await poller.PollNowAsync();

        Assert.Equal([fine], _handled);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        Assert.Equal("invalid_request", _transmitter.ReportedErrors[oversized]!["err"]!.GetValue<string>());
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Null(poller.LastPollError);
        // nothing is delivered again
        Assert.Equal(0, await poller.PollNowAsync());
    }

    /// <summary>
    /// A store as a database is: a column of 255 characters for the jti, and no text that is not
    /// Unicode or holds U+0000, as PostgreSQL has it.
    /// </summary>
    private static FailingAckStore StoreWithAColumnForTheJti()
    {
        return new FailingAckStore
        {
            Record = ack =>
            {
                if (ack.Jti.Length > 255)
                {
                    throw new InvalidOperationException("value too long for type character varying(255)");
                }
                foreach (string? text in new[] { ack.Jti, ack.ErrorDescription })
                {
                    if (text is not null && (text.Contains('\0') || !SsfUnicode.IsWellFormed(text)))
                    {
                        throw new InvalidOperationException("invalid byte sequence for encoding \"UTF8\"");
                    }
                }
            },
        };
    }

    private string QueueWithJti(string jti)
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-0"));
        claims["jti"] = jti;
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        return jti;
    }

    [Fact]
    public async Task SetWithAJtiThatIsNotUnicodeIsReportedUnderThatJtiAndNotDeliveredAgain()
    {
        // an escaped surrogate without its pair (RFC 8259, section 8.2): encoded as UTF-8 it would
        // go back as another jti, and the SET would come again
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-0"));
        claims["jti"] = "PLACEHOLDER";
        string notUnicode = _transmitter.SignSet(claims.ToJsonString().Replace("PLACEHOLDER", "\\uD800", StringComparison.Ordinal));
        JsonObject fineClaims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        string fine = fineClaims["jti"]!.GetValue<string>();
        ScriptedHttpMessageHandler scripted = new ScriptedHttpMessageHandler()
            .Respond(HttpStatusCode.OK, "{\"sets\":{\"\\uD800\":\"" + notUnicode + "\",\"" + fine + "\":\"" + _transmitter.SignSet(fineClaims) + "\"}}")
            .Respond(HttpStatusCode.OK, "{\"sets\":{}}")
            .Respond(HttpStatusCode.OK, "{\"sets\":{}}");
        SsfPoller poller = Poller(scripted, options => options.AckStore = StoreWithAColumnForTheJti());

        Assert.Equal(2, await poller.PollNowAsync());

        Assert.Equal([fine], _handled);
        Assert.Null(poller.LastPollError);
        // the report goes back under the jti as it came, escaped, with the acknowledgement of the other
        string request = scripted.Requests[1].Body!;
        Assert.Contains("\"setErrs\":{\"\\uD800\":{\"err\":\"invalid_request\"", request);
        Assert.Contains("\"ack\":[\"" + fine + "\"]", request);
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Equal(0, await poller.PollNowAsync());
        Assert.DoesNotContain("setErrs", scripted.Requests[2].Body!);
    }

    [Fact]
    public async Task ReportOfASetListedUnderAnotherJtiDoesNotCarryWhatAStoreCannotKeep()
    {
        // the key is fine, so the report goes to the store, and its description names the jti of
        // the SET, which holds U+0000 or is not Unicode
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("s"));
        claims["jti"] = "order-\0-1";
        _transmitter.QueueSet("listed-1", _transmitter.SignSet(claims));
        claims["jti"] = "PLACEHOLDER";
        _transmitter.QueueSet("listed-2", _transmitter.SignSet(claims.ToJsonString().Replace("PLACEHOLDER", "order-\\uD800-2", StringComparison.Ordinal)));
        string fine = Queue("session-1");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken,
            options => options.AckStore = StoreWithAColumnForTheJti());

        Assert.Equal(3, await poller.PollNowAsync());

        Assert.Equal([fine], _handled);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        Assert.Equal(["listed-1", "listed-2"], _transmitter.ReportedErrors.Keys.Order());
        string first = _transmitter.ReportedErrors["listed-1"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("invalid_request", first);
        Assert.Contains("order-\uFFFD-1", first);
        Assert.Contains("listed-1", first);
        Assert.Null(poller.LastPollError);
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Equal(0, await poller.PollNowAsync());
    }

    [Fact]
    public async Task SetWithAJtiThatHoldsNulIsReportedAndNotDeliveredAgain()
    {
        // Unicode, and written as \u0000 in JSON, but PostgreSQL keeps it in no text column: the
        // SET could not be remembered as processed
        string nul = QueueWithJti("order-\0-1");
        string fine = Queue("session-1");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken,
            options => options.AckStore = StoreWithAColumnForTheJti());

        Assert.Equal(2, await poller.PollNowAsync());

        Assert.Equal([fine], _handled);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        Assert.Equal("invalid_request", Assert.Single(_transmitter.ReportedErrors, error => error.Key == nul).Value!["err"]!.GetValue<string>());
        Assert.Single(_transmitter.ReportedErrors);
        Assert.Null(poller.LastPollError);
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Equal(0, await poller.PollNowAsync());
    }

    [Fact]
    public async Task ReportThePollerKeepsItselfIsNotSentToAnotherEndpoint()
    {
        using TestTransmitter other = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "other.example");
        using HttpClient both = new(new HostRouting(_transmitter, other));
        Uri endpoint = new(_transmitter.PollUri);
        SsfPoller poller = Poller(() => endpoint, SsfTransmitterTokenProviders.Fixed(TestTransmitter.DefaultAccessToken), both,
            options => options.AckStore = StoreWithAColumnForTheJti());
        string oversized = QueueWithJti(new string('j', 256));
        string fine = Queue("session-1");
        // the SETs are handled, the request that acknowledges them fails
        _afterHandling = () => _transmitter.Available = false;
        await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
        Assert.Equal(2, await poller.GetPendingAckCountAsync());
        _afterHandling = () => { };

        // the endpoint changes: what waits for the first transmitter is not for the second one,
        // neither what is in the store nor what the poller keeps itself
        endpoint = new Uri(other.PollUri);
        Assert.Equal(0, await poller.GetPendingAckCountAsync());
        Assert.Equal(0, await poller.PollNowAsync());
        Assert.Equal(1, other.PollRequests);
        Assert.False(other.LastPollRequest.ContainsKey("ack"));
        Assert.False(other.LastPollRequest.ContainsKey("setErrs"));
        Assert.Empty(other.ReportedErrors);

        // and it still waits for the first one
        _transmitter.Available = true;
        endpoint = new Uri(_transmitter.PollUri);
        Assert.Equal(2, await poller.GetPendingAckCountAsync());
        Assert.Equal(0, await poller.PollNowAsync());
        Assert.Equal([oversized], _transmitter.ReportedErrors.Keys);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        Assert.Equal(0, await poller.GetPendingAckCountAsync());
    }

    [Fact]
    public async Task ReportsThePollerKeepsItselfAreBoundedForAllEndpointsTogetherAndTheOnePolledNowGoesFirst()
    {
        using TestTransmitter other = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "other.example");
        using HttpClient both = new(new HostRouting(_transmitter, other));
        Uri endpoint = new(_transmitter.PollUri);
        SsfPoller poller = Poller(() => endpoint, SsfTransmitterTokenProviders.Fixed(TestTransmitter.DefaultAccessToken), both, options =>
        {
            options.AckStore = StoreWithAColumnForTheJti();
            options.MaxEvents = 200;
        });
        List<string> oversized = [];
        for (int i = 0; i < 100; i++)
        {
            oversized.Add(QueueWithJti(new string('j', 256) + i));
        }
        Queue("session-1");
        _afterHandling = () => _transmitter.Available = false;
        await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
        // 100 reports the poller keeps itself and an acknowledgement in the store
        Assert.Equal(101, await poller.GetPendingAckCountAsync());
        _afterHandling = () => { };

        // a SET of the other endpoint whose report the store cannot keep either: it is not issued
        // by the transmitter the poller verifies for, and it takes the place of the oldest report
        // that waits for the first endpoint
        endpoint = new Uri(other.PollUri);
        string strange = new('s', 256);
        JsonObject claims = other.SetClaims("CaepSessionRevoked", Opaque("session-2"));
        claims["jti"] = strange;
        other.QueueSet(other.SignSet(claims));
        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal([strange], other.ReportedErrors.Keys);

        // the first endpoint gets the 99 that are left, and delivers the SET whose report made
        // room again, which is reported then
        _transmitter.Available = true;
        endpoint = new Uri(_transmitter.PollUri);
        Assert.Equal(100, await poller.GetPendingAckCountAsync());
        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal(oversized.Order(), _transmitter.ReportedErrors.Keys.Order());
        Assert.Equal(0, await poller.PollNowAsync());
    }

    [Fact]
    public async Task StopDoesNotFlushWhileTheTransmitterAskedToWait()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        string jti = claims["jti"]!.GetValue<string>();
        ScriptedHttpMessageHandler scripted = new ScriptedHttpMessageHandler()
            .Respond(HttpStatusCode.OK, "{\"sets\":{\"" + jti + "\":\"" + _transmitter.SignSet(claims) + "\"}}")
            .Respond(HttpStatusCode.TooManyRequests, new Dictionary<string, string> { ["Retry-After"] = "60" }, "")
            .Respond(HttpStatusCode.OK, "{\"sets\": {}}");
        SsfPoller poller = Poller(scripted, options => options.InitialDelay = TimeSpan.FromHours(1));
        // the SET is handled, and the request that acknowledges it is answered with 429
        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => poller.PollNowAsync());
        Assert.Contains("429", ex.Message);
        Assert.Equal([jti], _handled);
        Assert.Equal(2, scripted.Requests.Count);
        Assert.Equal(1, await poller.GetPendingAckCountAsync());

        poller.Start();
        await poller.StopAsync();

        // RFC 9110, section 10.2.3: the acknowledgement stays pending
        Assert.Equal(2, scripted.Requests.Count);
        Assert.Equal(1, await poller.GetPendingAckCountAsync());
    }

    /// <summary>
    /// Sends a request to the transmitter whose issuer has its host.
    /// </summary>
    private sealed class HostRouting(params TestTransmitter[] transmitters) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TestTransmitter transmitter = transmitters.First(t => new Uri(t.Issuer).Host == request.RequestUri!.Host);
            return new HttpMessageInvoker(transmitter.Handler, disposeHandler: false).SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// A SET the poller cannot even report, its jti is longer than what is kept in memory for a
    /// transmitter that does not follow the rules, is not settled: the transmitter returns it at
    /// once, so a long poll has to wait the interval before it asks again, as for a SET a handler
    /// fails on.
    /// </summary>
    [Fact]
    public async Task LongPollWaitsTheIntervalForASetThatCannotBeReported()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        claims["jti"] = new string('j', 8 * 1024 + 1);
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options =>
        {
            options.LongPollingHold = TimeSpan.FromSeconds(5);
            options.Interval = TimeSpan.FromMinutes(5);
        });
        poller.Start();
        await Eventually.UntilAsync(() => _transmitter.PollRequests >= 1);
        await Eventually.DuringAsync(() => _transmitter.PollRequests == 1, TimeSpan.FromMilliseconds(500));
        await poller.StopAsync();
        Assert.Empty(_transmitter.ReportedErrors);
        Assert.Equal(0, poller.PendingAckCount);
    }

    /// <summary>
    /// A poll goes on fetching while the transmitter has more and the last response made progress.
    /// When none of its SETs could be settled, the next request would return the same ones: the
    /// poll ends there instead of asking up to a hundred times for nothing.
    /// </summary>
    [Fact]
    public async Task PollDoesNotAskForMoreWhenNoSetOfAResponseCouldBeSettled()
    {
        // a SET that cannot be reported, and a SET a handler fails on: with one SET per request the
        // transmitter returns the first again and again, and says that there is more
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        claims["jti"] = new string('j', 8 * 1024 + 1);
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        Queue("session-2");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options => options.MaxEvents = 1);
        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal(1, _transmitter.PollRequests);
        Assert.Empty(_handled);
    }

    [Fact]
    public async Task PollDoesNotAskForMoreWhenTheHandlerFailsOnEverySetOfAResponse()
    {
        Queue("session-1");
        Queue("session-2");
        for (int i = 0; i < 1000; i++)
        {
            _failures.Enqueue(new InvalidOperationException("store is down"));
        }
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options => options.MaxEvents = 1);
        Assert.Equal(1, await poller.PollNowAsync());
        Assert.Equal(1, _transmitter.PollRequests);
        // the handler recovers: the backlog is fetched in one poll, request after request
        _failures.Clear();
        Assert.Equal(2, await poller.PollNowAsync());
        Assert.Equal(2, _handled.Count);
    }

    /// <summary>
    /// A request carries at most <see cref="SsfPollerOptions.MaxAckBatch"/> acknowledgements and
    /// error reports, the reports kept in memory for a jti no store can keep included.
    /// </summary>
    [Fact]
    public async Task ReportsKeptInMemoryCountForTheAckBatch()
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        string oversized = new('j', 256);
        claims["jti"] = oversized;
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        string fine = Queue("session-2");
        SsfPoller poller = Poller(() => new Uri(_transmitter.PollUri), TestTransmitter.DefaultAccessToken, options => options.MaxAckBatch = 1);

        // the poll, and the one request that acknowledges right away
        await poller.PollNowAsync();
        Assert.Equal(1, Sent(_transmitter.LastPollRequest));
        Assert.Equal(1, poller.PendingAckCount);
        Assert.Equal(1, _transmitter.AcknowledgedSets.Count + _transmitter.ReportedErrors.Count);

        // the rest with the next poll
        await poller.PollNowAsync();
        Assert.Equal(1, Sent(_transmitter.LastPollRequest));
        Assert.Equal(0, poller.PendingAckCount);
        Assert.Equal([fine], _transmitter.AcknowledgedSets);
        Assert.Equal([oversized], _transmitter.ReportedErrors.Keys);

        static int Sent(JsonObject request)
        {
            return ((request["ack"] as JsonArray)?.Count ?? 0) + ((request["setErrs"] as JsonObject)?.Count ?? 0);
        }
    }

    [Fact]
    public async Task ReportsFailedPollRequest()
    {
        SsfPoller unauthenticated = Poller(() => new Uri(_transmitter.PollUri), "wrong-token");
        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => unauthenticated.PollNowAsync());
        Assert.Contains("401", ex.Message);
        Assert.Equal(1, _metrics.Polls.Count(p => !p.Success));
        Assert.Contains("401", unauthenticated.LastPollError);
        Assert.NotNull(unauthenticated.LastPollAt);
        Assert.Null(unauthenticated.LastSuccessfulPollAt);
    }

    [Fact]
    public async Task FailsOnAPollResponseLargerThanTheHttpClientBuffers()
    {
        // the hosting integration bounds the receiver's clients with Http:MaxResponseSize; a larger
        // response fails the poll as if the transmitter were unavailable
        _http.MaxResponseContentBufferSize = 1024;
        for (int i = 0; i < 5; i++)
        {
            Queue("session-" + i);
        }

        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => _poller.PollNowAsync());

        Assert.Equal(0, ex.StatusCode);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Empty(_handled);
        Assert.Empty(_transmitter.AcknowledgedSets);
    }

    [Fact]
    public async Task AcknowledgementsWaitInTheStoreUntilARequestCarriedThem()
    {
        InMemorySsfPollAckStore store = new();
        _poller.Options.AckStore = store;
        _poller.Options.Transmitter = _transmitter.Issuer;
        string jti = Queue("session-1");
        _transmitter.QueueSet("broken", "not-a-set");
        // the transmitter goes away between handling the SETs and the request that acknowledges them
        _afterHandling = () => _transmitter.Available = false;

        SsfPollException ex = await Assert.ThrowsAsync<SsfPollException>(() => _poller.PollNowAsync());
        Assert.Contains("503", ex.Message);

        Assert.Equal([jti], _handled);
        Assert.Empty(_transmitter.AcknowledgedSets);
        Assert.Equal([jti, "broken"], (await store.PendingAsync(_transmitter.Issuer, 10)).Select(ack => ack.Jti));
        Assert.Equal(2, _poller.PendingAckCount);
        Assert.Equal(2, await _poller.GetPendingAckCountAsync());

        _transmitter.Available = true;
        _afterHandling = () => { };
        await _poller.PollNowAsync();
        Assert.Equal([jti], _transmitter.AcknowledgedSets);
        Assert.Equal(["broken"], _transmitter.ReportedErrors.Keys);
        Assert.Equal(0, await store.CountAsync(_transmitter.Issuer));
        Assert.Equal(0, _poller.PendingAckCount);
    }

    [Fact]
    public async Task AcknowledgementsAreSentInBatches()
    {
        _poller.Options.MaxAckBatch = 2;
        List<string> queued = [Queue("session-1"), Queue("session-2"), Queue("session-3")];

        Assert.Equal(3, await _poller.PollNowAsync());
        // the request after handling carried two, the third waits for the next poll
        Assert.Equal([queued[0], queued[1]], _transmitter.AcknowledgedSets);
        Assert.Equal(1, _poller.PendingAckCount);

        await _poller.PollNowAsync();
        Assert.Equal(queued, _transmitter.AcknowledgedSets);
        Assert.Equal(0, _poller.PendingAckCount);
    }

    [Fact]
    public async Task PendingAcknowledgementsAreAGauge()
    {
        _poller.Options.Transmitter = _transmitter.Issuer;
        _poller.Options.InitialDelay = TimeSpan.FromHours(1);
        _poller.Start();
        await _poller.StopAsync();
        Func<int> gauge = _metrics.PendingAcks[_transmitter.Issuer];
        Assert.Equal(0, gauge());
        string jti = Queue("session-1");
        _afterHandling = () => _transmitter.Available = false;
        await Assert.ThrowsAsync<SsfPollException>(() => _poller.PollNowAsync());
        Assert.Equal([jti], _handled);
        Assert.Equal(1, gauge());
    }

    [Fact]
    public async Task PollerStoppedRightAfterStartingIsSafe()
    {
        // StopAsync may dispose the cancellation source before the poll loop has started; the
        // loop must not fault on that (seen on a slow CI runner)
        for (int i = 0; i < 25; i++)
        {
            _poller.Start();
            await _poller.StopAsync();
        }
        Assert.False(_poller.IsRunning);
    }

    [Fact]
    public async Task StopFlushesThePendingAcknowledgements()
    {
        _poller.Options.InitialDelay = TimeSpan.FromHours(1);
        string jti = Queue("session-1");
        _afterHandling = () => _transmitter.Available = false;
        await Assert.ThrowsAsync<SsfPollException>(() => _poller.PollNowAsync());
        Assert.Equal(1, _poller.PendingAckCount);
        _transmitter.Available = true;

        _poller.Start();
        await _poller.StopAsync();

        Assert.Equal([jti], _transmitter.AcknowledgedSets);
        Assert.Equal(0, _poller.PendingAckCount);
    }

    [Fact]
    public async Task LongPollIsHeldUntilASetArrives()
    {
        _transmitter.LongPollHold = TimeSpan.FromSeconds(5);
        _poller.Options.LongPollingHold = TimeSpan.FromSeconds(5);
        _poller.Options.Interval = TimeSpan.FromSeconds(30);
        Assert.True(_poller.IsLongPolling);
        _poller.Start();
        try
        {
            await Eventually.UntilAsync(() => _transmitter.PollRequests >= 1);
            Assert.False(_transmitter.LastPollRequest["returnImmediately"]!.GetValue<bool>());
            Assert.Empty(_handled);

            DateTimeOffset queuedAt = DateTimeOffset.UtcNow;
            string jti = Queue("session-1");
            await Eventually.UntilAssertedAsync(() => Assert.Equal([jti], _handled), TimeSpan.FromSeconds(3));
            // handled while the request was held, long before the hold time elapsed
            Assert.True(DateTimeOffset.UtcNow - queuedAt < TimeSpan.FromSeconds(3));
            // the next request went out right away and carries the acknowledgement
            await Eventually.UntilAssertedAsync(() => Assert.Equal([jti], _transmitter.AcknowledgedSets), TimeSpan.FromSeconds(3));
            Assert.False(_transmitter.LastPollRequest["returnImmediately"]!.GetValue<bool>());
        }
        finally
        {
            await _poller.StopAsync();
        }
    }

    [Fact]
    public async Task LongPollAgainstATransmitterThatAnswersAtOnceWaitsTheInterval()
    {
        // the test transmitter does not hold by default
        _poller.Options.LongPollingHold = TimeSpan.FromSeconds(5);
        _poller.Options.Interval = TimeSpan.FromMinutes(5);
        _poller.Start();
        try
        {
            await Eventually.UntilAsync(() => _transmitter.PollRequests >= 1);
            await Eventually.DuringAsync(() => _transmitter.PollRequests == 1, TimeSpan.FromSeconds(1));
        }
        finally
        {
            await _poller.StopAsync();
        }
    }

    [Fact]
    public async Task StopInterruptsAHeldLongPoll()
    {
        _transmitter.LongPollHold = TimeSpan.FromSeconds(30);
        _poller.Options.LongPollingHold = TimeSpan.FromSeconds(30);
        _poller.Start();
        await Eventually.UntilAsync(() => _transmitter.PollRequests >= 1);
        DateTimeOffset stoppedAt = DateTimeOffset.UtcNow;
        await _poller.StopAsync();
        Assert.True(DateTimeOffset.UtcNow - stoppedAt < TimeSpan.FromSeconds(5));
        Assert.False(_poller.IsRunning);
    }

    [Fact]
    public async Task PollNowAsksForAnImmediateAnswerEvenWhenLongPolling()
    {
        _transmitter.LongPollHold = TimeSpan.FromSeconds(30);
        _poller.Options.LongPollingHold = TimeSpan.FromSeconds(30);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Assert.Equal(0, await _poller.PollNowAsync());
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.True(_transmitter.LastPollRequest["returnImmediately"]!.GetValue<bool>());
    }

    [Fact]
    public void RejectsInvalidOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Poller(() => null, "t", options => options.Interval = TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Poller(() => null, "t", options => options.MaxEvents = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Poller(() => null, "t", options => options.LongPollingHold = TimeSpan.Zero));
    }

    private string Queue(string sessionId)
    {
        JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque(sessionId));
        _transmitter.QueueSet(_transmitter.SignSet(claims));
        return claims["jti"]!.GetValue<string>();
    }

    /// <summary>
    /// An in-memory store that fails where a test tells it to.
    /// </summary>
    private sealed class FailingAckStore : ISsfPollAckStore
    {
        private readonly InMemorySsfPollAckStore _store = new();

        public Action<SsfPendingAck> Record { get; init; } = _ => { };

        public Action Pending { get; init; } = () => { };

        /// <summary>the number of pending acknowledgements, given the one of the store</summary>
        public Func<int, int> Count { get; init; } = count => count;

        public ValueTask RecordAsync(string issuer, SsfPendingAck ack, CancellationToken cancellationToken = default)
        {
            Record(ack);
            return _store.RecordAsync(issuer, ack, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfPendingAck>> PendingAsync(string issuer, int limit, CancellationToken cancellationToken = default)
        {
            Pending();
            return _store.PendingAsync(issuer, limit, cancellationToken);
        }

        public ValueTask RemoveAsync(string issuer, IEnumerable<string> jtis, CancellationToken cancellationToken = default)
        {
            return _store.RemoveAsync(issuer, jtis, cancellationToken);
        }

        public async ValueTask<int> CountAsync(string issuer, CancellationToken cancellationToken = default)
        {
            return Count(await _store.CountAsync(issuer, cancellationToken));
        }
    }

    /// <summary>
    /// A transmitter that does not answer, or sends the head of a response and never its body.
    /// </summary>
    private sealed class StallingHandler(bool headSent) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (headSent)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new NeverEndingContent() };
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class NeverEndingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
