using System.Text.Json;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Risc;
using EasySsf.Core.Scim;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;

namespace EasySsf.Receiver.Event;

/// <summary>
/// A verified <see cref="SsfEventToken"/> together with convenient, alias-aware access to its
/// events and subjects. Passed to every <see cref="ISsfEventHandler"/>.
/// </summary>
public sealed class SsfEventContext
{
    private SsfSubject? _subject;

    private IReadOnlyCollection<string>? _eventTypes;

    private IReadOnlyList<ISsfEvent>? _events;

    /// <param name="eventToken">the verified SET</param>
    /// <param name="subjectIssuers">
    /// the issuers the transmitter of the SET is responsible for besides its own, see
    /// <see cref="SubjectIssuers"/>; none if <see langword="null"/>
    /// </param>
    public SsfEventContext(SsfEventToken eventToken, IEnumerable<string?>? subjectIssuers = null)
    {
        ArgumentNullException.ThrowIfNull(eventToken);
        EventToken = eventToken;
        List<string> issuers = [];
        if (!string.IsNullOrEmpty(eventToken.Iss))
        {
            issuers.Add(eventToken.Iss);
        }
        foreach (string? issuer in subjectIssuers ?? [])
        {
            if (!string.IsNullOrWhiteSpace(issuer) && !issuers.Contains(issuer))
            {
                issuers.Add(issuer);
            }
        }
        SubjectIssuers = issuers.AsReadOnly();
    }

    /// <summary>
    /// The verified SET.
    /// </summary>
    public SsfEventToken EventToken { get; }

    /// <summary>
    /// The key for making the side effects of a handler idempotent, the issuer and <c>jti</c> of
    /// the SET: a SET is handled at least once, not exactly once (see
    /// <see cref="ISsfEventHandler"/>).
    /// </summary>
    public string IdempotencyKey => EventToken.IdempotencyKey;

    /// <summary>
    /// The issuers the transmitter of the SET is responsible for: its own, the <c>iss</c> of the
    /// SET, first, and those the receiver was told it may name subjects of. A handler acts on the
    /// users, sessions and tokens of these issuers only, whatever the subject of the event names:
    /// the signature of a SET proves who sent it, not that the sender is responsible for the
    /// subject. With several transmitters, the identity providers of the tenants of an application
    /// for instance, this keeps one from ending the sessions of the users of another.
    /// </summary>
    public IReadOnlyList<string> SubjectIssuers { get; }

    /// <summary>
    /// The event type URIs contained in the SET.
    /// </summary>
    public IReadOnlyCollection<string> EventTypes => _eventTypes ??= EventToken.Events.Keys.ToList().AsReadOnly();

    /// <summary>
    /// The events of the SET as the types of their families, in the order of its <c>events</c>
    /// claim: <see cref="SsfCaepEvent"/>, <see cref="SsfRiscEvent"/>, <see cref="SsfScimEvent"/>,
    /// <see cref="SsfStreamEvent"/> for the events about the stream, and
    /// <see cref="SsfGenericEvent"/> for an event type no family has.
    /// </summary>
    public IReadOnlyList<ISsfEvent> Events => _events ??= EventToken.Events.Select(e => Typed(e.Key, e.Value)).ToArray();

    /// <summary>
    /// The events of the SET that are of a type: <c>EventsOf&lt;SsfCaepEvent&gt;()</c> for the
    /// CAEP events.
    /// </summary>
    /// <typeparam name="T">
    /// the type of the events: a family, <see cref="SsfGenericEvent"/> for the event types that
    /// have no model, or <see cref="ISsfEvent"/> for all
    /// </typeparam>
    /// <returns>the events of that type in the order of the SET, empty if there is none</returns>
    /// <exception cref="ArgumentException">for a type the receiver makes no events of, see <see cref="RequireEventType{T}"/></exception>
    public IReadOnlyList<T> EventsOf<T>()
        where T : ISsfEvent
    {
        RequireEventType<T>();
        return Events.OfType<T>().ToArray();
    }

    /// <summary>
    /// The types the events of a SET are made as, see <see cref="Events"/>.
    /// </summary>
    private static readonly Type[] MadeAs = [typeof(SsfCaepEvent), typeof(SsfRiscEvent), typeof(SsfScimEvent), typeof(SsfStreamEvent), typeof(SsfGenericEvent)];

