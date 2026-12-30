using EasySsf.Core.Event;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Transmitter;

namespace EasySsf.Receiver.Hosting;

/// <summary>
/// Configuration of the OpenID Shared Signals Framework (SSF) receiver, bound from the
/// <see cref="SsfReceiverDefaults.ConfigurationSection"/> section.
/// <para>
/// The settings of a transmitter (<see cref="SsfTransmitterOptions"/>) at <c>EasySsf:Receiver</c>
/// configure the <see cref="SsfTransmitter.DefaultName">default</see> transmitter;
/// <see cref="Transmitters"/> (<c>EasySsf:Receiver:Transmitters:&lt;name&gt;</c>) adds further
/// ones, each complete on its own. Everything else is shared by all transmitters.
/// </para>
/// </summary>
public sealed class SsfReceiverOptions : SsfTransmitterOptions
{
    /// <summary>
    /// Whether the SSF receiver is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Aliases for event type URIs, as <c>EasySsf:EventAliases</c> (<see cref="SsfOptions"/>), which
    /// is for the receiver and the transmitter of an application alike. Deprecated in favour of
    /// it, and removed in 0.11.0.
    /// </summary>
    public Dictionary<string, string> EventAliases { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The members of a complex subject the application interprets. A SET with a member a
    /// transmitter declared critical (<c>critical_subject_members</c>) that is not listed here is
    /// rejected. Empty, the default, means the members <see cref="SsfSubject"/> gives access to
    /// (user, session, device, application, tenant, org_unit, group): configuration binding adds to
    /// a list, so the defaults are not in the list itself.
    /// </summary>
    public List<string> UnderstoodSubjectMembers { get; } = [];

    /// <summary>
    /// The members the application interprets: <see cref="UnderstoodSubjectMembers"/>, or
    /// <see cref="SsfSubject.Members"/> if none are configured.
    /// </summary>
    public IReadOnlyList<string> EffectiveUnderstoodSubjectMembers => (UnderstoodSubjectMembers.Count > 0) ? UnderstoodSubjectMembers : SsfSubject.Members;

    /// <summary>
    /// Further transmitters by name, each with the settings of a transmitter. The settings at
    /// <c>EasySsf:Receiver</c> configure the transmitter named <c>default</c>.
    /// </summary>
    public Dictionary<string, SsfTransmitterOptions> Transmitters { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Outbound HTTP calls to the transmitter.
    /// </summary>
    public SsfHttpOptions Http { get; } = new();

    /// <summary>
    /// Metrics.
    /// </summary>
    public SsfMetricsOptions Metrics { get; } = new();

    /// <summary>
    /// De-duplication of SETs by <c>jti</c>.
    /// </summary>
    public SsfDedupOptions Dedup { get; } = new();

    /// <summary>
    /// Revocation of access tokens and authentication cookies by security events.
    /// </summary>
    public SsfRevocationOptions Revocation { get; } = new();

    /// <summary>
    /// Termination of server-side sessions by security events.
    /// </summary>
    public SsfSessionTerminationOptions SessionTermination { get; } = new();

    /// <summary>
    /// The database stores of <c>EasySsf.Receiver.Data</c>, when the application added them.
    /// </summary>
    public SsfDataOptions Data { get; } = new();

    /// <summary>
    /// What an event does, by event type (alias or URI): the name of an action. To the local
    /// sessions of an application with an <c>ISsfSessionTerminator</c>:
    /// <c>TerminateSession</c> ends the session the event names, or all sessions of its user if
    /// it names none; <c>LogoutUser</c> ends all sessions of the user; <c>RequireAuthentication</c>
    /// makes the user log in again and keeps the session; <c>Log</c> logs the event and its
    /// subject and changes nothing. In any application: <c>Ignore</c> does nothing, which also
    /// takes a default away, and any other name is that of an <c>ISsfEventAction</c> service of
    /// the application. Entries add to <see cref="DefaultEventActions"/>; a key that is no event
    /// type fails the start. Names are read whatever their case and with or without hyphens.
    /// </summary>
    public Dictionary<string, string> EventActions { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What events do unless <see cref="EventActions"/> says otherwise: <c>CaepSessionRevoked</c>
    /// terminates the session, <c>CaepCredentialChange</c> logs the user out.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DefaultEventActions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CaepSessionRevoked"] = SsfEventActions.TerminateSession,
        ["CaepCredentialChange"] = SsfEventActions.LogoutUser,
    };

    /// <summary>
    /// What every event type does, by its URI: <see cref="DefaultEventActions"/> and the entries
    /// of <see cref="EventActions"/> with the names of their actions normalized
    /// (<see cref="SsfEventActions.Normalize"/>), and in place of the events of
    /// <c>terminate-session</c> and <c>logout-user</c> those of the lists of
    /// <see cref="SessionTermination"/> that were there before, where one of them is set. An alias
    /// is found whatever its case is, as an environment variable does not keep it
    /// (<c>EASYSSF__RECEIVER__EVENTACTIONS__CAEPSESSIONREVOKED</c>); such an entry goes before one
    /// that writes the alias as it is.
    /// </summary>
    /// <returns>the name of the action of each event type URI; no entry for <c>ignore</c></returns>
    /// <exception cref="SsfReceiverConfigurationException">
    /// if a key of <see cref="EventActions"/> is no event type, neither a URI nor an alias
    /// </exception>
    public IReadOnlyDictionary<string, string> ResolvedEventActions()
    {
        // by URI: an alias and its URI are one event type
        OrderedDictionary<string, string> resolved = new(StringComparer.Ordinal);
        foreach ((string eventType, string action) in DefaultEventActions)
        {
            resolved[SsfEventTypes.Resolve(eventType)] = action;
        }
        IReadOnlyDictionary<string, string> configured;
        try
        {
            configured = SsfEventActionHandler.ResolveActionNames(EventActions);
        }
        catch (SsfUnknownEventTypeException ex)
        {
            throw new SsfReceiverConfigurationException(SsfReceiverDefaults.ConfigurationSection + ":EventActions:" + ex.EventType, ex.Action, ex.Message);
        }
        // in the place of a default, and behind the defaults otherwise
        foreach ((string uri, string action) in configured)
        {
            resolved[uri] = action;
        }
        if (SessionTermination.UserEventTypes.Count > 0)
        {
            Remove(resolved, SsfEventActions.LogoutUser);
            foreach (string eventType in SessionTermination.UserEventTypes)
            {
                resolved[SsfEventTypes.Resolve(eventType)] = SsfEventActions.LogoutUser;
            }
        }
        if (SessionTermination.SessionEventTypes.Count > 0)
        {
            Remove(resolved, SsfEventActions.TerminateSession);
            foreach (string eventType in SessionTermination.SessionEventTypes)
            {
                // an event type of both lists did both until 0.9.0, which ended all sessions of
                // the user: the list of sessions does not take that away from an event that logs
                // the user out, by a list or by its default
                string uri = SsfEventTypes.Resolve(eventType);
                if (!resolved.TryGetValue(uri, out string? mapped) || mapped != SsfEventActions.LogoutUser)
                {
                    resolved[uri] = SsfEventActions.TerminateSession;
                }
            }
        }
        Remove(resolved, SsfEventActions.Ignore);
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(resolved);
    }

    /// <summary>
    /// The entries of <see cref="ResolvedEventActions"/> that are not what the defaults say: what
    /// the configuration names for itself. An entry that says what a default says is not told
    /// from the default.
    /// </summary>
    /// <returns>the name of the action of each such event type URI</returns>
    public IReadOnlyDictionary<string, string> ConfiguredEventActions()
    {
        Dictionary<string, string> configured = new(ResolvedEventActions(), StringComparer.Ordinal);
        foreach ((string eventType, string action) in DefaultEventActions)
        {
            ((ICollection<KeyValuePair<string, string>>)configured).Remove(new KeyValuePair<string, string>(SsfEventTypes.Resolve(eventType), action));
        }
        return configured;
    }

    private static void Remove(OrderedDictionary<string, string> actions, string action)
    {
        foreach (string eventType in actions.Where(entry => entry.Value == action).Select(entry => entry.Key).ToList())
        {
            actions.Remove(eventType);
        }
    }

    /// <summary>
    /// Whether the default transmitter is configured: an issuer is set at <c>EasySsf:Receiver</c>.
    /// </summary>
    public bool HasDefaultTransmitter => !string.IsNullOrWhiteSpace(TransmitterIssuer);

    /// <summary>
    /// The transmitters that are configured, by name: the default one if its issuer is set, and the
    /// named ones.
    /// </summary>
    /// <exception cref="SsfReceiverConfigurationException">
    /// if a named transmitter is called <c>default</c> while the default transmitter is configured
    /// as well, or has no name
    /// </exception>
    public IReadOnlyDictionary<string, SsfTransmitterOptions> ConfiguredTransmitters()
    {
        OrderedDictionary<string, SsfTransmitterOptions> configured = new(StringComparer.Ordinal);
        if (HasDefaultTransmitter)
        {
            configured[SsfTransmitter.DefaultName] = this;
        }
        foreach ((string name, SsfTransmitterOptions transmitter) in Transmitters)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SsfReceiverConfigurationException(SsfReceiverDefaults.ConfigurationSection + ":Transmitters", null,
                    "A transmitter under " + SsfReceiverDefaults.ConfigurationSection + ":Transmitters needs a name");
            }
            if (name == SsfTransmitter.DefaultName && HasDefaultTransmitter)
            {
                throw new SsfReceiverConfigurationException(SsfReceiverDefaults.ConfigurationSection + ":Transmitters", name,
                    $"The transmitter named '{SsfTransmitter.DefaultName}' is the one configured at {SsfReceiverDefaults.ConfigurationSection},"
                        + $" it cannot be configured under {SsfReceiverDefaults.ConfigurationSection}:Transmitters as well");
            }
            configured[name] = transmitter;
        }
        return configured;
    }
}

