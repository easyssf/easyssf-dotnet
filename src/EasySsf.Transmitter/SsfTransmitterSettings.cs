using EasySsf.Core;
using EasySsf.Core.Event;
using EasySsf.Core.Support;

namespace EasySsf.Transmitter;

/// <summary>
/// What makes one transmitter differ from another: its issuer, the events it supports, the
/// delivery methods it offers, which subjects a stream gets by default, the audience of its SETs.
/// Both the metadata it publishes and how it behaves follow from them. Experimental, as the whole
/// package: a proof of concept that is not published.
/// </summary>
public sealed class SsfTransmitterSettings
{
    /// <summary>
    /// A stream has all subjects until some are removed, <c>default_subjects</c> <c>ALL</c> (SSF
    /// 1.0, section 7.1).
    /// </summary>
    public const string DefaultSubjectsAll = "ALL";

    /// <summary>
    /// A stream has no subject until some are added, <c>default_subjects</c> <c>NONE</c>.
    /// </summary>
    public const string DefaultSubjectsNone = "NONE";

    /// <param name="issuer">
    /// the issuer of the transmitter: an <c>https</c> URL with a host and without query or
    /// fragment (SSF 1.0, section 7.2), <c>http</c> on a loopback address only
    /// </param>
    /// <exception cref="ArgumentException">if the issuer is not such a URL</exception>
    public SsfTransmitterSettings(string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) || uri.IsFile
                || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || issuer.Contains('?') || issuer.Contains('#'))
        {
            throw new ArgumentException("The issuer must be a URL with a host and without query or fragment: " + SsfUris.ForMessage(issuer), nameof(issuer));
        }
        if (SsfUris.HasUserInformation(uri))
        {
            // an issuer names a transmitter, it is the iss of its SETs: nothing to log in with
            throw new ArgumentException("The issuer must not have user information: " + SsfUris.ForMessage(issuer), nameof(issuer));
        }
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && SsfUris.IsLoopback(uri)))
        {
            throw new ArgumentException("The issuer must use https, or http on a loopback address: " + SsfUris.ForMessage(issuer), nameof(issuer));
        }
        Issuer = issuer.TrimEnd('/');
        IssuerUri = new Uri(Issuer);
    }

    /// <summary>
    /// The issuer, the <c>iss</c> of the SETs and of the streams, without a slash at its end.
    /// </summary>
    public string Issuer { get; }

    /// <summary>
    /// The issuer as a URI.
    /// </summary>
    public Uri IssuerUri { get; }

    /// <summary>
    /// The event types the transmitter can send (alias or URI); by default those of CAEP, RISC and
    /// SCIM Events the library has a constant for.
    /// </summary>
    public IReadOnlyList<string> EventsSupported { get; init; } = SsfEventTypes.EventTypes();

    /// <summary>
    /// The delivery methods the transmitter offers, both by default.
    /// </summary>
    public IReadOnlyList<SsfDeliveryMethod> DeliveryMethods { get; init; } = [SsfDeliveryMethod.Push, SsfDeliveryMethod.Poll];

    /// <summary>
    /// The <c>spec_urn</c>s of the <c>authorization_schemes</c> in the metadata (SSF 1.0, section
    /// 7.1.1): how a receiver gets authorized to call the transmitter. A bearer token by default,
    /// <c>urn:ietf:rfc:6750</c>; <c>urn:ietf:rfc:6749</c> for a transmitter whose receivers are
    /// OAuth 2.0 clients, which the CAEP Interoperability Profile 1.0 asks for (section 2.3.7).
    /// It is what the metadata says, and changes nothing about who is let in.
    /// </summary>
    /// <exception cref="ArgumentException">if one of them is empty</exception>
    public IReadOnlyList<string> AuthorizationSchemes
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            field = value.Any(string.IsNullOrWhiteSpace) ? throw new ArgumentException("An authorization scheme is a URN", nameof(value)) : [.. value];
        }
    } = ["urn:ietf:rfc:6750"];

    /// <summary>
    /// The versions of the protocol the transmitter speaks, SSF 1.0 by default. With
    /// <see cref="SsfProfile.SseCaep"/> it publishes the legacy metadata as well, at
    /// <c>/.well-known/sse-configuration</c>, and the receivers that are registered with that
    /// profile (<c>SsfReceiverRegistration.Profile</c>) get streams and SETs in the shape of the
    /// drafts. A receiver that is registered with a profile the transmitter does not speak is one
    /// of SSF 1.0.
    /// </summary>
    /// <exception cref="ArgumentException">if there is none</exception>
    public IReadOnlyCollection<SsfProfile> Profiles
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            field = (value.Count > 0) ? [.. value.Distinct()] : throw new ArgumentException("A transmitter speaks one profile at least", nameof(value));
        }
    } = [SsfProfile.Ssf10];

    /// <summary>
    /// Whether a new stream has all subjects or none: <see cref="DefaultSubjectsAll"/>, the
    /// default, or <see cref="DefaultSubjectsNone"/>.
    /// </summary>
    public string DefaultSubjects { get; init; } = DefaultSubjectsAll;

    /// <summary>
    /// Whether receivers add subjects to their streams and remove them: the Add Subject and the
    /// Remove Subject Endpoint, which SSF 1.0, section 7.1 has as optional. A transmitter that
    /// delivers the events of all subjects and has no use for the two leaves them out: its
    /// metadata does not name them and they are not there (404). Subjects that were registered
    /// before stay in effect, and the application still manages them itself
    /// (<c>SsfTransmitter.AddSubjectAsync</c>, <c>RemoveSubjectAsync</c>): with
    /// <see cref="DefaultSubjectsNone"/> it is the only one that says whose events a stream gets.
    /// On by default.
    /// </summary>
    public bool SubjectManagementEnabled { get; init; } = true;

    /// <summary>
    /// The audiences of the SETs for a receiver, the <c>aud</c> of its stream; by default the name
    /// of the receiver.
    /// </summary>
    public Func<string, IReadOnlyList<string>> Audience { get; init; } = receiver => [receiver];

    /// <summary>
    /// How many streams a receiver may have, one by default: a second is refused with 409 (SSF
    /// 1.0, section 8.1.1.1).
    /// </summary>
    public int MaxStreamsPerReceiver { get; init; } = 1;

    /// <summary>
    /// The most SETs a poll hands out, whatever the receiver asks for.
    /// </summary>
    public int MaxPollEvents { get; init; } = 100;

    /// <summary>
    /// How long a receiver has to wait between two verification requests for a stream
    /// (<c>min_verification_interval</c>); a request before that is answered with 429 and
    /// <c>Retry-After</c>.
    /// </summary>
    public TimeSpan MinVerificationInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The <c>http</c> URLs the transmitter pushes to, for development: a URL, a URL with
    /// <c>*</c> at its end, or <c>http://*</c> for any. A transmitter pushes over <c>https</c> and
    /// nothing else (RFC 8935, section 5.1); where it pushes without TLS is not concluded from
    /// its issuer.
    /// </summary>
    public IReadOnlyList<string> InsecurePushEndpointPatterns
    {
        get => _insecurePushEndpointPatterns;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            string[] patterns = [.. value];
            SsfUrlPatterns.Validate(patterns);
            _insecurePushEndpointPatterns = patterns;
        }
    }

    private readonly IReadOnlyList<string> _insecurePushEndpointPatterns = [];

    /// <summary>
    /// How long a change of the streams waits for the lock another node holds, before the request
    /// is answered with 503.
    /// </summary>
    public TimeSpan StreamLockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After how long the lock of the streams is free again whatever became of the node that took
    /// it. Longer than a change of a stream takes.
    /// </summary>
    public TimeSpan StreamLockLease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a stream gets a verification event when it was created, without its receiver
    /// asking for one (SSF 1.0, section 8.1.4.1): a receiver that only waits for it learns that
    /// its stream delivers. Off by default; the registration of a receiver may say otherwise.
    /// </summary>
    public bool VerifyStreamAfterCreation { get; init; }

    /// <summary>
    /// How long that verification event waits before it is pushed, a second and a half by default:
    /// the receiver first has to read the answer that tells it the stream. Not negative.
    /// </summary>
    public TimeSpan VerifyStreamAfterCreationDelay
    {
        get => _verifyStreamAfterCreationDelay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _verifyStreamAfterCreationDelay = value;
        }
    }

    private readonly TimeSpan _verifyStreamAfterCreationDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// After how long without activity of its receiver a stream is paused, disabled or deleted
    /// (<c>inactivity_timeout</c>, SSF 1.0, section 8.1.1), <see langword="null"/>, the default,
    /// for never. Activity is a poll of the stream and any call of the stream management API that
    /// names it. A second at least; the registration of a receiver may have a timeout of its own.
    /// </summary>
    public TimeSpan? InactivityTimeout
    {
        get => _inactivityTimeout;
        init
        {
            if (value is { } timeout)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromSeconds(1));
            }
            _inactivityTimeout = value;
        }
    }

    private readonly TimeSpan? _inactivityTimeout;

    /// <summary>
    /// What becomes of a stream whose receiver was not seen for the <see cref="InactivityTimeout"/>:
    /// it is paused by default.
    /// </summary>
    public SsfInactivityAction InactivityAction { get; init; } = SsfInactivityAction.Pause;

    /// <summary>
    /// How the outbox delivers.
    /// </summary>
    public SsfOutboxSettings Outbox { get; init; } = new();

    /// <summary>
    /// The clock, for a test that lets time pass.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal bool DefaultsToNoSubjects => DefaultSubjects == DefaultSubjectsNone;

    /// <summary>
    /// Whether the transmitter may push to a URL: <c>https</c>, or one of
    /// <see cref="InsecurePushEndpointPatterns"/>, and without user information. Asked when a stream is created or its delivery
    /// changed, and again before every push.
    /// </summary>
    public bool MayPushTo(Uri? endpoint)
    {
        // not with user information: a push is authorized with the authorization_header of the
        // stream (SSF 1.0, section 6.1.1). A stream may have been kept with such an endpoint
        // from before it was refused
        if (endpoint is null || !endpoint.IsAbsoluteUri || string.IsNullOrEmpty(endpoint.Host) || SsfUris.HasUserInformation(endpoint))
        {
            return false;
        }
        return endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && SsfUrlPatterns.Matches(InsecurePushEndpointPatterns, endpoint));
    }
}

