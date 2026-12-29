using EasySsf.Core.Event;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Remembers which SETs were processed, so that a redelivery of a handled SET is skipped and a SET
/// another instance is handling is left alone. It does not make handling exactly once: an instance
/// that dies after a handler ran and before <see cref="ProcessedAsync"/> hands the SET to the next
/// instance after the lease, which is why handlers are idempotent. Implement it to back it with a
/// shared or durable store.
/// <para>
/// A SET is <see cref="ClaimAsync">claimed</see> before its handlers run and marked
/// <see cref="ProcessedAsync">processed</see> once they succeeded. In between it is <em>in
/// progress</em>: another instance of the application that receives the same SET then neither
/// handles nor acknowledges it, and leaves it to the transmitter's redelivery. An instance that
/// crashes mid-processing leaves the claim behind, so a claim older than the store's lease counts
/// as abandoned and the next instance takes the SET over; handlers have to be idempotent for that
/// reason as well.
/// </para>
/// <para>
/// A granted claim carries a <see cref="SsfJtiClaim.Token"/> that fences it:
/// <see cref="ProcessedAsync"/>, <see cref="ForgetAsync"/> and <see cref="RenewAsync"/> only act on
/// the claim with that token. An instance whose handlers outlived the lease therefore neither
/// completes nor deletes the claim of the instance that took the SET over; the SET belongs to the
/// new holder. An instance whose handlers may run longer than the lease
/// <see cref="RenewAsync">renews</see> its claim meanwhile, so that only a crashed instance loses a
/// SET to another.
/// </para>
/// </summary>
public interface ISsfJtiDedupStore
{
    /// <summary>
    /// Atomically records that the caller is about to handle the SET, unless it was handled before
    /// or is being handled by another instance.
    /// </summary>
    /// <returns>the state of the SET and, if it is new, the token of the claim</returns>
    ValueTask<SsfJtiClaim> ClaimAsync(SsfEventToken eventToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the handlers of a claimed SET succeeded. Does nothing if the claim was taken
    /// over meanwhile, because the handlers outlived the lease: the SET then belongs to the
    /// instance that took it over.
    /// </summary>
    /// <param name="eventToken">the SET</param>
    /// <param name="claim">the claim <see cref="ClaimAsync"/> granted for the SET</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask ProcessedAsync(SsfEventToken eventToken, SsfJtiClaim claim, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the given SET again, because handling it failed and it is expected to be delivered
    /// once more. Does nothing if the claim was taken over meanwhile.
    /// </summary>
    /// <param name="eventToken">the SET</param>
    /// <param name="claim">the claim <see cref="ClaimAsync"/> granted for the SET</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask ForgetAsync(SsfEventToken eventToken, SsfJtiClaim claim, CancellationToken cancellationToken = default);

    /// <summary>
    /// Extends the claim of a SET whose handlers are still running: its age starts over, so it does
    /// not count as abandoned after the lease. Does nothing and returns <see langword="null"/> if
    /// the claim was taken over meanwhile, the SET then belongs to the instance that took it over. A
    /// store that does not renew returns the claim as it is, which leaves the lease as the bound for
    /// the handlers.
    /// </summary>
    /// <param name="eventToken">the SET</param>
    /// <param name="claim">the claim <see cref="ClaimAsync"/> granted for the SET, or the one the last renewal returned</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>
    /// the claim to use from now on, as a store may give a renewed claim a new token;
    /// <see langword="null"/> if the claim was taken over
    /// </returns>
    ValueTask<SsfJtiClaim?> RenewAsync(SsfEventToken eventToken, SsfJtiClaim claim, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<SsfJtiClaim?>(claim);
    }

    /// <summary>
    /// Refuses an issuer this store cannot keep the SETs of, a store in a database for instance
    /// whose column is shorter than the issuer. An integration asks this for the issuer of every
    /// transmitter when it starts, so that what cannot work is said then and not with the first
    /// SET. Any issuer by default, as for a store in memory.
    /// </summary>
    /// <param name="issuer">the issuer of a transmitter</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="ArgumentException">if SETs of that issuer cannot be kept; the message does not quote the issuer</exception>
    ValueTask RequireStorableIssuerAsync(string issuer, CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The key identifying a SET, the same one handlers use for their side effects. It is the
    /// issuer and the <c>jti</c> joined with <c>::</c>, which cannot tell the issuer
    /// <c>https://a</c> with the <c>jti</c> <c>b::c</c> from the issuer <c>https://a::b</c> with
    /// the <c>jti</c> <c>c</c>: a store that takes SETs of several transmitters keeps the two
    /// apart, as the stores of the library do.
    /// </summary>
    /// <seealso cref="SsfEventToken.IdempotencyKey"/>
    static string Key(SsfEventToken eventToken)
    {
        ArgumentNullException.ThrowIfNull(eventToken);
        return eventToken.IdempotencyKey;
    }
}
