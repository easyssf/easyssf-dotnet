using System.Collections.ObjectModel;

using EasySsf.Core.Event;

namespace EasySsf.Receiver.Set;

/// <summary>
/// Refuses a SET that was issued longer ago (<c>iat</c>) than its events may be old: by the event
/// type, by the namespace its URI starts with, by the family of the event type, or for every
/// event. What is said of an event type comes before what is said of a namespace, the longest
/// first, that before its family, and that before what holds for all; an event nothing is said of
/// may have any age. A namespace is how the event types of a profile this library has no family
/// for are named together, those of an application as well. A SET with several events is held to
/// the shortest of their ages. A SET that is too old is refused with <c>invalid_request</c>.
/// <para>
/// RFC 8417 does not limit the age of a SET, and a transmitter delivers one again that could not
/// be delivered, for hours or days, with the <c>iat</c> it had: a limit has to be longer than the
/// transmitter keeps trying, or SETs are lost that way. It is for events that are worth nothing,
/// or do harm, when they come late, and for profiles that demand fresh ones. The age is taken as
/// it is, without a clock skew: the limit is to be chosen with room for one.
/// </para>
/// </summary>
public sealed class SsfSetMaxAgePolicy : ISsfSetPolicy, IEquatable<SsfSetMaxAgePolicy>
{
    private readonly TimeSpan? _maxAge;

    private readonly ReadOnlyDictionary<SsfEventFamily, TimeSpan> _byFamily;

    private readonly ReadOnlyDictionary<string, TimeSpan> _byEventType;

    /// <summary>
    /// By the start of an event type URI, the longest first.
    /// </summary>
    private readonly KeyValuePair<string, TimeSpan>[] _byNamespace;

    private readonly TimeProvider _timeProvider;

    private SsfSetMaxAgePolicy(Builder builder)
    {
        _maxAge = builder.DefaultMaxAge;
        _byFamily = new ReadOnlyDictionary<SsfEventFamily, TimeSpan>(new Dictionary<SsfEventFamily, TimeSpan>(builder.ByFamily));
        _byEventType = new ReadOnlyDictionary<string, TimeSpan>(new Dictionary<string, TimeSpan>(builder.ByEventType, StringComparer.Ordinal));
        _byNamespace = builder.ByNamespace
            .OrderByDescending(entry => entry.Key.Length)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .ToArray();
        _timeProvider = builder.Time;
    }

    /// <summary>
    /// A policy that holds every SET to one age.
    /// </summary>
    /// <param name="maxAge">how long ago a SET may have been issued</param>
    public static SsfSetMaxAgePolicy Of(TimeSpan maxAge)
    {
        return CreateBuilder().MaxAge(maxAge).Build();
    }

    /// <summary>
    /// Starts a policy nothing is said in yet.
    /// </summary>
    public static Builder CreateBuilder()
    {
        return new Builder();
    }

    /// <summary>
    /// How old a SET with an event of that type may be.
    /// </summary>
    /// <param name="eventType">the event type (alias or URI)</param>
    /// <returns><see langword="null"/> for any age</returns>
    public TimeSpan? MaxAgeOf(string eventType)
    {
        string resolved = SsfEventTypes.Resolve(eventType);
        if (_byEventType.TryGetValue(resolved, out TimeSpan ofType))
        {
            return ofType;
        }
        foreach ((string prefix, TimeSpan ofNamespace) in _byNamespace)
        {
            if (resolved.StartsWith(prefix, StringComparison.Ordinal))
            {
                return ofNamespace;
            }
        }
        // of the families that have a limit, the one with the longest namespace: an application
        // may have registered one inside another
        SsfEventFamily? family = null;
        foreach (SsfEventFamily limited in _byFamily.Keys)
        {
            if (resolved.StartsWith(limited.Namespace, StringComparison.Ordinal) && (family is null || limited.Namespace.Length > family.Namespace.Length))
            {
                family = limited;
            }
        }
        return (family is not null) ? _byFamily[family] : _maxAge;
    }

    /// <summary>
    /// Whether nothing is said of any event, so that no SET is refused.
    /// </summary>
    public bool IsEmpty => _maxAge is null && _byFamily.Count == 0 && _byEventType.Count == 0 && _byNamespace.Length == 0;

