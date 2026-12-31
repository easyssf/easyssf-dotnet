using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Metrics;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Transmitter;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Poll;

/// <summary>
/// Fetches SETs from the poll endpoint of the transmitter (RFC 8936).
/// <para>
/// A SET is acknowledged once it was handled. An invalid SET is reported as an error to the
/// transmitter. A SET that could not be handled is neither acknowledged nor reported, the
/// transmitter delivers it again with a later poll. Acknowledgements and error reports ride on the
/// next poll request (section 2.4) and wait in the <see cref="ISsfPollAckStore"/> until that
/// request succeeded; with the in-memory store of the default they are lost when the application
/// stops, with a durable store they survive a restart.
/// </para>
/// <para>
/// By default the poller polls at a fixed <see cref="SsfPollerOptions.Interval"/> and asks the
/// transmitter to answer right away (<c>returnImmediately: true</c>, short polling). With
/// <see cref="SsfPollerOptions.LongPollingHold">long polling</see> it keeps one request outstanding
/// instead: the transmitter holds the request until SETs are available or its hold time elapses
/// (section 2.5), and the poller sends the next request as soon as it has handled the response. A
/// backlog is fetched with immediate requests in both modes.
/// </para>
/// <para>
/// Until the poll endpoint of the stream is known, typically because the
/// <c>SsfStreamRegistrar</c> is still registering the stream when the poller starts, the poller
/// looks again every <see cref="SsfPollerOptions.EndpointRetry"/> rather than waiting the interval:
/// not knowing the endpoint is a condition of the startup, not a request of the transmitter to slow
/// down. <see cref="WakeUp()"/> ends the pause between two polls altogether; <c>SsfTransmitter</c>
/// calls it when the stream is registered, so that the first poll follows the registration at once.
/// </para>
/// <para>
/// The poll request carries the access token, so the poll endpoint is held to the
/// <see cref="SsfPollerOptions.UriPolicy">URI policy</see> of the transmitter's metadata endpoints
/// before a request goes out: <c>https</c>, or <c>http</c> on loopback addresses only, whether the
/// endpoint was configured or taken from the stream configuration the transmitter returned.
/// </para>
/// </summary>
public sealed class SsfPoller : IDisposable
{
    private const int MaxRequestsPerPoll = 100;

    /// <summary>
    /// The most reports about SETs with a <c>jti</c> no store can keep that wait for the next
    /// request, and the longest such <c>jti</c> that is reported at all, in characters: what is
    /// kept in memory for a transmitter that does not follow the rules is bounded.
    /// </summary>
    private const int MaxUnstoredReports = 100;

    private const int MaxReportedJtiLength = 8 * 1024;

    /// <summary>
    /// How much longer than the hold time of the transmitter a long poll waits for the response.
    /// </summary>
    private static readonly TimeSpan LongPollMargin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A long poll that comes back empty faster than this was not held: the transmitter does not
    /// support long polling, and the poller waits the interval before the next request instead of
    /// asking again at once.
    /// </summary>
    private static readonly TimeSpan MinHold = TimeSpan.FromSeconds(1);

    private static readonly MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");

    private readonly HttpClient _httpClient;

    private readonly ISsfTransmitterTokenProvider _tokenProvider;

    private readonly Func<Uri?> _endpoint;

    private readonly SsfSetProcessor _processor;

    private readonly SsfPollerOptions _options;

    private readonly ILogger _logger;

    /// <summary>one poll at a time</summary>
    private readonly SemaphoreSlim _polling = new(1, 1);

    /// <summary>Start() and StopAsync() are idempotent and safe to call from any thread</summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private readonly Lock _pausing = new();

    private TaskCompletionSource _wokenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _wakeUpRequested;

    private CancellationTokenSource? _stopping;

    private Task? _loop;

    private volatile bool _running;

    private long _pausedUntilTicks = DateTimeOffset.MinValue.UtcTicks;

    private long _lastPollAtTicks;

    private long _lastSuccessfulPollAtTicks;

    private volatile string? _lastPollError;

    /// <summary>
    /// Whether the warning about an answer without <c>sets</c> was logged: once is enough.
    /// </summary>
    private int _emptyResponseSeen;

    private volatile int _pendingAckCount;

    /// <summary>
    /// The error reports for SETs whose <c>jti</c> a store cannot keep, oldest first, each under
    /// the key the store would keep it under, see <see cref="RecordAsync"/>; guarded by itself.
    /// </summary>
    private readonly List<UnstoredReport> _unstoredReports = [];

    /// <summary>the endpoint and policy last checked, so that an endpoint is checked once, not per poll</summary>
    private volatile CheckedEndpoint? _checkedEndpoint;

    /// <param name="httpClient">used to call the transmitter</param>
    /// <param name="tokenProvider">provides the access token to authenticate with</param>
    /// <param name="endpoint">supplies the poll endpoint, <see langword="null"/> as long as it is not known</param>
    /// <param name="processor">processes the fetched SETs</param>
    /// <param name="options">how to poll, the defaults if <see langword="null"/></param>
    /// <param name="logger">logs the polls, nothing if <see langword="null"/></param>
    public SsfPoller(HttpClient httpClient, ISsfTransmitterTokenProvider tokenProvider, Func<Uri?> endpoint, SsfSetProcessor processor,
            SsfPollerOptions? options = null, ILogger<SsfPoller>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(processor);
        _httpClient = httpClient;
        _tokenProvider = tokenProvider;
        _endpoint = endpoint;
        _processor = processor;
        _options = options ?? new SsfPollerOptions();
        _options.Validate();
        _logger = logger ?? NullLogger<SsfPoller>.Instance;
    }