/// <summary>
/// Outbound HTTP calls to the transmitter.
/// </summary>
public sealed class SsfHttpOptions
{
    /// <summary>
    /// Timeout for calls to the transmitter, 5 seconds by default. A long poll waits for its hold
    /// time plus a margin regardless.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// <c>User-Agent</c> header for calls to the transmitter. None is sent when not set.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// The largest response body accepted from the transmitter, in bytes, 4 MiB by default:
    /// metadata, JWK Set, token, stream configuration and poll responses come nowhere near it, so
    /// a larger one is a fault or an attack. It fails the call as if the transmitter were
    /// unavailable instead of being buffered. Applied as
    /// <see cref="HttpClient.MaxResponseContentBufferSize"/> of the receiver's HTTP clients.
    /// </summary>
    public long MaxResponseSize { get; set; } = DefaultMaxResponseSize;

    /// <summary>
    /// The default of <see cref="MaxResponseSize"/>, 4 MiB.
    /// </summary>
    public const long DefaultMaxResponseSize = 4L * 1024 * 1024;
}

/// <summary>
/// Metrics of the receiver.
/// </summary>
public sealed class SsfMetricsOptions
{
    /// <summary>
    /// Whether received SETs and polls are recorded with <c>System.Diagnostics.Metrics</c>. The
    /// <c>IMeterFactory</c> this needs comes with the HTTP client factory, so metrics are on unless
    /// switched off here.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// The database stores of <c>EasySsf.Receiver.Data</c>, which keep processed SETs, revocations and
/// the acknowledgements a poller owes in the database of the application, shared by all its
/// instances. They take effect when the application adds them with <c>AddDatabaseStores()</c>.
/// </summary>
public sealed class SsfDataOptions
{
    /// <summary>
    /// Whether the database stores are used. <see langword="false"/> keeps the state of the receiver
    /// in memory although the stores were added, for example in a test environment.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When to create the tables and apply the numbered migrations of their schema: for embedded
    /// databases (SQLite) only, which is the default, always, or never.
    /// </summary>
    public SsfSchemaInitialization InitializeSchema { get; set; } = SsfSchemaInitialization.Embedded;

