using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Examples.WiseTransmitter;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace EasySsf.Examples.Transmitter.Tests;

/// <summary>
/// The transmitter for the events of the OpenID WISE profile as its README walks through it, on a
/// port of this machine.
/// </summary>
public sealed class ExampleWiseTransmitterApplicationTests : IAsyncLifetime
{
    private const string Wise = "https://schemas.openid.net/secevent/wise/event-type/";

    private const string Token = "demo-token";

    private readonly HttpClient _http = new();

    private WebApplication _app = null!;

    private string _base = null!;

    public async Task InitializeAsync()
    {
        using (TcpListener listener = new(IPAddress.Loopback, 0))
        {
            listener.Start();
            _base = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EasySsf.slnx")))
        {
            directory = directory.Parent;
        }
        Assert.NotNull(directory);
        // the appsettings.json of this example, which is not the one next to the tests
        _app = WiseTransmitterApplication.Build(["--contentRoot", Path.Combine(directory.FullName, "examples-transmitter", "EasySsf.Examples.WiseTransmitter")],
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = _base,
                ["EasySsf:Transmitter:Issuer"] = _base,
                ["Logging:LogLevel:Default"] = "Warning",
                ["Logging:LogLevel:EasySsf"] = "Warning",
            }));
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, string? token, string? body)
    {
        using HttpRequestMessage request = new(method, path.StartsWith("http", StringComparison.Ordinal) ? path : _base + path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        using HttpResponseMessage response = await _http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, (text.Length > 0 && text[0] is '{' or '[') ? JsonNode.Parse(text) : null);
    }

    /// <summary>
    /// The claims of the SETs of a poll response.
    /// </summary>
    private async Task<List<JsonObject>> PollAsync(string endpoint)
    {
        (HttpStatusCode status, JsonNode? polled) = await SendAsync(HttpMethod.Post, endpoint, Token, "{}");
        Assert.Equal(HttpStatusCode.OK, status);
        return [.. polled!["sets"]!.AsObject().Select(set => JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(set.Value!.GetValue<string>().Split('.')[1]))!.AsObject())];
    }

    private async Task<JsonNode> NewStreamAsync(string request)
    {
        (HttpStatusCode status, JsonNode? created) = await SendAsync(HttpMethod.Post, "/streams", Token, request);
        Assert.Equal(HttpStatusCode.Created, status);
        return created!;
    }

    private async Task FollowAsync(string streamId, string uri)
    {
        (HttpStatusCode status, _) = await SendAsync(HttpMethod.Post, "/subjects/add", Token,
            new JsonObject { ["stream_id"] = streamId, ["subject"] = new JsonObject { ["format"] = "uri", ["uri"] = uri } }.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
    }

    private static string Event(JsonObject claims)
    {
        return claims["events"]!.AsObject().Single().Key;
    }

    // ---- what is refused

    [Fact]
    public async Task EventThatTheProfileDoesNotHaveOrThatLacksWhatItNeedsIsRefused()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/events/workload-teleported?workload=ledger", null, "{}")).Status);
        // an event about a workload names the workload
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/events/workload-enabled", null, "{}")).Status);
        // and has the members the profile requires
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/events/credential-issued?workload=ledger", null, "{}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/events/trust-anchor-added", null, "{\"anchor_type\":\"jwks\"}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/events/credential-issued?workload=ledger", null, "{not json")).Status);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Post, "/events/credential-issued?workload=ledger", null, "{\"credential_type\":\"wit\"}")).Status);
    }

    [Fact]
    public async Task PublicationAlwaysAddsANumericEventTimestamp()
    {
        JsonNode created = await NewStreamAsync("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        await FollowAsync(created["stream_id"]!.GetValue<string>(), "wimse://trust.example.com");
        foreach (string value in new[] { "null", "\"yesterday\"" })
        {
            Assert.Equal(HttpStatusCode.OK,
                (await SendAsync(HttpMethod.Post, "/events/workload-enabled?workload=ledger", null, "{\"event_timestamp\":" + value + "}")).Status);
        }
        List<JsonObject> sets = await PollAsync(created["delivery"]!["endpoint_url"]!.GetValue<string>());
        Assert.Equal(2, sets.Count);
        Assert.All(sets, claims => Assert.InRange(claims["events"]!.AsObject().Single().Value!["event_timestamp"]!.GetValue<long>(),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1));
    }

    // ---- what the README walks through

    [Fact]
    public async Task RelyingPartyFollowsATrustDomainAndLearnsWhatHappensToItsWorkloads()
    {
        (HttpStatusCode status, JsonNode? metadata) = await SendAsync(HttpMethod.Get, "/.well-known/ssf-configuration", null, null);
        Assert.Equal(HttpStatusCode.OK, status);
        // a stream gets the events of the subjects its receiver adds, and of no others
        Assert.Equal("NONE", metadata!["default_subjects"]!.GetValue<string>());
        Assert.Equal("/subjects/add", new Uri(metadata["add_subject_endpoint"]!.GetValue<string>()).AbsolutePath);

        JsonNode created = await NewStreamAsync("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"" + Wise + "workload-disabled\",\""
            + Wise + "credential-revoked\",\"" + Wise + "trust-anchor-rotated\"]}");
        string streamId = created["stream_id"]!.GetValue<string>();
        string poll = created["delivery"]!["endpoint_url"]!.GetValue<string>();

        // nothing about a workload the relying party does not follow
        Assert.Equal(0, (await SendAsync(HttpMethod.Post, "/workloads/payment-service/disable", null, null)).Body!["sets"]!.GetValue<int>());

        // it follows the trust domain, by its Workload Identifier Origin, and with it every
        // workload of the trust domain
        await FollowAsync(streamId, "wimse://trust.example.com");
        (status, JsonNode? disabled) = await SendAsync(HttpMethod.Post, "/workloads/payment-service/disable?reason=compromise", null, null);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, disabled!["sets"]!.GetValue<int>());
        string txn = disabled["txn"]!.GetValue<string>();

        // the workload that was disabled and its credential that was revoked with it
        List<JsonObject> sets = await PollAsync(poll);
        Assert.Equal([Wise + "credential-revoked", Wise + "workload-disabled"], sets.Select(Event).Order());
        Assert.All(sets, claims =>
        {
            // one cause: the same txn (WISE, "Correlating Related Events")
            Assert.Equal(txn, claims["txn"]!.GetValue<string>());
            // the subject is the workload, a top-level sub_id in the uri format
            Assert.Equal("""{"format":"uri","uri":"wimse://trust.example.com/workload/payment-service"}""", claims["sub_id"]!.ToJsonString());
            // every WISE event says when it happened, as a number of seconds
            long timestamp = claims["events"]!.AsObject().Single().Value!["event_timestamp"]!.GetValue<long>();
            Assert.InRange(timestamp, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        });
        JsonNode revoked = sets.Single(claims => Event(claims) == Wise + "credential-revoked")["events"]![Wise + "credential-revoked"]!;
        Assert.Equal(("wit", "compromise"), (revoked["credential_type"]!.GetValue<string>(), revoked["reason"]!.GetValue<string>()));
        JsonNode workloadDisabled = sets.Single(claims => Event(claims) == Wise + "workload-disabled")["events"]![Wise + "workload-disabled"]!;
        Assert.Equal("admin", workloadDisabled["initiating_entity"]!.GetValue<string>());

        // an event the stream did not ask for is not delivered
        Assert.Equal(0, (await SendAsync(HttpMethod.Post, "/events/credential-compromised?workload=payment-service", null, "{\"credential_type\":\"wit\"}"))
            .Body!["sets"]!.GetValue<int>());

        // an event about the trust domain itself has the trust domain as its subject
        (_, JsonNode? rotated) = await SendAsync(HttpMethod.Post, "/events/trust-anchor-rotated", null,
            "{\"anchor_type\":\"jwks\",\"trust_domain\":\"trust.example.com\"}");
        Assert.Equal(("WiseTrustAnchorRotated", 1), (rotated!["event"]!.GetValue<string>(), rotated["sets"]!.GetValue<int>()));
        List<JsonObject> all = await PollAsync(poll);
        Assert.Equal(3, all.Count);
        JsonObject anchor = all.Single(claims => Event(claims) == Wise + "trust-anchor-rotated");
        Assert.Equal("wimse://trust.example.com", anchor["sub_id"]!["uri"]!.GetValue<string>());
        Assert.Equal("trust.example.com", anchor["events"]![Wise + "trust-anchor-rotated"]!["trust_domain"]!.GetValue<string>());
    }

    /// <summary>
    /// Every event type of the profile is one the transmitter supports, by the alias the
    /// configuration registers for it, and one the application publishes.
    /// </summary>
    [Fact]
    public async Task EveryEventTypeOfTheProfileIsDeliveredToAStreamThatFollowsItsSubject()
    {
        // without events_requested a stream asks for every event type
        JsonNode created = await NewStreamAsync("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        string streamId = created["stream_id"]!.GetValue<string>();
        string poll = created["delivery"]!["endpoint_url"]!.GetValue<string>();
        await FollowAsync(streamId, "wimse://trust.example.com");
        // the partner of a federation is another trust domain
        await FollowAsync(streamId, "wimse://partner.example.org");
        Assert.Equal(26, WiseEventType.Values.Count);
        string[] delivered = [.. created["events_delivered"]!.AsArray().Select(eventType => eventType!.GetValue<string>())];
        Assert.Equal(WiseEventType.Values.Select(type => Wise + type.EventName).Order(), delivered.Order());
        foreach (WiseEventType type in WiseEventType.Values)
        {
            bool federation = type.EventName.StartsWith("trust-domain-federation", StringComparison.Ordinal);
            JsonObject payload = [];
            foreach (string member in type.Required)
            {
                payload[member] = (member != "trust_domain") ? "x" : federation ? "partner.example.org" : "trust.example.com";
            }
            (HttpStatusCode status, JsonNode? published) = await SendAsync(HttpMethod.Post,
                "/events/" + type.EventName + ((type.Scope == WiseScope.Workload) ? "?workload=ledger" : ""), null, payload.ToJsonString());
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal((type.Alias, 1), (published!["event"]!.GetValue<string>(), published["sets"]!.GetValue<int>()));
        }
        List<JsonObject> sets = await PollAsync(poll);
        Assert.Equal(26, sets.Count);
        foreach (WiseEventType type in WiseEventType.Values)
        {
            string subject = (type.Scope == WiseScope.Workload) ? "wimse://trust.example.com/workload/ledger"
                : type.EventName.StartsWith("trust-domain-federation", StringComparison.Ordinal) ? "wimse://partner.example.org" : "wimse://trust.example.com";
            Assert.Equal(subject, sets.Single(claims => Event(claims) == Wise + type.EventName)["sub_id"]!["uri"]!.GetValue<string>());
        }
    }
}
