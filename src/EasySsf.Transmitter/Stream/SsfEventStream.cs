using EasySsf.Core.Event;
using EasySsf.Core.Stream;

namespace EasySsf.Transmitter.Stream;

/// <summary>
/// A stream as the transmitter keeps it: what its receiver asked for, with the
/// <c>Authorization</c> header of a push, what the transmitter supplies, its status, and how
/// often it was disabled.
/// </summary>
/// <param name="StreamId">the identifier of the stream, unique for the transmitter</param>
/// <param name="Receiver">the name of the receiver the stream belongs to</param>
/// <param name="Request">
/// what the receiver asked for; a stream without a delivery is polled. The
/// <c>authorization_header</c> of its delivery is what the <see cref="ISsfSecretStore"/> of the
/// transmitter returned for the header the receiver named, not the header
/// </param>
/// <param name="EventsDelivered">the event types the stream delivers, as URIs</param>
/// <param name="Status">the status of the stream (SSF 1.0, section 8.1.2)</param>
/// <param name="Reason">why the stream has that status, may be <see langword="null"/></param>
/// <param name="Generation">
/// how often the stream was disabled. A SET is queued with the generation of the stream its
/// publisher read; a SET of an earlier generation is of before the stream was disabled, which
/// keeps nothing for later (SSF 1.0, section 8.1.2), and is dropped whenever it turns up.
/// </param>
/// <param name="CreatedAt">when the stream was created</param>
/// <param name="UpdatedAt">when the stream was last changed</param>
/// <param name="ClientId">the OAuth 2.0 client the receiver was when it created the stream, <see langword="null"/> for a receiver that is no client</param>
public sealed record SsfEventStream(string StreamId, string Receiver, SsfStreamRequest Request, IReadOnlyList<string> EventsDelivered,
        SsfStreamState Status, string? Reason, long Generation, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? ClientId = null)
{
    /// <summary>
    /// When the receiver of the stream was seen last: it polled, or it called the stream
    /// management API for the stream. That is the activity an inactivity timeout counts from
    /// (SSF 1.0, section 8.1.1, <c>inactivity_timeout</c>). When the stream was created for a
    /// stream whose receiver was not seen since; kept to the second, and written with
    /// <see cref="ISsfStreamStore.TouchAsync"/>.
    /// </summary>
    public DateTimeOffset LastActivityAt
    {
        get => _lastActivityAt;
        init => _lastActivityAt = DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds());
    }

    private readonly DateTimeOffset _lastActivityAt = DateTimeOffset.FromUnixTimeSeconds(CreatedAt.ToUnixTimeSeconds());

    /// <summary>
    /// How the SETs are delivered: what the receiver asked for, polling if it did not say.
    /// </summary>
    public SsfStreamDelivery Delivery => Request.Delivery ?? SsfStreamDelivery.Poll();

    /// <summary>
    /// Whether the stream delivers events of the type.
    /// </summary>
    public bool Delivers(string eventType)
    {
        return EventsDelivered.Contains(eventType);
    }

    /// <summary>
    /// The status of the stream as a receiver reads it.
    /// </summary>
    public SsfStreamStatus ToStatus()
    {
        return new SsfStreamStatus(StreamId, Status.Value(), Reason);
    }
}

/// <summary>
/// Keeps the streams of a transmitter and their subjects. In memory by default; a database store
/// is a later step.
/// </summary>
public interface ISsfStreamStore
{
    /// <summary>
    /// The stream with the identifier, <see langword="null"/> if there is none.
    /// </summary>
    ValueTask<SsfEventStream?> FindAsync(string streamId, CancellationToken cancellationToken = default);

    /// <summary>
    /// All streams, those of one receiver if one is named, oldest first.
    /// </summary>
    ValueTask<IReadOnlyList<SsfEventStream>> ListAsync(string? receiver = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a stream, in place of the one with its identifier if there is one. Of a stream that
    /// is there, <see cref="SsfEventStream.LastActivityAt"/> is not set back by this: a change of a
    /// stream and its receiver being seen at the same moment must not undo each other.
    /// </summary>
    ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default);

