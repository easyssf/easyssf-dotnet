using EasySsf.Core.Event;

namespace EasySsf.Receiver.Event;

/// <summary>
/// Something an application does when an event arrives, under a name the configuration maps event
/// types to: "this event logs the user out, that one is only logged". An integration brings
/// actions of its own under their names, and an application adds others, or replaces one by an
/// action of the same name.
/// <para>
/// What <see cref="ISsfEventHandler"/> says about handling at least once holds here as well: an
/// action is idempotent, and one that throws has the SET delivered again.
/// </para>
/// </summary>
public interface ISsfEventAction
{
    /// <summary>
    /// The name the configuration refers to the action by, in lower case with hyphens,
    /// <c>require-authentication</c> for instance; see <see cref="SsfEventActions.Normalize"/>.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Applies the action to one event of a SET.
    /// </summary>
    /// <param name="ssfEvent">the event, with the accessors of its type</param>
    /// <param name="eventContext">
    /// the SET the event came in: its subject, issuer and <c>jti</c>, and the issuers its
    /// transmitter is responsible for
    /// </param>
    /// <param name="cancellationToken">cancels the action</param>
    Task ApplyAsync(ISsfEvent ssfEvent, SsfEventContext eventContext, CancellationToken cancellationToken = default);
}

/// <summary>
/// The names of the actions the library knows, and how a name is read from a configuration.
/// </summary>
public static class SsfEventActions
{
    /// <summary>
    /// The session the event names is ended; if the event names a user and no session, all
    /// sessions of that user are.
    /// </summary>
    public const string TerminateSession = "terminate-session";

    /// <summary>
    /// All sessions of the user the event names are ended, whatever session it names besides. If
    /// it names a session and no user, that session is ended.
    /// </summary>
    public const string LogoutUser = "logout-user";

    /// <summary>
    /// The user of the session the event names has to log in again, or of all sessions of the
    /// user if it names none: the login is taken out of the session, and what else the session
    /// holds stays.
    /// </summary>
    public const string RequireAuthentication = "require-authentication";

    /// <summary>
    /// The event and its subject are logged and nothing else is done: to see what a transmitter
    /// sends before acting on it. No action for sessions: <see cref="SsfLoggingEventAction"/>
    /// applies it in any application.
    /// </summary>
    public const string Log = "log";

    /// <summary>
    /// Nothing is done, which also takes a default away.
    /// </summary>
    public const string Ignore = "ignore";

    /// <summary>
    /// The actions on the sessions of an application, which
    /// <see cref="Session.SsfSessionTerminationEventHandler"/> applies.
    /// </summary>
    public static IReadOnlyList<string> SessionActions { get; } = [TerminateSession, LogoutUser, RequireAuthentication];

    /// <summary>
    /// The name of an action as a configuration may write it, in the form the names are compared
    /// in: lower case with hyphens. <c>TerminateSession</c>, <c>TERMINATE_SESSION</c> and
    /// <c>terminate-session</c> are one name.
    /// </summary>
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string trimmed = name.Trim();
        System.Text.StringBuilder normalized = new(trimmed.Length + 4);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c is '_' or '-' or ' ')
            {
                normalized.Append('-');
                continue;
            }
            // a capital after a lower case letter starts a word: TerminateSession
            if (char.IsUpper(c) && i > 0 && char.IsLower(trimmed[i - 1]))
            {
                normalized.Append('-');
            }
            normalized.Append(char.ToLowerInvariant(c));
        }
        return normalized.ToString();
    }
}
