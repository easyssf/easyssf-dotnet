using System.Collections.Concurrent;
using System.Collections.ObjectModel;

namespace EasySsf.Core.Event;

/// <summary>
/// Event type URIs defined by OpenID SSF, CAEP and RISC, and by SCIM Events (RFC 9967), together
/// with short aliases (for example <c>CaepSessionRevoked</c>) that can be used wherever an event
/// type is expected. The event types of an application, and those of a profile that is still a
/// draft, OpenID WISE for instance, have no constants or aliases here: an application registers
/// the ones it uses (<see cref="RegisterAlias"/>), and their family
/// (<see cref="SsfEventFamily.Register"/>) if it wants to name them together.
/// </summary>
public static class SsfEventTypes
{
    private const string Ssf = "https://schemas.openid.net/secevent/ssf/event-type/";

    private const string Caep = "https://schemas.openid.net/secevent/caep/event-type/";

    private const string Risc = "https://schemas.openid.net/secevent/risc/event-type/";

    private const string Scim = "urn:ietf:params:scim:event:";

    public const string SsfStreamVerification = Ssf + "verification";

    public const string SsfStreamUpdated = Ssf + "stream-updated";

    public const string CaepSessionRevoked = Caep + "session-revoked";

    public const string CaepTokenClaimsChange = Caep + "token-claims-change";

    public const string CaepCredentialChange = Caep + "credential-change";

    public const string CaepAssuranceLevelChange = Caep + "assurance-level-change";

    public const string CaepDeviceComplianceChange = Caep + "device-compliance-change";

    public const string CaepSessionEstablished = Caep + "session-established";

    public const string CaepSessionPresented = Caep + "session-presented";

    public const string CaepRiskLevelChange = Caep + "risk-level-change";

    public const string RiscAccountCredentialChangeRequired = Risc + "account-credential-change-required";

    public const string RiscAccountPurged = Risc + "account-purged";

    public const string RiscAccountDisabled = Risc + "account-disabled";

    public const string RiscAccountEnabled = Risc + "account-enabled";

    public const string RiscIdentifierChanged = Risc + "identifier-changed";

    public const string RiscIdentifierRecycled = Risc + "identifier-recycled";

    public const string RiscCredentialCompromise = Risc + "credential-compromise";

    public const string RiscOptIn = Risc + "opt-in";

    public const string RiscOptOutInitiated = Risc + "opt-out-initiated";

    public const string RiscOptOutCancelled = Risc + "opt-out-cancelled";

    public const string RiscOptOutEffective = Risc + "opt-out-effective";

    public const string RiscRecoveryActivated = Risc + "recovery-activated";

    public const string RiscRecoveryInformationChanged = Risc + "recovery-information-changed";

