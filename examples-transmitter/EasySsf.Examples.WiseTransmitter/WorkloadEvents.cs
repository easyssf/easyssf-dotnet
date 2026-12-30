using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Transmitter;

namespace EasySsf.Examples.WiseTransmitter;

/// <summary>
/// What happens to the workloads of the trust domain, as events of the OpenID WISE profile
/// (draft). It is open to everybody: this is a demo, a trust domain authority would publish from
/// where it disables workloads, revokes credentials and rotates its keys.
/// <para>
/// The event types are named by the aliases they have as event types of the family in
/// <c>appsettings.json</c>, and <see cref="WiseEventType"/> says what each is about. The library
/// has no model of events of a draft: they are built member by member, with the names the profile
/// has for the members.
/// </para>
/// </summary>
public static class WorkloadEvents
{
    public static void MapWorkloadEvents(this IEndpointRouteBuilder endpoints, string trustDomain)
    {
        // A workload is disabled, and its credential is revoked with it: two events of different
        // types that have one cause, which their SETs say with the same txn (WISE, "Correlating
        // Related Events"). The reason: compromise, policy_violation, administrative or maintenance
        endpoints.MapPost("/workloads/{workload}/disable", async (string workload, string? reason, SsfTransmitter transmitter,
            CancellationToken cancellationToken) =>
        {
            reason ??= "administrative";
            string txn = Guid.NewGuid().ToString();
            SsfSubject subject = Subject(WiseEventType.WorkloadDisabled, trustDomain, workload, null);
            SsfGenericEvent disabled = SsfGenericEvent.CreateBuilder(WiseEventType.WorkloadDisabled.Alias)
                .EventTimestamp(DateTimeOffset.UtcNow)
                .InitiatingEntity(SsfInitiatingEntity.Admin)
                .Member("reason", reason)
                .Build();
            int sets = await transmitter.PublishAsync(disabled, subject, new SsfPublication(txn), cancellationToken);
            // "the resulting credential cancellation is signaled separately through accompanying
            // credential-revoked events" (WISE, workload-disabled)
            SsfGenericEvent revoked = SsfGenericEvent.CreateBuilder(WiseEventType.CredentialRevoked.Alias)
                .EventTimestamp(DateTimeOffset.UtcNow)
                .Member("credential_type", "wit")
                .Member("credential_id", "jti:" + workload + "-wit")
                .Member("reason", (reason == "compromise") ? "compromise" : "cessation")
                .Build();
            sets += await transmitter.PublishAsync(revoked, subject, new SsfPublication(txn), cancellationToken);
            return Results.Json(new JsonObject { ["subject"] = JsonObject.Create(subject.Raw), ["txn"] = txn, ["sets"] = sets });
        });

        // Any event of the profile, by its name: POST /events/credential-rotated. An event about a
        // workload names it with ?workload=, an event about the trust domain needs none; ?txn= is
        // what the SET has in common with others of the same cause. The body has the members of
        // the event as the profile names them; the time of the event is added
        endpoints.MapPost("/events/{name}", async (string name, string? workload, string? txn, HttpRequest request, SsfTransmitter transmitter,
            CancellationToken cancellationToken) =>
        {
            if (WiseEventType.Named(name) is not { } type)
            {
                return Results.Problem("The WISE profile has no event " + name, statusCode: 404);
            }
            if (type.Scope == WiseScope.Workload && string.IsNullOrWhiteSpace(workload))
            {
                return Results.Problem(name + " is about a workload: name it with ?workload=", statusCode: 400);
            }
            JsonObject members;
            try
            {
                members = (request.ContentLength is null or 0) ? [] : (await JsonNode.ParseAsync(request.Body, cancellationToken: cancellationToken)) as JsonObject ?? [];
            }
            catch (JsonException)
            {
                return Results.Problem("The members of the event are a JSON object", statusCode: 400);
            }
            string[] missing = [.. type.Required.Where(member => members[member] is null)];
            if (missing.Length > 0)
            {
                return Results.Problem(name + " needs " + string.Join(", ", missing), statusCode: 400);
            }
            // every WISE event says when it happened, in seconds (WISE, "Common Mandatory
            // Claims"): a member of the event, which is not the iat of its SET. Set after the
            // members of the request, which is not to say it otherwise or take it out
            SsfGenericEvent published = SsfGenericEvent.CreateBuilder(type.Alias).Members(members).EventTimestamp(DateTimeOffset.UtcNow).Build();
            SsfSubject subject = Subject(type, trustDomain, workload, members);
            // one SET for each stream that asked for the event and follows the subject
            int sets = await transmitter.PublishAsync(published, subject, string.IsNullOrWhiteSpace(txn) ? null : new SsfPublication(txn), cancellationToken);
            return Results.Json(new JsonObject { ["event"] = type.Alias, ["subject"] = JsonObject.Create(subject.Raw), ["sets"] = sets });
        });
    }

    /// <summary>
    /// The subject of an event, in the <c>uri</c> format: a workload by its Workload Identifier, a
    /// URI with the trust domain as its authority (WISE, "URI Format"), and a trust domain by its
    /// origin, without a path (WISE, "Trust Domain Subject"). That is the trust domain the event
    /// names, another one where a federation with it begins or ends, and the one of this authority
    /// where the event names none. A deployment with SPIFFE writes
    /// <c>spiffe://trust.example.com/ns/production/sa/payment-service</c> for a workload.
    /// </summary>
    private static SsfSubject Subject(WiseEventType type, string trustDomain, string? workload, JsonObject? payload)
    {
        if (type.Scope == WiseScope.TrustDomain)
        {
            string named = (payload?["trust_domain"] is JsonValue value && value.TryGetValue(out string? domain)) ? domain : trustDomain;
            return SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://" + named));
        }
        return SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://" + trustDomain + "/workload/" + workload));
    }
}
