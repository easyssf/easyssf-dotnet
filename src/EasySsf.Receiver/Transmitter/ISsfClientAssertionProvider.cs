namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// Provides the JWT the receiver authenticates with at the token endpoint as
/// <c>client_assertion</c> (RFC 7523, section 2.2), when the receiver does not sign it itself: a
/// token the platform issues for the workload, such as the projected service account token of a
/// Kubernetes pod, which the authorization server accepts through a federation with the issuer of
/// the platform. Implement it to obtain the assertion in another way than from a file, for example
/// from a metadata service or an agent of the platform.
/// </summary>
/// <seealso cref="FileSsfClientAssertionProvider"/>
/// <seealso cref="ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion"/>
public interface ISsfClientAssertionProvider
{
    /// <summary>
    /// Called for every token request, so an implementation that caches the assertion has to mind
    /// its expiry. If it throws, or returns nothing, the token request fails as if the token
    /// endpoint were unavailable and is tried again.
    /// </summary>
    /// <returns>the assertion, a JWT in compact serialization that is valid now</returns>
    ValueTask<string?> GetClientAssertionAsync(CancellationToken cancellationToken = default);
}