/// <summary>
/// What a transmitter does with a stream whose receiver went quiet. The specification leaves the
/// choice to the transmitter (SSF 1.0, section 8.1.1).
/// </summary>
public enum SsfInactivityAction
{
    /// <summary>
    /// The stream is paused: its events are kept, and delivered when the receiver enables it
    /// again. The receiver is told with a stream updated event.
    /// </summary>
    Pause,

    /// <summary>
    /// The stream is disabled: what waits is dropped and nothing is kept for it. The receiver is
    /// told with a stream updated event.
    /// </summary>
    Disable,

    /// <summary>
    /// The stream is deleted with what waits for it. The receiver is not told: it has no stream
    /// to be told on.
    /// </summary>
    Delete,
}

/// <summary>
/// How the outbox of a transmitter delivers: how often it looks, how often it tries, how long it
/// keeps what it is done with.
/// </summary>
public sealed class SsfOutboxSettings
{
    /// <summary>
    /// How long to wait before each further attempt to push a SET. A SET is given up after one
    /// failed attempt more than there are entries, so that the last delay is waited as well. By
    /// default 1 s, 5 s, 30 s, 2 min, 10 min, 1 h, 6 h, 24 h: nine attempts within about 31 hours,
    /// so that an outage of a receiver over a night and a working day is waited out.
    /// </summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24),
    ];

    /// <summary>
    /// How often the outbox is looked through for what is due, and put right against its streams.
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many SETs are pushed in one look.
    /// </summary>
    public int BatchSize { get; init; } = 100;

    private readonly int _deliveryConcurrency = 1;

    /// <summary>
    /// To how many streams SETs are pushed at the same time, one by default. The SETs of one
    /// stream are pushed one after another, in the order they were queued, whatever this is: more
    /// than one keeps a receiver that is slow from holding up the others.
    /// </summary>
    public int DeliveryConcurrency
    {
        get => _deliveryConcurrency;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _deliveryConcurrency = value;
        }
    }

    /// <summary>
    /// Whether a failed attempt is the last one: one attempt more than there are delays, so that
    /// the last delay is waited as well.
    /// </summary>
    /// <param name="attempts">how often a delivery was tried, the failed one included</param>
    public bool IsLastAttempt(int attempts)
    {
        return attempts > Backoff.Count;
    }

    /// <summary>
    /// How long one look through the outbox may push before it hands back what it did not get
    /// to, for the next look; no limit by default. The first SET is pushed whatever the budget.
    /// </summary>
    public TimeSpan? TickBudget { get; init; }

    /// <summary>
    /// How long a SET may wait for its receiver, pushed or polled, before it is given up; three
    /// days by default, <see langword="null"/> for as long as it takes. Without it the outbox of a
    /// stream nobody polls grows for good.
    /// </summary>
    public TimeSpan? PendingMaxAge { get; init; } = TimeSpan.FromDays(3);

    /// <summary>
    /// The longest a <c>Retry-After</c> of a receiver is waited for.
    /// </summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a delivered SET is kept, so that a repeated publication under its idempotency key
    /// finds it.
    /// </summary>
    public TimeSpan DeliveredRetention { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a SET that was given up, or that its receiver refused, is kept for whoever
    /// operates the transmitter, from when it was given up.
    /// </summary>
    public TimeSpan DeadLetterRetention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long one push may take.
    /// </summary>
    public TimeSpan PushTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Patterns for the URLs a transmitter may call: the push endpoints of its receivers, and for
/// development the <c>http</c> URLs of an authorization server. The <c>endpoint_url</c> of a
/// stream is chosen by its receiver (RFC 8935, section 2), and the transmitter calls it: a
/// pattern says which URLs it is willing to call.
/// <para>
/// A pattern is one of three:
/// </para>
/// <list type="bullet">
/// <item>a URL with scheme, host and path, which a URL has to be exactly:
/// <c>https://receiver.example/ssf/push</c></item>
/// <item>such a URL without a query, followed by <c>*</c>, which a URL has to begin with:
/// <c>https://receiver.example/ssf/*</c>. Scheme, host and port are always the ones of the
/// pattern; there is no wildcard for a part of a host. It is the path that is compared, so the
/// query of the URL is whatever the receiver chose</item>
/// <item>a scheme followed by <c>://*</c>, for every URL of that scheme: <c>http://*</c>. It says
/// nothing about where, so it is for development</item>
/// </list>
/// </summary>
public static class SsfUrlPatterns
{
    /// <summary>
    /// Refuses what is no pattern, and a pattern that no URL fits: one whose path
    /// <see cref="Matches"/> takes for the name of another place.
    /// </summary>
    /// <exception cref="ArgumentException">if one of them is no pattern</exception>
    public static void Validate(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                throw new ArgumentException("A URL pattern must not be empty", nameof(patterns));
            }
            if (AnyOfScheme(pattern) is not null)
            {
                continue;
            }
            string url = pattern.EndsWith('*') ? pattern[..^1] : pattern;
            if (url.Contains('*') || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0
                    || uri.Fragment.Length > 0 || !RawPath(url).StartsWith('/'))
            {
                throw new ArgumentException(
                    "A URL pattern is a URL with scheme, host and path, with * at its end at most, or a scheme followed by ://*: " + SsfUris.ForMessage(pattern),
                    nameof(patterns));
            }
            // what a prefix is compared with is the path of a URL, which has no query: a prefix
            // with one would fit no URL
            if (pattern.EndsWith('*') && url.Contains('?'))
            {
                throw new ArgumentException("A URL pattern that ends with * has no query, as it is the path a URL has to begin with: " + SsfUris.ForMessage(pattern),
                    nameof(patterns));
            }
            // a pattern that ends with a dot before its star still stands for names such as .well-known
            string path = RawPath(url);
            if (NamesAnotherPlace(pattern.EndsWith('*') ? path + "x" : path))
            {
                throw new ArgumentException("The URL pattern has a path that no URL may use: " + pattern, nameof(patterns));
            }
        }
    }

    /// <summary>
    /// Whether a URL fits one of the patterns; <see langword="false"/> for no patterns, and for a
    /// URL that names another place than it looks like: one with user information or a fragment,
    /// or whose path has a segment a server or a client may read as another place (RFC 3986,
    /// section 5.2.4): <c>.</c> and <c>..</c>, wherever they are and also at the end, a dot that
    /// is percent-encoded, and a backslash, which some take for a slash, as it is or
    /// percent-encoded. The URL is looked at as it was written, not as it is normalized.
    /// </summary>
    /// <param name="patterns">the patterns, validated</param>
    /// <param name="url">the URL that is to be called</param>
    public static bool Matches(IEnumerable<string> patterns, Uri url)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || string.IsNullOrEmpty(url.Host) || url.UserInfo.Length > 0 || url.Fragment.Length > 0)
        {
            return false;
        }
        string written = url.OriginalString;
        string path = RawPath(written);
        if (written.Contains('#') || NamesAnotherPlace(path))
        {
            return false;
        }
        string pathAndQuery = path + RawQuery(written);
        foreach (string pattern in patterns)
        {
            if (AnyOfScheme(pattern) is { } any)
            {
                if (any.Equals(url.Scheme, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                continue;
            }
            bool prefix = pattern.EndsWith('*');
            string allowedUrl = prefix ? pattern[..^1] : pattern;
            if (!Uri.TryCreate(allowedUrl, UriKind.Absolute, out Uri? allowed) || !allowed.Scheme.Equals(url.Scheme, StringComparison.OrdinalIgnoreCase)
                    || !allowed.IdnHost.Equals(url.IdnHost, StringComparison.OrdinalIgnoreCase) || allowed.Port != url.Port)
            {
                continue;
            }
            string allowedPath = RawPath(allowedUrl) + RawQuery(allowedUrl);
            if (prefix ? path.StartsWith(allowedPath, StringComparison.Ordinal) : pathAndQuery == allowedPath)
            {
                return true;
            }
        }
        return false;
    }

    private static bool NamesAnotherPlace(string path)
    {
        return path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal)
            || path.Contains("/./", StringComparison.Ordinal) || path.EndsWith("/.", StringComparison.Ordinal)
            || path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || path.Contains('\\')
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The scheme of a pattern for every URL of a scheme, <see langword="null"/> for another
    /// pattern.
    /// </summary>
    private static string? AnyOfScheme(string pattern)
    {
        if (!pattern.EndsWith("://*", StringComparison.Ordinal))
        {
            return null;
        }
        string scheme = pattern[..^4];
        return (scheme.Length > 0 && char.IsAsciiLetter(scheme[0]) && scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '.' or '-'))
            ? scheme.ToLowerInvariant() : null;
    }

    /// <summary>
    /// The path of a URL as it was written: what follows the authority, up to the query or the
    /// fragment. System.Uri normalizes a path, which is not what a server at the other end has to
    /// do with it.
    /// </summary>
    private static string RawPath(string url)
    {
        int authority = url.IndexOf("://", StringComparison.Ordinal);
        if (authority < 0)
        {
            return "";
        }
        int start = url.IndexOfAny(['/', '\\', '?', '#'], authority + 3);
        if (start < 0 || url[start] is '?' or '#')
        {
            return "";
        }
        int end = url.IndexOfAny(['?', '#'], start);
        return (end < 0) ? url[start..] : url[start..end];
    }

    private static string RawQuery(string url)
    {
        int query = url.IndexOf('?');
        if (query < 0)
        {
            return "";
        }
        int fragment = url.IndexOf('#', query);
        return (fragment < 0) ? url[query..] : url[query..fragment];
    }
}