    /// <summary>
    /// Refuses a type no event of a SET is: the receiver makes the events as the types of the
    /// families and as <see cref="SsfGenericEvent"/>, and has no way to make one of a type of the
    /// application's own, whose handler would wait for events that never come. An event type of
    /// the application is handled as a <see cref="SsfGenericEvent"/>, by its
    /// <see cref="ISsfEvent.EventType"/>.
    /// </summary>
    /// <typeparam name="T">the type of events somebody asks for</typeparam>
    /// <exception cref="ArgumentException">if no event of a SET is of the type</exception>
    public static void RequireEventType<T>()
        where T : ISsfEvent
    {
        if (!MadeAs.Any(typeof(T).IsAssignableFrom))
        {
            throw new ArgumentException($"The receiver makes no events of the type {typeof(T).Name}: an event type of the application is handled as an"
                + $" {nameof(SsfGenericEvent)}, by its EventType, and the events of the specifications as the types of their families");
        }
    }

    /// <summary>
    /// An event of the SET as the type of its family, or as a generic event if no family has its
    /// type.
    /// </summary>
    private ISsfEvent Typed(string eventType, JsonElement payload)
    {
        if (SsfCaepEventKinds.Of(eventType) is { } caep)
        {
            return new SsfCaepEvent(eventType, caep, payload);
        }
        if (SsfRiscEventKinds.Of(eventType) is { } risc)
        {
            return new SsfRiscEvent(eventType, risc, payload);
        }
        if (SsfScimOperations.Of(eventType) is { } scim)
        {
            return new SsfScimEvent(eventType, scim, SsfScimSubject.From(Subject), payload);
        }
        if (SsfStreamEvent.IsStreamEvent(eventType))
        {
            return new SsfStreamEvent(eventType, payload);
        }
        return new SsfGenericEvent(eventType, payload);
    }

    /// <summary>
    /// Whether the SET contains an event of the given type.
    /// </summary>
    /// <param name="aliasOrUri">an alias such as <c>CaepSessionRevoked</c> or an event type URI</param>
    /// <seealso cref="SsfEventTypes"/>
    public bool HasEvent(string? aliasOrUri)
    {
        return aliasOrUri is not null && EventToken.Events.ContainsKey(SsfEventTypes.Resolve(aliasOrUri));
    }

    /// <summary>
    /// The payload of the event of the given type.
    /// </summary>
    /// <param name="aliasOrUri">an alias such as <c>CaepSessionRevoked</c> or an event type URI</param>
    /// <returns>
    /// the payload, or <see langword="null"/> if the SET has no such event or its payload is not a
    /// JSON object
    /// </returns>
    public JsonElement? EventFor(string? aliasOrUri)
    {
        if (aliasOrUri is null || !EventToken.Events.TryGetValue(SsfEventTypes.Resolve(aliasOrUri), out JsonElement payload))
        {
            return null;
        }
        return (payload.ValueKind == JsonValueKind.Object) ? payload : null;
    }

    /// <summary>
    /// The subject of the SET, taken from its top-level <c>sub_id</c> claim;
    /// <see cref="SsfSubject.IsEmpty">empty</see> if the SET has none.
    /// </summary>
    public SsfSubject Subject => _subject ??= SsfSubject.From(EventToken.SubjectId);

    /// <summary>
    /// The subject of the event of the given type: the top-level <c>sub_id</c> claim of the SET
    /// or, for transmitters following earlier SSF drafts, the <c>subject</c> member of the event
    /// payload. SETs without the top-level claim reach a handler only in the
    /// <see cref="SubjectCompatibilityMode.Legacy"/> subject compatibility mode of the verifier.
    /// </summary>
    public SsfSubject SubjectFor(string? aliasOrUri)
    {
        SsfSubject subject = Subject;
        if (!subject.IsEmpty)
        {
            return subject;
        }
        JsonElement? legacySubject = EventFor(aliasOrUri)?.Member("subject");
        return (legacySubject is { ValueKind: JsonValueKind.Object }) ? SsfSubject.From(legacySubject) : subject;
    }

    /// <summary>
    /// The time the event of the given type occurred: its <c>event_timestamp</c> or, if absent,
    /// the time the SET was issued.
    /// </summary>
    public DateTimeOffset EventTimestamp(string? aliasOrUri)
    {
        return SsfEventTimestamps.From(EventFor(aliasOrUri)?.Member("event_timestamp")) ?? EventToken.Iat;
    }
}
