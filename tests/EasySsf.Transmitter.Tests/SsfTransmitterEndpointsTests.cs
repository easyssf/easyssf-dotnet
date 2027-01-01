using System.Text.Json;

using EasySsf.Core.Metadata;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Set;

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

    private const string Metadata = "https://tx.example/.well-known/ssf-configuration/tenants/acme";

    private Task<SsfEndpointResponse> PreflightAsync(string url)
    {
        return _fixture.Endpoints.HandleAsync(new SsfEndpointRequest("OPTIONS", new Uri(url), null, null, Headers: new Dictionary<string, string>
        {
            ["Origin"] = "https://console.example",
            ["Access-Control-Request-Method"] = "GET",
            ["Access-Control-Request-Headers"] = "x-requested-with",
        }));
    }

    /// <summary>
    /// A published key is for verifying and says nothing that keeps a verifier from taking it: a
    /// JWK that names the operations of the private key, <c>"key_ops":["sign"]</c>, is refused by
    /// Web Crypto when it is imported to verify with (RFC 7517, section 4.3).
    /// </summary>
    [Fact]
    public void PublishedKeysAreForVerifyingAlsoTheOneOfASignerThatWasReplaced()
    {
        using SsfSetSigner former = new(System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384), "ec-1");
        using SsfSetSigner current = SsfSetSigner.Generate("rsa-2").Retiring(former);
        System.Text.Json.Nodes.JsonArray keys = current.JwkSet()["keys"]!.AsArray();
        Assert.Equal(["alg", "e", "kid", "kty", "n", "use"], keys[0]!.AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["alg", "crv", "kid", "kty", "use", "x", "y"], keys[1]!.AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));
        Assert.All(keys, key =>
        {
            // for signatures, which a verifier reads as "verify with it"; no operations, and nothing private
            Assert.Equal("sig", key!["use"]!.GetValue<string>());
            Assert.Null(key["key_ops"]);
            Assert.Null(key["d"]);
        });
        Assert.Equal(("rsa-2", "RS256", "ec-1", "ES384"), (keys[0]!["kid"]!.GetValue<string>(), keys[0]!["alg"]!.GetValue<string>(),
            keys[1]!["kid"]!.GetValue<string>(), keys[1]!["alg"]!.GetValue<string>()));
    }

    // ---- a page of another origin (CORS)

    [Fact]
    public async Task EndpointsThatNeedCredentialsPermitNoOtherOrigin()
    {
        string streamId = await _fixture.CreateStreamAsync();
        foreach (string path in new[] { "/streams", "/status", "/verify", "/subjects/add", "/subjects/remove", "/poll/" + streamId })
        {
            SsfEndpointResponse preflight = await PreflightAsync(TransmitterFixture.Issuer + path);
            Assert.Contains(preflight.Status, new[] { 401, 405 });
            Assert.DoesNotContain(preflight.Headers.Keys, name => name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
            Assert.False(await _fixture.Endpoints.PermitsCrossOriginAsync(new Uri(TransmitterFixture.Issuer + path)));
        }
        SsfEndpointResponse read = await _fixture.Endpoints.HandleAsync(new SsfEndpointRequest("GET", new Uri(TransmitterFixture.Issuer + "/streams"),
            "Bearer " + TransmitterFixture.ManageToken, null, Headers: new Dictionary<string, string> { ["Origin"] = "https://console.example" }));
        Assert.Equal(200, read.Status);
        Assert.DoesNotContain("Access-Control-Allow-Origin", read.Headers.Keys);
        // and not the documents of another place
        Assert.False(await _fixture.Endpoints.PermitsCrossOriginAsync(new Uri("https://other.example/jwks")));
        Assert.False(await _fixture.Endpoints.PermitsCrossOriginAsync(new Uri("https://tx.example/tenants/other/jwks")));
    }

    [Fact]
    public async Task MetadataAndKeysAreNotReadFromAnotherOriginWhenThatIsTurnedOff()
    {
        SsfTransmitterEndpoints endpoints = new(_fixture.Transmitter, SsfReceiverAuthenticators.AnyOf()) { CorsEnabled = false };
        foreach (string url in new[] { Metadata, TransmitterFixture.Issuer + "/jwks" })
        {
            Assert.False(await endpoints.PermitsCrossOriginAsync(new Uri(url)));
            SsfEndpointResponse preflight = await endpoints.HandleAsync(new SsfEndpointRequest("OPTIONS", new Uri(url), null, null,
                Headers: new Dictionary<string, string> { ["Origin"] = "https://console.example", ["Access-Control-Request-Method"] = "GET" }));
            Assert.Equal(405, preflight.Status);
            Assert.DoesNotContain("Access-Control-Allow-Origin", preflight.Headers.Keys);
            SsfEndpointResponse read = await endpoints.HandleAsync(new SsfEndpointRequest("GET", new Uri(url), null, null));
            Assert.Equal(200, read.Status);
            Assert.DoesNotContain("Access-Control-Allow-Origin", read.Headers.Keys);
        }
    }

    [Fact]
    public async Task MetadataAndKeysAreReadFromAnyOrigin()
    {
        foreach (string url in new[] { Metadata, TransmitterFixture.Issuer + "/jwks" })
        {
            Assert.True(await _fixture.Endpoints.PermitsCrossOriginAsync(new Uri(url)));
            SsfEndpointResponse read = await _fixture.Endpoints.HandleAsync(new SsfEndpointRequest("GET", new Uri(url), null, null));
            Assert.Equal(200, read.Status);
            Assert.Equal("*", read.Headers["Access-Control-Allow-Origin"]);
            Assert.DoesNotContain("Access-Control-Allow-Credentials", read.Headers.Keys);
            SsfEndpointResponse preflight = await PreflightAsync(url);
            Assert.Equal(204, preflight.Status);
            Assert.Null(preflight.Body);
            Assert.Equal(("*", "GET", "x-requested-with"), (preflight.Headers["Access-Control-Allow-Origin"], preflight.Headers["Access-Control-Allow-Methods"],
                preflight.Headers["Access-Control-Allow-Headers"]));
            Assert.DoesNotContain("Access-Control-Allow-Credentials", preflight.Headers.Keys);
            // OPTIONS that is no preflight request is a method the document does not have
            Assert.Equal(405, (await _fixture.Endpoints.HandleAsync(new SsfEndpointRequest("OPTIONS", new Uri(url), null, null))).Status);
            Assert.Equal(405, (await _fixture.Endpoints.HandleAsync(new SsfEndpointRequest("OPTIONS", new Uri(url), null, null,
                Headers: new Dictionary<string, string> { ["Origin"] = "https://console.example" }))).Status);
        }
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
