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
            throw new ArgumentException("The issuer must be a URL with a host and without query or fragment: " + issuer, nameof(issuer));
        }
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && SsfUris.IsLoopback(uri)))
        {
            throw new ArgumentException("The issuer must use https, or http on a loopback address: " + issuer, nameof(issuer));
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
    public IReadOnlyList<string> InsecurePushEndpointPatterns { get; init; } = [];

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
    /// <see cref="InsecurePushEndpointPatterns"/>. Asked when a stream is created or its delivery
    /// changed, and again before every push.
    /// </summary>
    public bool MayPushTo(Uri? endpoint)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri || string.IsNullOrEmpty(endpoint.Host))
        {
            return false;
        }
        return endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && SsfUrlPatterns.Matches(InsecurePushEndpointPatterns, endpoint));
    }
}

/// <summary>
/// How the outbox of a transmitter delivers: how often it looks, how often it tries, how long it
/// keeps what it is done with.
/// </summary>
public sealed class SsfOutboxSettings
{
    /// <summary>
    /// How long to wait before each further attempt to push a SET; a SET is given up after as many
    /// failed attempts as there are entries. By default 1 s, 5 s, 30 s, 2 min, 10 min, 1 h, 6 h, 24 h.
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
/// The URLs a setting allows for development: a URL, a URL with <c>*</c> at its end, or
/// <c>http://*</c> for any.
/// </summary>
public static class SsfUrlPatterns
{
    /// <summary>
    /// Whether one of the patterns names the URL.
    /// </summary>
    public static bool Matches(IEnumerable<string> patterns, Uri url)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        ArgumentNullException.ThrowIfNull(url);
        string text = url.AbsoluteUri;
        foreach (string pattern in patterns)
        {
            if (pattern.EndsWith('*') ? text.StartsWith(pattern[..^1], StringComparison.Ordinal)
                : text == pattern || text == pattern + "/")
            {
                return true;
            }
        }
        return false;
    }
}
