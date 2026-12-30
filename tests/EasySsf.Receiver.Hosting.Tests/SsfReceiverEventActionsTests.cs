using System.Text;

using EasySsf.Core.Event;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Hosting;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Session;
using EasySsf.Testing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Hosting.Tests;

/// <summary>
/// <c>EasySsf:Receiver:EventActions</c>: what an event does.
/// </summary>
public sealed class SsfReceiverEventActionsTests : IDisposable
{
    private const string SessionRevoked = SsfEventTypes.CaepSessionRevoked;

    private const string CredentialChange = SsfEventTypes.CaepCredentialChange;

    private readonly TestTransmitter _transmitter = new();

    public void Dispose()
    {
        _transmitter.Dispose();
    }

    private static SsfReceiverOptions BindUnvalidated((string Key, string Value)[] settings)
    {
        SsfReceiverOptions options = new();
        foreach ((string key, string value) in settings)
        {
            string[] parts = key.Split(':', 2);
            switch (parts[0])
            {
                case "EventActions":
                    options.EventActions[parts[1]] = value;
                    break;
                case "SessionEventTypes":
                    options.SessionTermination.SessionEventTypes.AddRange(value.Split(','));
                    break;
                case "UserEventTypes":
                    options.SessionTermination.UserEventTypes.AddRange(value.Split(','));
                    break;
                default:
                    throw new ArgumentException(key);
            }
        }
        return options;
    }

    [Fact]
    public void KeyThatIsNoEventTypeFailsTheStart()
    {
        SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(
            () => BindUnvalidated([("EventActions:CaepSesionRevoked", "Ignore")]).ResolvedEventActions());
        Assert.Contains("EasySsf:Receiver:EventActions:CaepSesionRevoked", ex.Message);

        ServiceCollection services = new();
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:NoSuchEvent", "Log")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        OptionsValidationException invalid = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value);
        Assert.Contains("EasySsf:Receiver:EventActions:NoSuchEvent", invalid.Message);
    }

    [Fact]
    public void ActionNobodyHasFailsTheStart()
    {
        ServiceCollection services = new();
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:CaepTokenClaimsChange", "lock-account")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(() => provider.GetServices<ISsfEventHandler>().ToList());
        Assert.Contains("EasySsf:Receiver:EventActions:CaepTokenClaimsChange", ex.Message);
        Assert.Contains("lock-account", ex.Message);
        Assert.Contains("terminate-session", ex.Message);
    }

    [Fact]
    public void SessionRevokedEndsItsSessionAndCredentialChangeLogsTheUserOutByDefault()
    {
        Assert.Equal([new(SessionRevoked, "terminate-session"), new(CredentialChange, "logout-user")],
            BindUnvalidated([]).ResolvedEventActions().ToArray());
    }

    [Fact]
    public void EventsAreMappedToActionsNextToTheDefaults()
    {
        IReadOnlyDictionary<string, string> actions = BindUnvalidated([
            ("EventActions:ScimProvDeactivate", "LogoutUser"),
            ("EventActions:https://events.example/account-locked", "lock-account"),
            ("EventActions:CaepTokenClaimsChange", "LOG"),
            ("EventActions:CaepRiskLevelChange", "REQUIRE_AUTHENTICATION"),
        ]).ResolvedEventActions();
        Assert.Equal(6, actions.Count);
        Assert.Equal("terminate-session", actions[SessionRevoked]);
        Assert.Equal("logout-user", actions[CredentialChange]);
        Assert.Equal("logout-user", actions[SsfEventTypes.ScimProvDeactivate]);
        // an action of the application, by the name it has
        Assert.Equal("lock-account", actions["https://events.example/account-locked"]);
        Assert.Equal("log", actions[SsfEventTypes.CaepTokenClaimsChange]);
        Assert.Equal("require-authentication", actions[SsfEventTypes.CaepRiskLevelChange]);
    }

    [Fact]
    public void DefaultIsTakenAwayOrGivenAnotherAction()
    {
        Assert.Equal([new(SessionRevoked, "logout-user")], BindUnvalidated([
            ("EventActions:CaepCredentialChange", "ignore"), ("EventActions:CaepSessionRevoked", "logout-user")]).ResolvedEventActions().ToArray());
        // by its URI as well as by its alias
        Assert.Equal([new(SessionRevoked, "terminate-session")],
            BindUnvalidated([("EventActions:" + CredentialChange, "Ignore")]).ResolvedEventActions().ToArray());
        // as an environment variable has the key, which wins over the alias as it is written
        Assert.Equal([new(SessionRevoked, "terminate-session")], BindUnvalidated([
            ("EventActions:CAEPCREDENTIALCHANGE", "ignore"), ("EventActions:CaepCredentialChange", "log")]).ResolvedEventActions().ToArray());
    }

