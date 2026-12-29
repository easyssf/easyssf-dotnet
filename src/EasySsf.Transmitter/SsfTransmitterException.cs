namespace EasySsf.Transmitter;

/// <summary>
/// A request of a receiver the transmitter refuses, with the HTTP status that says why (SSF 1.0,
/// section 8.1): 400 for a request it cannot read, 404 for a stream the receiver does not have,
/// 409 for a stream that is one too many, 429 for a verification asked for too soon.
/// </summary>
public sealed class SsfTransmitterException : Exception
{
    /// <param name="status">the HTTP status</param>
    /// <param name="message">what is wrong, for the receiver to read: no secrets</param>
    /// <param name="retryAfter">when to ask again, for 429</param>
    public SsfTransmitterException(int status, string message, TimeSpan? retryAfter = null)
        : base(message)
    {
        Status = status;
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// The HTTP status the request is answered with.
    /// </summary>
    public int Status { get; }

    /// <summary>
    /// When the receiver may ask again, <see langword="null"/> unless the transmitter says.
    /// </summary>
    public TimeSpan? RetryAfter { get; }
}
