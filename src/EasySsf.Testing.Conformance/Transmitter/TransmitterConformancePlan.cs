using System.Text.Json.Nodes;

using EasySsf.Core;

namespace EasySsf.Testing.Conformance.Transmitter;

/// <summary>
/// The transmitter test plans of the OpenID conformance suite, in which the suite plays the
/// receiver. All of them use a fixed access token (<c>ssf_auth_mode=static</c>) and find the
/// transmitter metadata from the issuer (<c>ssf_server_metadata=discovery</c>), see
/// <see cref="TransmitterConformancePlans"/> for the plan name and the variant of each.
/// </summary>
public enum TransmitterConformancePlan
{
    /// <summary>
    /// <c>openid-ssf-transmitter-test-plan</c> with poll delivery.
    /// </summary>
    Ssf10Poll,

    /// <summary>
    /// <c>openid-ssf-transmitter-test-plan</c> with push delivery.
    /// </summary>
    Ssf10Push,

    /// <summary>
    /// <c>openid-ssf-transmitter-caep-test-plan</c> with poll delivery.
    /// </summary>
    CaepInterop10Poll,

    /// <summary>
    /// <c>openid-ssf-transmitter-caep-test-plan</c> with push delivery.
    /// </summary>
    CaepInterop10Push,
}

/// <summary>
/// The plan name, the variant and the suite configuration of each
/// <see cref="TransmitterConformancePlan"/>.
/// </summary>
public static class TransmitterConformancePlans
{
    public const string SsfTransmitterPlan = "openid-ssf-transmitter-test-plan";

    public const string CaepTransmitterPlan = "openid-ssf-transmitter-caep-test-plan";

    /// <summary>
    /// The module of the CAEP Interoperability Profile that asks for a verification event and
    /// then waits for somebody to trigger CAEP events at the transmitter; the suite calls nothing
    /// for that. The transmitter under test has to send them by itself, for example when the
    /// verification request arrives: one of each of session-revoked, credential-change and
    /// device-compliance-change its streams deliver, with a subject in <c>email</c> or
    /// <c>iss_sub</c> format and a <c>reason_admin</c>.
    /// </summary>
    public const string CaepInteropModule = "openid-ssf-transmitter-stream-caep-interop";

    /// <summary>
    /// The module that asks for a second stream: a transmitter that answers 409, as it has one
    /// stream per receiver, makes the suite end it as skipped.
    /// </summary>
    public const string PollEndpointPerStreamModule = "openid-ssf-transmitter-poll-endpoint-url-unique-per-stream";

    public static IReadOnlyList<TransmitterConformancePlan> All { get; } = Enum.GetValues<TransmitterConformancePlan>();

    /// <summary>
    /// The name of the plan in the suite.
    /// </summary>
    public static string PlanName(this TransmitterConformancePlan plan)
    {
        return plan.IsCaepInterop() ? CaepTransmitterPlan : SsfTransmitterPlan;
    }

    /// <summary>
    /// Whether the plan is the one of the CAEP Interoperability Profile, which fixes the profile
    /// itself.
    /// </summary>
    public static bool IsCaepInterop(this TransmitterConformancePlan plan)
    {
        return plan is TransmitterConformancePlan.CaepInterop10Poll or TransmitterConformancePlan.CaepInterop10Push;
    }

    /// <summary>
    /// The delivery method of the plan's variant.
    /// </summary>
    public static SsfDeliveryMethod DeliveryMethod(this TransmitterConformancePlan plan)
    {
        return (plan is TransmitterConformancePlan.Ssf10Push or TransmitterConformancePlan.CaepInterop10Push) ? SsfDeliveryMethod.Push : SsfDeliveryMethod.Poll;
    }

    /// <summary>
    /// The variant the plan is created with.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Variant(this TransmitterConformancePlan plan)
    {
        Dictionary<string, string> variant = new(StringComparer.Ordinal)
        {
            ["ssf_delivery_mode"] = (plan.DeliveryMethod() == SsfDeliveryMethod.Push) ? "push" : "poll",
            ["ssf_auth_mode"] = "static",
            ["ssf_server_metadata"] = "discovery",
        };
        if (!plan.IsCaepInterop())
        {
            variant["ssf_profile"] = "default";
        }
        return variant;
    }

    /// <summary>
    /// The alias of the test instance the plan runs under.
    /// </summary>
    public static string Alias(this TransmitterConformancePlan plan)
    {
        return plan switch
        {
            TransmitterConformancePlan.Ssf10Poll => "easyssf-transmitter-ssf-1-0-poll",
            TransmitterConformancePlan.Ssf10Push => "easyssf-transmitter-ssf-1-0-push",
            TransmitterConformancePlan.CaepInterop10Poll => "easyssf-transmitter-caep-interop-1-0-poll",
            TransmitterConformancePlan.CaepInterop10Push => "easyssf-transmitter-caep-interop-1-0-push",
            _ => throw new ArgumentOutOfRangeException(nameof(plan), plan, null),
        };
    }

