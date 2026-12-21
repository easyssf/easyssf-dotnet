using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Tests.Set;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Stream;

public class SsfStreamVerificationTests
{
    private const string StreamId = "stream-1";

    private readonly SsfStreamVerification _verification = new() { StreamId = () => StreamId };

    [Fact]
    public void AcceptsVerificationEventThatEchoesTheRequestedState()
    {
        string state = _verification.NewState();
        Assert.True(_verification.IsPending);
        _verification.Validate(VerificationEvent(StreamId, state));
        Assert.False(_verification.IsPending);
    }

    [Fact]
    public void RejectsVerificationEventWithAnotherStateThanTheRequestedOne()
    {
        string state = _verification.NewState();
        AssertRejected(VerificationEvent(StreamId, "made-up"), SsfSetVerificationException.InvalidState);
        // the requested verification is still outstanding
        _verification.Validate(VerificationEvent(StreamId, state));
    }

    [Fact]
    public void AcceptsVerificationEventInitiatedByTheTransmitter()
    {
        _verification.NewState();
        _verification.Validate(VerificationEvent(StreamId, null));
        Assert.True(_verification.IsPending);
    }

    [Fact]
    public void AcceptsStateWhenNoVerificationWasRequestedUnlessStrict()
    {
        _verification.Validate(VerificationEvent(StreamId, "made-up"));
        _verification.RejectUnrequestedState = true;
        AssertRejected(VerificationEvent(StreamId, "made-up"), SsfSetVerificationException.InvalidState);
    }

    [Fact]
    public void RejectsVerificationEventAboutAnotherStream()
    {
        string state = _verification.NewState();
        AssertRejected(VerificationEvent("another-stream", state), SsfSetVerificationException.InvalidRequest);
        AssertRejected(new SsfEventContext(Token("jti", SsfEventTypes.SsfStreamVerification, new JsonObject { ["state"] = state },
            IssSub("https://idp.example", "alice"))), SsfSetVerificationException.InvalidRequest);
        // the state was not used up by the rejected events
        _verification.Validate(VerificationEvent(StreamId, state));
    }

    [Fact]
    public void RejectsVerificationEventWithoutSubjectId()
    {
        string state = _verification.NewState();
        AssertRejected(new SsfEventContext(Token("jti", SsfEventTypes.SsfStreamVerification, new JsonObject { ["state"] = state }, null)),
            SsfSetVerificationException.InvalidRequest);
        _verification.Validate(VerificationEvent(StreamId, state));
    }

    [Fact]
    public void DoesNotCheckTheStreamWhileItIsUnknown()
    {
        SsfStreamVerification unknownStream = new();
        unknownStream.Validate(VerificationEvent("any-stream", null));
    }

    [Fact]
    public void IgnoresOtherEvents()
    {
        _verification.NewState();
        SsfEventContext sessionRevoked = new(Token("jti", SsfEventTypes.CaepSessionRevoked, new JsonObject { ["state"] = "x" },
            Opaque("another-stream")));
        _verification.Validate(sessionRevoked);
    }

    [Fact]
    public async Task ProcessorRejectsInvalidVerificationEventWithoutHandlingOrRememberingIt()
    {
        List<string> handled = [];
        ISsfEventHandler handler = SsfEventHandler.Of((context, _) =>
        {
            handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        });
        Dictionary<string, SsfEventToken> sets = new(StringComparer.Ordinal);
        SsfSetProcessor processor = new(new DelegateVerifier(set => sets[set]), new InMemorySsfJtiDedupStore(10), [handler],
            new SsfSetProcessorOptions { StreamVerifications = _ => _verification });
        string state = _verification.NewState();
        sets["wrong"] = VerificationEvent(StreamId, "made-up").EventToken;
        sets["right"] = VerificationEvent(StreamId, state).EventToken;

        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => processor.ProcessAsync("wrong"));
        Assert.Equal(SsfSetVerificationException.InvalidState, ex.ErrorCode);
        Assert.Empty(handled);

