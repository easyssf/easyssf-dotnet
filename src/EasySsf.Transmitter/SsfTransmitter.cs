using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;

using EasySsf.Core;
using EasySsf.Core.Event;
using EasySsf.Core.Metadata;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Metrics;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Transmitter;

/// <summary>
/// What there is to say of a publication besides the event and its subject.
/// </summary>
/// <param name="Txn">
/// the transaction identifier of the SETs (RFC 8417, section 2.2), to correlate the events of one
/// occurrence; a new one if <see langword="null"/>
/// </param>
/// <param name="IdempotencyKey">
/// a key of the application for the occurrence: an event that is published again under its key is
/// the same SET with the same <c>jti</c> for a stream, and is not queued a second time
/// </param>
public sealed record SsfPublication(string? Txn = null, string? IdempotencyKey = null);

/// <summary>
/// The parts a transmitter works with; what is left out is in memory.
/// </summary>
public sealed class SsfTransmitterParts
{
    /// <summary>
    /// Keeps the streams.
    /// </summary>
    public ISsfStreamStore StreamStore { get; init; } = new InMemorySsfStreamStore();

    /// <summary>
    /// Keeps which stream follows or leaves out which subject, and is asked from the subject of an
    /// event.
    /// </summary>
    public ISsfStreamSubjectStore SubjectStore { get; init; } = new InMemorySsfStreamSubjectStore();

    /// <summary>
    /// Says which subjects a receiver may have registered that stand for the subject of an event,
    /// besides the subject itself and the members of a complex subject; by default none.
    /// </summary>
    public ISsfSubjectMatcher SubjectMatcher { get; init; } = SsfSubjectMatchers.Exact;

    /// <summary>
    /// Keeps what the transmitter knows of its receivers apart from their streams: what each may
    /// have. A receiver without a registration gets what the transmitter offers to everybody.
    /// </summary>
    public ISsfReceiverRegistrationStore Registrations { get; init; } = new InMemorySsfReceiverRegistrationStore();

    /// <summary>
    /// Is told what the transmitter does, to count and time it; nothing by default.
    /// </summary>
    public ISsfTransmitterMetrics Metrics { get; init; } = NullSsfTransmitterMetrics.Instance;

    /// <summary>
    /// Keeps the SETs that wait for delivery.
    /// </summary>
    public ISsfOutboxStore OutboxStore { get; init; } = new InMemorySsfOutboxStore();

    /// <summary>
    /// Pushes SETs; without one the transmitter delivers to polled streams only, and what is
    /// queued for a pushed stream waits.
    /// </summary>
    public ISsfSetPusher? Pusher { get; init; }

    /// <summary>
    /// Where the <c>Authorization</c> header a receiver wants on its pushes is kept; by default
    /// with the stream, in clear text.
    /// </summary>
    public ISsfSecretStore SecretStore { get; init; } = SsfSecretStores.Plain;

    /// <summary>
    /// Is told what becomes of the SETs in the outbox: delivered, tried again, given up, and what
    /// a look through the outbox did. Nobody by default; <see cref="SsfOutboxListeners.Composite"/>
    /// makes one of several.
    /// </summary>
    public ISsfOutboxListener OutboxListener { get; init; } = SsfOutboxListeners.None;

    /// <summary>
    /// The lock the streams of the transmitter are changed under; by default the one of this
    /// process. Several nodes on one database need one they share.
    /// </summary>
    public ISsfTransmitterLock Lock { get; init; } = SsfTransmitterLocks.Local;

    /// <summary>
    /// Says how each receiver knows the subject of an event; by default as the application does.
    /// </summary>
    public ISsfSubjectMapper SubjectMapper { get; init; } = SsfMappers.IdentitySubjects;

    /// <summary>
    /// Says what the payload of an event is for each receiver; by default as it was published.
    /// </summary>
    public ISsfEventMapper EventMapper { get; init; } = SsfMappers.IdentityEvents;

    /// <summary>
    /// Logs what the transmitter does; nothing if <see langword="null"/>.
    /// </summary>
    public ILogger<SsfTransmitter>? Logger { get; init; }

    /// <summary>
    /// Is told when a receiver asked for a verification event, after the event was queued;
    /// nobody if <see langword="null"/>.
    /// </summary>
    public ISsfVerificationListener? VerificationListener { get; init; }
}

/// <summary>
/// A minimal SSF transmitter for one issuer: its metadata and keys, the stream management API
/// without HTTP (SSF 1.0, section 8.1), publishing of events, and delivery of signed SETs through
/// an outbox, polled (RFC 8936) or pushed (RFC 8935).
/// <para>
/// EXPERIMENTAL: a proof of concept that is built and tested with the project and not published.
/// It exists to use the types of <c>EasySsf.Core</c> from the producing side and to test the
/// receiver against something real. Everything is in memory; a restart loses streams and SETs.
/// </para>
/// </summary>
public sealed class SsfTransmitter : IAsyncDisposable
{
    /// <summary>
    /// How often a poll reads again after it dropped SETs of an earlier generation of its stream.
    /// </summary>
    private const int MaxPollReads = 5;

    private readonly ISsfSetSigner _signer;

    /// <summary>
    /// The endpoint to add a subject (SSF 1.0, section 8.1.3.2), below the issuer.
    /// </summary>
    public const string AddSubjectPath = "/subjects/add";

    /// <summary>
    /// The endpoint to remove a subject (SSF 1.0, section 8.1.3.3), below the issuer.
    /// </summary>
    public const string RemoveSubjectPath = "/subjects/remove";

    private readonly ISsfStreamStore _streams;

    private readonly ISsfStreamSubjectStore _subjects;

    private readonly ISsfSubjectMatcher _subjectMatcher;

    private readonly ISsfReceiverRegistrationStore _registrations;

    private readonly ISsfTransmitterMetrics _metrics;

    private readonly ISsfOutboxStore _outbox;

    private readonly ISsfSetPusher? _pusher;

    private readonly ISsfTransmitterLock _lock;

    private readonly ISsfSecretStore _secrets;

    private readonly ISsfOutboxListener _outboxListener;

    /// <summary>
    /// Who this transmitter is to the lock: another one for every instance, also in one process.
    /// </summary>
    private readonly string _node = Guid.NewGuid().ToString("N");

    private readonly ISsfSubjectMapper _subjectMapper;

    private readonly ISsfEventMapper _eventMapper;

    private readonly ILogger _logger;

    /// <summary>
    /// Held while a stream is changed together with what waits for it in the outbox, so that two
    /// changes, or a change and a publisher that looks at its stream again, do not cross.
    /// </summary>
    private readonly SemaphoreSlim _streamChanges = new(1, 1);

    private readonly Dictionary<string, DateTimeOffset> _lastVerification = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _wakeUp = new(0, 1);

    private CancellationTokenSource? _stopping;

    private Task? _delivery;

    private Task? _inactivityCheck;

    /// <param name="settings">what the transmitter is: issuer, events, delivery methods</param>
    /// <param name="signer">signs the SETs and publishes the keys</param>
    /// <param name="parts">what the transmitter works with; in memory and without push if <see langword="null"/></param>
    public SsfTransmitter(SsfTransmitterSettings settings, ISsfSetSigner signer, SsfTransmitterParts? parts = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(signer);
        parts ??= new SsfTransmitterParts();
        Settings = settings;
        _signer = signer;
        _streams = parts.StreamStore;
        _subjects = parts.SubjectStore;
        _subjectMatcher = parts.SubjectMatcher;
        _registrations = parts.Registrations;
        _verificationListener = parts.VerificationListener;
        _metrics = parts.Metrics;
        _outbox = parts.OutboxStore;
        _pusher = parts.Pusher;
        _lock = parts.Lock;
        _secrets = parts.SecretStore;
        _subjectMapper = parts.SubjectMapper;
        _eventMapper = parts.EventMapper;
        _logger = parts.Logger ?? NullLogger<SsfTransmitter>.Instance;
        // guarded: what a listener throws is logged and changes nothing
        _outboxListener = SsfOutboxListeners.Composite(_logger, parts.OutboxListener ?? SsfOutboxListeners.None);
        // an alias, a URI, or the name of an event family for all its event types
        EventsSupported = SsfEventTypes.ResolveAll(settings.EventsSupported);
        SsfTransmitterMetadata.Builder metadata = SsfTransmitterMetadata.CreateBuilder(settings.Issuer)
            .SpecVersion(SsfVersion.Ssf10)
            .JwksUri(Endpoint("/jwks"))
            .DeliveryMethodsSupported(settings.DeliveryMethods)
            .ConfigurationEndpoint(Endpoint("/streams"))
            .StatusEndpoint(Endpoint("/status"))
            .VerificationEndpoint(Endpoint("/verify"))
            // how a receiver is authorized: a bearer token (RFC 6750) unless the settings say otherwise
            .AuthorizationSchemes(settings.AuthorizationSchemes)
            .DefaultSubjects(settings.DefaultSubjects);
        if (settings.SubjectManagementEnabled)
        {
            // both are optional (SSF 1.0, section 7.1): a transmitter whose receivers do not manage
            // subjects names neither. The specification does not say where they are, a receiver
            // has them from here; its examples have a colon in the path (/subjects:add), which
            // some HTTP clients and proxies send percent-encoded, so these have none
            metadata.AddSubjectEndpoint(Endpoint(AddSubjectPath)).RemoveSubjectEndpoint(Endpoint(RemoveSubjectPath));
        }
        Metadata = metadata.Build();
        if (settings.Profiles.Contains(SsfProfile.SseCaep))
        {
            // the metadata of SSF 1.0 without what the drafts did not have, and with the
            // delivery methods as the drafts named them
            JsonObject legacy = JsonObject.Create(Metadata.Claims)!;
            foreach (string ofSsf in MembersOfSsf10)
            {
                legacy.Remove(ofSsf);
            }
            legacy["delivery_methods_supported"] = new JsonArray([.. settings.DeliveryMethods.Select(method => (JsonNode)method.LegacyUri())]);
            _sseMetadata = legacy;
        }
    }

    private static readonly string[] MembersOfSsf10 = ["spec_version", "status_endpoint", "authorization_schemes", "default_subjects"];

    private readonly JsonObject? _sseMetadata;

    private readonly ISsfVerificationListener? _verificationListener;

    /// <summary>
    /// The transmitter metadata of the legacy profile, which is published at
    /// <c>/.well-known/sse-configuration</c> followed by the path of the issuer, next to the
    /// metadata of SSF 1.0; <see langword="null"/> for a transmitter that does not speak
    /// <see cref="SsfProfile.SseCaep"/>.
    /// </summary>
    public JsonObject? SseMetadata => (JsonObject?)_sseMetadata?.DeepClone();