    /// <summary>
    /// Checks the age of a SET.
    /// </summary>
    /// <exception cref="SsfSetVerificationException">with <c>invalid_request</c> if the SET is older than its events may be</exception>
    public void Check(SsfEventToken eventToken)
    {
        ArgumentNullException.ThrowIfNull(eventToken);
        TimeSpan? shortest = null;
        string? strictest = null;
        foreach (string eventType in eventToken.Events.Keys)
        {
            TimeSpan? maxAge = MaxAgeOf(eventType);
            if (maxAge is not null && (shortest is null || maxAge < shortest))
            {
                shortest = maxAge;
                strictest = eventType;
            }
        }
        if (shortest is { } limit && eventToken.Iat < _timeProvider.GetUtcNow() - limit)
        {
            throw new SsfSetVerificationException(SsfSetVerificationException.InvalidRequest,
                $"The SET was issued more than {limit} ago, which is how old one with the event {SsfEventTypes.AliasOf(strictest!)} may be");
        }
    }

    /// <inheritdoc/>
    public ValueTask CheckAsync(SsfEventToken eventToken, CancellationToken cancellationToken = default)
    {
        Check(eventToken);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Two policies that say the same of every event, by the same clock, are equal: an
    /// integration that makes the policy of its configuration a second time can tell that a
    /// verifier has it already.
    /// </summary>
    public bool Equals(SsfSetMaxAgePolicy? other)
    {
        return other is not null && _maxAge == other._maxAge && ReferenceEquals(_timeProvider, other._timeProvider)
            && Same(_byFamily, other._byFamily) && Same(_byEventType, other._byEventType) && _byNamespace.SequenceEqual(other._byNamespace);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        return Equals(obj as SsfSetMaxAgePolicy);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HashCode.Combine(_maxAge, _byFamily.Count, _byEventType.Count, _byNamespace.Length);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"SsfSetMaxAgePolicy[maxAge={_maxAge}, byFamily={Text(_byFamily)}, byEventType={Text(_byEventType)}, byNamespace={Text(_byNamespace)}]";
    }

    private static bool Same<TKey>(ReadOnlyDictionary<TKey, TimeSpan> one, ReadOnlyDictionary<TKey, TimeSpan> other)
        where TKey : notnull
    {
        return one.Count == other.Count && one.All(entry => other.TryGetValue(entry.Key, out TimeSpan value) && value == entry.Value);
    }

    private static string Text<TKey>(IEnumerable<KeyValuePair<TKey, TimeSpan>> limits)
    {
        return "{" + string.Join(", ", limits.Select(limit => limit.Key + "=" + limit.Value)) + "}";
    }

    /// <summary>
    /// Builds a <see cref="SsfSetMaxAgePolicy"/>.
    /// </summary>
    public sealed class Builder
    {
        internal Builder()
        {
        }

        internal TimeSpan? DefaultMaxAge { get; private set; }

        internal Dictionary<SsfEventFamily, TimeSpan> ByFamily { get; } = [];

        internal Dictionary<string, TimeSpan> ByEventType { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, TimeSpan> ByNamespace { get; } = new(StringComparer.Ordinal);

        internal TimeProvider Time { get; private set; } = TimeProvider.System;

        /// <summary>
        /// How old a SET may be whose events nothing else is said of.
        /// </summary>
        /// <param name="maxAge">the age, <see langword="null"/> for any</param>
        public Builder MaxAge(TimeSpan? maxAge)
        {
            DefaultMaxAge = (maxAge is { } value) ? Positive(value) : null;
            return this;
        }

        /// <summary>
        /// How old a SET with an event of a family may be.
        /// </summary>
        /// <param name="family">a family of event types: CAEP, RISC, SCIM, the events about a stream itself, or one that was registered (<see cref="SsfEventFamily.Register"/>)</param>
        /// <param name="maxAge">the age</param>
        public Builder MaxAge(SsfEventFamily family, TimeSpan maxAge)
        {
            ArgumentNullException.ThrowIfNull(family);
            ByFamily[family] = Positive(maxAge);
            return this;
        }

        /// <summary>
        /// How old a SET with an event of a type may be.
        /// </summary>
        /// <param name="eventType">an event type (alias or URI)</param>
        /// <param name="maxAge">the age</param>
        /// <exception cref="ArgumentException">if the event type is neither a URI nor an alias: it would be a limit for nothing</exception>
        public Builder MaxAge(string eventType, TimeSpan maxAge)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
            string resolved = SsfEventTypes.Resolve(eventType);
            // an alias nobody registered would be a limit for nothing
            if (resolved != SsfEventTypes.ResolveName(resolved))
            {
                throw new ArgumentException("eventType must be an event type URI or an alias of one: " + eventType, nameof(eventType));
            }
            ByEventType[resolved] = Positive(maxAge);
            return this;
        }

        /// <summary>
        /// Whether a text starts with the scheme an absolute URI starts with (RFC 3986, section
        /// 3.1): a letter, then letters, digits, <c>+</c>, <c>.</c> or <c>-</c>, then a colon.
        /// </summary>
        private static bool StartsWithAScheme(string text)
        {
            if (text.Length == 0 || !char.IsAsciiLetter(text[0]))
            {
                return false;
            }
            for (int i = 1; i < text.Length; i++)
            {
                char character = text[i];
                if (character == ':')
                {
                    return true;
                }
                if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '.' or '-'))
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// How old a SET with an event may be whose type starts with a namespace.
        /// </summary>
        /// <param name="eventNamespace">
        /// what the URIs of some event types start with: the event types of a profile or of an
        /// application, <c>https://schemas.openid.net/secevent/wise/event-type/</c> for instance
        /// </param>
        /// <param name="maxAge">the age</param>
        /// <exception cref="ArgumentException">
        /// for a namespace that does not start with the scheme of a URI, <c>foo/</c> for instance,
        /// as it is the start of no event type
        /// </exception>
        public Builder MaxAgeOfNamespace(string eventNamespace, TimeSpan maxAge)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventNamespace);
            // an event type is an absolute URI (RFC 8417, section 2.2), which starts with a
            // scheme (RFC 3986, section 3.1): what starts otherwise is the start of no event
            // type, and would be a limit for nothing
            if (!StartsWithAScheme(eventNamespace))
            {
                throw new ArgumentException("The namespace must be what absolute URIs start with, a scheme at least: '" + eventNamespace + "'",
                    nameof(eventNamespace));
            }
            ByNamespace[eventNamespace] = Positive(maxAge);
            return this;
        }

