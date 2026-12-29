using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Set;
using EasySsf.Testing;

namespace EasySsf.Receiver.Tests.Set;

/// <summary>
/// JSON text that is not valid Unicode, an escaped surrogate without its pair for instance
/// (RFC 8259, section 8.2), parses as JSON and only fails when the string is read. Such a SET is
/// rejected as <c>invalid_request</c> like any other that is malformed; it must not surface as an
/// exception nobody expects.
/// </summary>
public sealed class MalformedTextTests : IDisposable
{
    private const string LoneSurrogate = "\\uD800";

    private readonly TestTransmitter _transmitter = new();

    private readonly HttpClient _http;

    private readonly JwtSsfSetVerifier _verifier;

    public MalformedTextTests()
    {
        _http = _transmitter.CreateHttpClient();
        _verifier = new JwtSsfSetVerifier(_transmitter.Issuer, new Uri(_transmitter.JwksUri), _http);
    }

    public void Dispose()
    {
        _verifier.Dispose();
        _http.Dispose();
        _transmitter.Dispose();
    }

    [Fact]
    public void JsonWithTextThatIsNotUnicodeIsNotParsed()
    {
        foreach (string json in new[]
        {
            "{\"iss\":\"" + LoneSurrogate + "\"}",
            "{\"a\":{\"b\":[1,\"x" + LoneSurrogate + "y\"]}}",
            "{\"" + LoneSurrogate + "\":1}",
            "\"\\uDC00\\uD800\"",
        })
        {
            Assert.Throws<JsonException>(() => SsfJson.Parse(json));
            Assert.Throws<JsonException>(() => SsfJson.Parse(Encoding.UTF8.GetBytes(json)));
        }
        // bytes that are not UTF-8
        Assert.Throws<JsonException>(() => SsfJson.Parse(new byte[] { (byte)'"', 0xC3, 0x28, (byte)'"' }));
        Assert.Throws<JsonException>(() => SsfJson.Parse(new byte[] { (byte)'{', (byte)'"', 0xFF, (byte)'"', (byte)':', (byte)'1', (byte)'}' }));
        // a pair is text
        Assert.Equal("\U0001F600", SsfJson.Parse("{\"smile\":\"\\uD83D\\uDE00\"}").GetProperty("smile").GetString());
        Assert.Equal("\U0001F600", SsfJson.Parse(Encoding.UTF8.GetBytes("{\"smile\":\"\U0001F600\"}")).GetProperty("smile").GetString());
    }

    [Fact]
    public void UnverifiedClaimsOfSuchASetAreNotRead()
    {
        string set = Jws("{\"alg\":\"RS256\"}", "{\"iss\":\"" + LoneSurrogate + "\",\"jti\":\"" + LoneSurrogate + "\"}");
        Assert.Null(SsfSetClaims.UnverifiedIssuer(set));
        Assert.Null(SsfSetClaims.UnverifiedJti(set));
        Assert.Null(SsfSetClaims.UnverifiedPayload(set));
    }

