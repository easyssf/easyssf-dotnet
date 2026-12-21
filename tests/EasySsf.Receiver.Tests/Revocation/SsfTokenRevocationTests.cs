using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Revocation;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Revocation;

public class SsfTokenRevocationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    private const string Issuer = "https://idp.example";

    private readonly TestClock _clock = new(Now);

    private readonly InMemorySsfTokenRevocationStore _memory;

    /// <summary>the store by its interface, whose default methods a class does not show</summary>
    private readonly ISsfTokenRevocationStore _store;

    private readonly SsfTokenRevocationEventHandler _handler;

    public SsfTokenRevocationTests()
    {
        _memory = new InMemorySsfTokenRevocationStore(TimeSpan.FromMinutes(10), _clock);
        _store = _memory;
        _handler = new SsfTokenRevocationEventHandler(_store, ["CaepSessionRevoked"]);
    }

    [Fact]
    public async Task SessionEventRevokesTokensOfThatSessionOnly()
    {
        await _handler.HandleAsync(SessionRevoked(Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(60))));
        Assert.True(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(-60))));
    }

    [Fact]
    public async Task UserEventRevokesTokensIssuedUpToTheEvent()
    {
        await _handler.HandleAsync(SessionRevoked(IssSub("https://idp.example", "alice")));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now)));
        Assert.True(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(1))));
        Assert.True(await IsValidAsync(Token("bob", "session-3", Now.AddSeconds(-60))));
    }

    [Fact]
    public async Task UserEventTypesRevokeTheUserEvenWhenASessionIsNamed()
    {
        SsfTokenRevocationEventHandler handler = new(_store, ["CaepSessionRevoked"], ["CaepCredentialChange"]);
        await handler.HandleAsync(Event(SsfEventTypes.CaepCredentialChange, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        Assert.False(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(-60))));
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.True(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(1))));
    }

    [Fact]
    public async Task UserEventRevokesAllTokensOfTheUserEvenIfItsSubjectNamesASession()
    {
        // one list of event types: only session-revoked is about a session
        SsfTokenRevocationEventHandler handler = new(_store, ["CaepSessionRevoked", "CaepCredentialChange"]);
        await handler.HandleAsync(Event(SsfEventTypes.CaepCredentialChange, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        // the tokens of the other sessions are those of the old credential as well
        Assert.False(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(-60))));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
        Assert.True(await IsValidAsync(Token("alice", "session-3", Now.AddSeconds(1))));
        Assert.True(await IsValidAsync(Token("bob", "session-4", Now.AddSeconds(-60))));
        // and session-revoked still revokes the session
        await handler.HandleAsync(SessionRevoked(Complex(IssSub("https://idp.example", "carol"), Opaque("session-5"))));
        Assert.True(await _store.IsSessionRevokedAsync(Issuer, "session-5"));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "carol"));
    }

    [Fact]
    public async Task SessionEventTypesThatWereToldApartStaySessionEvents()
    {
        // two lists: the caller decided, an empty list of user events included
        SsfTokenRevocationEventHandler handler = new(_store, ["CaepSessionRevoked", "CaepCredentialChange"], []);
        await handler.HandleAsync(Event(SsfEventTypes.CaepCredentialChange, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        Assert.True(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    [Fact]
    public async Task UserEventThatOnlyNamesASessionRevokesThatSession()
    {
        SsfTokenRevocationEventHandler handler = new(_store, [], ["CaepCredentialChange"]);
        await handler.HandleAsync(Event(SsfEventTypes.CaepCredentialChange, new JsonObject { ["format"] = "complex", ["session"] = Opaque("session-1") }));
        Assert.False(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
        Assert.True(await IsValidAsync(Token("alice", "session-2", Now.AddSeconds(-60))));
    }

    [Fact]
    public async Task OpaqueSubjectRevokesMatchingSessionAndSubject()
    {
        await _handler.HandleAsync(SessionRevoked(Opaque("abc")));
        Assert.False(await IsValidAsync(Token("alice", "abc", Now.AddSeconds(60))));
        Assert.False(await IsValidAsync(Token("abc", "session-1", Now.AddSeconds(-60))));
        Assert.True(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
    }

    [Fact]
    public async Task RevocationsAreScopedToTheIssuer()
    {
        await _handler.HandleAsync(SessionRevoked(Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        await _handler.HandleAsync(SessionRevoked(IssSub("https://idp.example", "bob")));
        Assert.True(await IsValidAsync(new AccessToken("https://other.example", "bob", "session-1", Now.AddSeconds(-60))));
        Assert.False(await _store.IsRevokedAsync("https://other.example", "session-1", null, null));
        Assert.False(await _store.IsRevokedAsync(null, "session-1", "bob", Now));
    }

    [Fact]
    public async Task SubjectOfAnIssuerTheTransmitterIsNotResponsibleForRevokesNothing()
    {
        await _handler.HandleAsync(SessionRevoked(IssSub("https://other.example", "alice")));
        await _handler.HandleAsync(SessionRevoked(Complex(IssSub("https://other.example", "alice"), Opaque("session-1"))));
        await _handler.HandleAsync(SessionRevoked(Complex(IssSub(Issuer, "alice"), IssSub("https://other.example", "session-2"))));
        Assert.Null(await _store.GetSubjectRevokedAtAsync("https://other.example", "alice"));
        Assert.False(await _store.IsSessionRevokedAsync("https://other.example", "session-1"));
        Assert.False(await _store.IsSessionRevokedAsync("https://other.example", "session-2"));
        // and not at the transmitter instead
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-2"));
    }

    [Fact]
    public async Task SessionIsRevokedAtTheIssuerOfItsUser()
    {
        await _handler.HandleAsync(SessionRevoked(Complex(IssSub("https://other.example", "alice"), Opaque("session-1")), "https://other.example"));
        Assert.True(await _store.IsSessionRevokedAsync("https://other.example", "session-1"));
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.True(await IsValidAsync(Token("alice", "session-1", Now)));
    }

    [Fact]
    public async Task IdentifierOfAFurtherIssuerOfTheTransmitterIsRevokedAtThatIssuer()
    {
        await _handler.HandleAsync(SessionRevoked(IssSub("https://other.example", "alice"), "https://other.example"));
        Assert.Equal(Now, await _store.GetSubjectRevokedAtAsync("https://other.example", "alice"));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    [Fact]
    public async Task IgnoresOtherEventsAndSubjectsWithoutSessionOrSubject()
    {
        await _handler.HandleAsync(Event(SsfEventTypes.CaepCredentialChange, IssSub("https://idp.example", "alice")));
        await _handler.HandleAsync(SessionRevoked(Email("alice@example.com")));
        await _handler.HandleAsync(SessionRevoked(null));
        Assert.True(await IsValidAsync(Token("alice", "session-1", Now.AddSeconds(-60))));
    }

    [Fact]
    public async Task RevocationsExpire()
    {
        await _store.RevokeSessionAsync(Issuer, "session-1");
        await _store.RevokeSubjectAsync(Issuer, "alice", Now);
        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.True(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Equal(Now, await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    [Fact]
    public async Task EventDeliveredLateDoesNotShortenMoreRecentRevocation()
    {
        await _store.RevokeSubjectAsync(Issuer, "alice", Now);
        await _store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(-120));
        Assert.Equal(Now, await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    [Fact]
    public async Task ExpiredRevocationsAreRemovedNowAndThenNotWithEveryRevocation()
    {
        await _store.RevokeSessionAsync(Issuer, "session-1");
        await _store.RevokeSubjectAsync(Issuer, "alice", Now);
        _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        // goes through the revocations, none of which is expired yet
        await _store.RevokeSessionAsync(Issuer, "session-2");
        Assert.Equal(3, _memory.Count);

        // expired, and no longer answered, but a revocation right after another one does not go
        // through all of them again
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _store.RevokeSessionAsync(Issuer, "session-3");
        Assert.False(await _store.IsSessionRevokedAsync(Issuer, "session-1"));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.Equal(4, _memory.Count);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _store.RevokeSessionAsync(Issuer, "session-4");
        Assert.Equal(3, _memory.Count);
        Assert.True(await _store.IsSessionRevokedAsync(Issuer, "session-2"));
    }

    /// <summary>
    /// An expired revocation stays in memory until the next removal. It must not count for a
    /// revocation that follows: the store would answer with a time of revocation that had expired.
    /// </summary>
    [Fact]
    public async Task ExpiredRevocationThatWasNotRemovedYetDoesNotCountForARevocationThatFollows()
    {
        await _store.RevokeSubjectAsync(Issuer, "alice", Now);
        _clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(30));
        // removes what is expired, nothing yet, and will not again for a minute
        await _store.RevokeSessionAsync(Issuer, "session-1");
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.Equal(2, _memory.Count);

        // an event of an earlier revocation, delivered late
        DateTimeOffset earlier = Now.AddSeconds(-60);
        await _store.RevokeSubjectAsync(Issuer, "alice", earlier);
        Assert.Equal(earlier, await _store.GetSubjectRevokedAtAsync(Issuer, "alice"));
        Assert.False(await _store.IsRevokedAsync(Issuer, null, "alice", Now.AddSeconds(-30)));
        Assert.True(await _store.IsRevokedAsync(Issuer, null, "alice", earlier));
    }

    [Fact]
    public async Task ManyRevocationsAtOnceDoNotGoThroughAllRevocationsEachTime()
    {
        InMemorySsfTokenRevocationStore store = new(TimeSpan.FromHours(1));
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 200_000; i++)
        {
            await store.RevokeSessionAsync(Issuer, "session-" + i);
        }
        // seconds to minutes when every revocation scans the ones before it
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
        Assert.Equal(200_000, store.Count);
    }

    /// <summary>
    /// The removal of expired revocations runs while other threads revoke: a session or subject that
    /// is revoked again in that moment has a new revocation under the key of the expired one, which
    /// must not be removed with it. A revoked token would be accepted again.
    /// </summary>
    [Fact]
    public async Task RemovalOfExpiredRevocationsDoesNotRemoveTheOnesThatWereRenewedMeanwhile()
    {
        const int count = 50_000;
        TestClock clock = new(Now);
        InMemorySsfTokenRevocationStore store = new(TimeSpan.FromMinutes(1), clock);
        for (int i = 0; i < count; i++)
        {
            await store.RevokeSessionAsync(Issuer, "session-" + i);
            await store.RevokeSubjectAsync(Issuer, "user-" + i, Now);
        }
        // all expired, and due for removal with the next revocation
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset again = clock.GetUtcNow();

        await Parallel.ForAsync(0, count, async (i, _) =>
        {
            await store.RevokeSessionAsync(Issuer, "session-" + i);
            await store.RevokeSubjectAsync(Issuer, "user-" + i, again);
        });

        int lostSessions = 0;
        int lostSubjects = 0;
        for (int i = 0; i < count; i++)
        {
            lostSessions += await store.IsSessionRevokedAsync(Issuer, "session-" + i) ? 0 : 1;
            lostSubjects += (await store.GetSubjectRevokedAtAsync(Issuer, "user-" + i) is null) ? 1 : 0;
        }
        Assert.Equal((0, 0), (lostSessions, lostSubjects));
    }

    [Fact]
    public async Task SubclassDecidesWhatIsKeptForASubjectThatIsRevokedAgain()
    {
        ISsfTokenRevocationStore store = new LatestWins(TimeSpan.FromMinutes(10), _clock);
        await store.RevokeSubjectAsync(Issuer, "alice", Now);
        await store.RevokeSubjectAsync(Issuer, "alice", Now.AddSeconds(-120));
        Assert.Equal(Now.AddSeconds(-120), await store.GetSubjectRevokedAtAsync(Issuer, "alice"));
    }

    private sealed class LatestWins(TimeSpan ttl, TimeProvider timeProvider) : InMemorySsfTokenRevocationStore(ttl, timeProvider)
    {
        protected override SubjectRevocation Merge(SubjectRevocation existing, SubjectRevocation added, DateTimeOffset now)
        {
            return added;
        }
    }

    [Fact]
    public void RejectsNonPositiveTtl()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemorySsfTokenRevocationStore(TimeSpan.Zero));
    }

    private async Task<bool> IsValidAsync(AccessToken token)
    {
        return !await _store.IsRevokedAsync(token.Issuer, token.SessionId, token.Subject, token.IssuedAt);
    }

    private static AccessToken Token(string subject, string sessionId, DateTimeOffset issuedAt)
    {
        return new AccessToken(Issuer, subject, sessionId, issuedAt);
    }

    private sealed record AccessToken(string Issuer, string Subject, string SessionId, DateTimeOffset IssuedAt);

    private static SsfEventContext SessionRevoked(JsonObject? subjectId, params string[] subjectIssuers)
    {
        return Event(SsfEventTypes.CaepSessionRevoked, subjectId, subjectIssuers);
    }

    private static SsfEventContext Event(string eventType, JsonObject? subjectId, params string[] subjectIssuers)
    {
        List<KeyValuePair<string, JsonElement>> events =
            [new(eventType, SsfJson.ToElement(new JsonObject { ["event_timestamp"] = Now.ToUnixTimeSeconds() }))];
        JsonElement? subject = (subjectId is not null) ? SsfJson.ToElement(subjectId) : null;
        return new SsfEventContext(new SsfEventToken("jti-1", "https://idp.example", Now, null, events, subject, null, SsfJson.EmptyObject),
            subjectIssuers);
    }
}
