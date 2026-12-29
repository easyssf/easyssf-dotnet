using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;

namespace EasySsf.Core.Stream;

/// <summary>
/// An event about a stream itself, which a transmitter sends without anything having happened to
/// a subject: the verification event (SSF 1.0, section 8.1.4.1) and the stream updated event
/// (section 8.1.5). Their subject is the stream.
/// </summary>
public sealed record SsfStreamEvent : ISsfEvent
{
    /// <param name="eventType"><see cref="SsfEventTypes.SsfStreamVerification"/> or <see cref="SsfEventTypes.SsfStreamUpdated"/></param>
    /// <param name="payload">the members of the event, an empty object if <see langword="null"/> or not an object</param>
    /// <exception cref="ArgumentException">if the event type is neither of the two</exception>
    public SsfStreamEvent(string eventType, JsonElement? payload)
    {
        if (!IsStreamEvent(eventType))
        {
            throw new ArgumentException("eventType must be the verification or the stream updated event", nameof(eventType));
        }
        EventType = eventType;
        Payload = (payload is { ValueKind: JsonValueKind.Object } value) ? value.Clone() : SsfJson.EmptyObject;
    }

    /// <inheritdoc/>
    public string EventType { get; }

    /// <inheritdoc/>
    public JsonElement Payload { get; }

    /// <summary>
    /// A verification event (SSF 1.0, section 8.1.4.1).
    /// </summary>
    /// <param name="state">
    /// the <c>state</c> of the verification request the event answers, <see langword="null"/> for
    /// an event nobody asked for
    /// </param>
    public static SsfStreamEvent Verification(string? state)
    {
        JsonObject payload = [];
        if (state is not null)
        {
            payload["state"] = state;
        }
        return new SsfStreamEvent(SsfEventTypes.SsfStreamVerification, SsfJson.ToElement(payload));
    }

    /// <summary>
    /// A stream updated event (SSF 1.0, section 8.1.5): the transmitter changed the status of the
    /// stream.
    /// </summary>
    /// <param name="status">the status the stream has now: <c>enabled</c>, <c>paused</c> or <c>disabled</c></param>
    /// <param name="reason">why, <see langword="null"/> for none</param>
    public static SsfStreamEvent Updated(string status, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        JsonObject payload = new() { ["status"] = status };
        if (reason is not null)
        {
            payload["reason"] = reason;
        }
        return new SsfStreamEvent(SsfEventTypes.SsfStreamUpdated, SsfJson.ToElement(payload));
    }

    /// <summary>
    /// The events about the stream in a SET.
    /// </summary>
    /// <param name="eventToken">a verified SET</param>
    /// <returns>the stream events, empty if the SET carries none</returns>
    public static IReadOnlyList<SsfStreamEvent> In(SsfEventToken eventToken)
    {
        ArgumentNullException.ThrowIfNull(eventToken);
        return eventToken.Events.Where(e => IsStreamEvent(e.Key)).Select(e => new SsfStreamEvent(e.Key, e.Value)).ToArray();
    }

    /// <summary>
    /// Whether this is the verification event.
    /// </summary>
    public bool IsVerification => EventType == SsfEventTypes.SsfStreamVerification;

    /// <summary>
    /// Whether this is the stream updated event.
    /// </summary>
    public bool IsUpdated => EventType == SsfEventTypes.SsfStreamUpdated;

    /// <summary>
    /// The <c>state</c> of a verification event, <see langword="null"/> if absent.
    /// </summary>
    public string? State => Text("state");

    /// <summary>
    /// The <c>status</c> of a stream updated event, <see langword="null"/> if absent.
    /// </summary>
    public string? Status => Text("status");

    /// <summary>
    /// The <c>reason</c> of a stream updated event, <see langword="null"/> if absent.
    /// </summary>
    public string? Reason => Text("reason");

    /// <summary>
    /// Whether the event type is one of the two events about a stream.
    /// </summary>
    public static bool IsStreamEvent(string? eventType)
    {
        return eventType is SsfEventTypes.SsfStreamVerification or SsfEventTypes.SsfStreamUpdated;
    }

    private string? Text(string name)
    {
        return (Payload.Member(name) is { ValueKind: JsonValueKind.String } value) ? value.GetString() : null;
    }

    /// <inheritdoc/>
    public bool Equals(SsfStreamEvent? other)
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
        return $"SsfStreamEvent[{SsfEventTypes.AliasOf(EventType)}]";
    }
}
