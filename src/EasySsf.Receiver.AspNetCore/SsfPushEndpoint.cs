using System.Text;

using EasySsf.Receiver.Push;
using EasySsf.Receiver.Transmitter;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Receiver.AspNetCore;

/// <summary>
/// The endpoints that receive SETs delivered using HTTP push (RFC 8935) and hand them to the
/// <see cref="SsfPushHandler"/> of the application: one for all transmitters, and one per
/// transmitter. Mapped with
/// <see cref="SsfPushEndpointRouteBuilderExtensions.MapSsfPush"/>.
/// </summary>
public static class SsfPushEndpoint
{
    /// <summary>
    /// The name of the route value with the name of the transmitter, in the path of the push
    /// endpoints per transmitter.
    /// </summary>
    public const string TransmitterName = "transmitter";

    /// <summary>
    /// Handles a push request to the endpoint for all transmitters, where the issuer of the SET
    /// tells its transmitter: checks the <c>Authorization</c> header, reads the SET from the body,
    /// lets the <see cref="SsfPushHandler"/> verify and handle it, and writes the status and error
    /// document of RFC 8935.
    /// </summary>
    public static Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return HandleAsync(context, null);
    }

    /// <summary>
    /// Handles a push request to the endpoint of one transmitter, named by the route value
    /// <see cref="TransmitterName"/>: its <c>Authorization</c> header is checked before the body is
    /// read, and a SET of another transmitter is rejected. A name that is not the one of a
    /// transmitter that delivers by push is answered with <c>404</c>.
    /// </summary>
    public static Task HandleForTransmitterAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? name = context.Request.RouteValues[TransmitterName] as string;
        SsfTransmitter? transmitter = (name is not null) ? context.RequestServices.GetRequiredService<SsfTransmitters>().Get(name) : null;
        // a transmitter that is polled has no push endpoint
        if (transmitter is null || transmitter.Poller is not null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        return HandleAsync(context, transmitter.Issuer);
    }

    private static async Task HandleAsync(HttpContext context, string? transmitterIssuer)
    {
        SsfPushHandler pushHandler = context.RequestServices.GetRequiredService<SsfPushHandler>();
        string? authorization = context.Request.Headers.Authorization.FirstOrDefault();
        // before the body is read: only the transmitter makes the endpoint read a SET
        SsfPushResponse? response = (transmitterIssuer is not null) ? pushHandler.Authenticate(transmitterIssuer, authorization)
            : pushHandler.Authenticate(authorization);
        if (response is null)
        {
            byte[] body = await ReadBodyAsync(context.Request.Body, SsfPushHandler.MaxSetSize + 1, context.RequestAborted).ConfigureAwait(false);
            response = (transmitterIssuer is not null)
                ? await pushHandler.HandleAsync(transmitterIssuer, authorization, body, context.RequestAborted).ConfigureAwait(false)
                : await pushHandler.HandleAsync(authorization, body, context.RequestAborted).ConfigureAwait(false);
        }
        context.Response.StatusCode = response.Status;
        if (response.Body is not null)
        {
            byte[] content = Encoding.UTF8.GetBytes(response.Body);
            context.Response.ContentType = SsfPushResponse.ContentType + "; charset=utf-8";
            context.Response.Headers.ContentLanguage = SsfPushResponse.ContentLanguage;
            context.Response.ContentLength = content.Length;
            await context.Response.Body.WriteAsync(content, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="limit"/> bytes: an endpoint does not need to read more than one
    /// byte beyond the maximum size of a SET to know that it is too large.
    /// </summary>
    private static async Task<byte[]> ReadBodyAsync(System.IO.Stream body, int limit, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[limit];
        int total = 0;
        while (total < limit)
        {
            int read = await body.ReadAsync(buffer.AsMemory(total, limit - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return (total == limit) ? buffer : buffer[..total];
    }
}
