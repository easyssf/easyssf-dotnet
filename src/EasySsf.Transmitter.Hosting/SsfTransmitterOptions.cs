using EasySsf.Core;
using EasySsf.Core.Stream;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Hosting;

/// <summary>
/// The transmitter of an application, bound from the configuration section
/// <c>EasySsf:Transmitter</c>. Experimental, as the transmitter itself.
/// </summary>
public sealed class SsfTransmitterOptions
{
    /// <summary>
    /// The configuration section the options are bound from.
    /// </summary>
    public const string ConfigurationSection = "EasySsf:Transmitter";

    /// <summary>
    /// Whether the application is a transmitter. Off, no endpoint is mapped and nothing is delivered.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The issuer of the transmitter: an <c>https</c> URL with a host and without query or
    /// fragment, <c>http</c> on a loopback address only. Its path is where the endpoints are.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// The event types the transmitter can send (alias or URI). Empty, the default, means those of
    /// CAEP, RISC and SCIM Events the library has a constant for.
    /// </summary>
    public List<string> EventsSupported { get; } = [];

    /// <summary>
    /// The delivery methods the transmitter offers. Empty, the default, means push and poll.
    /// </summary>
    public List<SsfDeliveryMethod> DeliveryMethods { get; } = [];

    /// <summary>
    /// The <c>spec_urn</c>s of the <c>authorization_schemes</c> in the metadata. Empty, the
    /// default, means a bearer token, <c>urn:ietf:rfc:6750</c>.
    /// </summary>
    public List<string> AuthorizationSchemes { get; } = [];

    /// <summary>
    /// The versions of the protocol the transmitter speaks. Empty, the default, means SSF 1.0
    /// alone. With <c>SseCaep</c> next to <c>Ssf10</c> it publishes the metadata of the legacy
    /// profile as well, and the receivers with that <c>Profile</c> get streams and SETs in the
    /// shape of the drafts.
    /// </summary>
    public List<SsfProfile> Profiles { get; } = [];

    /// <summary>
    /// Whether a new stream has all subjects, <c>ALL</c>, or none, <c>NONE</c>.
    /// </summary>
    public string DefaultSubjects { get; set; } = SsfTransmitterSettings.DefaultSubjectsAll;

    /// <summary>
    /// Whether receivers add subjects to their streams and remove them. Off, the transmitter has
    /// no Add Subject and no Remove Subject Endpoint and its metadata names none. With
    /// <c>DefaultSubjects</c> <c>NONE</c> a stream then gets the events of the subjects the
    /// application registers for it itself only.
    /// </summary>
    public bool SubjectManagementEnabled { get; set; } = true;

    /// <summary>
    /// How many streams a receiver may have.
    /// </summary>
    public int MaxStreamsPerReceiver { get; set; } = 1;

    /// <summary>
    /// The most SETs a poll hands out.
    /// </summary>
    public int MaxPollEvents { get; set; } = 100;

    /// <summary>
    /// How long a receiver has to wait between two verification requests for a stream.
    /// </summary>
    public TimeSpan MinVerificationInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Whether a stream gets a verification event when it was created, without its receiver
    /// asking for one.
    /// </summary>
    public bool VerifyStreamAfterCreation { get; set; }

    /// <summary>
    /// How long that verification event waits before it is pushed: the receiver first has to read
    /// the answer that tells it the stream.
    /// </summary>
    public TimeSpan VerifyStreamAfterCreationDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// After how long without a poll or a call of the stream management API by its receiver a
    /// stream is paused, disabled or deleted (<c>inactivity_timeout</c>, SSF 1.0, section 8.1.1);
    /// not set for never. A second at least.
    /// </summary>
    public TimeSpan? InactivityTimeout { get; set; }

    /// <summary>
    /// What becomes of a stream whose receiver was not seen for <see cref="InactivityTimeout"/>:
    /// <c>Pause</c>, <c>Disable</c> or <c>Delete</c>.
    /// </summary>
    public SsfInactivityAction InactivityAction { get; set; } = SsfInactivityAction.Pause;

    /// <summary>
    /// The <c>http</c> URLs the transmitter pushes to, for development: a URL, a URL with <c>*</c>
    /// at its end, or <c>http://*</c> for any. Everything else is pushed to over <c>https</c> only.
    /// </summary>
    public List<string> InsecurePushEndpointUrls { get; } = [];

