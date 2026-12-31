using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// An access token as its authorization server describes it: in its claims, or in the answer of
/// its introspection endpoint.
/// </summary>
/// <param name="Value">the token as it was presented</param>
/// <param name="ClientId">the client the token was issued to</param>
/// <param name="Scopes">the scopes of the token</param>
/// <param name="OfTheClient">whether the client got the token for itself (client credentials), and not for a user</param>
/// <param name="Confirmation">the <c>cnf</c> of a token that is bound to its holder (RFC 7800), <see langword="null"/> for a bearer token</param>
public sealed record SsfAccessToken(string Value, string ClientId, IReadOnlyCollection<string> Scopes, bool OfTheClient, JsonElement? Confirmation);

/// <summary>
/// What holds for the receivers that call with an access token, whatever tells about the token.
/// </summary>
public class SsfAccessTokenOptions
{
    /// <summary>
    /// The receiver a client is, by its client id; a client that is not named is the receiver of
    /// its own name if <see cref="UnknownClientsAreReceivers"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Receivers { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Whether a client that <see cref="Receivers"/> does not name is a receiver, under its client
    /// id. Off by default: every client of the authorization server with one of the scopes would
    /// be a receiver.
    /// </summary>
    public bool UnknownClientsAreReceivers { get; init; }

    /// <summary>
    /// The registrations of the transmitter: a client that <see cref="Receivers"/> does not name
    /// is the receiver that is registered with it
    /// (<see cref="Registration.SsfReceiverRegistration.ClientId"/>), so that receivers can be
    /// added while the application runs. None by default.
    /// </summary>
    public Registration.ISsfReceiverRegistrationStore? Registrations { get; init; }

    /// <summary>
    /// Whether only a token the client got for itself is accepted, which is the default: a token a
    /// user gave a client says what the user may do, not that the client is a receiver.
    /// </summary>
    public bool ClientCredentialsOnly { get; init; } = true;

    /// <summary>
    /// Verifies the proof of a token that is bound to a key (DPoP, RFC 9449). Without one such a
    /// token is refused.
    /// </summary>
    public SsfDpopProofVerifier? DpopProofVerifier { get; init; }

    /// <summary>
    /// The clock, for a test that lets time pass.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Knows the receivers that call with an access token of an authorization server. What is the same
/// for every source of tokens is here: the scopes decide the access (<c>ssf.manage</c>,
/// <c>ssf.read</c>), only a token the client got for itself is accepted unless that is switched
/// off, the client says which receiver it is, and a token that is bound to its holder is accepted
/// from that holder only: one bound to a client certificate (RFC 8705) is compared with the
/// certificate of the request, one bound to a key (DPoP, RFC 9449) needs the <c>DPoP</c> scheme
/// and a proof for this request, signed with that key.
/// </summary>
public abstract class AccessTokenSsfReceiverAuthenticator : ISsfReceiverAuthenticator
{
    private const string CertificateThumbprint = "x5t#S256";

    private const string KeyThumbprint = "jkt";

    /// <summary>
    /// The confirmation methods of the registry "JWT Confirmation Methods" (RFC 7800, section 6.2)
    /// this class cannot check: a key or a reference to one (RFC 7800, sections 3.2 to 3.5) and an
    /// OSCORE context (RFC 9203). A token that names one of them is bound in a way that is not
    /// checked here, whatever else it names.
    /// </summary>
    private static readonly HashSet<string> OtherConfirmationMethods = new(StringComparer.Ordinal) { "jwk", "jwe", "kid", "jku", "osc" };

    private readonly SsfAccessTokenOptions _options;

