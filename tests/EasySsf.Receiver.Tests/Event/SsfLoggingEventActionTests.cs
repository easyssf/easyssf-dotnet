using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Receiver.Event;

using Microsoft.Extensions.Logging;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Event;

/// <summary>
/// The action <c>log</c>.
/// </summary>
public sealed class SsfLoggingEventActionTests
{
    private static JsonObject SessionRevoked => new() { [SsfEventTypes.CaepSessionRevoked] = new JsonObject() };

    [Fact]
    public async Task EventIsLoggedWithItsSubject()
    {
        RecordingLogger<SsfLoggingEventAction> logger = new();
        SsfLoggingEventAction action = new(logger);
        Assert.Equal("log", action.Name);
        foreach ((JsonObject? subject, string described) in new (JsonObject?, string)[]
        {
            (IssSub("https://idp.example.com", "alice"), "user alice"),
            (Opaque("session-1"), "session or subject session-1"),
            (null, "no subject"),
        })
        {
            SsfEventContext context = Contexts.Of(SessionRevoked, subject);
            await action.ApplyAsync(context.Events[0], context);
            Assert.Equal("CaepSessionRevoked event of SET jti-1 about " + described + ": logged, nothing else was done",
                logger.Messages(LogLevel.Information)[^1]);
        }
        // without a logger nothing is logged, and nothing fails
        SsfEventContext unlogged = Contexts.Of(SessionRevoked, null);
        await new SsfLoggingEventAction().ApplyAsync(unlogged.Events[0], unlogged);
    }

    [Fact]
    public async Task SubclassSaysWhatIsLoggedOfASubject()
    {
        RecordingLogger<SsfLoggingEventAction> logger = new();
        SsfEventContext context = Contexts.Of(SessionRevoked, IssSub("https://idp.example.com", "alice"));
        await new Discreet(logger).ApplyAsync(context.Events[0], context);
        string message = Assert.Single(logger.Messages(LogLevel.Information));
        Assert.Contains("about a user", message);
        Assert.DoesNotContain("alice", message);
    }

    private sealed class Discreet(ILogger<SsfLoggingEventAction> logger) : SsfLoggingEventAction(logger)
    {
        protected override string Describe(SsfSubject subject)
        {
            return "a user";
        }
    }
}
