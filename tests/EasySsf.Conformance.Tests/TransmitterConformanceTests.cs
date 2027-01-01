using System.Collections.Concurrent;
using System.Security.Cryptography;

using EasySsf.Conformance.Transmitter;
using EasySsf.Testing.Conformance;
using EasySsf.Testing.Conformance.Transmitter;
using EasySsf.Transmitter.Hosting;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasySsf.Conformance.Tests;

/// <summary>
/// The transmitter plans against the transmitter under test, <see cref="CtsTransmitterApplication"/>:
/// one test per module of a plan, from the modules the pinned suite release has
/// (<see cref="TransmitterConformancePlans.KnownModules"/>), plus one that checks the suite in use
/// has exactly those. Skipped unless <see cref="ConformanceTheoryAttribute.Variable"/> is set.
/// <para>
/// Every module gets the application started anew, which is a transmitter without streams, with
/// the same issuer and the same signing key: the key is a file all starts share. The plan classes
/// are in the collection of the receiver plans, so that the plans run one after another against
/// the one suite.
/// </para>
/// </summary>
public abstract class TransmitterConformanceTests
{
    private const string AccessToken = "easyssf-dotnet-transmitter-access-token";

    private static readonly ConcurrentDictionary<TransmitterConformancePlan, Lazy<Task<TransmitterConformancePlanRunner>>> Runners = new();

    private static readonly Lazy<string> SigningKeyFile = new(() =>
    {
        using RSA key = RSA.Create(2048);
        string file = Path.Combine(Path.GetTempPath(), "easyssf-cts-transmitter-key-" + Guid.NewGuid().ToString("N") + ".pem");
        File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(file);
        return file;
    });

    /// <summary>
    /// The modules of the plan, for the member data of the plan classes: the known ones, so that
    /// collecting the tests needs no suite.
    /// </summary>
    protected static IEnumerable<object[]> ModulesOf(TransmitterConformancePlan plan)
    {
        return plan.KnownModules().Select(module => new object[] { module });
    }

    protected static async Task RunModuleAsync(TransmitterConformancePlan plan, string module)
    {
        TransmitterConformancePlanRunner runner = await RunnerOf(plan);
        ConformanceApiClient.PlanModule planModule = runner.Modules.FirstOrDefault(candidate => candidate.Name == module)
            ?? throw new InvalidOperationException($"The suite's plan {runner.CreatedPlan.Name} has no module {module}; update"
                + $" TransmitterConformancePlans.KnownModules to the suite release in use (modules: {string.Join(", ", runner.Modules.Select(m => m.Name))})");
        ConformanceModuleResult result = await RunOnceAsync(runner, planModule);
        if (TransmitterConformancePlanRunner.CouldNotReachTheTransmitter(result))
        {
            // the container of the suite found no way to the host: nothing the transmitter did
            result = await RunOnceAsync(runner, planModule);
        }
        Assert.True(TransmitterConformancePlanRunner.Accepts(result), result.Summary());
    }

    private static async Task<ConformanceModuleResult> RunOnceAsync(TransmitterConformancePlanRunner runner, ConformanceApiClient.PlanModule module)
    {
        // a transmitter without streams for every module
        await using WebApplication transmitter = StartTransmitter(runner.Suite);
        await transmitter.StartAsync();
        try
        {
            return await runner.RunModuleAsync(module);
        }
        finally
        {
            await transmitter.StopAsync();
        }
    }

    /// <summary>
    /// Fails when the suite in use has other modules than the known ones, so that a new module of
    /// a newer suite is not silently left out.
    /// </summary>
    protected static async Task AssertKnownModulesAsync(TransmitterConformancePlan plan)
    {
        TransmitterConformancePlanRunner runner = await RunnerOf(plan);
        string[] modules = [.. runner.Modules.Select(module => module.Name)];
        // with all of them, for whoever has to bring the list up to a newer suite
        Assert.True(plan.KnownModules().SequenceEqual(modules), "The plan of the suite in use has the modules:\n\"" + string.Join("\",\n\"", modules) + "\"");
    }

