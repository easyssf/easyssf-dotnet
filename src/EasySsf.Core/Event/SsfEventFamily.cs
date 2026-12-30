namespace EasySsf.Core.Event;

/// <summary>
/// A family of event types: the event types of one specification, or of an application, known by
/// the namespace their URIs begin with. A later event type of a specification is of its family
/// before easyssf has a constant for it.
/// <para>
/// The families of the specifications that are final are constants: <see cref="Ssf"/>,
/// <see cref="Caep"/>, <see cref="Risc"/> and <see cref="Scim"/>. Any other is registered under a
/// name with <see cref="Register"/>: the event types of an application, or of a profile that is
/// still a draft and whose namespace may change, the Workload Identity Shared Events profile
/// (OpenID WISE) for instance:
/// </para>
/// <code>
/// SsfEventFamily wise = SsfEventFamily.Register("wise", "https://schemas.openid.net/secevent/wise/event-type/");
/// </code>
/// <para>
/// A registered family is found like the others, by <see cref="Of"/> and <see cref="Named"/>, and
/// a configuration names it where it names a family. It is registered for the whole application,
/// as an alias of <see cref="SsfEventTypes"/> is, and before it is used.
/// </para>
/// </summary>
public sealed class SsfEventFamily
{
    /// <summary>
    /// A family or an alias is registered by one thread at a time: <see cref="SsfEventTypes"/>
    /// registers its aliases under this lock as well, so that a name cannot become a family and an
    /// alias at once.
    /// </summary>
    internal static readonly Lock Registration = new();

    // By name whatever its case is, compared as SsfEventTypes finds an alias in another case
    // (OrdinalIgnoreCase): the two have to agree on which names are the same, or a name could be a
    // family for the one and an alias for the other. Read without the lock, replaced as a whole.
    private static volatile SsfEventFamily[] _all = [];

    /// <summary>
    /// The events about a stream itself (SSF 1.0, section 8.1.4 and 8.1.5): verification and
    /// stream updated. A receiver does not ask for them and a transmitter does not list them as
    /// supported.
    /// </summary>
    public static SsfEventFamily Ssf { get; } = BuiltIn("SSF", "https://schemas.openid.net/secevent/ssf/event-type/");

    /// <summary>
    /// The events of the Continuous Access Evaluation Profile (CAEP 1.0).
    /// </summary>
    public static SsfEventFamily Caep { get; } = BuiltIn("CAEP", "https://schemas.openid.net/secevent/caep/event-type/");

    /// <summary>
    /// The events of the Risk Incident Sharing and Coordination Profile (RISC 1.0).
    /// </summary>
    public static SsfEventFamily Risc { get; } = BuiltIn("RISC", "https://schemas.openid.net/secevent/risc/event-type/");

    /// <summary>
    /// SCIM Events (RFC 9967).
    /// </summary>
    public static SsfEventFamily Scim { get; } = BuiltIn("SCIM", "urn:ietf:params:scim:event:");

    private SsfEventFamily(string name, string @namespace, bool isBuiltIn)
    {
        Name = name;
        Namespace = @namespace;
        IsBuiltIn = isBuiltIn;
    }

    /// <summary>
    /// The name of the family: <c>SSF</c>, <c>CAEP</c>, <c>RISC</c> and <c>SCIM</c> for the ones of
    /// the specifications, and the name a registered one was registered under.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// What the event type URIs of the family begin with.
    /// </summary>
    public string Namespace { get; }

    /// <summary>
    /// Whether the family is one of a specification that is final, a constant of this class, and
    /// not a registered one.
    /// </summary>
    public bool IsBuiltIn { get; }

    /// <summary>
    /// The families: those of the specifications, then the registered ones in the order they were
    /// registered in.
    /// </summary>
    public static IReadOnlyList<SsfEventFamily> Values => _all;

    /// <summary>
    /// The names of the families as a configuration writes them, for a message that says which
    /// there are: in lower case where that is a name the family is found by (<see cref="Named"/>),
    /// and as it was registered otherwise, as lower case is not the same name for every letter.
    /// </summary>
    public static IReadOnlyList<string> Names
    {
        get
        {
            List<string> names = [];
            foreach (SsfEventFamily family in _all)
            {
                string lowerCase = family.Name.ToLowerInvariant();
                names.Add((Named(lowerCase) == family) ? lowerCase : family.Name);
            }
            return names;
        }
    }