    /// <summary>
    /// How the poller polls.
    /// </summary>
    public SsfPollerOptions Options => _options;

    /// <summary>
    /// Whether the poller long polls, see <see cref="SsfPollerOptions.LongPollingHold"/>.
    /// </summary>
    public bool IsLongPolling => _options.LongPollingHold is not null;

    /// <summary>
    /// Starts polling the transmitter in the background: periodically, or with one request always
    /// outstanding when long polling. Without it, SETs are only fetched by calling
    /// <see cref="PollNowAsync"/>. Calling it again while running has no effect.
    /// </summary>
    public void Start()
    {
        _lifecycle.Wait();
        try
        {
            if (_loop is not null)
            {
                return;
            }
            _options.Validate();
            _running = true;
            _options.Metrics.PollerStarted(_options.Transmitter, () => PendingAckCount);
            CancellationTokenSource stopping = new();
            _stopping = stopping;
            // the token is read here, not on the pool thread: StopAsync may dispose the source
            // before the task gets to run
            CancellationToken token = stopping.Token;
            _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Stops polling: ends the polling loop, cancelling an outstanding long poll, and sends the
    /// pending acknowledgements, in as many requests as their number takes and for
    /// <see cref="SsfPollerOptions.FlushTimeout"/> at most, unless
    /// <see cref="SsfPollerOptions.FlushOnStop"/> says otherwise. Neither the transmitter nor an
    /// acknowledgement store that fails keeps the poller from stopping.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Task? loop = _loop;
            CancellationTokenSource? stopping = _stopping;
            _loop = null;
            _stopping = null;
            _running = false;
            if (loop is null)
            {
                return;
            }
            WakeUp(force: true);
            if (stopping is not null)
            {
                await stopping.CancelAsync().ConfigureAwait(false);
            }
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogDebug("The SSF poller did not end within 5 seconds");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // the loop was cancelled
            }
            stopping?.Dispose();
            if (_options.FlushOnStop)
            {
                await FlushAcksAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Whether <see cref="Start"/> was called and <see cref="StopAsync"/> was not.
    /// </summary>
    public bool IsRunning => _loop is not null;

    /// <summary>
    /// Ends the pause between two polls, so that the next poll runs now, in the background and with
    /// the poller's error handling. Does nothing while the poller is not running;
    /// <see cref="PollNowAsync"/> polls on the caller's behalf regardless.
    /// </summary>
    public void WakeUp()
    {
        WakeUp(force: false);
    }

    private void WakeUp(bool force)
    {
        lock (_pausing)
        {
            if (force || _loop is not null)
            {
                _wakeUpRequested = true;
                _wokenUp.TrySetResult();
            }
        }
    }

    /// <summary>
    /// When the transmitter was last polled, <see langword="null"/> if it was not polled yet.
    /// </summary>
    public DateTimeOffset? LastPollAt => Instant(Volatile.Read(ref _lastPollAtTicks));

    /// <summary>
    /// When the transmitter was last polled successfully, <see langword="null"/> if never.
    /// </summary>
    public DateTimeOffset? LastSuccessfulPollAt => Instant(Volatile.Read(ref _lastSuccessfulPollAtTicks));

    /// <summary>
    /// Why the last poll failed or, if it succeeded, why a SET it fetched could not be processed
    /// for a reason nobody expected, a failing store for instance; <see langword="null"/> if neither
    /// or no poll was made yet.
    /// </summary>
    public string? LastPollError => _lastPollError;

    /// <summary>
    /// Until when the transmitter asked not to be polled, in the past if it did not.
    /// </summary>
    public DateTimeOffset PausedUntil => new(Volatile.Read(ref _pausedUntilTicks), TimeSpan.Zero);

    /// <summary>
    /// The number of acknowledgements and error reports waiting for the next poll request, as of
    /// the last time the store was read or written.
    /// </summary>
    public int PendingAckCount => _pendingAckCount;

    /// <summary>
    /// Reads the number of acknowledgements and error reports waiting for the next poll request
    /// from the store.
    /// </summary>
    public async ValueTask<int> GetPendingAckCountAsync(CancellationToken cancellationToken = default)
    {
        string? key = AckKey(_endpoint());
        if (key is null)
        {
            return 0;
        }
        int count = await _options.AckStore.CountAsync(key, cancellationToken).ConfigureAwait(false) + UnstoredReportCount(key);
        _pendingAckCount = count;
        return count;
    }

    private int UnstoredReportCount(string key)
    {
        lock (_unstoredReports)
        {
            return _unstoredReports.Count(report => report.Key == key);
        }
    }

    private static DateTimeOffset? Instant(long ticks)
    {
        return (ticks == 0) ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    private DateTimeOffset Now => _options.TimeProvider.GetUtcNow();

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_options.InitialDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.InitialDelay, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            while (_running && !cancellationToken.IsCancellationRequested)
            {
                ClearWakeUp();
                TimeSpan pause = _options.Interval;
                long started = _options.TimeProvider.GetTimestamp();
                try
                {
                    PollResult result = _polling.Wait(0, CancellationToken.None)
                        ? await PollLockedAsync(cancellationToken).ConfigureAwait(false) : PollResult.Skipped;
                    if (result.EndpointUnknown)
                    {
                        // the stream is still being registered: look again soon
                        pause = (_options.EndpointRetry < _options.Interval) ? _options.EndpointRetry : _options.Interval;
                    }
                    else if (result.IsSkipped)
                    {
                        pause = PauseWhileSkipped();
                    }
                    else if (IsLongPolling)
                    {
                        TimeSpan elapsed = _options.TimeProvider.GetElapsedTime(started);
                        // a SET that was neither acknowledged nor reported, as a handler failed on
                        // it, is returned at once by the next request: without a pause the
                        // transmitter and the handler would be called back to back until the
                        // handler recovers
                        bool held = result.Settled > 0 || elapsed >= MinHold;
                        pause = held ? TimeSpan.Zero : _options.Interval;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!_running)
                    {
                        return;
                    }
                    _logger.LogWarning("Could not poll the SSF transmitter: {Reason}", Said(ex));
                }
                if (_running && pause > TimeSpan.Zero)
                {
                    await PauseAsync(pause, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // StopAsync() ends the loop
        }
    }

    /// <summary>
    /// Waits the pause, unless <see cref="WakeUp()"/> ends it earlier.
    /// </summary>
    private async Task PauseAsync(TimeSpan pause, CancellationToken cancellationToken)
    {
        Task wokenUp;
        lock (_pausing)
        {
            if (_wakeUpRequested || !_running)
            {
                return;
            }
            wokenUp = _wokenUp.Task;
        }
        using CancellationTokenSource pauseEnded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task delay = Task.Delay(pause, _options.TimeProvider, pauseEnded.Token);
        await Task.WhenAny(delay, wokenUp).ConfigureAwait(false);
        await pauseEnded.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// A wake-up during a poll is not kept: a registration that completes meanwhile is picked up by
    /// the endpoint retry.
    /// </summary>
    private void ClearWakeUp()
    {
        lock (_pausing)
        {
            _wakeUpRequested = false;
            if (_wokenUp.Task.IsCompleted)
            {
                _wokenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private async Task<PollResult> PollLockedAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await PollAsync(IsLongPolling, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _polling.Release();
        }
    }

    private TimeSpan PauseWhileSkipped()
    {
        TimeSpan untilResume = PausedUntil - Now;
        return (untilResume > TimeSpan.Zero && untilResume > _options.Interval) ? untilResume : _options.Interval;
    }

    /// <summary>
    /// Fetches and processes the SETs that are available at the transmitter and acknowledges them,
    /// with the request answered immediately whether or not long polling is on. One poll runs at a
    /// time: a call while another is in progress returns right away.
    /// </summary>
    /// <returns>
    /// the number of SETs fetched, <c>0</c> as well if the poll endpoint is not known yet, the
    /// transmitter asked to slow down or a poll is in progress
    /// </returns>
    /// <exception cref="SsfPollException">
    /// if the poll request failed, or was not answered with a poll response (RFC 8936, section 2.3).
    /// A SET that could not be processed does not fail the poll, see <see cref="LastPollError"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// if the poll endpoint does not pass the <see cref="SsfPollerOptions.UriPolicy"/>
    /// </exception>
    public async Task<int> PollNowAsync(CancellationToken cancellationToken = default)
    {
        if (!_polling.Wait(0, CancellationToken.None))
        {
            _logger.LogDebug("Not polling, a poll is in progress");
            return 0;
        }
        try
        {
            return (await PollAsync(false, cancellationToken).ConfigureAwait(false)).Fetched;
        }
        finally
        {
            _polling.Release();
        }
    }

    private async Task<PollResult> PollAsync(bool hold, CancellationToken cancellationToken)
    {
        Uri? endpoint = _endpoint();
        if (endpoint is null)
        {
            _logger.LogDebug("Not polling, the poll endpoint of the SSF stream is not known yet");
            return PollResult.NoEndpoint;
        }
        if (Now < PausedUntil)
        {
            _logger.LogDebug("Not polling, the SSF transmitter asked to wait until {PausedUntil}", PausedUntil);
            return PollResult.Skipped;
        }
        Volatile.Write(ref _lastPollAtTicks, Now.UtcTicks);
        string key = AckKey(endpoint)!;
        try
        {
            int fetched = 0;
            int settled = 0;
            List<string> failures = [];
            bool moreAvailable = true;
            for (int request = 0; moreAvailable && request < MaxRequestsPerPoll; request++)
            {
                // only the first request of a poll is held, a backlog is fetched right away
                PollResponse response = await PollAsync(endpoint, key, _options.MaxEvents, !(hold && request == 0), null, cancellationToken).ConfigureAwait(false);
                (int processed, int processedSettled) = await ProcessSetsAsync(key, response, failures, cancellationToken).ConfigureAwait(false);
                fetched += processed;
                settled += processedSettled;
                // more is only asked for after progress: SETs that were neither acknowledged nor
                // reported come back with the next request, so that it would fetch the same ones
                moreAvailable = response.MoreAvailable && processedSettled > 0;
            }
            if (!hold && await GetPendingAckCountAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                // acknowledge right away instead of with the next poll; a long poll sends its next
                // request at once anyway
                PollResponse response = await PollAsync(endpoint, key, 0, true, null, cancellationToken).ConfigureAwait(false);
                (int processed, int processedSettled) = await ProcessSetsAsync(key, response, failures, cancellationToken).ConfigureAwait(false);
                fetched += processed;
                settled += processedSettled;
            }
            Volatile.Write(ref _lastSuccessfulPollAtTicks, Now.UtcTicks);
            // the poll itself succeeded; a SET that could not be processed for a reason nobody
            // expected still shows, in the health details for instance
            _lastPollError = (failures.Count > 0) ? failures[0] : null;
            return new PollResult(fetched, settled, false, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // shown by health checks: what the poller says itself, and the type of anything else,
            // whatever the type. A store of the application is asked under a key that may be the
            // poll endpoint, and may name that key in what it throws, also in an exception of
            // easyssf it made itself
            _lastPollError = Said(ex);
            throw;
        }
    }

    /// <param name="key">the key of the acknowledgements</param>
    /// <param name="response">the poll response</param>
    /// <param name="failures">collects what kept a SET from being processed that is not one of the expected reasons</param>
    /// <param name="cancellationToken">cancels the processing</param>
    /// <returns>
    /// the number of SETs in the response, and the number of them that were settled: acknowledged or
    /// reported as invalid, so that the transmitter does not deliver them again
    /// </returns>
    private async Task<(int Fetched, int Settled)> ProcessSetsAsync(string key, PollResponse response, List<string> failures,
            CancellationToken cancellationToken)
    {
        int count = 0;
        int settled = 0;
        foreach ((string jti, string encodedSet) in response.Sets)
        {
            count++;
            try
            {
                if (await ProcessAsync(key, jti, encodedSet, cancellationToken).ConfigureAwait(false))
                {
                    settled++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // a store that fails on this SET, for instance: not acknowledged, and the SETs that
                // came with it are processed all the same
                // by its type: a store of the application is asked under a key that may be the
                // poll endpoint, and may name it in what it throws
                string type = ex.GetType().FullName ?? ex.GetType().Name;
                _logger.LogWarning("Could not process polled SET {Jti}: {Reason}", Abbreviate(jti), type);
                // kept for the health: a handler of the application is named by its type
                failures.Add($"Could not process SET {Abbreviate(jti)}: {type}");
            }
        }
        return (count, settled);
    }

    /// <returns>whether the SET was settled, see <see cref="ProcessSetsAsync"/></returns>
    private async Task<bool> ProcessAsync(string key, string jti, string encodedSet, CancellationToken cancellationToken)
    {
        // the key of a SET in the response is its jti (RFC 8936, section 2.4). A SET listed under
        // another key would be acknowledged under a key that is not its own, so it is reported under
        // that key instead of handled; one that does not parse is left to the verifier, which
        // rejects it the same way
        string? setJti = SsfSetClaims.UnverifiedJti(encodedSet);
        if (setJti is not null && setJti != jti)
        {
            string message = $"The SET has the jti '{Abbreviate(setJti)}' but is listed under '{Abbreviate(jti)}'";
            _logger.LogWarning("Rejecting polled SET {Jti}: {Reason}", Abbreviate(jti), message);
            _options.Metrics.SetReceived(_options.Transmitter, SsfDeliveryMethod.Poll, SsfSetOutcome.Invalid);
            return await RecordAsync(key, SsfPendingAck.Error(jti, SsfSetVerificationException.InvalidRequest, message), cancellationToken)
                .ConfigureAwait(false);
        }
        try
        {
            await _processor.ProcessAsync(encodedSet, SsfDeliveryMethod.Poll, cancellationToken).ConfigureAwait(false);
        }
        catch (SsfSetVerificationException ex)
        {
            _logger.LogWarning("Rejecting polled SET {Jti}: {Reason}", Abbreviate(jti), ex.Message);
            return await RecordAsync(key, SsfPendingAck.Error(jti, ex.ErrorCode, ex.Message), cancellationToken).ConfigureAwait(false);
        }
        catch (SsfSetInProgressException ex)
        {
            // another instance is on it, the transmitter delivers the SET again
            _logger.LogDebug("Not acknowledging polled SET {Jti}: {Reason}", Abbreviate(jti), ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is SsfTransmitterUnavailableException or SsfEventHandlingException)
        {
            // not acknowledged, the transmitter delivers the SET again
            _logger.LogWarning("Could not process polled SET {Jti}: {Reason}", Abbreviate(jti), SsfUris.ReasonOf(ex));
            return false;
        }
        // not in the try above: what the store of acknowledgements throws is no word of the
        // processor, whatever its type
        return await RecordAsync(key, SsfPendingAck.Ack(jti), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps an acknowledgement or error report for the next poll request. One whose <c>jti</c> a
    /// database may not keep is not given to the store, see <see cref="IsStorable"/>: a SET that is
    /// neither acknowledged nor reported is delivered again for good. The poller keeps it itself
    /// until a request carried it, under the key the store would keep it under, so that it reaches
    /// the transmitter the SET came from and no other one, should the endpoint change. A restart
    /// loses it: the transmitter delivers the SET once more, and it is reported then. As a rule
    /// these are error reports, the verifier rejects such a SET; the key of a SET in the response,
    /// under which a SET with another <c>jti</c> is reported, is whatever the transmitter sent.
    /// <para>
    /// The description of an error is text for a person and may quote what the transmitter sent,
    /// the <c>jti</c> of a SET listed under another one for instance: what a database does not
    /// keep is replaced in it, see <see cref="SsfUnicode.Storable"/>, so that the report can be
    /// stored.
    /// </para>
    /// </summary>
    /// <returns>
    /// whether the transmitter will be told: <see langword="false"/> for a report that is not kept,
    /// as its <c>jti</c> is longer than <see cref="MaxReportedJtiLength"/> or
    /// <see cref="MaxUnstoredReports"/> wait already for this key. That SET is not settled, the
    /// transmitter delivers it again.
    /// </returns>
    private async Task<bool> RecordAsync(string key, SsfPendingAck reported, CancellationToken cancellationToken)
    {
        string jti = reported.Jti;
        string? description = SsfUnicode.Storable(reported.ErrorDescription);
        SsfPendingAck ack = (description == reported.ErrorDescription || reported.ErrorCode is null) ? reported
            : SsfPendingAck.Error(jti, reported.ErrorCode, description);
        if (IsStorable(jti))
        {
            await _options.AckStore.RecordAsync(key, ack, cancellationToken).ConfigureAwait(false);
        }
        else if (jti.Length > MaxReportedJtiLength)
        {
            // a transmitter that is broken beyond that keeps its SETs
            _logger.LogWarning("Not reporting polled SET {Jti} to the transmitter, which will deliver it again: its jti has {Length}"
                + " characters, more than {Max}", Abbreviate(jti), jti.Length, MaxReportedJtiLength);
            return false;
        }
        else
        {
            lock (_unstoredReports)
            {
                int existing = _unstoredReports.FindIndex(report => report.Key == key && report.Ack.Jti == jti);
                if (existing >= 0)
                {
                    _unstoredReports.RemoveAt(existing);
                }
                else if (_unstoredReports.Count >= MaxUnstoredReports)
                {
                    // the bound holds for all keys together. What waits for another key makes
                    // room, the oldest first: with an endpoint that changes it may wait for a
                    // transmitter that is not polled any more
                    int other = _unstoredReports.FindIndex(report => report.Key != key);
                    if (other < 0)
                    {
                        _logger.LogWarning("Not reporting polled SET {Jti} to the transmitter, which will deliver it again: {Max} SETs"
                            + " with a jti the store does not keep wait to be reported", Abbreviate(jti), MaxUnstoredReports);
                        return false;
                    }
                    UnstoredReport dropped = _unstoredReports[other];
                    _unstoredReports.RemoveAt(other);
                    _logger.LogWarning("Not reporting polled SET {Jti} to the transmitter it came from, which will deliver it again: {Max} SETs"
                        + " with a jti the store does not keep wait to be reported, and another transmitter is the one polled now",
                        Abbreviate(dropped.Ack.Jti), MaxUnstoredReports);
                }
                _unstoredReports.Add(new UnstoredReport(key, ack));
            }
        }
        _pendingAckCount = await _options.AckStore.CountAsync(key, cancellationToken).ConfigureAwait(false) + UnstoredReportCount(key);
        return true;
    }

    /// <summary>
    /// What ended a poll, for the log and for the last error the health shows: what the poller
    /// says itself, and the type of anything else, whatever the type. A store of the application
    /// is asked under a key that may be the poll endpoint and may name that key in what it
    /// throws, also in an exception of easyssf it made itself; so the poller goes by its own
    /// exceptions, and not by where an exception is from.
    /// </summary>
    private static string Said(Exception ex)
    {
        return Own.TryGetValue(ex, out _) ? ex.Message : ex.GetType().FullName ?? ex.GetType().Name;
    }

    /// <summary>
    /// The exceptions the poller made itself, see <see cref="Said"/>.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, object> Own = [];

    /// <summary>
    /// A poll that failed, said by the poller itself: what it says is what is kept as the last
    /// error of the poller. It names no URL of the transmitter, which may hold a token.
    /// </summary>
    private static SsfPollException Failed(string message, int statusCode, Exception? innerException)
    {
        SsfPollException failed = new(message, statusCode, innerException);
        Own.AddOrUpdate(failed, failed);
        return failed;
    }

    /// <summary>
    /// The access token of the provider, which may be one of the application: what it throws is
    /// said here, see <see cref="SsfTransmitterTokenProviders.ReasonOf"/>.
    /// </summary>
    /// <param name="invalidatePrevious">whether the token the provider gave last is invalidated first, as the transmitter refused it (HTTP 401)</param>
    /// <param name="cancellationToken">cancels the call</param>
    private async Task<string?> AccessTokenAsync(bool invalidatePrevious, CancellationToken cancellationToken)
    {
        try
        {
            if (invalidatePrevious)
            {
                _tokenProvider.Invalidate();
            }
            return await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Failed("Poll request failed: " + SsfTransmitterTokenProviders.ReasonOf(_tokenProvider, ex), 0, ex);
        }
    }

    /// <summary>
    /// Whether an acknowledgement store can be expected to keep a <c>jti</c>: not one longer than
    /// <see cref="SsfSetVerifierOptions.MaxJtiLength"/>, the length of the column of the database
    /// store, not one that is not Unicode, a surrogate without its pair (RFC 8259, section 8.2),
    /// which a database refuses or replaces, and not one with U+0000, which is Unicode but which
    /// PostgreSQL does not take in a text column. Oracle Database takes an empty string for NULL,
    /// which the column of the <c>jti</c> does not allow.
    /// </summary>
    private static bool IsStorable(string jti)
    {
        return jti.Length > 0 && jti.Length <= SsfSetVerifierOptions.MaxJtiLength && SsfUnicode.IsWellFormed(jti) && !jti.Contains('\0');
    }

    /// <summary>
    /// A <c>jti</c> for a log message or an error description: the transmitter decides how long it
    /// is, and what is not Unicode in it is replaced.
    /// </summary>
    private static string Abbreviate(string jti)
    {
        string shown = (jti.Length > 64) ? string.Concat(jti.AsSpan(0, char.IsHighSurrogate(jti[63]) ? 63 : 64), "...") : jti;
        return SsfUnicode.Storable(shown)!;
    }

    /// <summary>
    /// The one method that sends a poll request, for a poll as well as for the acknowledgements
    /// flushed on <see cref="StopAsync"/>: the endpoint is checked here, so that no path sends the
    /// access token around the policy.
    /// </summary>
    /// <param name="endpoint">the poll endpoint</param>
    /// <param name="key">the key of the acknowledgements</param>
    /// <param name="maxEvents">the number of SETs asked for</param>
    /// <param name="returnImmediately">whether the transmitter is asked not to hold the request</param>
    /// <param name="timeout">how long the request may take, for the flush on <see cref="StopAsync"/>; <see langword="null"/> for the timeout of the client or of a long poll</param>
    /// <param name="cancellationToken">cancels the request</param>
    private async Task<PollResponse> PollAsync(Uri endpoint, string key, int maxEvents, bool returnImmediately, TimeSpan? timeout,
            CancellationToken cancellationToken)
    {
        CheckEndpoint(endpoint);
        // a request carries a batch at most, of both kinds. The reports kept in memory go first:
        // they are the ones a restart loses
        List<SsfPendingAck> unstored;
        lock (_unstoredReports)
        {
            unstored = _unstoredReports.Where(report => report.Key == key).Select(report => report.Ack).Take(_options.MaxAckBatch).ToList();
        }
        int room = _options.MaxAckBatch - unstored.Count;
        IReadOnlyList<SsfPendingAck> pending = (room > 0)
            ? await _options.AckStore.PendingAsync(key, room, cancellationToken).ConfigureAwait(false) : [];
        // written by hand: a jti that is not Unicode goes back as the escape it came as (RFC 8259,
        // section 7), which a JSON writer refuses or replaces by another jti
        StringBuilder acks = new();
        StringBuilder errors = new();
        foreach (SsfPendingAck ack in unstored.Concat(pending))
        {
            if (ack.IsError)
            {
                errors.Append((errors.Length > 0) ? "," : "").Append(SsfUnicode.ToJsonString(ack.Jti))
                    .Append(":{\"").Append(SsfDeliveryProtocol.Err).Append("\":").Append(SsfUnicode.ToJsonString(ack.ErrorCode!));
                if (ack.ErrorDescription is not null)
                {
                    errors.Append(",\"").Append(SsfDeliveryProtocol.Description).Append("\":")
                        .Append(SsfUnicode.ToJsonString(SsfUnicode.Storable(ack.ErrorDescription)!));
                }
                errors.Append('}');
            }
            else
            {
                acks.Append((acks.Length > 0) ? "," : "").Append(SsfUnicode.ToJsonString(ack.Jti));
            }
        }
        StringBuilder request = new StringBuilder("{\"").Append(SsfDeliveryProtocol.MaxEvents).Append("\":")
            .Append(maxEvents.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(",\"").Append(SsfDeliveryProtocol.ReturnImmediately).Append("\":").Append(returnImmediately ? "true" : "false");
        if (acks.Length > 0)
        {
            request.Append(",\"").Append(SsfDeliveryProtocol.Ack).Append("\":[").Append(acks).Append(']');
        }
        if (errors.Length > 0)
        {
            request.Append(",\"").Append(SsfDeliveryProtocol.SetErrs).Append("\":{").Append(errors).Append('}');
        }
        string json = request.Append('}').ToString();
        long started = _options.TimeProvider.GetTimestamp();
        HttpResponseMessage httpResponse;
        PollResponse response;
        bool completed = false;
        try
        {
            string? accessToken = await AccessTokenAsync(false, cancellationToken).ConfigureAwait(false);
            httpResponse = await SendAsync(endpoint, json, returnImmediately, accessToken, timeout, cancellationToken).ConfigureAwait(false);
            if (httpResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                // the access token expired or was revoked: try once more with a new one. A provider
                // that has no other token, a configured one for example, is not asked the same
                // question twice
                string? newAccessToken = await AccessTokenAsync(true, cancellationToken).ConfigureAwait(false);
                if (newAccessToken != accessToken)
                {
                    httpResponse.Dispose();
                    httpResponse = await SendAsync(endpoint, json, returnImmediately, newAccessToken, timeout, cancellationToken).ConfigureAwait(false);
                }
            }
            using (httpResponse)
            {
                string body = await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!httpResponse.IsSuccessStatusCode)
                {
                    _options.Metrics.PollCompleted(_options.Transmitter, _options.TimeProvider.GetElapsedTime(started), false);
                    completed = true;
                    PauseIfAsked(httpResponse);
                    // without the endpoint, which is a URL of the transmitter and may hold a token
                    throw Failed($"Poll request failed with status {(int)httpResponse.StatusCode}", (int)httpResponse.StatusCode, null);
                }
                response = ReadPollResponse(body);
            }
        }
        catch (SsfPollException ex) when (Own.TryGetValue(ex, out _))
        {
            // the token provider or the answer, already in the words of the poller
            if (!completed)
            {
                _options.Metrics.PollCompleted(_options.Transmitter, _options.TimeProvider.GetElapsedTime(started), false);
            }
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _options.Metrics.PollCompleted(_options.Transmitter, _options.TimeProvider.GetElapsedTime(started), false);
            throw Failed("Poll request failed: " + SsfUris.ReasonOf(ex), 0, ex);
        }
        // only a poll response tells that the transmitter took the acknowledgements: after any other
        // answer they stay pending and are sent again, which does no harm
        if (pending.Count > 0)
        {
            await _options.AckStore.RemoveAsync(key, pending.Select(ack => ack.Jti), cancellationToken).ConfigureAwait(false);
        }
        if (unstored.Count > 0)
        {
            lock (_unstoredReports)
            {
                // unless it was recorded anew meanwhile
                _unstoredReports.RemoveAll(report => report.Key == key && unstored.Any(sent => ReferenceEquals(sent, report.Ack)));
            }
        }
        if (pending.Count > 0 || unstored.Count > 0)
        {
            _pendingAckCount = await _options.AckStore.CountAsync(key, cancellationToken).ConfigureAwait(false) + UnstoredReportCount(key);
        }
        _options.Metrics.PollCompleted(_options.Transmitter, _options.TimeProvider.GetElapsedTime(started), true);
        return response;
    }

    /// <summary>
    /// RFC 8936, section 2.3: the response to a poll request is a JSON document with the member
    /// <c>sets</c>, a JSON object that is empty if there are no SETs. Anything else is not the answer
    /// of a poll endpoint: taken for "no SETs" it would let a transmitter that does not deliver look
    /// like one that has nothing to deliver. An empty body and a JSON object without <c>sets</c> are
    /// taken for that only where <see cref="SsfPollerOptions.AllowEmptyResponse"/> says so.
    /// </summary>
    /// <exception cref="SsfPollException">if the body is not a poll response</exception>
    private PollResponse ReadPollResponse(string? body)
    {
        bool empty = string.IsNullOrWhiteSpace(body);
        List<KeyValuePair<string, string>>? sets = null;
        bool moreAvailable = false;
        if (!empty)
        {
            // read member by member, and not as a document: a SET listed under a jti that is not
            // Unicode is to be reported under that jti, and the SETs that came with it are to be
            // handled, where a document with such text is not read at all
            byte[] utf8 = Encoding.UTF8.GetBytes(body!);
            try
            {
                Utf8JsonReader reader = new(utf8);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                {
                    throw NoPollResponse("the response is not a JSON object (RFC 8936, section 2.3)");
                }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string member = SsfUnicode.ReadText(ref reader);
                    reader.Read();
                    if (member == SsfDeliveryProtocol.Sets)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            throw NoPollResponse("the 'sets' member of the response is not a JSON object (RFC 8936, section 2.3)");
                        }
                        sets = [];
                        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                        {
                            string jti = SsfUnicode.ReadText(ref reader);
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String)
                            {
                                sets.Add(new KeyValuePair<string, string>(jti, SsfUnicode.ReadText(ref reader)));
                            }
                            else
                            {
                                // no SET: left to the verifier, which rejects it, as its JSON text
                                int start = (int)reader.TokenStartIndex;
                                reader.Skip();
                                sets.Add(new KeyValuePair<string, string>(jti, Encoding.UTF8.GetString(utf8, start, (int)reader.BytesConsumed - start)));
                            }
                        }
                    }
                    else if (member == SsfDeliveryProtocol.MoreAvailable)
                    {
                        moreAvailable = reader.TokenType == JsonTokenType.True;
                        reader.Skip();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                // what follows the object is no JSON document either
                if (reader.Read())
                {
                    throw NoPollResponse("the response is not a JSON object (RFC 8936, section 2.3)");
                }
            }
            catch (JsonException)
            {
                throw NoPollResponse("the response is not a JSON object (RFC 8936, section 2.3)");
            }
        }
        if (sets is null)
        {
            if (!_options.AllowEmptyResponse)
            {
                throw NoPollResponse(empty ? "the response has no body (RFC 8936, section 2.3)" : "the response has no 'sets' member (RFC 8936, section 2.3)");
            }
            if (Interlocked.Exchange(ref _emptyResponseSeen, 1) == 0)
            {
                _logger.LogWarning("The poll endpoint answered {Answer}, which is taken for a response without SETs as configured."
                    + " RFC 8936, section 2.3 requires an empty 'sets' object; this is logged once.",
                    empty ? "without a body" : "without a 'sets' member");
            }
            return new PollResponse([], false);
        }
        return new PollResponse(sets, moreAvailable);
    }

    /// <summary>
    /// An answer that is no poll response, in the words of the poller: what the answer was is
    /// not quoted.
    /// </summary>
    private static SsfPollException NoPollResponse(string why)
    {
        return Failed("Poll request failed: " + why, 0, null);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri endpoint, string json, bool returnImmediately, string? accessToken,
            TimeSpan? timeout, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(JsonMediaType);
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        request.Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        if (timeout is { } remaining)
        {
            // the time the flush on stop has left, for the response as a whole (ResponseContentRead),
            // so that a transmitter that does not answer, or sends the head and then no body, holds
            // the shutdown up no longer than that
            using CancellationTokenSource flushEnded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            flushEnded.CancelAfter(remaining);
            try
            {
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, flushEnded.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The request was not answered within the " + remaining + " the flush had left", ex);
            }
        }
        if (!returnImmediately && _options.LongPollingHold is { } hold)
        {
            using CancellationTokenSource holdEnded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            holdEnded.CancelAfter(hold + LongPollMargin);
            try
            {
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, holdEnded.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The long poll was not answered within " + (hold + LongPollMargin), ex);
            }
        }
        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The access token goes to the endpoint, so the endpoint is held to the URI policy first.
    /// Checked once per endpoint: the supplier returns the same one request after request, and a
    /// changed endpoint or policy is checked again.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// if the endpoint does not pass; the poll fails and is tried again at the interval, and the
    /// message of the exception names the reason
    /// </exception>
    private void CheckEndpoint(Uri endpoint)
    {
        // compared by the string, as Uri.Equals ignores the fragment, which the policy refuses
        CheckedEndpoint candidate = new(endpoint.OriginalString, _options.UriPolicy);
        if (candidate.Equals(_checkedEndpoint))
        {
            return;
        }
        try
        {
            candidate.Policy.CheckEndpoint(endpoint, "The poll endpoint");
        }
        catch (ArgumentException ex)
        {
            // what the policy of easyssf says, which never names the URL: said by the poller, so
            // that it is what the log and the health show
            ArgumentException refused = new(ex.Message);
            Own.AddOrUpdate(refused, refused);
            throw refused;
        }
        _checkedEndpoint = candidate;
    }

    /// <summary>
    /// Sends the pending acknowledgements with requests that ask for no SETs, best effort: a
    /// request carries <see cref="SsfPollerOptions.MaxAckBatch">a batch</see>, so there are as many
    /// as it takes, until one fails, one leaves as many pending as there were or
    /// <see cref="SsfPollerOptions.FlushTimeout"/> is over, which is also the most a request waits
    /// for its response. What is left is sent with the next poll, by a store that outlives the
    /// process, or delivered again by the transmitter.
    /// </summary>
    private async Task FlushAcksAsync(CancellationToken cancellationToken)
    {
        bool locked = false;
        try
        {
            Uri? endpoint = _endpoint();
            string? key = AckKey(endpoint);
            if (key is null || await GetPendingAckCountAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return;
            }
            locked = _polling.Wait(0, CancellationToken.None);
            if (!locked)
            {
                return;
            }
            // real time, as the timeouts of the requests: a shutdown is not paced by a test clock
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int pending = _pendingAckCount;
            while (pending > 0)
            {
                TimeSpan remaining = _options.FlushTimeout - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }
                // also a poller that stops keeps to what the transmitter asked for with
                // Retry-After (RFC 9110, section 10.2.3): the acknowledgements stay pending
                if (Now < PausedUntil)
                {
                    _logger.LogDebug("Not acknowledging, the SSF transmitter asked to wait until {PausedUntil}", PausedUntil);
                    break;
                }
                await PollAsync(endpoint!, key, 0, true, remaining, cancellationToken).ConfigureAwait(false);
                int left = await GetPendingAckCountAsync(cancellationToken).ConfigureAwait(false);
                if (left >= pending)
                {
                    break;
                }
                pending = left;
            }
            if (pending > 0)
            {
                _logger.LogDebug("Stopping with {Pending} pending acknowledgement(s), they are sent with the next poll", pending);
            }
            else
            {
                _logger.LogDebug("Acknowledged the pending SETs before stopping");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // best effort: neither the transmitter nor a store that fails, a database that is
            // shutting down for instance, keeps the poller from stopping
            _logger.LogDebug("Could not acknowledge the pending SETs before stopping, they are sent with the next poll: {Reason}",
                ex.GetType().FullName);
        }
        finally
        {
            if (locked)
            {
                _polling.Release();
            }
        }
    }

    private string? AckKey(Uri? endpoint)
    {
        return _options.Transmitter ?? endpoint?.ToString();
    }

    private void PauseIfAsked(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        TimeSpan? pause = null;
        if ((status == 429 || status == 503) && response.Headers.RetryAfter?.Delta is { } retryAfter)
        {
            // a date instead of seconds is treated like no header
            pause = retryAfter;
        }
        if (pause is null && status == 429)
        {
            pause = _options.RateLimitFallback;
        }
        if (pause is { } value)
        {
            TimeSpan capped = (value < _options.MaxPause) ? value : _options.MaxPause;
            Volatile.Write(ref _pausedUntilTicks, (Now + capped).UtcTicks);
        }
    }

    public void Dispose()
    {
        _stopping?.Dispose();
        _polling.Dispose();
        _lifecycle.Dispose();
    }

    /// <summary>
    /// A report the poller keeps itself, and the key the store would keep it under: the
    /// transmitter or the endpoint.
    /// </summary>
    private sealed record UnstoredReport(string Key, SsfPendingAck Ack);

    /// <summary>
    /// What a poll response says: the SETs by the key they are listed under, in their order, and
    /// whether the transmitter has more.
    /// </summary>
    private sealed record PollResponse(IReadOnlyList<KeyValuePair<string, string>> Sets, bool MoreAvailable);

    private sealed record CheckedEndpoint(string Endpoint, SsfTransmitterUriPolicy Policy);

    /// <param name="Fetched">the number of SETs the transmitter returned</param>
    /// <param name="Settled">the number of them that were acknowledged or reported as invalid</param>
    /// <param name="IsSkipped">whether no request was sent</param>
    /// <param name="EndpointUnknown">whether that was because the poll endpoint is not known yet</param>
    private readonly record struct PollResult(int Fetched, int Settled, bool IsSkipped, bool EndpointUnknown)
    {
        public static PollResult Skipped { get; } = new(0, 0, true, false);

        public static PollResult NoEndpoint { get; } = new(0, 0, true, true);
    }
}
