using EasySsf.Core.Event;
using EasySsf.Receiver.Set;

namespace EasySsf.Receiver.Tests.Set;

/// <summary>
/// A verifier for tests of what happens after verification: builds the token from a delegate.
/// </summary>
/// <param name="verify">builds the token of a SET or rejects it</param>
/// <param name="knownIssuers">the issuers of the transmitters of the receiver, none if left out</param>
public sealed class DelegateVerifier(Func<string, SsfEventToken> verify, params string[] knownIssuers) : ISsfSetVerifier
{
    public bool KnowsIssuer(string? issuer)
    {
        return issuer is not null && knownIssuers.Contains(issuer);
    }

    public SsfEventToken Verify(string encodedSet)
    {
        return verify(encodedSet);
    }

    public Task<SsfEventToken> VerifyAsync(string encodedSet, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(verify(encodedSet));
    }
}
