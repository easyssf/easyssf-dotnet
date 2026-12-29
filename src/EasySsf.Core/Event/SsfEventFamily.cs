namespace EasySsf.Core.Event;

/// <summary>
/// The specifications the event types of <see cref="SsfEventTypes"/> come from. A family is known
/// by the namespace of its event types (<see cref="SsfEventFamilies.Namespace"/>), so a later
/// event type of a specification is of its family before easyssf has a constant for it.
/// </summary>
public enum SsfEventFamily
{
    /// <summary>
    /// The events about a stream itself (SSF 1.0, section 8.1.4 and 8.1.5): verification and
    /// stream updated. A receiver does not ask for them and a transmitter does not list them as
    /// supported.
    /// </summary>
    Ssf,

    /// <summary>
    /// The events of the Continuous Access Evaluation Profile (CAEP 1.0).
    /// </summary>
    Caep,

    /// <summary>
    /// The events of the Risk Incident Sharing and Coordination Profile (RISC 1.0).
    /// </summary>
    Risc,

    /// <summary>
    /// SCIM Events (RFC 9967).
    /// </summary>
    Scim,

    /// <summary>
    /// The events of the Workload Identity Shared Events profile (OpenID WISE 1.0, section "Event
    /// Types"), which is a draft: workload credentials, workloads, trust anchors and federations,
    /// policies and posture. easyssf has no constants and no aliases for them yet, as their names
    /// may change; an application registers the ones it uses with
    /// <see cref="SsfEventTypes.RegisterAlias"/>.
    /// </summary>
    Wise,
}

/// <summary>
/// What the members of <see cref="SsfEventFamily"/> carry: the namespace of their event types and
/// the lookup by event type.
/// </summary>
public static class SsfEventFamilies
{
    private static readonly SsfEventFamily[] Families =
        [SsfEventFamily.Ssf, SsfEventFamily.Caep, SsfEventFamily.Risc, SsfEventFamily.Scim, SsfEventFamily.Wise];

    /// <summary>
    /// The families, in the order of the enumeration.
    /// </summary>
    public static IReadOnlyList<SsfEventFamily> All => Families;

    /// <summary>
    /// What the event type URIs of the family begin with.
    /// </summary>
    public static string Namespace(this SsfEventFamily family)
    {
        return family switch
        {
            SsfEventFamily.Ssf => "https://schemas.openid.net/secevent/ssf/event-type/",
            SsfEventFamily.Caep => "https://schemas.openid.net/secevent/caep/event-type/",
            SsfEventFamily.Risc => "https://schemas.openid.net/secevent/risc/event-type/",
            SsfEventFamily.Scim => "urn:ietf:params:scim:event:",
            SsfEventFamily.Wise => "https://schemas.openid.net/secevent/wise/event-type/",
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown event family"),
        };
    }

    /// <summary>
    /// The family whose namespace an event type URI is in.
    /// </summary>
    /// <param name="eventTypeUri">an event type URI</param>
    /// <returns>the family, <see langword="null"/> if the URI is in none, which includes <see langword="null"/></returns>
    public static SsfEventFamily? Of(string? eventTypeUri)
    {
        if (eventTypeUri is not null)
        {
            foreach (SsfEventFamily family in Families)
            {
                if (eventTypeUri.StartsWith(family.Namespace(), StringComparison.Ordinal))
                {
                    return family;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The family a configuration names, whatever the case: <c>caep</c>, <c>CAEP</c>.
    /// </summary>
    /// <returns>the family, <see langword="null"/> for a name that is none</returns>
    public static SsfEventFamily? Named(string? name)
    {
        if (name is not null)
        {
            foreach (SsfEventFamily family in Families)
            {
                if (family.ToString().Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return family;
                }
            }
        }
        return null;
    }
}