    /// <summary>
    /// The transmitter under test as the suite reaches it: on the port of the harness, with its
    /// TLS identity, pushing to a suite whose certificate it trusts.
    /// </summary>
    internal static WebApplication StartTransmitter(ConformanceSuite suite)
    {
        return CtsTransmitterApplication.Build([], builder =>
        {
            Dictionary<string, string?> settings = new(CtsTransmitterApplication.TransmitterSettings(), StringComparer.Ordinal)
            {
                [CtsTransmitterApplication.ConfigurationSection + ":Server:Url"] = "https://0.0.0.0:" + TransmitterConformancePlanRunner.TransmitterPort,
                [CtsTransmitterApplication.ConfigurationSection + ":Suite:CertificateFile"] = suite.CertificateFile,
                [SsfTransmitterOptions.ConfigurationSection + ":Issuer"] = TransmitterConformancePlanRunner.Issuer(suite),
                [SsfTransmitterOptions.ConfigurationSection + ":Receivers:" + CtsTransmitterApplication.SuiteReceiver + ":AccessToken"] = AccessToken,
                [SsfTransmitterOptions.ConfigurationSection + ":Signing:Key"] = SigningKeyFile.Value,
                [SsfTransmitterOptions.ConfigurationSection + ":Signing:KeyId"] = "conformance-key",
            };
            builder.Configuration.AddInMemoryCollection(settings);
        });
    }

    private static Task<TransmitterConformancePlanRunner> RunnerOf(TransmitterConformancePlan plan)
    {
        return Runners.GetOrAdd(plan, p => new Lazy<Task<TransmitterConformancePlanRunner>>(async () =>
        {
            ConformanceSuite suite = await ConformanceSuite.InstanceAsync();
            using ILoggerFactory loggers = LoggerFactory.Create(logging => logging.AddConsole());
            return await TransmitterConformancePlanRunner.CreateAsync(suite, p, AccessToken, loggers.CreateLogger<TransmitterConformancePlanRunner>());
        })).Value;
    }
}

[Collection(ConformanceCollection.Name)]
[Trait("Category", "conformance")]
public sealed class Ssf10PollTransmitterConformanceTests : TransmitterConformanceTests
{
    public static IEnumerable<object[]> Modules => ModulesOf(TransmitterConformancePlan.Ssf10Poll);

    [ConformanceTheory]
    [MemberData(nameof(Modules))]
    public Task Conformance(string module) => RunModuleAsync(TransmitterConformancePlan.Ssf10Poll, module);

    [ConformanceFact]
    public Task PlanHasTheKnownModules() => AssertKnownModulesAsync(TransmitterConformancePlan.Ssf10Poll);
}

[Collection(ConformanceCollection.Name)]
[Trait("Category", "conformance")]
public sealed class Ssf10PushTransmitterConformanceTests : TransmitterConformanceTests
{
    public static IEnumerable<object[]> Modules => ModulesOf(TransmitterConformancePlan.Ssf10Push);

    [ConformanceTheory]
    [MemberData(nameof(Modules))]
    public Task Conformance(string module) => RunModuleAsync(TransmitterConformancePlan.Ssf10Push, module);

    [ConformanceFact]
    public Task PlanHasTheKnownModules() => AssertKnownModulesAsync(TransmitterConformancePlan.Ssf10Push);
}

[Collection(ConformanceCollection.Name)]
[Trait("Category", "conformance")]
public sealed class CaepInterop10PollTransmitterConformanceTests : TransmitterConformanceTests
{
    public static IEnumerable<object[]> Modules => ModulesOf(TransmitterConformancePlan.CaepInterop10Poll);

    [ConformanceTheory]
    [MemberData(nameof(Modules))]
    public Task Conformance(string module) => RunModuleAsync(TransmitterConformancePlan.CaepInterop10Poll, module);

    [ConformanceFact]
    public Task PlanHasTheKnownModules() => AssertKnownModulesAsync(TransmitterConformancePlan.CaepInterop10Poll);
}

[Collection(ConformanceCollection.Name)]
[Trait("Category", "conformance")]
public sealed class CaepInterop10PushTransmitterConformanceTests : TransmitterConformanceTests
{
    public static IEnumerable<object[]> Modules => ModulesOf(TransmitterConformancePlan.CaepInterop10Push);

    [ConformanceTheory]
    [MemberData(nameof(Modules))]
    public Task Conformance(string module) => RunModuleAsync(TransmitterConformancePlan.CaepInterop10Push, module);

    [ConformanceFact]
    public Task PlanHasTheKnownModules() => AssertKnownModulesAsync(TransmitterConformancePlan.CaepInterop10Push);
}
