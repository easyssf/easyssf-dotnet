using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Receiver.Event;

namespace EasySsf.Receiver.Tests.Event;

public class SsfEventActionHandlerTests
{
    [Fact]
    public async Task AppliesToEveryEventTheActionItsTypeIsMappedToAndLeavesTheOthers()
    {
        Recording audit = new("audit");
        Recording lockAccount = new("lock-account");
        SsfEventActionHandler handler = new(new Dictionary<string, ISsfEventAction>
        {
            ["CaepSessionRevoked"] = audit,
            [SsfEventTypes.RiscAccountDisabled] = lockAccount,
        });
        await handler.HandleAsync(Contexts.Of(new JsonObject
        {
            [SsfEventTypes.CaepSessionRevoked] = new JsonObject(),
            [SsfEventTypes.CaepCredentialChange] = new JsonObject(),
            [SsfEventTypes.RiscAccountDisabled] = new JsonObject(),
        }, null));
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], audit.Applied);
        Assert.Equal([SsfEventTypes.RiscAccountDisabled], lockAccount.Applied);
        Assert.Throws<ArgumentException>(() => new SsfEventActionHandler(new Dictionary<string, ISsfEventAction> { ["CaepSessionRevoked"] = null! }));
    }

    // ---- what a configuration maps event types to

    [Fact]
    public void KeyThatIsNoEventTypeIsRefusedWithItsEntry()
    {
        SsfUnknownEventTypeException ex = Assert.Throws<SsfUnknownEventTypeException>(() => SsfEventActionHandler.ResolveActionNames(
            new Dictionary<string, string> { ["CaepSessionRevoked"] = "log", ["CaepSesionRevoked"] = "LogoutUser" }));
        Assert.Equal("CaepSesionRevoked", ex.EventType);
        Assert.Equal("LogoutUser", ex.Action);
        Assert.Contains("'CaepSesionRevoked' is no event type", ex.Message);
        // also where it maps to nothing: a mapping for nothing is noticed
        Assert.Throws<SsfUnknownEventTypeException>(() => SsfEventActionHandler.ResolveActionNames(new Dictionary<string, string> { ["nothing"] = "" }));
        Assert.Throws<ArgumentNullException>(() => SsfEventActionHandler.ResolveActionNames(null!));
    }

    [Fact]
    public void EventTypesAreReadByUriAndActionNamesInLowerCaseWithHyphens()
    {
        IReadOnlyDictionary<string, string> resolved = SsfEventActionHandler.ResolveActionNames(new KeyValuePair<string, string>[]
        {
            new("CaepSessionRevoked", "LOGOUT_USER"),
            new(SsfEventTypes.CaepCredentialChange, " RequireAuthentication "),
            new("RiscAccountDisabled", "ignore"),
            // without an action: left out
            new("CaepTokenClaimsChange", " "),
        });
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.CaepCredentialChange, SsfEventTypes.RiscAccountDisabled], resolved.Keys);
        Assert.Equal("logout-user", resolved[SsfEventTypes.CaepSessionRevoked]);
        Assert.Equal("require-authentication", resolved[SsfEventTypes.CaepCredentialChange]);
        // an action that does nothing is an entry like any other, for the integration to take out
        Assert.Equal("ignore", resolved[SsfEventTypes.RiscAccountDisabled]);
    }

    [Fact]
    public void EntryInAnotherCaseGoesBeforeTheOneThatWritesTheAliasAsItIs()
    {
        // an environment variable does not keep the case, and is to win over a file
        foreach (KeyValuePair<string, string>[] entries in new[]
        {
            new KeyValuePair<string, string>[] { new("CAEPSESSIONREVOKED", "ignore"), new("CaepSessionRevoked", "log") },
            [new("CaepSessionRevoked", "log"), new("caepsessionrevoked", "ignore")],
        })
        {
            Assert.Equal("ignore", Assert.Single(SsfEventActionHandler.ResolveActionNames(entries)).Value);
        }
        // of two that write it the same way, the later one
        Assert.Equal("log", Assert.Single(SsfEventActionHandler.ResolveActionNames(
            [new("CaepSessionRevoked", "ignore"), new(SsfEventTypes.CaepSessionRevoked, "log")])).Value);
    }

    [Fact]
    public void EventTypeKeepsThePlaceOfItsFirstEntryWhicheverEntrySaysWhatItDoes()
    {
        IReadOnlyDictionary<string, string> resolved = SsfEventActionHandler.ResolveActionNames(
        [
            new("caepsessionrevoked", "ignore"), new("RiscAccountDisabled", "logout-user"), new("urn:example:custom", "log"),
            new("CaepSessionRevoked", "terminate-session"),
        ]);
        Assert.Equal(new KeyValuePair<string, string>[]
        {
            new(SsfEventTypes.CaepSessionRevoked, "ignore"), new(SsfEventTypes.RiscAccountDisabled, "logout-user"), new("urn:example:custom", "log"),
        }, resolved);
        // and where the entry in another case comes later, as with a default before it
        resolved = SsfEventActionHandler.ResolveActionNames(
            [new("CaepSessionRevoked", "terminate-session"), new("RiscAccountDisabled", "logout-user"), new("caepsessionrevoked", "ignore")]);
        Assert.Equal(new KeyValuePair<string, string>[]
        {
            new(SsfEventTypes.CaepSessionRevoked, "ignore"), new(SsfEventTypes.RiscAccountDisabled, "logout-user"),
        }, resolved);
    }

    [Theory]
    [InlineData("TerminateSession", "terminate-session")]
    [InlineData("TERMINATE_SESSION", "terminate-session")]
    [InlineData(" terminate-session ", "terminate-session")]
    [InlineData("LOG", "log")]
    [InlineData("lockAccount", "lock-account")]
    public void NameOfAnActionIsReadHoweverAConfigurationWritesIt(string written, string name)
    {
        Assert.Equal(name, SsfEventActions.Normalize(written));
    }

    private sealed class Recording(string name) : ISsfEventAction
    {
        public List<string> Applied { get; } = [];

        public string Name => name;

        public Task ApplyAsync(ISsfEvent ssfEvent, SsfEventContext eventContext, CancellationToken cancellationToken = default)
        {
            Applied.Add(ssfEvent.EventType);
            return Task.CompletedTask;
        }
    }
}