    private static SsfEventFamily BuiltIn(string name, string @namespace)
    {
        SsfEventFamily family = new(name, @namespace, true);
        _all = [.. _all, family];
        return family;
    }

    /// <summary>
    /// Registers a family of event types under a name, or returns the one that is registered under
    /// that name with that namespace already.
    /// </summary>
    /// <param name="name">
    /// the name a configuration refers to the family by, <c>wise</c> for instance; found whatever
    /// its case is, see <see cref="Named"/>. A name without <c>:</c> or <c>/</c>, so that it cannot
    /// be mistaken for a URI, and none that is an alias of an event type in any case: where a
    /// configuration names a family or an event type, in the age a SET may have for instance, the
    /// name has to tell which
    /// </param>
    /// <param name="namespace">
    /// what the event type URIs of the family begin with: an absolute URI that ends with <c>/</c>
    /// or <c>:</c>, so that it is the start of whole event types and of no others
    /// </param>
    /// <exception cref="ArgumentException">
    /// if the name is the one of another family or an alias of an event type, or the namespace the
    /// one of another family, one of a specification among them
    /// </exception>
    public static SsfEventFamily Register(string name, string @namespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(@namespace);
        if (name.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("The name of an event family must not hold whitespace: " + name, nameof(name));
        }
        if (name.Contains(':') || name.Contains('/'))
        {
            throw new ArgumentException("The name of an event family must be a name without ':' or '/' and no URI: " + name, nameof(name));
        }
        if (!IsAbsoluteUri(@namespace) || !(@namespace.EndsWith('/') || @namespace.EndsWith(':')))
        {
            throw new ArgumentException("The namespace of an event family must be an absolute URI that ends with / or : and was " + @namespace,
                nameof(@namespace));
        }
        lock (Registration)
        {
            if (Named(name) is { } named)
            {
                return (named.Namespace == @namespace) ? named : throw new ArgumentException(
                    $"The event family {named.Name} has the namespace {named.Namespace} and cannot have {@namespace} as well", nameof(@namespace));
            }
            if (SsfEventTypes.IsAliasInAnyCase(name))
            {
                throw new ArgumentException($"The name {name} is an alias of an event type and cannot be the name of an event family as well",
                    nameof(name));
            }
            if (_all.FirstOrDefault(other => other.Namespace == @namespace) is { } taken)
            {
                throw new ArgumentException($"The namespace {@namespace} is the one of the event family {taken.Name} and cannot be the one of {name}",
                    nameof(@namespace));
            }
            SsfEventFamily family = new(name, @namespace, false);
            _all = [.. _all, family];
            return family;
        }
    }

    /// <summary>
    /// The family of a name, in any case: <c>caep</c> is <see cref="Caep"/>.
    /// </summary>
    /// <returns>the family, <see langword="null"/> if there is none of that name, which includes <see langword="null"/></returns>
    public static SsfEventFamily? Named(string? name)
    {
        if (name is not null)
        {
            foreach (SsfEventFamily family in _all)
            {
                if (family.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return family;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The family whose namespace an event type URI is in.
    /// </summary>
    /// <param name="eventTypeUri">an event type URI</param>
    /// <returns>
    /// the family, <see langword="null"/> if the URI is in none, which includes
    /// <see langword="null"/>; of two families of which one namespace is the start of the other,
    /// the one with the longer namespace
    /// </returns>
    public static SsfEventFamily? Of(string? eventTypeUri)
    {
        SsfEventFamily? found = null;
        if (eventTypeUri is not null)
        {
            foreach (SsfEventFamily family in _all)
            {
                if (eventTypeUri.StartsWith(family.Namespace, StringComparison.Ordinal)
                        && (found is null || family.Namespace.Length > found.Namespace.Length))
                {
                    found = family;
                }
            }
        }
        return found;
    }

    /// <summary>
    /// The name of the family.
    /// </summary>
    public override string ToString()
    {
        return Name;
    }

    private static bool IsAbsoluteUri(string @namespace)
    {
        // a scheme, as RFC 3986, section 3.1 has it, and something after it
        int colon = @namespace.IndexOf(':');
        return colon > 0 && char.IsAsciiLetter(@namespace[0])
            && @namespace.AsSpan(0, colon).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.") < 0
            && !@namespace.Any(char.IsWhiteSpace);
    }
}
