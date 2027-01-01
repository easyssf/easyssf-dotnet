using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasySsf.Transmitter.Delivery;

/// <summary>
/// Answers the poll requests of receivers (RFC 8936): what stands behind the poll endpoint of a
/// transmitter. An application replaces it to answer in another way, to hold a request until
/// there is something to deliver (long polling, section 2.2) for example, or to count what its
/// receivers fetch. The one of the transmitter answers at once, also a request with
/// <c>returnImmediately: false</c>: long polling is optional.
/// <para>
/// A service of the application is made from the one of the transmitter
/// (<c>SsfTransmitterParts.PollService</c>) and calls it for what it does not do itself: that one
/// asks whether the stream is the receiver's and polled, reads the request, settles what is
/// acknowledged and reported, and hands out what waits.
/// </para>
/// </summary>
public interface ISsfPollService
{
    /// <summary>
    /// Answers a poll request (RFC 8936, section 2.2): settles what the receiver acknowledges or
    /// reports as erroneous, and returns what waits.
    /// </summary>
    /// <param name="receiver">the receiver that polls</param>
    /// <param name="streamId">the stream it polls, which has to be one of its own</param>
    /// <param name="request">the poll request: <c>maxEvents</c>, <c>returnImmediately</c>, <c>ack</c>, <c>setErrs</c></param>
    /// <param name="cancellationToken">cancels the call, when the receiver went away for instance</param>
    /// <returns>the poll response: <c>sets</c> and <c>moreAvailable</c></returns>
    /// <exception cref="SsfTransmitterException">if the receiver has no such stream, the stream is not polled or the request is not one</exception>
    Task<JsonObject> PollAsync(string receiver, string streamId, JsonElement request, CancellationToken cancellationToken = default);
}
