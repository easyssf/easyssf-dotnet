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
    /// Stores a stream, in place of the one with its identifier if there is one.
    /// </summary>
    ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a stream and its subjects.
    /// </summary>
    /// <returns>whether there was one</returns>
    ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a subject to a stream (SSF 1.0, section 8.1.3.2): the stream follows it, also where it
    /// was removed before.
    /// </summary>
    ValueTask AddSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a subject from a stream (SSF 1.0, section 8.1.3.3): the stream leaves it out, also
    /// where it has all subjects by default.
    /// </summary>
    ValueTask RemoveSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a stream is told of events about a subject.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="subject">the subject of an event</param>
    /// <param name="allByDefault">whether a stream has all subjects until some are removed</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask<bool> HasSubjectAsync(string streamId, SsfSubject subject, bool allByDefault, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ISsfStreamStore"/> in memory.
/// <para>
/// A subject a receiver registered stands for the subject of an event if the two are the same
/// identifier, or if every member of a registered complex subject is the same as that member of
/// the event's subject: a stream that follows a user is told of an event about a session of that
/// user. A simple identifier that is registered also stands for the <c>user</c> of a complex
/// subject.
/// </para>
/// </summary>
public sealed class InMemorySsfStreamStore : ISsfStreamStore
{
    private readonly Lock _lock = new();

    private readonly OrderedDictionary<string, SsfEventStream> _streams = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<SsfSubject>> _added = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<SsfSubject>> _removed = new(StringComparer.Ordinal);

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
            _streams[stream.StreamId] = stream;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _added.Remove(streamId);
            _removed.Remove(streamId);
            return ValueTask.FromResult(_streams.Remove(streamId));
        }
    }

    /// <inheritdoc/>
    public ValueTask AddSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        Move(streamId, subject, _removed, _added);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        Move(streamId, subject, _added, _removed);
        return ValueTask.CompletedTask;
    }

    private void Move(string streamId, SsfSubject subject, Dictionary<string, List<SsfSubject>> from, Dictionary<string, List<SsfSubject>> to)
    {
        ArgumentNullException.ThrowIfNull(subject);
        lock (_lock)
        {
            from.GetValueOrDefault(streamId)?.RemoveAll(other => other.Equals(subject));
            if (!to.TryGetValue(streamId, out List<SsfSubject>? subjects))
            {
                to[streamId] = subjects = [];
            }
            if (!subjects.Contains(subject))
            {
                subjects.Add(subject);
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> HasSubjectAsync(string streamId, SsfSubject subject, bool allByDefault, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        lock (_lock)
        {
            if (_removed.GetValueOrDefault(streamId)?.Any(removed => SsfSubjectMatching.StandsFor(removed, subject)) == true)
            {
                return ValueTask.FromResult(false);
            }
            return ValueTask.FromResult(allByDefault || _added.GetValueOrDefault(streamId)?.Any(added => SsfSubjectMatching.StandsFor(added, subject)) == true);
        }
    }
}

/// <summary>
/// Which subject a receiver registered stands for the subject of an event, for a store of streams.
/// </summary>
public static class SsfSubjectMatching
{
    /// <summary>
    /// Whether a subject a receiver registered stands for the subject of an event: the two are the
    /// same identifier, or every member of a registered complex subject is the same as that member
    /// of the event's subject, or a simple identifier that is registered is the <c>user</c> of a
    /// complex subject.
    /// </summary>
    public static bool StandsFor(SsfSubject registered, SsfSubject ofEvent)
    {
        if (registered.Equals(ofEvent))
        {
            return true;
        }
        if (registered.IsComplex)
        {
            return ofEvent.IsComplex && registered.MemberIdentifiers.All(member =>
                ofEvent.MemberIdentifiers.TryGetValue(member.Key, out SsfSubjectIdentifier? other) && Same(member.Value, other));
        }
        return registered.Identifier is { } identifier && ofEvent.User is { } user && Same(identifier, user);
    }

    private static bool Same(SsfSubjectIdentifier one, SsfSubjectIdentifier other)
    {
        return one.Equals(other);
    }
}
