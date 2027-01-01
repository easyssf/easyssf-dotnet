using System.Collections.Concurrent;

namespace EasySsf.Transmitter.Registry;

/// <summary>
/// Finds the transmitter with an issuer. An application with one transmitter, or a handful that
/// are known when it starts, uses <see cref="SsfTransmitters"/>. One with many tenants, or tenants
/// that come and go, resolves them itself: from a database, building the transmitter of a tenant
/// when it is first asked for.
/// <para>
/// The endpoints ask once or twice for every request, so an implementation that looks something
/// up keeps what it found.
/// </para>
/// </summary>
public interface ISsfTransmitterResolver
{
    /// <summary>
    /// The transmitter with an issuer.
    /// </summary>
    /// <param name="issuer">
    /// the issuer of a transmitter as its settings have it: an https URL without a slash at its
    /// end, with the host in lower case and the port only if it is not 443
    /// </param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the transmitter, <see langword="null"/> if there is none with that issuer</returns>
    ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default);
}

/// <summary>
/// Takes transmitters in and out of service while the application runs: when a tenant is set up,
/// when its settings or its signing key change, when it leaves. The counterpart of
/// <see cref="ISsfTransmitterResolver"/>, which finds what was registered;
/// <see cref="SsfTransmitters"/> is both.
/// </summary>
public interface ISsfTransmitterRegistrar
{
    /// <summary>
    /// Registers a transmitter under its issuer: requests below that issuer are answered by it
    /// from now on.
    /// </summary>
    /// <param name="transmitter">the transmitter</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="ArgumentException">
    /// if a transmitter is registered with that issuer already; unregister it first to replace it
    /// </exception>
    ValueTask RegisterAsync(SsfTransmitter transmitter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the transmitter with an issuer out of service: requests below that issuer are no
    /// longer answered. The transmitter is not disposed, and its streams and what waits for them
    /// stay in the stores.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the transmitter, for the caller to dispose; <see langword="null"/> if none was registered with that issuer</returns>
    ValueTask<SsfTransmitter?> UnregisterAsync(string issuer, CancellationToken cancellationToken = default);

    /// <summary>
    /// The transmitters that are in service here, for whoever has to reach them all: to dispose
    /// them when the application stops, or to show them. In no particular order; one that is
    /// registered or unregistered meanwhile may or may not be among them. A registrar that does
    /// not keep them, one that only passes them on, has none, which is the default.
    /// </summary>
    IReadOnlyCollection<SsfTransmitter> All => [];
}

/// <summary>
/// Holds transmitters in memory by their issuer: the <see cref="ISsfTransmitterResolver"/> and
/// <see cref="ISsfTransmitterRegistrar"/> for transmitters that are known to this instance of the
/// application. What <see cref="SsfTransmitters"/> uses unless it is given others.
/// </summary>
public sealed class InMemorySsfTransmitterRegistry : ISsfTransmitterResolver, ISsfTransmitterRegistrar
{
    // by the issuer code point for code point: two issuers that differ in how a character of
    // their path is written are two
    private readonly ConcurrentDictionary<string, SsfTransmitter> _transmitters = new(StringComparer.Ordinal);