    /// <summary>
    /// Notes that the receiver of a stream was seen, and nothing else of the stream: a receiver
    /// that polls is seen often. Nothing for a stream that is not there. This default reads the
    /// stream and saves it; a store on a database writes the one value.
    /// </summary>
    /// <param name="streamId">the identifier of the stream</param>
    /// <param name="at">when the receiver was seen</param>
    /// <param name="cancellationToken">cancels the call</param>
    async ValueTask TouchAsync(string streamId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(streamId, cancellationToken).ConfigureAwait(false) is { } stream)
        {
            await SaveAsync(stream with { LastActivityAt = at }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes a stream and its subjects.
    /// </summary>
    /// <returns>whether there was one</returns>
    ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps the streams in memory: they are gone when the process ends, and each instance of the
/// application has its own.
/// </summary>
public sealed class InMemorySsfStreamStore : ISsfStreamStore
{
    private readonly Lock _lock = new();

    private readonly OrderedDictionary<string, SsfEventStream> _streams = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public ValueTask<SsfEventStream?> FindAsync(string streamId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(_streams.GetValueOrDefault(streamId));
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfEventStream>> ListAsync(string? receiver = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfEventStream>>(
                _streams.Values.Where(stream => receiver is null || stream.Receiver == receiver).ToArray());
        }
    }

    /// <inheritdoc/>
    public ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_lock)
        {
            // seen meanwhile: what was read before does not set it back
            _streams[stream.StreamId] = (_streams.TryGetValue(stream.StreamId, out SsfEventStream? stored) && stored.LastActivityAt > stream.LastActivityAt)
                ? stream with { LastActivityAt = stored.LastActivityAt } : stream;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask TouchAsync(string streamId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_streams.TryGetValue(streamId, out SsfEventStream? stream))
            {
                _streams[streamId] = stream with { LastActivityAt = at };
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(_streams.Remove(streamId));
        }
    }
}

/// <summary>
/// Decides whether an event about a subject is one for a stream at all. SSF 1.0 leaves to the
/// transmitter which subjects are "appropriate for the stream" (section 7.1,
/// <c>default_subjects</c>), and only the application knows: whether the receiver of the stream
/// may learn about this user, whether the subject belongs to the customer the receiver serves,
/// whether this kind of event is meant for it.
/// <para>
/// The transmitter asks for every stream that would otherwise get the event: one that is not
/// disabled, delivers the event type and, by what its receiver registered, follows the subject or
/// did not leave it out. A stream the filter refuses does not get the event, whatever its receiver
/// registered. The events about a stream itself, a verification for instance, are not asked for.
/// A filter that throws fails the publication: an event is not delivered where nobody could say
/// whether it may be.
/// </para>
/// </summary>
public interface ISsfStreamEventFilter
{
    /// <summary>
    /// Whether the stream gets the event.
    /// </summary>
    /// <param name="stream">the stream, with the receiver it belongs to</param>
    /// <param name="eventType">the event type, as a URI</param>
    /// <param name="subject">the subject of the event</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask<bool> AcceptsAsync(SsfEventStream stream, string eventType, EasySsf.Core.Event.SsfSubject subject, CancellationToken cancellationToken = default);
}

/// <summary>
/// Is told when a receiver asked for a verification event (SSF 1.0, section 8.1.4.2), after the
/// event was queued: for an application that does something of its own then. What it throws is
/// logged by its type and does not fail the request of the receiver.
/// </summary>
public interface ISsfVerificationListener
{
    /// <summary>
    /// A receiver asked for a verification event for its stream, and the event is queued.
    /// </summary>
    /// <param name="stream">the stream</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask VerificationRequestedAsync(SsfEventStream stream, CancellationToken cancellationToken = default);
}
