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