    /// <summary>
    /// The issuer as the endpoints ask for it: the host in lower case and without the port of its
    /// scheme, whichever way the settings of a transmitter have it. The path stays as it is.
    /// </summary>
    private static string Key(string issuer)
    {
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out Uri? uri) || uri.Host.Length == 0)
        {
            return issuer;
        }
        int authority = issuer.IndexOf("://", StringComparison.Ordinal) + 3;
        int path = issuer.IndexOf('/', authority);
        return uri.Scheme + "://" + uri.IdnHost.ToLowerInvariant() + (uri.IsDefaultPort ? "" : ":" + uri.Port) + ((path < 0) ? "" : issuer[path..].TrimEnd('/'));
    }

    /// <inheritdoc/>
    public ValueTask RegisterAsync(SsfTransmitter transmitter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transmitter);
        if (!_transmitters.TryAdd(Key(transmitter.Settings.Issuer), transmitter))
        {
            throw new ArgumentException("There is a transmitter with that issuer already", nameof(transmitter));
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<SsfTransmitter?> UnregisterAsync(string issuer, CancellationToken cancellationToken = default)
    {
        SsfTransmitter? removed = null;
        if (issuer is not null)
        {
            _transmitters.TryRemove(Key(issuer), out removed);
        }
        return ValueTask.FromResult(removed);
    }

    /// <inheritdoc/>
    public ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult((issuer is not null) ? _transmitters.GetValueOrDefault(Key(issuer)) : null);
    }

    /// <summary>
    /// The transmitters that are registered, in no particular order, as they were when this was
    /// read.
    /// </summary>
    public IReadOnlyCollection<SsfTransmitter> All => [.. _transmitters.Values];
}

/// <summary>
/// The transmitters of an application: the one object to find a transmitter by its issuer and to
/// take transmitters in and out of service, whatever is behind it. Most applications have one
/// transmitter. An application with tenants has one for each: every tenant is an issuer of its
/// own, with its settings, its signing key and its streams, reached under a host or a path of its
/// own (SSF 1.0, section 7.2).
/// <para>
/// By default the transmitters are held in memory (<see cref="InMemorySsfTransmitterRegistry"/>).
/// An application that keeps its tenants elsewhere gives its own
/// <see cref="ISsfTransmitterResolver"/> and <see cref="ISsfTransmitterRegistrar"/>, which this
/// delegates to: one that resolves tenants from a database, one that tells the other instances of
/// the application of a change.
/// </para>
/// </summary>
public sealed class SsfTransmitters : ISsfTransmitterResolver, ISsfTransmitterRegistrar
{
    private readonly ISsfTransmitterResolver _resolver;

    private readonly ISsfTransmitterRegistrar _registrar;

    /// <summary>
    /// Transmitters held in memory.
    /// </summary>
    public SsfTransmitters()
        : this(new InMemorySsfTransmitterRegistry())
    {
    }

    private SsfTransmitters(InMemorySsfTransmitterRegistry registry)
        : this(registry, registry)
    {
    }

    /// <param name="resolver">finds the transmitter with an issuer</param>
    /// <param name="registrar">takes transmitters in and out of service; what it registers the resolver has to find</param>
    public SsfTransmitters(ISsfTransmitterResolver resolver, ISsfTransmitterRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(registrar);
        _resolver = resolver;
        _registrar = registrar;
    }

    /// <summary>
    /// The given transmitters, held in memory.
    /// </summary>
    /// <exception cref="ArgumentException">if two of them have the same issuer</exception>
    public static SsfTransmitters Of(params SsfTransmitter[] transmitters)
    {
        ArgumentNullException.ThrowIfNull(transmitters);
        InMemorySsfTransmitterRegistry registry = new();
        foreach (SsfTransmitter transmitter in transmitters)
        {
            // in memory: done when it returns
            registry.RegisterAsync(transmitter).GetAwaiter().GetResult();
        }
        return new SsfTransmitters(registry);
    }

    /// <inheritdoc/>
    public ValueTask RegisterAsync(SsfTransmitter transmitter, CancellationToken cancellationToken = default)
    {
        return _registrar.RegisterAsync(transmitter, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<SsfTransmitter?> UnregisterAsync(string issuer, CancellationToken cancellationToken = default)
    {
        return _registrar.UnregisterAsync(issuer, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default)
    {
        return _resolver.ResolveAsync(issuer, cancellationToken);
    }

    /// <summary>
    /// The transmitters that are in service, as the <see cref="ISsfTransmitterRegistrar"/> behind
    /// this knows them: all of them where they are held in memory. Not disposed by this; whoever
    /// made a transmitter disposes it.
    /// </summary>
    public IReadOnlyCollection<SsfTransmitter> All => _registrar.All;
}
