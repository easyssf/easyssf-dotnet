using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Examples.Relay;

using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace EasySsf.Examples.Transmitter.Tests;

/// <summary>
/// The examples of the transmitter as their README walks through them, on ports of this machine
/// and with their files in a temporary directory.
/// </summary>
public sealed class ExampleTransmitterApplicationTests : IAsyncLifetime
{
    private const string SessionRevoked = "https://schemas.openid.net/secevent/caep/event-type/session-revoked";

    private readonly string _data = Path.Combine(Path.GetTempPath(), "easyssf-example-" + Guid.NewGuid().ToString("N"));

    private readonly List<WebApplication> _apps = [];

    private readonly HttpClient _http = new();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (WebApplication app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        _http.Dispose();
        // Windows removes no file that is open, and SQLite keeps the file of a connection open
        // for as long as the connection is in its pool: a statement that was just finishing when
        // the applications stopped puts its connection back after the pools were cleared. So
        // the pools are cleared again until the directory can go; what cannot go after that is
        // held by a connection nobody gave back, and the test says so
        for (int attempt = 1; Directory.Exists(_data); attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_data, true);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>
    /// The directory of an example, for its <c>appsettings.json</c>: both examples have one, and
    /// only one of the two can be next to the tests.
    /// </summary>
    private static string[] ContentRoot(string project)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EasySsf.slnx")))
        {
            directory = directory.Parent;
        }
        Assert.NotNull(directory);
        return ["--contentRoot", Path.Combine(directory.FullName, "examples-transmitter", project)];
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<(WebApplication App, string Issuer)> StartTransmitterAsync(int? port = null)
    {
        string issuer = "http://127.0.0.1:" + (port ?? FreePort());
        WebApplication app = await TransmitterApplication.BuildAsync(ContentRoot("EasySsf.Examples.Transmitter"), builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Urls"] = issuer,
            ["Example:DataDirectory"] = _data,
            ["EasySsf:Transmitter:Issuer"] = issuer,
            ["EasySsf:Transmitter:Outbox:Interval"] = "00:00:00.200",
            ["Logging:LogLevel:Default"] = "Warning",
        }));
        _apps.Add(app);
        await app.StartAsync();
        return (app, issuer);
    }

    private async Task<string> StartRelayAsync(string transmitterIssuer)
    {
        string issuer = "http://127.0.0.1:" + FreePort();
        WebApplication app = RelayApplication.Build(ContentRoot("EasySsf.Examples.Relay"), builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Urls"] = issuer,
            ["EasySsf:Receiver:TransmitterIssuer"] = transmitterIssuer,
            ["EasySsf:Receiver:Poll:Interval"] = "00:00:00.200",
            ["EasySsf:Receiver:Poll:InitialDelay"] = "00:00:00.100",
            ["EasySsf:Transmitter:Issuer"] = issuer,
            ["EasySsf:Transmitter:Outbox:Interval"] = "00:00:00.200",
            ["Logging:LogLevel:Default"] = "Warning",
        }));
        _apps.Add(app);
        await app.StartAsync();
        return issuer;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> CallAsync(HttpMethod method, string url, string? token = null, string? body = null)
    {
        using HttpRequestMessage request = new(method, url);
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
        return (response.StatusCode, (text.Length > 0) ? JsonNode.Parse(text) : null);
    }

    private static JsonObject Claims(string set)
    {
        return (JsonObject)JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(set.Split('.')[1]))!;
    }

    [Fact]
    public async Task ReceiverWithoutItsTokenIsRefused()
    {
        (_, string issuer) = await StartTransmitterAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, issuer + "/streams")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, issuer + "/streams", "service-token")).Status);
    }

    [Fact]
    public async Task TransmitterTellsItsReceiverAndKeepsItsStreamAndItsKeyOverARestart()
    {
        (WebApplication app, string issuer) = await StartTransmitterAsync();
        JsonNode metadata = (await CallAsync(HttpMethod.Get, issuer + "/.well-known/ssf-configuration")).Body!;
        Assert.Equal(issuer, metadata["issuer"]!.GetValue<string>());
        string keys = (await CallAsync(HttpMethod.Get, metadata["jwks_uri"]!.GetValue<string>())).Body!.ToJsonString();

        (HttpStatusCode status, JsonNode? stream) = await CallAsync(HttpMethod.Post, metadata["configuration_endpoint"]!.GetValue<string>(), "demo-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"" + SessionRevoked + "\"]}");
        Assert.Equal(HttpStatusCode.Created, status);
        string poll = stream!["delivery"]!["endpoint_url"]!.GetValue<string>();

        using (HttpResponseMessage health = await _http.GetAsync(issuer + "/health"))
        {
            Assert.Equal("Healthy", await health.Content.ReadAsStringAsync());
        }
        (status, JsonNode? published) = await CallAsync(HttpMethod.Post, issuer + "/users/alice/revoke-sessions");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, published!["streams"]!.GetValue<int>());
        // the stream did not ask for it
        Assert.Equal(0, (await CallAsync(HttpMethod.Post, issuer + "/users/alice/change-password")).Body!["streams"]!.GetValue<int>());

        // another process with the same files
        _apps.Remove(app);
        await app.StopAsync();
        await app.DisposeAsync();
        (_, string again) = await StartTransmitterAsync(new Uri(issuer).Port);
        Assert.Equal(issuer, again);
        Assert.Equal(keys, (await CallAsync(HttpMethod.Get, metadata["jwks_uri"]!.GetValue<string>())).Body!.ToJsonString());
        Assert.Equal(stream["stream_id"]!.GetValue<string>(),
            (await CallAsync(HttpMethod.Get, issuer + "/streams", "demo-token")).Body![0]!["stream_id"]!.GetValue<string>());

        JsonObject sets = (JsonObject)(await CallAsync(HttpMethod.Post, poll, "demo-token", "{}")).Body!["sets"]!;
        (string jti, JsonNode? set) = Assert.Single(sets);
        JsonObject claims = Claims(set!.GetValue<string>());
        Assert.Equal(issuer, claims["iss"]!.GetValue<string>());
        Assert.Equal("alice", claims["sub_id"]!["sub"]!.GetValue<string>());
        Assert.NotNull(claims["events"]![SessionRevoked]);
        // acknowledged, and not handed out again
        Assert.Empty((JsonObject)(await CallAsync(HttpMethod.Post, poll, "demo-token", "{\"ack\":[\"" + jti + "\"]}")).Body!["sets"]!);
    }

    [Fact]
    public async Task HeaderOfAPushIsNotReadableInTheDatabase()
    {
        (_, string issuer) = await StartTransmitterAsync();
        (HttpStatusCode status, JsonNode? stream) = await CallAsync(HttpMethod.Post, issuer + "/streams", "demo-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://127.0.0.1:9/push\",\"authorization_header\":\"Bearer push-secret\"}}");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.DoesNotContain("authorization_header", stream!.ToJsonString());

        await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_data, "transmitter.db") }.ToString());
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT REQUEST FROM EASYSSF_STREAM";
        string request = (string)(await command.ExecuteScalarAsync())!;
        Assert.Contains("authorization_header", request);
        Assert.DoesNotContain("push-secret", request);
        // the key ring is kept, or the header would be lost with the next start
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_data, "keys")));
    }

    [Fact]
    public async Task RelayPassesOnWhatItHearsAsASetOfItsOwn()
    {
        (_, string transmitter) = await StartTransmitterAsync();
        string relay = await StartRelayAsync(transmitter);
        // the relay created its stream at the transmitter
        await Eventually.UntilAssertedAsync(async () =>
            Assert.Single((JsonArray)(await CallAsync(HttpMethod.Get, transmitter + "/streams", "relay-token")).Body!), TimeSpan.FromSeconds(10));

        // a service behind the relay knows the relay only
        (HttpStatusCode status, JsonNode? stream) = await CallAsync(HttpMethod.Post, relay + "/streams", "service-token",
            "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(relay, stream!["iss"]!.GetValue<string>());
        string poll = stream["delivery"]!["endpoint_url"]!.GetValue<string>();

        Assert.Equal(1, (await CallAsync(HttpMethod.Post, transmitter + "/users/alice/change-password")).Body!["streams"]!.GetValue<int>());
        JsonObject sets = [];
        await Eventually.UntilAssertedAsync(async () =>
        {
            sets = (JsonObject)(await CallAsync(HttpMethod.Post, poll, "service-token", "{}")).Body!["sets"]!;
            Assert.Single(sets);
        }, TimeSpan.FromSeconds(10));
        JsonObject claims = Claims(sets.Single().Value!.GetValue<string>());
        Assert.Equal(relay, claims["iss"]!.GetValue<string>());
        Assert.Equal(["service"], claims["aud"]!.AsArray().Select(aud => aud!.GetValue<string>()));
        Assert.Equal("alice", claims["sub_id"]!["sub"]!.GetValue<string>());
        JsonNode credentialChange = claims["events"]!["https://schemas.openid.net/secevent/caep/event-type/credential-change"]!;
        Assert.Equal("password", credentialChange["credential_type"]!.GetValue<string>());
    }
}
