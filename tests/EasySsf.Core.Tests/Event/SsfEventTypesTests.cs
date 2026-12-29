using EasySsf.Core.Event;

namespace EasySsf.Core.Tests.Event;

public class SsfEventTypesTests
{
    private const string AcmeLogin = "https://events.acme.example/login";

    [Fact]
    public void ResolvesBuiltInAliasesAndPassesUrisThrough()
    {
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.Resolve("CaepSessionRevoked"));
        Assert.Equal(AcmeLogin, SsfEventTypes.Resolve(AcmeLogin));
        Assert.Equal("CaepSessionRevoked", SsfEventTypes.AliasOf(SsfEventTypes.CaepSessionRevoked));
        Assert.Equal(AcmeLogin, SsfEventTypes.AliasOf(AcmeLogin));
        Assert.True(SsfEventTypes.IsAlias("CaepSessionRevoked"));
        Assert.False(SsfEventTypes.IsAlias(AcmeLogin));
        Assert.False(SsfEventTypes.IsAlias(null));
    }

    [Fact]
    public void ScimEventTypesAreUrnsWithAliases()
    {
        Assert.Equal("urn:ietf:params:scim:event:prov:create:full", SsfEventTypes.Resolve("ScimProvCreateFull"));
        Assert.Equal("ScimProvDeactivate", SsfEventTypes.AliasOf(SsfEventTypes.ScimProvDeactivate));
        Assert.Equal("ScimMiscAsyncResponse", SsfEventTypes.AliasOf(SsfEventTypes.ScimMiscAsyncResponse));
        Assert.Equal(SsfEventTypes.ScimFeedRemove, SsfEventTypes.Aliases()["ScimFeedRemove"]);
    }

    [Fact]
    public void KnowsTheCaepAndRiscNamespaces()
    {
        Assert.True(SsfEventTypes.IsCaepEvent("CaepSessionRevoked"));
        Assert.True(SsfEventTypes.IsCaepEvent("https://schemas.openid.net/secevent/caep/event-type/future-event"));
        Assert.False(SsfEventTypes.IsCaepEvent(SsfEventTypes.RiscAccountDisabled));
        Assert.True(SsfEventTypes.IsRiscEvent("RiscSessionsRevoked"));
        Assert.False(SsfEventTypes.IsRiscEvent("ScimProvDelete"));
        Assert.False(SsfEventTypes.IsRiscEvent(null));
    }

    [Fact]
    public void RegisteredAliasResolvesLikeABuiltInOne()
    {
        SsfEventTypes.RegisterAlias("AcmeLogin", AcmeLogin);
        Assert.Equal(AcmeLogin, SsfEventTypes.Resolve("AcmeLogin"));
        Assert.Equal("AcmeLogin", SsfEventTypes.AliasOf(AcmeLogin));
        IReadOnlyDictionary<string, string> aliases = SsfEventTypes.Aliases();
        Assert.Equal(AcmeLogin, aliases["AcmeLogin"]);
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, aliases["CaepSessionRevoked"]);
        // registering the same mapping again is fine
        SsfEventTypes.RegisterAlias("AcmeLogin", AcmeLogin);
    }

    [Fact]
    public void AliasCannotBeMappedToAnotherUri()
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(
            () => SsfEventTypes.RegisterAlias("CaepSessionRevoked", AcmeLogin));
        Assert.Contains("already mapped", ex.Message);
        SsfEventTypes.RegisterAlias("AcmeLogout", "https://events.acme.example/logout");
        ex = Assert.Throws<ArgumentException>(
            () => SsfEventTypes.RegisterAlias("AcmeLogout", "https://events.acme.example/other"));
        Assert.Contains("already mapped", ex.Message);
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.Resolve("CaepSessionRevoked"));
    }

    [Fact]
    public void UriMayHaveSeveralAliasesAndKeepsTheFirstForDisplay()
    {
        SsfEventTypes.RegisterAlias("SessionRevoked", SsfEventTypes.CaepSessionRevoked);
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.Resolve("SessionRevoked"));
        Assert.Equal("CaepSessionRevoked", SsfEventTypes.AliasOf(SsfEventTypes.CaepSessionRevoked));
    }

    [Theory]
    [InlineData("", AcmeLogin)]
    [InlineData("urn:x", AcmeLogin)]
    [InlineData("a/b", AcmeLogin)]
    [InlineData(" Acme", AcmeLogin)]
    [InlineData("Acme", "login")]
    [InlineData("Acme", null)]
    public void RejectsMalformedAliasesAndUris(string alias, string? uri)
    {
        Assert.Throws<ArgumentException>(() => SsfEventTypes.RegisterAlias(alias, uri!));
    }

    [Fact]
    public void NameOfAConfigurationThatIsNoEventTypeIsToldFromOne()
    {
        Assert.Null(SsfEventTypes.ResolveName("CaepSessionRevokd"));
        Assert.Null(SsfEventTypes.ResolveName("not a uri"));
        Assert.Null(SsfEventTypes.ResolveName("/tmp/events"));
        Assert.Null(SsfEventTypes.ResolveName("caep"));
        Assert.Null(SsfEventTypes.ResolveName(null));
    }

    [Fact]
    public void NameOfAConfigurationIsFoundWhateverItsCaseIs()
    {
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.ResolveName("CaepSessionRevoked"));
        // as an environment variable has it
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.ResolveName("CAEPSESSIONREVOKED"));
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.ResolveName("caepsessionrevoked"));
        Assert.Equal("https://vendor.example/events/other", SsfEventTypes.ResolveName("https://vendor.example/events/other"));
        Assert.Equal(SsfEventTypes.ScimProvDelete, SsfEventTypes.ResolveName(SsfEventTypes.ScimProvDelete));
        // two aliases that differ by their case only name two event types: neither
        SsfEventTypes.RegisterAlias("VendorCaseOne", "https://vendor.example/events/case-one");
        SsfEventTypes.RegisterAlias("vendorcaseone", "https://vendor.example/events/case-two");
        Assert.Null(SsfEventTypes.ResolveName("VENDORCASEONE"));
        Assert.Equal("https://vendor.example/events/case-one", SsfEventTypes.ResolveName("VendorCaseOne"));
    }

    [Fact]
    public void EventTypeIsOfTheFamilyWhoseNamespaceItIsIn()
    {
        Assert.Equal(SsfEventFamily.Caep, SsfEventTypes.FamilyOf("CaepSessionRevoked"));
        Assert.Equal(SsfEventFamily.Risc, SsfEventTypes.FamilyOf(SsfEventTypes.RiscAccountDisabled));
        Assert.Equal(SsfEventFamily.Scim, SsfEventTypes.FamilyOf("ScimProvDeactivate"));
        Assert.Equal(SsfEventFamily.Ssf, SsfEventTypes.FamilyOf(SsfEventTypes.SsfStreamVerification));
        // a later event of a specification, before there is a constant for it
        Assert.Equal(SsfEventFamily.Caep, SsfEventTypes.FamilyOf(SsfEventFamily.Caep.Namespace() + "something-new"));
        Assert.True(SsfEventTypes.IsCaepEvent(SsfEventFamily.Caep.Namespace() + "something-new"));
        // a profile that is a draft: its family is known, its event types are the application's to name
        string wise = "https://schemas.openid.net/secevent/wise/event-type/credential-revoked";
        Assert.Equal(SsfEventFamily.Wise, SsfEventTypes.FamilyOf(wise));
        Assert.Empty(SsfEventTypes.EventTypes(SsfEventFamily.Wise));
        Assert.DoesNotContain(SsfEventTypes.EventTypes(), eventType => SsfEventFamilies.Of(eventType) == SsfEventFamily.Wise);
        // and what is of no specification
        Assert.Null(SsfEventTypes.FamilyOf("https://vendor.example/events/thing"));
        Assert.Null(SsfEventTypes.FamilyOf("NoSuchAlias"));
        Assert.Null(SsfEventTypes.FamilyOf(null));
        Assert.False(SsfEventTypes.IsRiscEvent(null));
        Assert.Equal(SsfEventFamily.Wise, SsfEventFamilies.Named("wise"));
        Assert.Null(SsfEventFamilies.Named("nothing"));
    }

    [Fact]
    public void EventTypesAreListedByFamilyInTheOrderOfTheirSpecifications()
    {
        Assert.Equal([SsfEventTypes.SsfStreamVerification, SsfEventTypes.SsfStreamUpdated], SsfEventTypes.EventTypes(SsfEventFamily.Ssf));
        IReadOnlyList<string> caep = SsfEventTypes.EventTypes(SsfEventFamily.Caep);
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.CaepTokenClaimsChange], caep.Take(2));
        Assert.All(caep, eventType => Assert.True(SsfEventTypes.IsCaepEvent(eventType)));
        Assert.Equal(8, caep.Count);
        Assert.All(SsfEventTypes.EventTypes(SsfEventFamily.Risc), eventType => Assert.True(SsfEventTypes.IsRiscEvent(eventType)));
        Assert.Contains(SsfEventTypes.RiscAccountDisabled, SsfEventTypes.EventTypes(SsfEventFamily.Risc));
        Assert.Contains(SsfEventTypes.ScimProvDeactivate, SsfEventTypes.EventTypes(SsfEventFamily.Scim));
    }

    [Fact]
    public void WhatAStreamCanDeliverIsWithoutTheEventsAboutTheStreamAndWithoutAliasesOfTheApplication()
    {
        SsfEventTypes.RegisterAlias("VendorThingHappened", "https://vendor.example/events/thing-happened");
        IReadOnlyList<string> all = SsfEventTypes.EventTypes();
        Assert.DoesNotContain(SsfEventTypes.SsfStreamVerification, all);
        Assert.DoesNotContain(SsfEventTypes.SsfStreamUpdated, all);
        Assert.DoesNotContain("https://vendor.example/events/thing-happened", all);
        // family by family
        Assert.Equal([.. SsfEventTypes.EventTypes(SsfEventFamily.Caep), .. SsfEventTypes.EventTypes(SsfEventFamily.Risc),
            .. SsfEventTypes.EventTypes(SsfEventFamily.Scim)], all);
        // the alias is there to be named all the same
        Assert.Equal("https://vendor.example/events/thing-happened", SsfEventTypes.Resolve("VendorThingHappened"));
    }
}
