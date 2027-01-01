using EasySsf.Core.Stream;
using EasySsf.Transmitter.Auth;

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

    private readonly ISsfTransmitterAuthorizer _authorizer;

    internal SsfStreamAdministration(SsfTransmitter transmitter, ISsfTransmitterAuthorizer authorizer)
    {
        _transmitter = transmitter;
        _authorizer = authorizer;
    }

    private ValueTask CheckAsync(SsfTransmitterOperation operation, CancellationToken cancellationToken)
    {
        return _authorizer.CheckAsync(operation, new SsfAuthorizationContext(_transmitter.Settings.Issuer), cancellationToken);
    }

    /// <summary>
    /// Asks whether the caller may do something to a stream, with its receiver if the stream is
    /// there: before anything is done, and before the answer, so that whoever may not look does
    /// not learn whether the stream is there.
    /// </summary>
    private async ValueTask<SsfEventStream?> CheckAsync(SsfTransmitterOperation operation, string streamId, CancellationToken cancellationToken)
    {
        SsfEventStream? stream = await _transmitter.FindStreamAsync(streamId, cancellationToken).ConfigureAwait(false);
        await _authorizer.CheckAsync(operation, new SsfAuthorizationContext(_transmitter.Settings.Issuer, stream?.Receiver, streamId), cancellationToken)
            .ConfigureAwait(false);
        return stream;
    }

    /// <summary>
    /// All streams of the transmitter, of every receiver.
    /// </summary>
    public async ValueTask<IReadOnlyList<SsfEventStream>> GetStreamsAsync(CancellationToken cancellationToken = default)
    {
        await CheckAsync(SsfTransmitterOperation.StreamRead, cancellationToken).ConfigureAwait(false);
        return await _transmitter.AllStreamsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The stream with an identifier, <see langword="null"/> if the transmitter has none.
    /// </summary>
    public ValueTask<SsfEventStream?> FindStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return CheckAsync(SsfTransmitterOperation.StreamRead, streamId, cancellationToken);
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
    public async Task<SsfStreamStatus> UpdateStatusAsync(string streamId, SsfStreamState state, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        await CheckAsync(SsfTransmitterOperation.StreamStatus, streamId, cancellationToken).ConfigureAwait(false);
        return await _transmitter.SetStreamStatusAsync(streamId, state, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a stream, with what waits for it and what its receiver registered. The receiver is
    /// not told: there is no event for it, its next request for the stream is answered with 404.
    /// </summary>
    /// <exception cref="SsfTransmitterException">404 if there is no such stream</exception>
    public async Task DeleteStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfEventStream stream = await CheckAsync(SsfTransmitterOperation.StreamDelete, streamId, cancellationToken).ConfigureAwait(false)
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
    public async Task<IReadOnlyList<SsfEventStream>> ExpireInactiveStreamsAsync(CancellationToken cancellationToken = default)
    {
        await CheckAsync(SsfTransmitterOperation.StreamExpire, cancellationToken).ConfigureAwait(false);
        return await _transmitter.ExpireInactiveStreamsAsync(cancellationToken).ConfigureAwait(false);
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
    public async Task<bool> SendVerificationAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        await CheckAsync(SsfTransmitterOperation.StreamVerify, streamId, cancellationToken).ConfigureAwait(false);
        return await _transmitter.SendVerificationAsync(streamId, cancellationToken).ConfigureAwait(false);
    }
}
