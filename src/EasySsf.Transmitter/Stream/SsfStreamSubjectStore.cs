using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;

namespace EasySsf.Transmitter.Stream;

/// <summary>
/// What a registration of a subject with a stream says.
/// </summary>
public enum SsfSubjectRegistration
{
    /// <summary>
    /// The stream gets the events of the subject. Registered when a receiver adds a subject to a
    /// stream that gets nothing by default (SSF 1.0, section 8.1.3.2).
    /// </summary>
    Followed,

    /// <summary>
    /// The stream does not get the events of the subject. Registered when a receiver removes a
    /// subject from a stream that gets everything by default (SSF 1.0, section 7.1,
    /// <c>default_subjects</c>).
    /// </summary>
    Excluded,
}

/// <summary>
/// Keeps what receivers said about subjects on the streams of one transmitter (SSF 1.0, section
/// 8.1.3): the registrations they make by adding and removing subjects. Where a stream gets the
/// events of the subjects it follows only (<c>default_subjects</c> <c>NONE</c>), a receiver
/// registers the subjects to follow, of which there may be thousands. Where a stream gets the
/// events of every subject (<c>ALL</c>), a receiver registers the ones to leave out.
/// <para>
/// The store holds registrations, not subjects. Removing one says that a stream no longer follows
/// or leaves out a subject; the user, device or tenant the subject identifies is not touched, and
/// need not be known to the store at all.
/// </para>
/// <para>
/// The store is asked from the subject, not from the stream: <see cref="FindStreamsAsync"/>
/// answers which streams follow or leave out a subject, in one look-up however many streams and
/// registrations there are. That leaves the implementation free in how it keeps the relation: as
/// a row per stream and subject with an index on the subject, or at the subject itself, as an
/// identity provider does that notes at a user the streams that follow it.
/// </para>
/// <para>
/// A subject is the JSON object the receiver sent: a subject identifier (RFC 9493) or a complex
/// subject. Two subjects are the same when they have the same members with the same values, in
/// whatever order; an implementation that stores text stores <see cref="SsfSubjects.Canonical"/>.
/// </para>
/// </summary>
public interface ISsfStreamSubjectStore
{
    /// <summary>
    /// Registers a subject with a stream. A subject has one registration with a stream at most:
    /// this one takes the place of another kind, and one that is there already is not registered
    /// twice.
    /// </summary>
    /// <param name="streamId">the identifier of the stream</param>
    /// <param name="subject">the subject as the application publishes it</param>
    /// <param name="kind">whether the stream follows the subject or leaves it out</param>
    /// <param name="cancellationToken">cancels the call</param>
    ValueTask RegisterAsync(string streamId, SsfSubject subject, SsfSubjectRegistration kind, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the registration of a subject with a stream, of whichever kind. Its registrations
    /// with other streams stay.
    /// </summary>
    /// <returns>whether the subject was registered with the stream</returns>
    ValueTask<bool> UnregisterAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default);

