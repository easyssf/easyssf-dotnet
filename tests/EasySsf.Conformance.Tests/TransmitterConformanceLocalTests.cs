using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using EasySsf.Conformance.Transmitter;
using EasySsf.Core;
using EasySsf.Testing.Conformance;
using EasySsf.Testing.Conformance.Transmitter;
using EasySsf.Transmitter.Hosting;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Conformance.Tests;

/// <summary>
/// What of the transmitter plans can be tested without the suite, and so with every build: the
/// plans as they are created, what a module may end with, and the transmitter under test.
/// </summary>
public sealed class TransmitterConformanceLocalTests
{
    [Fact]
    public void EveryPlanHasItsVariantItsAliasAndTheTransmitterInItsConfiguration()
    {
        foreach (TransmitterConformancePlan plan in TransmitterConformancePlans.All)
        {
            IReadOnlyDictionary<string, string> variant = plan.Variant();
            Assert.Equal((plan.DeliveryMethod() == SsfDeliveryMethod.Push) ? "push" : "poll", variant["ssf_delivery_mode"]);
            Assert.Equal("static", variant["ssf_auth_mode"]);
            Assert.Equal("discovery", variant["ssf_server_metadata"]);
            // the plan of the CAEP Interoperability Profile fixes the profile itself
            Assert.Equal(!plan.IsCaepInterop(), variant.ContainsKey("ssf_profile"));
            System.Text.Json.Nodes.JsonObject config = plan.SuiteConfig("https://host.docker.internal:9445", "token-1");
            Assert.Equal(plan.Alias(), config["alias"]!.GetValue<string>());
            Assert.DoesNotContain('.', plan.Alias());
            Assert.Equal("https://host.docker.internal:9445", config["ssf"]!["transmitter"]!["issuer"]!.GetValue<string>());
            Assert.Equal("token-1", config["ssf"]!["transmitter"]!["access_token"]!.GetValue<string>());
            Assert.Equal(plan.KnownModules().Count, plan.KnownModules().Distinct().Count());
            Assert.Equal(plan.IsCaepInterop(), plan.KnownModules().Contains(TransmitterConformancePlans.CaepInteropModule));
        }
        Assert.Equal(4, TransmitterConformancePlans.All.Select(plan => plan.Alias()).Distinct().Count());
        Assert.Equal(TransmitterConformancePlans.SsfTransmitterPlan, TransmitterConformancePlan.Ssf10Push.PlanName());
        Assert.Equal(TransmitterConformancePlans.CaepTransmitterPlan, TransmitterConformancePlan.CaepInterop10Poll.PlanName());
        Assert.Equal((33, 27, 25, 19), (TransmitterConformancePlan.Ssf10Poll.KnownModules().Count, TransmitterConformancePlan.Ssf10Push.KnownModules().Count,
            TransmitterConformancePlan.CaepInterop10Poll.KnownModules().Count, TransmitterConformancePlan.CaepInterop10Push.KnownModules().Count));
    }

