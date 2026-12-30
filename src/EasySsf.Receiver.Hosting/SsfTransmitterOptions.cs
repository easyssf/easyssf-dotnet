using EasySsf.Core;
using EasySsf.Core.Event;

namespace EasySsf.Receiver.Hosting;

/// <summary>
/// The settings of one SSF transmitter. <see cref="SsfReceiverOptions"/> binds them at
/// <c>EasySsf:Receiver</c> for the default transmitter, and at
/// <c>EasySsf:Receiver:Transmitters:&lt;name&gt;</c> for every other one.
/// </summary>
public class SsfTransmitterOptions
{
    /// <summary>
    /// Issuer of the SSF transmitter. Every inbound SET must carry this value as its <c>iss</c>
    /// claim.
    /// </summary>
    public string? TransmitterIssuer { get; set; }

    /// <summary>
    /// Location of the transmitter's SSF configuration metadata. Derived from the transmitter
    /// issuer when not set.
    /// </summary>
    public Uri? TransmitterMetadataUrl { get; set; }

    /// <summary>
    /// Location of the JWK Set used to verify SET signatures. Discovered from the transmitter
    /// metadata (<c>jwks_uri</c>) when not set.
    /// </summary>
    public Uri? TransmitterJwksUrl { get; set; }

    /// <summary>
    /// Whether the transmitter issuer and the endpoints it publishes may use plain <c>http</c> on
    /// hosts other than loopback addresses. For test setups only, SSF requires <c>https</c>.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>
    /// Audience this receiver is known as at the transmitter. When set, every inbound SET must
    /// contain it in its <c>aud</c> claim.
    /// </summary>
    public string? ExpectedAudience { get; set; }

    /// <summary>
    /// Issuers the transmitter is responsible for besides its own: its events only take effect on
    /// the sessions and access tokens of users of these issuers. To set when the transmitter is not
    /// the identity provider that issues the tokens.
    /// </summary>
    public List<string> SubjectIssuers { get; } = [];

    /// <summary>
    /// How the transmitter delivers SETs: <c>Push</c> to the endpoint of this application or
    /// <c>Poll</c> from an endpoint of the transmitter.
    /// </summary>
    public SsfDeliveryMethod DeliveryMethod { get; set; } = SsfDeliveryMethod.Push;

    /// <summary>
    /// Access token to authenticate with at the stream management and poll endpoints of the
    /// transmitter, for transmitters that hand out long-lived tokens.
    /// </summary>
    public string? TransmitterAccessToken { get; set; }

    /// <summary>
    /// OAuth2 client credentials to authenticate with at the stream management and poll endpoints
    /// of the transmitter.
    /// </summary>
    public SsfOAuth2Options OAuth2 { get; } = new();

    /// <summary>
    /// The event stream of this receiver at the transmitter.
    /// </summary>
    public SsfStreamOptions Stream { get; } = new();

    /// <summary>
    /// POLL delivery (RFC 8936).
    /// </summary>
    public SsfPollOptions Poll { get; } = new();

    /// <summary>
    /// How SETs are validated.
    /// </summary>
    public SsfSetValidationOptions SetValidation { get; } = new();

    /// <summary>
    /// PUSH delivery (RFC 8935) from this transmitter.
    /// </summary>
    public SsfPushOptions Push { get; } = new();
}

/// <summary>
/// OAuth2 client credentials to authenticate with at the transmitter.
/// </summary>
public sealed class SsfOAuth2Options
{
    /// <summary>
    /// Token endpoint to obtain access tokens from with the client credentials grant.
    /// </summary>
    public Uri? TokenUri { get; set; }

    /// <summary>
    /// Client id of this receiver.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Client secret of this receiver, for the client authentication methods <c>Basic</c> and
    /// <c>Post</c>.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// Scopes to request.
    /// </summary>
    public List<string> Scopes { get; } = [];

    /// <summary>
    /// How the client authenticates at the token endpoint: <c>Basic</c>
    /// (<c>client_secret_basic</c>), <c>Post</c> (<c>client_secret_post</c>), <c>PrivateKeyJwt</c>,
    /// <c>ClientAssertion</c> or <c>TlsClientAuth</c>.
    /// </summary>
    public SsfClientAuthenticationMethod ClientAuthenticationMethod { get; set; } = SsfClientAuthenticationMethod.Basic;