    /// <summary>
    /// The streams one of the subjects is registered with. The transmitter asks with every
    /// subject that a registration may be about for it to count for an event: the subject of the
    /// event itself and the less specific ones it matches, see <see cref="SsfSubjects.Matching"/>.
    /// Each is compared as a whole, so that the store never has to match subjects itself.
    /// </summary>
    /// <param name="subjects">the subjects to look for</param>
    /// <param name="kind">the kind of registration to look for</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the identifiers of the streams at least one of the subjects is registered with in that way</returns>
    ValueTask<IReadOnlySet<string>> FindStreamsAsync(IReadOnlyCollection<SsfSubject> subjects, SsfSubjectRegistration kind,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all registrations of subjects with a stream, when the stream is deleted.
    /// Registrations of the same subjects with other streams stay.
    /// </summary>
    ValueTask ClearAsync(string streamId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps the registrations in memory, as the streams that follow or leave out each subject: they
/// are gone when the process ends, and each instance of the application has its own.
/// </summary>
public sealed class InMemorySsfStreamSubjectStore : ISsfStreamSubjectStore
{
    private readonly Lock _lock = new();

    // by the subject, as it is asked: the kind of its registration with each stream
    private readonly Dictionary<string, Dictionary<string, SsfSubjectRegistration>> _bySubject = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public ValueTask RegisterAsync(string streamId, SsfSubject subject, SsfSubjectRegistration kind, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        string key = SsfSubjects.Canonical(subject.Raw);
        lock (_lock)
        {
            if (!_bySubject.TryGetValue(key, out Dictionary<string, SsfSubjectRegistration>? streams))
            {
                _bySubject[key] = streams = new Dictionary<string, SsfSubjectRegistration>(StringComparer.Ordinal);
            }
            streams[streamId] = kind;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> UnregisterAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        string key = SsfSubjects.Canonical(subject.Raw);
        lock (_lock)
        {
            if (!_bySubject.TryGetValue(key, out Dictionary<string, SsfSubjectRegistration>? streams) || !streams.Remove(streamId))
            {
                return ValueTask.FromResult(false);
            }
            if (streams.Count == 0)
            {
                _bySubject.Remove(key);
            }
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlySet<string>> FindStreamsAsync(IReadOnlyCollection<SsfSubject> subjects, SsfSubjectRegistration kind,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        HashSet<string> found = new(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (SsfSubject subject in subjects)
            {
                if (_bySubject.TryGetValue(SsfSubjects.Canonical(subject.Raw), out Dictionary<string, SsfSubjectRegistration>? streams))
                {
                    found.UnionWith(streams.Where(stream => stream.Value == kind).Select(stream => stream.Key));
                }
            }
        }
        return ValueTask.FromResult<IReadOnlySet<string>>(found);
    }

    /// <inheritdoc/>
    public ValueTask ClearAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        lock (_lock)
        {
            foreach (string key in _bySubject.Keys.ToList())
            {
                Dictionary<string, SsfSubjectRegistration> streams = _bySubject[key];
                if (streams.Remove(streamId) && streams.Count == 0)
                {
                    _bySubject.Remove(key);
                }
            }
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Says which subjects a receiver may have added to or removed from its stream that stand for the
/// subject of an event, besides that subject itself: a group for its members, a tenant for its
/// users, a trust domain for its workloads. SSF 1.0 matches a subject with itself, and a complex
/// subject with its members (section 8.1.3.1), which the transmitter does without being told;
/// what else counts is the application's to say.
/// <para>
/// A matcher does not compare: it names the subjects, and the transmitter asks the
/// <see cref="ISsfStreamSubjectStore"/> for the streams that registered one of them, as it does
/// for the subject of the event. So a rule costs one more look-up key for every subject it names
/// and nothing for every stream, and a store never has to match. With <c>default_subjects</c>
/// <c>NONE</c> a stream that added one of the subjects gets the event; with <c>ALL</c> a stream
/// that removed one of them does not.
/// </para>
/// </summary>
public interface ISsfSubjectMatcher
{
    /// <summary>
    /// The subjects that stand for the subject of an event, as a receiver would have registered
    /// them; empty if there are none. The subject itself need not be among them.
    /// </summary>
    IReadOnlyList<SsfSubject> StandingFor(SsfSubject subject);
}

/// <summary>
/// The subject matchers of the library.
/// </summary>
public static class SsfSubjectMatchers
{
    /// <summary>
    /// A subject is matched with itself and nothing else: SSF 1.0 as it is.
    /// </summary>
    public static ISsfSubjectMatcher Exact { get; } = new Matcher(_ => []);

    /// <summary>
    /// A <c>uri</c> subject without a path stands for every <c>uri</c> subject under it: the
    /// origin, a scheme and an authority, as the subject of a trust domain is written
    /// (<c>wimse://trust.example.com</c> for <c>wimse://trust.example.com/workload/payment</c>),
    /// with and without a slash at its end. Nothing stands for a subject of another format, a URI
    /// without an authority, or one that is an origin itself; a path prefix
    /// (<c>wimse://trust.example.com/workload</c>) stands for nothing, and a <c>uri</c> member of
    /// a complex subject is not looked at.
    /// </summary>
    public static ISsfSubjectMatcher UriOrigin { get; } = new Matcher(subject =>
    {
        if (subject.Identifier is not { Format: SsfSubjectIdentifier.Uri } identifier
                || identifier.Claims.TryGetProperty("uri", out JsonElement value) is false || value.ValueKind != JsonValueKind.String)
        {
            return [];
        }
        string text = value.GetString()!;
        // scheme://authority/path: read by hand, as System.Uri rewrites what it parses
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme <= 0)
        {
            return [];
        }
        int path = text.IndexOfAny(['/', '?', '#'], scheme + 3);
        if (path < 0 || path == scheme + 3 || text[path] != '/' || path == text.Length - 1)
        {
            return [];
        }
        string origin = text[..path];
        return [SsfSubject.From(SsfSubjectIdentifiers.Uri(origin)), SsfSubject.From(SsfSubjectIdentifiers.Uri(origin + "/"))];
    });

    /// <summary>
    /// A matcher for which a subject stands for another if it does for one of the given ones.
    /// </summary>
    public static ISsfSubjectMatcher AnyOf(IEnumerable<ISsfSubjectMatcher> matchers)
    {
        ArgumentNullException.ThrowIfNull(matchers);
        ISsfSubjectMatcher[] all = [.. matchers];
        return (all.Length == 1) ? all[0] : new Matcher(subject => [.. all.SelectMany(matcher => matcher.StandingFor(subject) ?? [])]);
    }

    /// <summary>
    /// A matcher from a function.
    /// </summary>
    public static ISsfSubjectMatcher Of(Func<SsfSubject, IReadOnlyList<SsfSubject>> standingFor)
    {
        ArgumentNullException.ThrowIfNull(standingFor);
        return new Matcher(standingFor);
    }

    private sealed class Matcher(Func<SsfSubject, IReadOnlyList<SsfSubject>> standingFor) : ISsfSubjectMatcher
    {
        public IReadOnlyList<SsfSubject> StandingFor(SsfSubject subject)
        {
            ArgumentNullException.ThrowIfNull(subject);
            return standingFor(subject);
        }
    }
}

/// <summary>
/// Subjects as the stores of their registrations need them.
/// </summary>
public static class SsfSubjects
{
    /// <summary>
    /// The subjects a registration may be about for it to count for an event about the given one,
    /// a simplified subject matching (SSF 1.0, section 8.1.3.1): the subject itself, each member
    /// of a complex subject by itself, and every complex subject made of some of its members, as
    /// members a stream's subject leaves out match anything. The store is asked for these as they
    /// are, so that it never has to compare: a complex subject has seven members at most, which
    /// makes 127 combinations.
    /// </summary>
    public static IReadOnlyList<SsfSubject> Matching(SsfSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        List<SsfSubject> matching = [subject];
        KeyValuePair<string, SsfSubjectIdentifier>[] members = [.. subject.MemberIdentifiers];
        for (int combination = 1; combination < (1 << members.Length); combination++)
        {
            List<KeyValuePair<string, JsonObject?>> chosen = [];
            for (int member = 0; member < members.Length; member++)
            {
                if ((combination & (1 << member)) != 0)
                {
                    chosen.Add(new KeyValuePair<string, JsonObject?>(members[member].Key, JsonObject.Create(members[member].Value.Claims)));
                }
            }
            if (chosen.Count == 1)
            {
                matching.Add(SsfSubject.From(chosen[0].Value));
            }
            matching.Add(SsfSubject.From(SsfSubjectIdentifiers.Complex(chosen)));
        }
        return matching;
    }

    /// <summary>
    /// A subject as text that is the same however its members were ordered when it was sent: what
    /// a store keeps, and what it finds a subject by.
    /// </summary>
    public static string Canonical(JsonElement subject)
    {
        return Sorted(subject)?.ToJsonString() ?? "null";
    }

    private static JsonNode? Sorted(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                JsonObject sorted = [];
                foreach (JsonProperty member in value.EnumerateObject().OrderBy(member => member.Name, StringComparer.Ordinal))
                {
                    sorted[member.Name] = Sorted(member.Value);
                }
                return sorted;
            case JsonValueKind.Array:
                return new JsonArray([.. value.EnumerateArray().Select(Sorted)]);
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(value);
        }
    }
}
