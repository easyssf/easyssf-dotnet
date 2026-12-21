using EasySsf.Core.Event;
using EasySsf.Receiver.Event;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Revocation;

/// <summary>
/// Records the session or subject of revocation events (by default CAEP <c>session-revoked</c>) in
/// the <see cref="ISsfTokenRevocationStore"/>.
/// <para>
/// A session event (CAEP <c>session-revoked</c>) that names a session revokes the tokens of that
/// session; if it only names a user, all tokens of that user issued up to the time of the event. A
/// user event (CAEP <c>credential-change</c> or RISC <c>account-disabled</c> for instance) is about
/// the user even if its subject names a session as well: it revokes all tokens of the user issued
/// up to the time of the event, and the session only where the subject tells no user.
/// </para>
/// <para>
/// Tokens are revoked at the issuer the subject names, else at the transmitter, and only at an
/// issuer the transmitter is responsible for (<see cref="SsfEventContext.SubjectIssuers"/>): an
/// event whose subject names another issuer is ignored.
/// </para>
/// </summary>
public sealed class SsfTokenRevocationEventHandler : ISsfEventHandler
{
    private readonly ISsfTokenRevocationStore _revocationStore;

    private readonly IReadOnlyList<string> _sessionEventTypes;

    private readonly IReadOnlyList<string> _userEventTypes;

    private readonly ILogger _logger;

    /// <param name="revocationStore">records the revocations</param>
    /// <param name="eventTypes">
    /// the event types (alias or URI) that revoke the tokens of the session their subject names, or
    /// of the user if it names no session. Without <paramref name="userEventTypes"/> these are all
    /// the event types that revoke tokens: CAEP <c>session-revoked</c> is taken as a session event
    /// then, every other as a user event
    /// </param>
    /// <param name="userEventTypes">
    /// the event types (alias or URI) that revoke the tokens of the user of their subject, whether
    /// or not it names a session; <see langword="null"/> to tell them from
    /// <paramref name="eventTypes"/>, empty for none
    /// </param>
    /// <param name="logger">logs the revocations, nothing if <see langword="null"/></param>
    public SsfTokenRevocationEventHandler(ISsfTokenRevocationStore revocationStore, IEnumerable<string> eventTypes,
            IEnumerable<string>? userEventTypes = null, ILogger<SsfTokenRevocationEventHandler>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(revocationStore);
        ArgumentNullException.ThrowIfNull(eventTypes);
        _revocationStore = revocationStore;
        List<string> resolved = eventTypes.Select(SsfEventTypes.Resolve).ToList();
        if (userEventTypes is null)
        {
            // one list: only session-revoked is about a session
            _sessionEventTypes = resolved.Where(eventType => eventType == SsfEventTypes.CaepSessionRevoked).ToList().AsReadOnly();
            _userEventTypes = resolved.Where(eventType => eventType != SsfEventTypes.CaepSessionRevoked).ToList().AsReadOnly();
        }
        else
        {
            _sessionEventTypes = resolved.AsReadOnly();
            _userEventTypes = userEventTypes.Select(SsfEventTypes.Resolve).ToList().AsReadOnly();
        }
        _logger = logger ?? NullLogger<SsfTokenRevocationEventHandler>.Instance;
    }

    public async Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventContext);
        foreach (string eventType in _sessionEventTypes)
        {
            if (eventContext.HasEvent(eventType))
            {
                await RevokeAsync(eventContext, eventType, eventContext.SubjectFor(eventType), cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (string eventType in _userEventTypes)
        {
            if (eventContext.HasEvent(eventType))
            {
                SsfSubject subject = eventContext.SubjectFor(eventType);
                // widened to the user where the subject tells one; a subject that only names a
                // session still revokes that
                SsfSubject user = subject.WithoutSession();
                await RevokeAsync(eventContext, eventType, (user.Subject is not null) ? user : subject, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RevokeAsync(SsfEventContext eventContext, string eventType, SsfSubject subject, CancellationToken cancellationToken)
    {
        DateTimeOffset revokedAt = eventContext.EventTimestamp(eventType);
        string alias = SsfEventTypes.AliasOf(eventType);
        string transmitter = eventContext.EventToken.Iss;
        if (subject.SessionId is { } sessionId)
        {
            string issuer = subject.Session!.Issuer ?? IssuerOf(subject.User, transmitter);
            if (!IsSubjectIssuer(eventContext, alias, issuer))
            {
                return;
            }
            await _revocationStore.RevokeSessionAsync(issuer, sessionId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Event}: revoked access tokens of session {SessionId} at {Issuer}", alias, sessionId, issuer);
        }
        else if (subject.Subject is { } userSubject)
        {
            string issuer = IssuerOf(subject.UserIdentifier, transmitter);
            if (!IsSubjectIssuer(eventContext, alias, issuer))
            {
                return;
            }
            await _revocationStore.RevokeSubjectAsync(issuer, userSubject, revokedAt, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Event}: revoked access tokens of subject {Subject} at {Issuer}", alias, userSubject, issuer);
        }
        else if (subject.OpaqueId is { } opaqueId)
        {
            // an opaque identifier does not tell whether it names a session or a user
            await _revocationStore.RevokeSessionAsync(transmitter, opaqueId, cancellationToken).ConfigureAwait(false);
            await _revocationStore.RevokeSubjectAsync(transmitter, opaqueId, revokedAt, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Event}: revoked access tokens of session or subject {Id} at {Issuer}", alias, opaqueId, transmitter);
        }
        else
        {
            _logger.LogWarning("{Event} event of SET {Jti} has no subject that identifies a session or user by sid or sub, no tokens were revoked",
                alias, eventContext.EventToken.Jti);
        }
    }

    /// <summary>
    /// Whether the transmitter of the event may revoke tokens of the given issuer: its own, or one
    /// it was given besides (<see cref="SsfEventContext.SubjectIssuers"/>). The signature of a SET
    /// proves who sent it, not that the sender is responsible for the subject.
    /// </summary>
    private bool IsSubjectIssuer(SsfEventContext eventContext, string alias, string issuer)
    {
        if (eventContext.SubjectIssuers.Contains(issuer))
        {
            return true;
        }
        _logger.LogWarning("{Event} event of SET {Jti} names a subject of {Issuer}, which the transmitter {Transmitter}"
            + " is not responsible for, no tokens were revoked", alias, eventContext.EventToken.Jti, issuer, eventContext.EventToken.Iss);
        return false;
    }

    /// <summary>
    /// The issuer of the tokens an identifier refers to: the one of an <c>iss_sub</c> identifier,
    /// else the transmitter that sent the event. For a session, the issuer of the user it belongs to
    /// counts as well.
    /// </summary>
    private static string IssuerOf(SsfSubjectIdentifier? identifier, string transmitter)
    {
        return identifier?.Issuer ?? transmitter;
    }
}
