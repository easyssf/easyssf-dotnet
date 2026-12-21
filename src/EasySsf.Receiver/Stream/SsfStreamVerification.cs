using System.Text.Json;

using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Set;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Stream;

/// <summary>
/// Validates stream verification events (SSF 1.0, section 8.1.4.1) and keeps track of the
/// verifications this receiver requested.
/// <para>
/// A verification event has to be about the stream of the receiver: its <c>sub_id</c> is an
/// <c>opaque</c> identifier with the identifier of the stream. If it echoes a <c>state</c>, that
/// has to be a state the receiver sent with a verification request that was not answered yet, or
/// was answered a moment ago: the SET that answered it is delivered again when a handler failed on
/// it. An event without <c>state</c> was initiated by the transmitter and is accepted.
/// </para>
/// <para>
/// A verification request is waited for <see cref="PendingStateLifetime">5 minutes</see>. The
/// states are kept in memory, so with several instances the answer may arrive at another one than
/// the instance that asked; that instance must not reject the verification events that follow for
/// good.
/// </para>
/// </summary>
public sealed class SsfStreamVerification : ISsfStreamVerification
{
    /// <summary>
    /// More verification requests than that are not waited for at a time.
    /// </summary>
    internal const int MaxPendingStates = 100;

    private readonly Lock _states = new();

    /// <summary>
    /// The states of the verification requests not answered yet, with when they expire.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _pendingStates = new(StringComparer.Ordinal);

    /// <summary>
    /// The states of the verification requests that were answered, with when they expire: the SET
    /// that answered a request is delivered again when a handler failed on it, or as a duplicate,
    /// and is not to be rejected for a state that was used up.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _answeredStates = new(StringComparer.Ordinal);

    private TimeSpan _pendingStateLifetime = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger;

    public SsfStreamVerification(ILogger<SsfStreamVerification>? logger = null)
    {
        _logger = logger ?? NullLogger<SsfStreamVerification>.Instance;
    }

    /// <summary>
    /// Supplies the identifier of the stream of this receiver, <see langword="null"/> as long as it
    /// is not known. The subject of verification events is not checked while it is unknown.
    /// </summary>
    public Func<string?> StreamId { get; set; } = () => null;

    /// <summary>
    /// Whether a verification event with a <c>state</c> is rejected when the receiver is not
    /// waiting for the answer to a verification request. By default such an event is accepted,
    /// since some transmitters add a state to the verification events they initiate themselves.
    /// </summary>
    public bool RejectUnrequestedState { get; set; }

    /// <summary>
    /// How long the answer to a verification request is waited for, 5 minutes by default.
    /// Afterwards its state is forgotten: a verification event that echoes it is treated like one
    /// with a state the receiver did not ask for, and the request no longer makes the receiver
    /// reject events with another state.
    /// </summary>
    public TimeSpan PendingStateLifetime
    {
        get => _pendingStateLifetime;
        set => _pendingStateLifetime = (value > TimeSpan.Zero) ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "PendingStateLifetime must be positive");
    }

    /// <summary>
    /// The clock the lifetime of a verification request is measured by.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Creates a state for a verification request and remembers it until the verification event
    /// that echoes it arrived, or until the <see cref="PendingStateLifetime">lifetime</see> of the
    /// request is over. Of more than 100 requests waited for at a time, the oldest are forgotten.
    /// </summary>
    public string NewState()
    {
        string state = Guid.NewGuid().ToString();
        lock (_states)
        {
            ForgetExpiredStates();
            // the request that was sent first is the least likely to be answered still
            MakeRoom(_pendingStates);
            _pendingStates[state] = TimeProvider.GetUtcNow() + _pendingStateLifetime;
        }
        return state;
    }

    private static void MakeRoom(Dictionary<string, DateTimeOffset> states)
    {
        while (states.Count >= MaxPendingStates)
        {
            states.Remove(states.MinBy(state => state.Value).Key);
        }
    }

    private void ForgetExpiredStates()
    {
        DateTimeOffset now = TimeProvider.GetUtcNow();
        foreach (Dictionary<string, DateTimeOffset> states in new[] { _pendingStates, _answeredStates })
        {
            foreach (string expired in states.Where(state => state.Value <= now).Select(state => state.Key).ToList())
            {
                states.Remove(expired);
            }
        }
    }

    /// <summary>
    /// Asks the transmitter to send a verification event on the stream.
    /// </summary>
    /// <returns>the state the verification event has to echo</returns>
    public async Task<string> RequestVerificationAsync(SsfStreamClient streamClient, string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamClient);
        string state = NewState();
        try
        {
            await streamClient.RequestVerificationAsync(streamId, state, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_states)
            {
                _pendingStates.Remove(state);
            }
            throw;
        }
        return state;
    }

    /// <summary>
    /// Whether a verification request was sent that has not been answered yet.
    /// </summary>
    public bool IsPending
    {
        get
        {
            lock (_states)
            {
                ForgetExpiredStates();
                return _pendingStates.Count > 0;
            }
        }
    }

    /// <summary>
    /// Validates the verification event of a SET, if it has one.
    /// </summary>
    /// <exception cref="SsfSetVerificationException">
    /// if the event is about another stream or echoes a state that is not expected
    /// </exception>
    public void Validate(SsfEventContext eventContext)
    {
        ArgumentNullException.ThrowIfNull(eventContext);
        if (!eventContext.HasEvent(SsfEventTypes.SsfStreamVerification))
        {
            return;
        }
        string? expectedStreamId = StreamId();
        JsonElement? subjectId = eventContext.EventToken.SubjectId;
        // SSF 1.0 8.1.4.1: the sub_id of a verification event is opaque and names the stream
        if (expectedStreamId is not null && (subjectId is null || subjectId.Value.StringMember("format") != "opaque"
                || subjectId.Value.StringMember("id") != expectedStreamId))
        {
            throw new SsfSetVerificationException(SsfSetVerificationException.InvalidRequest,
                "The verification event is not about the stream of this receiver");
        }
        string? state = eventContext.EventFor(SsfEventTypes.SsfStreamVerification)?.TextMember("state");
        if (state is null)
        {
            return;
        }
        lock (_states)
        {
            ForgetExpiredStates();
            if (_pendingStates.Remove(state))
            {
                MakeRoom(_answeredStates);
                _answeredStates[state] = TimeProvider.GetUtcNow() + _pendingStateLifetime;
                return;
            }
            if (_answeredStates.ContainsKey(state))
            {
                // the SET that answered the request, delivered again
                return;
            }
            if (_pendingStates.Count > 0 || RejectUnrequestedState)
            {
                throw new SsfSetVerificationException(SsfSetVerificationException.InvalidState,
                    "The state of the verification event is not the one this receiver sent");
            }
        }
        _logger.LogDebug("Accepting a verification event with a state although no verification was requested");
    }
}
