using EasySsf.Core.Event;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Gives a verifier the policies of a receiver, for an integration that makes a verifier of its
/// configuration and lets the application change or replace it afterwards, as the hosting package
/// does with its <c>ISsfTransmitterCustomizer</c>s. What the configuration demands of a SET then
/// holds for the verifier a transmitter has in the end, whoever made it.
/// </summary>
public static class SsfSetPolicies
{
    /// <summary>
    /// The verifier a transmitter is to have, with the policies of the receiver: what its
    /// configuration demands, the maximum age its settings say for instance, and the policies of
    /// the application.
    /// <para>
    /// A <see cref="JwtSsfSetVerifier"/> takes the policies itself and is returned. It is given
    /// each policy it does not have yet, by <see cref="object.Equals(object)"/>: the verifier an
    /// integration made of its configuration has the policy of that configuration already, and is
    /// not given it a second time if the policy is equal to the one it was made with, as two
    /// <see cref="SsfSetMaxAgePolicy"/> with the same limits are. A policy that demands something
    /// else is added, whoever put the other one there.
    /// </para>
    /// <para>
    /// Any other verifier, one of the application that wraps the verifier of the integration for
    /// instance, is given the policies around it with <see cref="WithPolicies"/>. No verifier
    /// loses a policy by this: one that is wrapped keeps what it demands, as it may be used on its
    /// own as well, so a SET that passes through both is asked about twice, with the same answer.
    /// </para>
    /// </summary>
    /// <param name="verifier">the verifier the transmitter ends up with, after the application had its say</param>
    /// <param name="policies">the policies of the receiver in their order, those of the configuration first</param>
    /// <returns>the verifier to use: the given one, or one around it</returns>
    public static ISsfSetVerifier Apply(ISsfSetVerifier verifier, IEnumerable<ISsfSetPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(policies);
        if (verifier is JwtSsfSetVerifier jwt)
        {
            foreach (ISsfSetPolicy policy in policies)
            {
                jwt.AddPolicyIfAbsent(policy);
            }
            return jwt;
        }
        return verifier.WithPolicies(policies);
    }

    /// <summary>
    /// The verifier with policies that are asked about every SET it has verified, in their order:
    /// a SET one of them refuses is not returned. For a verifier that has no way of its own to
    /// take policies, which <see cref="JwtSsfSetVerifier.AddPolicy"/> is.
    /// </summary>
    /// <param name="verifier">the verifier to put the policies around</param>
    /// <param name="policies">what the receiver demands of a SET beyond what makes it valid</param>
    /// <returns>
    /// a verifier that verifies as the given one and then asks the policies; the given verifier if
    /// there are none
    /// </returns>
    public static ISsfSetVerifier WithPolicies(this ISsfSetVerifier verifier, IEnumerable<ISsfSetPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(policies);
        ISsfSetPolicy[] all = [.. policies];
        if (Array.Exists(all, policy => policy is null))
        {
            throw new ArgumentException("policies must not contain null", nameof(policies));
        }
        return (all.Length == 0) ? verifier : new PolicyVerifier(verifier, all);
    }

    /// <summary>
    /// A policy from a function, for a rule that needs no type of its own.
    /// </summary>
    /// <param name="check">throws <see cref="SsfSetVerificationException"/> for a SET it refuses</param>
    public static ISsfSetPolicy Of(Action<SsfEventToken> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new DelegatePolicy(check);
    }

    private sealed class DelegatePolicy(Action<SsfEventToken> check) : ISsfSetPolicy
    {
        public ValueTask CheckAsync(SsfEventToken eventToken, CancellationToken cancellationToken = default)
        {
            check(eventToken);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PolicyVerifier(ISsfSetVerifier verifier, ISsfSetPolicy[] policies) : ISsfSetVerifier
    {
        public async Task<SsfEventToken> VerifyAsync(string encodedSet, CancellationToken cancellationToken = default)
        {
            SsfEventToken eventToken = await verifier.VerifyAsync(encodedSet, cancellationToken).ConfigureAwait(false);
            foreach (ISsfSetPolicy policy in policies)
            {
                await policy.CheckAsync(eventToken, cancellationToken).ConfigureAwait(false);
            }
            return eventToken;
        }

        public bool KnowsIssuer(string? issuer)
        {
            return verifier.KnowsIssuer(issuer);
        }
    }
}
