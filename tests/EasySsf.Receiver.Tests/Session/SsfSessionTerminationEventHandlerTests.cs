using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Session;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Session;

public class SsfSessionTerminationEventHandlerTests
{
    private readonly List<SsfSubject> _terminated = [];

    private readonly List<IReadOnlyCollection<string>> _issuers = [];

    private readonly SsfSessionTerminationEventHandler _handler;

    public SsfSessionTerminationEventHandlerTests()
    {
        _handler = new SsfSessionTerminationEventHandler(new RecordingTerminator(_terminated, _issuers), ["CaepSessionRevoked"],
            ["CaepCredentialChange", "ScimProvDeactivate", "ScimProvDelete"]);
    }

    [Fact]
    public async Task SubjectOfAnIssuerTheTransmitterIsNotResponsibleForTerminatesNothing()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, IssSub("https://other.example", "alice")));
        await _handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, Complex(IssSub("https://other.example", "alice"), Opaque("session-1"))));
        await _handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, Complex(IssSub("https://other.example", "alice"), Opaque("session-1"))));
        // a session of another issuer, whatever the issuer of its user
        await _handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked,
            Complex(IssSub("https://idp.example", "alice"), IssSub("https://other.example", "session-1"))));
        Assert.Empty(_terminated);
    }

    [Fact]
    public async Task SessionsAreTerminatedWithinTheIssuersOfTheTransmitter()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, Email("alice@example.com")));
        Assert.Equal(["https://idp.example"], Assert.Single(_issuers));
    }

    [Fact]
    public async Task SubjectOfAFurtherIssuerOfTheTransmitterTerminatesItsSessions()
    {
        await _handler.HandleAsync(new SsfEventContext(Token(SsfEventTypes.CaepSessionRevoked, IssSub("https://other.example", "alice")),
            ["https://other.example"]));
        Assert.Single(_terminated);
        Assert.Equal(["https://idp.example", "https://other.example"], Assert.Single(_issuers));
    }

    [Fact]
    public async Task TerminatorThatDoesNotKnowIssuersIsStillCalled()
    {
        List<SsfSubject> terminated = [];
        SsfSessionTerminationEventHandler handler = new(new IssuerUnawareTerminator(terminated), ["CaepSessionRevoked"], []);
        await handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, IssSub("https://other.example", "alice")));
        Assert.Empty(terminated);
        await handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, IssSub("https://idp.example", "alice")));
        Assert.Single(terminated);
    }

    [Fact]
    public async Task SessionEventTerminatesTheSessionNamed()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        SsfSubject subject = Assert.Single(_terminated);
        Assert.Equal("session-1", subject.SessionId);
    }

    [Fact]
    public async Task EventThatAsksForANewLoginIsNotActedOnForASubjectOfAnotherIssuer()
    {
        List<SsfSubject> asked = [];
        SsfSessionTerminationEventHandler handler = new(new ReauthenticatingTerminator(asked, []),
            new SsfSessionTerminationEventTypes { ReauthenticationEventTypes = ["CaepCredentialChange"] });
        await handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, IssSub("https://other.example", "alice")));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task EventThatIsOnlyLoggedEndsNoSession()
    {
        List<SsfSubject> terminated = [];
        SsfSessionTerminationEventHandler handler = new(new IssuerUnawareTerminator(terminated),
            new SsfSessionTerminationEventTypes { LoggedEventTypes = ["CaepSessionRevoked"] });
        await handler.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, IssSub("https://idp.example", "alice")));
        Assert.Empty(terminated);
    }

    [Fact]
    public async Task EventThatAsksForANewLoginEndsNoSession()
    {
        List<SsfSubject> asked = [];
        List<SsfSubject> terminated = [];
        SsfSessionTerminationEventHandler handler = new(new ReauthenticatingTerminator(asked, terminated),
            new SsfSessionTerminationEventTypes { ReauthenticationEventTypes = ["CaepCredentialChange"] });
        await handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, IssSub("https://idp.example", "alice")));
        Assert.Single(asked);
        Assert.Empty(terminated);
    }

    [Fact]
    public async Task TerminatorThatCannotTakeTheLoginOutOfASessionEndsIt()
    {
        List<SsfSubject> terminated = [];
        SsfSessionTerminationEventHandler handler = new(new IssuerUnawareTerminator(terminated),
            new SsfSessionTerminationEventTypes { ReauthenticationEventTypes = ["CaepCredentialChange"] });
        await handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, IssSub("https://idp.example", "alice")));
        // nobody stays logged in who should not
        Assert.Single(terminated);
    }

    [Fact]
    public async Task UserEventTerminatesAllSessionsOfTheUser()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, IssSub("https://idp.example", "alice")));
        SsfSubject subject = Assert.Single(_terminated);
        Assert.Null(subject.SessionId);
        Assert.Equal("alice", subject.Subject);
    }

    [Fact]
    public async Task UserEventThatNamesASessionTerminatesThatSessionAndAllSessionsOfTheUser()
    {
        // the session by itself: a receiver that does not find the user of the event in it would
        // otherwise leave open the one session the transmitter names
        await _handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        Assert.Equal(2, _terminated.Count);
        Assert.Equal("session-1", _terminated[0].SessionId);
        Assert.Null(_terminated[1].SessionId);
        Assert.Equal("alice", _terminated[1].Subject);
    }

    [Fact]
    public async Task UserEventThatNamesASessionAndNoUserTerminatesThatSession()
    {
        // nothing says whose session it is: ending no session would leave open the one the
        // transmitter revoked
        await _handler.HandleAsync(Context(SsfEventTypes.CaepCredentialChange, SessionOnly("session-1")));
        SsfSubject subject = Assert.Single(_terminated);
        Assert.Equal("session-1", subject.SessionId);
        Assert.False(subject.HasUser);
    }

    [Fact]
    public async Task EventTypeOfBothListsTerminatesTheSessionAndTheSessionsOfTheUserOnceEach()
    {
        List<SsfSubject> ended = [];
        SsfSessionTerminationEventHandler both = new(new IssuerUnawareTerminator(ended), ["CaepSessionRevoked"], ["CaepSessionRevoked"]);
        // the session, where nothing says whose it is
        await both.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, SessionOnly("session-1")));
        Assert.Equal("session-1", Assert.Single(ended).SessionId);
        // the session and all sessions of the user: the session also where the receiver does not
        // find the user of the event in it
        ended.Clear();
        await both.HandleAsync(Context(SsfEventTypes.CaepSessionRevoked, Complex(IssSub("https://idp.example", "alice"), Opaque("session-1"))));
        Assert.Equal(2, ended.Count);
        Assert.Equal("session-1", ended[0].SessionId);
        Assert.Null(ended[1].SessionId);
        Assert.Equal("alice", ended[1].Subject);
    }

    private static JsonObject SessionOnly(string sessionId)
    {
        return new JsonObject { ["format"] = "complex", ["session"] = Opaque(sessionId) };
    }

    private sealed class ReauthenticatingTerminator(List<SsfSubject> asked, List<SsfSubject> terminated) : ISsfSessionTerminator
    {
        public ValueTask<int> TerminateSessionsAsync(SsfSubject subject, CancellationToken cancellationToken = default)
        {
            terminated.Add(subject);
            return ValueTask.FromResult(1);
        }

        public ValueTask<int> RequireAuthenticationAsync(SsfSubject subject, IReadOnlyCollection<string> issuers,
                CancellationToken cancellationToken = default)
        {
            asked.Add(subject);
            return ValueTask.FromResult(1);
        }
    }

    [Fact]
    public async Task ScimDeactivateAndDeleteTerminateTheSessionsOfTheResource()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.ScimProvDeactivate, SsfSubjectIdentifiers.Scim("/Users/2b2f880a", "alice")));
        await _handler.HandleAsync(Context(SsfEventTypes.ScimProvDelete, SsfSubjectIdentifiers.Scim("/Users/2b2f880a")));
        await _handler.HandleAsync(Context(SsfEventTypes.ScimProvActivate, SsfSubjectIdentifiers.Scim("/Users/2b2f880a")));
        Assert.Equal(2, _terminated.Count);
        Assert.All(_terminated, subject => Assert.True(subject.UserIdentifier!.IsScim));
    }

    [Fact]
    public async Task EventWithoutSubjectTerminatesNothing()
    {
        await _handler.HandleAsync(Context(SsfEventTypes.ScimProvDeactivate, null));
        Assert.Empty(_terminated);
    }

    private static SsfEventContext Context(string eventType, JsonObject? subjectId)
    {
        return new SsfEventContext(Token(eventType, subjectId));
    }

    private static SsfEventToken Token(string eventType, JsonObject? subjectId)
    {
        List<KeyValuePair<string, JsonElement>> events = [new(eventType, SsfJson.EmptyObject)];
        JsonElement? subject = (subjectId is not null) ? SsfJson.ToElement(subjectId) : null;
        return new SsfEventToken("jti-1", "https://idp.example", DateTimeOffset.Parse("2026-10-04T10:00:00Z"), null, events, subject, null,
            SsfJson.EmptyObject);
    }

    private sealed class RecordingTerminator(List<SsfSubject> terminated, List<IReadOnlyCollection<string>> issuers) : ISsfSessionTerminator
    {
        public ValueTask<int> TerminateSessionsAsync(SsfSubject subject, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("sessions are terminated within the issuers of the transmitter");
        }

        public ValueTask<int> TerminateSessionsAsync(SsfSubject subject, IReadOnlyCollection<string> subjectIssuers,
                CancellationToken cancellationToken = default)
        {
            terminated.Add(subject);
            issuers.Add(subjectIssuers);
            return ValueTask.FromResult(1);
        }
    }

    /// <summary>
    /// A terminator written before issuers were passed: it implements the one method only.
    /// </summary>
    private sealed class IssuerUnawareTerminator(List<SsfSubject> terminated) : ISsfSessionTerminator
    {
        public ValueTask<int> TerminateSessionsAsync(SsfSubject subject, CancellationToken cancellationToken = default)
        {
            terminated.Add(subject);
            return ValueTask.FromResult(1);
        }
    }
}
