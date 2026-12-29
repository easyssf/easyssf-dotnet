namespace EasySsf.Transmitter.Stream;

/// <summary>
/// What a secret belongs to.
/// </summary>
/// <param name="Issuer">the issuer of the transmitter</param>
/// <param name="Receiver">the name of the receiver of the stream</param>
/// <param name="StreamId">the identifier of the stream</param>
public sealed record SsfSecretContext(string Issuer, string Receiver, string StreamId);

/// <summary>
/// Keeps the secrets a transmitter is handed away from where it keeps its streams. The one secret
/// there is so far is the <c>authorization_header</c> a receiver wants on the pushes to its stream
/// (RFC 8935, section 2): a credential the transmitter has to send again and again, so it cannot
/// keep a hash of it.
/// <para>
/// A stream is stored with what <see cref="StoreAsync"/> returns in the place of the secret, a
/// reference: the path of the secret in a vault, or the secret encrypted. The secret itself is
/// asked for with <see cref="ResolveAsync"/> right before a push, and for nothing else: a receiver
/// that reads its stream is shown neither the header nor the reference.
/// <see cref="SsfSecretStores.Plain"/> is the default and keeps the secret as its own reference,
/// in clear text with the stream.
/// </para>
/// <para>
/// What an implementation throws from <see cref="StoreAsync"/> refuses the request of the
/// receiver, from <see cref="ResolveAsync"/> has the push tried again later, which is never sent
/// without the header, and from <see cref="DeleteAsync"/> is logged.
/// </para>
/// </summary>
public interface ISsfSecretStore
{
    /// <summary>
    /// Puts a secret away.
    /// </summary>
    /// <param name="context">the stream the secret is for</param>
    /// <param name="secret">the secret</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>what is kept with the stream in its place</returns>
    ValueTask<string> StoreAsync(SsfSecretContext context, string secret, CancellationToken cancellationToken = default);

    /// <summary>
    /// The secret a reference stands for.
    /// </summary>
    /// <param name="context">the stream the secret is for</param>
    /// <param name="reference">what <see cref="StoreAsync"/> returned</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask<string> ResolveAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// The secret is not needed any more: its stream was deleted, or got another one under another
    /// reference.
    /// </summary>
    /// <param name="context">the stream the secret was for</param>
    /// <param name="reference">what <see cref="StoreAsync"/> returned</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask DeleteAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default);
}

/// <summary>
/// The secret store that keeps nothing.
/// </summary>
public static class SsfSecretStores
{
    /// <summary>
    /// A store that keeps nothing: a secret is its own reference and stays with the stream, in
    /// clear text.
    /// </summary>
    public static ISsfSecretStore Plain { get; } = new PlainStore();

    private sealed class PlainStore : ISsfSecretStore
    {
        public ValueTask<string> StoreAsync(SsfSecretContext context, string secret, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(secret);
        }

        public ValueTask<string> ResolveAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(reference);
        }

        public ValueTask DeleteAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }
}
