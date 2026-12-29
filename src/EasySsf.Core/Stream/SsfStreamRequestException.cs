namespace EasySsf.Core.Stream;

/// <summary>
/// A request of a receiver for a stream that a transmitter cannot read: a member of the wrong
/// type, or one that is required and missing. A transmitter answers it with 400 (SSF 1.0, section
/// 8.1.1.1).
/// </summary>
public sealed class SsfStreamRequestException : ArgumentException
{
    /// <param name="member">the member that is refused, <c>delivery.endpoint_url</c> for instance</param>
    /// <param name="message">what is wrong with it, to follow its name: "must be a string"</param>
    public SsfStreamRequestException(string member, string message)
        : base(member + " " + message)
    {
        Member = member;
    }

    /// <summary>
    /// The member that is refused, with the path to it: <c>delivery.endpoint_url</c>.
    /// </summary>
    public string Member { get; }
}
