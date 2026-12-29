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
