using System.Net;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// How a push is authorized beyond the header a receiver names for its stream.
/// </summary>
public sealed class SsfPushAuthorizerTests
{
    private static readonly Uri Endpoint = new("https://receiver.example/push");

    private static readonly SsfPushContext Stream = new("https://tx.example", "receiver", "stream-1") { AuthorizationHeader = "Bearer s3cr3t-of-the-stream" };

    /// <summary>
    /// A receiver that answers as a test says and notes what it was sent.
    /// </summary>
    private sealed class Receiver : HttpMessageHandler
    {
        public Queue<HttpStatusCode> Answers { get; } = new();

        public List<(string? Authorization, string? Nonce, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values) ? string.Join(",", values) : null,
                request.Headers.TryGetValues("DPoP-Nonce", out IEnumerable<string>? nonce) ? string.Join(",", nonce) : null,
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            HttpResponseMessage response = new(Answers.TryDequeue(out HttpStatusCode status) ? status : HttpStatusCode.Accepted);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Headers.TryAddWithoutValidation("DPoP-Nonce", "nonce-1");
            }
            return response;
        }
    }

    private sealed class Failing : ISsfPushAuthorizer
    {
        public int Calls { get; private set; }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, SsfPushContext context, HttpClient client, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("no token from https://user:s3cr3t@as.example/token");
        }
    }

    /// <summary>
    /// Gets a token of its own, and sends again with the nonce the receiver hands out.
    /// </summary>
    private sealed class TokenAndNonce : ISsfPushAuthorizer
    {
        public List<SsfPushContext> Contexts { get; } = [];

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, SsfPushContext context, HttpClient client, CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            // what is sent again is a copy, made before the request is sent
            HttpRequestMessage again = await SsfPushAuthorizers.CopyOf(request, cancellationToken);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer token-for-" + context.Receiver);
            HttpResponseMessage first = await client.SendAsync(request, cancellationToken);
            if (first.StatusCode != HttpStatusCode.Unauthorized || !first.Headers.TryGetValues("DPoP-Nonce", out IEnumerable<string>? nonce))
            {
                again.Dispose();
                return first;
            }
            first.Dispose();
            again.Headers.TryAddWithoutValidation("Authorization", "Bearer token-for-" + context.Receiver);
            again.Headers.TryAddWithoutValidation("DPoP-Nonce", nonce.First());
            return await client.SendAsync(again, cancellationToken);
        }
    }

    // ---- what goes wrong

    /// <summary>
    /// What authorizes a push could not be had: the push has failed and is tried again, and what
    /// is kept of it names the type of what was thrown and none of its text.
    /// </summary>
    [Fact]
    public async Task AuthorizerThatThrowsIsAPushThatFailedAndQuotedByItsTypeOnly()
    {
        Receiver receiver = new();
        using HttpClient http = new(receiver);
        HttpSsfSetPusher pusher = new(http, null, new Failing());
        SsfPushResult result = await pusher.PushAsync(Stream, Endpoint, "a.b.c");
        Assert.Equal(SsfPushOutcome.Failed, result.Outcome);
        Assert.Equal("The push failed: System.InvalidOperationException", result.Error);
        Assert.Empty(receiver.Requests);
    }

    /// <summary>
    /// A header of the stream that is no header value is never sent, in part or otherwise,
    /// whoever authorizes the push.
    /// </summary>
    [Fact]
    public async Task HeaderThatIsNoHeaderValueIsNotHandedToAnAuthorizer()
    {
        Receiver receiver = new();
        using HttpClient http = new(receiver);
        Failing authorizer = new();
        SsfPushResult result = await new HttpSsfSetPusher(http, null, authorizer).PushAsync(Stream with { AuthorizationHeader = "Bearer a\r\nX-Injected: 1" }, Endpoint, "a.b.c");
        Assert.Equal((SsfPushOutcome.Failed, "The Authorization header of the stream is no header value"), (result.Outcome, result.Error));
        Assert.Equal(0, authorizer.Calls);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public void ContextOfAPushIsShownWithoutTheHeaderOfItsStream()
    {
        string shown = Stream.ToString();
        Assert.DoesNotContain("s3cr3t", shown);
        Assert.Contains("authorizationHeader=(set)", shown);
        Assert.Contains("authorizationHeader=(none)", (Stream with { AuthorizationHeader = null }).ToString());
    }

    // ---- what an authorizer does

    [Fact]
    public async Task HeaderOfTheStreamIsSentUnlessAnAuthorizerSaysOtherwise()
    {
        Receiver receiver = new();
        using HttpClient http = new(receiver);
        HttpSsfSetPusher pusher = new(http);
        Assert.Equal(SsfPushOutcome.Delivered, (await pusher.PushAsync(Stream, Endpoint, "a.b.c")).Outcome);
        Assert.Equal(SsfPushOutcome.Delivered, (await pusher.PushAsync(Endpoint, "Bearer other", "d.e.f")).Outcome);
        Assert.Equal(SsfPushOutcome.Delivered, (await pusher.PushAsync(Stream with { AuthorizationHeader = null }, Endpoint, "g.h.i")).Outcome);
        Assert.Equal([("Bearer s3cr3t-of-the-stream", null, "a.b.c"), ("Bearer other", null, "d.e.f"), (null, null, "g.h.i")], receiver.Requests);
    }

    [Fact]
    public async Task AuthorizerSendsWithATokenOfItsOwnAndAgainWhenTheReceiverAsksForSomething()
    {
        Receiver receiver = new();
        receiver.Answers.Enqueue(HttpStatusCode.Unauthorized);
        using HttpClient http = new(receiver);
        TokenAndNonce authorizer = new();
        SsfPushResult result = await new HttpSsfSetPusher(http, null, authorizer).PushAsync(Stream, Endpoint, "a.b.c");
        Assert.Equal(SsfPushOutcome.Delivered, result.Outcome);
        Assert.Equal([("Bearer token-for-receiver", null, "a.b.c"), ("Bearer token-for-receiver", "nonce-1", "a.b.c")], receiver.Requests);
        Assert.Same(Stream, Assert.Single(authorizer.Contexts));
    }

    /// <summary>
    /// The transmitter hands the authorizer the stream a push is for: the issuer, the receiver
    /// with what is registered of it, the stream and the header the receiver named.
    /// </summary>
    [Fact]
    public async Task TransmitterSaysWhichStreamAPushIsFor()
    {
        Receiver receiver = new();
        using HttpClient http = new(receiver);
        TokenAndNonce authorizer = new();
        using SsfSetSigner signer = SsfSetSigner.Generate();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"] }, signer,
            new SsfTransmitterParts { Pusher = new HttpSsfSetPusher(http, null, authorizer) });
        await transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { Description = "the receiver of the test" });
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\",\"authorization_header\":\"Bearer of-the-stream\"}}"))).StreamId!;
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, SsfSubject.ForIssSub("https://idp.example", "alice"));
        await transmitter.DeliverDueAsync();

        SsfPushContext context = authorizer.Contexts[^1];
        Assert.Equal(("https://tx.example", "receiver", streamId, "Bearer of-the-stream"), (context.Issuer, context.Receiver, context.StreamId, context.AuthorizationHeader));
        Assert.Equal("the receiver of the test", context.Registration!.Description);
        Assert.All(receiver.Requests, request => Assert.Equal("Bearer token-for-receiver", request.Authorization));
        Assert.Contains(await transmitter.Outbox.ListAsync(), entry => !entry.AboutStream && entry.Status == SsfOutboxStatus.Delivered);
    }
}
