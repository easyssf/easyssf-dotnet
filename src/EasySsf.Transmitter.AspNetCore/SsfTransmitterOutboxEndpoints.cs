using System.Globalization;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Transmitter.Outbox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Transmitter.AspNetCore;

/// <summary>
/// Maps the outbox of the transmitter for whoever operates the application.
/// </summary>
public static class SsfTransmitterOutboxEndpoints
{
    /// <summary>
    /// How many of the SETs that were given up one answer lists at most.
    /// </summary>
    public const int MaxDeadLetters = 100;

    /// <summary>
    /// Maps the outbox of the transmitter for whoever operates the application: how many SETs are
    /// pushed and fetched in which status, the SETs that were given up with the error of their last
    /// attempt, and what to do about one of them.
    /// <list type="bullet">
    /// <item><c>GET pattern</c>: the counts by delivery and status, and the SETs that were given up, oldest first, <see cref="MaxDeadLetters"/> at most</item>
    /// <item><c>GET pattern/{streamId}/{jti}</c>: one entry, 404 if there is none</item>
    /// <item><c>POST pattern/{streamId}/{jti}/retry</c>: queues an entry anew that was given up or delivered; 409 if it still waits</item>
    /// <item><c>DELETE pattern/{streamId}/{jti}</c>: removes an entry for good</item>
    /// </list>
    /// An entry is shown without its SET, which is signed and may hold personal data.
    /// <para>
    /// <b>The endpoints require authorization</b>, the default policy of the application: who
    /// reaches them reads what was sent to whom, and sends SETs again. Say who may with the
    /// builder that is returned, <c>.RequireAuthorization("SsfOperator")</c> for a policy of the
    /// application; an application without authorization answers these endpoints with an error
    /// rather than to everybody.
    /// </para>
    /// </summary>
    /// <param name="endpoints">the endpoints of the application</param>
    /// <param name="pattern">where the outbox is mapped, <c>/ssf-outbox</c> by default; not below the issuer, which is the receivers'</param>
    /// <returns>a builder for the conventions of these endpoints: who may call them</returns>
    public static RouteGroupBuilder MapSsfTransmitterOutbox(this IEndpointRouteBuilder endpoints, string pattern = "/ssf-outbox")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        RouteGroupBuilder group = endpoints.MapGroup(pattern);
        group.RequireAuthorization();
        group.MapGet("", Guarded(OverviewAsync)).WithDisplayName("SSF transmitter outbox");
        group.MapGet("/{streamId}/{jti}", Guarded(EntryAsync)).WithDisplayName("SSF transmitter outbox entry");
        group.MapPost("/{streamId}/{jti}/retry", Guarded(RetryAsync)).WithDisplayName("SSF transmitter outbox retry");
        group.MapDelete("/{streamId}/{jti}", Guarded(DeleteAsync)).WithDisplayName("SSF transmitter outbox delete");
        return group;
    }

    private static SsfTransmitter Transmitter(HttpContext context)
    {
        return context.RequestServices.GetRequiredService<SsfTransmitter>();
    }

    /// <summary>
    /// Answers a caller the authorizer of the transmitter does not let operate the outbox with 403
    /// (<c>SsfTransmitterParts.Authorizer</c>), on top of the authorization of ASP.NET Core these
    /// endpoints require.
    /// </summary>
    private static RequestDelegate Guarded(RequestDelegate handler)
    {
        return async context =>
        {
            try
            {
                await handler(context).ConfigureAwait(false);
            }
            catch (EasySsf.Transmitter.Auth.SsfAccessDeniedException) when (!context.Response.HasStarted)
            {
                // nothing of why: that is the authorizer's to log
                await WriteAsync(context, StatusCodes.Status403Forbidden, null).ConfigureAwait(false);
            }
        };
    }

    private static (string StreamId, string Jti) Key(HttpContext context)
    {
        return ((string)context.Request.RouteValues["streamId"]!, (string)context.Request.RouteValues["jti"]!);
    }

    private static async Task OverviewAsync(HttpContext context)
    {
        SsfTransmitter transmitter = Transmitter(context);
        SsfOutboxAdministration outbox = transmitter.OutboxAdministration;
        JsonObject counts = new() { ["push"] = new JsonObject(), ["poll"] = new JsonObject() };
        foreach (((bool pushed, SsfOutboxStatus status), long count) in await outbox.CountsAsync(context.RequestAborted).ConfigureAwait(false))
        {
            counts[pushed ? "push" : "poll"]![Status(status)] = count;
        }
        JsonArray deadLetters = [];
        foreach (SsfOutboxEntry entry in await outbox.DeadLettersAsync(MaxDeadLetters, context.RequestAborted).ConfigureAwait(false))
        {
            deadLetters.Add((JsonNode)Json(entry));
        }
        await WriteAsync(context, StatusCodes.Status200OK,
            new JsonObject { ["issuer"] = transmitter.Settings.Issuer, ["counts"] = counts, ["dead_letters"] = deadLetters }).ConfigureAwait(false);
    }

    private static async Task EntryAsync(HttpContext context)
    {
        (string streamId, string jti) = Key(context);
        SsfOutboxEntry? entry = await Transmitter(context).OutboxAdministration.EntryAsync(streamId, jti, context.RequestAborted).ConfigureAwait(false);
        await WriteAsync(context, (entry is null) ? StatusCodes.Status404NotFound : StatusCodes.Status200OK, (entry is null) ? null : Json(entry))
            .ConfigureAwait(false);
    }

    private static async Task RetryAsync(HttpContext context)
    {
        (string streamId, string jti) = Key(context);
        SsfOutboxAdministration outbox = Transmitter(context).OutboxAdministration;
        if (await outbox.RetryAsync(streamId, jti, context.RequestAborted).ConfigureAwait(false))
        {
            await WriteAsync(context, StatusCodes.Status200OK, Json((await outbox.EntryAsync(streamId, jti, context.RequestAborted).ConfigureAwait(false))!))
                .ConfigureAwait(false);
            return;
        }
        // there is none, or it waits already
        bool found = await outbox.EntryAsync(streamId, jti, context.RequestAborted).ConfigureAwait(false) is not null;
        await WriteAsync(context, found ? StatusCodes.Status409Conflict : StatusCodes.Status404NotFound, null).ConfigureAwait(false);
    }

    private static async Task DeleteAsync(HttpContext context)
    {
        (string streamId, string jti) = Key(context);
        bool deleted = await Transmitter(context).OutboxAdministration.DeleteAsync(streamId, jti, context.RequestAborted).ConfigureAwait(false);
        await WriteAsync(context, deleted ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound, null).ConfigureAwait(false);
    }

    /// <summary>
    /// An entry without its SET.
    /// </summary>
    private static JsonObject Json(SsfOutboxEntry entry)
    {
        JsonObject json = new()
        {
            ["stream_id"] = entry.StreamId,
            ["jti"] = entry.Jti,
            ["event"] = SsfEventTypes.AliasOf(entry.EventType),
            ["delivery"] = entry.Pushed ? "push" : "poll",
            ["status"] = Status(entry.Status),
            ["attempts"] = entry.Attempts,
            ["created_at"] = entry.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["next_attempt_at"] = entry.NextAttemptAt.ToString("O", CultureInfo.InvariantCulture),
        };
        if (entry.SettledAt is { } settledAt)
        {
            json["settled_at"] = settledAt.ToString("O", CultureInfo.InvariantCulture);
        }
        if (entry.LastError is not null)
        {
            json["last_error"] = entry.LastError;
        }
        if (entry.DeadLetterCause is { } cause)
        {
            // why it was given up, under the name it is kept by
            json["dead_letter_cause"] = cause.Value();
        }
        return json;
    }

    private static string Status(SsfOutboxStatus status)
    {
        return status switch
        {
            SsfOutboxStatus.Pending => "pending",
            SsfOutboxStatus.Held => "held",
            SsfOutboxStatus.Delivered => "delivered",
            _ => "dead_letter",
        };
    }

    private static async Task WriteAsync(HttpContext context, int status, JsonObject? body)
    {
        context.Response.StatusCode = status;
        // what was sent to whom is nobody's to keep in between
        context.Response.Headers.CacheControl = "no-store";
        if (body is not null)
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
        }
    }
}
