using EasySsf.Core;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Thrown when a SET is rejected. Carries the error code reported to the transmitter (RFC 8935,
/// section 2.4).
/// </summary>
public class SsfSetVerificationException : Exception
{
    /// <inheritdoc cref="SsfDeliveryProtocol.InvalidRequest"/>
    public const string InvalidRequest = SsfDeliveryProtocol.InvalidRequest;

    /// <inheritdoc cref="SsfDeliveryProtocol.InvalidKey"/>
    public const string InvalidKey = SsfDeliveryProtocol.InvalidKey;

    /// <inheritdoc cref="SsfDeliveryProtocol.InvalidIssuer"/>
    public const string InvalidIssuer = SsfDeliveryProtocol.InvalidIssuer;

    /// <inheritdoc cref="SsfDeliveryProtocol.InvalidAudience"/>
    public const string InvalidAudience = SsfDeliveryProtocol.InvalidAudience;

    /// <summary>
    /// RFC 8935, section 2.4: the receiver could not authenticate the transmitter. Also for an
    /// the code of a policy of the receiver that refuses a SET for who sent it.
    /// </summary>
    public const string AuthenticationFailed = SsfDeliveryProtocol.AuthenticationFailed;

    /// <summary>
    /// RFC 8935, section 2.4: the transmitter is not allowed to deliver to the receiver. Also for
    /// the code of a policy of the receiver that refuses a SET the transmitter may not send.
    /// </summary>
    public const string AccessDenied = SsfDeliveryProtocol.AccessDenied;

    /// <summary>
    /// The state of a verification event is not the expected one (SSF 1.0, section 8.1.4.1).
    /// </summary>
    public const string InvalidState = "invalid_state";

    public SsfSetVerificationException(string errorCode, string message)
        : this(errorCode, message, null)
    {
    }

    public SsfSetVerificationException(string errorCode, string message, Exception? innerException)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    /// <summary>
    /// The error code reported to the transmitter: one of the constants of this class.
    /// </summary>
    public string ErrorCode { get; }
}