        Assert.Equal(SsfSetProcessingOutcome.Handled, await processor.ProcessAsync("right"));
        Assert.Single(handled);
    }

    [Fact]
    public void UnansweredVerificationRequestIsForgottenAfterItsLifetime()
    {
        TestClock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        _verification.TimeProvider = clock;
        _verification.PendingStateLifetime = TimeSpan.FromMinutes(2);
        string state = _verification.NewState();
        // as long as the answer is waited for, another state is not accepted
        AssertRejected(VerificationEvent(StreamId, "made-up"), SsfSetVerificationException.InvalidState);

        clock.Advance(TimeSpan.FromMinutes(2));

        // the answer arrived at another instance: the events that follow are not rejected for good
        Assert.False(_verification.IsPending);
        _verification.Validate(VerificationEvent(StreamId, "made-up"));
        // and the late answer is a state nobody waits for
        _verification.RejectUnrequestedState = true;
        AssertRejected(VerificationEvent(StreamId, state), SsfSetVerificationException.InvalidState);
        Assert.Throws<ArgumentOutOfRangeException>(() => _verification.PendingStateLifetime = TimeSpan.Zero);
    }

    [Fact]
    public void KeepsTheMostRecentVerificationRequestsOnly()
    {
        TestClock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        _verification.TimeProvider = clock;
        _verification.RejectUnrequestedState = true;
        string first = _verification.NewState();
        string mostRecent = first;
        // at most 100 requests are waited for at a time
        for (int i = 0; i < 100; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            mostRecent = _verification.NewState();
        }
        AssertRejected(VerificationEvent(StreamId, first), SsfSetVerificationException.InvalidState);
        _verification.Validate(VerificationEvent(StreamId, mostRecent));
    }

    [Fact]
    public async Task VerificationSetThatIsDeliveredAgainIsNotRejectedForItsUsedState()
    {
        Queue<Exception> failures = new([new InvalidOperationException("store is down")]);
        List<string> handled = [];
        ISsfEventHandler handler = SsfEventHandler.Of((eventContext, _) =>
        {
            if (failures.TryDequeue(out Exception? failure))
            {
                throw failure;
            }
            handled.Add(eventContext.EventToken.Jti);
            return Task.CompletedTask;
        });
        Dictionary<string, SsfEventToken> sets = [];
        SsfSetProcessor processor = new(new DelegateVerifier(encodedSet => sets[encodedSet]), new InMemorySsfJtiDedupStore(10), [handler],
            new SsfSetProcessorOptions { StreamVerifications = _ => _verification });
        _verification.RejectUnrequestedState = true;
        sets["answer"] = VerificationEvent(StreamId, _verification.NewState()).EventToken;

        await Assert.ThrowsAsync<SsfEventHandlingException>(() => processor.ProcessAsync("answer"));
        // the transmitter delivers the SET again after the 500, and once more for good measure
        Assert.Equal(SsfSetProcessingOutcome.Handled, await processor.ProcessAsync("answer"));
        Assert.Equal(SsfSetProcessingOutcome.Duplicate, await processor.ProcessAsync("answer"));
        Assert.Single(handled);
        Assert.False(_verification.IsPending);
        // a state that was never requested is still refused
        AssertRejected(VerificationEvent(StreamId, "made-up"), SsfSetVerificationException.InvalidState);
    }

    private void AssertRejected(SsfEventContext eventContext, string errorCode)
    {
        SsfSetVerificationException ex = Assert.Throws<SsfSetVerificationException>(() => _verification.Validate(eventContext));
        Assert.Equal(errorCode, ex.ErrorCode);
    }

    private static SsfEventContext VerificationEvent(string streamId, string? state)
    {
        JsonObject payload = (state is not null) ? new JsonObject { ["state"] = state } : new JsonObject();
        return new SsfEventContext(Token("jti-" + streamId + "-" + state, SsfEventTypes.SsfStreamVerification, payload, Opaque(streamId)));
    }

    private static SsfEventToken Token(string jti, string eventType, JsonObject payload, JsonObject? subjectId)
    {
        List<KeyValuePair<string, JsonElement>> events = [new(eventType, SsfJson.ToElement(payload))];
        JsonElement? subject = (subjectId is not null) ? SsfJson.ToElement(subjectId) : null;
        return new SsfEventToken(jti, "https://idp.example", DateTimeOffset.UtcNow, null, events, subject, null, SsfJson.EmptyObject);
    }
}
