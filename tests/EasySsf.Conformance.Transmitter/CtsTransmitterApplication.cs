using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Testing.Conformance;
using EasySsf.Transmitter;
using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Stream;

using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace EasySsf.Conformance.Transmitter;

/// <summary>
/// The transmitter under test for the transmitter plans of the OpenID conformance suite: an
/// ASP.NET Core application with <c>AddSsfTransmitter()</c> and <c>MapSsfTransmitter()</c>,
/// configured with <c>EasySsf:Transmitter</c> alone. What it adds is what the suite needs and an
/// application would not have: trust in the certificate of the suite for the pushes, and CAEP
/// events nobody triggers. Configured at <c>Cts</c>, see <c>appsettings.json</c>.
/// </summary>
public static class CtsTransmitterApplication
{
    /// <summary>
    /// The configuration section of what is the application's own: where it listens, and the
    /// certificate of the suite.
    /// </summary>
    public const string ConfigurationSection = "CtsTransmitter";

    /// <summary>
    /// Where the application listens by default (<c>CtsTransmitter:Server:Url</c>); the suite only calls
    /// <c>https</c> issuers.
    /// </summary>
    public const string DefaultServerUrl = "https://localhost:9445";

    /// <summary>
    /// The event types the transmitter under test supports: the ones the module of the CAEP
    /// Interoperability Profile asks for, and one more.
    /// </summary>
    public static IReadOnlyList<string> EventsSupported { get; } =
        ["CaepSessionRevoked", "CaepCredentialChange", "CaepDeviceComplianceChange", "CaepRiskLevelChange"];

    /// <summary>
    /// The receiver the suite is: known by the access token the plan was created with.
    /// </summary>
    public const string SuiteReceiver = "conformance-suite";

    /// <summary>
    /// The settings of the transmitter under test, but for its issuer, the access token of the
    /// suite and its signing key: the events it supports, what its metadata says of how a
    /// receiver is authorized, and the audience of the suite.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> TransmitterSettings()
    {
        Dictionary<string, string?> settings = new(StringComparer.Ordinal)
        {
            // CAEP Interoperability Profile 1.0, section 2.3.7; the suite authenticates with a
            // token it was given all the same
            [SsfTransmitterOptions.ConfigurationSection + ":AuthorizationSchemes:0"] = "urn:ietf:rfc:6749",
            [SsfTransmitterOptions.ConfigurationSection + ":Receivers:" + SuiteReceiver + ":Audience:0"] = "https://receiver.example/conformance-suite",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
        };
        for (int i = 0; i < EventsSupported.Count; i++)
        {
            settings[SsfTransmitterOptions.ConfigurationSection + ":EventsSupported:" + i] = EventsSupported[i];
        }
        return settings;
    }

    /// <summary>
    /// What the application is run with by hand, against a suite on the same machine: the port
    /// of the harness, the issuer the suite reaches it by, and an access token to give the suite.
    /// </summary>
    public static IDictionary<string, string?> StandaloneDefaults
    {
        get
        {
            Dictionary<string, string?> defaults = new(TransmitterSettings(), StringComparer.Ordinal)
            {
                [ConfigurationSection + ":Server:Url"] = "https://0.0.0.0:" + ConformanceSettings.TransmitterPort,
                [ConfigurationSection + ":Suite:TrustAllCertificates"] = "true",
                [SsfTransmitterOptions.ConfigurationSection + ":Issuer"] = "https://host.docker.internal:" + ConformanceSettings.TransmitterPort,
                [SsfTransmitterOptions.ConfigurationSection + ":Receivers:" + SuiteReceiver + ":AccessToken"] = "easyssf-dotnet-transmitter-access-token",
            };
            return defaults;
        }
    }