    /// <summary>
    /// RISC 1.0, section 2.11: all sessions of the account were revoked. Deprecated by RISC in
    /// favour of <see cref="CaepSessionRevoked"/>, but still emitted by some transmitters.
    /// </summary>
    public const string RiscSessionsRevoked = Risc + "sessions-revoked";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.3.1): the resource was added to the event feed.
    /// </summary>
    public const string ScimFeedAdd = Scim + "feed:add";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.3.2): the resource was removed from the event feed.
    /// </summary>
    public const string ScimFeedRemove = Scim + "feed:remove";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.1): a resource was created, the payload lists the
    /// <c>attributes</c> set.
    /// </summary>
    public const string ScimProvCreateNotice = Scim + "prov:create:notice";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.1): a resource was created, the payload carries its
    /// representation as <c>data</c>.
    /// </summary>
    public const string ScimProvCreateFull = Scim + "prov:create:full";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.2): a resource was modified with SCIM PATCH, the payload
    /// lists the <c>attributes</c> modified.
    /// </summary>
    public const string ScimProvPatchNotice = Scim + "prov:patch:notice";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.2): a resource was modified with SCIM PATCH, the payload
    /// carries the patch operations as <c>data</c>.
    /// </summary>
    public const string ScimProvPatchFull = Scim + "prov:patch:full";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.3): a resource was replaced with SCIM PUT, the payload
    /// lists the <c>attributes</c> modified.
    /// </summary>
    public const string ScimProvPutNotice = Scim + "prov:put:notice";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.3): a resource was replaced with SCIM PUT, the payload
    /// carries the new representation as <c>data</c>.
    /// </summary>
    public const string ScimProvPutFull = Scim + "prov:put:full";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.4): the resource was deleted.
    /// </summary>
    public const string ScimProvDelete = Scim + "prov:delete";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.5): the resource was activated.
    /// </summary>
    public const string ScimProvActivate = Scim + "prov:activate";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.4.6): the resource was deactivated, typically its user may
    /// no longer have an active session.
    /// </summary>
    public const string ScimProvDeactivate = Scim + "prov:deactivate";

    /// <summary>
    /// SCIM Events (RFC 9967, section 2.5.1.3): an asynchronous SCIM request completed.
    /// </summary>
    public const string ScimMiscAsyncResponse = Scim + "misc:asyncresp";

    private static readonly ConcurrentDictionary<string, string> UriByAlias = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, string> AliasByUri = new(StringComparer.Ordinal);

    // an alias is registered by one thread at a time, and not while a family is: the lock is the
    // one of SsfEventFamily
    private static Lock RegistrationLock => SsfEventFamily.Registration;

    private static readonly List<string> BuiltIn = [];

    static SsfEventTypes()
    {
        Register("SsfStreamVerification", SsfStreamVerification);
        Register("SsfStreamUpdated", SsfStreamUpdated);
        Register("CaepSessionRevoked", CaepSessionRevoked);
        Register("CaepTokenClaimsChange", CaepTokenClaimsChange);
        Register("CaepCredentialChange", CaepCredentialChange);
        Register("CaepAssuranceLevelChange", CaepAssuranceLevelChange);
        Register("CaepDeviceComplianceChange", CaepDeviceComplianceChange);
        Register("CaepSessionEstablished", CaepSessionEstablished);
        Register("CaepSessionPresented", CaepSessionPresented);
        Register("CaepRiskLevelChange", CaepRiskLevelChange);
        Register("RiscAccountCredentialChangeRequired", RiscAccountCredentialChangeRequired);
        Register("RiscAccountPurged", RiscAccountPurged);
        Register("RiscAccountDisabled", RiscAccountDisabled);
        Register("RiscAccountEnabled", RiscAccountEnabled);
        Register("RiscIdentifierChanged", RiscIdentifierChanged);
        Register("RiscIdentifierRecycled", RiscIdentifierRecycled);
        Register("RiscCredentialCompromise", RiscCredentialCompromise);
        Register("RiscOptIn", RiscOptIn);
        Register("RiscOptOutInitiated", RiscOptOutInitiated);
        Register("RiscOptOutCancelled", RiscOptOutCancelled);
        Register("RiscOptOutEffective", RiscOptOutEffective);
        Register("RiscRecoveryActivated", RiscRecoveryActivated);
        Register("RiscRecoveryInformationChanged", RiscRecoveryInformationChanged);
        Register("RiscSessionsRevoked", RiscSessionsRevoked);
        Register("ScimFeedAdd", ScimFeedAdd);
        Register("ScimFeedRemove", ScimFeedRemove);
        Register("ScimProvCreateNotice", ScimProvCreateNotice);
        Register("ScimProvCreateFull", ScimProvCreateFull);
        Register("ScimProvPatchNotice", ScimProvPatchNotice);
        Register("ScimProvPatchFull", ScimProvPatchFull);
        Register("ScimProvPutNotice", ScimProvPutNotice);
        Register("ScimProvPutFull", ScimProvPutFull);
        Register("ScimProvDelete", ScimProvDelete);
        Register("ScimProvActivate", ScimProvActivate);
        Register("ScimProvDeactivate", ScimProvDeactivate);
        Register("ScimMiscAsyncResponse", ScimMiscAsyncResponse);
    }

    private static void Register(string alias, string uri)
    {
        UriByAlias[alias] = uri;
        AliasByUri[uri] = alias;
        BuiltIn.Add(uri);
    }

    /// <summary>
    /// Registers an alias for an event type URI, for example of a vendor specific event type, so
    /// that it can be used wherever an event type is named: in handlers, in the events requested
    /// of a stream, in configuration. Aliases are a convenience of easyssf, the URIs stay the
    /// canonical names.
    /// <para>
    /// Aliases do not conflict: an alias cannot be redefined to another URI, neither a built-in
    /// one nor one registered before. A URI may have several aliases; the first one registered is
    /// the one <see cref="AliasOf"/> returns. Registering a mapping that exists already does
    /// nothing.
    /// </para>
    /// </summary>
    /// <param name="alias">
    /// the alias, a name without <c>:</c> or <c>/</c> so that it cannot be mistaken for a URI
    /// </param>
    /// <param name="uri">the absolute event type URI</param>
    /// <exception cref="ArgumentException">
    /// if the alias or the URI is not well-formed, the alias is already mapped to another URI, or
    /// it is the name of an event family (<see cref="SsfEventFamily"/>) in any case
    /// </exception>
    public static void RegisterAlias(string alias, string uri)
    {
        if (string.IsNullOrWhiteSpace(alias) || alias.Contains(':') || alias.Contains('/') || alias != alias.Trim())
        {
            throw new ArgumentException(
                $"An event type alias must be a name without ':' or '/' and surrounding whitespace: '{alias}'",
                nameof(alias));
        }
        // RFC 8417, section 2.2: an event type is a URI. A text with a colon is not one yet, and
        // the alias would stand for it wherever event types are listed
        if (string.IsNullOrWhiteSpace(uri) || uri != uri.Trim() || !IsAbsoluteUri(uri))
        {
            throw new ArgumentException($"An event type must be an absolute URI: '{uri}'", nameof(uri));
        }
        lock (RegistrationLock)
        {
            if (SsfEventFamily.Named(alias) is not null)
            {
                throw new ArgumentException($"The name '{alias}' is the one of an event family and cannot be an alias of an event type as well",
                    nameof(alias));
            }
            if (UriByAlias.TryGetValue(alias, out string? existing) && existing != uri)
            {
                throw new ArgumentException(
                    $"The event type alias '{alias}' is already mapped to {existing}, not to {uri}", nameof(alias));
            }
            UriByAlias[alias] = uri;
            AliasByUri.TryAdd(uri, alias);
        }
    }

    /// <summary>
    /// The known aliases and their event type URIs, built-in and registered, sorted by alias.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Aliases()
    {
        return new ReadOnlyDictionary<string, string>(new SortedDictionary<string, string>(UriByAlias, StringComparer.Ordinal));
    }

    /// <summary>
    /// Whether the name is a known alias.
    /// </summary>
    public static bool IsAlias(string? name)
    {
        return name is not null && UriByAlias.ContainsKey(name);
    }

    /// <summary>
    /// The specification an event type is of, by its namespace.
    /// </summary>
    /// <param name="aliasOrUri">an event type, as alias or URI</param>
    /// <returns>
    /// the family, <see langword="null"/> for an event type of none of them, a vendor specific one
    /// for example
    /// </returns>
    public static SsfEventFamily? FamilyOf(string? aliasOrUri)
    {
        return (aliasOrUri is not null) ? SsfEventFamily.Of(Resolve(aliasOrUri)) : null;
    }

    /// <summary>
    /// Whether the name is an alias when the case of its letters is left aside, as
    /// <see cref="ResolveName"/> finds one.
    /// </summary>
    internal static bool IsAliasInAnyCase(string name)
    {
        return UriByAlias.Keys.Any(alias => alias.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The event types of a family that are known by name: of a specification, the ones easyssf
    /// has a constant for; of a registered family, the ones an alias was registered for
    /// (<see cref="RegisterAlias"/>).
    /// </summary>
    /// <param name="family">the family</param>
    /// <returns>the event type URIs, in the order of the specification, or sorted for a registered family</returns>
    public static IReadOnlyList<string> EventTypes(SsfEventFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        if (family.IsBuiltIn)
        {
            return BuiltIn.Where(eventType => SsfEventFamily.Of(eventType) == family).ToArray();
        }
        return UriByAlias.Values.Where(eventType => SsfEventFamily.Of(eventType) == family).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The event types a stream can deliver: those of CAEP, RISC and SCIM Events that easyssf has
    /// a constant for. The events about a stream itself (<see cref="SsfEventFamily.Ssf"/>) are not
    /// among them, as nobody asks for them, and neither is what <see cref="RegisterAlias"/> added:
    /// an application that offers event types of its own names them.
    /// </summary>
    /// <returns>the event type URIs, family by family in the order of their specifications</returns>
    public static IReadOnlyList<string> EventTypes()
    {
        return BuiltIn.Where(eventType => !eventType.StartsWith(Ssf, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// Whether the event type is in the CAEP namespace
    /// (<c>https://schemas.openid.net/secevent/caep/event-type/</c>), one of the events of CAEP 1.0
    /// or a later one.
    /// </summary>
    public static bool IsCaepEvent(string? aliasOrUri)
    {
        return FamilyOf(aliasOrUri) == SsfEventFamily.Caep;
    }

    /// <summary>
    /// Whether the event type is in the RISC namespace
    /// (<c>https://schemas.openid.net/secevent/risc/event-type/</c>), one of the events of RISC 1.0
    /// or a later one.
    /// </summary>
    public static bool IsRiscEvent(string? aliasOrUri)
    {
        return FamilyOf(aliasOrUri) == SsfEventFamily.Risc;
    }

    /// <summary>
    /// The event type a configuration names: its URI, its alias, or its alias in another case than
    /// it is written in, if only one alias is written that way. A configuration does not always
    /// keep the case of a name: the environment variable <c>..._CAEPSESSIONREVOKED</c> is the key
    /// <c>CAEPSESSIONREVOKED</c>. Unlike <see cref="Resolve"/> this tells when a name is no event
    /// type, so that a setting for nothing is noticed.
    /// </summary>
    /// <param name="name">an event type as a configuration has it</param>
    /// <returns>
    /// the event type URI; <see langword="null"/> for a name that is neither an absolute URI (RFC
    /// 8417, section 2.2 has event types as URIs) nor an alias
    /// </returns>
    public static string? ResolveName(string? name)
    {
        if (name is null)
        {
            return null;
        }
        string resolved = Resolve(name);
        if (IsAbsoluteUri(resolved))
        {
            return resolved;
        }
        string? found = null;
        foreach ((string alias, string uri) in UriByAlias)
        {
            if (alias.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (found is not null && found != uri)
                {
                    return null;
                }
                found = uri;
            }
        }
        return found;
    }

    /// <summary>
    /// Whether the text is a URI with a scheme (RFC 3986, section 3.1). Not left to
    /// <see cref="Uri"/>, which takes a path such as <c>/tmp</c> for an absolute URI on Unix.
    /// </summary>
    private static bool IsAbsoluteUri(string eventType)
    {
        int colon = eventType.IndexOf(':');
        if (colon < 1 || !char.IsAsciiLetter(eventType[0]))
        {
            return false;
        }
        for (int i = 1; i < colon; i++)
        {
            char c = eventType[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '+' && c != '-' && c != '.')
            {
                return false;
            }
        }
        return Uri.IsWellFormedUriString(eventType, UriKind.Absolute);
    }

    /// <summary>
    /// Resolves an alias to its event type URI. Anything that is not a known alias is returned
    /// unchanged, so full URIs (including vendor specific ones) pass through.
    /// </summary>
    public static string Resolve(string aliasOrUri)
    {
        ArgumentNullException.ThrowIfNull(aliasOrUri);
        return UriByAlias.TryGetValue(aliasOrUri, out string? uri) ? uri : aliasOrUri;
    }

    /// <summary>
    /// Resolves what names event types where several are listed, the event types a stream asks for
    /// or a transmitter supports: an alias or a URI is the event type it is, as with
    /// <see cref="Resolve"/>, and the name of an <see cref="SsfEventFamily"/>, in any case, is all
    /// event types of that family that are known by name, see
    /// <see cref="EventTypes(SsfEventFamily)"/>. So <c>caep</c> is every CAEP event type easyssf
    /// has a constant for, and the name of a family an application registered is the event types
    /// it registered for it. This is for what an application says: what a peer sent is event
    /// types and is not read this way.
    /// <para>
    /// A name that is none of these is refused, and not taken for an event type as
    /// <see cref="Resolve"/> takes it: an alias that is misspelled would otherwise be requested of
    /// a transmitter, or published in the metadata of one, as an event type that is no URI (RFC
    /// 8417, section 2.2). An alias is found in any case, as <see cref="ResolveName"/> finds it.
    /// </para>
    /// </summary>
    /// <param name="names">aliases, URIs and names of families</param>
    /// <returns>the event type URIs, each once, in the order they were named</returns>
    /// <exception cref="ArgumentException">
    /// if a name is no event type, alias or family, or if a family is named that has no event
    /// types known by name, which would be a list of nothing
    /// </exception>
    public static IReadOnlyList<string> ResolveAll(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        List<string> resolved = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string name in names)
        {
            if (SsfEventFamily.Named(name) is not { } family)
            {
                string eventType = ResolveName(name) ?? throw new ArgumentException($"'{name}' is no event type: not the URI of one, no alias and not"
                    + $" the name of an event family ({string.Join(", ", SsfEventFamily.Names)})", nameof(names));
                if (seen.Add(eventType))
                {
                    resolved.Add(eventType);
                }
                continue;
            }
            IReadOnlyList<string> ofTheFamily = EventTypes(family);
            if (ofTheFamily.Count == 0)
            {
                throw new ArgumentException($"The event family {family.Name} has no event types that are known by name: register them with the family",
                    nameof(names));
            }
            resolved.AddRange(ofTheFamily.Where(seen.Add));
        }
        return resolved;
    }

    /// <summary>
    /// Returns the alias of the given event type URI, or the URI itself if it has none.
    /// </summary>
    public static string AliasOf(string eventTypeUri)
    {
        ArgumentNullException.ThrowIfNull(eventTypeUri);
        return AliasByUri.TryGetValue(eventTypeUri, out string? alias) ? alias : eventTypeUri;
    }
}
