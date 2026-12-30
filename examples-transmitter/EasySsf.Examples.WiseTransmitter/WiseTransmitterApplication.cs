using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Examples.WiseTransmitter;

/// <summary>
/// The transmitter of a trust domain authority: it tells its relying parties what happens to the
/// workloads of the trust domain, with the events of the Workload Identity Shared Events profile
/// (OpenID WISE). The profile is a draft, so the library has no constants for its event types:
/// <c>appsettings.json</c> names the family and its event types, <see cref="WiseEventType"/> says
/// what each is about, and <see cref="WorkloadEvents"/> publishes them. Everything is in memory.
/// </summary>
public static class WiseTransmitterApplication
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        // a trust domain a receiver added (wimse://trust.example.com, the Workload Identifier
        // Origin) stands for every workload under it (wimse://trust.example.com/workload/...)
        builder.Services.AddSingleton(SsfSubjectMatchers.UriOrigin);
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        WebApplication app = builder.Build();
        app.MapSsfTransmitter();
        app.MapWorkloadEvents(app.Configuration["Example:TrustDomain"] ?? "trust.example.com");
        return app;
    }
}
