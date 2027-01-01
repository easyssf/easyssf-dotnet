using System.Security.Cryptography;
using System.Text;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// What a receiver may do at a transmitter, after the scopes of the CAEP Interoperability Profile
/// 1.0, section 2.7.
/// </summary>
public enum SsfReceiverAccess
{
    /// <summary>
    /// <c>ssf.read</c>: read the configuration and the status of its streams, and poll them. The
    /// profile does not name the poll endpoint; it is open to this access.
    /// </summary>
    Read,

    /// <summary>
    /// <c>ssf.manage</c>: everything.
    /// </summary>
    Manage,
}

/// <summary>
/// The receiver that is calling, and what it may do.
/// </summary>
/// <param name="Name">the name of the receiver, which its streams belong to</param>
/// <param name="Access">what it may do</param>
/// <param name="ClientId">the OAuth 2.0 client it is, <see langword="null"/> for a receiver that is no client</param>
public sealed record SsfReceiverIdentity(string Name, SsfReceiverAccess Access, string? ClientId = null);

/// <summary>
/// What of a request tells who is calling.
/// </summary>
/// <param name="Method">the HTTP method</param>
/// <param name="Url">the URL as the receiver called it, which a DPoP proof is made for</param>
/// <param name="Authorization">the <c>Authorization</c> header, may be <see langword="null"/></param>
/// <param name="DpopProof">the <c>DPoP</c> header (RFC 9449), may be <see langword="null"/></param>
/// <param name="ClientCertificate">the certificate the client presented in the TLS handshake (RFC 8705), may be <see langword="null"/></param>
public sealed record SsfAuthenticationRequest(string Method, Uri Url, string? Authorization, string? DpopProof = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? ClientCertificate = null)
{
    /// <summary>
    /// The issuer of the transmitter that is called, as its settings have it: credentials for
    /// one transmitter are not credentials for another. The endpoints always say it;
    /// <see langword="null"/> where a caller of an authenticator has one transmitter and does not.
    /// </summary>
    public string? Issuer { get; init; }

    /// <summary>
    /// The method, the URL without its query, where a receiver may have put a token (RFC 6750,
    /// section 2.3), and which credentials there are: never the credentials.
    /// </summary>
    public override string ToString()
    {
        return "SsfAuthenticationRequest[method=" + Method + ", url=" + SsfUris.ForMessage(Url) + ", authorization=" + (Authorization is not null)
            + ", dpopProof=" + (DpopProof is not null) + ", clientCertificate=" + (ClientCertificate is not null) + "]";
    }
}

/// <summary>
/// Credentials that are known and do not allow anything at this transmitter: a token without one
/// of the scopes. The request is answered with 403 and <c>insufficient_scope</c> (RFC 6750,
/// section 3.1).
/// </summary>
public sealed class SsfAccessDeniedException(string message) : Exception(message);

/// <summary>
/// Tells which receiver is calling and what it may do, from the request. Replace it to know
/// receivers in another way.
/// </summary>
public interface ISsfReceiverAuthenticator
{
    /// <summary>
    /// The receiver of a request.
    /// </summary>
    /// <param name="request">what of the request tells who is calling</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the receiver, <see langword="null"/> for credentials this authenticator does not know: 401</returns>
    /// <exception cref="SsfAccessDeniedException">for credentials that are known and allow nothing here: 403</exception>
    ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// What the authenticators have in common.
/// </summary>
public static class SsfReceiverAuthenticators
{
    /// <summary>
    /// The name of the scope for reading, <c>ssf.read</c>.
    /// </summary>
    public const string ReadScope = "ssf.read";

    /// <summary>
    /// The name of the scope for everything, <c>ssf.manage</c>.
    /// </summary>
    public const string ManageScope = "ssf.manage";

    /// <summary>
    /// An authenticator that knows the receivers of several: the first that knows the credentials says.
    /// </summary>
    public static ISsfReceiverAuthenticator AnyOf(params ISsfReceiverAuthenticator[] authenticators)
    {
        ArgumentNullException.ThrowIfNull(authenticators);
        return new Any([.. authenticators]);
    }

    /// <summary>
    /// An authenticator for the receivers of one transmitter: the given one is asked when that
    /// transmitter is called, and at every other transmitter its receivers are unknown. Without
    /// it an authenticator that does not look at the issuer makes the credentials of one tenant
    /// credentials for all.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter, as its settings have it</param>
    /// <param name="authenticator">knows the receivers of that transmitter</param>
    public static ISsfReceiverAuthenticator ForIssuer(string issuer, ISsfReceiverAuthenticator authenticator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentNullException.ThrowIfNull(authenticator);
        return new OfIssuer(issuer.TrimEnd('/'), authenticator);
    }

    private sealed class OfIssuer(string issuer, ISsfReceiverAuthenticator authenticator) : ISsfReceiverAuthenticator
    {
        public ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            // a request that names no transmitter is one for none of them
            return string.Equals(issuer, request.Issuer, StringComparison.Ordinal) ? authenticator.AuthenticateAsync(request, cancellationToken)
                : ValueTask.FromResult<SsfReceiverIdentity?>(null);
        }
    }

    /// <summary>
    /// The token of a <c>Bearer</c> authorization header (RFC 6750, section 2.1).
    /// </summary>
    /// <returns>the token, <see langword="null"/> if the header is none or of another scheme</returns>
    public static string? BearerToken(string? authorizationHeader)
    {
        const string scheme = "Bearer ";
        if (authorizationHeader is null || !authorizationHeader.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string token = authorizationHeader[scheme.Length..].Trim();
        return (token.Length > 0) ? token : null;
    }

    private sealed class Any(ISsfReceiverAuthenticator[] authenticators) : ISsfReceiverAuthenticator
    {
        public async ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default)
        {
            foreach (ISsfReceiverAuthenticator authenticator in authenticators)
            {
                if (await authenticator.AuthenticateAsync(request, cancellationToken).ConfigureAwait(false) is { } receiver)
                {
                    return receiver;
                }
            }
            return null;
        }
    }
}

/// <summary>
/// Knows one receiver by a fixed bearer token. The receiver may do everything unless it is given
/// <see cref="SsfReceiverAccess.Read"/>.
/// </summary>
public sealed class FixedTokenSsfReceiverAuthenticator : ISsfReceiverAuthenticator
{
    private readonly SsfReceiverIdentity _receiver;

    private readonly byte[] _tokenHash;

    /// <param name="receiver">the name of the receiver</param>
    /// <param name="accessToken">the token it calls with</param>
    /// <param name="access">what it may do</param>
    public FixedTokenSsfReceiverAuthenticator(string receiver, string accessToken, SsfReceiverAccess access = SsfReceiverAccess.Manage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiver);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _receiver = new SsfReceiverIdentity(receiver, access);
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(accessToken));
    }

    /// <inheritdoc/>
    public ValueTask<SsfReceiverIdentity?> AuthenticateAsync(SsfAuthenticationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? token = SsfReceiverAuthenticators.BearerToken(request.Authorization);
        // compared in constant time, and by a hash so that the length does not tell either
        bool known = token is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)), _tokenHash);
        return ValueTask.FromResult(known ? _receiver : null);
    }
}
