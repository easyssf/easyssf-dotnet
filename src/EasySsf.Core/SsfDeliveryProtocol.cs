namespace EasySsf.Core;

/// <summary>
/// The names the two delivery methods are spoken with: the media type of a SET, the members of a
/// poll request and response (RFC 8936), the members of an error and the error codes (RFC 8935,
/// shared by RFC 8936). A receiver and a transmitter write them from here, so that both sides
/// spell them the same.
/// </summary>
public static class SsfDeliveryProtocol
{
    /// <summary>
    /// The media type of a SET that is pushed (RFC 8935, section 2.1).
    /// </summary>
    public const string SetMediaType = "application/secevent+jwt";

    /// <summary>
    /// The <c>typ</c> header of a SET (RFC 8417, section 2.3).
    /// </summary>
    public const string SetJwtType = "secevent+jwt";

    /// <summary>
    /// Poll request (RFC 8936, section 2.2): how many SETs the receiver takes at most; 0 to only
    /// acknowledge.
    /// </summary>
    public const string MaxEvents = "maxEvents";

    /// <summary>
    /// Poll request (RFC 8936, section 2.2): whether the transmitter answers at once, also without
    /// SETs, rather than waiting for some (long polling).
    /// </summary>
    public const string ReturnImmediately = "returnImmediately";

    /// <summary>
    /// Poll request (RFC 8936, section 2.2): the <c>jti</c>s of the SETs the receiver acknowledges.
    /// </summary>
    public const string Ack = "ack";

    /// <summary>
    /// Poll request: the SETs the receiver could not accept, an error each by <c>jti</c> (RFC 8936,
    /// section 2.6).
    /// </summary>
    public const string SetErrs = "setErrs";

    /// <summary>
    /// Poll response (RFC 8936, section 2.3): the SETs, each by its <c>jti</c>.
    /// </summary>
    public const string Sets = "sets";

    /// <summary>
    /// Poll response (RFC 8936, section 2.3): whether the transmitter has more SETs than the
    /// response holds.
    /// </summary>
    public const string MoreAvailable = "moreAvailable";

    /// <summary>
    /// The error code of the response to a push that is refused (RFC 8935, section 2.3) and of an
    /// entry of <see cref="SetErrs"/>, one of section 2.4 of RFC 8935.
    /// </summary>
    public const string Err = "err";

    /// <summary>
    /// What went wrong, for a person to read (RFC 8935, section 2.3).
    /// </summary>
    public const string Description = "description";

    /// <summary>
    /// RFC 8935, section 2.4: the request or the SET cannot be parsed or is otherwise invalid.
    /// </summary>
    public const string ErrorInvalidRequest = "invalid_request";

    /// <summary>
    /// RFC 8935, section 2.4: the key of the SET is not known, or the SET cannot be verified or
    /// decrypted with it.
    /// </summary>
    public const string ErrorInvalidKey = "invalid_key";

    /// <summary>
    /// RFC 8935, section 2.4: the issuer of the SET is not one the receiver takes SETs from.
    /// </summary>
    public const string ErrorInvalidIssuer = "invalid_issuer";

    /// <summary>
    /// RFC 8935, section 2.4: the SET is for another audience.
    /// </summary>
    public const string ErrorInvalidAudience = "invalid_audience";

    /// <summary>
    /// RFC 8935, section 2.4: the receiver could not authenticate the transmitter.
    /// </summary>
    public const string ErrorAuthenticationFailed = "authentication_failed";

    /// <summary>
    /// RFC 8935, section 2.4: the transmitter is not allowed to deliver to the receiver.
    /// </summary>
    public const string ErrorAccessDenied = "access_denied";
}
