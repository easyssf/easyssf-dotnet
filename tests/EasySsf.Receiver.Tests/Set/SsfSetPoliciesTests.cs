using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Set;
using EasySsf.Testing;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Set;

public sealed class SsfSetPoliciesTests : IDisposable
{
    private const string Wise = "https://schemas.openid.net/secevent/wise/event-type/";

    private readonly TestTransmitter _transmitter = new();

    private readonly HttpClient _http;

    private readonly JwtSsfSetVerifier _verifier;

    public SsfSetPoliciesTests()
    {
        _http = _transmitter.CreateHttpClient();
        _verifier = Jwt();
    }

    public void Dispose()
    {
        _verifier.Dispose();
        _http.Dispose();
        _transmitter.Dispose();
    }

    private JwtSsfSetVerifier Jwt()
    {
        return new JwtSsfSetVerifier(_transmitter.Issuer, new Uri(_transmitter.JwksUri), _http);
    }

    [Fact]
    public async Task RejectsSetThatIsOlderThanItMayBe()
    {
        JsonObject claims = SessionRevoked();
        claims["iat"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
        string hourOld = _transmitter.SignSet(claims);
        // any age unless a policy says otherwise
        Assert.NotNull(await _verifier.VerifyAsync(hourOld));

        _verifier.AddPolicy(SsfSetMaxAgePolicy.Of(TimeSpan.FromMinutes(30)));
        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => _verifier.VerifyAsync(hourOld));
        Assert.Equal(SsfSetVerificationException.InvalidRequest, ex.ErrorCode);
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
    }

    [Fact]
    public void SetIsHeldToTheAgeOfItsEventTypeThenOfItsFamilyThenOfAll()
    {
        TestClock time = new(DateTimeOffset.UtcNow);
        DateTimeOffset now = time.GetUtcNow();
        SsfSetMaxAgePolicy policy = SsfSetMaxAgePolicy.CreateBuilder()
            .MaxAge(TimeSpan.FromHours(6))
            .MaxAge(SsfEventFamily.Caep, TimeSpan.FromHours(1))
            .MaxAge("CaepSessionRevoked", TimeSpan.FromMinutes(5))
            .WithTimeProvider(time)
            .Build();
        Assert.Equal(TimeSpan.FromMinutes(5), policy.MaxAgeOf(SsfEventTypes.CaepSessionRevoked));
        Assert.Equal(TimeSpan.FromHours(1), policy.MaxAgeOf("CaepCredentialChange"));
        Assert.Equal(TimeSpan.FromHours(6), policy.MaxAgeOf("RiscAccountDisabled"));
        Assert.Equal(TimeSpan.FromHours(6), policy.MaxAgeOf("https://events.example/custom"));

        AssertRefused(policy, Token(now.AddSeconds(-301), "CaepSessionRevoked"), "CaepSessionRevoked");
        policy.Check(Token(now.AddSeconds(-299), "CaepSessionRevoked"));
        AssertRefused(policy, Token(now.AddSeconds(-3601), "CaepCredentialChange"), "CaepCredentialChange");
        policy.Check(Token(now.AddSeconds(-3599), "CaepCredentialChange"));
        AssertRefused(policy, Token(now.AddHours(-7), "RiscAccountDisabled"), "RiscAccountDisabled");
        policy.Check(Token(now.AddSeconds(-3601), "RiscAccountDisabled"));
        // of several events the strictest limit applies
        AssertRefused(policy, Token(now.AddSeconds(-301), "RiscAccountDisabled", "CaepSessionRevoked"), "CaepSessionRevoked");
        // no clock skew is added: a second over is over
        AssertRefused(policy, Token(now.AddSeconds(-300).AddMilliseconds(-1), "CaepSessionRevoked"), "CaepSessionRevoked");

        SsfSetMaxAgePolicy caepOnly = SsfSetMaxAgePolicy.CreateBuilder().MaxAge(SsfEventFamily.Caep, TimeSpan.FromHours(1)).WithTimeProvider(time).Build();
        Assert.Null(caepOnly.MaxAgeOf("RiscAccountDisabled"));
        caepOnly.Check(Token(now.AddDays(-30), "RiscAccountDisabled"));
    }