    [Fact]
    public async Task VerifierRejectsASetWithSuchTextWhereverItIs()
    {
        string validClaims = "\"iss\":\"" + _transmitter.Issuer + "\",\"jti\":\"jti-1\",\"iat\":" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            + ",\"events\":{\"https://schemas.openid.net/secevent/caep/event-type/session-revoked\":{}},\"sub_id\":{\"format\":\"opaque\",\"id\":\"s\"}";
        string header = "{\"alg\":\"RS256\",\"typ\":\"secevent+jwt\",\"kid\":\"" + _transmitter.Key.KeyId + "\"}";
        string[] sets =
        [
            // a claim, a header, a name, a value deep inside: all signed by the transmitter
            Jws(header, "{" + validClaims.Replace("jti-1", LoneSurrogate, StringComparison.Ordinal) + "}"),
            Jws(header, "{" + validClaims + ",\"txn\":\"" + LoneSurrogate + "\"}"),
            Jws(header, "{" + validClaims + ",\"" + LoneSurrogate + "\":true}"),
            Jws(header, "{" + validClaims.Replace("\"id\":\"s\"", "\"id\":\"" + LoneSurrogate + "\"", StringComparison.Ordinal) + "}"),
            Jws("{\"alg\":\"RS256\",\"typ\":\"" + LoneSurrogate + "\",\"kid\":\"" + _transmitter.Key.KeyId + "\"}", "{" + validClaims + "}"),
            Jws("{\"alg\":\"RS256\",\"kid\":\"" + LoneSurrogate + "\"}", "{" + validClaims + "}"),
        ];
        foreach (string set in sets)
        {
            SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => _verifier.VerifyAsync(set));
            Assert.Equal(SsfSetVerificationException.InvalidRequest, ex.ErrorCode);
        }
        // the same SET with text that is Unicode verifies
        Assert.Equal("jti-1", (await _verifier.VerifyAsync(Jws(header, "{" + validClaims + "}"))).Jti);
    }

    [Fact]
    public async Task PushOfSuchASetIsAnsweredWithAnErrorDocument()
    {
        List<string> handled = [];
        SsfSetProcessor processor = new(_verifier, new InMemorySsfJtiDedupStore(10), [SsfEventHandler.Of((context, _) =>
        {
            handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        })]);
        string header = "{\"alg\":\"RS256\",\"typ\":\"secevent+jwt\",\"kid\":\"" + _transmitter.Key.KeyId + "\"}";
        byte[] set = Encoding.UTF8.GetBytes(Jws(header, "{\"iss\":\"" + LoneSurrogate + "\",\"jti\":\"jti-1\"}"));
        // with one header for all transmitters, with a header per issuer, and at the endpoint of a transmitter
        foreach (SsfPushHandler pushHandler in new[] { new SsfPushHandler(processor, "Bearer secret"), new SsfPushHandler(processor, _ => "Bearer secret") })
        {
            SsfPushResponse response = await pushHandler.HandleAsync("Bearer secret", set);
            Assert.Equal(400, response.Status);
            Assert.Contains("invalid_request", response.Body);
            response = await pushHandler.HandleAsync(_transmitter.Issuer, "Bearer secret", set);
            Assert.Equal(400, response.Status);
            Assert.Contains("invalid_request", response.Body);
        }
        Assert.Empty(handled);
    }

    /// <summary>
    /// A poll response with such text is read all the same: the SET it is in is reported, under the
    /// jti it is listed under, and the SETs that came with it are not held up by it. A document with
    /// such text that is not read at all would come again with every poll.
    /// </summary>
    [Fact]
    public async Task PollResponseWithSuchTextReportsTheSetItIsIn()
    {
        (string Body, string Reported)[] responses =
        [
            ("{\"sets\":{\"" + LoneSurrogate + "\":\"x.y.z\"}}", "\"setErrs\":{\"\\uD800\":{\"err\":\"invalid_request\""),
            ("{\"sets\":{\"jti-1\":\"" + LoneSurrogate + "\"}}", "\"setErrs\":{\"jti-1\":{\"err\":\"invalid_request\""),
        ];
        foreach ((string body, string reported) in responses)
        {
            ScriptedHttpMessageHandler handler = new ScriptedHttpMessageHandler().Respond(System.Net.HttpStatusCode.OK, body)
                .Respond(System.Net.HttpStatusCode.OK, "{\"sets\":{}}");
            using HttpClient scripted = new(handler);
            using EasySsf.Receiver.Poll.SsfPoller poller = new(scripted, EasySsf.Receiver.Transmitter.SsfTransmitterTokenProviders.Fixed("token"),
                () => new Uri(_transmitter.PollUri), new SsfSetProcessor(_verifier, null, []));
            Assert.Equal(1, await poller.PollNowAsync());
            Assert.Contains(reported, handler.Requests[1].Body!);
            Assert.Null(poller.LastPollError);
        }
        // what is no JSON still fails the poll
        using HttpClient garbage = new(new ScriptedHttpMessageHandler().Respond(System.Net.HttpStatusCode.OK, "{\"sets\":{\"jti\":\"\\uD8\"}}"));
        using EasySsf.Receiver.Poll.SsfPoller failing = new(garbage, EasySsf.Receiver.Transmitter.SsfTransmitterTokenProviders.Fixed("token"),
            () => new Uri(_transmitter.PollUri), new SsfSetProcessor(_verifier, null, []));
        EasySsf.Receiver.Poll.SsfPollException ex = await Assert.ThrowsAsync<EasySsf.Receiver.Poll.SsfPollException>(() => failing.PollNowAsync());
        Assert.Contains("RFC 8936", ex.Message);
    }

    /// <summary>
    /// A JWS of the transmitter over the header and claims as they are written, which a JSON writer
    /// would not produce.
    /// </summary>
    private string Jws(string header, string claims)
    {
        string signingInput = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header)) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims));
        byte[] signature = _transmitter.Key.Rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }
}
