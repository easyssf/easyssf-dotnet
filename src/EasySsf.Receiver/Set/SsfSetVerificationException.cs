using EasySsf.Core;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Thrown when a SET is rejected. Carries the error code reported to the transmitter (RFC 8935,
/// section 2.4).
/// </summary>
public class SsfSetVerificationException : Exception
{
    /// <inheritdoc cref="SsfDeliveryProtocol.ErrorInvalidRequest"/>
    public const string InvalidRequest = SsfDeliveryProtocol.ErrorInvalidRequest;

    /// <inheritdoc cref="SsfDeliveryProtocol.ErrorInvalidKey"/>
    public const string InvalidKey = SsfDeliveryProtocol.ErrorInvalidKey;

    /// <inheritdoc cref="SsfDeliveryProtocol.ErrorInvalidIssuer"/>
    public const string InvalidIssuer = SsfDeliveryProtocol.ErrorInvalidIssuer;

    /// <inheritdoc cref="SsfDeliveryProtocol.ErrorInvalidAudience"/>
    public const string InvalidAudience = SsfDeliveryProtocol.ErrorInvalidAudience;

    /// <summary>
    /// RFC 8935, section 2.4: the receiver could not authenticate the transmitter. Also for an
    /// the code of a policy of the receiver that refuses a SET for who sent it.
    /// </summary>
    public const string AuthenticationFailed = SsfDeliveryProtocol.ErrorAuthenticationFailed;

    /// <summary>
    /// RFC 8935, section 2.4: the transmitter is not allowed to deliver to the receiver. Also for
    /// the code of a policy of the receiver that refuses a SET the transmitter may not send.
    /// </summary>
    public const string AccessDenied = SsfDeliveryProtocol.ErrorAccessDenied;

    /// <summary>
    /// The state of a verification event is not the expected one (SSF 1.0, section 8.1.4.1).
    /// </summary>
    public const string InvalidState = SsfDeliveryProtocol.ErrorInvalidState;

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
