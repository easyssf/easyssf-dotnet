using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Risc;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;

namespace EasySsf.Core.Tests.Event;

public class SsfEventTests
{
    private const string Custom = "https://events.example/door-opened";

    private static JsonElement Json(JsonNode node)
    {
        return SsfJson.ToElement(node);
    }

    [Fact]
    public void InitiatingEntityThatCaepDoesNotKnowIsNoneButStaysReadable()
    {
        SsfCaepEvent caepEvent = SsfCaepEvent.Of("CaepSessionRevoked", Json(new JsonObject { ["initiating_entity"] = "robot" }))!;
        Assert.Null(caepEvent.Initiator());
        Assert.Equal("robot", caepEvent.InitiatingEntity);
        Assert.Null(SsfCaepEvent.Of("CaepSessionRevoked", Json(new JsonObject { ["initiating_entity"] = 1 }))!.Initiator());
        Assert.Null(SsfCaepEvent.Of("CaepSessionRevoked", null)!.Initiator());
        Assert.Null(SsfInitiatingEntities.From(null));
        Assert.Null(SsfInitiatingEntities.From("ADMIN"));
    }

    [Fact]
    public void StreamEventIsOneOfTheTwoAboutAStream()
    {
        Assert.Throws<ArgumentException>(() => new SsfStreamEvent(SsfEventTypes.CaepSessionRevoked, null));
        Assert.ThrowsAny<ArgumentException>(() => SsfStreamEvent.Updated(null!, "why"));
    }