    /// <summary>
    /// The suite configuration the plan is created with: the alias of the test instance, and the
    /// transmitter under test with the access token the suite calls it with.
    /// </summary>
    /// <param name="plan">the plan</param>
    /// <param name="issuer">the issuer of the transmitter under test, as the suite reaches it</param>
    /// <param name="accessToken">the bearer token the suite authenticates with at the transmitter</param>
    public static JsonObject SuiteConfig(this TransmitterConformancePlan plan, string issuer, string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        return new JsonObject
        {
            ["alias"] = plan.Alias(),
            ["description"] = "transmitter under test: " + plan.PlanName() + ", " + plan.DeliveryMethod() + " delivery",
            ["ssf"] = new JsonObject { ["transmitter"] = new JsonObject { ["issuer"] = issuer, ["access_token"] = accessToken } },
        };
    }

    /// <summary>
    /// The test modules of the plan in the suite release <see cref="ConformanceSettings.DefaultSuiteVersion"/>,
    /// in the order of the suite. Known ahead so that a test runner lists one case per module
    /// without asking the suite; <see cref="TransmitterConformancePlanRunner.Modules"/> is what
    /// the suite in use has.
    /// </summary>
    public static IReadOnlyList<string> KnownModules(this TransmitterConformancePlan plan)
    {
        return plan switch
        {
            TransmitterConformancePlan.Ssf10Poll => Ssf10PollModules,
            TransmitterConformancePlan.Ssf10Push => Ssf10PushModules,
            TransmitterConformancePlan.CaepInterop10Poll => CaepInterop10PollModules,
            TransmitterConformancePlan.CaepInterop10Push => CaepInterop10PushModules,
            _ => throw new ArgumentOutOfRangeException(nameof(plan), plan, null),
        };
    }

    private static readonly IReadOnlyList<string> Ssf10PollModules =
    [
        "openid-ssf-transmitter-metadata",
        "openid-ssf-stream-control-error-read-stream-without-token",
        "openid-ssf-stream-control-error-token-in-uri-query",
        "openid-ssf-stream-control-error-read-stream-status-with-invalid-token",
        "openid-ssf-stream-control-error-read-status-of-unknown-stream",
        "openid-ssf-transmitter-stream-verification-error-invalid-body",
        "openid-ssf-transmitter-stream-verification-error-invalid-token",
        "openid-ssf-transmitter-stream-verification-error-unknown-stream",
        "openid-ssf-transmitter-poll-endpoint-authorization",
        "openid-ssf-stream-control-create-stream-without-delivery",
        "openid-ssf-transmitter-poll-endpoint-url-unique-per-stream",
        "openid-ssf-transmitter-stream-verification-long-poll",
        "openid-ssf-stream-control-error-create-stream-with-broken-input",
        "openid-ssf-stream-control-error-create-stream-with-invalid-token",
        "openid-ssf-stream-control-error-create-stream-with-duplicate-config",
        "openid-ssf-stream-control-error-read-stream-with-invalid-token",
        "openid-ssf-stream-control-error-read-unknown-stream",
        "openid-ssf-stream-control-error-update-stream-with-invalid-token",
        "openid-ssf-stream-control-error-update-stream-with-invalid-body",
        "openid-ssf-stream-control-error-update-unknown-stream",
        "openid-ssf-stream-control-error-replace-stream-with-invalid-body",
        "openid-ssf-stream-control-error-replace-stream-with-invalid-token",
        "openid-ssf-stream-control-error-replace-unknown-stream",
        "openid-ssf-stream-control-error-delete-stream-with-invalid-token",
        "openid-ssf-stream-control-error-delete-unknown-stream",
        "openid-ssf-stream-subject-control",
        "openid-ssf-transmitter-stream-verification-poll-only",
        "openid-ssf-transmitter-stream-verification-poll-and-ack",
        "openid-ssf-transmitter-stream-verification-ack-only",
        "openid-ssf-transmitter-stream-verification-set-errs",
        "openid-ssf-stream-control-happy-path",
        "openid-ssf-transmitter-paused-stream-holds-events",
        "openid-ssf-transmitter-disabled-stream-drops-events",
    ];

