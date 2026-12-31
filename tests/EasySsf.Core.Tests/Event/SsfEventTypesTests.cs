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
        Assert.Equal(SsfEventFamily.Caep, SsfEventTypes.FamilyOf(SsfEventFamily.Caep.Namespace + "something-new"));
        Assert.True(SsfEventTypes.IsCaepEvent(SsfEventFamily.Caep.Namespace + "something-new"));
        // a profile that is a draft is of no family until the application registers one
        Assert.Null(SsfEventTypes.FamilyOf("https://schemas.openid.example/draft/event-type/thing"));
        // and what is of no specification
        Assert.Null(SsfEventTypes.FamilyOf("https://vendor.example/events/thing"));
        Assert.Null(SsfEventTypes.FamilyOf("NoSuchAlias"));
        Assert.Null(SsfEventTypes.FamilyOf(null));
        Assert.False(SsfEventTypes.IsRiscEvent(null));
        Assert.Same(SsfEventFamily.Caep, SsfEventFamily.Named("caep"));
        Assert.Null(SsfEventFamily.Named("nothing"));
        Assert.Null(SsfEventFamily.Named(null));
        Assert.Null(SsfEventFamily.Of(null));
    }

    // ---- families an application registers

    [Fact]
    public void FamilyThatWouldTakeTheNameOrTheNamespaceOfAnotherIsRefused()
    {
        SsfEventFamily.Register("vendor-one", "https://vendor-one.example/events/");
        ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("vendor-one", "https://elsewhere.example/events/"));
        Assert.Contains("vendor-one", ex.Message);
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("vendor-two", "https://vendor-one.example/events/"));
        // one of a specification among them
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("caep", "https://vendor.example/caep/"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("mine", SsfEventFamily.Caep.Namespace));
        // a namespace is the start of whole event types: an absolute URI that ends with / or :
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("open", "https://vendor.example/events"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("relative", "events/"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("two words", "urn:x:"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register(" ", "urn:x:"));
        Assert.Null(SsfEventFamily.Named("vendor-two"));
        Assert.Null(SsfEventFamily.Named("mine"));
    }

    [Fact]
    public void FamilyIsNotNamedLikeAUri()
    {
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register(SsfEventTypes.CaepSessionRevoked, "urn:example:other:"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("urn:x", "urn:example:x:"));
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("a/b", "urn:example:ab:"));
    }

    /// <summary>
    /// Where a configuration names a family or an event type, in the age a SET may have for
    /// instance, the name has to tell which it is.
    /// </summary>
    [Fact]
    public void NameIsAFamilyOrAnAliasAndNeverBoth()
    {
        // an alias is found whatever its case is, so a family of that name in any case would take its place
        ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("caepsessionrevoked", "urn:example:unrelated:"));
        Assert.Contains("alias", ex.Message);
        Assert.Null(SsfEventFamily.Named("CaepSessionRevoked"));
        SsfEventTypes.RegisterAlias("AcmeTaken", "https://taken.example/events/taken");
        Assert.Throws<ArgumentException>(() => SsfEventFamily.Register("ACMETAKEN", "https://taken.example/other/"));

        SsfEventFamily.Register("acme-first", "https://first.example/events/");
        ex = Assert.Throws<ArgumentException>(() => SsfEventTypes.RegisterAlias("Acme-First", "https://first.example/events/one"));
        Assert.Contains("event family", ex.Message);
        Assert.Throws<ArgumentException>(() => SsfEventTypes.RegisterAlias("caep", "https://first.example/events/two"));
        Assert.False(SsfEventTypes.IsAlias("Acme-First"));
    }

    /// <summary>
    /// A family and an alias are found by one comparison, so that the two agree on which names are
    /// the same also for letters whose case is not that of Latin ones. In .NET the dotted capital
    /// I (U+0130) is another letter than i for it, in Java it is the same: either way a name is one
    /// of the two.
    /// </summary>
    [Fact]
    public void FamilyAndAliasAgreeOnWhichNamesAreTheSame()
    {
        SsfEventFamily risk = SsfEventFamily.Register("risk", "urn:family:risk:");
        Assert.False("R\u0130SK".Equals("risk", StringComparison.OrdinalIgnoreCase));
        Assert.Null(SsfEventFamily.Named("R\u0130SK"));
        // another name, so it can be an alias, and is found as one and not as the family
        SsfEventTypes.RegisterAlias("R\u0130SK", "urn:vendor:incident");
        Assert.Equal("urn:vendor:incident", SsfEventTypes.ResolveName("R\u0130SK"));
        Assert.Same(risk, SsfEventFamily.Named("RISK"));
        Assert.Null(SsfEventTypes.ResolveName("RISK"));
    }

    [Fact]
    public void FamilyOfAnApplicationIsRegisteredAndFoundLikeTheOnesOfTheSpecifications()
    {
        // the Workload Identity Shared Events profile is a draft: its namespace may change, so it is no constant
        const string wiseNamespace = "https://schemas.openid.net/secevent/wise/event-type/";
        SsfEventFamily wise = SsfEventFamily.Register("wise", wiseNamespace);
        Assert.Equal("wise", wise.Name);
        Assert.Equal("wise", wise.ToString());
        Assert.Equal(wiseNamespace, wise.Namespace);
        Assert.False(wise.IsBuiltIn);
        Assert.True(SsfEventFamily.Caep.IsBuiltIn);
        // registered again with the same namespace: the same family
        Assert.Same(wise, SsfEventFamily.Register("wise", wiseNamespace));
        Assert.Same(wise, SsfEventFamily.Named("WISE"));
        Assert.Equal([SsfEventFamily.Ssf, SsfEventFamily.Caep, SsfEventFamily.Risc, SsfEventFamily.Scim], SsfEventFamily.Values.Take(4));
        Assert.Contains(wise, SsfEventFamily.Values);
        Assert.Contains("caep", SsfEventFamily.Names);
        Assert.Contains("wise", SsfEventFamily.Names);

        Assert.Same(wise, SsfEventTypes.FamilyOf(wiseNamespace + "credential-revoked"));
        // its event types are the ones an alias was registered for
        Assert.Empty(SsfEventTypes.EventTypes(wise));
        SsfEventTypes.RegisterAlias("WiseCredentialRevoked", wiseNamespace + "credential-revoked");
        Assert.Equal([wiseNamespace + "credential-revoked"], SsfEventTypes.EventTypes(wise));
        // and none a transmitter supports unless it says so
        Assert.DoesNotContain(wiseNamespace + "credential-revoked", SsfEventTypes.EventTypes());
    }

    /// <summary>
    /// Lower case is not the same name for every letter. In Java that is the dotted capital I
    /// (U+0130); .NET leaves that one as it is and has the Kelvin sign (U+212A) instead, whose
    /// lower case is k, which is not found as the sign.
    /// </summary>
    [Fact]
    public void NamesOfTheFamiliesAreOnesTheyAreFoundBy()
    {
        SsfEventFamily kelvin = SsfEventFamily.Register("\u212AELVIN", "urn:family:kelvin:");
        Assert.Equal("kelvin", "\u212AELVIN".ToLowerInvariant());
        Assert.Null(SsfEventFamily.Named("kelvin"));
        // and the dotted capital I, whose lower case is a name of its family here
        SsfEventFamily dotted = SsfEventFamily.Register("D\u0130SK", "urn:family:disk:");
        Assert.Same(dotted, SsfEventFamily.Named("D\u0130SK".ToLowerInvariant()));

        IReadOnlyList<string> names = SsfEventFamily.Names;
        Assert.Contains("caep", names);
        Assert.Contains("ssf", names);
        // as it was registered, where lower case is no name it is found by
        Assert.Contains("\u212AELVIN", names);
        Assert.DoesNotContain("kelvin", names);
        Assert.Contains("d\u0130sk", names);
        Assert.All(names, name => Assert.NotNull(SsfEventFamily.Named(name)));
        Assert.Same(kelvin, SsfEventFamily.Named("\u212AELVIN"));
    }

    [Fact]
    public void EventTypeIsOfTheFamilyWithTheLongerNamespace()
    {
        SsfEventFamily outer = SsfEventFamily.Register("nested-outer", "https://nested.example/events/");
        SsfEventFamily inner = SsfEventFamily.Register("nested-inner", "https://nested.example/events/billing/");
        Assert.Same(inner, SsfEventFamily.Of("https://nested.example/events/billing/paid"));
        Assert.Same(outer, SsfEventFamily.Of("https://nested.example/events/other"));
    }

    // ---- the event types of a family

    [Fact]
    public void EventTypeThatIsNoneOfAFamilyIsNotRegisteredForIt()
    {
        SsfEventFamily family = SsfEventFamily.Register("fleet-refusing", "https://events.fleet-refusing.example/v1/");
        // an event type of another namespace is none of this family
        ArgumentException ex = Assert.Throws<ArgumentException>(() => family.RegisterEventTypes("https://events.other.example/v1/vehicle-parked"));
        Assert.Contains("fleet-refusing", ex.Message);
        Assert.Throws<ArgumentException>(() => family.RegisterEventTypes("urn:other:vehicle-parked"));
        Assert.Throws<ArgumentException>(() => family.RegisterEventTypes("/"));
        Assert.Throws<ArgumentException>(() => family.RegisterEventTypes("with space"));
        Assert.Throws<ArgumentException>(() => family.RegisterEventTypes(" "));
        Assert.Throws<ArgumentException>(() => family.EventType(""));
        Assert.Empty(SsfEventTypes.EventTypes(family));
        // an alias another event type has is not taken from it: "revoked" of a family caep-session would be CaepSessionRevoked
        SsfEventFamily taking = SsfEventFamily.Register("caep-session", "urn:refusing:caep-session:");
        Assert.Contains("CaepSessionRevoked", Assert.Throws<ArgumentException>(() => taking.RegisterEventTypes("revoked")).Message);
        Assert.Equal(SsfEventTypes.CaepSessionRevoked, SsfEventTypes.Resolve("CaepSessionRevoked"));
    }

    [Fact]
    public void MalformedEventTypeIsRefusedBeforeItsAliasIsRegistered()
    {
        SsfEventFamily family = SsfEventFamily.Register("bad-uri-demo", "https://events.example.org/bad-uri-demo/");
        Assert.Throws<ArgumentException>(() => family.RegisterEventTypes("broken%zz"));
        Assert.Equal("BadUriDemoBrokenZz", SsfEventTypes.Resolve("BadUriDemoBrokenZz"));
        Assert.Empty(SsfEventTypes.EventTypes(family));
        Assert.Throws<ArgumentException>(() => family.EventType("half%2"));
        Assert.Equal(family.Namespace + "value%20changed", family.EventType("value%20changed"));
    }

    [Fact]
    public void FamilyAliasesResolveBackToTheBuiltInEventTypes()
    {
        // some aliases spell out more than the URI: SsfStreamVerification for .../ssf/event-type/verification
        Assert.Equal("SsfStreamVerification", SsfEventFamily.Ssf.AliasOf("verification"));
        foreach (SsfEventFamily family in SsfEventFamily.Values.Where(family => family.IsBuiltIn))
        {
            Assert.NotEmpty(SsfEventTypes.EventTypes(family));
            foreach (string uri in SsfEventTypes.EventTypes(family))
            {
                Assert.Equal(uri, SsfEventTypes.Resolve(family.AliasOf(uri)));
            }
        }
    }

    [Fact]
    public void EventTypesOfAFamilyGetTheAliasesTheOnesOfTheSpecificationsHave()
    {
        // as the built-in ones are named
        Assert.Equal("CaepSessionRevoked", SsfEventFamily.Caep.AliasOf("session-revoked"));
        Assert.Equal("ScimProvCreateFull", SsfEventFamily.Scim.AliasOf("prov:create:full"));
        Assert.Equal(SsfEventTypes.RiscAccountDisabled, SsfEventTypes.Resolve(SsfEventFamily.Risc.AliasOf("account-disabled")));

        SsfEventFamily family = SsfEventFamily.Register("fleet-ops", "https://events.fleet.example/v1/").RegisterEventTypes("vehicle-parked", "vehicle:moved");
        Assert.Equal("https://events.fleet.example/v1/vehicle-parked", family.EventType("vehicle-parked"));
        Assert.Equal("FleetOpsVehicleParked", family.AliasOf("vehicle-parked"));
        Assert.Equal("https://events.fleet.example/v1/vehicle-parked", SsfEventTypes.Resolve("FleetOpsVehicleParked"));
        Assert.Equal("https://events.fleet.example/v1/vehicle:moved", SsfEventTypes.Resolve("FleetOpsVehicleMoved"));
        Assert.Equal(["https://events.fleet.example/v1/vehicle-parked", "https://events.fleet.example/v1/vehicle:moved"], SsfEventTypes.EventTypes(family));
        // once more is the same, also with the separator in front and as the whole URI
        family.RegisterEventTypes("vehicle-parked", "/vehicle-parked", "https://events.fleet.example/v1/vehicle-parked");
        Assert.Equal("https://events.fleet.example/v1/vehicle-parked", family.EventType("/vehicle-parked"));
        Assert.Equal("FleetOpsVehicleParked", family.AliasOf("https://events.fleet.example/v1/vehicle-parked"));
        Assert.Equal(2, SsfEventTypes.EventTypes(family).Count);
    }

    [Fact]
    public void NameOfAFamilyStandsForItsEventTypesWhereSeveralAreListed()
    {
        SsfEventFamily family = SsfEventFamily.Register("listed", "urn:example:listed:").RegisterEventTypes("one", "two");
        // a family nobody named event types of would be a list of nothing
        SsfEventFamily.Register("listed-empty", "urn:example:listed-empty:");
        Assert.Contains("listed-empty", Assert.Throws<ArgumentException>(() => SsfEventTypes.ResolveAll(["listed-empty"])).Message);

        Assert.Equal([SsfEventTypes.CaepSessionRevoked, "urn:example:listed:one", "urn:example:listed:two", "urn:other:thing"],
            SsfEventTypes.ResolveAll(["CaepSessionRevoked", "LISTED", "urn:other:thing", "ListedOne"]));
        // a family of a specification is the event types easyssf has a constant for
        Assert.Equal(SsfEventTypes.EventTypes(SsfEventFamily.Caep), SsfEventTypes.ResolveAll(["caep"]));
        Assert.Empty(SsfEventTypes.ResolveAll([]));
        Assert.Equal("listed", family.Name);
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

    /// <summary>
    /// Where event types are listed by the application, a name that is none is refused: a
    /// misspelled alias is no event type to ask a transmitter for, or to publish in the metadata
    /// of one.
    /// </summary>
    [Fact]
    public void NameThatIsNoEventTypeIsRefusedWhereEventTypesAreListed()
    {
        foreach (string name in new[] { "CaepSesionRevoked", "session-revoked", "Caep Session Revoked", "", " " })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfEventTypes.ResolveAll(["CaepSessionRevoked", name]));
            Assert.Contains("is no event type", ex.Message);
        }
        // an alias in any case, a URI of the application and a family are what they were
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, "https://events.example/own", "urn:example:own"],
            SsfEventTypes.ResolveAll(["caepsessionrevoked", "https://events.example/own", "urn:example:own"]));
        Assert.NotEmpty(SsfEventTypes.ResolveAll(["risc"]));
    }

    /// <summary>
    /// RFC 8417, section 2.2: an event type is a URI. A text with a colon is not one yet.
    /// </summary>
    [Fact]
    public void AliasIsRegisteredForAnAbsoluteUriOnly()
    {
        Assert.Throws<ArgumentException>(() => SsfEventTypes.RegisterAlias("FleetVehicleStoppedCheck", "https://events.example/vehicle stopped"));
        Assert.Throws<ArgumentException>(() => SsfEventTypes.RegisterAlias("FleetVehicleStoppedCheck", "no uri: at all"));
        Assert.Throws<ArgumentException>(() => SsfEventTypes.ResolveAll(["fleetvehiclestoppedcheck"]));
    }
}