    /// <summary>
    /// Prefix of the names of the tables, <c>EASYSSF_</c> by default. Letters, digits, <c>_</c> and
    /// <c>.</c> (for a schema) only.
    /// </summary>
    public string TablePrefix { get; set; } = "EASYSSF_";

    /// <summary>
    /// The database to take the one of the application for, where it is compatible with another
    /// and is known under a name of its own, or under none: <c>PostgreSql</c>, <c>MySql</c>,
    /// <c>MariaDb</c>, <c>Oracle</c>, <c>SqlServer</c> or <c>Sqlite</c>. The tables and statements
    /// are the ones of that database. By default the one the provider of the connections names.
    /// </summary>
    public EasySsf.Core.Data.SsfDbDatabase? Database { get; set; }

    /// <summary>
    /// How often expired rows (processed SETs past <c>Dedup:Retention</c>, revocations past
    /// <c>Revocation:Ttl</c>, acknowledgements past <see cref="AckRetention"/>) are purged. The
    /// stores also purge when they are written to; zero turns the periodic cleanup off. 15 minutes
    /// by default.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long the store keeps an acknowledgement a polling receiver owes its transmitter if no
    /// poll request manages to deliver it. 7 days by default.
    /// </summary>
    public TimeSpan AckRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How many acknowledgements one DELETE of the store removes at once; databases limit the
    /// parameters of a statement. 100 by default.
    /// </summary>
    public int AckDeleteBatchSize { get; set; } = 100;
}

/// <summary>
/// When the database stores create their tables.
/// </summary>
public enum SsfSchemaInitialization
{
    /// <summary>
    /// Only in an embedded database (SQLite), which has no migration tool of its own.
    /// </summary>
    Embedded,