    /// <summary>
    /// Whether a receiver gets its streams and SETs in the shape of the drafts: it is registered
    /// with the legacy profile, and the transmitter speaks it. A registration may say the drafts
    /// where the transmitter does not, one that is kept in a store and outlives a change of the
    /// settings for instance: such a receiver is one of SSF 1.0, as a SET without sub_id is
    /// nothing a transmitter of SSF 1.0 sends.
    /// </summary>
    private bool SpeaksLegacyProfile(SsfReceiverRegistration? registration)
    {
        return registration?.Profile == SsfProfile.SseCaep && Settings.Profiles.Contains(SsfProfile.SseCaep);
    }

    /// <summary>
    /// What the transmitter is.
    /// </summary>
    public SsfTransmitterSettings Settings { get; }

    /// <summary>
    /// The metadata the transmitter publishes (SSF 1.0, section 7.1).
    /// </summary>
    public SsfTransmitterMetadata Metadata { get; }

    /// <summary>
    /// The event types the transmitter can send, as URIs.
    /// </summary>
    public IReadOnlyList<string> EventsSupported { get; }

    /// <summary>
    /// The public keys of the transmitter as a JWK Set.
    /// </summary>
    public JsonObject JwkSet => _signer.JwkSet();

    /// <summary>
    /// The outbox, for whoever operates the transmitter.
    /// </summary>
    public ISsfOutboxStore Outbox => _outbox;

    /// <summary>
    /// The streams as whoever operates the transmitter sees them: all of them, of every receiver,
    /// to pause, disable, enable, delete or verify one.
    /// </summary>
    public SsfStreamAdministration StreamAdministration => new(this);

    /// <summary>
    /// All streams of the transmitter, for <see cref="SsfStreamAdministration"/>.
    /// </summary>
    internal ValueTask<IReadOnlyList<SsfEventStream>> AllStreamsAsync(CancellationToken cancellationToken)
    {
        return _streams.ListAsync(null, cancellationToken);
    }

    /// <summary>
    /// A stream of whichever receiver, for <see cref="SsfStreamAdministration"/>.
    /// </summary>
    internal ValueTask<SsfEventStream?> FindStreamAsync(string streamId, CancellationToken cancellationToken)
    {
        return _streams.FindAsync(streamId, cancellationToken);
    }

