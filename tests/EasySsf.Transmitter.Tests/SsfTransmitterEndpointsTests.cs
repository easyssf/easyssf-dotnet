using System.Text.Json;

using EasySsf.Core.Metadata;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Who may call what, and what a request that cannot be read is answered with.
/// </summary>
public sealed class SsfTransmitterEndpointsTests : IAsyncLifetime
{
    private readonly TransmitterFixture _fixture = new();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        return _fixture.DisposeAsync().AsTask();
    }

    [Fact]
    public async Task CredentialsNobodyKnowsAreAnsweredWith401()
    {
        foreach (string? token in new[] { null, "wrong", "" })
        {
            (int status, _, IReadOnlyDictionary<string, string> headers) = await _fixture.CallAsync("GET", "/streams", token);
            Assert.Equal(401, status);
            Assert.StartsWith("Bearer", headers["WWW-Authenticate"]);
        }
        (int created, _, _) = await _fixture.CallAsync("POST", "/streams", null, "{}");
        Assert.Equal(401, created);
        (int polled, _, _) = await _fixture.CallAsync("POST", "/poll/any", "wrong", "{}");
        Assert.Equal(401, polled);
    }

    [Fact]
    public async Task ReceiverThatMayOnlyReadIsRefusedWhatChangesAStream()
    {
        string streamId = await _fixture.CreateStreamAsync();
        string id = "{\"stream_id\":\"" + streamId + "\"";
        foreach ((string method, string path, string body) in new[]
        {
            ("POST", "/streams", "{}"),
            ("PATCH", "/streams", id + ",\"description\":\"x\"}"),
            ("PUT", "/streams", id + "}"),
            ("DELETE", "/streams?stream_id=" + streamId, ""),
            ("POST", "/status", id + ",\"status\":\"paused\"}"),
            ("POST", "/subjects/add", id + ",\"subject\":{\"format\":\"opaque\",\"id\":\"s\"}}"),
            ("POST", "/subjects/remove", id + ",\"subject\":{\"format\":\"opaque\",\"id\":\"s\"}}"),
            ("POST", "/verify", id + "}"),
        })
        {
            (int status, _, IReadOnlyDictionary<string, string> headers) = await _fixture.CallAsync(method, path, TransmitterFixture.ReadToken, body);
            Assert.True(status == 403, method + " " + path + " was answered with " + status);
            // RFC 6750, section 3.1
            Assert.Contains("insufficient_scope", headers["WWW-Authenticate"]);
        }
        // reading and polling is what it may do (CAEP Interoperability Profile 1.0, section 2.7)
        Assert.Equal(200, (await _fixture.CallAsync("GET", "/streams", TransmitterFixture.ReadToken)).Status);
        Assert.Equal(200, (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, TransmitterFixture.ReadToken)).Status);
        Assert.Equal(200, (await _fixture.CallAsync("GET", "/status?stream_id=" + streamId, TransmitterFixture.ReadToken)).Status);
        Assert.Equal(200, (await _fixture.CallAsync("POST", "/poll/" + streamId, TransmitterFixture.ReadToken, "{}")).Status);
        // and nothing was changed
        Assert.Equal("enabled", (await _fixture.CallAsync("GET", "/status?stream_id=" + streamId, TransmitterFixture.ReadToken)).Body!.Value
            .GetProperty("status").GetString());
    }

    [Fact]
    public async Task StreamOfAnotherReceiverIsNone()
    {
        string streamId = await _fixture.CreateStreamAsync();
        string id = "{\"stream_id\":\"" + streamId + "\"";
        Assert.Equal(404, (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, TransmitterFixture.OtherToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "/status?stream_id=" + streamId, TransmitterFixture.OtherToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("PATCH", "/streams", TransmitterFixture.OtherToken, id + ",\"description\":\"x\"}")).Status);
        Assert.Equal(404, (await _fixture.CallAsync("POST", "/status", TransmitterFixture.OtherToken, id + ",\"status\":\"disabled\"}")).Status);
        Assert.Equal(404, (await _fixture.CallAsync("POST", "/verify", TransmitterFixture.OtherToken, id + "}")).Status);
        Assert.Equal(404, (await _fixture.CallAsync("POST", "/poll/" + streamId, TransmitterFixture.OtherToken, "{}")).Status);
        Assert.Equal(404, (await _fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, TransmitterFixture.OtherToken)).Status);
        Assert.Equal("[]", (await _fixture.CallAsync("GET", "/streams", TransmitterFixture.OtherToken)).Body!.Value.GetRawText());
        // it is still there for its receiver
        Assert.Equal(200, (await _fixture.CallAsync("GET", "/streams?stream_id=" + streamId, TransmitterFixture.ManageToken)).Status);
    }

    [Fact]
    public async Task RequestThatIsNoneForTheTransmitterIsNotAnswered()
    {
        Assert.Equal(404, (await _fixture.CallAsync("GET", "https://tx.example/tenants/other/streams", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "https://other.example/tenants/acme/streams", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "http://tx.example/tenants/acme/streams", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "/nothing", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(405, (await _fixture.CallAsync("DELETE", "/status", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(405, (await _fixture.CallAsync("POST", "/jwks", null, "{}")).Status);
        Assert.Equal(413, (await _fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken, new string(' ', 256 * 1024 + 1))).Status);
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken, "not json")).Status);
        Assert.Equal(400, (await _fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken)).Status);
    }

    [Fact]
    public async Task MetadataIsAtTheWellKnownLocationBeforeThePathOfTheIssuer()
    {
        // SSF 1.0, section 7.2: public, and before the path of the issuer
        (int status, JsonElement? body, _) = await _fixture.CallAsync("GET", "https://tx.example/.well-known/ssf-configuration/tenants/acme", null);
        Assert.Equal(200, status);
        SsfTransmitterMetadata metadata = SsfTransmitterMetadata.Parse(body!.Value);
        Assert.Equal(TransmitterFixture.Issuer, metadata.Issuer);
        Assert.Equal(new Uri(TransmitterFixture.Issuer + "/jwks"), metadata.JwksUri);
        Assert.Equal(new Uri(TransmitterFixture.Issuer + "/streams"), metadata.ConfigurationEndpoint);
        Assert.Equal(new Uri(TransmitterFixture.Issuer + "/status"), metadata.StatusEndpoint);
        Assert.Equal(new Uri(TransmitterFixture.Issuer + "/verify"), metadata.VerificationEndpoint);
        Assert.Equal(EasySsf.Core.SsfVersion.Ssf10, metadata.Version);
        Assert.Equal(["urn:ietf:rfc:8935", "urn:ietf:rfc:8936"], metadata.DeliveryMethodsSupported);
        Assert.Equal("ALL", metadata.DefaultSubjects);
        // not after the path, and not at the root
        Assert.Equal(404, (await _fixture.CallAsync("GET", "https://tx.example/tenants/acme/.well-known/ssf-configuration", TransmitterFixture.ManageToken)).Status);
        Assert.Equal(404, (await _fixture.CallAsync("GET", "https://tx.example/.well-known/ssf-configuration", null)).Status);

        (int jwks, JsonElement? keys, _) = await _fixture.CallAsync("GET", "/jwks", null);
        Assert.Equal(200, jwks);
        Assert.Equal("RSA", keys!.Value.GetProperty("keys")[0].GetProperty("kty").GetString());
        Assert.False(keys.Value.GetProperty("keys")[0].TryGetProperty("d", out _));
    }

    [Fact]
    public async Task MetadataOfAnIssuerWithoutAPathIsAtTheRoot()
    {
        await using TransmitterFixture root = new(issuer: "https://idp.example");
        (int status, JsonElement? body, _) = await root.CallAsync("GET", "https://idp.example/.well-known/ssf-configuration", null);
        Assert.Equal(200, status);
        Assert.Equal("https://idp.example", body!.Value.GetProperty("issuer").GetString());
        Assert.Equal("https://idp.example/streams", body.Value.GetProperty("configuration_endpoint").GetString());
        Assert.Equal(200, (await root.CallAsync("GET", "https://idp.example/streams", TransmitterFixture.ManageToken)).Status);
    }

    [Fact]
    public void IssuerThatIsNoHttpsUrlWithAHostIsRefused()
    {
        foreach (string issuer in new[] { "http://tx.example", "https:/tx.example/realm", "https://tx.example?x=1", "https://tx.example/#f", "tx.example", "/tmp/x" })
        {
            Assert.Throws<ArgumentException>(() => new SsfTransmitterSettings(issuer));
        }
        // on the machine of a developer
        Assert.Equal("http://localhost:8080", new SsfTransmitterSettings("http://localhost:8080/").Issuer);
    }
}
