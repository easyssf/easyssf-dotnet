using System.Text.Json.Nodes;

using EasySsf.Core.Event;

namespace EasySsf.Transmitter.Stream;

/// <summary>
/// For whom something is mapped: the stream and its receiver, and the event it is about. An
/// <see cref="ISsfSubjectMapper"/> and an <see cref="ISsfEventMapper"/> are handed one for every
/// SET, and read from it what their answer depends on: the receiver, the OAuth 2.0 client it is,
/// the event type.
/// <para>
/// It also carries the subject mapper itself, as <see cref="ToReceiver(SsfSubject)"/>: whatever
/// else in an event names a subject is mapped with it, and so comes out as the same identifier the
/// receiver finds in <c>sub_id</c>. A context is made for one SET, or for one request of a
/// receiver.
/// </para>
/// </summary>
public sealed class SsfEventMappingContext
{
    private readonly ISsfSubjectMapper _subjectMapper;

    internal SsfEventMappingContext(SsfEventStream stream, string? eventType, SsfSubject? subject, ISsfSubjectMapper subjectMapper)
    {
        Stream = stream;
        EventType = eventType;
        Subject = subject;
        _subjectMapper = subjectMapper;
    }

    /// <summary>
    /// The stream, with what its receiver asked for.
    /// </summary>
    public SsfEventStream Stream { get; }

    /// <summary>
    /// The name of the receiver of the stream.
    /// </summary>
    public string Receiver => Stream.Receiver;

    /// <summary>
    /// The OAuth 2.0 client the receiver was when it created the stream, <see langword="null"/>
    /// for a receiver that is no client, one with a fixed token for instance. An identity provider
    /// that gives its clients pairwise subject identifiers (OpenID Connect Core 1.0, section 8.1)
    /// computes the identifier of a SET for this client, so that the receiver finds in its SETs
    /// the <c>sub</c> it finds in its ID tokens.
    /// </summary>
    public string? ClientId => Stream.ClientId;

    /// <summary>
    /// The type of the event that is mapped, as a URI; <see langword="null"/> when a receiver
    /// names a subject to add to or remove from its stream, which is about no event.
    /// </summary>
    public string? EventType { get; }

    /// <summary>
    /// The subject of the event that is mapped, as the application published it;
    /// <see langword="null"/> outside of an event.
    /// </summary>
    public SsfSubject? Subject { get; }

    /// <summary>
    /// Maps another subject than the one of the event for the receiver, with the subject mapper of
    /// the transmitter: a subject inside the payload of an event.
    /// </summary>
    /// <returns>the subject identifier for the receiver; <see langword="null"/> or empty if the receiver is not to hear about that subject</returns>
    public JsonObject? ToReceiver(SsfSubject other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _subjectMapper.ToReceiver(this, other);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"SsfEventMappingContext[stream={Stream.StreamId}, receiver={Receiver}, eventType={EventType}]";
    }
}

/// <summary>
/// Says how a receiver knows a subject. An application publishes an event about a subject as it
/// knows it itself; by default every receiver gets that subject as it is. An application whose
/// receivers know its subjects by other identifiers plugs this in: pairwise identifiers, where
/// every receiver has an identifier of its own for a user so that two receivers cannot tell that
/// they hear about the same one; an identifier in another format for a receiver that asks for
/// one; or nothing at all for a receiver that has no business with the subject.
/// <para>
/// It works in both directions, and the two have to fit: <see cref="ToReceiver"/> gives the
/// subject identifier of a SET for a stream, and <see cref="FromReceiver"/> takes a subject a
/// receiver names when it adds or removes one (SSF 1.0, section 8.1.3) back to the one the
/// application publishes, which is what the streams are asked for when an event comes.
/// </para>
/// </summary>
public interface ISsfSubjectMapper
{
    /// <summary>
    /// The subject identifier a receiver gets for a subject of the application: the <c>sub_id</c>
    /// of a SET, and whatever else in an event names a subject and is mapped through
    /// <see cref="SsfEventMappingContext.ToReceiver"/>.
    /// </summary>
    /// <param name="context">the stream and its receiver, with the client the receiver is, and the event type</param>
    /// <param name="subject">a subject as the application knows it: the one of the event, or one from its payload</param>
    /// <returns>
    /// the subject identifier for that receiver (RFC 9493, or a complex subject);
    /// <see langword="null"/> or empty if the receiver is not to hear about this subject. For the
    /// subject of an event the stream gets no SET then
    /// </returns>
    JsonObject? ToReceiver(SsfEventMappingContext context, SsfSubject subject);

