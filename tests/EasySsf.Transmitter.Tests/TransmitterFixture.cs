using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// A clock tests move by hand.
/// </summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow()
    {
        return _now;
    }

    // what is timed passes as the clock is moved
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        return _now.UtcTicks;
    }

    public void Advance(TimeSpan duration)
    {
        _now += duration;
    }
}

/// <summary>
/// A pusher that records what it was given and answers as a test says.
/// </summary>
public sealed class RecordingPusher : ISsfSetPusher
{
    public List<(Uri Endpoint, string? Authorization, string Set)> Pushes { get; } = [];

    public Queue<SsfPushResult> Results { get; } = new();

    public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
    {
        Pushes.Add((endpoint, authorizationHeader, set));
        return Task.FromResult(Results.TryDequeue(out SsfPushResult? result) ? result : new SsfPushResult(SsfPushOutcome.Delivered, null, null));
    }
}

/// <summary>
/// A transmitter with two receivers, one that may manage and one that may only read, called as a
/// receiver calls it: over HTTP, without a socket.
/// </summary>
public sealed class TransmitterFixture : IAsyncDisposable
{
    public const string Issuer = "https://tx.example/tenants/acme";

    public const string ManageToken = "manage-token";

    public const string ReadToken = "read-token";

    public const string OtherToken = "other-token";

    public TransmitterFixture(Func<SsfTransmitterSettings, SsfTransmitterSettings>? configure = null, string issuer = Issuer,
            ISsfSecretStore? secrets = null, ISsfStreamStore? streams = null, ISsfTransmitterMetrics? metrics = null)
    {
        Clock = new TestClock();
        SsfTransmitterSettings settings = new(issuer) { TimeProvider = Clock, EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"] };
        Settings = configure?.Invoke(settings) ?? settings;
        Signer = SsfSetSigner.Generate();
        Pusher = new RecordingPusher();
        Streams = streams ?? new InMemorySsfStreamStore();
        Transmitter = new SsfTransmitter(Settings, Signer,
            new SsfTransmitterParts { Pusher = Pusher, StreamStore = Streams, SecretStore = secrets ?? SsfSecretStores.Plain, Metrics = metrics ?? NullSsfTransmitterMetrics.Instance });
        Endpoints = new SsfTransmitterEndpoints(Transmitter, SsfReceiverAuthenticators.AnyOf(
            new FixedTokenSsfReceiverAuthenticator("receiver", ManageToken),
            new FixedTokenSsfReceiverAuthenticator("receiver", ReadToken, SsfReceiverAccess.Read),
            new FixedTokenSsfReceiverAuthenticator("other", OtherToken)));
    }

    public TestClock Clock { get; }

    public SsfTransmitterSettings Settings { get; }

    public SsfSetSigner Signer { get; }

    public RecordingPusher Pusher { get; }

    public ISsfStreamStore Streams { get; }

    public SsfTransmitter Transmitter { get; }

    public SsfTransmitterEndpoints Endpoints { get; }

    public async Task<(int Status, JsonElement? Body, IReadOnlyDictionary<string, string> Headers)> CallAsync(string method, string path, string? token,
            string? body = null)
    {
        Uri url = path.StartsWith("https://", StringComparison.Ordinal) || path.StartsWith("http://", StringComparison.Ordinal) ? new Uri(path)
            : new Uri(Settings.Issuer + path);
        SsfEndpointResponse response = await Endpoints.HandleAsync(new SsfEndpointRequest(method, url, (token is null) ? null : "Bearer " + token,
            (body is null) ? null : Encoding.UTF8.GetBytes(body)));
        return (response.Status, (response.Body is null) ? null : SsfJson.Parse(response.Body), response.Headers);
    }

    /// <summary>
    /// Creates a stream as the receiver that may manage and returns its identifier.
    /// </summary>
    public async Task<string> CreateStreamAsync(string? body = null, string token = ManageToken)
    {
        (int status, JsonElement? created, _) = await CallAsync("POST", "/streams", token, body ?? "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        Assert.Equal(201, status);
        return created!.Value.GetProperty("stream_id").GetString()!;
    }

    public Task<string> CreatePushStreamAsync(string endpoint = "https://receiver.example/ssf/push", string? authorization = "Bearer push-secret")
    {
        JsonObject delivery = new() { ["method"] = "urn:ietf:rfc:8935", ["endpoint_url"] = endpoint };
        if (authorization is not null)
        {
            delivery["authorization_header"] = authorization;
        }
        return CreateStreamAsync(new JsonObject { ["delivery"] = delivery }.ToJsonString());
    }

    /// <summary>
    /// Polls a stream and returns the jtis of the SETs it handed out.
    /// </summary>
    public async Task<(List<string> Jtis, bool MoreAvailable)> PollAsync(string streamId, string body = "{}", string token = ManageToken)
    {
        (int status, JsonElement? response, _) = await CallAsync("POST", "/poll/" + streamId, token, body);
        Assert.Equal(200, status);
        return (response!.Value.GetProperty("sets").EnumerateObject().Select(set => set.Name).ToList(),
            response.Value.GetProperty("moreAvailable").GetBoolean());
    }

    public async ValueTask DisposeAsync()
    {
        await Transmitter.DisposeAsync();
        Signer.Dispose();
    }

    public static JsonObject Claims(string set)
    {
        return (JsonObject)JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(set.Split('.')[1]))!;
    }

    public static HttpStatusCode Status(int status)
    {
        return (HttpStatusCode)status;
    }
}
