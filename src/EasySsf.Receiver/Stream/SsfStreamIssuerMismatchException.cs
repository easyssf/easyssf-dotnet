using EasySsf.Core.Stream;
using EasySsf.Core.Support;

namespace EasySsf.Receiver.Stream;

/// <summary>
/// Thrown when the transmitter returned a stream whose issuer is not the issuer the transmitter
/// metadata was obtained from (SSF 1.0, section 8.1.1). Such a stream must not be used: its SETs
/// would not verify.
/// </summary>
public class SsfStreamIssuerMismatchException : SsfStreamException
{
    public SsfStreamIssuerMismatchException(string expectedIssuer, SsfStreamConfiguration stream)
        // not the issuer it returned, which is text of the transmitter: it is at Stream.Issuer
        // for whoever handles this
        : base($"The transmitter returned stream {stream?.StreamId} with another issuer than {SsfUris.ForMessage(expectedIssuer)}", 0, null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Stream = stream;
    }

    /// <summary>
    /// The stream the transmitter returned, for example to delete it if it was created.
    /// </summary>
    public SsfStreamConfiguration Stream { get; }
}
