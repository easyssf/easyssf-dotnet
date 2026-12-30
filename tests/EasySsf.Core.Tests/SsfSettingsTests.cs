using EasySsf.Core.Event;

namespace EasySsf.Core.Tests;

/// <summary>
/// What an application settles once for its receiver and its transmitter.
/// </summary>
public sealed class SsfSettingsTests
{
    [Fact]
    public void SettingThatIsRefusedIsNamedWithItsEntry()
    {
        SsfSettingsException ex = Assert.Throws<SsfSettingsException>(() => new SsfSettings(
            [new("settings-one", "https://settings-one.example/events/"), new("caep", "https://settings.example/caep/")]).Apply());
        Assert.Equal(SsfSetting.EventFamily, ex.Setting);
        Assert.Equal("caep", ex.Name);
        Assert.Equal("https://settings.example/caep/", ex.Value);
        Assert.Contains("CAEP", ex.Message);
        // the message is the one of the library, without the name of a parameter of its own
        Assert.DoesNotContain("Parameter", ex.Message);
        // what came before it stays registered
        Assert.NotNull(SsfEventFamily.Named("settings-one"));

        ex = Assert.Throws<SsfSettingsException>(() => new SsfSettings(null, [new("CaepSessionRevoked", "https://settings.example/other")]).Apply());
        Assert.Equal(SsfSetting.EventAlias, ex.Setting);
        Assert.Equal("CaepSessionRevoked", ex.Name);
        Assert.Equal("https://settings.example/other", ex.Value);
        // an alias under the name of a family of the same settings
        ex = Assert.Throws<SsfSettingsException>(() => new SsfSettings([new("settings-two", "urn:settings-two:")], [new("Settings-Two", "urn:settings-two:x")]).Apply());
        Assert.Equal(SsfSetting.EventAlias, ex.Setting);
    }

    [Fact]
    public void EventTypeOfAFamilyThatIsRefusedIsNamedWithItsFamily()
    {
        // its event type "disabled" would be RiscAccountDisabled, which RISC has
        SsfSettings taken = new([new("risc-account", "urn:settings:risc-account:")], null, [new("risc-account", ["disabled"])]);
        SsfSettingsException refused = Assert.Throws<SsfSettingsException>(taken.Apply);
        Assert.Equal((SsfSetting.EventFamily, "risc-account", "disabled"), (refused.Setting, refused.Name, refused.Value));
        Assert.Contains("RiscAccountDisabled", refused.Message);
        Assert.Equal(SsfEventTypes.RiscAccountDisabled, SsfEventTypes.Resolve("RiscAccountDisabled"));
        SsfSettings unknown = new(null, null, [new("settings-nobody-registered", ["thing"])]);
        SsfSettingsException ex = Assert.Throws<SsfSettingsException>(unknown.Apply);
        Assert.Equal((SsfSetting.EventFamily, "settings-nobody-registered"), (ex.Setting, ex.Name));
        SsfSettings other = new([new("settings-other-space", "urn:settings:other-space:")], null,
            [new("settings-other-space", ["urn:somewhere:else:thing"])]);
        ex = Assert.Throws<SsfSettingsException>(other.Apply);
        Assert.Equal((SsfSetting.EventFamily, "settings-other-space", "urn:somewhere:else:thing"), (ex.Setting, ex.Name, ex.Value));
    }

    [Fact]
    public void FamilyIsRegisteredWithItsEventTypesAndTheirAliases()
    {
        SsfSettings settings = new([new("settings-fleet", "urn:settings:fleet:")], null, [new("settings-fleet", ["parked", "moved"])]);
        Assert.Equal(["parked", "moved"], Assert.Single(settings.EventTypes).Value);
        settings.Apply();
        settings.Apply();
        Assert.Equal("urn:settings:fleet:parked", SsfEventTypes.Resolve("SettingsFleetParked"));
        Assert.Equal(["urn:settings:fleet:moved", "urn:settings:fleet:parked"], SsfEventTypes.ResolveAll(["settings-fleet"]));
    }

    [Fact]
    public void FamiliesAndAliasesAreRegisteredAndApplyingThemTwiceIsApplyingThemOnce()
    {
        SsfSettings settings = new(
            [new("settings-acme", "https://settings-acme.example/events/")],
            [new("SettingsAcmeLogin", "https://settings-acme.example/events/login")]);
        Assert.Equal("settings-acme", Assert.Single(settings.EventFamilies).Key);
        settings.Apply();
        // by the receiver and by the transmitter of one application for instance
        settings.Apply();
        SsfEventFamily acme = SsfEventFamily.Named("Settings-ACME")!;
        Assert.Equal("https://settings-acme.example/events/login", SsfEventTypes.Resolve("SettingsAcmeLogin"));
        Assert.Same(acme, SsfEventTypes.FamilyOf("SettingsAcmeLogin"));
        Assert.Equal(["https://settings-acme.example/events/login"], SsfEventTypes.EventTypes(acme));
        // nothing is nothing
        new SsfSettings().Apply();
        Assert.Empty(new SsfSettings().EventAliases);
    }
}
