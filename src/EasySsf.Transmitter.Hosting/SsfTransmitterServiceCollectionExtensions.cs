using System.Diagnostics.Metrics;
using System.Security.Cryptography;

using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Registry;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.Hosting;

/// <summary>
/// Makes an application a transmitter.
/// </summary>
public static class SsfTransmitterServiceCollectionExtensions
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> SETs are pushed with.
    /// </summary>
    public const string PushHttpClientName = "EasySsf.Transmitter.Push";

    /// <summary>
    /// The name of the <see cref="HttpClient"/> an authorization server is called with.
    /// </summary>
    public const string OAuth2HttpClientName = "EasySsf.Transmitter.OAuth2";

    /// <summary>
    /// Adds the transmitter with its options bound from a configuration section, as a rule
    /// <c>EasySsf:Transmitter</c>.
    /// </summary>
    public static IServiceCollection AddSsfTransmitter(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<SsfTransmitterOptions>().Bind(configuration);
        return services.AddSsfTransmitter();
    }

    /// <summary>
    /// Adds the transmitter with its options set in code.
    /// </summary>
    public static IServiceCollection AddSsfTransmitter(this IServiceCollection services, Action<SsfTransmitterOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        services.Configure(configure);
        return services.AddSsfTransmitter();
    }

    /// <summary>
    /// Adds the transmitter: <see cref="SsfTransmitter"/> to publish events with, its endpoints,
    /// and the delivery in the background. What is registered before wins: an
    /// <see cref="ISsfSetSigner"/>, an <see cref="ISsfStreamStore"/>, an
    /// <see cref="ISsfOutboxStore"/>, an <see cref="ISsfTransmitterLock"/>, an <see cref="ISsfSecretStore"/>, an <see cref="ISsfSetPusher"/>, an
    /// <see cref="ISsfSubjectMapper"/> and an <see cref="ISsfEventMapper"/> of the application take
    /// the place of the defaults, and every <see cref="ISsfReceiverAuthenticator"/> of the
    /// application is asked next to the receivers of the options.
    /// </summary>
    public static IServiceCollection AddSsfTransmitter(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(SsfTransmitterEndpoints)))
        {
            return services;
        }
        services.AddOptions<SsfTransmitterOptions>().ValidateOnStart();
        // what an application settles once for both sides, at EasySsf: bound from the configuration
        // of the host where there is one, and applied before the options are looked at, as their
        // settings may name a family or an alias of it
        services.AddOptions<SsfOptions>().Configure<IServiceProvider>((shared, provider) =>
        {
            if (provider.GetService<IConfiguration>()?.GetSection(SsfOptions.ConfigurationSection) is { } section)
            {
                // the aliases are bound; a family is its namespace or a section with its event types, which is read
                section.GetSection(nameof(SsfOptions.EventAliases)).Bind(shared.EventAliases);
                shared.ReadEventFamilies(section);
            }
        });
        services.AddOptions<SsfTransmitterOptions>().PostConfigure<IOptions<SsfOptions>>((_, shared) => shared.Value.Apply());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SsfTransmitterOptions>, SsfTransmitterOptionsValidator>());
        services.AddLogging();
        services.AddHttpClient(PushHttpClientName);
        services.AddHttpClient(OAuth2HttpClientName);
        services.TryAddSingleton<ISsfStreamStore, InMemorySsfStreamStore>();
        services.TryAddSingleton<ISsfStreamSubjectStore, InMemorySsfStreamSubjectStore>();
        services.TryAddSingleton<ISsfReceiverRegistrationStore, InMemorySsfReceiverRegistrationStore>();
        services.TryAddSingleton<ISsfOutboxStore, InMemorySsfOutboxStore>();
        services.TryAddSingleton<ISsfTransmitterMetrics>(provider =>
        {
            IMeterFactory? meterFactory = provider.GetService<IMeterFactory>();
            return (!provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.Metrics.Enabled || meterFactory is null)
                ? NullSsfTransmitterMetrics.Instance : new MeterSsfTransmitterMetrics(meterFactory, provider.GetService<TimeProvider>());
        });
        services.TryAddSingleton(provider => new SsfOutboxHealth(provider.GetRequiredService<ISsfOutboxStore>(), null, provider.GetService<TimeProvider>()));
        services.TryAddSingleton<SsfTransmitterHealthCheck>();
        services.TryAddSingleton<ISsfSetSigner>(provider =>
        {
            SsfTransmitterSigningOptions signing = provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.Signing;
            if (string.IsNullOrWhiteSpace(signing.Key))
            {
                provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SsfTransmitterServiceCollectionExtensions)).LogWarning(
                    "{Section}:Signing:Key is not set: SETs are signed with a key that is made now and lost when the application stops."
                    + " For development only", SsfTransmitterOptions.ConfigurationSection);
                return SsfSetSigner.Generate(signing.KeyId);
            }
            return new SsfSetSigner(ReadPrivateKey(signing), signing.KeyId);
        });
        services.TryAddSingleton<ISsfSetPusher>(provider => new HttpSsfSetPusher(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(PushHttpClientName),
            provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.Outbox.PushTimeout,
            // how a push is authorized beyond the header of its stream, if the application says
            provider.GetService<ISsfPushAuthorizer>()));
        services.TryAddSingleton(provider => new SsfTransmitter(
            provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.ToSettings(provider.GetService<TimeProvider>()),
            provider.GetRequiredService<ISsfSetSigner>(),
            new SsfTransmitterParts
            {
                StreamStore = provider.GetRequiredService<ISsfStreamStore>(),
                SubjectStore = provider.GetRequiredService<ISsfStreamSubjectStore>(),
                Registrations = provider.GetRequiredService<ISsfReceiverRegistrationStore>(),
                Metrics = provider.GetRequiredService<ISsfTransmitterMetrics>(),
                SubjectMatcher = SsfSubjectMatchers.AnyOf([.. provider.GetServices<ISsfSubjectMatcher>(), SsfSubjectMatchers.Exact]),
                OutboxStore = provider.GetRequiredService<ISsfOutboxStore>(),
                Pusher = provider.GetRequiredService<ISsfSetPusher>(),
                Lock = provider.GetService<ISsfTransmitterLock>() ?? SsfTransmitterLocks.Local,
                SecretStore = provider.GetService<ISsfSecretStore>() ?? SsfSecretStores.Plain,
                SubjectMapper = provider.GetService<ISsfSubjectMapper>() ?? SsfMappers.IdentitySubjects,
                EventMapper = provider.GetService<ISsfEventMapper>() ?? SsfMappers.IdentityEvents,
                Logger = provider.GetService<ILogger<SsfTransmitter>>(),
                VerificationListener = provider.GetService<ISsfVerificationListener>(),
                EventFilter = provider.GetService<ISsfStreamEventFilter>(),
                // how a poll is answered, if the application says: made from the one of the transmitter
                PollService = provider.GetService<Func<ISsfPollService, ISsfPollService>>(),
                // where the endpoints are, if the application serves them itself
                MetadataProvider = provider.GetService<ISsfTransmitterMetadataProvider>(),
                // who may operate the transmitter, if the application says
                Authorizer = provider.GetService<ISsfTransmitterAuthorizer>() ?? SsfTransmitterAuthorizers.AllowAll,
                // every listener the application registered
                OutboxListener = SsfOutboxListeners.Composite(null, [.. provider.GetServices<ISsfOutboxListener>()]),
                // and every handler for entries of a kind of its own, with or without settings
                OutboxHandlers =
                [
                    .. provider.GetServices<SsfOutboxHandlerRegistration>(),
                    .. provider.GetServices<ISsfOutboxDeliveryHandler>().Select(handler => new SsfOutboxHandlerRegistration(handler)),
                ],
            }));
        services.TryAddSingleton(provider =>
        {
            SsfTransmitterOptions options = provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value;
            // the transmitters of the application: its own resolver, for tenants it keeps
            // elsewhere, or the ones that are registered, the one of the configuration first
            ISsfTransmitterResolver transmitters = provider.GetService<ISsfTransmitterResolver>() ?? provider.GetRequiredService<SsfTransmitters>();
            return new SsfTransmitterEndpoints(transmitters, Authenticator(provider, options))
            {
                CorsEnabled = options.Endpoints.Cors.Enabled,
            };
        });
        services.TryAddSingleton(provider =>
        {
            SsfTransmitters transmitters = new();
            if (provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.Enabled)
            {
                // in memory: done when it returns
                transmitters.RegisterAsync(provider.GetRequiredService<SsfTransmitter>()).AsTask().GetAwaiter().GetResult();
            }
            return transmitters;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SsfTransmitterHostedService>());
        return services;
    }

    /// <summary>
    /// What knows the receivers: those of the application first, then the fixed tokens of the
    /// options, then the authorization server.
    /// </summary>
    private static ISsfReceiverAuthenticator Authenticator(IServiceProvider provider, SsfTransmitterOptions options)
    {
        // the authenticators of the application are asked with the issuer that is called, and
        // answer for whichever transmitter they know receivers of
        List<ISsfReceiverAuthenticator> ofTheApplication = [.. provider.GetServices<ISsfReceiverAuthenticator>()];
        List<ISsfReceiverAuthenticator> authenticators = [];
        Dictionary<string, string> clients = new(StringComparer.Ordinal);
        foreach ((string name, SsfTransmitterReceiverOptions receiver) in options.Receivers)
        {
            if (!string.IsNullOrWhiteSpace(receiver.AccessToken))
            {
                authenticators.Add(new FixedTokenSsfReceiverAuthenticator(name, receiver.AccessToken, receiver.Access));
            }
            if (!string.IsNullOrWhiteSpace(receiver.ClientId))
            {
                clients[receiver.ClientId] = name;
            }
        }
        SsfTransmitterOAuth2Options oauth2 = options.OAuth2;
        if (!string.IsNullOrWhiteSpace(oauth2.Issuer))
        {
            HttpClient httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(OAuth2HttpClientName);
            TimeProvider timeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            string audience = string.IsNullOrWhiteSpace(oauth2.Audience) ? options.Issuer!.TrimEnd('/') : oauth2.Audience;
            SsfDpopProofVerifier? dpop = oauth2.Dpop ? new SsfDpopProofVerifier(provider.GetService<ISsfDpopProofStore>(), timeProvider) : null;
            if (oauth2.IntrospectionEndpoint is not null)
            {
                authenticators.Add(new IntrospectionSsfReceiverAuthenticator(oauth2.Issuer, audience, oauth2.IntrospectionEndpoint, oauth2.ClientId!,
                    oauth2.ClientSecret!, httpClient, new SsfIntrospectionOptions
                    {
                        Receivers = clients,
                        UnknownClientsAreReceivers = oauth2.UnknownClientsAreReceivers,
                        Registrations = provider.GetRequiredService<ISsfReceiverRegistrationStore>(),
                        ClientCredentialsOnly = oauth2.ClientCredentialsOnly,
                        DpopProofVerifier = dpop,
                        TimeProvider = timeProvider,
                        InsecureUrlPatterns = [.. oauth2.InsecureUrls],
                        CacheDuration = oauth2.IntrospectionCacheDuration,
                    }));
            }
            else
            {
                authenticators.Add(new JwtAccessTokenSsfReceiverAuthenticator(oauth2.Issuer, audience, httpClient, new SsfJwtAccessTokenOptions
                {
                    Receivers = clients,
                    UnknownClientsAreReceivers = oauth2.UnknownClientsAreReceivers,
                    Registrations = provider.GetRequiredService<ISsfReceiverRegistrationStore>(),
                    ClientCredentialsOnly = oauth2.ClientCredentialsOnly,
                    DpopProofVerifier = dpop,
                    TimeProvider = timeProvider,
                    InsecureUrlPatterns = [.. oauth2.InsecureUrls],
                    JwkSetUri = oauth2.JwkSetUri,
                }));
            }
        }
        // the receivers of the options, and the clients of their authorization server, are the
        // receivers of the transmitter of the options only: a receiver of one tenant must not
        // become a receiver of all
        if (authenticators.Count > 0 && !string.IsNullOrWhiteSpace(options.Issuer))
        {
            ofTheApplication.Add(SsfReceiverAuthenticators.ForIssuer(options.Issuer, SsfReceiverAuthenticators.AnyOf([.. authenticators])));
        }
        return SsfReceiverAuthenticators.AnyOf([.. ofTheApplication]);
    }

    /// <summary>
    /// An RSA or elliptic curve private key in PEM format, from a file or as text, encrypted or not.
    /// </summary>
    internal static AsymmetricAlgorithm ReadPrivateKey(SsfTransmitterSigningOptions signing)
    {
        string setting = SsfTransmitterOptions.ConfigurationSection + ":Signing:Key";
        string pem = signing.Key!;
        if (!pem.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            try
            {
                pem = File.ReadAllText(pem);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the path is no secret, what it holds is
                throw new InvalidOperationException(setting + ": the key file cannot be read: " + ex.GetType().Name);
            }
        }
        foreach (Func<AsymmetricAlgorithm> create in new Func<AsymmetricAlgorithm>[] { RSA.Create, ECDsa.Create })
        {
            AsymmetricAlgorithm key = create();
            try
            {
                if (string.IsNullOrEmpty(signing.KeyPassword))
                {
                    key.ImportFromPem(pem);
                }
                else
                {
                    key.ImportFromEncryptedPem(pem, signing.KeyPassword);
                }
                return key;
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                key.Dispose();
            }
        }
        // neither the key nor the password is named
        throw new InvalidOperationException(setting + ": not an RSA or elliptic curve private key in PEM format, or the password is wrong");
    }
}