    /// <summary>
    /// Until 0.9.0 an event type of both lists ended the sessions its subject names and all
    /// sessions of the user, the second of which is the stronger: a configuration of then does not
    /// end fewer sessions now.
    /// </summary>
    [Fact]
    public void ListOfSessionEventsDoesNotTakeTheLogoutOfTheUserAwayFromAnEvent()
    {
        IReadOnlyDictionary<string, string> actions = BindUnvalidated([("SessionEventTypes", "CaepSessionRevoked,CaepCredentialChange")]).ResolvedEventActions();
        Assert.Equal("terminate-session", actions[SessionRevoked]);
        Assert.Equal("logout-user", actions[CredentialChange]);
        // in both lists
        actions = BindUnvalidated([("SessionEventTypes", "CaepSessionRevoked,CaepCredentialChange"), ("UserEventTypes", "CaepSessionRevoked")])
            .ResolvedEventActions();
        Assert.Equal("logout-user", actions[SessionRevoked]);
        Assert.Equal("terminate-session", actions[CredentialChange]);
        // an action that is not as strong is replaced, as the list says
        actions = BindUnvalidated([("SessionEventTypes", "CaepTokenClaimsChange"), ("EventActions:CaepTokenClaimsChange", "log")]).ResolvedEventActions();
        Assert.Equal("terminate-session", actions[SsfEventTypes.CaepTokenClaimsChange]);
        Assert.Equal("logout-user", actions[CredentialChange]);
        Assert.Equal(2, actions.Count);
    }

    [Fact]
    public void ListsThatWereThereBeforeStillSayWhichEventsHaveTheirAction()
    {
        IReadOnlyDictionary<string, string> actions = BindUnvalidated([("UserEventTypes", "CaepCredentialChange,ScimProvDelete")]).ResolvedEventActions();
        Assert.Equal(3, actions.Count);
        Assert.Equal("terminate-session", actions[SessionRevoked]);
        Assert.Equal("logout-user", actions[SsfEventTypes.ScimProvDelete]);
    }

