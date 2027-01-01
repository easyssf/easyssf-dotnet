using System.Text.Json;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.Hosting.Tests;

/// <summary>
/// A transmitter in a host without a web stack: a worker that publishes events and pushes them,
/// with whatever serves HTTP, if anything, somewhere else.
/// </summary>
public sealed class SsfTransmitterHostingTests
{
    private const string Issuer = "https://tx.example/tenants/acme";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private static IHost Host(Action<IServiceCollection>? services = null, params (string Key, string? Value)[] settings)
    {
        Dictionary<string, string?> configuration = new()
        {
            ["EasySsf:Transmitter:Issuer"] = Issuer,
            ["EasySsf:Transmitter:EventsSupported:0"] = "CaepSessionRevoked",
            ["EasySsf:Transmitter:Outbox:Interval"] = "00:00:00.100",
            ["EasySsf:Transmitter:Receivers:receiver:AccessToken"] = "manage-token",
        };
        foreach ((string key, string? value) in settings)
        {
            configuration[key] = value;
        }
        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(configuration);
        services?.Invoke(builder.Services);
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        return builder.Build();
    }

    // ---- what stops the start

    [Fact]
    public async Task OptionsATransmitterCannotBeMadeOfStopTheStart()
    {
        foreach (((string Key, string? Value) setting, string named) in new ((string, string?), string)[]
        {
            (("EasySsf:Transmitter:Issuer", null), "EasySsf:Transmitter:Issuer"),
            (("EasySsf:Transmitter:Issuer", "http://tx.example"), "EasySsf:Transmitter:Issuer"),
            (("EasySsf:Transmitter:DefaultSubjects", "SOME"), "EasySsf:Transmitter:DefaultSubjects"),
            (("EasySsf:Transmitter:Receivers:receiver:MinVerificationInterval", "-00:00:05"), "EasySsf:Transmitter:Receivers:receiver"),
            (("EasySsf:Transmitter:InactivityTimeout", "00:00:00"), "EasySsf:Transmitter:InactivityTimeout"),
            (("EasySsf:Transmitter:InactivityTimeout", "00:00:00.500"), "EasySsf:Transmitter:InactivityTimeout"),
            (("EasySsf:Transmitter:VerifyStreamAfterCreationDelay", "-00:00:01"), "EasySsf:Transmitter:VerifyStreamAfterCreationDelay"),
            (("EasySsf:Transmitter:Receivers:receiver:InactivityTimeout", "00:00:00.500"), "EasySsf:Transmitter:Receivers:receiver:InactivityTimeout"),
        })
        {
            using IHost host = Host(null, setting);
            OptionsValidationException ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
            Assert.Contains(named, ex.Message);
        }
    }

