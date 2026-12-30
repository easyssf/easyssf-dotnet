using System.Text.Json;
using System.Text.Json.Nodes;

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
    /// Builds an event of a type easyssf has no model of, member by member.
    /// </summary>
    /// <param name="eventType">the event type, as URI or as an alias that is registered</param>
    public static Builder CreateBuilder(string eventType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        return new Builder(SsfEventTypes.Resolve(eventType));
    }

    /// <summary>
    /// Builds an <see cref="SsfGenericEvent"/>. Besides <see cref="Member"/> for any member it has
    /// the members CAEP 1.0, section 2 defines for all its events, which other profiles take over
    /// for theirs: when the event happened, who caused it, and why, for administrators and for
    /// users.
    /// </summary>
    public sealed class Builder
    {
        private readonly string _eventType;

        private readonly JsonObject _payload = [];

        internal Builder(string eventType)
        {
            _eventType = eventType;
        }

        /// <param name="eventTimestamp">when the event happened (<c>event_timestamp</c>), which is written in seconds since the epoch</param>
        public Builder EventTimestamp(DateTimeOffset eventTimestamp)
        {
            return Member("event_timestamp", SsfEventTimestamps.ToSeconds(eventTimestamp));
        }

        /// <param name="initiatingEntity">who invoked the event (<c>initiating_entity</c>), <see langword="null"/> to take the member out</param>
        public Builder InitiatingEntity(SsfInitiatingEntity? initiatingEntity)
        {
            return Member(SsfInitiatingEntities.Claim, (initiatingEntity is { } entity) ? entity.Value() : null);
        }

        /// <summary>
        /// Adds the reason for administrators in a language (<c>reason_admin</c>); call it once
        /// per language.
        /// </summary>
        /// <param name="languageTag">a BCP 47 language tag, such as <c>en</c></param>
        /// <param name="reason">the reason in that language</param>
        public Builder ReasonAdmin(string languageTag, string reason)
        {
            return Localized("reason_admin", languageTag, reason);
        }

        /// <summary>
        /// Adds the reason for display to the end user in a language (<c>reason_user</c>); call it
        /// once per language.
        /// </summary>
        /// <param name="languageTag">a BCP 47 language tag, such as <c>en</c></param>
        /// <param name="reason">the reason in that language</param>
        public Builder ReasonUser(string languageTag, string reason)
        {
            return Localized("reason_user", languageTag, reason);
        }

        /// <param name="name">the name of a member of the event</param>
        /// <param name="value">
        /// its value as JSON has it: a string, a number, a boolean, an array or an object of
        /// these; <see langword="null"/> to take the member out. It is copied: what the caller
        /// gave stays the caller's, unchanged by what is added to the event later
        /// </param>
        public Builder Member(string name, JsonNode? value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            _payload.Remove(name);
            if (value is not null)
            {
                // a copy: a node has one parent, and a reason that is added later must not change
                // the object of the caller
                _payload[name] = value.DeepClone();
            }
            return this;
        }

        /// <param name="members">members of the event by their names, added to the ones given before; <see langword="null"/> for none</param>
        public Builder Members(JsonObject? members)
        {
            if (members is not null)
            {
                foreach ((string name, JsonNode? value) in members.ToArray())
                {
                    Member(name, value);
                }
            }
            return this;
        }

        /// <param name="members">members of the event as a JSON object, added to the ones given before; nothing if it is none</param>
        public Builder Members(JsonElement members)
        {
            return Members(JsonObject.Create(members));
        }

        private Builder Localized(string name, string languageTag, string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(languageTag);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            if (_payload[name] is not JsonObject byLanguage)
            {
                byLanguage = [];
                _payload[name] = byLanguage;
            }
            byLanguage[languageTag] = reason;
            return this;
        }

        /// <summary>
        /// The event, with the members given so far.
        /// </summary>
        public SsfGenericEvent Build()
        {
            return new SsfGenericEvent(_eventType, SsfJson.ToElement(_payload));
        }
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
