namespace EasySsf.Core;

/// <summary>
/// The version of the protocol a receiver and a transmitter speak with each other: what the
/// transmitter metadata, a stream configuration and a SET look like.
/// </summary>
public enum SsfProfile
{
    /// <summary>
    /// OpenID Shared Signals Framework 1.0.
    /// </summary>
    Ssf10,

    /// <summary>
    /// The legacy profile of the drafts that were published as the Shared Signals and Events
    /// Framework (SSE), <c>openid-sse-framework-1_0</c>, with CAEP events. Receivers that were
    /// built against it and never moved on need it: Apple Business Manager and Apple School
    /// Manager do.
    /// <para>
    /// What differs from SSF 1.0: the transmitter metadata is at
    /// <c>/.well-known/sse-configuration</c> and has neither <c>spec_version</c>,
    /// <c>status_endpoint</c>, <c>authorization_schemes</c> nor <c>default_subjects</c>; the
    /// delivery methods are named by <see cref="SsfDeliveryMethods.LegacyUri"/>; and a SET has
    /// no <c>sub_id</c> and no <c>txn</c>, but a <c>subject</c> in each of its events.
    /// </para>
    /// </summary>
    SseCaep,
}

/// <summary>
/// The values of <see cref="SsfProfile"/> as a store keeps them, which are the names the Java
/// library has for them.
/// </summary>
public static class SsfProfiles
{
    /// <summary>
    /// The name of a profile as a store keeps it: <c>SSF_1_0</c> or <c>SSE_CAEP</c>.
    /// </summary>
    public static string Value(this SsfProfile profile)
    {
        return (profile == SsfProfile.SseCaep) ? "SSE_CAEP" : "SSF_1_0";
    }

    /// <summary>
    /// The profile of a name, in any case; <see langword="null"/> for a name that is none.
    /// </summary>
    public static SsfProfile? From(string? value)
    {
        if (string.Equals(value, "SSE_CAEP", StringComparison.OrdinalIgnoreCase))
        {
            return SsfProfile.SseCaep;
        }
        return string.Equals(value, "SSF_1_0", StringComparison.OrdinalIgnoreCase) ? SsfProfile.Ssf10 : null;
    }
}