    [Fact]
    public void HostingPackageBringsNoWebStack()
    {
        // what a worker references: neither ASP.NET Core nor anything of the receiver
        string[] references = [.. typeof(SsfTransmitterOptions).Assembly.GetReferencedAssemblies().Select(assembly => assembly.Name!)];
        Assert.DoesNotContain(references, name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        Assert.DoesNotContain(references, name => name.StartsWith("EasySsf.Receiver", StringComparison.Ordinal));
        Assert.Contains("EasySsf.Transmitter", references);
    }

    // ---- what an application settles once for both sides

    [Fact]
    public async Task FamilyOrAliasTheLibraryRefusesStopsTheStartWithItsSetting()
    {
        foreach (((string Key, string? Value) setting, string named) in new ((string, string?), string)[]
        {
            (("EasySsf:EventFamilies:caep", "https://tx-shared.example/caep/"), "EasySsf:EventFamilies:caep"),
            (("EasySsf:EventFamilies:tx-open", "https://tx-shared.example/events"), "EasySsf:EventFamilies:tx-open"),
            (("EasySsf:EventAliases:CaepSessionRevoked", "https://tx-shared.example/other"), "EasySsf:EventAliases:CaepSessionRevoked"),
            // event types of a family nobody gave a namespace
            (("EasySsf:EventFamilies:tx-nowhere:EventTypes:0", "thing"), "EasySsf:EventFamilies:tx-nowhere"),
        })
        {
            using IHost host = Host(null, setting);
            OptionsValidationException ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
            Assert.Contains(named, ex.Message);
        }
    }

    [Fact]
    public async Task EventTypeOfAFamilyWhoseAliasIsTakenStopsTheStart()
    {
        // its event type "revoked" would be CaepSessionRevoked, which CAEP has
        using IHost host = Host(null, ("EasySsf:EventFamilies:caep-session:Namespace", "urn:tx-acme:caep-session:"),
            ("EasySsf:EventFamilies:caep-session:EventTypes:0", "revoked"));
        OptionsValidationException ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("EasySsf:EventFamilies:caep-session", ex.Message);
        Assert.Contains("CaepSessionRevoked", ex.Message);
    }

    /// <summary>
    /// A family with its event types: each gets an alias, and the name of the family stands for
    /// all of them where event types are listed.
    /// </summary>
    [Fact]
    public async Task EventTypesOfAFamilyAreSupportedByTheNameOfTheFamily()
    {
        const string space = "https://events.acme.example/transmitter-fleet/";
        using IHost host = Host(null,
            ("EasySsf:EventFamilies:acme-fleet:Namespace", space),
            ("EasySsf:EventFamilies:acme-fleet:EventTypes:0", "vehicle-parked"),
            ("EasySsf:EventFamilies:acme-fleet:EventTypes:1", "vehicle-moved"),
            // the namespace alone is still a family
            ("EasySsf:EventFamilies:acme-yard", "https://events.acme.example/transmitter-yard/"),
            ("EasySsf:Transmitter:EventsSupported:0", "acme-fleet"),
            ("EasySsf:Transmitter:EventsSupported:1", "CaepSessionRevoked"),
            ("EasySsf:Transmitter:Receivers:receiver:Events:0", "ACME-FLEET"));
        await host.StartAsync();
        Assert.Equal(space + "vehicle-parked", SsfEventTypes.Resolve("AcmeFleetVehicleParked"));
        Assert.NotNull(SsfEventFamily.Named("acme-yard"));
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal([space + "vehicle-moved", space + "vehicle-parked", SsfEventTypes.CaepSessionRevoked], transmitter.EventsSupported);
        Assert.Equal([space + "vehicle-moved", space + "vehicle-parked"], (await transmitter.Registrations.FindByNameAsync("receiver"))!.Events);
        await host.StopAsync();
    }

    [Fact]
    public async Task TransmitterSupportsTheEventTypesTheApplicationNamesForBothSides()
    {
        using IHost host = Host(null,
            ("EasySsf:EventFamilies:tx-acme", "https://tx-acme.example/events/"),
            ("EasySsf:EventAliases:TxAcmeLogin", "https://tx-acme.example/events/login"),
            ("EasySsf:Transmitter:EventsSupported:1", "TxAcmeLogin"));
        await host.StartAsync();
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, "https://tx-acme.example/events/login"], transmitter.EventsSupported);
        Assert.Same(SsfEventFamily.Named("TX-ACME"), SsfEventTypes.FamilyOf("TxAcmeLogin"));
        await host.StopAsync();
    }

    [Fact]
    public void OutboxIsDeliveredAsTheConfigurationSays()
    {
        using IHost host = Host(null, ("EasySsf:Transmitter:Outbox:DeliveryConcurrency", "8"), ("EasySsf:Transmitter:Outbox:TickBudget", "00:00:20"),
            ("EasySsf:Transmitter:Outbox:PendingMaxAge", "12:00:00"));
        SsfOutboxSettings outbox = host.Services.GetRequiredService<SsfTransmitter>().Settings.Outbox;
        Assert.Equal(8, outbox.DeliveryConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(20), outbox.TickBudget);
        Assert.Equal(TimeSpan.FromHours(12), outbox.PendingMaxAge);

        using IHost defaults = Host();
        outbox = defaults.Services.GetRequiredService<SsfTransmitter>().Settings.Outbox;
        Assert.Equal(1, outbox.DeliveryConcurrency);
        Assert.Null(outbox.TickBudget);
        Assert.Equal(TimeSpan.FromDays(3), outbox.PendingMaxAge);
        // zero: for as long as it takes
        using IHost patient = Host(null, ("EasySsf:Transmitter:Outbox:PendingMaxAge", "00:00:00"));
        Assert.Null(patient.Services.GetRequiredService<SsfTransmitter>().Settings.Outbox.PendingMaxAge);
    }

    [Fact]
    public async Task StreamsExpireAndAreVerifiedAsTheConfigurationSays()
    {
        using IHost defaults = Host();
        SsfTransmitterSettings settings = defaults.Services.GetRequiredService<SsfTransmitter>().Settings;
        Assert.Null(settings.InactivityTimeout);
        Assert.Equal(SsfInactivityAction.Pause, settings.InactivityAction);
        Assert.False(settings.VerifyStreamAfterCreation);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), settings.VerifyStreamAfterCreationDelay);

        using IHost host = Host(null, ("EasySsf:Transmitter:InactivityTimeout", "1.00:00:00"), ("EasySsf:Transmitter:InactivityAction", "Delete"),
            ("EasySsf:Transmitter:VerifyStreamAfterCreation", "true"), ("EasySsf:Transmitter:VerifyStreamAfterCreationDelay", "00:00:00"),
            ("EasySsf:Transmitter:Receivers:receiver:InactivityTimeout", "00:00:00"),
            ("EasySsf:Transmitter:Receivers:receiver:VerifyStreamAfterCreation", "false"),
            ("EasySsf:Transmitter:Receivers:receiver:VerificationRegardlessOfStatus", "true"),
            ("EasySsf:Transmitter:Receivers:receiver:TracePropagation", "true"));
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal((TimeSpan.FromDays(1), SsfInactivityAction.Delete, true, TimeSpan.Zero), (transmitter.Settings.InactivityTimeout,
            transmitter.Settings.InactivityAction, transmitter.Settings.VerifyStreamAfterCreation, transmitter.Settings.VerifyStreamAfterCreationDelay));
        await host.StartAsync();
        // the receiver of the configuration is registered with what it says of it: zero is never
        EasySsf.Transmitter.Registration.SsfReceiverRegistration registration = (await transmitter.Registrations.FindByNameAsync("receiver"))!;
        Assert.Equal((TimeSpan.Zero, false, true), (registration.InactivityTimeout, registration.VerifyStreamAfterCreation, registration.VerificationRegardlessOfStatus));
        Assert.True(registration.TracePropagation);
        await host.StopAsync();
    }

    [Fact]
    public async Task TransmitterSpeaksTheProfilesAndKnowsTheReceiversOfTheDraftsAsTheConfigurationSays()
    {
        using IHost defaults = Host();
        Assert.Equal([EasySsf.Core.SsfProfile.Ssf10], defaults.Services.GetRequiredService<SsfTransmitter>().Settings.Profiles);

        // an environment variable loses the case of a value
        using IHost host = Host(null, ("EasySsf:Transmitter:Profiles:0", "Ssf10"), ("EasySsf:Transmitter:Profiles:1", "ssecaep"),
            ("EasySsf:Transmitter:Receivers:receiver:Profile", "SseCaep"));
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal([EasySsf.Core.SsfProfile.Ssf10, EasySsf.Core.SsfProfile.SseCaep], transmitter.Settings.Profiles);
        Assert.NotNull(transmitter.SseMetadata);
        await host.StartAsync();
        Assert.Equal(EasySsf.Core.SsfProfile.SseCaep, (await transmitter.Registrations.FindByNameAsync("receiver"))!.Profile);
        await host.StopAsync();
    }

    // ---- a worker

    [Fact]
    public async Task WorkerPublishesAndPushesWithoutAWebStack()
    {
        Pusher pusher = new();
        using IHost host = Host(services => services.AddSingleton<ISsfSetPusher>(pusher));
        await host.StartAsync();
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal(Issuer, transmitter.Settings.Issuer);
        // the receivers of the configuration are registered when the host starts
        Assert.Equal(["receiver"], (await transmitter.Registrations.ListAsync()).Select(registration => registration.Name));

        // a stream the application sets up itself, for a receiver that only takes pushes
        await transmitter.CreateStreamAsync("receiver",
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\",\"authorization_header\":\"Bearer s3cr3t\"}}"));
        Assert.Equal(1, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        // delivered by the background service of the host
        await Eventually.UntilAsync(() => pusher.Pushed.Count == 1);
        Assert.Equal(("https://receiver.example/push", "Bearer s3cr3t"), pusher.Pushed.Single());
        await Eventually.UntilAsync(() => transmitter.Outbox.ListAsync().AsTask().GetAwaiter().GetResult().All(entry => entry.Status == SsfOutboxStatus.Delivered));

        await host.StopAsync();
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await Task.Delay(300);
        // nothing is delivered once the host has stopped
        Assert.Single(pusher.Pushed);
    }

    /// <summary>
    /// The endpoints are a service like any other: whatever serves HTTP hands them its requests.
    /// </summary>
    [Fact]
    public async Task EndpointsAnswerWhateverServesHttp()
    {
        using IHost host = Host();
        await host.StartAsync();
        SsfTransmitterEndpoints endpoints = host.Services.GetRequiredService<SsfTransmitterEndpoints>();
        SsfEndpointResponse metadata = await endpoints.HandleAsync(
            new SsfEndpointRequest("GET", new Uri("https://tx.example/.well-known/ssf-configuration/tenants/acme"), null, null));
        Assert.Equal(200, metadata.Status);
        Assert.Equal(Issuer, SsfJson.Parse(metadata.Body!).GetProperty("issuer").GetString());
        SsfEndpointResponse created = await endpoints.HandleAsync(new SsfEndpointRequest("POST", new Uri(Issuer + "/streams"), "Bearer manage-token",
            System.Text.Encoding.UTF8.GetBytes("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}")));
        Assert.Equal(201, created.Status);
        Assert.Equal(401, (await endpoints.HandleAsync(new SsfEndpointRequest("GET", new Uri(Issuer + "/streams"), "Bearer unknown", null))).Status);
        await host.StopAsync();
    }

    [Fact]
    public async Task DisabledTransmitterStartsNothing()
    {
        Pusher pusher = new();
        using IHost host = Host(services =>
        {
            services.AddSingleton<ISsfSetPusher>(pusher);
            services.AddHealthChecks().AddSsfTransmitter();
        }, ("EasySsf:Transmitter:Enabled", "false"), ("EasySsf:Transmitter:Issuer", null));
        // also without an issuer: nothing is made of the options
        await host.StartAsync();
        HealthReportEntry health = (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries[SsfTransmitterHealthCheck.Name];
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.Contains("disabled", health.Description);
        await host.StopAsync();
    }

    [Fact]
    public async Task HealthAndMetricsAreThereInAnyHost()
    {
        using IHost host = Host(services => services.AddHealthChecks().AddSsfTransmitter());
        await host.StartAsync();
        HealthReportEntry health = (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries[SsfTransmitterHealthCheck.Name];
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.Equal(Issuer, health.Data["issuer"]);
        // the meter factory comes with the HTTP client factory
        Assert.IsType<MeterSsfTransmitterMetrics>(host.Services.GetRequiredService<ISsfTransmitterMetrics>());
        await host.StopAsync();

        using IHost silent = Host(null, ("EasySsf:Transmitter:Metrics:Enabled", "false"));
        Assert.IsType<NullSsfTransmitterMetrics>(silent.Services.GetRequiredService<ISsfTransmitterMetrics>());
    }

    [Fact]
    public async Task EveryListenerOfTheOutboxTheApplicationRegisteredIsTold()
    {
        Looks first = new();
        Looks second = new();
        using IHost host = Host(services => services.AddSingleton<ISsfOutboxListener>(first).AddSingleton<ISsfOutboxListener>(second));
        await host.Services.GetRequiredService<SsfTransmitter>().DeliverDueAsync();
        // of the look for the SETs that are pushed, and of the one for those that wait for a poll
        Assert.Equal((2, 2), (first.Ended, second.Ended));
    }

    /// <summary>
    /// A handler the application registered delivers the entries of its kind from the outbox of
    /// the transmitter, with the settings it was registered with or those of the transmitter.
    /// </summary>
    [Fact]
    public async Task HandlersOfTheApplicationDeliverTheEntriesOfTheirKinds()
    {
        Taking webhooks = new("orders-webhook");
        Taking mail = new("mail");
        using IHost host = Host(services => services.AddSingleton<ISsfOutboxDeliveryHandler>(webhooks)
            .AddSingleton(new SsfOutboxHandlerRegistration(mail, new SsfOutboxSettings { BatchSize = 1 })));
        SsfTransmitter transmitter = host.Services.GetRequiredService<SsfTransmitter>();
        Assert.Equal(["mail", "orders-webhook"], transmitter.OutboxDrainers.Select(drainer => drainer.Kind).Order());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await transmitter.Outbox.AddAsync(SsfOutboxEntry.Of("orders-webhook", "shop-a", "order-1", "order.created", "1", now));
        await transmitter.Outbox.AddAsync(SsfOutboxEntry.Of("mail", "alice", "mail-1", "welcome", "2", now));
        await transmitter.Outbox.AddAsync(SsfOutboxEntry.Of("mail", "bob", "mail-2", "welcome", "3", now));

        await transmitter.DeliverDueAsync();
        Assert.Equal(["order-1"], webhooks.Taken);
        // one entry in a look, as its settings say
        Assert.Equal(["mail-1"], mail.Taken);
        await transmitter.DeliverDueAsync();
        Assert.Equal(["mail-1", "mail-2"], mail.Taken);
    }

    private sealed class Taking(string kind) : ISsfOutboxDeliveryHandler
    {
        public string Kind => kind;

        public List<string> Taken { get; } = [];

        public ValueTask<SsfOutboxResult> DeliverAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
        {
            Taken.Add(entry.CorrelationId);
            return ValueTask.FromResult(SsfOutboxResult.Delivered);
        }
    }

    private sealed class Looks : ISsfOutboxListener
    {
        public int Ended { get; private set; }

        public void OnTickEnd(SsfOutboxTickSummary summary) => Ended++;
    }

    private sealed class Pusher : ISsfSetPusher
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Endpoint, string? Authorization)> Pushed { get; } = new();

        public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
        {
            Pushed.Enqueue((endpoint.ToString(), authorizationHeader));
            return Task.FromResult(new SsfPushResult(SsfPushOutcome.Delivered, null, null));
        }
    }
}