        /// <summary>
        /// Says how old a SET may be by a name as a configuration has it: the name of a family
        /// (<c>Caep</c>, <c>Risc</c>, <c>Scim</c>, <c>Ssf</c> or a registered one, in any case), what the
        /// URIs of some event types start with if it ends with <c>/</c> or <c>:</c>, and an event
        /// type (alias or URI) otherwise. An alias is found whatever its case is, if only one
        /// alias is written that way: a configuration does not always keep the case of a name, an
        /// environment variable for instance.
        /// </summary>
        /// <param name="name">the family, namespace or event type</param>
        /// <param name="maxAge">how old a SET with such an event may be</param>
        /// <exception cref="ArgumentException">
        /// if the name is none of them: it would be a limit for nothing, without anybody noticing
        /// </exception>
        public Builder MaxAgeOf(string name, TimeSpan maxAge)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (SsfEventFamily.Named(name) is { } family)
            {
                return MaxAge(family, maxAge);
            }
            if (name.EndsWith('/') || name.EndsWith(':'))
            {
                return MaxAgeOfNamespace(name, maxAge);
            }
            string eventType = SsfEventTypes.ResolveName(name) ?? throw new ArgumentException(
                $"'{name}' is no event type: not the URI of one, no alias, no family ({string.Join(", ", SsfEventFamily.Names)})"
                    + " and not what URIs start with, which ends in / or :", nameof(name));
            return MaxAge(eventType, maxAge);
        }

        /// <summary>
        /// The clock the age is measured by, for a test that lets time pass.
        /// </summary>
        public Builder WithTimeProvider(TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            Time = timeProvider;
            return this;
        }

        /// <summary>
        /// The policy with the limits said so far.
        /// </summary>
        public SsfSetMaxAgePolicy Build()
        {
            return new SsfSetMaxAgePolicy(this);
        }

        private static TimeSpan Positive(TimeSpan maxAge)
        {
            if (maxAge <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAge), maxAge, "maxAge must be positive");
            }
            return maxAge;
        }
    }
}
