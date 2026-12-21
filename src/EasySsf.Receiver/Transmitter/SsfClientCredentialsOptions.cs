namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// How a <see cref="ClientCredentialsSsfTransmitterTokenProvider"/> obtains tokens.
/// </summary>
public sealed class SsfClientCredentialsOptions
{
    /// <summary>
    /// The scopes to request, none by default.
    /// </summary>
    public IList<string> Scopes { get; } = [];

    /// <summary>
    /// Whether the client credentials are sent in the request body (<c>client_secret_post</c>)
    /// instead of with HTTP basic authentication (<c>client_secret_basic</c>). Without effect on a
    /// client that authenticates with its certificate or with a JWT.
    /// </summary>
    public bool AuthenticateWithRequestBody { get; set; }

    /// <summary>
    /// The JWS algorithm of the client assertion of <c>private_key_jwt</c>, when the default for
    /// the key does not suit the authorization server: <c>RS256</c>, <c>RS384</c>, <c>RS512</c>,
    /// <c>PS256</c>, <c>PS384</c> or <c>PS512</c> for an RSA key. <see langword="null"/>, the
    /// default, is <c>RS256</c> for an RSA key, <c>PS256</c> for the RSA key of a certificate
    /// credential, and <c>ES256</c>, <c>ES384</c> or <c>ES512</c> by the curve of an EC key (RFC
    /// 7518, section 3.4), which takes no other.
    /// </summary>
    public string? ClientAssertionAlgorithm { get; set; }

    /// <summary>
    /// The <c>aud</c> of the client assertion of <c>private_key_jwt</c>, for an authorization
    /// server that expects its issuer identifier there instead of the token endpoint;
    /// <see langword="null"/> or blank for the token endpoint. Without effect on an assertion the
    /// client is given.
    /// </summary>
    public string? ClientAssertionAudience { get; set; }

    /// <summary>
    /// How long before its expiry a token is renewed, 30 seconds by default; never more than a
    /// quarter of the token's lifetime.
    /// </summary>
    public TimeSpan ExpirySafetyWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Form parameters to send with the token request in addition to the grant, for extensions of
    /// the token endpoint.
    /// </summary>
    public IDictionary<string, string> AdditionalParameters { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The clock the expiry is measured by.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
