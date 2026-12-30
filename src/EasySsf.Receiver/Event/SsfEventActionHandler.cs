using System.Collections.ObjectModel;

using EasySsf.Core.Event;

namespace EasySsf.Receiver.Event;

/// <summary>
/// Applies to every event of a SET the <see cref="ISsfEventAction">action</see> its type is
/// mapped to; an event of a type without an action is left to the other handlers.
/// </summary>
public sealed class SsfEventActionHandler : ISsfEventHandler
{
    /// <param name="actions">the action of each event type (alias or URI)</param>
    public SsfEventActionHandler(IEnumerable<KeyValuePair<string, ISsfEventAction>> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        Dictionary<string, ISsfEventAction> resolved = new(StringComparer.Ordinal);
        foreach ((string eventType, ISsfEventAction action) in actions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
            resolved[SsfEventTypes.Resolve(eventType)] = action ?? throw new ArgumentException("the action of " + eventType + " must not be null", nameof(actions));
        }
        Actions = new ReadOnlyDictionary<string, ISsfEventAction>(resolved);
    }

    /// <summary>
    /// The action of each event type, by its URI.
    /// </summary>
    public IReadOnlyDictionary<string, ISsfEventAction> Actions { get; }

    /// <summary>
    /// Reads what a configuration maps event types to, for an integration that has such a map in
    /// its settings: the event types by their URI and the names of the actions as actions have
    /// them, in lower case with hyphens (<c>LOGOUT_USER</c> is <c>logout-user</c>, see
    /// <see cref="SsfEventActions.Normalize"/>). An event type is named by its URI or alias, and
    /// an alias is found whatever its case is, as a configuration does not always keep it, an
    /// environment variable for instance (<see cref="SsfEventTypes.ResolveName"/>). Where two
    /// entries name one event type, the one in another case than the alias is written in goes
    /// before the one that writes it as it is, a default for instance, and otherwise the later
    /// one. An entry without an action is left out.
    /// </summary>
    /// <param name="configured">the name of an action by event type, as the configuration has them</param>
    /// <returns>
    /// the name of the action of each event type URI, in the order of the configuration; an action
    /// that does nothing, <c>ignore</c>, is an entry like any other, for the integration to take
    /// out
    /// </returns>
    /// <exception cref="SsfUnknownEventTypeException">if a key is no event type, neither a URI nor an alias, so that a mapping for nothing is noticed</exception>
    public static IReadOnlyDictionary<string, string> ResolveActionNames(IEnumerable<KeyValuePair<string, string>> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        OrderedDictionary<string, string> resolved = new(StringComparer.Ordinal);
        // what is written in another case came from where the case is not kept, the environment,
        // which is to win over a file and over the defaults. An event type keeps the place of its
        // first entry, whichever entry says what it does
        HashSet<string> inAnotherCase = new(StringComparer.Ordinal);
        foreach ((string eventType, string action) in configured)
        {
            string uri = SsfEventTypes.ResolveName(eventType) ?? throw new SsfUnknownEventTypeException(eventType, action);
            if (string.IsNullOrWhiteSpace(action))
            {
                continue;
            }
            bool asWritten = uri == SsfEventTypes.Resolve(eventType);
            if (asWritten && inAnotherCase.Contains(uri))
            {
                continue;
            }
            if (!asWritten)
            {
                inAnotherCase.Add(uri);
            }
            // set in its place if the event type has one already
            resolved[uri] = SsfEventActions.Normalize(action);
        }
        return resolved;
    }

    /// <inheritdoc/>
    public async Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventContext);
        if (Actions.Count == 0)
        {
            return;
        }
        foreach (ISsfEvent ssfEvent in eventContext.Events)
        {
            if (Actions.TryGetValue(ssfEvent.EventType, out ISsfEventAction? action))
            {
                await action.ApplyAsync(ssfEvent, eventContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// A configuration maps something to an action that is no event type. It names the entry, so that
/// an integration can say which of its settings is wrong.
/// </summary>
public sealed class SsfUnknownEventTypeException : ArgumentException
{
    internal SsfUnknownEventTypeException(string eventType, string? action)
        : base($"'{eventType}' is no event type: neither the URI of one nor an alias")
    {
        EventType = eventType;
        Action = action;
    }

    /// <summary>
    /// The key of the entry, as the configuration has it.
    /// </summary>
    public string EventType { get; }

    /// <summary>
    /// The action the entry maps it to, as the configuration has it.
    /// </summary>
    public string? Action { get; }
}
