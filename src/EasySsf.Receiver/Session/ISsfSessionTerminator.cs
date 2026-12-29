using EasySsf.Core.Event;

namespace EasySsf.Receiver.Session;

/// <summary>
/// Terminates the local sessions of a subject. Implement it for sessions the application keeps
/// server-side, for example in a ticket store or a distributed cache; stateless authentication
/// cookies are rejected on their next request through the <c>ISsfTokenRevocationStore</c> instead.
/// </summary>
public interface ISsfSessionTerminator
{
    /// <summary>
    /// Terminates the sessions that belong to the given subject: the session with the subject's
    /// session identifier if it has one, otherwise all sessions of its user.
    /// </summary>
    /// <returns>the number of terminated sessions</returns>
    ValueTask<int> TerminateSessionsAsync(SsfSubject subject, CancellationToken cancellationToken = default);

    /// <summary>
    /// Terminates the sessions that belong to the given subject among those of users of the given
    /// issuers, the issuers the transmitter of the event is responsible for
    /// (<c>SsfEventContext.SubjectIssuers</c>). This is what
    /// <see cref="SsfSessionTerminationEventHandler"/> calls.
    /// <para>
    /// The default does not know the issuer of a session and terminates the sessions of the subject
    /// whatever their issuer. Implement it where sessions of users of several issuers exist, of
    /// several identity providers or tenants: a subject that names no issuer, an email address or a
    /// session identifier for instance, otherwise ends the sessions of a user of another issuer as
    /// well. <see cref="SsfSubjectClaimsMatcher"/> matches within issuers.
    /// </para>
    /// </summary>
    /// <param name="subject">the subject of the event</param>
    /// <param name="issuers">the issuers whose sessions may be terminated</param>
    /// <param name="cancellationToken">cancels the termination</param>
    /// <returns>the number of terminated sessions</returns>
    ValueTask<int> TerminateSessionsAsync(SsfSubject subject, IReadOnlyCollection<string> issuers, CancellationToken cancellationToken = default)
    {
        return TerminateSessionsAsync(subject, cancellationToken);
    }

    /// <summary>
    /// Makes the users of the sessions that belong to the given subject log in again, without
    /// ending their sessions: the session with the subject's session identifier if it has one,
    /// otherwise all sessions of its user, among those of users of the given issuers. What a
    /// session holds besides the login stays, a cart or a form that was begun; the next request
    /// finds nobody logged in.
    /// <para>
    /// The default ends the sessions, which is the safe answer of a terminator that cannot take
    /// the login out of a session: nobody stays logged in who should not.
    /// </para>
    /// </summary>
    /// <param name="subject">the subject of the event</param>
    /// <param name="issuers">the issuers whose sessions may be changed</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>the number of sessions whose user has to log in again</returns>
    ValueTask<int> RequireAuthenticationAsync(SsfSubject subject, IReadOnlyCollection<string> issuers, CancellationToken cancellationToken = default)
    {
        return TerminateSessionsAsync(subject, issuers, cancellationToken);
    }
}