    /// <summary>
    /// On every start: the tables are created where they are missing and the migrations a database
    /// has not seen are applied and noted in the version table (<c>EASYSSF_SCHEMA_VERSION</c>). On
    /// MySQL and MariaDB one of them rebuilds the tables, so that identifiers are compared exactly.
    /// </summary>
    Always,

    /// <summary>
    /// Never: the application creates the tables, with the SQL that ships with the stores. A missing
    /// or outdated table fails the start with the statements to run, and so does a version table
    /// that says the tables are behind this release.
    /// </summary>
    Never,
}

/// <summary>
/// De-duplication of SETs by <c>jti</c>.
/// </summary>
public sealed class SsfDedupOptions
{
    /// <summary>
    /// Whether SETs that were already processed are skipped.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Number of SET identifiers the in-memory store remembers.
    /// </summary>
    public int Capacity { get; set; } = 10_000;

    /// <summary>
    /// How long a durable store remembers a processed SET. Has to cover the time the transmitter
    /// keeps trying to deliver a SET.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a SET counts as being handled by the instance that claimed it without renewing the
    /// claim, which it does every third of this time while its handlers run. Another instance that
    /// receives the SET in that time leaves it for a redelivery; after it, the claim counts as
    /// abandoned by a crashed instance and the SET is handled again.
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Revocation of access tokens and authentication cookies by security events: the
/// <c>ISsfTokenRevocationStore</c> and the handler that fills it. A JwtBearer scheme with
/// <c>UseSsfTokenRevocation()</c> and a cookie scheme with <c>UseSsfSessionRevocation()</c> consult
/// the store. The Java starter calls this the resource server integration.
/// </summary>
public sealed class SsfRevocationOptions
{
    /// <summary>
    /// The event types that revoke sessions when <see cref="SessionEventTypes"/> is left empty:
    /// <c>CaepSessionRevoked</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultSessionEventTypes = ["CaepSessionRevoked"];

    /// <summary>
    /// Whether revocations are recorded and tokens of revoked sessions and subjects rejected.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Event types (alias or URI) that revoke the session they name, or all tokens of the user issued
    /// up to the event if they name none. Empty, the default, means
    /// <see cref="DefaultSessionEventTypes"/>.
    /// </summary>
    public List<string> SessionEventTypes { get; } = [];