    [Fact]
    public async Task ActionsAreAppliedToTheSessionsAndByTheActionsOfTheApplication()
    {
        ServiceCollection services = new();
        RecordingTerminator terminator = new();
        RecordingAction audit = new("Audit");
        services.AddSingleton<ISsfSessionTerminator>(terminator);
        services.AddSingleton<ISsfEventAction>(audit);
        services.AddReceiver(ReceiverServices.Settings(_transmitter,
            // as an environment variable has the key
            ("EasySsf:Receiver:EventActions:CAEPSESSIONREVOKED", "Ignore"),
            ("EasySsf:Receiver:EventActions:CaepCredentialChange", "RequireAuthentication"),
            ("EasySsf:Receiver:EventActions:CaepTokenClaimsChange", "audit"),
            ("EasySsf:Receiver:EventActions:RiscAccountDisabled", "LogoutUser")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        SsfPushHandler pushHandler = provider.GetRequiredService<SsfPushHandler>();
        foreach (string eventType in new[] { "CaepSessionRevoked", "CaepCredentialChange", "CaepTokenClaimsChange", "RiscAccountDisabled" })
        {
            string set = _transmitter.Set(eventType, IssSub(_transmitter.Issuer, "alice"));
            Assert.Equal(202, (await pushHandler.HandleAsync(null, Encoding.UTF8.GetBytes(set))).Status);
        }
        // the default of session revoked was taken away
        Assert.Equal(["reauthenticate alice", "terminate alice"], terminator.Calls);
        Assert.Equal([SsfEventTypes.CaepTokenClaimsChange], audit.EventTypes);
    }

    /// <summary>
    /// An application that logs nobody in maps an event to an action of its own all the same.
    /// </summary>
    [Fact]
    public async Task ActionOfTheApplicationIsAppliedWithoutASessionTerminator()
    {
        ServiceCollection services = new();
        RecordingAction audit = new("audit");
        services.AddSingleton<ISsfEventAction>(audit);
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:CaepSessionRevoked", "audit")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        string set = _transmitter.Set("CaepSessionRevoked", IssSub(_transmitter.Issuer, "alice"));
        Assert.Equal(202, (await provider.GetRequiredService<SsfPushHandler>().HandleAsync(null, Encoding.UTF8.GetBytes(set))).Status);
        Assert.Equal([SessionRevoked], audit.EventTypes);
    }

    // ---- an application without sessions

    [Fact]
    public async Task EventMappedToAnActionForSessionsWhereThereAreNoneDoesNothingAndIsWarnedOf()
    {
        ServiceCollection services = new();
        LogLines log = new();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddReceiver(ReceiverServices.Settings(_transmitter,
            ("EasySsf:Receiver:EventActions:CaepTokenClaimsChange", "LogoutUser"),
            ("EasySsf:Receiver:EventActions:RiscAccountDisabled", "require-authentication"),
            ("EasySsf:Receiver:EventActions:CaepAssuranceLevelChange", "log"),
            // what a default says is not told from the default
            ("EasySsf:Receiver:EventActions:CaepSessionRevoked", "terminate-session")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        string set = _transmitter.Set("CaepTokenClaimsChange", IssSub(_transmitter.Issuer, "alice"));
        Assert.Equal(202, (await provider.GetRequiredService<SsfPushHandler>().HandleAsync(null, Encoding.UTF8.GetBytes(set))).Status);
        string[] warnings = log.Lines.Where(line => line.Contains("EventActions maps", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains("maps CaepTokenClaimsChange to 'logout-user'", warnings[0]);
        Assert.Contains("the action is not applied", warnings[0]);
        // the token revocation handler acts on the event all the same
        Assert.Contains("What other handlers do with the event is not changed", warnings[0]);
        Assert.Contains("Map it to 'log'", warnings[0]);
        Assert.Contains("maps RiscAccountDisabled to 'require-authentication'", warnings[1]);
    }

    [Fact]
    public void NoWarningWhereTheApplicationHasSessionsOrAnActionOfThatName()
    {
        foreach (Action<ServiceCollection> configure in new Action<ServiceCollection>[]
        {
            services => services.AddSingleton<ISsfSessionTerminator>(new RecordingTerminator()),
            services => services.AddSingleton<ISsfEventAction>(new RecordingAction("logout-user")),
        })
        {
            ServiceCollection services = new();
            LogLines log = new();
            services.AddLogging(logging => logging.AddProvider(log));
            configure(services);
            services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:CaepTokenClaimsChange", "LogoutUser")), _transmitter);
            using ServiceProvider provider = services.BuildServiceProvider();
            provider.GetRequiredService<SsfPushHandler>();
            Assert.DoesNotContain(log.Lines, line => line.Contains("EventActions maps", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task EventIsLoggedInAnApplicationWithoutSessions()
    {
        ServiceCollection services = new();
        LogLines log = new();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:CaepSessionRevoked", "Log")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        string set = _transmitter.Set("CaepSessionRevoked", IssSub(_transmitter.Issuer, "alice"));
        Assert.Equal(202, (await provider.GetRequiredService<SsfPushHandler>().HandleAsync(null, Encoding.UTF8.GetBytes(set))).Status);
        Assert.Contains(log.Lines, line => line.StartsWith("CaepSessionRevoked event of SET ", StringComparison.Ordinal)
            && line.EndsWith(" about user alice: logged by the action 'log'", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("EventActions maps", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogActionOfTheApplicationTakesThePlaceOfTheOneOfTheLibrary()
    {
        ServiceCollection services = new();
        RecordingAction own = new("log");
        services.AddSingleton<ISsfEventAction>(own);
        services.AddSingleton<ISsfSessionTerminator>(new RecordingTerminator());
        services.AddReceiver(ReceiverServices.Settings(_transmitter, ("EasySsf:Receiver:EventActions:CaepSessionRevoked", "log")), _transmitter);
        using ServiceProvider provider = services.BuildServiceProvider();
        string set = _transmitter.Set("CaepSessionRevoked", IssSub(_transmitter.Issuer, "alice"));
        Assert.Equal(202, (await provider.GetRequiredService<SsfPushHandler>().HandleAsync(null, Encoding.UTF8.GetBytes(set))).Status);
        Assert.Equal([SessionRevoked], own.EventTypes);
    }

    [Fact]
    public void ConfiguredActionsAreTheOnesThatAreNotTheDefaults()
    {
        IReadOnlyDictionary<string, string> configured = BindUnvalidated([("EventActions:CaepSessionRevoked", "terminate-session"),
            ("EventActions:CaepCredentialChange", "log"), ("EventActions:RiscAccountDisabled", "logout-user")]).ConfiguredEventActions();
        Assert.Equal(2, configured.Count);
        Assert.Equal("log", configured[CredentialChange]);
        Assert.Equal("logout-user", configured[SsfEventTypes.RiscAccountDisabled]);
        Assert.Empty(new SsfReceiverOptions().ConfiguredEventActions());
    }

    private sealed class LogLines : ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return _lines.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new Logger(_lines);
        }

        public void Dispose()
        {
        }

        private sealed class Logger(List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines)
                {
                    lines.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class RecordingAction(string name) : ISsfEventAction
    {
        public List<string> EventTypes { get; } = [];

        public string Name => name;

        public Task ApplyAsync(ISsfEvent ssfEvent, SsfEventContext eventContext, CancellationToken cancellationToken = default)
        {
            EventTypes.Add(ssfEvent.EventType);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingTerminator : ISsfSessionTerminator
    {
        public List<string> Calls { get; } = [];

        public ValueTask<int> TerminateSessionsAsync(SsfSubject subject, CancellationToken cancellationToken = default)
        {
            Calls.Add("terminate " + subject.Subject);
            return ValueTask.FromResult(1);
        }

        public ValueTask<int> RequireAuthenticationAsync(SsfSubject subject, IReadOnlyCollection<string> issuers,
                CancellationToken cancellationToken = default)
        {
            Calls.Add("reauthenticate " + subject.Subject);
            return ValueTask.FromResult(1);
        }
    }
}