    /// <summary>
    /// A module has to pass. The one that asks for a second stream may be skipped, and on macOS,
    /// where a .NET server takes no connection with TLS 1.3, the warning about that alone is no
    /// failure; any other warning is, and that one is where TLS 1.3 can be served.
    /// </summary>
    [Fact]
    public void ModuleHasToPassButForWhatTheTransmitterUnderTestCannotDo()
    {
        const string tls13 = "{\"result\":\"WARNING\",\"src\":\"EnsureTLS13OrLater\",\"msg\":\"Failed to make TLS connection\"}";
        const string txn = "{\"result\":\"WARNING\",\"src\":\"OIDSSFWarnSecurityEventTokenTxnClaimMissing\",\"msg\":\"The SET does not contain a 'txn' claim\"}";
        Assert.True(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-stream-control-happy-path", "PASSED", "[]"), true));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-stream-control-happy-path", "FAILED", "[]"), false));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-stream-control-happy-path", "SKIPPED", "[]"), false));
        Assert.True(TransmitterConformancePlanRunner.Accepts(Result(TransmitterConformancePlans.PollEndpointPerStreamModule, "SKIPPED", "[]"), true));

        Assert.True(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-transmitter-metadata", "WARNING", "[" + tls13 + "]"), servesTls13: false));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-transmitter-metadata", "WARNING", "[" + tls13 + "]"), servesTls13: true));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-transmitter-metadata", "WARNING", "[" + tls13 + "," + txn + "]"), servesTls13: false));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-transmitter-metadata", "WARNING", "[]"), servesTls13: false));
        Assert.False(TransmitterConformancePlanRunner.Accepts(Result("openid-ssf-transmitter-metadata", "FAILED", "[" + tls13 + "]"), servesTls13: false));
    }

    [Fact]
    public void ModuleTheSuiteCouldNotReachTheTransmitterForIsWorthAnotherRun()
    {
        const string unreachable = "{\"result\":\"FAILURE\",\"src\":\"OIDSSFCreateStreamConfigCall\",\"msg\":\"Call to protected resource failed - Network is unreachable\"}";
        const string refused = "{\"result\":\"FAILURE\",\"src\":\"OIDSSFCreateStreamConfigCall\",\"msg\":\"Call to protected resource failed - 400\"}";
        Assert.True(TransmitterConformancePlanRunner.CouldNotReachTheTransmitter(Result("openid-ssf-stream-control-happy-path", "FAILED", "[" + unreachable + "]")));
        Assert.False(TransmitterConformancePlanRunner.CouldNotReachTheTransmitter(Result("openid-ssf-stream-control-happy-path", "FAILED", "[" + refused + "]")));
        Assert.False(TransmitterConformancePlanRunner.CouldNotReachTheTransmitter(Result("openid-ssf-stream-control-happy-path", "PASSED", "[]")));
    }

    private static ConformanceModuleResult Result(string module, string result, string logs)
    {
        ConformanceApiClient.PlanModule planModule = new(module, new Dictionary<string, string>());
        ConformanceApiClient.Plan plan = new("plan-1", TransmitterConformancePlans.SsfTransmitterPlan, new Dictionary<string, string>(), [planModule],
            new Uri("https://localhost:18443/plan-detail.html?plan=plan-1"));
        return new ConformanceModuleResult(plan, planModule, "module-1", "FINISHED", result, JsonDocument.Parse(logs).RootElement.Clone(),
            new Uri("https://localhost:18443/log-detail.html?log=module-1"));
    }

    /// <summary>
    /// The transmitter under test as the suite finds it: metadata that names OAuth 2.0 as the
    /// CAEP Interoperability Profile asks, a stream for the access token of the suite, and, as
    /// nobody triggers events at it, CAEP events when a verification is asked for.
    /// </summary>
    [Fact]
    public async Task TransmitterUnderTestSendsCaepEventsWhenAVerificationIsAskedFor()
    {
        const string issuer = "https://transmitter.example";
        await using WebApplication transmitter = CtsTransmitterApplication.Build([], builder =>
        {
            Dictionary<string, string?> settings = new(CtsTransmitterApplication.TransmitterSettings(), StringComparer.Ordinal)
            {
                [CtsTransmitterApplication.ConfigurationSection + ":Server:Url"] = "https://127.0.0.1:0",
                // the settings of the receiver under test, which are next to the tests in a clean
                // build (its appsettings.json): they are none of the transmitter's, whose section
                // is its own. Files that are not there, as on a machine nobody made them on
                ["Cts:Server:CertificateFile"] = "certs/no-such-certificate.pem",
                ["Cts:Server:KeyFile"] = "certs/no-such-key.pem",
                [SsfTransmitterOptions.ConfigurationSection + ":Issuer"] = issuer,
                [SsfTransmitterOptions.ConfigurationSection + ":Receivers:" + CtsTransmitterApplication.SuiteReceiver + ":AccessToken"] = "token-1",
            };
            builder.Configuration.AddInMemoryCollection(settings);
        });
        await transmitter.StartAsync();
        try
        {
            Uri server = new(transmitter.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            // the TLS identity of the harness, which is no certificate of a public authority
            using HttpClient http = ConformanceHttpClients.Create(TransmitterConformancePlanRunner.TransmitterCertificate(), false, TimeSpan.FromSeconds(10));
            http.BaseAddress = server;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token-1");

            JsonElement metadata = await JsonAsync(await http.GetAsync("/.well-known/ssf-configuration"));
            Assert.Equal(issuer, metadata.GetProperty("issuer").GetString());
            Assert.Equal("urn:ietf:rfc:6749", metadata.GetProperty("authorization_schemes")[0].GetProperty("spec_urn").GetString());

            JsonElement stream = await JsonAsync(await http.PostAsync("/streams", Json("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}")));
            string streamId = stream.GetProperty("stream_id").GetString()!;
            Assert.Equal(["https://receiver.example/conformance-suite"], stream.GetProperty("aud").EnumerateArray().Select(aud => aud.GetString()));
            Assert.Equal(4, stream.GetProperty("events_delivered").GetArrayLength());

            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await http.PostAsync("/verify", Json("{\"stream_id\":\"" + streamId + "\",\"state\":\"s-1\"}"))).StatusCode);
            JsonElement polled = await JsonAsync(await http.PostAsync("/poll/" + streamId, Json("{}")));
            string[] eventTypes = [.. polled.GetProperty("sets").EnumerateObject().Select(set => Claims(set.Value.GetString()!).GetProperty("events").EnumerateObject().Single().Name)];
            Assert.Equal(
            [
                "https://schemas.openid.net/secevent/ssf/event-type/verification",
                "https://schemas.openid.net/secevent/caep/event-type/session-revoked",
                "https://schemas.openid.net/secevent/caep/event-type/credential-change",
                "https://schemas.openid.net/secevent/caep/event-type/device-compliance-change",
                "https://schemas.openid.net/secevent/caep/event-type/risk-level-change",
            ], eventTypes);
        }
        finally
        {
            await transmitter.StopAsync();
        }
    }

    private static StringContent Json(string body)
    {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, (int)response.StatusCode + " " + body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static JsonElement Claims(string set)
    {
        string payload = set.Split('.')[1].Replace('-', '+').Replace('_', '/');
        return JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '='))).RootElement.Clone();
    }
}