    /// <summary>
    /// Sends a verification event nobody asked for (SSF 1.0, section 8.1.4.1), for
    /// <see cref="SsfStreamAdministration"/>.
    /// </summary>
    /// <returns>whether one was queued: a disabled stream gets none</returns>
    internal async Task<bool> SendVerificationAsync(string streamId, CancellationToken cancellationToken)
    {
        SsfEventStream stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false)
            ?? throw new SsfTransmitterException(404, "There is no such stream");
        SsfReceiverRegistration? registration = await _registrations.FindByNameAsync(stream.Receiver, cancellationToken).ConfigureAwait(false);
        bool regardless = registration?.VerificationRegardlessOfStatus ?? false;
        if (stream.Status == SsfStreamState.Disabled && !regardless)
        {
            return false;
        }
        // without a state, which only a receiver that asks has; not counted for the interval a receiver has to keep
        bool queued = await QueueAsync(stream, registration, SsfStreamEvent.Verification(null), StreamSubject(stream), null, null, regardless,
            cancellationToken).ConfigureAwait(false) is not null;
        WakeUp();
        return queued;
    }

    /// <summary>
    /// After how long without activity a stream of a receiver expires: what its registration
    /// says, zero there for never, or what the transmitter says for all receivers.
    /// </summary>
    /// <returns>the timeout, <see langword="null"/> for none</returns>
    private TimeSpan? InactivityTimeoutOf(SsfReceiverRegistration? registration)
    {
        return (registration?.InactivityTimeout is { } own) ? ((own == TimeSpan.Zero) ? null : own) : Settings.InactivityTimeout;
    }

    /// <summary>
    /// Notes that the receiver of a stream was seen: it polled, or it called the stream management
    /// API for the stream, both of which come by here. That is what an inactivity timeout counts
    /// from (SSF 1.0, section 8.1.1). It is written a tenth of the timeout after it was written
    /// last at the earliest, so that a receiver that polls every second does not make the store
    /// write every second; and not at all for a receiver without a timeout.
    /// </summary>
    private async Task SeenAsync(SsfEventStream stream, SsfReceiverRegistration? registration, CancellationToken cancellationToken)
    {
        if (InactivityTimeoutOf(registration) is not { } timeout)
        {
            return;
        }
        DateTimeOffset now = Now;
        if (now - stream.LastActivityAt >= timeout / 10)
        {
            await _streams.TouchAsync(stream.StreamId, now, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Pauses, disables or deletes the streams whose receiver was not seen for its inactivity
    /// timeout, for <see cref="SsfStreamAdministration"/> and the look in the background.
    /// </summary>
    internal async Task<IReadOnlyList<SsfEventStream>> ExpireInactiveStreamsAsync(CancellationToken cancellationToken)
    {
        // the timeout of each receiver, looked up once: its own, or the transmitter's
        Dictionary<string, TimeSpan?> timeouts = new(StringComparer.Ordinal);
        List<SsfEventStream> expired = [];
        foreach (SsfEventStream listed in await _streams.ListAsync(null, cancellationToken).ConfigureAwait(false))
        {
            if (!timeouts.TryGetValue(listed.Receiver, out TimeSpan? known))
            {
                known = InactivityTimeoutOf(await _registrations.FindByNameAsync(listed.Receiver, cancellationToken).ConfigureAwait(false));
                timeouts[listed.Receiver] = known;
            }
            if (known is not { } timeout || Now - listed.LastActivityAt < timeout)
            {
                continue;
            }
            // read again: its receiver may have been seen since the streams were listed
            SsfEventStream? stream = await _streams.FindAsync(listed.StreamId, cancellationToken).ConfigureAwait(false);
            if (stream is null || Now - stream.LastActivityAt < timeout)
            {
                continue;
            }
            string reason = "No activity of the receiver for " + ((long)timeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + " seconds";
            try
            {
                switch (Settings.InactivityAction)
                {
                    case SsfInactivityAction.Pause:
                        // a stream its receiver paused or that is disabled stays as it is
                        if (stream.Status != SsfStreamState.Enabled)
                        {
                            continue;
                        }
                        await ChangeStatusAsync(stream.StreamId, SsfStreamState.Paused, reason, true, cancellationToken).ConfigureAwait(false);
                        break;
                    case SsfInactivityAction.Disable:
                        if (stream.Status == SsfStreamState.Disabled)
                        {
                            continue;
                        }
                        await ChangeStatusAsync(stream.StreamId, SsfStreamState.Disabled, reason, true, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        await DeleteStreamAsync(stream.Receiver, stream.StreamId, cancellationToken).ConfigureAwait(false);
                        break;
                }
                _logger.LogInformation("Stream {StreamId} of receiver {Receiver}: {Action} after {Timeout} without activity", stream.StreamId, stream.Receiver,
                    Settings.InactivityAction, timeout);
                expired.Add(stream);
            }
            catch (SsfTransmitterException ex) when (ex.Status == 404)
            {
                // another node was faster: the stream is gone
                _logger.LogDebug("Stream {StreamId} was not expired: {Reason}", stream.StreamId, SsfUris.ReasonOf(ex));
            }
        }
        return expired;
    }

    /// <summary>
    /// How long the look for inactive streams waits for its next: a tenth of the shortest
    /// inactivity timeout there is, the transmitter's or one of a registration, a second at least
    /// and a minute at most, which it also is when there is no timeout yet: a registration may
    /// get one while the transmitter runs.
    /// </summary>
    private async Task<(TimeSpan Interval, bool Any)> InactivityCheckAsync(CancellationToken cancellationToken)
    {
        TimeSpan? shortest = Settings.InactivityTimeout;
        foreach (SsfReceiverRegistration registration in await _registrations.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (registration.InactivityTimeout is { } own && own != TimeSpan.Zero && (shortest is null || own < shortest))
            {
                shortest = own;
            }
        }
        TimeSpan minute = TimeSpan.FromMinutes(1);
        if (shortest is not { } timeout)
        {
            return (minute, false);
        }
        TimeSpan tenth = timeout / 10;
        return ((tenth > minute) ? minute : (tenth < TimeSpan.FromSeconds(1)) ? TimeSpan.FromSeconds(1) : tenth, true);
    }

    /// <summary>
    /// The outbox as whoever operates the transmitter sees it: what waits, what was given up, and
    /// what to do about it. An entry that is queued anew is delivered at once.
    /// </summary>
    public SsfOutboxAdministration OutboxAdministration => new(_outbox, WakeUp, Settings.TimeProvider);

    private DateTimeOffset Now => Settings.TimeProvider.GetUtcNow();

    private Uri Endpoint(string path)
    {
        return new Uri(Settings.Issuer + path);
    }

    // ---- lifecycle

    /// <summary>
    /// Starts the delivery from the outbox in the background: a look every
    /// <see cref="SsfOutboxSettings.Interval"/> and whenever something was queued.
    /// </summary>
    public void Start()
    {
        if (_delivery is not null)
        {
            return;
        }
        _metrics.TransmitterStarted(Settings.Issuer, _outbox);
        _stopping = new CancellationTokenSource();
        CancellationToken stopping = _stopping.Token;
        _delivery = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await DeliverDueAsync(stopping).ConfigureAwait(false);
                    await _wakeUp.WaitAsync(Settings.Outbox.Interval, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // the next look puts right what this one left
                    _logger.LogWarning("Could not deliver from the outbox of {Issuer}: {Reason}", Settings.Issuer, SsfUris.ReasonOf(ex));
                    try
                    {
                        await Task.Delay(Settings.Outbox.Interval, stopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }, CancellationToken.None);
        _inactivityCheck = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    (TimeSpan interval, bool any) = await InactivityCheckAsync(stopping).ConfigureAwait(false);
                    await Task.Delay(interval, Settings.TimeProvider, stopping).ConfigureAwait(false);
                    if (any)
                    {
                        await ExpireInactiveStreamsAsync(stopping).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Could not look for inactive streams of {Issuer}: {Reason}", Settings.Issuer, SsfUris.ReasonOf(ex));
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Stops the delivery in the background; what waits in the outbox stays there.
    /// </summary>
    public async Task StopAsync()
    {
        Task? delivery = _delivery;
        if (delivery is null)
        {
            return;
        }
        _delivery = null;
        _stopping!.Cancel();
        await delivery.ConfigureAwait(false);
        if (_inactivityCheck is { } check)
        {
            await check.ConfigureAwait(false);
            _inactivityCheck = null;
        }
        _stopping.Dispose();
        _metrics.TransmitterStopped(Settings.Issuer);
        _stopping = null;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _streamChanges.Dispose();
        _wakeUp.Dispose();
    }

    /// <summary>
    /// Takes the lock the streams are changed under: within this instance first, then among the
    /// nodes. A lock another node holds is waited for, as long as
    /// <see cref="SsfTransmitterSettings.StreamLockTimeout"/>.
    /// </summary>
    /// <exception cref="SsfTransmitterException">503 if the lock cannot be had in time: the request is to be tried again</exception>
    private async Task LockStreamsAsync(CancellationToken cancellationToken)
    {
        await _streamChanges.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string name = SsfTransmitterLocks.StreamsOf(Settings.Issuer);
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!await _lock.TryAcquireAsync(name, _node, Settings.StreamLockLease, cancellationToken).ConfigureAwait(false))
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= Settings.StreamLockTimeout)
                {
                    throw new SsfTransmitterException(503, "The streams of the transmitter are being changed, try again", TimeSpan.FromSeconds(1));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            _streamChanges.Release();
            throw;
        }
    }

    private async Task UnlockStreamsAsync()
    {
        try
        {
            await _lock.ReleaseAsync(SsfTransmitterLocks.StreamsOf(Settings.Issuer), _node, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // the lease frees it
            _logger.LogWarning("Could not give the lock of the streams of {Issuer} back, it is free once its lease is over: {Reason}", Settings.Issuer, SsfUris.ReasonOf(ex));
        }
        finally
        {
            _streamChanges.Release();
        }
    }

    /// <summary>
    /// Tells the delivery that something was queued, so that it looks through the outbox now and
    /// not with its next interval: for an application that published in a database transaction of
    /// its own, which the transmitter does not see, once that transaction has committed.
    /// </summary>
    public void WakeUp()
    {
        try
        {
            _wakeUp.Release();
        }
        catch (SemaphoreFullException)
        {
            // a look is due already
        }
        catch (ObjectDisposedException)
        {
            // stopped
        }
    }

    // ---- stream management (SSF 1.0, section 8.1.1)

    /// <summary>
    /// Creates a stream for a receiver (SSF 1.0, section 8.1.1.1).
    /// </summary>
    /// <param name="receiver">the receiver that asks</param>
    /// <param name="body">the body of the request, read strictly</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfTransmitterException">400 for a request that cannot be read or asks for what is not offered, 409 if the receiver has its streams already</exception>
    public Task<SsfStreamConfiguration> CreateStreamAsync(string receiver, JsonElement body, CancellationToken cancellationToken = default)
    {
        return CreateStreamAsync(receiver, null, body, cancellationToken);
    }

    /// <summary>
    /// Creates a stream for a receiver that is an OAuth 2.0 client: the client is kept with the
    /// stream, for a mapper that gives every client identifiers of its own.
    /// </summary>
    public async Task<SsfStreamConfiguration> CreateStreamAsync(string receiver, string? clientId, JsonElement body, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiver);
        SsfReceiverRegistration? registration = await _registrations.FindByNameAsync(receiver, cancellationToken).ConfigureAwait(false);
        SsfStreamRequest request = Check(ParseRequest(body), registration);
        SsfEventStream created;
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if ((await _streams.ListAsync(receiver, cancellationToken).ConfigureAwait(false)).Count >= Settings.MaxStreamsPerReceiver)
            {
                throw new SsfTransmitterException(409, (Settings.MaxStreamsPerReceiver == 1) ? "The receiver has a stream already"
                    : "The receiver has " + Settings.MaxStreamsPerReceiver + " streams already");
            }
            DateTimeOffset now = Now;
            string streamId = Guid.NewGuid().ToString("N");
            // the stream is kept with what stands for the header of its pushes
            SsfSecretContext secretOf = new(Settings.Issuer, receiver, streamId);
            request = await KeepSecretAsync(secretOf, request, cancellationToken).ConfigureAwait(false);
            // enabled, so that it delivers from the start, unless the receiver is registered otherwise
            SsfEventStream stream = new(streamId, receiver, request, EventsDelivered(request, registration),
                registration?.DefaultStreamStatus ?? SsfStreamState.Enabled, null, 0, now, now, clientId);
            try
            {
                await _streams.SaveAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch when (stream.Delivery.AuthorizationHeader is not null)
            {
                // no stream, no secret
                await ForgetSecretAsync(secretOf, stream.Delivery.AuthorizationHeader).ConfigureAwait(false);
                throw;
            }
            _logger.LogInformation("Created stream {StreamId} of {Receiver}, delivered by {Method}", stream.StreamId, receiver, stream.Delivery.Method);
            created = stream;
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
        if (registration?.VerifyStreamAfterCreation ?? Settings.VerifyStreamAfterCreation)
        {
            await VerifyAfterCreationAsync(created, registration).ConfigureAwait(false);
        }
        return Configuration(created, registration);
    }

    /// <summary>
    /// Sends a verification event to a stream that was just created, without a <c>state</c> as
    /// nobody asked for it (SSF 1.0, section 8.1.4.1). It is pushed a moment later, when the
    /// receiver has the answer that tells it the stream. The stream is there whether this works
    /// or not: a failure is logged and the receiver can ask for a verification itself.
    /// </summary>
    private async Task VerifyAfterCreationAsync(SsfEventStream stream, SsfReceiverRegistration? registration)
    {
        try
        {
            bool regardless = registration?.VerificationRegardlessOfStatus ?? false;
            if (stream.Status == SsfStreamState.Disabled && !regardless)
            {
                return;
            }
            // not cancelled with the request: the stream is there, and so is its verification
            await QueueAsync(stream, registration, SsfStreamEvent.Verification(null), StreamSubject(stream), null, null, regardless, CancellationToken.None,
                Settings.VerifyStreamAfterCreationDelay).ConfigureAwait(false);
            _ = Task.Delay(Settings.VerifyStreamAfterCreationDelay, Settings.TimeProvider).ContinueWith(_ => WakeUp(), TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The verification event was not sent to the new stream {StreamId}: {Reason}", stream.StreamId, ex.GetType().Name);
        }
    }

    /// <summary>
    /// What the transmitter knows of its receivers apart from their streams: an application
    /// registers a receiver here with what it may have, while it runs as well.
    /// </summary>
    public ISsfReceiverRegistrationStore Registrations => _registrations;

    /// <summary>
    /// The streams of a receiver (SSF 1.0, section 8.1.1.2).
    /// </summary>
    public async Task<IReadOnlyList<SsfStreamConfiguration>> GetStreamsAsync(string receiver, CancellationToken cancellationToken = default)
    {
        SsfReceiverRegistration? registration = await _registrations.FindByNameAsync(receiver, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SsfEventStream> streams = await _streams.ListAsync(receiver, cancellationToken).ConfigureAwait(false);
        foreach (SsfEventStream stream in streams)
        {
            // reading all streams of a receiver names each of them
            await SeenAsync(stream, registration, cancellationToken).ConfigureAwait(false);
        }
        return streams.Select(stream => Configuration(stream, registration)).ToArray();
    }

    /// <summary>
    /// A stream of a receiver (SSF 1.0, section 8.1.1.2).
    /// </summary>
    /// <exception cref="SsfTransmitterException">404 if the receiver has no such stream</exception>
    public async Task<SsfStreamConfiguration> GetStreamAsync(string receiver, string streamId, CancellationToken cancellationToken = default)
    {
        SsfEventStream stream = await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
        return Configuration(stream, await _registrations.FindByNameAsync(stream.Receiver, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Changes what the request names of a stream (SSF 1.0, section 8.1.1.3) or, to replace it,
    /// puts the request in place of what the receiver supplied before (section 8.1.1.4).
    /// </summary>
    /// <param name="receiver">the receiver that asks</param>
    /// <param name="body">the body of the request, with the <c>stream_id</c></param>
    /// <param name="replace">whether the stream is replaced, a PUT, or updated, a PATCH</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfTransmitterException">400 for a request that cannot be read or changes what the transmitter supplies, 404 if the receiver has no such stream</exception>
    public async Task<SsfStreamConfiguration> UpdateStreamAsync(string receiver, JsonElement body, bool replace, CancellationToken cancellationToken = default)
    {
        string streamId = StreamId(body);
        SsfStreamRequest changes = ParseRequest(body);
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SsfEventStream stream = await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
            // a receiver may send back what the transmitter supplies, but it has to match (SSF 1.0,
            // sections 8.1.1.3 and 8.1.1.4)
            SsfReceiverRegistration? registration = await _registrations.FindByNameAsync(stream.Receiver, cancellationToken).ConfigureAwait(false);
            if (Configuration(stream, registration).MismatchOfTransmitterSupplied(body) is { } mismatch)
            {
                throw new SsfTransmitterException(400, mismatch + " is supplied by the transmitter and cannot be changed");
            }
            // checked as it was sent, and only then put away: a request that is refused keeps no secret
            Check(replace ? changes : stream.Request.Merge(changes), registration);
            SsfSecretContext secretOf = new(Settings.Issuer, stream.Receiver, stream.StreamId);
            changes = await KeepSecretAsync(secretOf, changes, cancellationToken).ConfigureAwait(false);
            SsfStreamRequest request = replace ? changes : stream.Request.Merge(changes);
            SsfEventStream updated = stream with { Request = request, EventsDelivered = EventsDelivered(request, registration), UpdatedAt = Now };
            string? former = stream.Delivery.AuthorizationHeader;
            string? kept = updated.Delivery.AuthorizationHeader;
            try
            {
                // what waits goes the way the stream goes now
                await _outbox.RetargetAsync(streamId, updated.Delivery.IsPush, cancellationToken).ConfigureAwait(false);
                await _streams.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            }
            catch when (kept is not null && kept != former)
            {
                // the stream stays as it was, with the secret it had
                await ForgetSecretAsync(secretOf, kept).ConfigureAwait(false);
                throw;
            }
            if (former is not null && former != kept)
            {
                // the stream has no header any more, or another one under another reference
                await ForgetSecretAsync(secretOf, former).ConfigureAwait(false);
            }
            WakeUp();
            return Configuration(updated, registration);
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes a stream of a receiver and what waits for it (SSF 1.0, section 8.1.1.5).
    /// </summary>
    /// <exception cref="SsfTransmitterException">404 if the receiver has no such stream</exception>
    public async Task DeleteStreamAsync(string receiver, string streamId, CancellationToken cancellationToken = default)
    {
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SsfEventStream stream = await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
            await _outbox.DiscardAsync(stream.StreamId, true, cancellationToken).ConfigureAwait(false);
            await _streams.DeleteAsync(stream.StreamId, cancellationToken).ConfigureAwait(false);
            // nothing follows or leaves out a subject on its behalf any more
            await _subjects.ClearAsync(stream.StreamId, cancellationToken).ConfigureAwait(false);
            if (stream.Delivery.AuthorizationHeader is { } reference)
            {
                await ForgetSecretAsync(new SsfSecretContext(Settings.Issuer, stream.Receiver, stream.StreamId), reference).ConfigureAwait(false);
            }
            lock (_lastVerification)
            {
                _lastVerification.Remove(stream.StreamId);
            }
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The status of a stream of a receiver (SSF 1.0, section 8.1.2.1).
    /// </summary>
    public async Task<SsfStreamStatus> GetStatusAsync(string receiver, string streamId, CancellationToken cancellationToken = default)
    {
        return (await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false)).ToStatus();
    }

    /// <summary>
    /// Sets the status of a stream as its receiver asks (SSF 1.0, section 8.1.2.2).
    /// </summary>
    /// <exception cref="SsfTransmitterException">400 for a status that is none of the three, 404 if the receiver has no such stream</exception>
    public async Task<SsfStreamStatus> UpdateStatusAsync(string receiver, JsonElement body, CancellationToken cancellationToken = default)
    {
        string streamId = StreamId(body);
        if (SsfStreamStates.From(Text(body, "status", required: true)) is not { } state)
        {
            throw new SsfTransmitterException(400, "status must be one of " + string.Join(", ", SsfStreamStates.Names));
        }
        string? reason = Text(body, "reason", required: false);
        await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
        return (await ChangeStatusAsync(streamId, state, reason, false, cancellationToken).ConfigureAwait(false)).ToStatus();
    }

    /// <summary>
    /// Sets the status of a stream for the application, which pauses and disables streams itself,
    /// and tells the receiver with a stream updated event (SSF 1.0, section 8.1.5), which goes out
    /// whatever the status is. A stream that has the status already is left as it is and no event
    /// is sent. See <see cref="StreamAdministration"/> for what else an application does with the
    /// streams.
    /// </summary>
    /// <exception cref="SsfTransmitterException">404 if there is no such stream</exception>
    public async Task<SsfStreamStatus> SetStreamStatusAsync(string streamId, SsfStreamState state, string? reason, CancellationToken cancellationToken = default)
    {
        return (await ChangeStatusAsync(streamId, state, reason, true, cancellationToken).ConfigureAwait(false)).ToStatus();
    }

    private async Task<SsfEventStream> ChangeStatusAsync(string streamId, SsfStreamState state, string? reason, bool tellReceiver,
            CancellationToken cancellationToken)
    {
        SsfEventStream updated;
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SsfEventStream stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false)
                ?? throw new SsfTransmitterException(404, "There is no such stream");
            if (tellReceiver && stream.Status == state)
            {
                // by the transmitter itself: nothing changes, and there is nothing to tell
                return stream;
            }
            long generation = stream.Generation;
            if (stream.Status != state)
            {
                // the outbox first, then the stream with its new status: a publisher that reads the
                // stream as it is afterwards queues for what the outbox was put right for
                if (stream.Status == SsfStreamState.Disabled || state == SsfStreamState.Disabled)
                {
                    // a disabled stream keeps nothing for later (SSF 1.0, section 8.1.2): what was
                    // queued for the stream as it was is dropped, also by whoever finds it later,
                    // which is what the generation is for
                    await _outbox.DiscardAsync(streamId, false, cancellationToken).ConfigureAwait(false);
                }
                if (state == SsfStreamState.Disabled)
                {
                    generation++;
                }
                else if (state == SsfStreamState.Paused)
                {
                    await _outbox.HoldAsync(streamId, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _outbox.ReleaseAsync(streamId, cancellationToken).ConfigureAwait(false);
                }
            }
            updated = stream with { Status = state, Reason = reason, Generation = generation, UpdatedAt = Now };
            await _streams.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            if (tellReceiver)
            {
                await QueueAsync(updated, await _registrations.FindByNameAsync(updated.Receiver, cancellationToken).ConfigureAwait(false),
                    SsfStreamEvent.Updated(state.Value(), reason), StreamSubject(updated), null, null, true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
        WakeUp();
        return updated;
    }

    /// <summary>
    /// Adds a subject to a stream (SSF 1.0, section 8.1.3.2).
    /// </summary>
    public Task AddSubjectAsync(string receiver, JsonElement body, CancellationToken cancellationToken = default)
    {
        return ChangeSubjectAsync(receiver, body, true, cancellationToken);
    }

    /// <summary>
    /// Removes a subject from a stream (SSF 1.0, section 8.1.3.3).
    /// </summary>
    public Task RemoveSubjectAsync(string receiver, JsonElement body, CancellationToken cancellationToken = default)
    {
        return ChangeSubjectAsync(receiver, body, false, cancellationToken);
    }

    private async Task ChangeSubjectAsync(string receiver, JsonElement body, bool add, CancellationToken cancellationToken)
    {
        string streamId = StreamId(body);
        if (body.Member("subject") is not { ValueKind: JsonValueKind.Object } subjectId || SsfSubject.From(subjectId) is not { IsEmpty: false } subject)
        {
            throw new SsfTransmitterException(400, "subject must be a subject identifier");
        }
        SsfEventStream stream = await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
        // back to the subject the application publishes, which is what the streams are asked for
        JsonObject? ofApplication = _subjectMapper.FromReceiver(new SsfEventMappingContext(stream, null, null, _subjectMapper), JsonObject.Create(subject.Raw)!);
        if (ofApplication is null || SsfSubject.From(ofApplication) is not { IsEmpty: false } mapped)
        {
            throw new SsfTransmitterException(404, "The subject is none of the receiver");
        }
        subject = mapped;
        // a stream that gets nothing by default follows what is added, and one that gets everything
        // leaves out what is removed: the other of the two takes the registration away
        if (add == Settings.DefaultsToNoSubjects)
        {
            await _subjects.RegisterAsync(stream.StreamId, subject, add ? SsfSubjectRegistration.Followed : SsfSubjectRegistration.Excluded, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await _subjects.UnregisterAsync(stream.StreamId, subject, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Queues a verification event for a stream as its receiver asks (SSF 1.0, section 8.1.4.2).
    /// The event follows the status of the stream: it waits for a paused stream, and a disabled
    /// one gets none, which is not counted for the interval between two requests.
    /// </summary>
    /// <exception cref="SsfTransmitterException">
    /// 404 if the receiver has no such stream, 429 with <see cref="SsfTransmitterException.RetryAfter"/>
    /// for a request before <see cref="SsfTransmitterSettings.MinVerificationInterval"/> is over
    /// </exception>
    public async Task VerifyAsync(string receiver, JsonElement body, CancellationToken cancellationToken = default)
    {
        string streamId = StreamId(body);
        string? state = Text(body, "state", required: false);
        SsfEventStream stream = await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false);
        SsfReceiverRegistration? registration = await _registrations.FindByNameAsync(stream.Receiver, cancellationToken).ConfigureAwait(false);
        // to a disabled stream only if the registration of its receiver says so
        bool regardless = registration?.VerificationRegardlessOfStatus ?? false;
        if (stream.Status == SsfStreamState.Disabled && !regardless)
        {
            return;
        }
        // of this receiver, if it is registered with one; zero is no limit
        TimeSpan interval = registration?.MinVerificationInterval ?? Settings.MinVerificationInterval;
        DateTimeOffset now = Now;
        lock (_lastVerification)
        {
            if (_lastVerification.TryGetValue(streamId, out DateTimeOffset last) && now - last < interval)
            {
                _metrics.VerificationRefused(Settings.Issuer, stream.Receiver);
                throw new SsfTransmitterException(429, "A verification may be asked for every " + (int)interval.TotalSeconds
                    + " seconds", interval - (now - last));
            }
            _lastVerification[streamId] = now;
        }
        await QueueAsync(stream, registration, SsfStreamEvent.Verification(state), StreamSubject(stream), null, null, regardless, cancellationToken)
            .ConfigureAwait(false);
        _metrics.VerificationRequested(Settings.Issuer, stream.Receiver);
        WakeUp();
        if (_verificationListener is { } listener)
        {
            try
            {
                await listener.VerificationRequestedAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // the event of the receiver is queued: what the application does about the
                // request is its own. By its type, as what it throws are its words
                _logger.LogWarning("The listener failed on the verification request for stream {StreamId}: {Reason}", stream.StreamId, ex.GetType().FullName);
            }
        }
    }

    /// <summary>
    /// Puts the <c>Authorization</c> header a request names away and returns the request with what
    /// stands for it, see <see cref="ISsfSecretStore"/>; the request as it is if it names none.
    /// </summary>
    /// <exception cref="SsfTransmitterException">503 if the secret cannot be kept: the request of the receiver is refused</exception>
    private async Task<SsfStreamRequest> KeepSecretAsync(SsfSecretContext context, SsfStreamRequest request, CancellationToken cancellationToken)
    {
        if (request.Delivery?.AuthorizationHeader is not { } header)
        {
            return request;
        }
        string reference;
        try
        {
            reference = await _secrets.StoreAsync(context, header, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // neither the header nor what the store said about it
            _logger.LogWarning("Could not keep the header of the pushes of stream {StreamId}: {Reason}", context.StreamId, ex.GetType().Name);
            throw new SsfTransmitterException(503, "The authorization_header of the stream could not be kept, try again", TimeSpan.FromSeconds(1));
        }
        SsfStreamRequest.Builder kept = SsfStreamRequest.CreateBuilder().Delivery(request.Delivery.WithAuthorizationHeader(reference))
            .EventsRequested(request.EventsRequested).Description(request.Description);
        foreach ((string name, JsonElement value) in request.AdditionalProperties)
        {
            kept.Property(name, value);
        }
        return kept.Build();
    }

    private async Task ForgetSecretAsync(SsfSecretContext context, string reference)
    {
        try
        {
            await _secrets.DeleteAsync(context, reference, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not delete the header of the pushes of stream {StreamId} where it is kept: {Reason}", context.StreamId, ex.GetType().Name);
        }
    }

    private async Task<SsfEventStream> StreamOfAsync(string receiver, string streamId, CancellationToken cancellationToken)
    {
        SsfEventStream? stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false);
        // a stream of another receiver is none: not even that it exists is told
        if (stream is null || stream.Receiver != receiver)
        {
            throw new SsfTransmitterException(404, "There is no such stream");
        }
        await SeenAsync(stream, await _registrations.FindByNameAsync(receiver, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return stream;
    }

    private static SsfStreamRequest ParseRequest(JsonElement body)
    {
        try
        {
            return SsfStreamRequest.Parse(body);
        }
        catch (SsfStreamRequestException ex)
        {
            throw new SsfTransmitterException(400, ex.Message);
        }
    }

    /// <summary>
    /// Refuses a request for a delivery the transmitter does not offer, or to where it may not push.
    /// </summary>
    /// <summary>
    /// Refuses a request for what the transmitter does not offer, or not to this receiver.
    /// </summary>
    private SsfStreamRequest Check(SsfStreamRequest request, SsfReceiverRegistration? registration)
    {
        SsfStreamDelivery delivery = request.Delivery ?? SsfStreamDelivery.Poll();
        IReadOnlyCollection<SsfDeliveryMethod> offered = registration?.DeliveryMethodsOutOf(Settings.DeliveryMethods) ?? Settings.DeliveryMethods;
        // by the names of SSF 1.0; the names of the drafts are for receivers of the drafts
        if (delivery.DeliveryMethod is not { } method || !offered.Contains(method) || (delivery.HasLegacyMethod && !SpeaksLegacyProfile(registration)))
        {
            throw new SsfTransmitterException(400, "delivery.method must be one of " + string.Join(", ", offered.Order().Select(one => one.Uri())));
        }
        if (method == SsfDeliveryMethod.Push && !Settings.MayPushTo(delivery.EndpointUrl))
        {
            // RFC 8935, section 5.1: TLS, unless the URL is named for development
            throw new SsfTransmitterException(400, "delivery.endpoint_url must be an https URL");
        }
        if (method == SsfDeliveryMethod.Push && registration?.AllowsPushEndpoint(delivery.EndpointUrl!) == false)
        {
            // the receiver chooses the URL and the transmitter calls it: only where it was agreed
            throw new SsfTransmitterException(400, "delivery.endpoint_url is not one the transmitter pushes the SETs of this receiver to");
        }
        return request;
    }

    /// <summary>
    /// The event types the transmitter supports that this receiver may get.
    /// </summary>
    private IReadOnlyList<string> EventsFor(SsfReceiverRegistration? registration)
    {
        return registration?.EventsOutOf(EventsSupported) ?? EventsSupported;
    }

    private string[] EventsDelivered(SsfStreamRequest request, SsfReceiverRegistration? registration)
    {
        IReadOnlyList<string> supported = EventsFor(registration);
        return (request.EventsRequested is { } requested) ? requested.Where(supported.Contains).ToArray() : [.. supported];
    }

    /// <summary>
    /// The <c>aud</c> of the streams and the SETs of a receiver: its own if it is registered with
    /// one, else what the transmitter gives every receiver.
    /// </summary>
    private IReadOnlyList<string> AudienceOf(string receiver, SsfReceiverRegistration? registration)
    {
        return (registration is { Audience.Count: > 0 }) ? registration.Audience : Settings.Audience(receiver);
    }

    private SsfStreamConfiguration Configuration(SsfEventStream stream, SsfReceiverRegistration? registration)
    {
        // the poll endpoint is the transmitter's to say
        SsfStreamDelivery delivery = stream.Delivery.IsPoll ? stream.Delivery.WithEndpointUrl(Endpoint("/poll/" + stream.StreamId)) : stream.Delivery;
        return SsfStreamConfiguration.CreateBuilder(stream.Request)
            .StreamId(stream.StreamId)
            .Issuer(Settings.Issuer)
            .Audience(AudienceOf(stream.Receiver, registration))
            .EventsSupported(EventsFor(registration))
            .EventsDelivered(stream.EventsDelivered)
            .Delivery(delivery)
            .MinVerificationInterval(registration?.MinVerificationInterval ?? Settings.MinVerificationInterval)
            .InactivityTimeout(InactivityTimeoutOf(registration))
            .Build();
    }

    private static string StreamId(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new SsfTransmitterException(400, "The request must be a JSON object");
        }
        return Text(body, "stream_id", required: true)!;
    }

    private static string? Text(JsonElement body, string name, bool required)
    {
        JsonElement? member = body.Member(name);
        if (member is null or { ValueKind: JsonValueKind.Null })
        {
            return required ? throw new SsfTransmitterException(400, name + " is required") : null;
        }
        if (member.Value.ValueKind != JsonValueKind.String || (required && string.IsNullOrWhiteSpace(member.Value.GetString())))
        {
            throw new SsfTransmitterException(400, name + " must be a string");
        }
        return member.Value.GetString();
    }

    /// <summary>
    /// The subject of an event about a stream: the stream (SSF 1.0, section 8.1.4.1).
    /// </summary>
    private static SsfSubject StreamSubject(SsfEventStream stream)
    {
        return SsfSubject.ForOpaque(stream.StreamId);
    }

    // ---- publishing

    /// <summary>
    /// Publishes an event about a subject: a signed SET is queued for every stream that delivers
    /// the event type and has the subject, and pushed or handed to a poll from there. A paused
    /// stream holds it, a disabled one gets none (SSF 1.0, section 8.1.2).
    /// <para>
    /// Inside a <see cref="TransactionScope"/> the SETs are queued with the transaction of the
    /// application: they go out after its commit, not before, and not at all after a rollback.
    /// What is to follow the commit, the look at the streams and the push, is picked up by the
    /// next look through the outbox should it fail.
    /// </para>
    /// </summary>
    /// <param name="ssfEvent">the event</param>
    /// <param name="subject">whom or what it is about, the <c>sub_id</c> of the SETs</param>
    /// <param name="publication">the <c>txn</c> and the idempotency key, if any</param>
    /// <param name="cancellationToken">cancels the publication</param>
    /// <returns>the number of streams a SET was queued for</returns>
    /// <exception cref="ArgumentException">if the transmitter does not support the event type, or the subject is empty</exception>
    public async Task<int> PublishAsync(ISsfEvent ssfEvent, SsfSubject subject, SsfPublication? publication = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ssfEvent);
        ArgumentNullException.ThrowIfNull(subject);
        if (!EventsSupported.Contains(ssfEvent.EventType))
        {
            throw new ArgumentException("The transmitter does not support the event type " + ssfEvent.EventType, nameof(ssfEvent));
        }
        if (subject.IsEmpty)
        {
            throw new ArgumentException("An event needs a subject", nameof(subject));
        }
        using Activity? publishing = Tag(SsfTransmitterTracing.Source.StartActivity(SsfTransmitterTracing.Publish), ssfEvent.EventType, null, null);
        try
        {
            return await PublishToStreamsAsync(ssfEvent, subject, publication, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failed(publishing, ex))
        {
            throw;
        }
    }

    /// <summary>
    /// Tags an activity with what it is about, the way the Java library names it.
    /// </summary>
    private Activity? Tag(Activity? activity, string eventType, SsfEventStream? stream, string? jti)
    {
        if (activity is null)
        {
            return null;
        }
        activity.SetTag("event", SsfEventTypes.AliasOf(eventType));
        activity.SetTag("issuer", Settings.Issuer);
        if (stream is not null)
        {
            activity.SetTag("receiver", stream.Receiver);
            activity.SetTag("stream", stream.StreamId);
        }
        if (jti is not null)
        {
            activity.SetTag("jti", jti);
        }
        return activity;
    }

    /// <summary>
    /// Marks an activity as failed, with the kind of the error and not its message, which may
    /// say more than a trace is to keep. Never handles the exception.
    /// </summary>
    private static bool Failed(Activity? activity, Exception ex)
    {
        activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        return false;
    }

    private async Task<int> PublishToStreamsAsync(ISsfEvent ssfEvent, SsfSubject subject, SsfPublication? publication, CancellationToken cancellationToken)
    {
        // the events of one occurrence have one txn (RFC 8417, section 2.2)
        string txn = publication?.Txn ?? Guid.NewGuid().ToString("N");
        List<(string StreamId, string Jti)> queued = [];
        // SSF 1.0, section 7.1: a stream gets the events of the subjects it follows, or of all but
        // the ones its receiver removed; either is found from the subject, in one look-up
        List<SsfSubject> matching = [.. SsfSubjects.Matching(subject), .. _subjectMatcher.StandingFor(subject) ?? []];
        IReadOnlySet<string> registered = await _subjects.FindStreamsAsync(matching,
            Settings.DefaultsToNoSubjects ? SsfSubjectRegistration.Followed : SsfSubjectRegistration.Excluded, cancellationToken).ConfigureAwait(false);
        // what each receiver is registered with, read once for the event
        Dictionary<string, SsfReceiverRegistration> registrations = (await _registrations.ListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(registration => registration.Name, StringComparer.Ordinal);
        foreach (SsfEventStream stream in await _streams.ListAsync(null, cancellationToken).ConfigureAwait(false))
        {
            SsfReceiverRegistration? registration = registrations.GetValueOrDefault(stream.Receiver);
            SsfSuppressReason? suppressed = null;
            if (stream.Status == SsfStreamState.Disabled)
            {
                suppressed = SsfSuppressReason.StreamDisabled;
            }
            else if (!stream.Delivers(ssfEvent.EventType) || registration?.Events?.Contains(ssfEvent.EventType) == false)
            {
                // an event type the receiver may no longer get is not delivered to a stream that still names it
                suppressed = SsfSuppressReason.EventNotRequested;
            }
            else if (registered.Contains(stream.StreamId) != Settings.DefaultsToNoSubjects)
            {
                suppressed = SsfSuppressReason.Subject;
            }
            if (suppressed is { } reason)
            {
                _metrics.EventSuppressed(Settings.Issuer, stream.Receiver, reason);
                continue;
            }
            if (await QueueAsync(stream, registration, ssfEvent, subject, txn, publication?.IdempotencyKey, false, cancellationToken).ConfigureAwait(false) is { } jti)
            {
                queued.Add((stream.StreamId, jti));
            }
        }
        if (queued.Count > 0)
        {
            AfterCommit(async () =>
            {
                // the stream may have changed since the publisher read it: the SET is put right
                // against the stream as it is now, which reads what is committed. That SET alone:
                // what else waits for the stream was put right by whoever queued it
                foreach ((string streamId, string jti) in queued)
                {
                    await ReconcileQueuedAsync(streamId, jti, CancellationToken.None).ConfigureAwait(false);
                }
                WakeUp();
            });
        }
        return queued.Count;
    }

    /// <summary>
    /// Signs a SET for a stream and queues it, with the generation of the stream as it was read.
    /// </summary>
    /// <returns>the <c>jti</c> of the SET that was queued; <see langword="null"/> if none was, as for a SET the stream has under its idempotency key</returns>
    private async Task<string?> QueueAsync(SsfEventStream stream, SsfReceiverRegistration? registration, ISsfEvent ssfEvent, SsfSubject subject, string? txn, string? idempotencyKey,
            bool aboutStream, CancellationToken cancellationToken, TimeSpan delay = default)
    {
        // the same event under the same key is the same SET for a stream, however often it is published
        string jti = (idempotencyKey is null) ? Guid.NewGuid().ToString("N")
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stream.StreamId + "\n" + ssfEvent.EventType + "\n" + idempotencyKey)));
        // what a push of the SET is linked to this moment by, see SsfTransmitterTracing
        using Activity? queueing = Tag(SsfTransmitterTracing.Source.StartActivity(SsfTransmitterTracing.Enqueue, ActivityKind.Producer), ssfEvent.EventType, stream, jti);
        try
        {
            string outcome = await QueueAsync(stream, registration, ssfEvent, subject, txn, idempotencyKey, aboutStream, jti, SsfTraceContext.Of(queueing), delay,
                cancellationToken).ConfigureAwait(false);
            queueing?.SetTag("outcome", outcome);
            return (outcome == Queued) ? jti : null;
        }
        catch (Exception ex) when (Failed(queueing, ex))
        {
            throw;
        }
    }

    /// <summary>
    /// The subject of an event of the legacy profile: the members of a complex subject side by
    /// side, and a simple subject as the <c>user</c>.
    /// </summary>
    private static JsonObject SseSubject(JsonObject subjectId)
    {
        JsonObject subject = [];
        if (subjectId["format"] is JsonValue format && format.TryGetValue(out string? name) && name == "complex")
        {
            foreach ((string member, JsonNode? value) in subjectId)
            {
                if (member != "format")
                {
                    subject[member] = value?.DeepClone();
                }
            }
            return subject;
        }
        subject["user"] = subjectId;
        return subject;
    }

    private const string Queued = "queued";

    private const string Duplicate = "duplicate";

    private const string Suppressed = "suppressed";

    /// <returns><see cref="Queued"/>, <see cref="Duplicate"/> or <see cref="Suppressed"/></returns>
    private async Task<string> QueueAsync(SsfEventStream stream, SsfReceiverRegistration? registration, ISsfEvent ssfEvent, SsfSubject subject, string? txn, string? idempotencyKey,
            bool aboutStream, string jti, SsfTraceContext? trace, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (idempotencyKey is not null && await _outbox.ContainsAsync(stream.StreamId, jti, cancellationToken).ConfigureAwait(false))
        {
            // not signed again
            _metrics.EventSuppressed(Settings.Issuer, stream.Receiver, SsfSuppressReason.Duplicate);
            return Duplicate;
        }
        DateTimeOffset now = Now;
        JsonObject claims = new()
        {
            ["iss"] = Settings.Issuer,
            ["jti"] = jti,
            ["iat"] = now.ToUnixTimeSeconds(),
        };
        JsonArray audience = [];
        foreach (string one in AudienceOf(stream.Receiver, registration))
        {
            audience.Add((JsonNode)one);
        }
        claims["aud"] = audience;
        // a receiver of the drafts gets a SET of the shape it knows: no sub_id and no txn, which
        // the drafts did not have, and the subject in the event
        bool sse = SpeaksLegacyProfile(registration);
        if (!sse)
        {
            // SSF 1.0, section 4.1.9 asks for a txn. The SETs of one publication share theirs; an
            // event about a stream, a verification for instance, is a transaction of its own
            claims["txn"] = txn ?? Guid.NewGuid().ToString("N");
        }
        JsonObject? subjectId = JsonObject.Create(subject.Raw);
        JsonObject? payload = JsonObject.Create(ssfEvent.Payload) ?? [];
        if (ssfEvent is not SsfStreamEvent)
        {
            // as this receiver knows the subject, and what the event says for it; the events about
            // a stream itself, whose subject is the stream, are not mapped
            SsfEventMappingContext context = new(stream, ssfEvent.EventType, subject, _subjectMapper);
            subjectId = _subjectMapper.ToReceiver(context, subject);
            if (subjectId is null || subjectId.Count == 0)
            {
                // the receiver is not to hear about this subject
                _metrics.EventSuppressed(Settings.Issuer, stream.Receiver, SsfSuppressReason.Subject);
                return Suppressed;
            }
            payload = _eventMapper.ToReceiver(context, payload);
            if (payload is null)
            {
                _metrics.EventSuppressed(Settings.Issuer, stream.Receiver, SsfSuppressReason.Subject);
                return Suppressed;
            }
        }
        subjectId ??= [];
        subjectId = (JsonObject)((subjectId.Parent is null) ? subjectId : subjectId.DeepClone());
        payload = (JsonObject)((payload.Parent is null) ? payload : payload.DeepClone());
        if (sse)
        {
            payload["subject"] = SseSubject(subjectId);
        }
        else
        {
            claims["sub_id"] = subjectId;
        }
        claims["events"] = new JsonObject { [ssfEvent.EventType] = payload };
        // what is built is read back the way a receiver reads it
        SsfEventToken.Parse(SsfJson.ToElement(claims));
        SsfOutboxStatus status = (!aboutStream && stream.Status == SsfStreamState.Paused) ? SsfOutboxStatus.Held : SsfOutboxStatus.Pending;
        if (!await _outbox.AddAsync(new SsfOutboxEntry(stream.StreamId, jti, _signer.Sign(claims), ssfEvent.EventType, aboutStream, stream.Generation,
            status, 0, now + delay, null, now, null, stream.Delivery.IsPush, trace), cancellationToken).ConfigureAwait(false))
        {
            // another node queued it in between
            _metrics.EventSuppressed(Settings.Issuer, stream.Receiver, SsfSuppressReason.Duplicate);
            return Duplicate;
        }
        _metrics.EventQueued(Settings.Issuer, stream.Receiver, stream.Delivery.IsPush, ssfEvent.EventType);
        return Queued;
    }

    /// <summary>
    /// Runs a task once the transaction of the caller has committed, at once without one, and not
    /// at all after a rollback. A task that fails is logged: the next look through the outbox does
    /// what it was to do.
    /// </summary>
    private void AfterCommit(Func<Task> task)
    {
        async Task RunAsync()
        {
            try
            {
                await task().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not look at the streams of {Issuer} after publishing, the outbox is put right with its next look: {Reason}",
                    Settings.Issuer, SsfUris.ReasonOf(ex));
            }
        }
        Transaction? transaction = Transaction.Current;
        if (transaction is null)
        {
            _ = RunAsync();
            return;
        }
        transaction.TransactionCompleted += (_, completed) =>
        {
            if (completed.Transaction?.TransactionInformation.Status == TransactionStatus.Committed)
            {
                _ = Task.Run(RunAsync);
            }
        };
    }

    /// <summary>
    /// Puts a SET that was just queued right against its stream as it is now, which may be another
    /// than the one its publisher read: dropped if the stream was disabled or is gone, held if it
    /// was paused, and what waits for the stream is pushed or polled as the stream says. It reads
    /// that one SET, however much waits for the stream.
    /// </summary>
    private async Task ReconcileQueuedAsync(string streamId, string jti, CancellationToken cancellationToken)
    {
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SsfEventStream? stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                await _outbox.DiscardAsync(streamId, true, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (await _outbox.FindAsync(streamId, jti, cancellationToken).ConfigureAwait(false) is not
                { IsSet: true, Status: SsfOutboxStatus.Pending or SsfOutboxStatus.Held } entry)
            {
                // settled or dropped already
                return;
            }
            if (IsOutdated(entry, stream))
            {
                await _outbox.RemoveAsync(streamId, jti, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (entry.Pushed != stream.Delivery.IsPush)
            {
                // queued by a publisher that read the stream before its delivery was changed
                await _outbox.RetargetAsync(streamId, stream.Delivery.IsPush, cancellationToken).ConfigureAwait(false);
            }
            if (stream.Status == SsfStreamState.Paused && entry.Status == SsfOutboxStatus.Pending && !entry.AboutStream)
            {
                await _outbox.HoldAsync(streamId, cancellationToken).ConfigureAwait(false);
            }
            else if (stream.Status == SsfStreamState.Enabled && entry.Status == SsfOutboxStatus.Held)
            {
                await _outbox.ReleaseAsync(streamId, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Puts what waits for a stream right against the stream as it is: drops SETs of an earlier
    /// generation and those of a stream that is disabled or gone, holds for a paused stream and
    /// releases for an enabled one.
    /// </summary>
    private async Task ReconcileAsync(string streamId, CancellationToken cancellationToken)
    {
        await LockStreamsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SsfEventStream? stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                await _outbox.DiscardAsync(streamId, true, cancellationToken).ConfigureAwait(false);
                return;
            }
            bool pushed = stream.Delivery.IsPush;
            bool retarget = false;
            foreach (SsfOutboxEntry entry in await _outbox.WaitingAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false))
            {
                if (IsOutdated(entry, stream))
                {
                    await _outbox.RemoveAsync(streamId, entry.Jti, cancellationToken).ConfigureAwait(false);
                }
                else if (entry.Pushed != pushed)
                {
                    // queued by a publisher that read the stream before its delivery was changed
                    retarget = true;
                }
            }
            if (retarget)
            {
                await _outbox.RetargetAsync(streamId, pushed, cancellationToken).ConfigureAwait(false);
            }
            if (stream.Status == SsfStreamState.Paused)
            {
                await _outbox.HoldAsync(streamId, cancellationToken).ConfigureAwait(false);
            }
            else if (stream.Status == SsfStreamState.Enabled)
            {
                await _outbox.ReleaseAsync(streamId, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await UnlockStreamsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a SET that waits is not to be delivered any more: it was queued for the stream as
    /// it was before it was disabled, or the stream is disabled now. The events about the stream
    /// go out whatever the status is.
    /// </summary>
    private static bool IsOutdated(SsfOutboxEntry entry, SsfEventStream stream)
    {
        return !entry.AboutStream && (entry.Generation < stream.Generation || stream.Status == SsfStreamState.Disabled);
    }

    // ---- delivery

    /// <summary>
    /// Looks through the outbox once: releases what is held for a stream that was enabled, pushes
    /// what is due, gives up what waited too long, and removes what was settled long enough ago. <see cref="Start"/> does this in the background.
    /// </summary>
    /// <returns>the number of SETs that were pushed and taken</returns>
    public async Task<int> DeliverDueAsync(CancellationToken cancellationToken = default)
    {
        _outboxListener.OnTickStart();
        Look look = new();
        long began = Settings.TimeProvider.GetTimestamp();
        bool failed = true;
        try
        {
            int delivered = await DeliverDueAsync(look, cancellationToken).ConfigureAwait(false);
            failed = false;
            return delivered;
        }
        finally
        {
            int settled = look.Delivered + look.Retried + look.DeadLettered;
            _outboxListener.OnTickEnd(new SsfOutboxTickSummary(look.Claimed, look.Delivered, look.Retried, look.DeadLettered,
                Math.Max(0, look.Claimed - settled), look.Expired, Settings.TimeProvider.GetElapsedTime(began), failed));
        }
    }

    /// <summary>
    /// What one look through the outbox counts, for its summary.
    /// </summary>
    private sealed class Look
    {
        internal int Claimed;

        internal int Delivered;

        internal int Retried;

        internal int DeadLettered;

        internal int Expired;
    }

    private async Task<int> DeliverDueAsync(Look look, CancellationToken cancellationToken)
    {
        // the streams something is held for: nothing stays held for a stream that was enabled while
        // a publisher queued for it as it was. What is pending for a stream that does not take it
        // is put right when it turns up, see DeliverAsync
        foreach (string streamId in await _outbox.HeldStreamsAsync(cancellationToken).ConfigureAwait(false))
        {
            await ReconcileAsync(streamId, cancellationToken).ConfigureAwait(false);
        }
        SsfOutboxSettings outbox = Settings.Outbox;
        long started = Settings.TimeProvider.GetTimestamp();
        // of every stream the oldest SET that is due, and the next one of a stream once the one
        // before it was pushed: the SETs of one stream one after another, in the order they were
        // queued, and with one node at a time; those of different streams at the same time, as
        // many as the settings say, so that a receiver that is slow does not hold up the others
        int delivered = 0;
        bool first = true;
        int remaining = outbox.BatchSize;
        int concurrency = Math.Max(1, outbox.DeliveryConcurrency);
        bool OverBudget() => !first && outbox.TickBudget is { } budget && Settings.TimeProvider.GetElapsedTime(started) >= budget;
        // the streams a push failed for: a receiver that is down is tried once in a look, not
        // once for every SET, and what was queued after a SET does not go out before it
        HashSet<string> tried = new(StringComparer.Ordinal);
        // the streams this look holds a SET of, which the store is not asked for another of
        HashSet<string> held = new(StringComparer.Ordinal);
        Queue<SsfOutboxEntry> ready = new();
        // each with its entry: a task alone does not tell, as the runtime hands out one and the
        // same task for every call that ended at once with the same outcome
        List<Task<(SsfOutboxEntry Entry, Delivery Outcome)>> running = [];
        async Task<(SsfOutboxEntry Entry, Delivery Outcome)> PushAsync(SsfOutboxEntry entry)
        {
            return (entry, await DeliverAsync(entry, look, cancellationToken).ConfigureAwait(false));
        }
        bool lookAgain = true;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (ready.Count > 0 && running.Count < concurrency)
                {
                    SsfOutboxEntry next = ready.Dequeue();
                    if (OverBudget())
                    {
                        // nobody's again, as it was: tried with the next look
                        await _outbox.UpdateAsync(next, cancellationToken).ConfigureAwait(false);
                        held.Remove(next.StreamId);
                        tried.Add(next.StreamId);
                        continue;
                    }
                    // the first SET is delivered whatever the budget, so that every look gets somewhere
                    first = false;
                    running.Add(PushAsync(next));
                }
                if (ready.Count == 0 && lookAgain && remaining > 0 && tried.Count < MaxTriedStreams && !OverBudget())
                {
                    lookAgain = false;
                    IReadOnlyList<SsfOutboxEntry> heads = await _outbox.DueAsync(Now, remaining, [.. tried, .. held], cancellationToken).ConfigureAwait(false);
                    remaining -= heads.Count;
                    look.Claimed += heads.Count;
                    foreach (SsfOutboxEntry head in heads)
                    {
                        held.Add(head.StreamId);
                        ready.Enqueue(head);
                    }
                    if (heads.Count > 0)
                    {
                        continue;
                    }
                }
                if (running.Count == 0)
                {
                    break;
                }
                Task<(SsfOutboxEntry Entry, Delivery Outcome)> done = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(done);
                (SsfOutboxEntry entry, Delivery outcome) = await done.ConfigureAwait(false);
                held.Remove(entry.StreamId);
                if (outcome == Delivery.Delivered)
                {
                    delivered++;
                }
                else if (outcome is Delivery.Failed or Delivery.Left)
                {
                    tried.Add(entry.StreamId);
                }
                // the next SET of that stream may be due now
                lookAgain = true;
            }
        }
        finally
        {
            // a look that ends with an error leaves no push behind that still runs
            if (running.Count > 0)
            {
                await Task.WhenAll(running.Select(async task =>
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // the first error is the one that is thrown
                    }
                })).ConfigureAwait(false);
            }
        }
        DateTimeOffset now = Now;
        // the SETs that are pushed and the ones that wait for a poll, each kind by itself
        foreach (string kind in new[] { SsfOutboxKinds.Push, SsfOutboxKinds.Poll })
        {
            if (outbox.PendingMaxAge is { } maxAge)
            {
                IReadOnlyList<SsfOutboxEntry> expired = await _outbox.GiveUpWaitingAsync(kind, now - maxAge, now,
                    "Waited longer than " + maxAge + " for its receiver", cancellationToken).ConfigureAwait(false);
                look.Expired += expired.Count;
                foreach (SsfOutboxEntry dead in expired)
                {
                    _outboxListener.OnDeadLetter(dead, SsfOutboxDeadLetterCause.PendingMaxAge, dead.LastError);
                }
                if (expired.Count > 0)
                {
                    _logger.LogWarning("Gave up {Count} SET(s) of {Issuer} that waited longer than {MaxAge} for their receiver", expired.Count, Settings.Issuer, maxAge);
                }
            }
            await _outbox.PurgeAsync(kind, now - outbox.DeliveredRetention, now - outbox.DeadLetterRetention, cancellationToken).ConfigureAwait(false);
        }
        return delivered;
    }

    /// <summary>
    /// How many streams one look through the outbox gives up on before it ends: each is named to
    /// the store with the next round.
    /// </summary>
    private const int MaxTriedStreams = 500;

    private enum Delivery
    {
        /// <summary>pushed and taken</summary>
        Delivered,

        /// <summary>nothing more to do for it in this look: dropped, given up, or not for a push</summary>
        Settled,

        /// <summary>the push failed and is tried again later</summary>
        Failed,

        /// <summary>left as it was, pending and due: nothing more of its stream in this look</summary>
        Left,
    }

    /// <summary>
    /// Pushes one SET that is due and records what became of it.
    /// </summary>
    private async Task<Delivery> DeliverAsync(SsfOutboxEntry entry, Look look, CancellationToken cancellationToken)
    {
        SsfEventStream? stream = await _streams.FindAsync(entry.StreamId, cancellationToken).ConfigureAwait(false);
        if (stream is null || IsOutdated(entry, stream))
        {
            // of a stream as it was before it was disabled: dropped whenever it turns up
            await _outbox.RemoveAsync(entry.StreamId, entry.Jti, cancellationToken).ConfigureAwait(false);
            if (stream is not null && entry.Pushed)
            {
                _metrics.Pushed(Settings.Issuer, stream.Receiver, SsfPushMetricOutcome.Orphaned, TimeSpan.Zero);
            }
            return Delivery.Settled;
        }
        if (!stream.Delivery.IsPush)
        {
            // queued by a publisher that read the stream before it was polled: not given up, as it
            // is one of the stream still. Nobody's again, and handed over with what else waits
            // for the stream, under the lock streams are changed under and for the stream as it
            // is then, which may be pushed to again by now
            await _outbox.UpdateAsync(entry, cancellationToken).ConfigureAwait(false);
            try
            {
                await ReconcileAsync(entry.StreamId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // a store that is away for a moment, or a lock that is not to be had: that is no
                // attempt to push, so none is counted, and the SET is looked at again with the
                // next look. The other streams of this look go on
                _logger.LogWarning("Could not hand a SET of stream {StreamId} over to the poll, it is looked at again: {Reason}", entry.StreamId, SsfUris.ReasonOf(ex));
                return Delivery.Left;
            }
            return Delivery.Settled;
        }
        if (!entry.AboutStream && stream.Status == SsfStreamState.Paused)
        {
            // queued by a publisher that read the stream before it was paused: held with what
            // else waits for it, until the stream is enabled
            await _outbox.UpdateAsync(entry with { Status = SsfOutboxStatus.Held }, cancellationToken).ConfigureAwait(false);
            await _outbox.HoldAsync(entry.StreamId, cancellationToken).ConfigureAwait(false);
            return Delivery.Settled;
        }
        if (_pusher is null)
        {
            // nobody pushes: nobody's again, as it was
            await _outbox.UpdateAsync(entry, cancellationToken).ConfigureAwait(false);
            return Delivery.Left;
        }
        // with the queueing of the SET as its parent, whichever node queued it and however long ago
        ActivityContext queuedIn = default;
        _ = entry.Trace?.TryParse(out queuedIn);
        using Activity? delivering = Tag(SsfTransmitterTracing.Source.StartActivity(SsfTransmitterTracing.Deliver, ActivityKind.Consumer, queuedIn),
            entry.EventType, stream, entry.Jti);
        SsfPushResult result;
        long started = Settings.TimeProvider.GetTimestamp();
        // asked again before every push: the setting, or the stream, may have changed
        if (!Settings.MayPushTo(stream.Delivery.EndpointUrl))
        {
            result = new SsfPushResult(SsfPushOutcome.Failed, "The transmitter may not push to the endpoint of the stream", null);
        }
        else
        {
            string? header = null;
            bool resolved = true;
            if (stream.Delivery.AuthorizationHeader is { } reference)
            {
                // asked for right before the push, and for nothing else
                try
                {
                    header = await _secrets.ResolveAsync(new SsfSecretContext(Settings.Issuer, stream.Receiver, stream.StreamId), reference, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Could not get the header of the pushes of stream {StreamId}: {Reason}", stream.StreamId, ex.GetType().Name);
                    resolved = false;
                }
            }
            // a push whose header cannot be had is tried again, and never sent without it
            result = resolved
                ? await SendAsync(_pusher, stream, header, entry, cancellationToken).ConfigureAwait(false)
                : new SsfPushResult(SsfPushOutcome.Failed, "The Authorization header of the stream could not be had from where it is kept", null);
        }
        TimeSpan took = Settings.TimeProvider.GetElapsedTime(started);
        DateTimeOffset now = Now;
        int attempts = entry.Attempts + 1;
        IReadOnlyList<TimeSpan> backoff = Settings.Outbox.Backoff;
        SsfOutboxEntry settled;
        Delivery outcome = Delivery.Failed;
        if (result.Outcome == SsfPushOutcome.Delivered)
        {
            outcome = Delivery.Delivered;
            settled = entry with { Status = SsfOutboxStatus.Delivered, Attempts = attempts, LastError = null, SettledAt = now };
            _metrics.Pushed(Settings.Issuer, stream.Receiver, SsfPushMetricOutcome.Delivered, took);
        }
        else if (result.Outcome == SsfPushOutcome.Rejected)
        {
            // the receiver has the SET and refuses it: the same SET would be refused again
            settled = entry with
            {
                Status = SsfOutboxStatus.Dead,
                Attempts = attempts,
                LastError = result.Error,
                SettledAt = now,
                DeadLetterCause = SsfOutboxDeadLetterCause.Handler,
            };
            _logger.LogWarning("SET {Jti} of stream {StreamId} is not sent again: {Reason}", entry.Jti, entry.StreamId, result.Error);
            _metrics.Pushed(Settings.Issuer, stream.Receiver, SsfPushMetricOutcome.Refused, took);
            _metrics.DeadLettered(Settings.Issuer, stream.Receiver, true, "refused");
            outcome = Delivery.Settled;
        }
        else if (attempts > backoff.Count)
        {
            // one attempt more than there are delays, so that the last delay is waited as well
            settled = entry with
            {
                Status = SsfOutboxStatus.Dead,
                Attempts = attempts,
                LastError = result.Error,
                SettledAt = now,
                DeadLetterCause = SsfOutboxDeadLetterCause.AttemptsExhausted,
            };
            _logger.LogWarning("Gave up SET {Jti} of stream {StreamId} after {Attempts} attempts: {Reason}", entry.Jti, entry.StreamId, attempts, result.Error);
            _metrics.Pushed(Settings.Issuer, stream.Receiver, SsfPushMetricOutcome.Retry, took);
            _metrics.DeadLettered(Settings.Issuer, stream.Receiver, true, "attempts");
        }
        else
        {
            TimeSpan wait = backoff[attempts - 1];
            if (result.RetryAfter is { } retryAfter && retryAfter > wait)
            {
                // a receiver that says when to come back is waited for
                wait = (retryAfter < Settings.Outbox.MaxRetryAfter) ? retryAfter : Settings.Outbox.MaxRetryAfter;
            }
            settled = entry with { Attempts = attempts, LastError = result.Error, NextAttemptAt = now + wait };
            _metrics.Pushed(Settings.Issuer, stream.Receiver, SsfPushMetricOutcome.Retry, took);
        }
        delivering?.SetTag("outcome", (settled.Status == SsfOutboxStatus.Delivered) ? "delivered"
            : (result.Outcome == SsfPushOutcome.Rejected) ? "refused" : (settled.Status == SsfOutboxStatus.Dead) ? "dead" : "retry");
        if (settled.Status != SsfOutboxStatus.Delivered)
        {
            // why is with the entry in the outbox, and not for a trace to keep
            delivering?.SetStatus(ActivityStatusCode.Error);
        }
        if (!await _outbox.UpdateAsync(settled, cancellationToken).ConfigureAwait(false))
        {
            // the push took longer than the claim of this node held, and another node took the
            // SET since: what becomes of it is that node's to say, and a receiver that got the
            // SET twice knows it by its jti (RFC 8935, section 2)
            _logger.LogInformation("SET {Jti} of stream {StreamId} was taken by another node while it was pushed, what became of this push is not recorded",
                entry.Jti, entry.StreamId);
            return outcome;
        }
        // told once the transition is stored, and by the node that stored it
        if (settled.Status == SsfOutboxStatus.Delivered)
        {
            Interlocked.Increment(ref look.Delivered);
            _outboxListener.OnDelivered(settled);
        }
        else if (settled.DeadLetterCause is { } cause)
        {
            Interlocked.Increment(ref look.DeadLettered);
            _outboxListener.OnDeadLetter(settled, cause, settled.LastError);
        }
        else
        {
            Interlocked.Increment(ref look.Retried);
            _outboxListener.OnRetryScheduled(settled, settled.NextAttemptAt, settled.LastError);
        }
        return outcome;
    }

    /// <summary>
    /// Sends one push. A receiver is told nothing of a trace unless its registration says so
    /// (<see cref="SsfReceiverRegistration.TracePropagation"/>): an <see cref="HttpClient"/> puts
    /// the context of the current activity on every request, <c>traceparent</c>, so the pusher is
    /// called without a current activity for every other receiver, whatever is traced. For one
    /// that continues the trace it is called inside an activity of kind client.
    /// </summary>
    private async Task<SsfPushResult> SendAsync(ISsfSetPusher pusher, SsfEventStream stream, string? header, SsfOutboxEntry entry, CancellationToken cancellationToken)
    {
        bool propagated = (await _registrations.FindByNameAsync(stream.Receiver, cancellationToken).ConfigureAwait(false))?.TracePropagation ?? false;
        Activity? current = Activity.Current;
        Activity? sending = null;
        if (propagated)
        {
            sending = Tag(SsfTransmitterTracing.Source.StartActivity(SsfTransmitterTracing.Send, ActivityKind.Client), entry.EventType, stream, entry.Jti);
        }
        else
        {
            Activity.Current = null;
        }
        try
        {
            return await pusher.PushAsync(stream.Delivery.EndpointUrl!, header, entry.Set, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // a pusher of the application that throws has failed the push, which is tried again
            // like any other. By its type, whatever the type, in the log and with the entry: what
            // a pusher or what it calls says is text of somebody else, and may name where it
            // pushes to. A pusher says what went wrong with its result
            Failed(sending, ex);
            string type = ex.GetType().FullName ?? ex.GetType().Name;
            _logger.LogWarning("The push of SET {Jti} of stream {StreamId} failed: {Reason}", entry.Jti, entry.StreamId, type);
            return new SsfPushResult(SsfPushOutcome.Failed, "The push failed: " + type, null);
        }
        finally
        {
            sending?.Dispose();
            Activity.Current = current;
        }
    }

    /// <summary>
    /// Answers a poll request of a receiver (RFC 8936, section 2): settles what it acknowledges
    /// and reports, and hands out what waits for the stream, at once; a request is not held.
    /// </summary>
    /// <param name="receiver">the receiver that asks</param>
    /// <param name="streamId">the stream</param>
    /// <param name="body">the poll request</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfTransmitterException">400 for a request that cannot be read, of which nothing is acknowledged then; 404 if the receiver has no such stream</exception>
    public async Task<JsonObject> PollAsync(string receiver, string streamId, JsonElement body, CancellationToken cancellationToken = default)
    {
        if ((await StreamOfAsync(receiver, streamId, cancellationToken).ConfigureAwait(false)).Delivery.IsPush)
        {
            // a stream that is pushed has no poll endpoint: its configuration names none
            throw new SsfTransmitterException(404, "The stream is not polled");
        }
        // the request is read to its end before anything is acknowledged
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new SsfTransmitterException(400, "The poll request must be a JSON object");
        }
        int maxEvents = Settings.MaxPollEvents;
        if (body.Member(SsfDeliveryProtocol.MaxEvents) is { ValueKind: not JsonValueKind.Null } max)
        {
            // a number that only looks good as an int, 1.5 or 1e400, is refused
            if (max.ValueKind != JsonValueKind.Number || !max.TryGetInt32(out maxEvents) || maxEvents < 0)
            {
                throw new SsfTransmitterException(400, SsfDeliveryProtocol.MaxEvents + " must be a number of SETs, 0 or more");
            }
        }
        if (body.Member(SsfDeliveryProtocol.ReturnImmediately) is { ValueKind: not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null) })
        {
            throw new SsfTransmitterException(400, SsfDeliveryProtocol.ReturnImmediately + " must be true or false");
        }
        List<string> acknowledged = [];
        if (body.Member(SsfDeliveryProtocol.Ack) is { ValueKind: not JsonValueKind.Null } ack)
        {
            if (ack.ValueKind != JsonValueKind.Array || ack.EnumerateArray().Any(jti => jti.ValueKind != JsonValueKind.String))
            {
                throw new SsfTransmitterException(400, SsfDeliveryProtocol.Ack + " must be an array of strings");
            }
            acknowledged.AddRange(ack.EnumerateArray().Select(jti => jti.GetString()!));
        }
        Dictionary<string, string> reported = new(StringComparer.Ordinal);
        if (body.Member(SsfDeliveryProtocol.SetErrs) is { ValueKind: not JsonValueKind.Null } errors)
        {
            if (errors.ValueKind != JsonValueKind.Object || errors.EnumerateObject().Any(error => error.Value.ValueKind != JsonValueKind.Object))
            {
                throw new SsfTransmitterException(400, SsfDeliveryProtocol.SetErrs + " must be an object of errors by jti");
            }
            foreach (JsonProperty error in errors.EnumerateObject())
            {
                string? code = error.Value.StringMember(SsfDeliveryProtocol.Err);
                // kept with the entry: a code that is known, not whatever a receiver put there
                reported[error.Name] = SsfDeliveryProtocol.KnownErrorCode(code) ?? "an error";
            }
        }
        DateTimeOffset now = Now;
        int settledAsDelivered = 0;
        int settledAsRejected = 0;
        // the SETs the request names are looked up one by one: a receiver that acknowledges a few
        // of a long backlog does not make the transmitter read the backlog
        HashSet<string> named = new(StringComparer.Ordinal);
        foreach (string jti in acknowledged.Concat(reported.Keys))
        {
            if (!named.Add(jti) || await _outbox.FindAsync(streamId, jti, cancellationToken).ConfigureAwait(false) is not
                { IsSet: true, Status: SsfOutboxStatus.Pending or SsfOutboxStatus.Held } entry)
            {
                // named twice, and an acknowledgement goes before an error; or nothing that waits
                continue;
            }
            if (!reported.TryGetValue(jti, out string? code) || acknowledged.Contains(jti))
            {
                SsfOutboxEntry taken = entry with { Status = SsfOutboxStatus.Delivered, SettledAt = now };
                if (await _outbox.UpdateAsync(taken, cancellationToken).ConfigureAwait(false))
                {
                    _outboxListener.OnDelivered(taken);
                }
                settledAsDelivered++;
            }
            else
            {
                settledAsRejected++;
                _metrics.DeadLettered(Settings.Issuer, receiver, false, "reported");
                // not sent again: the same SET would be refused again
                SsfOutboxEntry refused = entry with
                {
                    Status = SsfOutboxStatus.Dead,
                    LastError = "The receiver reported " + code,
                    SettledAt = now,
                    DeadLetterCause = SsfOutboxDeadLetterCause.ReceiverError,
                };
                if (await _outbox.UpdateAsync(refused, cancellationToken).ConfigureAwait(false))
                {
                    _outboxListener.OnDeadLetter(refused, SsfOutboxDeadLetterCause.ReceiverError, refused.LastError);
                }
            }
        }
        int limit = Math.Min(maxEvents, Settings.MaxPollEvents);
        List<SsfOutboxEntry> handOut = [];
        for (int read = 1; read <= MaxPollReads; read++)
        {
            // the answer is made of each read anew: what an earlier read found may be of a
            // generation the stream has left behind by now
            handOut.Clear();
            // as many as the answer takes and one more, by which it knows that there is more. What
            // is held is not read: nothing of it is handed out
            IReadOnlyList<SsfOutboxEntry> waiting = await _outbox.PendingAsync(streamId, (limit == int.MaxValue) ? limit : limit + 1, cancellationToken).ConfigureAwait(false);
            // the stream as it is when the SETs are read, not as it was before the request was settled
            SsfEventStream? stream = await _streams.FindAsync(streamId, cancellationToken).ConfigureAwait(false);
            if (stream is null || stream.Receiver != receiver)
            {
                throw new SsfTransmitterException(404, "There is no such stream");
            }
            if (!stream.Delivery.IsPoll)
            {
                // pushed to by now: a poll hands out nothing
                break;
            }
            if (stream.Status != SsfStreamState.Enabled && waiting.Count > limit)
            {
                // of a stream that is not enabled only the events about the stream go out, and
                // they may wait behind what was read: little is pending for such a stream, what
                // waited when it was paused is held, so all of it is read
                waiting = await _outbox.PendingAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false);
            }
            bool dropped = false;
            foreach (SsfOutboxEntry entry in waiting)
            {
                if (IsOutdated(entry, stream))
                {
                    // it took a place of the answer: the poll reads again for it
                    await _outbox.RemoveAsync(streamId, entry.Jti, cancellationToken).ConfigureAwait(false);
                    dropped = true;
                }
                else if (entry.AboutStream || stream.Status == SsfStreamState.Enabled)
                {
                    handOut.Add(entry);
                }
            }
            if (!dropped)
            {
                break;
            }
        }
        JsonObject sets = [];
        foreach (SsfOutboxEntry entry in handOut.Take(limit))
        {
            sets[entry.Jti] = entry.Set;
        }
        // what was settled, not what the request named: a jti nobody waits for is not counted
        _metrics.Polled(Settings.Issuer, receiver, sets.Count, settledAsDelivered, settledAsRejected);
        return new JsonObject { [SsfDeliveryProtocol.Sets] = sets, [SsfDeliveryProtocol.MoreAvailable] = handOut.Count > sets.Count };
    }
}
