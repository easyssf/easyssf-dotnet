using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Receiver.Set;
using EasySsf.Testing;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EasySsf.Receiver.Hosting.Tests;

/// <summary>
/// <c>EasySsf:EventFamilies</c> and <c>EasySsf:EventAliases</c>: what an application settles once
/// for its receiver and its transmitter.
/// </summary>
public sealed class SsfSharedOptionsTests : IDisposable
{
    private readonly TestTransmitter _transmitter = new();

    public void Dispose()
    {
        _transmitter.Dispose();
    }

    private ServiceProvider Services(params (string Key, string? Value)[] settings)
    {
        IConfiguration configuration = ReceiverServices.Configuration(ReceiverServices.Settings(_transmitter, settings));
        ServiceCollection services = new();
        services.AddLogging();
        // as a host has it: the shared settings are read from the configuration of the application
        services.AddSingleton(configuration);
        services.AddSsfReceiver(configuration.GetSection(SsfReceiverDefaults.ConfigurationSection));
        services.UseTransmitters(_transmitter);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void FamilyOrAliasTheLibraryRefusesFailsWithItsSetting()
    {
        using (ServiceProvider provider = Services(("EasySsf:EventFamilies:caep", "https://shared.example/caep/")))
        {
            SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(
                () => provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value);
            Assert.Equal("EasySsf:EventFamilies:caep", ex.Key);
            Assert.Equal("https://shared.example/caep/", ex.Value);
        }
        using (ServiceProvider provider = Services(("EasySsf:EventAliases:CaepSessionRevoked", "https://shared.example/other")))
        {
            SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(
                () => provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value);
            Assert.Equal("EasySsf:EventAliases:CaepSessionRevoked", ex.Key);
        }
        // a family that is not registered is no name for an age limit
        using (ServiceProvider provider = Services(("EasySsf:Receiver:SetValidation:EventMaxAge:shared-unknown", "00:05:00")))
        {
            Assert.Contains("EasySsf:Receiver:SetValidation:EventMaxAge:shared-unknown",
                Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value).Message);
        }
    }

    [Fact]
    public void FamiliesAndAliasesOfTheApplicationAreRegisteredBeforeTheOptionsAreLookedAt()
    {
        using ServiceProvider provider = Services(
            ("EasySsf:EventFamilies:shared-acme", "https://shared-acme.example/events/"),
            ("EasySsf:EventAliases:SharedAcmeLogin", "https://shared-acme.example/events/login"),
            // which the settings of the receiver name: a family for an age limit, an alias for an action
            ("EasySsf:Receiver:SetValidation:EventMaxAge:SHARED-ACME", "00:05:00"),
            ("EasySsf:Receiver:EventActions:SharedAcmeLogin", "log"),
            // the place the aliases of the receiver had, which still works
            ("EasySsf:Receiver:EventAliases:SharedOldLogin", "https://shared-acme.example/events/old-login"));
        SsfReceiverOptions options = provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value;
        SsfEventFamily acme = SsfEventFamily.Named("shared-acme")!;
        Assert.Equal("https://shared-acme.example/events/", acme.Namespace);
        Assert.Same(acme, SsfEventTypes.FamilyOf("SharedAcmeLogin"));
        Assert.Equal("log", options.ResolvedEventActions()["https://shared-acme.example/events/login"]);
        SsfSetMaxAgePolicy maxAge = SsfTransmitterFactory.ConfiguredMaxAge("default", options.SetValidation)!;
        Assert.Equal(TimeSpan.FromMinutes(5), maxAge.MaxAgeOf("SharedAcmeLogin"));
        Assert.Null(maxAge.MaxAgeOf("CaepSessionRevoked"));

        provider.GetRequiredService<SsfSetProcessor>();
        Assert.Equal("https://shared-acme.example/events/old-login", SsfEventTypes.Resolve("SharedOldLogin"));
        SsfOptions shared = provider.GetRequiredService<IOptions<SsfOptions>>().Value;
        Assert.Equal(["shared-acme"], shared.EventFamilies.Keys);
        Assert.Equal(["SharedAcmeLogin"], shared.ToSettings().EventAliases.Select(alias => alias.Key));
    }

    [Fact]
    public void StreamAsksForAllEventTypesOfAFamilyByItsName()
    {
        const string space = "https://shared-fleet.example/events/";
        using ServiceProvider provider = Services(
            ("EasySsf:EventFamilies:shared-fleet:Namespace", space),
            ("EasySsf:EventFamilies:shared-fleet:EventTypes:0", "parked"),
            ("EasySsf:EventFamilies:shared-fleet:EventTypes:1", "moved"),
            ("EasySsf:Receiver:Stream:EventsRequested:0", "shared-fleet"),
            ("EasySsf:Receiver:Stream:EventsRequested:1", "CaepSessionRevoked"),
            ("EasySsf:Receiver:EventActions:SharedFleetParked", "log"));
        SsfReceiverOptions options = provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value;
        Assert.Equal("log", options.ResolvedEventActions()[space + "parked"]);
        SsfOptions shared = provider.GetRequiredService<IOptions<SsfOptions>>().Value;
        Assert.Equal(space, shared.EventFamilies["shared-fleet"]);
        Assert.Equal(["parked", "moved"], shared.EventTypes["shared-fleet"]);
        // what the receiver asks its transmitter for
        Assert.Equal([space + "moved", space + "parked", SsfEventTypes.CaepSessionRevoked],
            SsfStreamRequest.Poll(options.Stream.EffectiveEventsRequested, null).EventsRequested);
    }

    [Fact]
    public void ReceiverWithoutAConfigurationOfItsHostHasNoSharedSettings()
    {
        ServiceCollection services = new();
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:EventFamilies:shared-ignored", "https://shared-ignored.example/")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value);
        // only the section of the receiver was given
        Assert.Null(SsfEventFamily.Named("shared-ignored"));
    }
}
