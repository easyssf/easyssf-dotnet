using System.Security.Cryptography.X509Certificates;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Testing.Conformance.Transmitter;

/// <summary>
/// Runs a <see cref="TransmitterConformancePlan">plan</see> of the OpenID conformance suite
/// against a transmitter under test: the suite plays the receiver, and every module of the plan
/// is one test.
/// <para>
/// A test class serves its transmitter over https on <see cref="TransmitterPort"/>, with the TLS
/// identity of <see cref="TransmitterCertificate"/> (the suite accepts any certificate), where
/// the suite reaches it under <see cref="Issuer"/>. The transmitter authenticates the suite by
/// the access token the plan was created with (<c>ssf_auth_mode=static</c>) and, for push
/// delivery, trusts the <see cref="ConformanceSuite.Certificate"/>. It is a transmitter without
/// streams for every module, so that what one module leaves behind does not reach the next.
/// </para>
/// </summary>
public sealed class TransmitterConformancePlanRunner
{
    private static readonly TimeSpan ModuleTimeout = TimeSpan.FromMinutes(8);

    private readonly ILogger _logger;

    private TransmitterConformancePlanRunner(ConformanceSuite suite, TransmitterConformancePlan plan, ConformanceApiClient.Plan createdPlan, ILogger logger)
    {
        Suite = suite;
        Plan = plan;
        CreatedPlan = createdPlan;
        _logger = logger;
    }

    public ConformanceSuite Suite { get; }

    public TransmitterConformancePlan Plan { get; }

    /// <summary>
    /// The plan as created in the suite, with its modules.
    /// </summary>
    public ConformanceApiClient.Plan CreatedPlan { get; }

    /// <summary>
    /// The modules of the plan, in the order of the suite.
    /// </summary>
    public IReadOnlyList<ConformanceApiClient.PlanModule> Modules => CreatedPlan.Modules;

    /// <summary>
    /// The port the transmitter under test listens on.
    /// </summary>
    public static int TransmitterPort => ConformanceSettings.TransmitterPort;

    /// <summary>
    /// The issuer of the transmitter under test as the suite reaches it.
    /// </summary>
    public static string Issuer(ConformanceSuite suite)
    {
        ArgumentNullException.ThrowIfNull(suite);
        return $"https://{suite.SystemUnderTestHost}:{TransmitterPort}";
    }

    /// <summary>
    /// The TLS certificate of the system under test with its private key, for the server of the
    /// transmitter: the one the harness ships, which the suite accepts as it accepts any.
    /// </summary>
    public static X509Certificate2 TransmitterCertificate()
    {
        return ConformanceHttpClients.LoadCertificateWithKey(ConformanceResources.Read(ConformanceResources.ReceiverCertificate),
            ConformanceResources.Read(ConformanceResources.ReceiverPrivateKey));
    }

    /// <summary>
    /// Creates the plan in the suite.
    /// </summary>
    /// <param name="suite">the suite</param>
    /// <param name="plan">the plan</param>
    /// <param name="accessToken">the bearer token the suite authenticates with at the transmitter under test</param>
    /// <param name="logger">logs what the runner does</param>
    /// <param name="cancellationToken">cancels the call</param>
    public static async Task<TransmitterConformancePlanRunner> CreateAsync(ConformanceSuite suite, TransmitterConformancePlan plan, string accessToken,
            ILogger<TransmitterConformancePlanRunner>? logger = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(suite);
        ConformanceApiClient.Plan created = await suite.Client.CreatePlanAsync(plan.PlanName(), plan.Variant(), plan.SuiteConfig(Issuer(suite), accessToken),
            cancellationToken).ConfigureAwait(false);
        ILogger log = logger ?? NullLogger<TransmitterConformancePlanRunner>.Instance;
        log.LogInformation("Created plan {Plan} {Variant} with {Count} modules: {Url}", plan.PlanName(),
            "{" + string.Join(", ", plan.Variant().Select(entry => entry.Key + "=" + entry.Value)) + "}", created.Modules.Count, created.Url);
        return new TransmitterConformancePlanRunner(suite, plan, created, log);
    }

    /// <summary>
    /// Runs one module against the transmitter under test, which is running and has no streams:
    /// starts it in the suite and waits for its result.
    /// </summary>
    public async Task<ConformanceModuleResult> RunModuleAsync(ConformanceApiClient.PlanModule module, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(module);
        string moduleId = await Suite.Client.StartModuleAsync(CreatedPlan, module, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Module {Module} {Id} runs: {Url}", module, moduleId, new Uri(Suite.BaseUri, "log-detail.html?log=" + moduleId));
        ConformanceModuleResult result = await Suite.Client.AwaitResultAsync(CreatedPlan, module, moduleId, ModuleTimeout, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Module {Module} ended with {Status} {Result}", module.Name, result.Status, result.Result);
        return result;
    }

    /// <summary>
    /// The condition of the suite that warns when the transmitter under test does not take a
    /// connection with TLS 1.3 (RFC 9325, section 3.1.1 recommends it; the CAEP Interoperability
    /// Profile requires TLS 1.2 or later).
    /// </summary>
    public const string Tls13Condition = "EnsureTLS13OrLater";

    /// <summary>
    /// Whether a module ended as it may: with one of the <see cref="AcceptedResults"/>, or, on
    /// macOS, with nothing but the warning that the transmitter takes no connection with TLS 1.3.
    /// A .NET server cannot there, as the TLS of the operating system it uses has no TLS 1.3 for
    /// a server; on Linux and Windows the warning is one like any other and fails the module.
    /// </summary>
    /// <param name="result">the result the suite reports</param>
    /// <param name="servesTls13">whether the transmitter under test can take a connection with TLS 1.3; by the operating system if <see langword="null"/></param>
    public static bool Accepts(ConformanceModuleResult result, bool? servesTls13 = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (AcceptedResults(result.Module.Name).Any(result.FinishedWith))
        {
            return true;
        }
        if (servesTls13 ?? !OperatingSystem.IsMacOS())
        {
            return false;
        }
        IReadOnlyList<string> problems = result.Problems();
        return result.FinishedWith("WARNING") && problems.Count > 0
            && problems.All(problem => problem.StartsWith("WARNING " + Tls13Condition + ":", StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether a module failed because the suite could not reach the transmitter under test at
    /// all: its container found no way to the host ("Network is unreachable"), which happens now
    /// and then with a host that has an IPv6 address the container has no route to. It says
    /// nothing of the transmitter, and the module is worth running once more.
    /// </summary>
    public static bool CouldNotReachTheTransmitter(ConformanceModuleResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return !result.FinishedWith("PASSED") && result.Problems().Any(problem => problem.Contains("Network is unreachable", StringComparison.Ordinal));
    }

    /// <summary>
    /// What a module may end with: <c>PASSED</c>, and <c>SKIPPED</c> as well for the module that
    /// asks for a second stream of a transmitter whose receivers have one.
    /// </summary>
    public static IReadOnlySet<string> AcceptedResults(string module)
    {
        return (module == TransmitterConformancePlans.PollEndpointPerStreamModule)
            ? new HashSet<string>(StringComparer.Ordinal) { "PASSED", "SKIPPED" } : new HashSet<string>(StringComparer.Ordinal) { "PASSED" };
    }
}
