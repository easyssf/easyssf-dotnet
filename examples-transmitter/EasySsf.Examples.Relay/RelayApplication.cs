using EasySsf.Receiver.Hosting;
using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Hosting;

// the receiver has options for each of its transmitters under the same name
using SsfTransmitterOptions = EasySsf.Transmitter.Hosting.SsfTransmitterOptions;

namespace EasySsf.Examples.Relay;

/// <summary>
/// An application between an identity provider and the services behind it. Towards the identity
/// provider it is a receiver (<c>EasySsf:Receiver</c>): it creates a stream at the transmitter
/// and polls it. Towards its services it is a transmitter of its own (<c>EasySsf:Transmitter</c>),
/// with its own issuer, key and receivers. <see cref="RelayHandler"/> is all there is between the
/// two. Everything is kept in memory: after a restart the services create their streams again.
/// </summary>
public static class RelayApplication
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        builder.AddSsfReceiver().AddEventHandler<RelayHandler>();
        WebApplication app = builder.Build();
        app.MapSsfTransmitter();
        return app;
    }
}
