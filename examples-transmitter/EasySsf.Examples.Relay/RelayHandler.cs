using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Receiver.Event;
using EasySsf.Transmitter;

namespace EasySsf.Examples.Relay;

/// <summary>
/// Passes the events the application receives on to its own streams. What goes out is a SET of
/// this application: its issuer, its key, the audience of each of its receivers. The services
/// behind it trust the relay and need not know where an event came from.
/// </summary>
public sealed class RelayHandler(SsfTransmitter transmitter, ILogger<RelayHandler> logger) : ISsfEventHandler
{
    public async Task HandleAsync(SsfEventContext eventContext, CancellationToken cancellationToken = default)
    {
        foreach (ISsfEvent ssfEvent in eventContext.Events)
        {
            // the verification of the stream this application has is not news for its receivers,
            // and what it does not offer nobody asked it for
            if (ssfEvent is SsfStreamEvent || !transmitter.EventsSupported.Contains(ssfEvent.EventType))
            {
                continue;
            }
            SsfSubject subject = eventContext.SubjectFor(ssfEvent.EventType);
            if (subject.IsEmpty)
            {
                logger.LogWarning("{Event} of SET {Jti} has no subject and is not passed on", ssfEvent.Alias() ?? ssfEvent.EventType,
                    eventContext.EventToken.Jti);
                continue;
            }
            // a SET that is delivered again is handled again: under the key of what was received,
            // the event is queued once for a stream. The txn says that the SETs are of one occurrence
            SsfPublication publication = new(eventContext.EventToken.Txn, eventContext.IdempotencyKey + " " + ssfEvent.EventType);
            int streams = await transmitter.PublishAsync(ssfEvent, subject, publication, cancellationToken);
            logger.LogInformation("Passed {Event} of SET {Jti} on to {Streams} stream(s)", ssfEvent.Alias() ?? ssfEvent.EventType,
                eventContext.EventToken.Jti, streams);
        }
    }
}