    /// <param name="options">what holds for the receivers</param>
    protected AccessTokenSsfReceiverAuthenticator(SsfAccessTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// What is known of a token.
    /// </summary>
    /// <param name="token">the token as it was presented</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the token, <see langword="null"/> for one that is not valid, or not one of this authorization server</returns>
    protected abstract ValueTask<SsfAccessToken?> AccessTokenAsync(string token, CancellationToken cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? header = request.Authorization;
        int space = header?.IndexOf(' ') ?? -1;
        if (header is null || space < 0)
        {
            return null;
        }
        string scheme = header[..space];
        string token = header[(space + 1)..].Trim();
        bool dpop = scheme.Equals("DPoP", StringComparison.OrdinalIgnoreCase);
        if ((!dpop && !scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) || token.Length == 0)
        {
            return null;
        }
        SsfAccessToken? accessToken = await AccessTokenAsync(token, cancellationToken).ConfigureAwait(false);
        if (accessToken is null || (_options.ClientCredentialsOnly && !accessToken.OfTheClient) || !IsPresentedByItsHolder(accessToken, dpop, request))
        {
            return null;
        }
        if (!_options.Receivers.TryGetValue(accessToken.ClientId, out string? receiver))
        {
            // registered while the application runs, perhaps
            if (_options.Registrations is { } registrations
                    && await registrations.FindByClientIdAsync(accessToken.ClientId, cancellationToken).ConfigureAwait(false) is { } registration)
            {
                receiver = registration.Name;
            }
            else if (!_options.UnknownClientsAreReceivers)
            {
                throw new SsfAccessDeniedException("The client is no receiver of this transmitter");
            }
            else
            {
                receiver = accessToken.ClientId;
            }
        }
        if (accessToken.Scopes.Contains(SsfReceiverAuthenticators.ManageScope))
        {
            return new SsfReceiverIdentity(receiver, SsfReceiverAccess.Manage, accessToken.ClientId);
        }
        if (accessToken.Scopes.Contains(SsfReceiverAuthenticators.ReadScope))
        {
            return new SsfReceiverIdentity(receiver, SsfReceiverAccess.Read, accessToken.ClientId);
        }
        throw new SsfAccessDeniedException("The access token has neither the scope ssf.read nor ssf.manage");
    }

    private bool IsPresentedByItsHolder(SsfAccessToken accessToken, bool dpop, SsfAuthenticationRequest request)
    {
        if (accessToken.Confirmation is not { } confirmation)
        {
            // RFC 9449, section 7.1: the DPoP scheme is for tokens that are bound
            return !dpop;
        }
        if (!confirmation.IsNonEmptyObject())
        {
            return false;
        }
        // bound in a way that cannot be checked here: by another confirmation method than the two,
        // or by none that is known. A member that is no confirmation method says nothing of the
        // holder and is left aside: Keycloak names what a jkt is for next to it ("kc-jkt-type": "DPoP")
        bool known = false;
        foreach (JsonProperty member in confirmation.EnumerateObject())
        {
            if (OtherConfirmationMethods.Contains(member.Name))
            {
                return false;
            }
            known |= member.Name is CertificateThumbprint or KeyThumbprint;
        }
        if (!known)
        {
            return false;
        }
        if (confirmation.TryGetProperty(CertificateThumbprint, out JsonElement certificateThumbprint)
                && !(certificateThumbprint.ValueKind == JsonValueKind.String && HasThumbprint(request.ClientCertificate, certificateThumbprint.GetString()!)))
        {
            return false;
        }
        if (confirmation.TryGetProperty(KeyThumbprint, out JsonElement keyThumbprint))
        {
            return dpop && keyThumbprint.ValueKind == JsonValueKind.String && HasProof(accessToken, keyThumbprint.GetString()!, request);
        }
        return !dpop;
    }

    /// <summary>
    /// RFC 8705, section 3.1: the SHA-256 of the DER encoding of the certificate of the request.
    /// </summary>
    private static bool HasThumbprint(X509Certificate2? certificate, string thumbprint)
    {
        return certificate is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Base64Url.EncodeToString(SHA256.HashData(certificate.RawData))), Encoding.ASCII.GetBytes(thumbprint));
    }

    private bool HasProof(SsfAccessToken accessToken, string keyThumbprint, SsfAuthenticationRequest request)
    {
        string? proof = request.DpopProof;
        // RFC 9449, section 4.3: one DPoP header
        if (_options.DpopProofVerifier is not { } verifier || string.IsNullOrWhiteSpace(proof) || proof.Contains(','))
        {
            return false;
        }
        // without query and fragment (RFC 9449, section 4.2), and as it was sent
        Uri url = request.Url;
        // no user information: a client authenticates to an authorization server with its
        // credentials, not with a password in a URL
        if (!url.IsAbsoluteUri || string.IsNullOrEmpty(url.Host) || SsfUris.HasUserInformation(url))
        {
            return false;
        }
        string targetUri = url.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        SsfDpopProof? verified = verifier.Verify(proof, request.Method, targetUri, keyThumbprint);
        if (verified is null)
        {
            return false;
        }
        // checked here, whatever the verifier makes of the thumbprint it was given
        string tokenHash = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken.Value)));
        return SsfJwk.Thumbprint(verified.Jwk) == keyThumbprint && verified.Claims.StringMember("ath") == tokenHash;
    }

    /// <summary>
    /// The scopes of a <c>scope</c> claim, a string with spaces (RFC 9068, section 2.2.3) or, as
    /// some authorization servers have it, an array.
    /// </summary>
    protected static IReadOnlyCollection<string> Scopes(JsonElement claims)
    {
        if (claims.Member("scope") is { ValueKind: JsonValueKind.Array })
        {
            return claims.StringArrayMember("scope");
        }
        return (claims.StringMember("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// The client of a token: its <c>client_id</c> (RFC 9068, section 2.2), or its <c>azp</c>.
    /// </summary>
    protected static string? ClientId(JsonElement claims)
    {
        return claims.StringMember("client_id") ?? claims.StringMember("azp");
    }

    /// <summary>
    /// Whether the client got the token for itself: its subject is the client (RFC 9068, section
    /// 2.2: "the sub value should correspond to the client_id" for a client credentials grant), or
    /// there is no subject at all.
    /// </summary>
    protected static bool IsOfTheClient(JsonElement claims, string clientId)
    {
        string? subject = claims.StringMember("sub");
        return subject is null || subject == clientId;
    }

    /// <summary>
    /// The <c>cnf</c> of a token, <see langword="null"/> if it has none.
    /// </summary>
    protected static JsonElement? Confirmation(JsonElement claims)
    {
        return (claims.Member("cnf") is { ValueKind: not JsonValueKind.Null } confirmation) ? confirmation : null;
    }

    /// <summary>
    /// Whether a URL may be called for an authorization server: <c>https</c>, or one of the
    /// patterns that are allowed for development.
    /// </summary>
    protected static bool MayBeCalled(Uri url, IReadOnlyList<string> insecureUrlPatterns)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || string.IsNullOrEmpty(url.Host))
        {
            return false;
        }
        return url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && SsfUrlPatterns.Matches(insecureUrlPatterns, url));
    }
}
