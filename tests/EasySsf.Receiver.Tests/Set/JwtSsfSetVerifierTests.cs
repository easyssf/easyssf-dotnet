using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Set;

public sealed class JwtSsfSetVerifierTests : IClassFixture<TestTransmitter>, IDisposable
{
    private readonly TestTransmitter _transmitter;

    private readonly HttpClient _http;

    private JwtSsfSetVerifier _verifier;

    public JwtSsfSetVerifierTests(TestTransmitter transmitter)
    {
        _transmitter = transmitter;
        _transmitter.PublishJwks(_transmitter.Key);
        _http = _transmitter.CreateHttpClient();
        _verifier = Verifier(_transmitter.JwksUri);
    }

    public void Dispose()
    {
        _verifier.Dispose();
        _http.Dispose();
    }

    private JwtSsfSetVerifier Verifier(string jwksUri, Action<SsfSetVerifierOptions>? configure = null)
    {
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add(TestTransmitter.Audience);
        configure?.Invoke(options);
        return new JwtSsfSetVerifier(_transmitter.Issuer, new Uri(jwksUri), _http, options);
    }

    [Fact]
    public async Task RejectsMalformedSet()
    {
        await AssertRejectedAsync("not-a-jwt", SsfSetVerificationException.InvalidRequest);
        await AssertRejectedAsync("", SsfSetVerificationException.InvalidRequest);
        await AssertRejectedAsync("a.b.c", SsfSetVerificationException.InvalidRequest);
        await AssertRejectedAsync("e30.e30.e30", SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task RejectsSetSignedWithUnknownKey()
    {
        using TestSigningKey otherKey = TestSigningKey.Generate(2048, _transmitter.Key.KeyId);
        await AssertRejectedAsync(TestTransmitter.Sign(otherKey, TestTransmitter.SecEventJwtType, SessionRevoked()),
            SsfSetVerificationException.InvalidKey);
    }

    [Fact]
    public async Task RejectsUnsignedSet()
    {
        await AssertRejectedAsync(TestTransmitter.Unsigned(SessionRevoked()), SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task RejectsAlgorithmThatIsNotAccepted()
    {
        string set = TestTransmitter.Sign(_transmitter.Key, "RS512", TestTransmitter.SecEventJwtType, SessionRevoked());
        _verifier = Verifier(_transmitter.JwksUri, options =>
        {
            options.AcceptedAlgorithms.Clear();
            options.AcceptedAlgorithms.Add("RS256");
        });
        await AssertRejectedAsync(set, SsfSetVerificationException.InvalidKey);
        _verifier = Verifier(_transmitter.JwksUri, options => options.AcceptedAlgorithms.Add("RS512"));
        Assert.NotNull(await _verifier.VerifyAsync(set));
    }

    [Fact]
    public async Task RejectsAlgorithmOn256BitCurveUnlessItIsAskedFor()
    {
        // draft-jones-jose-update-alg-recommendations-00, section 3.1: ES256 is deprecated
        using TestSigningKey key = TestSigningKey.GenerateEc("P-256", "p-256");
        _transmitter.PublishJwks(key);
        string set = TestTransmitter.Sign(key, "ES256", TestTransmitter.SecEventJwtType, SessionRevoked());
        await AssertRejectedAsync(set, SsfSetVerificationException.InvalidKey);
        RecordingLogger<JwtSsfSetVerifier> log = new();
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add(TestTransmitter.Audience);
        options.AcceptedAlgorithms.Add("ES256");
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), _http, options, log);
        Assert.NotNull(await verifier.VerifyAsync(set));
        // and is warned about
        string warning = Assert.Single(log.Warnings);
        Assert.Contains("ES256", warning);
        Assert.Contains("256-bit elliptic curves", warning);
    }

    [Fact]
    public void DoesNotWarnAboutTheDefaultAlgorithms()
    {
        RecordingLogger<JwtSsfSetVerifier> log = new();
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), _http, null, log);
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task AcceptsRsaAndTheLargerCurvesByDefault()
    {
        Assert.Equal(["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES384", "ES512"], SsfSetVerifierOptions.DefaultAcceptedAlgorithms);
        foreach (string algorithm in new[] { "RS256", "RS384", "RS512", "PS256", "PS384", "PS512" })
        {
            string set = TestTransmitter.Sign(_transmitter.Key, algorithm, TestTransmitter.SecEventJwtType, SessionRevoked());
            Assert.NotNull(await _verifier.VerifyAsync(set));
        }
        using TestSigningKey p384 = TestSigningKey.GenerateEc("P-384", "p-384");
        using TestSigningKey p521 = TestSigningKey.GenerateEc("P-521", "p-521");
        _transmitter.PublishJwks(p384, p521);
        _verifier = Verifier(_transmitter.JwksUri);
        Assert.NotNull(await _verifier.VerifyAsync(TestTransmitter.Sign(p384, "ES384", TestTransmitter.SecEventJwtType, SessionRevoked())));
        Assert.NotNull(await _verifier.VerifyAsync(TestTransmitter.Sign(p521, "ES512", TestTransmitter.SecEventJwtType, SessionRevoked())));
        // the curve has to be the one of the algorithm (RFC 7518, section 3.4)
        await AssertRejectedAsync(TestTransmitter.Sign(p384, "ES512", TestTransmitter.SecEventJwtType, SessionRevoked()),
            SsfSetVerificationException.InvalidKey);
    }

    [Fact]
    public void RejectsAlgorithmsThatAreNotAsymmetricSignatures()
    {
        Assert.Throws<ArgumentException>(() => Verifier(_transmitter.JwksUri, options => options.AcceptedAlgorithms.Add("HS256")));
        Assert.Throws<ArgumentException>(() => Verifier(_transmitter.JwksUri, options => options.AcceptedAlgorithms.Add("none")));
        Assert.Throws<ArgumentException>(() => Verifier(_transmitter.JwksUri, options => options.AcceptedAlgorithms.Clear()));
    }

    [Fact]
    public async Task RejectsSigningKeyBelowMinimumSize()
    {
        using TestSigningKey weakKey = TestSigningKey.Generate(1024, "weak-key");
        _transmitter.PublishJwks(weakKey);
        string set = TestTransmitter.Sign(weakKey, TestTransmitter.SecEventJwtType, SessionRevoked());
        await AssertRejectedAsync(set, SsfSetVerificationException.InvalidKey);
        _verifier = Verifier(_transmitter.JwksUri, options => options.MinRsaKeySize = 0);
        Assert.NotNull(await _verifier.VerifyAsync(set));
    }

    [Fact]
    public async Task RejectsSetThatIsNotTypedAsSecurityEvent()
    {
        string set = TestTransmitter.Sign(_transmitter.Key, TestTransmitter.JwtType, SessionRevoked());
        await AssertRejectedAsync(set, SsfSetVerificationException.InvalidRequest);
        string untyped = TestTransmitter.Sign(_transmitter.Key, "RS256", null, SessionRevoked());
        await AssertRejectedAsync(untyped, SsfSetVerificationException.InvalidRequest);
        _verifier = Verifier(_transmitter.JwksUri, options => options.RequireTypeHeader = false);
        Assert.NotNull(await _verifier.VerifyAsync(set));
        Assert.NotNull(await _verifier.VerifyAsync(untyped));
    }

    [Fact]
    public async Task RejectsAccessTokenPresentedAsSet()
    {
        await AssertRejectedAsync(_transmitter.AccessToken("alice", "session-1", DateTimeOffset.UtcNow),
            SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task RejectsSetOfAnotherIssuer()
    {
        JsonObject claims = SessionRevoked();
        claims["iss"] = "https://other.example";
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidIssuer);
        claims.Remove("iss");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidIssuer);
    }

    [Fact]
    public async Task RejectsSetForAnotherAudience()
    {
        JsonObject claims = SessionRevoked();
        claims["aud"] = "https://other.example";
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidAudience);
        claims["aud"] = new JsonArray("https://other.example", "https://third.example");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidAudience);
        claims.Remove("aud");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidAudience);
        claims["aud"] = 42;
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task AcceptsAnyAudienceWhenNoneIsExpected()
    {
        _verifier.Options.ExpectedAudiences.Clear();
        JsonObject claims = SessionRevoked();
        claims["aud"] = "https://other.example";
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(claims)));
    }

    [Fact]
    public async Task AcceptsSetAddressedToOneOfSeveralAudiences()
    {
        JsonObject claims = SessionRevoked();
        claims["aud"] = new JsonArray("https://other.example", TestTransmitter.Audience);
        SsfEventToken token = await _verifier.VerifyAsync(_transmitter.SignSet(claims));
        Assert.Equal(["https://other.example", TestTransmitter.Audience], token.Aud);
    }

    [Fact]
    public async Task ConsultsTheAudienceProviderForEverySet()
    {
        List<string> audiences = [];
        _verifier = Verifier(_transmitter.JwksUri, options => options.ExpectedAudiencesProvider = () => audiences);
        string set = _transmitter.SignSet(SessionRevoked());
        // any audience while the provider has none, for example before the stream is registered
        Assert.NotNull(await _verifier.VerifyAsync(set));
        audiences.Add("receiver/stream-1");
        await AssertRejectedAsync(set, SsfSetVerificationException.InvalidAudience);
        audiences.Add(TestTransmitter.Audience);
        Assert.NotNull(await _verifier.VerifyAsync(set));
    }

    [Fact]
    public async Task RejectsSetWithoutRequiredClaims()
    {
        JsonObject claims = SessionRevoked();
        claims.Remove("jti");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims = SessionRevoked();
        claims.Remove("iat");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims = SessionRevoked();
        claims["iat"] = "yesterday";
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims = SessionRevoked();
        claims.Remove("events");
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims = SessionRevoked();
        claims["events"] = new JsonObject();
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task RejectsSetWithoutTopLevelSubjectUnlessAllowed()
    {
        // the subject in the event payload, as in earlier SSF drafts
        JsonObject payload = new()
        {
            ["subject"] = Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("s-1")),
            ["event_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        string legacy = _transmitter.SignSet(_transmitter.SetClaims("CaepSessionRevoked", null, payload));
        await AssertRejectedAsync(legacy, SsfSetVerificationException.InvalidRequest);
        JsonObject claims = SessionRevoked();
        claims["sub_id"] = new JsonObject();
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);

        _verifier.Options.SubjectCompatibility = SubjectCompatibilityMode.Legacy;
        Assert.Null((await _verifier.VerifyAsync(legacy)).SubjectId);
    }

    [Fact]
    public async Task RejectsSetIssuedInTheFuture()
    {
        JsonObject claims = SessionRevoked();
        claims["iat"] = DateTimeOffset.UtcNow.AddSeconds(600).ToUnixTimeSeconds();
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        // within the clock skew is fine
        claims["iat"] = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds();
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(claims)));
    }

    /// <summary>
    /// A JWK Set location is a URL of the transmitter and may hold a token in its query. A push
    /// that cannot be verified for want of the keys is logged, and does not name it at all.
    /// </summary>
    [Fact]
    public async Task UnreachableJwkSetIsReportedWithoutItsLocation()
    {
        string set = _transmitter.SignSet(SessionRevoked());
        using JwtSsfSetVerifier missing = Verifier(_transmitter.Issuer + "/missing-jwks?token=example-secret");
        using HttpClient failing = new(new FailingHandler());
        using JwtSsfSetVerifier unreachable = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri + "?token=example-secret"), failing);
        _transmitter.PublishDocument("/realms/test/not-a-jwks", "<html></html>");
        using JwtSsfSetVerifier garbage = Verifier(_transmitter.Issuer + "/not-a-jwks?token=example-secret");
        foreach (JwtSsfSetVerifier verifier in new[] { missing, unreachable, garbage })
        {
            SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => verifier.VerifyAsync(set));
            Assert.DoesNotContain("example-secret", ex.Message);
            Assert.DoesNotContain(new Uri(_transmitter.Issuer).Host, ex.Message);
        }
    }

    [Fact]
    public async Task UnreachableJwkSetIsReportedAsUnavailable()
    {
        using JwtSsfSetVerifier missing = Verifier(_transmitter.Issuer + "/missing-jwks");
        string set = _transmitter.SignSet(SessionRevoked());
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => missing.VerifyAsync(set));

        using HttpClient failing = new(new FailingHandler());
        using JwtSsfSetVerifier unreachable = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), failing);
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => unreachable.VerifyAsync(set));

        _transmitter.PublishDocument("/realms/test/not-a-jwks", "<html></html>");
        using JwtSsfSetVerifier garbage = Verifier(_transmitter.Issuer + "/not-a-jwks");
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => garbage.VerifyAsync(set));
    }

    [Fact]
    public async Task RejectsSetWithAJtiTheStoresCannotKeep()
    {
        JsonObject claims = SessionRevoked();
        claims["jti"] = new string('j', 256);
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims["jti"] = " ";
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        claims["jti"] = new string('j', 255);
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(claims)));
    }

    [Fact]
    public async Task RejectsJtiThatHoldsNul()
    {
        // Unicode and valid in JSON as \u0000, but PostgreSQL keeps it in no text column
        JsonObject claims = SessionRevoked();
        claims["jti"] = "order-\0-1";
        await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
    }

    [Fact]
    public async Task RejectsSetWithAnEventThatHasNoType()
    {
        // RFC 8417, section 2.2: the name of an event is a URI
        foreach (string name in new[] { "", " ", "\t" })
        {
            JsonObject claims = SessionRevoked();
            claims["events"]![name] = new JsonObject();
            await AssertRejectedAsync(_transmitter.SignSet(claims), SsfSetVerificationException.InvalidRequest);
        }
    }

    [Fact]
    public async Task RejectsEcdsaSignatureMadeWithAKeyOfAnotherCurveThanTheOneOfTheAlgorithm()
    {
        using TestSigningKey p384 = TestSigningKey.GenerateEc("P-384", "p-384");
        _transmitter.PublishJwks(p384);
        try
        {
            _verifier.Dispose();
            _verifier = Verifier(_transmitter.JwksUri);
            // RFC 7518, section 3.4: ES512 is ECDSA with the curve P-521. A key of the curve P-384
            // is one for ES384 only: there is no key for this SET (RFC 8935, section 2.4)
            string labelledEs512 = TestTransmitter.Sign(p384, "ES512", TestTransmitter.SecEventJwtType, SessionRevoked());
            await AssertRejectedAsync(labelledEs512, SsfSetVerificationException.InvalidKey);
            Assert.NotNull(await _verifier.VerifyAsync(TestTransmitter.Sign(p384, "ES384", TestTransmitter.SecEventJwtType, SessionRevoked())));
        }
        finally
        {
            _transmitter.PublishJwks(_transmitter.Key);
        }
    }

    [Fact]
    public async Task RejectsTextThatIsNotUnicodeInASetSignedFromItsText()
    {
        // an escaped surrogate without its pair, which no JSON writer produces (RFC 8259, section 8.2)
        JsonObject claims = SessionRevoked();
        claims["txn"] = "txn-PLACEHOLDER";
        string text = claims.ToJsonString().Replace("PLACEHOLDER", "\\uD800", StringComparison.Ordinal);
        await AssertRejectedAsync(_transmitter.SignSet(text), SsfSetVerificationException.InvalidRequest);
        // a pair is text
        string pair = claims.ToJsonString().Replace("PLACEHOLDER", "\\uD83D\\uDE00", StringComparison.Ordinal);
        Assert.Equal("txn-\U0001F600", (await _verifier.VerifyAsync(_transmitter.SignSet(pair))).Txn);
    }

    [Fact]
    public void NamesTheErrorCodesOfRfc8935()
    {
        Assert.Equal("invalid_request", SsfSetVerificationException.InvalidRequest);
        Assert.Equal("invalid_key", SsfSetVerificationException.InvalidKey);
        Assert.Equal("invalid_issuer", SsfSetVerificationException.InvalidIssuer);
        Assert.Equal("invalid_audience", SsfSetVerificationException.InvalidAudience);
        Assert.Equal("authentication_failed", SsfSetVerificationException.AuthenticationFailed);
        Assert.Equal("access_denied", SsfSetVerificationException.AccessDenied);
    }

    [Fact]
    public void KnowsItsIssuerOnly()
    {
        Assert.True(_verifier.KnowsIssuer(_transmitter.Issuer));
        Assert.False(_verifier.KnowsIssuer("https://made-up.example"));
        Assert.False(_verifier.KnowsIssuer(null));
    }

    [Fact]
    public async Task SetsAreNotRejectedWhileTheJwkSetCannotBeRetrieved()
    {
        // an outage says nothing about the key of the SET
        TestClock clock = new();
        CountingHandler handler = new(HttpStatusCode.ServiceUnavailable);
        using HttpClient failing = new(handler);
        SsfSetVerifierOptions options = new() { TimeProvider = clock };
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), failing, options);
        string set = _transmitter.SignSet(SessionRevoked());
        for (int i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => verifier.VerifyAsync(set));
        }
        // the outage does not make the receiver flood the transmitter either
        Assert.Equal(2, handler.Requests);
        clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => verifier.VerifyAsync(set));
        Assert.Equal(3, handler.Requests);
    }

    [Fact]
    public async Task SetSignedWithUnknownKeyIsLeftForRedeliveryWhileTheJwkSetCannotBeRefetched()
    {
        // the JWK Set was fetched, the transmitter rotates its key and is not reachable: the SET
        // with the new key is not to blame, and SETs with the known key are still verified
        TestClock clock = new();
        SwitchableHandler handler = new(_transmitter.Handler);
        using HttpClient http = new(handler);
        SsfSetVerifierOptions options = new() { TimeProvider = clock };
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), http, options);
        string known = _transmitter.SignSet(SessionRevoked());
        Assert.NotNull(await verifier.VerifyAsync(known));
        using TestSigningKey rotated = TestSigningKey.Generate(2048, "rotated-key");
        string set = TestTransmitter.Sign(rotated, TestTransmitter.SecEventJwtType, SessionRevoked());
        clock.Advance(TimeSpan.FromSeconds(31));
        handler.Failing = true;
        for (int i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => verifier.VerifyAsync(set));
            Assert.NotNull(await verifier.VerifyAsync(known));
        }
        Assert.Equal(2, handler.Failures);
        // back again, with the new key
        handler.Failing = false;
        _transmitter.PublishJwks(_transmitter.Key, rotated);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.NotNull(await verifier.VerifyAsync(set));
    }

    [Fact]
    public async Task SetSignedWithUnknownKeyIsStillRejectedOnceTheJwkSetWasRefetched()
    {
        // the counterpart: here the rate limit means the key is not in a JWK Set that was fetched
        // a moment ago
        for (int i = 0; i < 5; i++)
        {
            using TestSigningKey otherKey = TestSigningKey.Generate(2048, "unknown-" + i);
            await AssertRejectedAsync(TestTransmitter.Sign(otherKey, TestTransmitter.SecEventJwtType, SessionRevoked()),
                SsfSetVerificationException.InvalidKey);
        }
    }

    [Fact]
    public async Task JwkSetLocationIsResolvedOnFirstUse()
    {
        int resolutions = 0;
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, _ =>
        {
            resolutions++;
            return ValueTask.FromResult(new Uri(_transmitter.JwksUri));
        }, _http, new SsfSetVerifierOptions());
        Assert.Equal(0, resolutions);
        Assert.NotNull(await verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        Assert.NotNull(await verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        Assert.Equal(1, resolutions);

        using JwtSsfSetVerifier unresolvable = new(_transmitter.Issuer,
            _ => throw new SsfTransmitterUnavailableException("no metadata"), _http);
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(
            () => unresolvable.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
    }

    [Fact]
    public async Task FetchesJwkSetAgainWhenSetNamesUnknownKeyButNotMoreOftenThanAllowed()
    {
        TestClock clock = new();
        _verifier = Verifier(_transmitter.JwksUri, options => options.TimeProvider = clock);
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        int requests = _transmitter.Requests;
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        Assert.Equal(requests, _transmitter.Requests);

        // the transmitter rotates its key: the first SET with the new kid triggers a fetch
        using TestSigningKey rotated = TestSigningKey.Generate(2048, "rotated-key");
        _transmitter.PublishJwks(_transmitter.Key, rotated);
        clock.Advance(TimeSpan.FromSeconds(31));
        string set = TestTransmitter.Sign(rotated, TestTransmitter.SecEventJwtType, SessionRevoked());
        Assert.NotNull(await _verifier.VerifyAsync(set));
        Assert.Equal(requests + 1, _transmitter.Requests);

        // a SET with a kid that is not there either is rejected, without a fetch while rate limited
        using TestSigningKey unknown = TestSigningKey.Generate(2048, "unknown-key");
        string unknownSet = TestTransmitter.Sign(unknown, TestTransmitter.SecEventJwtType, SessionRevoked());
        await AssertRejectedAsync(unknownSet, SsfSetVerificationException.InvalidKey);
        Assert.Equal(requests + 1, _transmitter.Requests);
        clock.Advance(TimeSpan.FromSeconds(31));
        await AssertRejectedAsync(unknownSet, SsfSetVerificationException.InvalidKey);
        Assert.Equal(requests + 2, _transmitter.Requests);
    }

    [Fact]
    public async Task FetchesJwkSetAgainWhenTheCacheExpires()
    {
        TestClock clock = new();
        _verifier = Verifier(_transmitter.JwksUri, options => options.TimeProvider = clock);
        string set = _transmitter.SignSet(SessionRevoked());
        Assert.NotNull(await _verifier.VerifyAsync(set));
        int requests = _transmitter.Requests;
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.NotNull(await _verifier.VerifyAsync(set));
        Assert.Equal(requests, _transmitter.Requests);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await _verifier.VerifyAsync(set));
        Assert.Equal(requests + 1, _transmitter.Requests);
    }

    [Fact]
    public async Task VerifiesSet()
    {
        JsonObject claims = SessionRevoked();
        claims["txn"] = "txn-1";
        SsfEventToken eventToken = await _verifier.VerifyAsync(_transmitter.SignSet(claims));
        Assert.Equal(claims["jti"]!.GetValue<string>(), eventToken.Jti);
        Assert.Equal(_transmitter.Issuer, eventToken.Iss);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(claims["iat"]!.GetValue<long>()), eventToken.Iat);
        Assert.Equal([TestTransmitter.Audience], eventToken.Aud);
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], eventToken.Events.Keys);
        Assert.Equal(JsonValueKind.Number, eventToken.Events[SsfEventTypes.CaepSessionRevoked].GetProperty("event_timestamp").ValueKind);
        Assert.Equal("complex", eventToken.SubjectId!.Value.GetProperty("format").GetString());
        Assert.Equal("txn-1", eventToken.Txn);
        Assert.Equal(["iss", "jti", "iat", "aud", "events", "sub_id", "txn"],
            eventToken.Claims.EnumerateObject().Select(p => p.Name));
        Assert.Equal("session-1", SsfSubject.From(eventToken.SubjectId).SessionId);
    }

    [Fact]
    public async Task VerifiesSetSignedWithRsaPss()
    {
        string set = TestTransmitter.Sign(_transmitter.Key, "PS256", TestTransmitter.SecEventJwtType, SessionRevoked());
        Assert.NotNull(await _verifier.VerifyAsync(set));
    }

    private async Task AssertRejectedAsync(string set, string errorCode)
    {
        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => _verifier.VerifyAsync(set));
        Assert.Equal(errorCode, ex.ErrorCode);
    }

    /// <summary>
    /// An HTTP handler of the application may fail with another exception than
    /// HttpRequestException. That is a call that failed all the same: the SET is left for a
    /// redelivery (503), as long as the keys cannot be had, and is never refused for it.
    /// </summary>
    [Fact]
    public async Task UnexpectedFailureOfTheJwksTransportIsReportedAsUnavailable()
    {
        using HttpClient failing = new(new ThrowingHandler(request => new InvalidOperationException("GET failed for " + request.RequestUri)));
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add(TestTransmitter.Audience);
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri + "?key=receiver-secret"), failing, options);
        string set = _transmitter.SignSet(SessionRevoked());
        SsfSetProcessor processor = new(verifier, null, []);
        SsfPushHandler handler = new(processor, (string?)null);
        List<int> statuses = [];
        for (int attempt = 0; attempt < 5; attempt++)
        {
            statuses.Add((await handler.HandleAsync(null, System.Text.Encoding.UTF8.GetBytes(set))).Status);
        }
        Assert.Equal([503, 503, 503, 503, 503], statuses);
        SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => verifier.VerifyAsync(set));
        Assert.DoesNotContain("receiver-secret", ex.Message);
        Assert.DoesNotContain(new Uri(_transmitter.JwksUri).Host, ex.Message);
    }

    /// <summary>
    /// A transmitter changes its key while its JWK Set cannot be read. A SET of the new key
    /// cannot be verified for now, which says nothing about the SET (503). A SET of the key that
    /// is still kept is verified meanwhile, and that says nothing about the JWK Set either: the
    /// SET of the new key is not to be refused for good (400) when it comes again.
    /// </summary>
    [Fact]
    public async Task SetOfAKeptKeyDoesNotEndAnOutageOfTheJwkSet()
    {
        bool away = false;
        using HttpClient http = new(new ThrowingHandler(_ => away ? new HttpRequestException("away") : null, _transmitter.Handler));
        TestClock clock = new(DateTimeOffset.UtcNow);
        SsfSetVerifierOptions options = new() { TimeProvider = clock };
        options.ExpectedAudiences.Add(TestTransmitter.Audience);
        using JwtSsfSetVerifier verifier = new(_transmitter.Issuer, new Uri(_transmitter.JwksUri), http, options);
        TestSigningKey rotated = TestSigningKey.Generate(2048, "rotated");
        string ofKeptKey = _transmitter.SignSet(SessionRevoked());
        string ofNewKey = TestTransmitter.Sign(rotated, TestTransmitter.SecEventJwtType, SessionRevoked());
        SsfSetProcessor processor = new(verifier, null, []);
        SsfPushHandler handler = new(processor, (string?)null);
        List<int> statuses = [];
        async Task PushAsync(string set) => statuses.Add((await handler.HandleAsync(null, System.Text.Encoding.UTF8.GetBytes(set))).Status);
        await PushAsync(ofKeptKey);
        away = true;
        // past the time in which a key that is not in a JWK Set that was just read is refused
        clock.Advance(options.JwkSetRefreshRateLimit + TimeSpan.FromSeconds(1));
        await PushAsync(ofNewKey);
        await PushAsync(ofKeptKey);
        await PushAsync(ofNewKey);
        await PushAsync(ofNewKey);
        Assert.Equal([202, 503, 202, 503, 503], statuses);
    }

    /// <summary>
    /// The other way round: the JWK Set was read and does not have the key. That is the SET's
    /// fault, also when the keys are not read again that soon.
    /// </summary>
    [Fact]
    public async Task SetOfAKeyThatIsNotInAJwkSetThatWasReadIsRefused()
    {
        TestSigningKey unknown = TestSigningKey.Generate(2048, "unknown");
        string set = TestTransmitter.Sign(unknown, TestTransmitter.SecEventJwtType, SessionRevoked());
        SsfSetProcessor processor = new(_verifier, null, []);
        SsfPushHandler handler = new(processor, (string?)null);
        List<int> statuses = [];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            statuses.Add((await handler.HandleAsync(null, System.Text.Encoding.UTF8.GetBytes(set))).Status);
        }
        Assert.Equal([400, 400, 400], statuses);
    }

    /// <summary>
    /// Fails a request with what the test says, or hands it on.
    /// </summary>
    private sealed class ThrowingHandler(Func<HttpRequestMessage, Exception?> failure, HttpMessageHandler? next = null) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker? _next = (next is null) ? null : new HttpMessageInvoker(next, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (failure(request) is { } thrown)
            {
                throw thrown;
            }
            return _next!.SendAsync(request, cancellationToken);
        }
    }

    private JsonObject SessionRevoked()
    {
        return _transmitter.SetClaims("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    /// <summary>
    /// Passes requests on to the transmitter, or fails them while <see cref="Failing"/> is set.
    /// </summary>
    private sealed class SwitchableHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool Failing { get; set; }

        public int Failures { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Failing)
            {
                Failures++;
                throw new HttpRequestException("connection refused");
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("connection refused", null, HttpStatusCode.ServiceUnavailable);
        }
    }
}
