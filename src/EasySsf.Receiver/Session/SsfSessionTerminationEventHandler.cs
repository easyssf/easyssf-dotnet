using EasySsf.Core.Event;
using EasySsf.Receiver.Event;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Session;

/// <summary>
/// Terminates local sessions in reaction to security events.
/// <para>
/// Session events (by default CAEP <c>session-revoked</c>) terminate the session named by the event,
/// or all sessions of its user if it names no session. User events (by default CAEP
/// <c>credential-change</c>) always terminate all sessions of the user.
/// </para>
/// <para>
/// Only sessions of users of the issuers the transmitter is responsible for are terminated
/// (<see cref="SsfEventContext.SubjectIssuers"/>): an event whose subject names another issuer is
/// ignored, and the <see cref="ISsfSessionTerminator"/> is given the issuers for the subjects that
/// name none.
/// </para>
/// </summary>
public sealed class SsfSessionTerminationEventHandler : ISsfEventHandler
{
    private readonly ISsfSessionTerminator _sessionTerminator;

    private readonly IReadOnlyList<string> _sessionEventTypes;

    private readonly IReadOnlyList<string> _userEventTypes;

    private readonly IReadOnlyList<string> _reauthenticationEventTypes;

    private readonly IReadOnlyList<string> _loggedEventTypes;

    private readonly ILogger _logger;

    /// <param name="sessionTerminator">terminates the sessions</param>
    /// <param name="sessionEventTypes">the event types (alias or URI) that terminate the sessions of their subject</param>
    /// <param name="userEventTypes">the event types (alias or URI) that terminate all sessions of their subject's user</param>
    /// <param name="logger">logs the terminations, nothing if <see langword="null"/></param>
    public SsfSessionTerminationEventHandler(ISsfSessionTerminator sessionTerminator, IEnumerable<string> sessionEventTypes,
            IEnumerable<string> userEventTypes, ILogger<SsfSessionTerminationEventHandler>? logger = null)
        : this(sessionTerminator, new SsfSessionTerminationEventTypes
        {
            SessionEventTypes = [.. sessionEventTypes ?? throw new ArgumentNullException(nameof(sessionEventTypes))],
            UserEventTypes = [.. userEventTypes ?? throw new ArgumentNullException(nameof(userEventTypes))],
        }, logger)
    {
    }

    /// <param name="sessionTerminator">ends sessions, and takes the login out of them</param>
    /// <param name="eventTypes">which event types do what to the sessions</param>
    /// <param name="logger">logs what was done, nothing if <see langword="null"/></param>
    public SsfSessionTerminationEventHandler(ISsfSessionTerminator sessionTerminator, SsfSessionTerminationEventTypes eventTypes,
            ILogger<SsfSessionTerminationEventHandler>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(sessionTerminator);
        ArgumentNullException.ThrowIfNull(eventTypes);
        _sessionTerminator = sessionTerminator;
        _sessionEventTypes = Resolve(eventTypes.SessionEventTypes);
        _userEventTypes = Resolve(eventTypes.UserEventTypes);
        _reauthenticationEventTypes = Resolve(eventTypes.ReauthenticationEventTypes);
        _loggedEventTypes = Resolve(eventTypes.LoggedEventTypes);
        _logger = logger ?? NullLogger<SsfSessionTerminationEventHandler>.Instance;
    }