    [Fact]
    public void EveryFamilyIsAnEventWithTypeAliasAndPayload()
    {
        ISsfEvent[] events =
        [
            SsfCaepEvent.Of("CaepSessionRevoked", Json(new JsonObject { ["initiating_entity"] = "admin" }))!,
            SsfRiscEvent.Of("RiscAccountDisabled", Json(new JsonObject { ["reason"] = "hijacking", ["initiating_entity"] = "policy" }))!,
            SsfStreamEvent.Verification("state-1"),
            SsfGenericEvent.Of(Custom, Json(new JsonObject { ["door"] = "front" })),
        ];
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.RiscAccountDisabled, SsfEventTypes.SsfStreamVerification, Custom],
            events.Select(e => e.EventType));
        // a type nobody registered has no alias
        Assert.Equal(["CaepSessionRevoked", "RiscAccountDisabled", "SsfStreamVerification", null], events.Select(e => e.Alias()));
        Assert.Equal([SsfInitiatingEntity.Admin, SsfInitiatingEntity.Policy, null, null], events.Select(e => e.Initiator()));
        Assert.Equal("front", events[3].Payload.GetProperty("door").GetString());
        Assert.Equal("system", SsfInitiatingEntity.System.Value());
    }

    [Fact]
    public void StreamEventsHaveWhatTheSpecificationGivesThem()
    {
        SsfStreamEvent verification = SsfStreamEvent.Verification("state-1");
        Assert.True(verification.IsVerification);
        Assert.Equal("state-1", verification.State);
        Assert.Equal("{\"state\":\"state-1\"}", verification.Payload.GetRawText());
        // a verification nobody asked for has no state
        Assert.True(SsfStreamEvent.Verification(null).Payload.IsEmptyObject());

        SsfStreamEvent updated = SsfStreamEvent.Updated("paused", "maintenance");
        Assert.True(updated.IsUpdated);
        Assert.Equal(SsfEventTypes.SsfStreamUpdated, updated.EventType);
        Assert.Equal("paused", updated.Status);
        Assert.Equal("maintenance", updated.Reason);
        Assert.Equal("{\"status\":\"enabled\"}", SsfStreamEvent.Updated("enabled", null).Payload.GetRawText());
        Assert.Equal(SsfStreamEvent.Updated("paused", "maintenance"), updated);
    }

    [Fact]
    public void EventsOfASetAreReadByFamilyOrAllOfThem()
    {
        JsonElement events = Json(new JsonObject
        {
            [SsfEventTypes.SsfStreamVerification] = new JsonObject { ["state"] = "state-1" },
            [Custom] = new JsonObject { ["door"] = "front" },
            [SsfEventTypes.CaepSessionRevoked] = "not an object",
        });
        SsfEventToken token = new("jti-1", "https://transmitter.example", DateTimeOffset.UtcNow, [],
            events.EnumerateObject().Select(e => new KeyValuePair<string, JsonElement>(e.Name, e.Value)), null, null, SsfJson.EmptyObject);

        Assert.Equal("state-1", Assert.Single(SsfStreamEvent.In(token)).State);
        IReadOnlyList<SsfGenericEvent> all = SsfGenericEvent.In(token);
        Assert.Equal([SsfEventTypes.SsfStreamVerification, Custom, SsfEventTypes.CaepSessionRevoked], all.Select(e => e.EventType));
        // members that are no object are no members
        Assert.True(all[2].Payload.IsEmptyObject());
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfGenericEvent.Of("CaepSessionRevoked", null).EventType);
    }

    [Fact]
    public void AddingALanguageKeepsTheReasonsOfTheCallerUnchanged()
    {
        System.Text.Json.Nodes.JsonObject original = new() { ["en"] = "Hello" };
        System.Text.Json.Nodes.JsonObject given = new() { ["en"] = "Done" };
        SsfGenericEvent built = SsfGenericEvent.CreateBuilder("urn:example:localized")
            .Member("reason_user", original)
            .Members(new System.Text.Json.Nodes.JsonObject { ["reason_admin"] = given })
            .ReasonUser("fr", "Bonjour")
            .ReasonAdmin("fr", "Fini")
            .Build();
        Assert.Equal("""{"en":"Hello"}""", original.ToJsonString());
        Assert.Equal("""{"en":"Done"}""", given.ToJsonString());
        // and is still the caller's to use elsewhere
        Assert.Null(original.Parent);
        Assert.Equal("""{"reason_user":{"en":"Hello","fr":"Bonjour"},"reason_admin":{"en":"Done","fr":"Fini"}}""", built.Payload.GetRawText());
    }

    [Fact]
    public void EventWithoutAModelIsBuiltMemberByMember()
    {
        SsfGenericEvent built = SsfGenericEvent.CreateBuilder("urn:example:built:thing-happened")
            .EventTimestamp(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_999L))
            .InitiatingEntity(SsfInitiatingEntity.Policy)
            .ReasonAdmin("en", "Because")
            .ReasonAdmin("de", "Darum")
            .ReasonUser("en", "Sorry")
            .Member("credential_type", "wit")
            .Member("gone", "x")
            .Member("gone", null)
            .Members(new System.Text.Json.Nodes.JsonObject { ["severity"] = "high", ["count"] = 2 })
            .Build();
        Assert.Equal("urn:example:built:thing-happened", built.EventType);
        // in seconds, as CAEP 1.0, section 2 has it
        Assert.Equal("""{"event_timestamp":1700000000,"initiating_entity":"policy","reason_admin":{"en":"Because","de":"Darum"},"reason_user":{"en":"Sorry"},"credential_type":"wit","severity":"high","count":2}""",
            built.Payload.GetRawText());
        Assert.Equal(SsfInitiatingEntity.Policy, built.Initiator());
        // by an alias as well, and without a member it is an event without members
        SsfEventTypes.RegisterAlias("BuiltThingHappened", "urn:example:built:thing-happened");
        SsfGenericEvent empty = SsfGenericEvent.CreateBuilder("BuiltThingHappened").InitiatingEntity(null).Build();
        Assert.Equal("urn:example:built:thing-happened", empty.EventType);
        Assert.Equal("{}", empty.Payload.GetRawText());
        Assert.Throws<ArgumentException>(() => SsfGenericEvent.CreateBuilder(" "));
        Assert.Throws<ArgumentException>(() => SsfGenericEvent.CreateBuilder("urn:x:y").ReasonUser("", "why"));
    }
}
