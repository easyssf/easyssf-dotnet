using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Core.Event;

/// <summary>
/// An event of any type, for the types easyssf has no model of: the events of an application or
/// of a profile that is not known here. It has a type and members, and no accessors for them.
/// </summary>
public sealed record SsfGenericEvent : ISsfEvent
{
    /// <param name="eventType">the event type, a URI</param>
    /// <param name="payload">the members of the event, an empty object if <see langword="null"/> or not an object</param>
    public SsfGenericEvent(string eventType, JsonElement? payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        EventType = eventType;
        Payload = (payload is { ValueKind: JsonValueKind.Object } value) ? value.Clone() : SsfJson.EmptyObject;
    }

    /// <inheritdoc/>
    public string EventType { get; }

    /// <inheritdoc/>
    public JsonElement Payload { get; }

    /// <param name="eventType">the event type, as URI or as an alias that is registered</param>
    /// <param name="payload">the members of the event, <see langword="null"/> for none</param>
    public static SsfGenericEvent Of(string eventType, JsonElement? payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        return new SsfGenericEvent(SsfEventTypes.Resolve(eventType), payload);
    }

    /// <summary>
    /// All events of a SET, whatever their type, in the order of its <c>events</c> claim.
    /// </summary>
    /// <param name="eventToken">a verified SET</param>
    public static IReadOnlyList<SsfGenericEvent> In(SsfEventToken eventToken)
    {
        ArgumentNullException.ThrowIfNull(eventToken);
        return eventToken.Events.Select(e => new SsfGenericEvent(e.Key, e.Value)).ToArray();
    }

    /// <inheritdoc/>
    public bool Equals(SsfGenericEvent? other)
    {
        return other is not null && EventType == other.EventType && JsonElement.DeepEquals(Payload, other.Payload);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return EventType.GetHashCode(StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"SsfGenericEvent[{SsfEventTypes.AliasOf(EventType)}]";
    }
}