    /// <summary>
    /// Event types (alias or URI) that revoke all tokens of the user they name, issued up to the
    /// event, whether or not the event names a session; for example <c>CaepCredentialChange</c> for
    /// an application whose sessions are cookies. None by default.
    /// </summary>
    public List<string> UserEventTypes { get; } = [];

    /// <summary>
    /// How long a revocation is remembered. Must be at least the maximum lifetime of the access
    /// tokens and cookies it guards, or a revoked token becomes usable again when the revocation is
    /// forgotten. 24 hours by default; <c>AddSsfSessionRevocation()</c> refuses a cookie scheme whose
    /// <c>ExpireTimeSpan</c> is longer.
    /// </summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// The session event types: <see cref="SessionEventTypes"/>, or <see cref="DefaultSessionEventTypes"/>
    /// if none are configured.
    /// </summary>
    public IReadOnlyList<string> EffectiveSessionEventTypes => (SessionEventTypes.Count > 0) ? SessionEventTypes : DefaultSessionEventTypes;
}

/// <summary>
/// Termination of server-side sessions by security events, through the
/// <c>ISsfSessionTerminator</c> the application registers. Without one, nothing is terminated:
/// stateless authentication cookies are rejected by the revocation check instead. The Java starter
/// calls this the OIDC client integration.
/// </summary>
public sealed class SsfSessionTerminationOptions
{
    /// <summary>
    /// The event types that terminate sessions when <see cref="SessionEventTypes"/> is left empty:
    /// <c>CaepSessionRevoked</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultSessionEventTypes = ["CaepSessionRevoked"];

    /// <summary>
    /// The event types that terminate the sessions of a user when <see cref="UserEventTypes"/> is
    /// left empty: <c>CaepCredentialChange</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultUserEventTypes = ["CaepCredentialChange"];

    /// <summary>
    /// Whether local sessions are terminated when a matching event is received and an
    /// <c>ISsfSessionTerminator</c> is registered.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Deprecated, use <c>EasySsf:Receiver:EventActions</c>; removed in 0.11.0. Event types (alias
    /// or URI) that terminate the sessions identified by the event's subject (session id and / or
    /// user). If set, it replaces the events mapped to <c>TerminateSession</c>.
    /// </summary>
    public List<string> SessionEventTypes { get; } = [];

    /// <summary>
    /// Deprecated, use <c>EasySsf:Receiver:EventActions</c>; removed in 0.11.0. Event types (alias
    /// or URI) that terminate all sessions of the user identified by the event's subject. If set,
    /// it replaces the events mapped to <c>LogoutUser</c>.
    /// </summary>
    public List<string> UserEventTypes { get; } = [];

    /// <summary>
    /// Attributes of the <c>scim</c> subject of a SCIM Event (RFC 9967) and the claim of the
    /// logged-in user each is compared with, e.g. <c>externalId: sub</c>. A multi-valued attribute
    /// such as <c>emails</c> matches if any of its values does. The subject matches if any pair does.
    /// Empty, the default, means <c>SsfSubjectClaimsMatcher.DefaultScimAttributeClaims</c>.
    /// </summary>
    public Dictionary<string, string> ScimAttributeClaims { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string> EffectiveSessionEventTypes => (SessionEventTypes.Count > 0) ? SessionEventTypes : DefaultSessionEventTypes;

    public IReadOnlyList<string> EffectiveUserEventTypes => (UserEventTypes.Count > 0) ? UserEventTypes : DefaultUserEventTypes;

    /// <summary>
    /// The attribute-claim pairs a <c>scim</c> subject is matched by: <see cref="ScimAttributeClaims"/>,
    /// or the defaults of <c>SsfSubjectClaimsMatcher</c> if none are configured.
    /// </summary>
    public IReadOnlyDictionary<string, string> EffectiveScimAttributeClaims
        => (ScimAttributeClaims.Count > 0) ? ScimAttributeClaims : Receiver.Session.SsfSubjectClaimsMatcher.DefaultScimAttributeClaims;
}