    [Fact]
    public void AgeIsSaidByTheLongestNamespaceAnEventTypeStartsWith()
    {
        SsfSetMaxAgePolicy byNamespace = SsfSetMaxAgePolicy.CreateBuilder()
            .MaxAge(TimeSpan.FromHours(6))
            .MaxAgeOfNamespace("https://schemas.openid.net/secevent/", TimeSpan.FromHours(2))
            .MaxAgeOfNamespace(Wise, TimeSpan.FromMinutes(10))
            .MaxAge(Wise + "credential-compromised", TimeSpan.FromMinutes(1))
            // a namespace comes before the family
            .MaxAge(SsfEventFamily.Register("wise", Wise), TimeSpan.FromMinutes(45))
            .Build();
        Assert.Equal(TimeSpan.FromMinutes(10), byNamespace.MaxAgeOf(Wise + "workload-disabled"));
        Assert.Equal(TimeSpan.FromMinutes(1), byNamespace.MaxAgeOf(Wise + "credential-compromised"));
        Assert.Equal(TimeSpan.FromHours(2), byNamespace.MaxAgeOf("CaepSessionRevoked"));
        Assert.Equal(TimeSpan.FromHours(6), byNamespace.MaxAgeOf("https://events.example/custom"));
    }

    [Fact]
    public void RefusesAnAgeLimitForANameThatIsNoEventType()
    {
        // a limit for nothing, without anybody noticing
        ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("CaepSesionRevoked", TimeSpan.FromMinutes(5)));
        // the families there are, the registered ones among them
        Assert.Contains("ssf, caep, risc, scim", ex.Message);
        // a family that is not registered is none
        Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("not-registered", TimeSpan.FromMinutes(5)));
        Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAge("NoSuchAlias", TimeSpan.FromMinutes(5)));
        // nor is what ends like a namespace and is the start of no URI
        foreach (string noNamespace in new[] { "foo/", "/", ":", "caep events:", "1abc:" })
        {
            ArgumentException refused = Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf(noNamespace, TimeSpan.FromMinutes(5)));
            Assert.Contains(noNamespace, refused.Message);
            Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOfNamespace(noNamespace, TimeSpan.FromMinutes(5)));
        }
        Assert.Throws<ArgumentException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOfNamespace("schemas.openid.net/secevent/", TimeSpan.FromMinutes(5)));
        // what starts with a scheme is the start of URIs
        Assert.False(SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("urn:example:events:", TimeSpan.FromMinutes(5)).Build().IsEmpty);
        Assert.Throws<ArgumentOutOfRangeException>(() => SsfSetMaxAgePolicy.Of(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("Caep", TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void AgeOfAFamilyInsideAnotherIsTheOneOfTheLongerNamespace()
    {
        SsfEventFamily outer = SsfEventFamily.Register("policy-outer", "https://policy.example/events/");
        SsfEventFamily inner = SsfEventFamily.Register("policy-inner", "https://policy.example/events/billing/");
        SsfSetMaxAgePolicy policy = SsfSetMaxAgePolicy.CreateBuilder()
            .MaxAge(inner, TimeSpan.FromMinutes(5))
            .MaxAge(outer, TimeSpan.FromHours(1))
            .Build();
        Assert.Equal(TimeSpan.FromMinutes(5), policy.MaxAgeOf("https://policy.example/events/billing/paid"));
        Assert.Equal(TimeSpan.FromHours(1), policy.MaxAgeOf("https://policy.example/events/other"));
        // a family without a limit of its own has the one of the family it is in
        SsfSetMaxAgePolicy outerOnly = SsfSetMaxAgePolicy.CreateBuilder().MaxAge(outer, TimeSpan.FromHours(1)).Build();
        Assert.Equal(TimeSpan.FromHours(1), outerOnly.MaxAgeOf("https://policy.example/events/billing/paid"));
        Assert.Throws<ArgumentNullException>(() => SsfSetMaxAgePolicy.CreateBuilder().MaxAge((SsfEventFamily)null!, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void AgeIsSaidByTheNamesAConfigurationHas()
    {
        // a family of the application, or of a draft, is named once it is registered
        SsfEventFamily.Register("wise", Wise);
        SsfSetMaxAgePolicy byName = SsfSetMaxAgePolicy.CreateBuilder()
            .MaxAgeOf("caep", TimeSpan.FromHours(1))
            .MaxAgeOf("WISE", TimeSpan.FromMinutes(30))
            .MaxAgeOf("https://events.example/billing/", TimeSpan.FromMinutes(20))
            .MaxAgeOf("urn:example:events:", TimeSpan.FromMinutes(15))
            .MaxAgeOf("CaepSessionRevoked", TimeSpan.FromMinutes(5))
            .Build();
        Assert.Equal(TimeSpan.FromHours(1), byName.MaxAgeOf("CaepCredentialChange"));
        Assert.Equal(TimeSpan.FromMinutes(30), byName.MaxAgeOf(Wise + "workload-disabled"));
        Assert.Equal(TimeSpan.FromMinutes(20), byName.MaxAgeOf("https://events.example/billing/invoice-paid"));
        Assert.Equal(TimeSpan.FromMinutes(15), byName.MaxAgeOf("urn:example:events:thing"));
        Assert.Equal(TimeSpan.FromMinutes(5), byName.MaxAgeOf("CaepSessionRevoked"));
        Assert.Null(byName.MaxAgeOf("RiscAccountDisabled"));
        Assert.False(byName.IsEmpty);
        // as an environment variable has it
        Assert.Equal(TimeSpan.FromMinutes(5), SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("CAEPSESSIONREVOKED", TimeSpan.FromMinutes(5)).Build()
            .MaxAgeOf(SsfEventTypes.CaepSessionRevoked));
        Assert.True(SsfSetMaxAgePolicy.CreateBuilder().Build().IsEmpty);
    }

    [Fact]
    public async Task PolicyOfTheApplicationIsAskedAboutAVerifiedSet()
    {
        List<string> asked = [];
        _verifier.AddPolicy(SsfSetPolicies.Of(eventToken =>
        {
            asked.Add(eventToken.Jti);
            if (eventToken.Events.ContainsKey(SsfEventTypes.CaepCredentialChange))
            {
                throw new SsfSetVerificationException(SsfSetVerificationException.AccessDenied, "No credential changes from this transmitter");
            }
        }));
        // refused with the error of the policy
        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(
            () => _verifier.VerifyAsync(_transmitter.Set("CaepCredentialChange", Opaque("user-1"))));
        Assert.Equal(SsfSetVerificationException.AccessDenied, ex.ErrorCode);
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        Assert.Equal(2, asked.Count);
        // not about one that is no SET of the transmitter
        JsonObject other = SessionRevoked();
        other["iss"] = "https://other.example";
        ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => _verifier.VerifyAsync(_transmitter.SignSet(other)));
        Assert.Equal(SsfSetVerificationException.InvalidIssuer, ex.ErrorCode);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task PoliciesAreAskedInTheirOrderAboutWhatAnotherVerifierHasVerified()
    {
        ISsfSetVerifier other = new OtherVerifier();
        List<string> asked = [];
        ISsfSetVerifier verifier = other.WithPolicies([
            SsfSetPolicies.Of(_ => asked.Add("first")),
            SsfSetPolicies.Of(eventToken =>
            {
                asked.Add("second");
                if (eventToken.Events.ContainsKey(SsfEventTypes.CaepCredentialChange))
                {
                    throw new SsfSetVerificationException(SsfSetVerificationException.InvalidRequest, "refused");
                }
            }),
        ]);
        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => verifier.VerifyAsync("CaepCredentialChange"));
        Assert.Equal("refused", ex.Message);
        asked.Clear();
        Assert.NotNull(await verifier.VerifyAsync("CaepSessionRevoked"));
        Assert.Equal(["first", "second"], asked);
        Assert.True(verifier.KnowsIssuer("https://transmitter.example"));
        Assert.False(verifier.KnowsIssuer("https://other.example"));
        // nothing to ask: the verifier as it is
        Assert.Same(other, other.WithPolicies([]));
        Assert.Empty(_verifier.Policies);
        // and a policy of the verifier of the library is taken away again
        ISsfSetPolicy never = SsfSetPolicies.Of(_ => throw new SsfSetVerificationException(SsfSetVerificationException.InvalidRequest, "never"));
        _verifier.AddPolicy(never);
        Assert.Equal([never], _verifier.Policies);
        await Assert.ThrowsAsync<SsfSetVerificationException>(() => _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
        Assert.True(_verifier.RemovePolicy(never));
        Assert.False(_verifier.RemovePolicy(never));
        Assert.NotNull(await _verifier.VerifyAsync(_transmitter.SignSet(SessionRevoked())));
    }

    [Fact]
    public async Task VerifierThatAnotherOneIsPutAroundKeepsItsPolicies()
    {
        SsfSetMaxAgePolicy configured = SsfSetMaxAgePolicy.Of(TimeSpan.FromMinutes(5));
        _verifier.AddPolicy(configured);
        int asked = 0;
        ISsfSetPolicy counting = SsfSetPolicies.Of(_ => asked++);
        ISsfSetVerifier around = new OtherVerifier();
        ISsfSetVerifier applied = SsfSetPolicies.Apply(around, [counting]);
        // the one that was wrapped may be used on its own as well
        Assert.Equal([configured], _verifier.Policies);
        Assert.NotSame(around, applied);
        await applied.VerifyAsync("CaepSessionRevoked");
        Assert.Equal(1, asked);
    }

    [Fact]
    public void VerifierOfTheLibraryIsNotGivenAnAgeLimitItHasASecondTime()
    {
        _verifier.AddPolicy(SsfSetMaxAgePolicy.CreateBuilder().MaxAge(TimeSpan.FromMinutes(5)).MaxAgeOf("caep", TimeSpan.FromMinutes(1)).Build());
        ISsfSetPolicy ofTheApplication = SsfSetPolicies.Of(_ => { });
        // the same limits, made of the same configuration once more
        ISsfSetPolicy again = SsfSetMaxAgePolicy.CreateBuilder().MaxAgeOf("CAEP", TimeSpan.FromMinutes(1)).MaxAge(TimeSpan.FromMinutes(5)).Build();
        ISsfSetVerifier applied = SsfSetPolicies.Apply(_verifier, [again, ofTheApplication, ofTheApplication]);
        Assert.Same(_verifier, applied);
        Assert.Equal([again, ofTheApplication], _verifier.Policies);
        Assert.Equal(again.GetHashCode(), _verifier.Policies[0].GetHashCode());
    }

    [Fact]
    public void VerifierOfTheLibraryThatHasAnotherAgeLimitIsGivenTheOneOfTheConfigurationAsWell()
    {
        SsfSetMaxAgePolicy anHour = SsfSetMaxAgePolicy.Of(TimeSpan.FromHours(1));
        _verifier.AddPolicy(anHour);
        SsfSetMaxAgePolicy fiveMinutes = SsfSetMaxAgePolicy.Of(TimeSpan.FromMinutes(5));
        SsfSetPolicies.Apply(_verifier, [fiveMinutes]);
        Assert.Equal<ISsfSetPolicy>([anHour, fiveMinutes], _verifier.Policies);
        Assert.NotEqual(anHour, fiveMinutes);
    }

    [Fact]
    public void VerifierIsLeftAsItIsWhenNothingIsDemanded()
    {
        ISsfSetVerifier other = new OtherVerifier();
        Assert.Same(other, SsfSetPolicies.Apply(other, []));
    }

    private JsonObject SessionRevoked()
    {
        return _transmitter.SetClaims("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
    }

    private static SsfEventToken Token(DateTimeOffset issuedAt, params string[] eventTypes)
    {
        JsonObject events = [];
        foreach (string eventType in eventTypes)
        {
            events[SsfEventTypes.Resolve(eventType)] = new JsonObject();
        }
        JsonElement claims = SsfJson.ToElement(new JsonObject { ["events"] = events });
        return new SsfEventToken("jti-1", "https://transmitter.example", issuedAt, ["receiver"],
            claims.GetProperty("events").EnumerateObject().Select(e => new KeyValuePair<string, JsonElement>(e.Name, e.Value)), null, null, claims);
    }

    private static void AssertRefused(SsfSetMaxAgePolicy policy, SsfEventToken eventToken, string strictest)
    {
        SsfSetVerificationException ex = Assert.Throws<SsfSetVerificationException>(() => policy.Check(eventToken));
        Assert.Equal(SsfSetVerificationException.InvalidRequest, ex.ErrorCode);
        Assert.Contains(strictest, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A verifier that is not the one of the library: takes the text for the event type.
    /// </summary>
    private sealed class OtherVerifier : ISsfSetVerifier
    {
        public Task<SsfEventToken> VerifyAsync(string encodedSet, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Token(DateTimeOffset.UtcNow, encodedSet));
        }

        public bool KnowsIssuer(string? issuer)
        {
            return issuer == "https://transmitter.example";
        }
    }
}
