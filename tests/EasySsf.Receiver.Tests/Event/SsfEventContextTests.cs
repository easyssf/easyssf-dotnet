using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Event;

public class SsfEventContextTests
{
    private static readonly DateTimeOffset IssuedAt = DateTimeOffset.Parse("2026-10-02T10:00:00Z");

    [Fact]
    public void FindsEventsByAliasAndUri()
    {
        SsfEventContext context = Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = new JsonObject { ["reason"] = "admin" } }, null);
        Assert.True(context.HasEvent("CaepSessionRevoked"));
        Assert.True(context.HasEvent(SsfEventTypes.CaepSessionRevoked));
        Assert.False(context.HasEvent("CaepCredentialChange"));
        Assert.False(context.HasEvent(null));
        Assert.Equal("admin", context.EventFor("CaepSessionRevoked")!.Value.GetProperty("reason").GetString());
        Assert.Null(context.EventFor("CaepCredentialChange"));
        Assert.Null(context.EventFor(null));
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], context.EventTypes);
    }

    [Fact]
    public void EventWhosePayloadIsNotAnObjectHasNoPayload()
    {
        SsfEventContext context = Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = "revoked" }, null);
        Assert.True(context.HasEvent("CaepSessionRevoked"));
        Assert.Null(context.EventFor("CaepSessionRevoked"));
        Assert.Equal(IssuedAt, context.EventTimestamp("CaepSessionRevoked"));
    }

    [Fact]
    public void VendorEventTypesAreAddressedByUri()
    {
        string vendorType = "https://schemas.example.org/event-type/widget-replaced";
        SsfEventContext context = Context(new JsonObject { [vendorType] = new JsonObject() }, null);
        Assert.True(context.HasEvent(vendorType));
        Assert.Equal(vendorType, SsfEventTypes.AliasOf(vendorType));
    }

    [Fact]
    public void IdempotencyKeyIsIssuerAndJti()
    {
        SsfEventContext context = Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = new JsonObject() }, null);
        Assert.Equal("https://idp.example::jti-1", context.IdempotencyKey);
        Assert.Equal(context.EventToken.IdempotencyKey, context.IdempotencyKey);
    }

    [Fact]
    public void SubjectIsTakenFromSubId()
    {
        SsfEventContext context = Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = new JsonObject() }, Opaque("abc"));
        Assert.Equal("abc", context.SubjectFor("CaepSessionRevoked").OpaqueId);
        Assert.Same(context.Subject, context.Subject);
    }

    [Fact]
    public void SubjectFallsBackToEventSubjectOfEarlyDrafts()
    {
        JsonObject payload = new() { ["subject"] = new JsonObject { ["session"] = Opaque("session-1") } };
        SsfEventContext context = Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = payload }, null);
        Assert.True(context.Subject.IsEmpty);
        Assert.Equal("session-1", context.SubjectFor("CaepSessionRevoked").SessionId);
        Assert.True(context.SubjectFor("CaepCredentialChange").IsEmpty);
    }

    [Fact]
    public void EventTimestampInSecondsOrMillisecondsElseIssuedAt()
    {
        DateTimeOffset occurred = DateTimeOffset.Parse("2026-10-02T09:59:00Z");
        Assert.Equal(occurred, Timestamp(new JsonObject { ["event_timestamp"] = occurred.ToUnixTimeSeconds() }));
        Assert.Equal(occurred, Timestamp(new JsonObject { ["event_timestamp"] = occurred.ToUnixTimeMilliseconds() }));
        Assert.Equal(IssuedAt, Timestamp(new JsonObject()));
        Assert.Equal(IssuedAt, Timestamp(new JsonObject { ["event_timestamp"] = "yesterday" }));
    }

    [Fact]
    public void TransmitterIsResponsibleForItsOwnIssuerAndThoseItWasGiven()
    {
        SsfEventToken token = new("jti-1", "https://idp.example", IssuedAt, null, new Dictionary<string, JsonElement>(), null, null,
            SsfJson.EmptyObject);
        Assert.Equal(["https://idp.example"], new SsfEventContext(token).SubjectIssuers);
        Assert.Equal(["https://idp.example"], new SsfEventContext(token, null).SubjectIssuers);
        Assert.Equal(["https://idp.example", "https://tokens.example"],
            new SsfEventContext(token, ["https://tokens.example", " ", null, "https://idp.example", "https://tokens.example"]).SubjectIssuers);
    }

    private static DateTimeOffset Timestamp(JsonObject payload)
    {
        return Context(new JsonObject { [SsfEventTypes.CaepSessionRevoked] = payload }, null).EventTimestamp("CaepSessionRevoked");
    }

    private static SsfEventContext Context(JsonObject events, JsonObject? subjectId)
    {
        JsonElement eventsElement = SsfJson.ToElement(events);
        Dictionary<string, JsonElement> payloads = eventsElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        JsonElement? subject = (subjectId is not null) ? SsfJson.ToElement(subjectId) : null;
        return new SsfEventContext(new SsfEventToken("jti-1", "https://idp.example", IssuedAt, null, payloads, subject, null,
            SsfJson.EmptyObject));
    }

    [Fact]
    public void EventsOfASetAreGivenAsTheTypesOfTheirFamilies()
    {
        string vendorType = "https://schemas.example.org/event-type/widget-replaced";
        SsfEventContext context = Contexts.Of(new JsonObject
        {
            [SsfEventTypes.CaepSessionRevoked] = new JsonObject { ["initiating_entity"] = "admin" },
            [SsfEventTypes.RiscAccountDisabled] = new JsonObject { ["reason"] = "hijacking" },
            [SsfEventTypes.SsfStreamVerification] = new JsonObject { ["state"] = "abc" },
            [vendorType] = new JsonObject { ["widget"] = "w-1" },
        }, null);

        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.RiscAccountDisabled, SsfEventTypes.SsfStreamVerification, vendorType],
            context.Events.Select(e => e.EventType));
        Assert.IsType<EasySsf.Core.Caep.SsfCaepEvent>(context.Events[0]);
        Assert.IsType<EasySsf.Core.Risc.SsfRiscEvent>(context.Events[1]);
        Assert.IsType<EasySsf.Core.Stream.SsfStreamEvent>(context.Events[2]);
        // an event type without a model is still an event
        Assert.IsType<SsfGenericEvent>(context.Events[3]);
        Assert.Equal("w-1", context.Events[3].Payload.GetProperty("widget").GetString());

        Assert.Equal("admin", Assert.Single(context.EventsOf<EasySsf.Core.Caep.SsfCaepEvent>()).InitiatingEntity);
        Assert.Equal("abc", Assert.Single(context.EventsOf<EasySsf.Core.Stream.SsfStreamEvent>()).State);
        Assert.Single(context.EventsOf<SsfGenericEvent>());
        Assert.Equal(4, context.EventsOf<ISsfEvent>().Count);
        Assert.Empty(Contexts.Of(new JsonObject { [vendorType] = new JsonObject() }, null).EventsOf<EasySsf.Core.Caep.SsfCaepEvent>());
    }

    [Fact]
    public async Task TypedHandlerIsCalledForEveryEventOfItsTypeAndForNoOther()
    {
        List<string> handled = [];
        ISsfEventHandler caep = SsfEventHandler.ForEvents<EasySsf.Core.Caep.SsfCaepEvent>((caepEvent, eventContext, _) =>
        {
            handled.Add(caepEvent.Alias() + " of " + eventContext.EventToken.Jti);
            return Task.CompletedTask;
        });

        await caep.HandleAsync(Contexts.Of(new JsonObject { [SsfEventTypes.RiscAccountDisabled] = new JsonObject() }, null));
        Assert.Empty(handled);

        await caep.HandleAsync(Contexts.Of(new JsonObject
        {
            [SsfEventTypes.CaepSessionRevoked] = new JsonObject(),
            [SsfEventTypes.CaepCredentialChange] = new JsonObject(),
            [SsfEventTypes.RiscAccountDisabled] = new JsonObject(),
        }, null));
        Assert.Equal(["CaepSessionRevoked of jti-1", "CaepCredentialChange of jti-1"], handled);
    }

    /// <summary>
    /// An event type of the application's own.
    /// </summary>
    private sealed record DoorOpened(string EventType, System.Text.Json.JsonElement Payload) : ISsfEvent;

    /// <summary>
    /// The receiver makes the events of a SET as the types of the library, and as
    /// <see cref="SsfGenericEvent"/> what none of them has. A handler for a type of the
    /// application's own would never be called: it is refused where it is made, and not left to
    /// wait for events that do not come.
    /// </summary>
    [Fact]
    public void HandlerForATypeTheReceiverMakesNoEventsOfIsRefused()
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfEventHandler.ForEvents<DoorOpened>((_, _, _) => Task.CompletedTask));
        Assert.Contains("DoorOpened", ex.Message);
        Assert.Contains("SsfGenericEvent", ex.Message);
        Assert.Throws<ArgumentException>(() => Contexts.Of(new JsonObject { ["urn:example:door-opened"] = new JsonObject() }, null).EventsOf<DoorOpened>());
        // every type the receiver makes, and what all of them are
        SsfEventHandler.ForEvents<EasySsf.Core.Caep.SsfCaepEvent>((_, _, _) => Task.CompletedTask);
        SsfEventHandler.ForEvents<EasySsf.Core.Risc.SsfRiscEvent>((_, _, _) => Task.CompletedTask);
        SsfEventHandler.ForEvents<EasySsf.Core.Scim.SsfScimEvent>((_, _, _) => Task.CompletedTask);
        SsfEventHandler.ForEvents<EasySsf.Core.Stream.SsfStreamEvent>((_, _, _) => Task.CompletedTask);
        SsfEventHandler.ForEvents<SsfGenericEvent>((_, _, _) => Task.CompletedTask);
        SsfEventHandler.ForEvents<ISsfEvent>((_, _, _) => Task.CompletedTask);
    }
}