    private static IReadOnlyList<string> Resolve(IEnumerable<string> eventTypes)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        return eventTypes.Select(SsfEventTypes.Resolve).ToList().AsReadOnly();
    }

    /// <inheritdoc/>
    public async Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventContext);
        foreach (string eventType in _sessionEventTypes)
        {
            // an event type of both lists ends the session it names and the sessions of the
            // user, both below
            if (!_userEventTypes.Contains(eventType) && eventContext.HasEvent(eventType))
            {
                await ApplyAsync(eventContext, eventType, eventContext.SubjectFor(eventType), false, cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (string eventType in _userEventTypes)
        {
            if (eventContext.HasEvent(eventType))
            {
                SsfSubject subject = eventContext.SubjectFor(eventType);
                // the session the event names first, by itself: it is ended whether or not the
                // receiver finds the user of the event in it, and it is all there is to end for
                // an event that names no user
                if (subject.Session is not null)
                {
                    await ApplyAsync(eventContext, eventType, subject, false, cancellationToken).ConfigureAwait(false);
                }
                if (subject.HasUser || subject.Session is null)
                {
                    await ApplyAsync(eventContext, eventType, subject.WithoutSession(), false, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        foreach (string eventType in _reauthenticationEventTypes)
        {
            if (eventContext.HasEvent(eventType))
            {
                await ApplyAsync(eventContext, eventType, eventContext.SubjectFor(eventType), true, cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (string eventType in _loggedEventTypes)
        {
            if (eventContext.HasEvent(eventType))
            {
                _logger.LogInformation("{Event} event of SET {Jti} about {Subject}: logged, no session was ended",
                    SsfEventTypes.AliasOf(eventType), eventContext.EventToken.Jti, Describe(eventContext.SubjectFor(eventType)));
            }
        }
    }

    private async Task ApplyAsync(SsfEventContext eventContext, string eventType, SsfSubject subject, bool reauthenticate,
            CancellationToken cancellationToken)
    {
        string alias = SsfEventTypes.AliasOf(eventType);
        if (subject.IsEmpty)
        {
            _logger.LogWarning("{Event} event of SET {Jti} has no subject that identifies a session or user, no sessions were terminated",
                alias, eventContext.EventToken.Jti);
            return;
        }
        IReadOnlyList<string> issuers = eventContext.SubjectIssuers;
        // the issuer the subject names: the one of its session or, as a session belongs to its
        // user, of the user
        string? issuer = subject.Session?.Issuer ?? subject.Issuer;
        if (issuer is not null && !issuers.Contains(issuer))
        {
            // the signature of the SET proves who sent it, not that the sender is responsible for
            // the subject
            _logger.LogWarning("{Event} event of SET {Jti} names a subject of {Issuer}, which the transmitter {Transmitter}"
                + " is not responsible for, no sessions were terminated", alias, eventContext.EventToken.Jti, issuer, eventContext.EventToken.Iss);
            return;
        }
        if (reauthenticate)
        {
            int sessions = await _sessionTerminator.RequireAuthenticationAsync(subject, issuers, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Event}: {Count} session(s) of {Subject} have to log in again", alias, sessions, Describe(subject));
            return;
        }
        int terminated = await _sessionTerminator.TerminateSessionsAsync(subject, issuers, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("{Event}: terminated {Count} session(s) of {Subject}", alias, terminated, Describe(subject));
    }

    private static string Describe(SsfSubject subject)
    {
        if (subject.SessionId is { } sessionId)
        {
            return "session " + sessionId;
        }
        SsfSubjectIdentifier? user = subject.UserIdentifier;
        if (user is not null)
        {
            return "user " + (user.Value ?? user.Format);
        }
        return "session or subject " + subject.OpaqueId;
    }
}

/// <summary>
/// Which event types do what to the sessions of an application, for
/// <see cref="SsfSessionTerminationEventHandler"/>. An event type is an alias or a URI; a type
/// that is named for nothing does nothing.
/// </summary>
public sealed class SsfSessionTerminationEventTypes
{
    /// <summary>
    /// The event types that end the session their subject names, or all sessions of its user if
    /// it names none.
    /// </summary>
    public IReadOnlyList<string> SessionEventTypes { get; init; } = [];

    /// <summary>
    /// The event types that end all sessions of the user their subject names, and the session it
    /// names besides, by itself.
    /// </summary>
    public IReadOnlyList<string> UserEventTypes { get; init; } = [];

    /// <summary>
    /// The event types that make the user of the session their subject names log in again, or of
    /// all sessions of its user if it names none, without ending the sessions, see
    /// <see cref="ISsfSessionTerminator.RequireAuthenticationAsync"/>.
    /// </summary>
    public IReadOnlyList<string> ReauthenticationEventTypes { get; init; } = [];

    /// <summary>
    /// The event types that are logged with their subject and change nothing: to see what a
    /// transmitter sends before acting on it.
    /// </summary>
    public IReadOnlyList<string> LoggedEventTypes { get; init; } = [];
}
