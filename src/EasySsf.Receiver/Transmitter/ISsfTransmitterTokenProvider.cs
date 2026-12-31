namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// Provides the access token the receiver authenticates with when it calls the stream management
/// and poll endpoints of the transmitter. Implement it to obtain the token in another way than the
/// built-in ones.
/// </summary>
public interface ISsfTransmitterTokenProvider
{
    /// <returns>
    /// the access token to send as bearer token, or <see langword="null"/> to call the transmitter
    /// without authentication
    /// </returns>
    ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Called when the transmitter rejected the access token (HTTP 401), so that the next call of
    /// <see cref="GetAccessTokenAsync"/> returns a new one. Does nothing by default.
    /// </summary>
    void Invalidate()
    {
    }
}

/// <summary>
/// Token providers for the simple cases.
/// </summary>
public static class SsfTransmitterTokenProviders
{
    /// <summary>
    /// What a provider that failed has to say in a message that is logged or shown, the last error
    /// of a poll in the health of an application for instance: the message of the exception if
    /// the provider is the one of easyssf, <see cref="ClientCredentialsSsfTransmitterTokenProvider"/>,
    /// whose messages name the token endpoint without what may be a secret; the type of the
    /// exception for any other provider, whatever the type and wherever the provider is from. What
    /// an application or an integration writes into an exception are its words, and may quote the
    /// URL it called.
    /// </summary>
    /// <param name="provider">the provider that failed</param>
    /// <param name="failure">what it threw</param>
    /// <returns>the message or the name of the type</returns>
    public static string ReasonOf(ISsfTransmitterTokenProvider? provider, Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return (provider?.GetType() == typeof(ClientCredentialsSsfTransmitterTokenProvider)) ? failure.Message
            : failure.GetType().FullName ?? failure.GetType().Name;
    }

    /// <summary>
    /// Calls the transmitter without authentication.
    /// </summary>
    public static ISsfTransmitterTokenProvider None { get; } = new FixedTokenProvider(null);

    /// <summary>
    /// Always sends the given token, for example one issued out of band.
    /// </summary>
    /// <param name="accessToken">the access token, <see langword="null"/> for no authentication</param>
    public static ISsfTransmitterTokenProvider Fixed(string? accessToken)
    {
        return new FixedTokenProvider(accessToken);
    }

    private sealed class FixedTokenProvider(string? accessToken) : ISsfTransmitterTokenProvider
    {
        public ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(accessToken);
        }
    }
}
