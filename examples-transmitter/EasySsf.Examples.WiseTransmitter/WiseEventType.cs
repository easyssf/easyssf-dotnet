using EasySsf.Core.Event;

namespace EasySsf.Examples.WiseTransmitter;

/// <summary>
/// What an event is about, which is the subject of its SET.
/// </summary>
public enum WiseScope
{
    /// <summary>A workload, by its Workload Identifier (WISE, "URI Format").</summary>
    Workload,

    /// <summary>The trust domain as a whole, by its origin (WISE, "Trust Domain Subject").</summary>
    TrustDomain,
}

/// <summary>
/// The event types of the OpenID WISE profile (draft), each with what it is about and the members
/// its payload has to have. The library has no such list, as the profile is a draft: this one is
/// the application's, next to the event types in <c>appsettings.json</c>, and the two are what
/// changes when the draft does.
/// <para>
/// Every event has an <c>event_timestamp</c> as well (WISE, "Common Mandatory Claims"), which
/// <see cref="WorkloadEvents"/> adds.
/// </para>
/// </summary>
/// <param name="EventName">the name of the event type in the profile, <c>workload-disabled</c>, which is the end of its URI</param>
/// <param name="Scope">what the event is about</param>
/// <param name="Required">the members the payload has to have, besides <c>event_timestamp</c></param>
public sealed record WiseEventType(string EventName, WiseScope Scope, params string[] Required)
{
    public static readonly WiseEventType WorkloadDisabled = new("workload-disabled", WiseScope.Workload);

    public static readonly WiseEventType CredentialRevoked = new("credential-revoked", WiseScope.Workload, "credential_type");

    /// <summary>
    /// All event types of the draft.
    /// </summary>
    public static IReadOnlyList<WiseEventType> Values { get; } =
    [
        // Workload credential lifecycle
        new("credential-issued", WiseScope.Workload, "credential_type"),
        new("credential-rotated", WiseScope.Workload, "credential_type"),
        CredentialRevoked,
        new("credential-compromised", WiseScope.Workload, "credential_type"),
        new("credential-renewal-failure", WiseScope.Workload, "credential_type"),
        // Workload lifecycle
        WorkloadDisabled,
        new("workload-enabled", WiseScope.Workload),
        new("workload-degraded", WiseScope.Workload, "trust_level"),
        new("workload-restored", WiseScope.Workload),
        new("workload-purged", WiseScope.Workload),
        // Trust and federation, about the trust domain as a whole
        new("trust-anchor-added", WiseScope.TrustDomain, "anchor_type", "trust_domain"),
        new("trust-anchor-rotated", WiseScope.TrustDomain, "anchor_type", "trust_domain"),
        new("trust-anchor-revoked", WiseScope.TrustDomain, "anchor_type", "trust_domain"),
        new("trust-domain-federation-established", WiseScope.TrustDomain, "trust_domain"),
        new("trust-domain-federation-updated", WiseScope.TrustDomain, "trust_domain"),
        new("trust-domain-federation-revoked", WiseScope.TrustDomain, "trust_domain"),
        // Policy and posture evaluation; the policies are about the trust domain
        new("issuance-policy-changed", WiseScope.TrustDomain),
        new("posture-evaluation-policy-changed", WiseScope.TrustDomain),
        new("validation-policy-changed", WiseScope.TrustDomain),
        new("posture-evaluation-failed", WiseScope.Workload),
        new("posture-evaluation-succeeded", WiseScope.Workload),
        // Runtime posture
        new("workload-baseline-changed", WiseScope.Workload),
        new("workload-compromised", WiseScope.Workload),
        new("anomalous-behavior-detected", WiseScope.Workload),
        // Supply chain
        new("workload-provenance-changed", WiseScope.Workload, "change_type"),
        new("workload-vulnerability-status-changed", WiseScope.Workload, "vulnerability_id", "status"),
    ];

    /// <summary>
    /// The alias the event type has as one of the family <c>wise</c> of <c>appsettings.json</c>:
    /// <c>WiseWorkloadDisabled</c>.
    /// </summary>
    public string Alias => SsfEventFamily.Named("wise")!.AliasOf(EventName);

    /// <summary>
    /// The event type of a name in the profile, <see langword="null"/> if the profile has none of
    /// that name.
    /// </summary>
    public static WiseEventType? Named(string name)
    {
        return Values.FirstOrDefault(type => type.EventName == name);
    }
}