    /// <summary>
    /// How the outbox delivers.
    /// </summary>
    public SsfTransmitterOutboxOptions Outbox { get; } = new();

    /// <summary>
    /// The key SETs are signed with.
    /// </summary>
    public SsfTransmitterSigningOptions Signing { get; } = new();

    /// <summary>
    /// The receivers, by name: with a fixed access token, or as a client of the authorization
    /// server of <see cref="OAuth2"/>.
    /// </summary>
    public Dictionary<string, SsfTransmitterReceiverOptions> Receivers { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The authorization server whose access tokens receivers call with.
    /// </summary>
    public SsfTransmitterOAuth2Options OAuth2 { get; } = new();

    internal IReadOnlyList<SsfDeliveryMethod> EffectiveDeliveryMethods
        => (DeliveryMethods.Count > 0) ? DeliveryMethods : [SsfDeliveryMethod.Push, SsfDeliveryMethod.Poll];

    internal IReadOnlyList<SsfProfile> EffectiveProfiles => (Profiles.Count > 0) ? Profiles : [SsfProfile.Ssf10];

    /// <summary>
    /// The metrics of the transmitter.
    /// </summary>
    public SsfTransmitterMetricsOptions Metrics { get; } = new();

    /// <summary>
    /// The endpoints of the transmitter.
    /// </summary>
    public SsfTransmitterEndpointsOptions Endpoints { get; } = new();

    /// <summary>
    /// The settings of the transmitter these options say.
    /// </summary>
    /// <exception cref="ArgumentException">if the issuer is missing or not acceptable</exception>
    public SsfTransmitterSettings ToSettings(TimeProvider? timeProvider = null)
    {
        SsfTransmitterSettings defaults = new(Issuer ?? throw new ArgumentException("The issuer of the transmitter must be configured"));
        return new SsfTransmitterSettings(defaults.Issuer)
        {
            EventsSupported = (EventsSupported.Count > 0) ? [.. EventsSupported] : defaults.EventsSupported,
            DeliveryMethods = EffectiveDeliveryMethods,
            Profiles = EffectiveProfiles,
            AuthorizationSchemes = (AuthorizationSchemes.Count > 0) ? [.. AuthorizationSchemes] : defaults.AuthorizationSchemes,
            DefaultSubjects = DefaultSubjects,
            SubjectManagementEnabled = SubjectManagementEnabled,
            MaxStreamsPerReceiver = MaxStreamsPerReceiver,
            MaxPollEvents = MaxPollEvents,
            MinVerificationInterval = MinVerificationInterval,
            VerifyStreamAfterCreation = VerifyStreamAfterCreation,
            VerifyStreamAfterCreationDelay = VerifyStreamAfterCreationDelay,
            InactivityTimeout = InactivityTimeout,
            InactivityAction = InactivityAction,
            InsecurePushEndpointPatterns = [.. InsecurePushEndpointUrls],
            Outbox = new SsfOutboxSettings
            {
                Interval = Outbox.Interval,
                DeliveryConcurrency = Outbox.DeliveryConcurrency,
                TickBudget = Outbox.TickBudget,
                PendingMaxAge = (Outbox.PendingMaxAge > TimeSpan.Zero) ? Outbox.PendingMaxAge : null,
                DeliveredRetention = Outbox.DeliveredRetention,
                DeadLetterRetention = Outbox.DeadLetterRetention,
                PushTimeout = Outbox.PushTimeout,
            },
            TimeProvider = timeProvider ?? TimeProvider.System,
        };
    }
}

/// <summary>
/// The endpoints of the transmitter.
/// </summary>
public sealed class SsfTransmitterEndpointsOptions
{
    /// <summary>
    /// Cross-Origin Resource Sharing for the public documents of the transmitter.
    /// </summary>
    public SsfTransmitterCorsOptions Cors { get; } = new();
}

/// <summary>
/// Cross-Origin Resource Sharing for the public documents of the transmitter.
/// </summary>
public sealed class SsfTransmitterCorsOptions
{
    /// <summary>
    /// Whether the metadata and the JWK Set may be read from a page of another origin. The
    /// endpoints a receiver authenticates for never permit it.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// How the outbox of the transmitter delivers.
/// </summary>
public sealed class SsfTransmitterOutboxOptions
{
    /// <summary>
    /// How often the outbox is looked through for what is due.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// To how many streams SETs are pushed at the same time, one by default; the SETs of one stream
    /// go out one after another whatever this is.
    /// </summary>
    public int DeliveryConcurrency { get; set; } = 1;