/// <summary>
/// Refuses options a transmitter cannot be made of when the host starts.
/// </summary>
internal sealed class SsfTransmitterOptionsValidator : IValidateOptions<SsfTransmitterOptions>
{
    public ValidateOptionsResult Validate(string? name, SsfTransmitterOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }
        const string section = SsfTransmitterOptions.ConfigurationSection;
        List<string> failures = [];
        try
        {
            options.ToSettings();
        }
        catch (ArgumentException ex)
        {
            failures.Add($"{section}:Issuer: {ex.Message}");
        }
        if (options.DefaultSubjects is not (SsfTransmitterSettings.DefaultSubjectsAll or SsfTransmitterSettings.DefaultSubjectsNone))
        {
            failures.Add($"{section}:DefaultSubjects: must be ALL or NONE");
        }
        if (options.MaxStreamsPerReceiver < 1 || options.MaxPollEvents < 1 || options.MinVerificationInterval < TimeSpan.Zero
                || options.Outbox.Interval <= TimeSpan.Zero || options.Outbox.PushTimeout <= TimeSpan.Zero)
        {
            failures.Add($"{section}: MaxStreamsPerReceiver and MaxPollEvents must be at least 1, Outbox:Interval and Outbox:PushTimeout positive,"
                + " MinVerificationInterval not negative");
        }
        if (options.VerifyStreamAfterCreationDelay < TimeSpan.Zero)
        {
            failures.Add($"{section}:VerifyStreamAfterCreationDelay: must not be negative");
        }
        if (options.InactivityTimeout is { } inactivity && inactivity < TimeSpan.FromSeconds(1))
        {
            failures.Add($"{section}:InactivityTimeout: must be a second at least; leave it out for streams that do not expire");
        }
        if (!Enum.IsDefined(options.InactivityAction))
        {
            failures.Add($"{section}:InactivityAction: must be Pause, Disable or Delete");
        }
        SsfTransmitterOAuth2Options oauth2 = options.OAuth2;
        bool server = !string.IsNullOrWhiteSpace(oauth2.Issuer);
        HashSet<string> clients = new(StringComparer.Ordinal);
        foreach ((string receiver, SsfTransmitterReceiverOptions receiverOptions) in options.Receivers)
        {
            bool token = !string.IsNullOrWhiteSpace(receiverOptions.AccessToken);
            bool client = !string.IsNullOrWhiteSpace(receiverOptions.ClientId);
            if (string.IsNullOrWhiteSpace(receiver) || (!token && !client))
            {
                failures.Add($"{section}:Receivers:{receiver}: A receiver needs a name and an AccessToken or a ClientId");
            }
            if (receiverOptions.InactivityTimeout is { } own && own != TimeSpan.Zero && own < TimeSpan.FromSeconds(1))
            {
                failures.Add($"{section}:Receivers:{receiver}:InactivityTimeout: must be a second at least, or zero for a stream that does not expire");
            }
            if (client && !server)
            {
                failures.Add($"{section}:Receivers:{receiver}:ClientId: A receiver that is a client needs the authorization server, {section}:OAuth2:Issuer");
            }
            if (client && !clients.Add(receiverOptions.ClientId!))
            {
                failures.Add($"{section}:Receivers:{receiver}:ClientId: Two receivers are the same client");
            }
        }
        if (server)
        {
            bool isIssuer = false;
            try
            {
                // what an issuer lacks is said first: one without a host is not one whose metadata
                // is not at https
                JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer(oauth2.Issuer!);
                isIssuer = true;
                if (oauth2.IntrospectionEndpoint is null && oauth2.JwkSetUri is null)
                {
                    JwtAccessTokenSsfReceiverAuthenticator.MetadataLocations(oauth2.Issuer!, oauth2.InsecureUrls);
                }
            }
            catch (ArgumentException ex)
            {
                string message = ex.Message.Replace(" (Parameter 'issuer')", "", StringComparison.Ordinal);
                failures.Add($"{section}:OAuth2:Issuer: {message}"
                    + (isIssuer ? $"; set {section}:OAuth2:JwkSetUri, or allow the URL for development with {section}:OAuth2:InsecureUrls" : ""));
            }
            if (oauth2.IntrospectionEndpoint is not null && (string.IsNullOrWhiteSpace(oauth2.ClientId) || string.IsNullOrWhiteSpace(oauth2.ClientSecret)))
            {
                failures.Add($"{section}:OAuth2:IntrospectionEndpoint: Introspection needs the client the transmitter is, {section}:OAuth2:ClientId and ClientSecret");
            }
            foreach ((string setting, Uri? url) in new[] { ("JwkSetUri", oauth2.JwkSetUri), ("IntrospectionEndpoint", oauth2.IntrospectionEndpoint) })
            {
                if (url is not null && url.Scheme != Uri.UriSchemeHttps
                        && !(url.Scheme == Uri.UriSchemeHttp && SsfUrlPatterns.Matches(oauth2.InsecureUrls, url)))
                {
                    // the value is not named: a URL may carry credentials
                    failures.Add($"{section}:OAuth2:{setting}: must use https, or be allowed for development with {section}:OAuth2:InsecureUrls");
                }
            }
        }
        return (failures.Count == 0) ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Starts the delivery from the outbox with the host and stops it with it.
/// </summary>
internal sealed class SsfTransmitterHostedService(IServiceProvider services, IOptions<SsfTransmitterOptions> options,
        ILogger<SsfTransmitterHostedService> logger) : IHostedService
{
    private SsfTransmitter? _transmitter;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("The SSF transmitter is disabled ({Section}:Enabled=false)", SsfTransmitterOptions.ConfigurationSection);
            return;
        }
        SsfTransmitter transmitter = services.GetRequiredService<SsfTransmitter>();
        // made now, so that what cannot be made of the options stops the start
        services.GetRequiredService<SsfTransmitterEndpoints>();
        if (!options.Value.SubjectManagementEnabled && options.Value.DefaultSubjects != SsfTransmitterSettings.DefaultSubjectsAll)
        {
            // not refused: the application may register the subjects of the streams itself
            logger.LogWarning("{Section}:SubjectManagementEnabled=false with {Section}:DefaultSubjects=NONE: no receiver can add a subject, so a"
                + " stream gets events only of the subjects the application registers for it itself, and none until it does",
                SsfTransmitterOptions.ConfigurationSection, SsfTransmitterOptions.ConfigurationSection);
        }
        // the receivers of the configuration are registered with what it says of them, before
        // the first of them calls; what was registered while the application ran stays
        foreach ((string name, SsfTransmitterReceiverOptions receiver) in options.Value.Receivers)
        {
            try
            {
                await transmitter.Registrations.SaveAsync(receiver.ToRegistration(name), cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                throw new OptionsValidationException(nameof(SsfTransmitterOptions), typeof(SsfTransmitterOptions),
                    [SsfTransmitterOptions.ConfigurationSection + ":Receivers:" + name + ": " + ex.Message]);
            }
        }
        _transmitter = transmitter;
        _transmitter.Start();
        logger.LogInformation("SSF transmitter {Issuer} started (experimental, a proof of concept)", _transmitter.Settings.Issuer);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_transmitter is not null)
        {
            await _transmitter.StopAsync().ConfigureAwait(false);
            _transmitter = null;
        }
    }
}
