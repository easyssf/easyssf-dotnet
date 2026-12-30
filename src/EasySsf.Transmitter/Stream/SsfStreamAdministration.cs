using EasySsf.Core.Stream;

namespace EasySsf.Transmitter.Stream;

/// <summary>
/// What the application itself does with the streams of a transmitter, as opposed to what a
/// receiver does with its own through the stream management API: look at all of them, pause,
/// disable and enable one, delete one, have one verified. This is for whoever operates the
/// transmitter, an administration console or a job; it is not behind the endpoints and asks for no
/// receiver. Who may call it is for what calls it to decide.
/// <para>
/// A status the transmitter changes by itself is told to the receiver with a stream updated event
/// (SSF 1.0, section 8.1.5), which this does. The event reaches the receiver of a stream that was
/// paused or disabled by it as well: it is the one event such a stream still gets.
/// </para>
/// <para>
/// A stream is shown with what stands for the <c>Authorization</c> header of its pushes
/// (<see cref="ISsfSecretStore"/>), which is the header itself unless the transmitter has a secret
/// store: <see cref="SsfEventStream.ToString"/> leaves it out, and so should whatever shows streams
/// to people.
/// </para>
/// </summary>
public sealed class SsfStreamAdministration
{
    private readonly SsfTransmitter _transmitter;

    internal SsfStreamAdministration(SsfTransmitter transmitter)
    {
        _transmitter = transmitter;
    }

    /// <summary>
    /// All streams of the transmitter, of every receiver.
    /// </summary>
    public ValueTask<IReadOnlyList<SsfEventStream>> GetStreamsAsync(CancellationToken cancellationToken = default)
    {
        return _transmitter.AllStreamsAsync(cancellationToken);
    }

    /// <summary>
    /// The stream with an identifier, <see langword="null"/> if the transmitter has none.
    /// </summary>
    public ValueTask<SsfEventStream?> FindStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return _transmitter.FindStreamAsync(streamId, cancellationToken);
    }

    /// <summary>
    /// Changes the status of a stream and tells its receiver with a stream updated event (SSF 1.0,
    /// section 8.1.5). A stream that has the status already is left as it is and no event is sent.
    /// <para>
    /// The status is the receiver's to change as well (section 8.1.2.2): a stream that is paused or
    /// disabled here can be enabled by its receiver.
    /// </para>
    /// </summary>
    /// <param name="streamId">the identifier of the stream</param>
    /// <param name="state">enabled, paused or disabled</param>
    /// <param name="reason">why, for the receiver to read; may be <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the status of the stream now</returns>
    /// <exception cref="SsfTransmitterException">404 if there is no such stream</exception>
    public Task<SsfStreamStatus> UpdateStatusAsync(string streamId, SsfStreamState state, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return _transmitter.SetStreamStatusAsync(streamId, state, reason, cancellationToken);
    }

    /// <summary>
    /// Deletes a stream, with what waits for it and what its receiver registered. The receiver is
    /// not told: there is no event for it, its next request for the stream is answered with 404.
    /// </summary>
    /// <exception cref="SsfTransmitterException">404 if there is no such stream</exception>
    public async Task DeleteStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfEventStream stream = await _transmitter.FindStreamAsync(streamId, cancellationToken).ConfigureAwait(false)
            ?? throw new SsfTransmitterException(404, "There is no such stream");
        await _transmitter.DeleteStreamAsync(stream.Receiver, stream.StreamId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks for the streams whose receiver was not seen for its inactivity timeout
    /// (<see cref="SsfTransmitterSettings.InactivityTimeout"/>, or the one of its registration) and
    /// pauses, disables or deletes them as <see cref="SsfTransmitterSettings.InactivityAction"/>
    /// says; a stream that is paused or disabled is told so with a stream updated event. A
    /// transmitter that was started does this in the background; this is for an application that
    /// decides itself when to look.
    /// </summary>
    /// <returns>the streams that expired, as they were before</returns>
    public Task<IReadOnlyList<SsfEventStream>> ExpireInactiveStreamsAsync(CancellationToken cancellationToken = default)
    {
        return _transmitter.ExpireInactiveStreamsAsync(cancellationToken);
    }

    /// <summary>
    /// Sends a verification event to a stream that its receiver did not ask for, to see that the
    /// stream delivers (SSF 1.0, section 8.1.4.1: a transmitter may send one at any time). It has
    /// no <c>state</c>, and is not held against how often the receiver may ask for one. A disabled
    /// stream gets none, unless its receiver is registered with
    /// <c>VerificationRegardlessOfStatus</c>.
    /// </summary>
    /// <returns>whether an event was queued</returns>
    /// <exception cref="SsfTransmitterException">404 if there is no such stream</exception>
    public Task<bool> SendVerificationAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return _transmitter.SendVerificationAsync(streamId, cancellationToken);
    }
}