    /// <summary>
    /// The subject as the application publishes it, for a subject a receiver names when it adds one
    /// to its stream or removes one from it. By default the subject as it is.
    /// </summary>
    /// <param name="context">the stream and its receiver; it is about no event</param>
    /// <param name="subject">the subject identifier as the receiver sent it</param>
    /// <returns>
    /// the subject the application publishes events about; <see langword="null"/> if the receiver
    /// names a subject that is none of its own, which is answered with 404
    /// </returns>
    JsonObject? FromReceiver(SsfEventMappingContext context, JsonObject subject)
    {
        return subject;
    }
}

/// <summary>
/// Says what the payload of an event is for a receiver. The subject of a SET is mapped by the
/// <see cref="ISsfSubjectMapper"/>; this is for what the payload of an event says besides: a member
/// that names a subject too and has to name it as the receiver knows it, or a member one receiver
/// gets and another does not. It is not asked for the events about a stream itself, the
/// verification and the stream updated event (SSF 1.0, sections 8.1.4.1 and 8.1.5).
/// </summary>
public interface ISsfEventMapper
{
    /// <summary>
    /// The payload of an event in the SET a stream gets.
    /// </summary>
    /// <param name="context">the stream and its receiver, the event type and the subject of the event</param>
    /// <param name="payload">the payload as the application published it, a copy the mapper may change</param>
    /// <returns>
    /// the payload for that receiver, which may be empty; <see langword="null"/> if the receiver is
    /// not to get the event, and the stream gets no SET then
    /// </returns>
    JsonObject? ToReceiver(SsfEventMappingContext context, JsonObject payload);
}

/// <summary>
/// Mappers from functions, the ones that change nothing, and chains of them.
/// </summary>
public static class SsfMappers
{
    /// <summary>
    /// Every receiver knows a subject as the application does.
    /// </summary>
    public static ISsfSubjectMapper IdentitySubjects { get; } = new SubjectMapper((_, subject) => JsonObject.Create(subject.Raw), null);

    /// <summary>
    /// Every receiver gets the payload as the application published it.
    /// </summary>
    public static ISsfEventMapper IdentityEvents { get; } = new EventMapper((_, payload) => payload);

    /// <summary>
    /// A subject mapper from functions.
    /// </summary>
    /// <param name="toReceiver">see <see cref="ISsfSubjectMapper.ToReceiver"/></param>
    /// <param name="fromReceiver">see <see cref="ISsfSubjectMapper.FromReceiver"/>; the subject as it is if <see langword="null"/></param>
    public static ISsfSubjectMapper Subjects(Func<SsfEventMappingContext, SsfSubject, JsonObject?> toReceiver,
            Func<SsfEventMappingContext, JsonObject, JsonObject?>? fromReceiver = null)
    {
        ArgumentNullException.ThrowIfNull(toReceiver);
        return new SubjectMapper(toReceiver, fromReceiver);
    }

    /// <summary>
    /// An event mapper from a function.
    /// </summary>
    public static ISsfEventMapper Events(Func<SsfEventMappingContext, JsonObject, JsonObject?> toReceiver)
    {
        ArgumentNullException.ThrowIfNull(toReceiver);
        return new EventMapper(toReceiver);
    }

    /// <summary>
    /// A mapper that asks this one and then the next, which gets what this one made of a payload;
    /// a receiver that one of them keeps an event from does not get it, and the next is not asked
    /// then.
    /// </summary>
    public static ISsfEventMapper AndThen(this ISsfEventMapper first, ISsfEventMapper next)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(next);
        return new EventMapper((context, payload) => (first.ToReceiver(context, payload) is { } mapped) ? next.ToReceiver(context, mapped) : null);
    }

    private sealed class SubjectMapper(Func<SsfEventMappingContext, SsfSubject, JsonObject?> toReceiver,
            Func<SsfEventMappingContext, JsonObject, JsonObject?>? fromReceiver) : ISsfSubjectMapper
    {
        public JsonObject? ToReceiver(SsfEventMappingContext context, SsfSubject subject)
        {
            return toReceiver(context, subject);
        }

        public JsonObject? FromReceiver(SsfEventMappingContext context, JsonObject subject)
        {
            return (fromReceiver is null) ? subject : fromReceiver(context, subject);
        }
    }

    private sealed class EventMapper(Func<SsfEventMappingContext, JsonObject, JsonObject?> toReceiver) : ISsfEventMapper
    {
        public JsonObject? ToReceiver(SsfEventMappingContext context, JsonObject payload)
        {
            return toReceiver(context, payload);
        }
    }
}
