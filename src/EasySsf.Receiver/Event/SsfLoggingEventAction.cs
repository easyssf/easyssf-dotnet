using EasySsf.Core.Event;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Event;

/// <summary>
/// Logs an event with its subject and does nothing else itself: the action <c>log</c>, to see what
/// a transmitter sends before acting on it. It applies in any application, one that has no
/// sessions as well, a resource server for instance. Other handlers still see the event: the
/// token revocation handler revokes tokens on a session revoked event whatever this action is
/// mapped to. A subclass says what is logged of a subject with
/// <see cref="Describe"/>, to leave out an identifier that is not to reach a log for instance.
/// </summary>
public class SsfLoggingEventAction : ISsfEventAction
{
    private readonly ILogger _logger;

    /// <param name="logger">where the events are logged, nowhere if <see langword="null"/></param>
    public SsfLoggingEventAction(ILogger<SsfLoggingEventAction>? logger = null)
    {
        _logger = logger ?? NullLogger<SsfLoggingEventAction>.Instance;
    }

    /// <summary>
    /// <see cref="SsfEventActions.Log"/>.
    /// </summary>
    public string Name => SsfEventActions.Log;

    /// <inheritdoc/>
    public Task ApplyAsync(ISsfEvent ssfEvent, SsfEventContext eventContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ssfEvent);
        ArgumentNullException.ThrowIfNull(eventContext);
        _logger.LogInformation("{Event} event of SET {Jti} about {Subject}: logged by the action '{Action}'",
            SsfEventTypes.AliasOf(ssfEvent.EventType), eventContext.EventToken.Jti, Describe(eventContext.SubjectFor(ssfEvent.EventType)), Name);
        return Task.CompletedTask;
    }

    /// <summary>
    /// What the log says of the subject of an event: its session, else its user, else its opaque
    /// id.
    /// </summary>
    /// <param name="subject">the subject of the event, empty if the SET names none</param>
    /// <returns>the text that follows "about" in the log message</returns>
    protected virtual string Describe(SsfSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.IsEmpty)
        {
            return "no subject";
        }
        if (subject.SessionId is { } sessionId)
        {
            return "session " + sessionId;
        }
        if (subject.UserIdentifier is { } user)
        {
            return "user " + (user.Value ?? user.Format);
        }
        return "session or subject " + subject.OpaqueId;
    }
}