    /// <summary>
    /// How long one look through the outbox may push before it leaves the rest to the next; no
    /// limit unless set.
    /// </summary>
    public TimeSpan? TickBudget { get; set; }

    /// <summary>
    /// How long a SET may wait for its receiver before it is given up, three days by default; zero
    /// for as long as it takes.
    /// </summary>
    public TimeSpan PendingMaxAge { get; set; } = TimeSpan.FromDays(3);

    /// <summary>
    /// How long a delivered SET is kept, so that a repeated publication under its key finds it.
    /// </summary>
    public TimeSpan DeliveredRetention { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a SET that was given up or refused is kept.
    /// </summary>
    public TimeSpan DeadLetterRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long one push may take.
    /// </summary>
    public TimeSpan PushTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The key SETs are signed with. Without one a key is generated when the application starts,
/// which is lost when it stops: for development only, and logged with a warning.
/// </summary>
public sealed class SsfTransmitterSigningOptions
{
    /// <summary>
    /// The private key in PEM format, an RSA key of 2048 bits at least or an elliptic curve key
    /// (P-256, P-384, P-521): a file, or the PEM text itself. A secret.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// The password of an encrypted key. A secret.
    /// </summary>
    public string? KeyPassword { get; set; }

    /// <summary>
    /// The <c>kid</c> of the key in the JWK Set and in the header of the SETs.
    /// </summary>
    public string KeyId { get; set; } = "ssf-1";
}

/// <summary>
/// Metrics of the transmitter.
/// </summary>
public sealed class SsfTransmitterMetricsOptions
{
    /// <summary>
    /// Whether what the transmitter does is recorded with <c>System.Diagnostics.Metrics</c>, on
    /// the meter <c>EasySsf.Transmitter</c>. The <c>IMeterFactory</c> this needs comes with the
    /// HTTP client factory, so metrics are on unless switched off here.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// A receiver of the transmitter.
/// </summary>
public sealed class SsfTransmitterReceiverOptions
{
    /// <summary>
    /// The fixed bearer token the receiver calls with. A secret.
    /// </summary>
    public string? AccessToken { get; set; }

    /// <summary>
    /// What the receiver may do with its fixed token: <c>Manage</c>, the default, or <c>Read</c>.
    /// A receiver that is a client has what the scopes of its token say.
    /// </summary>
    public SsfReceiverAccess Access { get; set; } = SsfReceiverAccess.Manage;

    /// <summary>
    /// The client the receiver is at the authorization server of <c>OAuth2</c>.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// What the receiver is, for whoever operates the transmitter.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// The audiences of the SETs for the receiver, the <c>aud</c> of its streams; none for the
    /// one the transmitter gives every receiver, its name.
    /// </summary>
    public List<string> Audience { get; } = [];

    /// <summary>
    /// The event types the receiver may get, as aliases or URIs; none if it may get all the
    /// transmitter supports.
    /// </summary>
    public List<string> Events { get; } = [];

    /// <summary>
    /// The delivery methods the receiver may ask for, <c>Push</c> and <c>Poll</c>; none if it may
    /// ask for all the transmitter offers.
    /// </summary>
    public List<SsfDeliveryMethod> DeliveryMethods { get; } = [];

    /// <summary>
    /// Where the transmitter may push the SETs of the receiver: a URL, or a URL with <c>*</c> at
    /// its end. None if it may push wherever the receiver says, within what the transmitter
    /// pushes to at all.
    /// </summary>
    public List<string> PushEndpointPatterns { get; } = [];

    /// <summary>
    /// How long this receiver has to wait between two verification requests, in place of
    /// <c>MinVerificationInterval</c> of the transmitter; zero for no limit.
    /// </summary>
    public TimeSpan? MinVerificationInterval { get; set; }

    /// <summary>
    /// The status a stream of this receiver has when it was created: <c>Enabled</c>, the default,
    /// <c>Paused</c> or <c>Disabled</c>.
    /// </summary>
    public SsfStreamState? DefaultStreamStatus { get; set; }

    /// <summary>
    /// After how long without activity of this receiver its stream expires, in place of
    /// <c>InactivityTimeout</c> of the transmitter; zero for never.
    /// </summary>
    public TimeSpan? InactivityTimeout { get; set; }

    /// <summary>
    /// Whether a stream of this receiver gets a verification event when it was created, in place
    /// of <c>VerifyStreamAfterCreation</c> of the transmitter.
    /// </summary>
    public bool? VerifyStreamAfterCreation { get; set; }

    /// <summary>
    /// Whether a stream of this receiver gets a verification event whatever its status, paused or
    /// disabled included; it does not by default (SSF 1.0, section 8.1.2).
    /// </summary>
    public bool? VerificationRegardlessOfStatus { get; set; }

    /// <summary>
    /// Whether the pushes to this receiver carry the trace context of the transmitter
    /// (<c>traceparent</c>), so that the receiver continues the trace of an event. Not by default:
    /// it tells the receiver the trace identifiers of the transmitter.
    /// </summary>
    public bool? TracePropagation { get; set; }

    /// <summary>
    /// The version of the protocol the receiver speaks: <c>Ssf10</c>, the default, or
    /// <c>SseCaep</c> for a receiver of the drafts, which the transmitter has to speak as well
    /// (<c>Profiles</c>).
    /// </summary>
    public SsfProfile Profile { get; set; } = SsfProfile.Ssf10;

    /// <summary>
    /// What the transmitter knows of the receiver, as it is registered when the application
    /// starts.
    /// </summary>
    /// <param name="name">the name of the receiver</param>
    /// <exception cref="ArgumentException">if a setting cannot be: an interval below zero for instance</exception>
    public SsfReceiverRegistration ToRegistration(string name)
    {
        return new SsfReceiverRegistration(name)
        {
            ClientId = string.IsNullOrWhiteSpace(ClientId) ? null : ClientId,
            Description = Description,
            Audience = Audience,
            Events = (Events.Count == 0) ? null : Events,
            DeliveryMethods = (DeliveryMethods.Count == 0) ? null : DeliveryMethods.ToHashSet(),
            Access = Access,
            PushEndpointPatterns = PushEndpointPatterns,
            MinVerificationInterval = MinVerificationInterval,
            DefaultStreamStatus = DefaultStreamStatus,
            InactivityTimeout = InactivityTimeout,
            VerifyStreamAfterCreation = VerifyStreamAfterCreation,
            VerificationRegardlessOfStatus = VerificationRegardlessOfStatus,
            TracePropagation = TracePropagation,
            Profile = Profile,
        };
    }
}

/// <summary>
/// The authorization server whose access tokens receivers call with. Tokens that are JWTs (RFC
/// 9068) are verified with its keys; with an <see cref="IntrospectionEndpoint"/> it is asked about
/// every token instead (RFC 7662).
/// </summary>
public sealed class SsfTransmitterOAuth2Options
{
    /// <summary>
    /// The issuer of the authorization server. Not set, receivers are known by fixed tokens only.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// What the tokens for this transmitter are issued for (<c>aud</c>); by default the issuer of
    /// the transmitter.
    /// </summary>
    public string? Audience { get; set; }

    /// <summary>
    /// Where the keys of the authorization server are; by default the <c>jwks_uri</c> of its metadata.
    /// </summary>
    public Uri? JwkSetUri { get; set; }

    /// <summary>
    /// The introspection endpoint of the authorization server. With it, tokens are not verified
    /// here but asked about, as the client of <see cref="ClientId"/> and <see cref="ClientSecret"/>.
    /// </summary>
    public Uri? IntrospectionEndpoint { get; set; }

    /// <summary>
    /// The client the transmitter is at the authorization server, for introspection.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// The secret of that client. A secret.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// How long an answer of the introspection endpoint is kept. Zero, the default, asks about
    /// every request.
    /// </summary>
    public TimeSpan IntrospectionCacheDuration { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// The <c>http</c> URLs of the authorization server that may be called, for development.
    /// </summary>
    public List<string> InsecureUrls { get; } = [];

    /// <summary>
    /// Whether a client no receiver names is a receiver under its client id. Off by default.
    /// </summary>
    public bool UnknownClientsAreReceivers { get; set; }

    /// <summary>
    /// Whether only tokens a client got for itself are accepted, which is the default.
    /// </summary>
    public bool ClientCredentialsOnly { get; set; } = true;

    /// <summary>
    /// Whether tokens bound to a key are accepted with their proof (DPoP, RFC 9449), which is the
    /// default. The proofs that were used are remembered in memory: off for several nodes that
    /// share none, where such a token is refused then.
    /// </summary>
    public bool Dpop { get; set; } = true;
}