    private static readonly IReadOnlyList<string> Ssf10PushModules =
    [
        "openid-ssf-transmitter-metadata",
        "openid-ssf-stream-control-error-read-stream-without-token",
        "openid-ssf-stream-control-error-token-in-uri-query",
        "openid-ssf-stream-control-error-read-stream-status-with-invalid-token",
        "openid-ssf-stream-control-error-read-status-of-unknown-stream",
        "openid-ssf-transmitter-stream-verification-error-invalid-body",
        "openid-ssf-transmitter-stream-verification-error-invalid-token",
        "openid-ssf-transmitter-stream-verification-error-unknown-stream",
        "openid-ssf-stream-control-error-create-stream-with-broken-input",
        "openid-ssf-stream-control-error-create-stream-with-invalid-token",
        "openid-ssf-stream-control-error-create-stream-with-duplicate-config",
        "openid-ssf-stream-control-error-read-stream-with-invalid-token",
        "openid-ssf-stream-control-error-read-unknown-stream",
        "openid-ssf-stream-control-error-update-stream-with-invalid-token",
        "openid-ssf-stream-control-error-update-stream-with-invalid-body",
        "openid-ssf-stream-control-error-update-unknown-stream",
        "openid-ssf-stream-control-error-replace-stream-with-invalid-body",
        "openid-ssf-stream-control-error-replace-stream-with-invalid-token",
        "openid-ssf-stream-control-error-replace-unknown-stream",
        "openid-ssf-stream-control-error-delete-stream-with-invalid-token",
        "openid-ssf-stream-control-error-delete-unknown-stream",
        "openid-ssf-stream-subject-control",
        "openid-ssf-transmitter-stream-verification-push",
        "openid-ssf-stream-control-happy-path",
        "openid-ssf-transmitter-paused-stream-holds-events",
        "openid-ssf-transmitter-disabled-stream-drops-events",
        "openid-ssf-transmitter-stream-verification-error-push-no-auth",
    ];

    private static readonly IReadOnlyList<string> CaepInterop10PollModules =
    [
        "openid-ssf-transmitter-metadata",
        "openid-ssf-stream-control-error-read-stream-without-token",
        "openid-ssf-stream-control-error-token-in-uri-query",
        "openid-ssf-stream-control-error-read-stream-status-with-invalid-token",
        "openid-ssf-stream-control-error-read-status-of-unknown-stream",
        "openid-ssf-transmitter-stream-verification-error-invalid-body",
        "openid-ssf-transmitter-stream-verification-error-invalid-token",
        "openid-ssf-transmitter-stream-verification-error-unknown-stream",
        "openid-ssf-transmitter-poll-endpoint-authorization",
        "openid-ssf-stream-control-create-stream-without-delivery",
        "openid-ssf-transmitter-poll-endpoint-url-unique-per-stream",
        "openid-ssf-transmitter-stream-verification-long-poll",
        "openid-ssf-stream-control-error-create-stream-with-broken-input",
        "openid-ssf-stream-control-error-create-stream-with-invalid-token",
        "openid-ssf-stream-control-error-create-stream-with-duplicate-config",
        "openid-ssf-stream-control-error-read-stream-with-invalid-token",
        "openid-ssf-stream-control-error-read-unknown-stream",
        "openid-ssf-stream-control-error-delete-stream-with-invalid-token",
        "openid-ssf-stream-control-error-delete-unknown-stream",
        "openid-ssf-transmitter-stream-verification-poll-only",
        "openid-ssf-transmitter-stream-verification-poll-and-ack",
        "openid-ssf-transmitter-stream-verification-ack-only",
        "openid-ssf-transmitter-stream-verification-set-errs",
        "openid-ssf-stream-control-happy-path",
        "openid-ssf-transmitter-stream-caep-interop",
    ];

    private static readonly IReadOnlyList<string> CaepInterop10PushModules =
    [
        "openid-ssf-transmitter-metadata",
        "openid-ssf-stream-control-error-read-stream-without-token",
        "openid-ssf-stream-control-error-token-in-uri-query",
        "openid-ssf-stream-control-error-read-stream-status-with-invalid-token",
        "openid-ssf-stream-control-error-read-status-of-unknown-stream",
        "openid-ssf-transmitter-stream-verification-error-invalid-body",
        "openid-ssf-transmitter-stream-verification-error-invalid-token",
        "openid-ssf-transmitter-stream-verification-error-unknown-stream",
        "openid-ssf-stream-control-error-create-stream-with-broken-input",
        "openid-ssf-stream-control-error-create-stream-with-invalid-token",
        "openid-ssf-stream-control-error-create-stream-with-duplicate-config",
        "openid-ssf-stream-control-error-read-stream-with-invalid-token",
        "openid-ssf-stream-control-error-read-unknown-stream",
        "openid-ssf-stream-control-error-delete-stream-with-invalid-token",
        "openid-ssf-stream-control-error-delete-unknown-stream",
        "openid-ssf-transmitter-stream-verification-push",
        "openid-ssf-stream-control-happy-path",
        "openid-ssf-transmitter-stream-verification-error-push-no-auth",
        "openid-ssf-transmitter-stream-caep-interop",
    ];
}