    /// <summary>
    /// Builds the application.
    /// </summary>
    /// <param name="args">the arguments of the process</param>
    /// <param name="configure">adds configuration, before anything is read from it</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        ConfigureServer(builder);
        IConfigurationSection suite = builder.Configuration.GetSection(ConfigurationSection + ":Suite");
        // the pushes go to the suite, whose certificate is its own
        builder.Services.AddHttpClient(SsfTransmitterServiceCollectionExtensions.PushHttpClientName).ConfigurePrimaryHttpMessageHandler(() =>
        {
            SocketsHttpHandler handler = new() { ConnectTimeout = TimeSpan.FromSeconds(10) };
            string? certificateFile = suite["CertificateFile"];
            if (string.Equals(suite["TrustAllCertificates"], "true", StringComparison.OrdinalIgnoreCase))
            {
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }
            else if (!string.IsNullOrWhiteSpace(certificateFile))
            {
                string pinned = ConformanceHttpClients.LoadCertificate(File.ReadAllBytes(certificateFile))
                    .GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None || (certificate is not null && string.Equals(
                        certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), pinned, StringComparison.OrdinalIgnoreCase));
            }
            return handler;
        });
        builder.Services.AddSingleton<ISsfVerificationListener, CaepEventsOnVerification>();
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        WebApplication app = builder.Build();
        app.MapSsfTransmitter();
        // something of the application next to the transmitter
        app.MapGet("/up", () => "up");
        return app;
    }

    /// <summary>
    /// The module of the CAEP Interoperability Profile asks for a verification and then waits for
    /// events: nobody is there to trigger them, so the verification request does.
    /// </summary>
    private sealed class CaepEventsOnVerification(IServiceProvider services, ILogger<CaepEventsOnVerification> logger) : ISsfVerificationListener
    {
        private static readonly SsfSubject User = SsfSubject.ForIssSub("https://idp.example.com", "user-1234");

        public async ValueTask VerificationRequestedAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
        {
            // asked for here: the transmitter is made with this listener
            SsfTransmitter transmitter = services.GetRequiredService<SsfTransmitter>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            JsonObject Payload(params (string Name, JsonNode Value)[] members)
            {
                JsonObject payload = new() { ["event_timestamp"] = now };
                foreach ((string name, JsonNode value) in members)
                {
                    payload[name] = value;
                }
                return payload;
            }
            JsonObject Reason() => new() { ["en"] = "Triggered for the conformance test" };
            foreach ((string eventType, JsonObject payload) in new[]
            {
                ("CaepSessionRevoked", Payload(("initiating_entity", "admin"), ("reason_admin", Reason()))),
                ("CaepCredentialChange", Payload(("credential_type", "password"), ("change_type", "update"), ("initiating_entity", "user"),
                    ("reason_admin", Reason()))),
                ("CaepDeviceComplianceChange", Payload(("previous_status", "compliant"), ("current_status", "not-compliant"), ("initiating_entity", "policy"),
                    ("reason_admin", Reason()))),
                ("CaepRiskLevelChange", Payload(("principal", "USER"), ("previous_level", "LOW"), ("current_level", "HIGH"),
                    ("risk_reason", "PASSWORD_FOUND_IN_DATA_BREACH"), ("initiating_entity", "system"))),
            })
            {
                await transmitter.PublishAsync(SsfCaepEvent.Of(eventType, SsfJson.ToElement(payload))!, User, cancellationToken: cancellationToken);
            }
            logger.LogInformation("Published the CAEP events for stream {StreamId}", stream.StreamId);
        }
    }

    /// <summary>
    /// Listens where <c>CtsTransmitter:Server:Url</c> says, with TLS from the configured PEM files for an
    /// <c>https</c> URL.
    /// </summary>
    private static void ConfigureServer(WebApplicationBuilder builder)
    {
        IConfigurationSection server = builder.Configuration.GetSection(ConfigurationSection + ":Server");
        Uri url = new(server["Url"] ?? DefaultServerUrl);
        X509Certificate2? certificate = null;
        if (url.Scheme == Uri.UriSchemeHttps)
        {
            string? certificateFile = server["CertificateFile"];
            string? keyFile = server["KeyFile"];
            // the TLS identity the harness ships unless files are named; the suite accepts any
            certificate = (certificateFile is not null && keyFile is not null)
                ? ConformanceHttpClients.LoadCertificateWithKey(File.ReadAllText(certificateFile), File.ReadAllText(keyFile))
                : EasySsf.Testing.Conformance.Transmitter.TransmitterConformancePlanRunner.TransmitterCertificate();
        }
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            Action<ListenOptions> listen = options =>
            {
                if (certificate is not null)
                {
                    // CAEP Interoperability Profile 1.0, section 2.1: TLS 1.2 or later. Said here,
                    // as what a server takes without it is the default of its operating system,
                    // and macOS takes TLS 1.0 and 1.1 as well
                    options.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = certificate,
                        SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                    });
                }
            };
            if (url.Host is "0.0.0.0" or "*" or "+" or "[::]")
            {
                kestrel.ListenAnyIP(url.Port, listen);
            }
            else if (IPAddress.TryParse(url.Host, out IPAddress? address))
            {
                kestrel.Listen(address, url.Port, listen);
            }
            else
            {
                kestrel.ListenLocalhost(url.Port, listen);
            }
        });
    }
}
