using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter;

namespace EasySsf.Examples.Transmitter;

/// <summary>
/// What happens to users, for the example: an application calls
/// <see cref="SsfTransmitter.PublishAsync"/> where it ends the sessions of a user or changes a
/// password, and the transmitter tells every stream that asked for the event and has the subject.
/// </summary>
public static class UserEndpoints
{
    public static void MapUsers(this IEndpointRouteBuilder endpoints)
    {
        // all sessions of a user were ended (CAEP 1.0, section 3.1)
        endpoints.MapPost("/users/{user}/revoke-sessions", (string user, SsfTransmitter transmitter, CancellationToken cancellationToken) =>
            PublishAsync(transmitter, user, "CaepSessionRevoked", "{\"reason_admin\":{\"en\":\"Sessions ended by an administrator\"}}", cancellationToken));
        // a user has a new password (CAEP 1.0, section 3.3)
        endpoints.MapPost("/users/{user}/change-password", (string user, SsfTransmitter transmitter, CancellationToken cancellationToken) =>
            PublishAsync(transmitter, user, "CaepCredentialChange", "{\"credential_type\":\"password\",\"change_type\":\"update\"}", cancellationToken));
    }

    private static async Task<IResult> PublishAsync(SsfTransmitter transmitter, string user, string eventType, string payload,
            CancellationToken cancellationToken)
    {
        // the users of this application are the subjects of its own issuer
        SsfSubject subject = SsfSubject.ForIssSub(transmitter.Settings.Issuer, user);
        int streams = await transmitter.PublishAsync(SsfCaepEvent.Of(eventType, SsfJson.Parse(payload))!, subject, null, cancellationToken);
        return Results.Ok(new Dictionary<string, object> { ["event"] = SsfEventTypes.Resolve(eventType), ["user"] = user, ["streams"] = streams });
    }
}
