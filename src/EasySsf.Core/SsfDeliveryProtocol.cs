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

    /// <summary>
    /// A verification event carries another <c>state</c> than the receiver asked with. No code of
    /// a specification: SSF 1.0 says what a receiver compares (section 8.1.4.2) and not what it
    /// answers, and the receiver of easyssf answers with this one.
    /// </summary>
    public const string ErrorInvalidState = "invalid_state";

    // ---- the members by the message they belong to

    /// <summary>
    /// The members of a poll request (RFC 8936, section 2.2).
    /// </summary>
    public static IReadOnlySet<string> PollRequestMembers { get; } = new HashSet<string>(StringComparer.Ordinal) { MaxEvents, ReturnImmediately, Ack, SetErrs };

    /// <summary>
    /// The members of a poll response (RFC 8936, section 2.3).
    /// </summary>
    public static IReadOnlySet<string> PollResponseMembers { get; } = new HashSet<string>(StringComparer.Ordinal) { Sets, MoreAvailable };

    /// <summary>
    /// The members of an error: of the response to a push or a poll that is refused (RFC 8935,
    /// section 2.3; RFC 8936, section 2.5.1), and of an entry of <see cref="SetErrs"/> (RFC 8936,
    /// section 2.6).
    /// </summary>
    public static IReadOnlySet<string> ErrorMembers { get; } = new HashSet<string>(StringComparer.Ordinal) { Err, Description };

    /// <summary>
    /// The error codes easyssf knows: the ones of RFC 8935, section 2.4, the ones an OAuth 2.0
    /// protected resource or token endpoint answers with (RFC 6749, section 5.2; RFC 6750, section
    /// 3.1), and the ones easyssf has besides where no specification names one, as a receiver and
    /// a transmitter of easyssf may well talk to each other.
    /// </summary>
    private static readonly HashSet<string> KnownErrorCodes = new(StringComparer.Ordinal)
    {
        // RFC 8935, section 2.4: what a receiver answers a SET with, and reports in setErrs (RFC 8936, section 2.4)
        ErrorInvalidRequest, ErrorInvalidKey, ErrorInvalidIssuer, ErrorInvalidAudience, ErrorAuthenticationFailed, ErrorAccessDenied,
        // OAuth 2.0: a protected resource (RFC 6750, section 3.1)
        "invalid_token", "insufficient_scope",
        // OAuth 2.0: a token endpoint (RFC 6749, section 5.2)
        "invalid_client", "invalid_grant", "unauthorized_client", "unsupported_grant_type", "invalid_scope",
        // OAuth 2.0: an authorization server that cannot answer (RFC 6749, section 4.1.2.1)
        "server_error", "temporarily_unavailable",
        // easyssf: what its receiver refuses a verification event with whose state is not the
        // one it asked with (SSF 1.0, section 8.1.4.2 has no code for it)
        ErrorInvalidState,
        // easyssf: what its transmitter answers a stream management request with, for which
        // SSF 1.0 names no codes
        "not_found", "conflict", "too_many_requests",
    };

    /// <summary>
    /// The error code of an error response of the other side, for a message that is stored or
    /// shown: the code if it is one easyssf knows, and nothing otherwise. What the other side
    /// puts where a code belongs is text of the other side, and may be anything it was sent, a
    /// credential it echoes for instance. A code that is known is a word of a specification.
    /// </summary>
    /// <param name="code">the value of <c>err</c> or <c>error</c>, may be anything</param>
    /// <returns>the code, <see langword="null"/> if it is none that is known</returns>
    public static string? KnownErrorCode(string? code)
    {
        return (code is not null && KnownErrorCodes.Contains(code)) ? code : null;
    }
}
