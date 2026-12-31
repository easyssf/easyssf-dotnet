using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// A URL in a message or a log has no query, fragment or user information: a URL of an
/// authorization server or a push endpoint may hold a secret there, and a request of a receiver a
/// token (which RFC 6750, section 2.3 allows a client to try).
/// </summary>
public class SsfUrlsInMessagesTests
{
    [Fact]
    public void RefusedIssuerOfAnAuthorizationServerIsNamedWithoutItsQuery()
    {
        foreach (string issuer in new[]
        {
            "https://login.example/realm?access_token=s3cr3t", "https://login.example/realm#s3cr3t", "ftp://user:s3cr3t@login.example/realm",
            "https:///realm?access_token=s3cr3t", "https://login example/?access_token=s3cr3t", "https://user:s3cr3t@login.example/realm",
        })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer(issuer));
            Assert.DoesNotContain("s3cr3t", ex.Message);
        }
        Assert.Contains("https://login.example/realm (the rest of the URL is left out)",
            Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("https://login.example/realm?access_token=s3cr3t")).Message);
    }

    [Fact]
    public void RefusedUrlPatternIsNamedWithoutItsQuery()
    {
        foreach (string pattern in new[]
        {
            "https://receiver.example/push?token=s3cr3t*", "https://user:s3cr3t@receiver.example/push", "https://receiver.example/push#s3cr3t",
            "receiver.example/push?token=s3cr3t",
        })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfUrlPatterns.Validate([pattern]));
            Assert.DoesNotContain("s3cr3t", ex.Message);
        }
    }

    /// <summary>
    /// A record prints all its members, and these two have the credentials of the caller. What
    /// logs a request, or an exception that names one, gets the method, the URL without its
    /// query, and which credentials there are.
    /// </summary>
    [Fact]
    public void RequestOfAReceiverIsShownWithoutItsQueryAndItsCredentials()
    {
        Uri url = new("https://transmitter.example/streams?stream_id=1&access_token=s3cr3t");
        string endpoint = new SsfEndpointRequest("GET", url, "Bearer s3cr3t-token", "{\"s3cr3t\":1}"u8.ToArray(), "s3cr3t.dpop.proof",
            Headers: new Dictionary<string, string> { ["Origin"] = "https://page.example" }).ToString();
        Assert.Contains("https://transmitter.example/streams", endpoint);
        Assert.Contains("GET", endpoint);
        Assert.DoesNotContain("s3cr3t", endpoint);
        string authentication = new SsfAuthenticationRequest("GET", url, "Bearer s3cr3t-token", "s3cr3t.dpop.proof").ToString();
        Assert.Contains("https://transmitter.example/streams", authentication);
        Assert.DoesNotContain("s3cr3t", authentication);
    }

    /// <summary>
    /// What a receiver says about a SET it refuses is kept with the entry of the outbox: its error
    /// code if it is one that is known, and not its description, which may quote the push
    /// endpoint with its query or the header of the push.
    /// </summary>
    [Fact]
    public async Task RefusedPushIsKeptByAKnownErrorCodeAndNotByWhatTheReceiverSays()
    {
        Uri endpoint = new("https://receiver.example/push?token=s3cr3t");
        using HttpClient http = new(new Answering(
            _ => Answer(400, "{\"err\":\"invalid_key\",\"description\":\"no key for https://receiver.example/push?token=s3cr3t\"}"),
            _ => Answer(400, "{\"err\":\"Bearer-s3cr3t\",\"description\":\"s3cr3t\"}"),
            request => throw new HttpRequestException(HttpRequestError.ConnectionError, "POST " + request.RequestUri),
            // an HTTP handler of the application may fail with any exception, and name the endpoint in it
            request => throw new InvalidOperationException("POST " + request.RequestUri + " failed")));
        HttpSsfSetPusher pusher = new(http);
        SsfPushResult known = await pusher.PushAsync(endpoint, "Bearer s3cr3t", "a.b.c");
        Assert.Equal(new SsfPushResult(SsfPushOutcome.Rejected, "The receiver refused the SET with invalid_key", null), known);
        SsfPushResult unknown = await pusher.PushAsync(endpoint, "Bearer s3cr3t", "a.b.c");
        Assert.Equal(new SsfPushResult(SsfPushOutcome.Rejected, "The receiver refused the SET with invalid_request", null), unknown);
        SsfPushResult unreachable = await pusher.PushAsync(endpoint, "Bearer s3cr3t", "a.b.c");
        Assert.Equal(SsfPushOutcome.Failed, unreachable.Outcome);
        Assert.DoesNotContain("s3cr3t", unreachable.Error);
        SsfPushResult unexpected = await pusher.PushAsync(endpoint, "Bearer s3cr3t", "a.b.c");
        Assert.Equal(new SsfPushResult(SsfPushOutcome.Failed, "The push failed: System.InvalidOperationException", null), unexpected);
    }

    /// <summary>
    /// A pusher of the application that throws has failed a push: the SET is tried again, and what
    /// is kept with it is the type of what was thrown, not its words.
    /// </summary>
    [Fact]
    public async Task PusherThatThrowsFailsThePushAndIsNamedByItsType()
    {
        SsfTransmitterSettings settings = new("https://idp.example") { EventsSupported = ["CaepSessionRevoked"] };
        await using SsfTransmitter transmitter = new(settings, EasySsf.Transmitter.Set.SsfSetSigner.Generate(),
            new SsfTransmitterParts { Pusher = new Throwing() });
        await transmitter.CreateStreamAsync("receiver", EasySsf.Core.Support.SsfJson.Parse(
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push?token=s3cr3t\"}}"));
        await transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!,
            EasySsf.Core.Event.SsfSubject.ForIssSub("https://idp.example", "alice"));
        await transmitter.DeliverDueAsync();
        EasySsf.Transmitter.Outbox.SsfOutboxEntry entry = Assert.Single(await transmitter.Outbox.ListAsync(), waiting => !waiting.AboutStream);
        Assert.Equal(EasySsf.Transmitter.Outbox.SsfOutboxStatus.Pending, entry.Status);
        Assert.Equal(1, entry.Attempts);
        Assert.Equal("The push failed: System.InvalidOperationException", entry.LastError);
    }

    /// <summary>
    /// Nothing of SSF logs in with a password in a URL: an issuer names a transmitter or an
    /// authorization server, and a push is authorized with the authorization_header of the stream.
    /// </summary>
    [Fact]
    public void UserInformationIsRefusedInAnIssuerAndInWhereTheTransmitterCalls()
    {
        ArgumentException issuer = Assert.Throws<ArgumentException>(() => new SsfTransmitterSettings("https://user:pw0rd@idp.example"));
        Assert.Contains("user information", issuer.Message);
        Assert.DoesNotContain("pw0rd", issuer.Message);
        ArgumentException server = Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("https://user:pw0rd@login.example/realm"));
        Assert.Contains("user information", server.Message);
        Assert.DoesNotContain("pw0rd", server.Message);
        SsfTransmitterSettings settings = new("https://idp.example") { InsecurePushEndpointPatterns = ["http://*"] };
        Assert.True(settings.MayPushTo(new Uri("https://receiver.example/push")));
        Assert.False(settings.MayPushTo(new Uri("https://user:pw0rd@receiver.example/push")));
        Assert.False(settings.MayPushTo(new Uri("http://user:pw0rd@receiver.example/push")));
    }

    /// <summary>
    /// A receiver of easyssf keeps the error code a transmitter answers with if it is one it
    /// knows. The codes of this transmitter are among them.
    /// </summary>
    [Fact]
    public async Task ErrorCodesOfTheEndpointsAreKnownToAReceiverOfEasyssf()
    {
        SsfTransmitterSettings settings = new("https://idp.example") { EventsSupported = ["CaepSessionRevoked"] };
        await using SsfTransmitter transmitter = new(settings, EasySsf.Transmitter.Set.SsfSetSigner.Generate());
        SsfTransmitterEndpoints endpoints = new(transmitter, new FixedTokenSsfReceiverAuthenticator("receiver", "token"));
        foreach ((string method, string url, string? authorization, string? body) in new (string, string, string?, string?)[]
        {
            ("GET", "https://idp.example/streams?stream_id=none", "Bearer token", null),
            ("GET", "https://idp.example/streams", null, null),
            ("GET", "https://idp.example/streams", "Bearer wrong", null),
            ("POST", "https://idp.example/streams", "Bearer token", "{\"delivery\":3}"),
            ("POST", "https://idp.example/verify", "Bearer token", "{\"stream_id\":\"none\"}"),
        })
        {
            SsfEndpointResponse response = await endpoints.HandleAsync(new SsfEndpointRequest(method, new Uri(url), authorization,
                (body is null) ? null : System.Text.Encoding.UTF8.GetBytes(body)));
            Assert.True(response.Status >= 400, method + " " + url);
            if (!string.IsNullOrEmpty(response.Body) && EasySsf.Core.Support.SsfJson.Parse(response.Body).StringMember("error") is { } code)
            {
                Assert.Equal(code, EasySsf.Core.SsfDeliveryProtocol.KnownErrorCode(code));
            }
        }
    }

    private static HttpResponseMessage Answer(int status, string body)
    {
        return new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private sealed class Answering(params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        private int _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(answers[_next++](request));
        }
    }

    private sealed class Throwing : ISsfSetPusher
    {
        public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("POST " + endpoint + " failed");
        }
    }
}
