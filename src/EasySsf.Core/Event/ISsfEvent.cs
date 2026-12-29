using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Core.Event;

/// <summary>
/// One event of a SET (RFC 8417, section 2.2): its type and the members that go with it. What the
/// event families have in common, so that an event can be published or handled without knowing
/// its family: <see cref="Caep.SsfCaepEvent"/>, <see cref="Risc.SsfRiscEvent"/>,
/// <see cref="Scim.SsfScimEvent"/>, the events about a stream itself,
/// <see cref="Stream.SsfStreamEvent"/>, and <see cref="SsfGenericEvent"/> for every other type.
/// <para>
/// The subject of an event is not part of it: SSF 1.0 names it once for the SET (<c>sub_id</c>).
/// </para>
/// </summary>
public interface ISsfEvent
{
    /// <summary>
    /// The event type, a URI.
    /// </summary>
    string EventType { get; }

    /// <summary>
    /// The members of the event, the value of its type in the <c>events</c> claim: a JSON object.
    /// </summary>
    JsonElement Payload { get; }
}

/// <summary>
/// What can be said of every <see cref="ISsfEvent"/>.
/// </summary>
public static class SsfEvents
{
    /// <summary>
    /// The alias of the event type, such as <c>CaepSessionRevoked</c>.
    /// </summary>
    /// <returns>the alias, <see langword="null"/> for a type that has none</returns>
    public static string? Alias(this ISsfEvent ssfEvent)
    {
        ArgumentNullException.ThrowIfNull(ssfEvent);
        string alias = SsfEventTypes.AliasOf(ssfEvent.EventType);
        return (alias == ssfEvent.EventType) ? null : alias;
    }

    /// <summary>
    /// Who invoked the event, the <c>initiating_entity</c> of CAEP 1.0, section 2, which events of
    /// other families may carry as well.
    /// </summary>
    /// <returns>
    /// the entity, <see langword="null"/> if the event does not say, or says something else than
    /// CAEP knows
    /// </returns>
    public static SsfInitiatingEntity? Initiator(this ISsfEvent ssfEvent)
    {
        ArgumentNullException.ThrowIfNull(ssfEvent);
        return (ssfEvent.Payload.Member(SsfInitiatingEntities.Claim) is { ValueKind: JsonValueKind.String } value)
            ? SsfInitiatingEntities.From(value.GetString()) : null;
    }
}