    /// <summary>
    /// The JWT the client authenticates with at the token endpoint, with the client authentication
    /// method <c>PrivateKeyJwt</c>.
    /// </summary>
    public SsfPrivateKeyJwtOptions PrivateKeyJwt { get; } = new();

    /// <summary>
    /// The JWT of the platform the client authenticates with at the token endpoint, with the client
    /// authentication method <c>ClientAssertion</c>.
    /// </summary>
    public SsfClientAssertionOptions ClientAssertion { get; } = new();

    /// <summary>
    /// How long before its expiry an access token is renewed; never more than a quarter of the
    /// token's lifetime.
    /// </summary>
    public TimeSpan ExpirySafetyWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Form parameters to send with the token request in addition to the grant, for extensions of
    /// the token endpoint.
    /// </summary>
    public Dictionary<string, string> AdditionalParameters { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The JWT a receiver signs to authenticate at the token endpoint, <c>private_key_jwt</c> (OpenID
/// Connect Core 1.0, section 9; RFC 7523).
/// </summary>
public sealed class SsfPrivateKeyJwtOptions
{
    /// <summary>
    /// Private key of this receiver to sign the JWT with, an RSA or EC key in PEM format: the path
    /// of the file (<c>/etc/ssf/receiver.key</c>) or the PEM content itself. Not needed with a
    /// certificate of the <see cref="CertificateStore"/>.
    /// </summary>
    public string? PrivateKey { get; set; }

    /// <summary>
    /// Certificate of the <see cref="PrivateKey"/> in PEM format, the path of the file or the PEM
    /// content itself, for an authorization server that knows the client by a certificate and
    /// finds it by its thumbprint, as Microsoft Entra ID does. The JWT then carries the SHA-256
    /// thumbprint of the certificate as <c>x5t#S256</c>, <c>typ</c> and <c>nbf</c>, and an RSA key
    /// signs with <c>PS256</c> unless another <see cref="Algorithm"/> is set.
    /// </summary>
    public string? Certificate { get; set; }

    /// <summary>
    /// The certificate with its private key in a certificate store of the operating system, instead
    /// of <see cref="PrivateKey"/> and <see cref="Certificate"/>: the key need not be exportable.
    /// </summary>
    public SsfCertificateStoreOptions CertificateStore { get; } = new();

    /// <summary>
    /// Password of the private key, if it is encrypted.
    /// </summary>
    public string? PrivateKeyPassword { get; set; }

    /// <summary>
    /// Key id (<c>kid</c>) of the JWT, by which the authorization server picks the key from the JWK
    /// Set of the client. None is sent when not set.
    /// </summary>
    public string? KeyId { get; set; }

    /// <summary>
    /// JWS algorithm of the JWT. When not set: <c>RS256</c> for an RSA key, <c>PS256</c> for the RSA
    /// key of a certificate, <c>ES256</c>, <c>ES384</c> or <c>ES512</c> by the curve of an EC key.
    /// </summary>
    public string? Algorithm { get; set; }

    /// <summary>
    /// Audience (<c>aud</c>) of the JWT, for an authorization server that expects its issuer there.
    /// The token endpoint when not set.
    /// </summary>
    public string? Audience { get; set; }
}

/// <summary>
/// A certificate with its private key in a certificate store of the operating system
/// (<see cref="System.Security.Cryptography.X509Certificates.X509Store"/>): the certificate store of
/// Windows, the keychain on macOS, the store of .NET in the home directory on Linux.
/// </summary>
public sealed class SsfCertificateStoreOptions
{
    /// <summary>
    /// Thumbprint of the certificate, the SHA-1 hash in hexadecimal as the certificate store shows
    /// it. The newest certificate with that thumbprint and a private key is used.
    /// </summary>
    public string? Thumbprint { get; set; }

    /// <summary>
    /// Whose store: <c>CurrentUser</c>, the default, or <c>LocalMachine</c>.
    /// </summary>
    public System.Security.Cryptography.X509Certificates.StoreLocation StoreLocation { get; set; }
        = System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser;

    /// <summary>
    /// The store, <c>My</c> (the personal certificates) by default.
    /// </summary>
    public string StoreName { get; set; } = "My";
}

/// <summary>
/// The JWT a receiver is given to authenticate with at the token endpoint (RFC 7523, section 2.2).
/// </summary>
public sealed class SsfClientAssertionOptions
{
    /// <summary>
    /// File that holds the JWT, such as the projected service account token of a Kubernetes pod.
    /// It is read for every token request. When not set, the <c>ISsfClientAssertionProvider</c>
    /// service of the application provides the JWT.
    /// </summary>
    public string? File { get; set; }
}

/// <summary>
/// How the receiver authenticates at the token endpoint.
/// </summary>
public enum SsfClientAuthenticationMethod
{
    /// <summary>
    /// <c>client_secret_basic</c> (RFC 6749, section 2.3.1): the secret with HTTP basic
    /// authentication.
    /// </summary>
    Basic,

    /// <summary>
    /// <c>client_secret_post</c> (RFC 6749, section 2.3.1): the secret in the request body.
    /// </summary>
    Post,

    /// <summary>
    /// <c>private_key_jwt</c> (OpenID Connect Core 1.0, section 9; RFC 7523): a JWT signed with the
    /// private key of the client.
    /// </summary>
    PrivateKeyJwt,

    /// <summary>
    /// A JWT the client is given instead of one it signs (RFC 7523, section 2.2), such as the
    /// service account token of a Kubernetes pod: from a file or an
    /// <c>ISsfClientAssertionProvider</c>.
    /// </summary>
    ClientAssertion,

    /// <summary>
    /// <c>tls_client_auth</c> or <c>self_signed_tls_client_auth</c> (RFC 8705, section 2): the
    /// client certificate the HTTP client presents in the TLS handshake, and <c>client_id</c> in
    /// the request body.
    /// </summary>
    TlsClientAuth,
}

/// <summary>
/// The event stream of this receiver at the transmitter.
/// </summary>
public sealed class SsfStreamOptions
{
    /// <summary>
    /// Who manages the stream: with <c>Transmitter</c> the stream is created at the transmitter,
    /// with <c>Receiver</c> this application looks its stream up on startup and creates or updates
    /// it if necessary.
    /// </summary>
    public SsfStreamManagement Management { get; set; } = SsfStreamManagement.Transmitter;

    /// <summary>
    /// Identifier of a stream that was created at the transmitter. When set, the stream is looked
    /// up on startup to learn its audience and poll endpoint.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// The event types requested when <see cref="EventsRequested"/> is left empty:
    /// <c>CaepSessionRevoked</c> and <c>CaepCredentialChange</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultEventsRequested = ["CaepSessionRevoked", "CaepCredentialChange"];

    /// <summary>
    /// Event types (alias or URI) requested for a stream managed by the receiver. Empty, the
    /// default, requests <see cref="DefaultEventsRequested"/>: configuration binding adds to a list,
    /// so the defaults are not in the list itself.
    /// </summary>
    public List<string> EventsRequested { get; } = [];

    /// <summary>
    /// The event types a stream managed by the receiver requests: <see cref="EventsRequested"/>, or
    /// <see cref="DefaultEventsRequested"/> if none are configured.
    /// </summary>
    public IReadOnlyList<string> EffectiveEventsRequested => (EventsRequested.Count > 0) ? EventsRequested : DefaultEventsRequested;

    /// <summary>
    /// Description of a stream managed by the receiver.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether a stream managed by the receiver is deleted at the transmitter when the application
    /// stops.
    /// </summary>
    public bool DeleteOnShutdown { get; set; }
}

/// <summary>
/// Who manages the stream of the receiver.
/// </summary>
public enum SsfStreamManagement
{
    /// <summary>
    /// The stream is created at the transmitter, by an administrator or the transmitter itself.
    /// </summary>
    Transmitter,

    /// <summary>
    /// The receiver looks its stream up on startup and creates or updates it if necessary.
    /// </summary>
    Receiver,
}

/// <summary>
/// POLL delivery (RFC 8936).
/// </summary>
public sealed class SsfPollOptions
{
    /// <summary>
    /// Poll endpoint of the transmitter. Taken from the stream configuration when not set.
    /// </summary>
    public Uri? EndpointUrl { get; set; }

    /// <summary>
    /// Whether the transmitter is polled periodically. Otherwise the application polls by calling
    /// <c>SsfPoller.PollNowAsync()</c>.
    /// </summary>
    public bool AutoStartup { get; set; } = true;

    /// <summary>
    /// Time between two polls.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Time to wait before the first poll.
    /// </summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Maximum number of SETs to fetch with one request.
    /// </summary>
    public int MaxEvents { get; set; } = 100;

    /// <summary>
    /// Whether to long poll (RFC 8936): the transmitter holds a request until SETs are available,
    /// and the next request goes out as soon as a response was handled. Otherwise the transmitter
    /// is asked to answer at once and polled every <see cref="Interval"/>. Requires a transmitter
    /// that holds requests; one that answers at once is polled every <see cref="Interval"/>
    /// nevertheless.
    /// </summary>
    public bool LongPolling { get; set; }

    /// <summary>
    /// How long the transmitter holds a long poll request, part of the agreement with it. The
    /// request waits that long plus a margin for the response.
    /// </summary>
    public TimeSpan LongPollingHold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a poll response with an empty body or without the <c>sets</c> member counts as a
    /// response without SETs. RFC 8936 requires an empty <c>sets</c> object, so such an answer
    /// fails the poll by default. For a transmitter that does not follow the RFC there.
    /// </summary>
    public bool AllowEmptyResponse { get; set; }

    /// <summary>
    /// How the poller reacts when the transmitter rate-limits the poll endpoint.
    /// </summary>
    public SsfRateLimitOptions RateLimit { get; } = new();
}

/// <summary>
/// How the poller reacts when the transmitter rate-limits the poll endpoint.
/// </summary>
public sealed class SsfRateLimitOptions
{
    /// <summary>
    /// Pause after a <c>429 Too Many Requests</c> without a <c>Retry-After</c> header. Not set:
    /// poll again at the regular interval.
    /// </summary>
    public TimeSpan? FallbackBackoff { get; set; }

    /// <summary>
    /// Longest pause a <c>Retry-After</c> header or the fallback can cause.
    /// </summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// How SETs are validated.
/// </summary>
public sealed class SsfSetValidationOptions
{
    /// <summary>
    /// The algorithms accepted when <see cref="AcceptedAlgorithms"/> is left empty: <c>RS256</c>,
    /// <c>RS384</c>, <c>RS512</c>, <c>PS256</c>, <c>PS384</c>, <c>PS512</c>, <c>ES384</c> and
    /// <c>ES512</c>, see <see cref="Receiver.Set.SsfSetVerifierOptions.DefaultAcceptedAlgorithms"/>.
    /// <c>ES256</c>, on a 256-bit elliptic curve, has to be configured and is warned about.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultAcceptedAlgorithms = Receiver.Set.SsfSetVerifierOptions.DefaultAcceptedAlgorithms;

    /// <summary>
    /// JWS algorithms accepted for SET signatures. Empty, the default, accepts
    /// <see cref="DefaultAcceptedAlgorithms"/>: configuration binding adds to a list, so the
    /// default is not in the list itself.
    /// </summary>
    public List<string> AcceptedAlgorithms { get; } = [];

    /// <summary>
    /// The algorithms accepted: <see cref="AcceptedAlgorithms"/>, or <see cref="DefaultAcceptedAlgorithms"/>
    /// if none are configured.
    /// </summary>
    public IReadOnlyList<string> EffectiveAcceptedAlgorithms => (AcceptedAlgorithms.Count > 0) ? AcceptedAlgorithms : DefaultAcceptedAlgorithms;

    /// <summary>
    /// Minimum RSA key size in bits for SET signing keys. Use 0 to disable the check.
    /// </summary>
    public int MinRsaKeySize { get; set; } = 2048;

    /// <summary>
    /// Whether the SET must be explicitly typed with a <c>typ</c> header of <c>secevent+jwt</c>.
    /// </summary>
    public bool RequireTypeHeader { get; set; } = true;

    /// <summary>
    /// How strictly the subject of a SET is validated: <c>Strict</c> requires the top-level
    /// <c>sub_id</c> claim of SSF 1.0, <c>Legacy</c> accepts SETs of transmitters following
    /// earlier drafts, which put the subject into the event payload.
    /// </summary>
    public SubjectCompatibilityMode SubjectCompatibility { get; set; } = SubjectCompatibilityMode.Strict;

    /// <summary>
    /// Tolerated clock skew when checking that a SET was not issued in the future.
    /// </summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long ago a SET may have been issued (<c>iat</c>), for events
    /// <see cref="EventMaxAge"/> says nothing of. Not set, the default, a SET may have any age:
    /// RFC 8417 does not limit it, and a transmitter delivers a SET again with the <c>iat</c> it
    /// had. A limit has to be longer than the transmitter keeps trying. No clock skew is added.
    /// </summary>
    public TimeSpan? MaxAge { get; set; }

    /// <summary>
    /// How long ago a SET with an event may have been issued, by a family of event types
    /// (<c>Caep</c>, <c>Risc</c>, <c>Scim</c>, <c>Ssf</c> or a name of <c>EasySsf:EventFamilies</c>) or an event type
    /// (<c>CaepSessionRevoked</c>), in any case. What is said of an event type comes before its
    /// family, that before <see cref="MaxAge"/>; of several events in a SET the shortest holds. A
    /// key that is neither fails the start. A configuration key cannot hold a URI, as <c>:</c>
    /// separates its parts: an event type without an alias is given one with
    /// <c>EasySsf:EventAliases</c>, and what the URIs of some event types start with (a
    /// key that ends in <c>/</c> or <c>:</c>) is said in code.
    /// </summary>
    public Dictionary<string, TimeSpan> EventMaxAge { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Accepts SETs whatever audience they carry when neither <c>ExpectedAudience</c> is set nor a
    /// stream is registered or looked up (<c>Stream:Management</c>, <c>Stream:Id</c>) that tells the
    /// audience. Off by default: a receiver without a known audience fails to start, because it
    /// would accept SETs the transmitter issued for other receivers. Only for a transmitter that
    /// sends no <c>aud</c>.
    /// </summary>
    public bool AllowAnyAudience { get; set; }
}

/// <summary>
/// PUSH delivery (RFC 8935).
/// </summary>
public sealed class SsfPushOptions
{
    /// <summary>
    /// Exact value the transmitter must send in the <c>Authorization</c> header, for example
    /// <c>Bearer s3cr3t</c>. No header check is performed when not set.
    /// </summary>
    public string? ExpectedAuthHeader { get; set; }

    /// <summary>
    /// URL under which the transmitter reaches the push endpoint. Required for a stream managed by
    /// the receiver.
    /// </summary>
    public Uri? DeliveryEndpointUrl { get; set; }

    /// <summary>
    /// Path of the push endpoint of this application, <c>/ssf/push</c> by default. Shared by all
    /// transmitters, read from <c>EasySsf:Receiver:Push</c> only.
    /// </summary>
    public string EndpointPath { get; set; } = "/ssf/push";

    /// <summary>
    /// Which push endpoints to expose: <c>Shared</c>, the default, one for all transmitters at the
    /// <see cref="EndpointPath"/>, which the issuer of a SET tells apart; <c>PerTransmitter</c>, one
    /// for each transmitter that delivers by push at the endpoint path followed by its name
    /// (<c>/ssf/push/default</c>, <c>/ssf/push/&lt;name&gt;</c>), that only accepts the SETs and the
    /// <c>Authorization</c> header of that transmitter; or <c>Both</c>. Read from
    /// <c>EasySsf:Receiver:Push</c> only.
    /// </summary>
    public SsfPushEndpoints Endpoints { get; set; } = SsfPushEndpoints.Shared;
}

/// <summary>
/// The push endpoints of a receiver.
/// </summary>
public enum SsfPushEndpoints
{
    /// <summary>
    /// One endpoint for all transmitters.
    /// </summary>
    Shared,

    /// <summary>
    /// An endpoint for each transmitter, at a path with its name.
    /// </summary>
    PerTransmitter,

    /// <summary>
    /// The shared endpoint and the ones per transmitter.
    /// </summary>
    Both,
}
