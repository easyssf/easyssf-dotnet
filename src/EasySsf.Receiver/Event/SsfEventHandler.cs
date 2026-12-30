using EasySsf.Core.Event;

namespace EasySsf.Receiver.Event;

/// <summary>
/// Creates <see cref="ISsfEventHandler"/>s from delegates.
/// </summary>
public static class SsfEventHandler
{
    /// <summary>
    /// A handler that invokes the delegate for every SET.
    /// </summary>
    public static ISsfEventHandler Of(Func<SsfEventContext, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new DelegateHandler(handler, null);
    }

    /// <summary>
    /// A handler that invokes the delegate for every SET that contains an event of the given type.
    /// </summary>
    /// <param name="aliasOrUri">an alias such as <c>CaepSessionRevoked</c> or an event type URI</param>
    /// <param name="handler">the handler</param>
    public static ISsfEventHandler For(string aliasOrUri, Func<SsfEventContext, CancellationToken, Task> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrUri);
        ArgumentNullException.ThrowIfNull(handler);
        return new DelegateHandler(handler, SsfEventTypes.Resolve(aliasOrUri));
    }

    /// <summary>
    /// A handler for the events of one type, which is called once for each such event of a SET
    /// and not at all for a SET without one:
    /// <code>
    /// SsfEventHandler.ForEvents&lt;SsfCaepEvent&gt;((caepEvent, context, cancellationToken) =&gt; ...);
    /// </code>
    /// What <see cref="ISsfEventHandler"/> says about handling at least once holds here as well:
    /// a handler that throws has the SET delivered again, with all its events.
    /// </summary>
    /// <typeparam name="T">
    /// the type of the events: a family, or <see cref="SsfGenericEvent"/> for the event types that
    /// have no model, those of the application among them, which are told by their
    /// <see cref="ISsfEvent.EventType"/>
    /// </typeparam>
    /// <exception cref="ArgumentException">
    /// for a type the receiver makes no events of, one of the application's own that implements
    /// <see cref="ISsfEvent"/> for instance: its handler would never be called
    /// </exception>
    /// <param name="handler">handles each of them, with the SET it came in: its subject, issuer and <c>jti</c></param>
    /// <seealso cref="SsfEventContext.EventsOf{T}"/>
    public static ISsfEventHandler ForEvents<T>(Func<T, SsfEventContext, CancellationToken, Task> handler)
        where T : ISsfEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        SsfEventContext.RequireEventType<T>();
        return new TypedHandler<T>(handler);
    }

    private sealed class TypedHandler<T>(Func<T, SsfEventContext, CancellationToken, Task> handler) : ISsfEventHandler
        where T : ISsfEvent
    {
        public async Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
        {
            foreach (T ssfEvent in eventContext.EventsOf<T>())
            {
                await handler(ssfEvent, eventContext, cancellationToken).ConfigureAwait(false);
            }
        }

        public override string ToString()
        {
            return "SsfEventHandler.ForEvents<" + typeof(T).Name + ">";
        }
    }

    private sealed class DelegateHandler(Func<SsfEventContext, CancellationToken, Task> handler, string? eventType)
        : ISsfEventHandler
    {
        public Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
        {
            if (eventType is not null && !eventContext.HasEvent(eventType))
            {
                return Task.CompletedTask;
            }
            return handler(eventContext, cancellationToken);
        }

        public override string ToString()
        {
            return (eventType is null) ? "SsfEventHandler.Of" : "SsfEventHandler.For(" + SsfEventTypes.AliasOf(eventType) + ")";
        }
    }
}
