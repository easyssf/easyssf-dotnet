using EasySsf.Core.Event;
using EasySsf.Receiver.Transmitter;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Verifies an encoded Security Event Token (RFC 8417).
/// </summary>
public interface ISsfSetVerifier
{
    /// <summary>
    /// Verifies the signature and claims of the given SET.
    /// </summary>
    /// <param name="encodedSet">the SET in JWS compact serialization</param>
    /// <param name="cancellationToken">cancels the verification</param>
    /// <returns>the verified token</returns>
    /// <exception cref="SsfSetVerificationException">if the SET is invalid</exception>
    /// <exception cref="SsfTransmitterUnavailableException">
    /// if the transmitter's metadata or keys cannot be obtained
    /// </exception>
    Task<SsfEventToken> VerifyAsync(string encodedSet, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether SETs of the given issuer are verified by this verifier, that is whether the issuer
    /// is one of the transmitters of the receiver. The issuer of a SET that was rejected is not
    /// verified: before it is used for something that is kept, a metric tag for instance, it has to
    /// be a known one, or every caller of the push endpoint could add a value of its own.
    /// </summary>
    /// <param name="issuer">the issuer, may be <see langword="null"/></param>
    /// <returns><see langword="false"/> by default, as for a verifier that does not tell</returns>
    bool KnowsIssuer(string? issuer)
    {
        return false;
    }
}
