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
