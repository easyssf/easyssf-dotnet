using EasySsf.Core.Support;
using EasySsf.Receiver.Hosting;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Receiver.AspNetCore;

/// <summary>
/// Maps the push endpoint of the receiver.
/// </summary>
public static class SsfPushEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the endpoints the transmitters push SETs to (RFC 8935), <c>POST</c> and open to anonymous
    /// requests, as a SET is authenticated by its signature and the optional <c>Authorization</c>
    /// header the <see cref="Push.SsfPushHandler"/> checks; other methods on the paths get a
    /// <c>405</c>. Which endpoints there are is up to <see cref="SsfPushOptions.Endpoints"/>:
    /// <list type="bullet">
    /// <item><c>Shared</c>, the default: one for all transmitters at
    /// <see cref="SsfPushOptions.EndpointPath"/> (<c>/ssf/push</c> by default), where the issuer of
    /// a SET tells its transmitter;</item>
    /// <item><c>PerTransmitter</c>: one for each transmitter that delivers by push, at the endpoint
    /// path followed by its name (<c>/ssf/push/default</c>, <c>/ssf/push/&lt;name&gt;</c>), which
    /// checks the header of that transmitter before it reads the body and takes the SETs of that
    /// transmitter only; any other name is answered with <c>404</c>;</item>
    /// <item><c>Both</c>.</item>
    /// </list>
    /// Requires <see cref="SsfReceiverServiceCollectionExtensions.AddSsfReceiver(IServiceCollection)"/>.
    /// A receiver that is switched off (<c>Enabled=false</c>) has no push endpoint.
    /// </summary>
    /// <param name="endpoints">the endpoints of the application</param>
    /// <param name="pattern">the path of the shared endpoint, from which the ones per transmitter are derived; <see cref="SsfPushOptions.EndpointPath"/> if <see langword="null"/></param>
    /// <returns>the endpoints, to add conventions such as a rate limiter to all of them</returns>
    public static IEndpointConventionBuilder MapSsfPush(this IEndpointRouteBuilder endpoints, string? pattern = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        SsfReceiverOptions options = endpoints.ServiceProvider.GetRequiredService<IOptions<SsfReceiverOptions>>().Value;
        if (!options.Enabled)
        {
            // switched off entirely: no endpoint, so that no SET is verified, handled or acted on
            endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(SsfPushEndpointRouteBuilderExtensions))
                .LogInformation("The SSF receiver is switched off ({Key}=false): no push endpoint is mapped",
                    SsfReceiverDefaults.ConfigurationSection + ":Enabled");
            return endpoints.MapGroup("");
        }
        string path = pattern ?? options.Push.EndpointPath;
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/'))
        {
            throw new SsfReceiverConfigurationException(SsfReceiverDefaults.ConfigurationSection + ":Push:EndpointPath", path,
                "The path of the push endpoint must start with '/'");
        }
        // the paths of the endpoints per transmitter are derived from it
        path = (path.Length > 1 && path.EndsWith('/')) ? path[..^1] : path;
        ILogger? logger = endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(SsfPushEndpointRouteBuilderExtensions));
        SsfPushEndpoints which = options.Push.Endpoints;
        // a group, so that a convention the application adds applies to every push endpoint
        RouteGroupBuilder group = endpoints.MapGroup("");
        if (which != SsfPushEndpoints.PerTransmitter)
        {
            logger?.LogInformation("Receiving SSF security events at {Path}", path);
            group.MapPost(path, SsfPushEndpoint.HandleAsync).AllowAnonymous().WithDisplayName("SSF push endpoint");
        }
        if (which != SsfPushEndpoints.Shared)
        {
            string transmitterPath = TransmitterEndpointPath(path);
            List<string> pushing = PushingTransmitters(options, path, which, logger);
            logger?.LogInformation("Receiving SSF security events at {Path} for the transmitters {Transmitters}", transmitterPath,
                string.Join(", ", pushing));
            group.MapPost(transmitterPath, SsfPushEndpoint.HandleForTransmitterAsync).AllowAnonymous()
                .WithDisplayName("SSF push endpoint of a transmitter");
        }
        return group;
    }

    /// <summary>
    /// The path pattern of the push endpoints per transmitter: the path of the shared endpoint
    /// followed by the name of the transmitter.
    /// </summary>
    internal static string TransmitterEndpointPath(string pushEndpointPath)
    {
        return ((pushEndpointPath == "/") ? "" : pushEndpointPath) + "/{" + SsfPushEndpoint.TransmitterName + "}";
    }

    /// <summary>
    /// The names of the transmitters that deliver by PUSH. A stream the receiver manages tells the
    /// transmitter where to push: where only the endpoints per transmitter exist, a URL that does
    /// not end with the path of the transmitter is most likely the one of the shared endpoint, which
    /// answers with 404. A warning and no error: a reverse proxy may map another path to this one.
    /// </summary>
    private static List<string> PushingTransmitters(SsfReceiverOptions options, string path, SsfPushEndpoints which, ILogger? logger)
    {
        List<string> pushing = [];
        IReadOnlyDictionary<string, SsfTransmitterOptions> configured;
        try
        {
            configured = options.ConfiguredTransmitters();
        }
        catch (SsfReceiverConfigurationException)
        {
            // reported when the transmitters are built
            return pushing;
        }
        foreach ((string name, SsfTransmitterOptions transmitter) in configured)
        {
            if (transmitter.DeliveryMethod != Core.SsfDeliveryMethod.Push)
            {
                continue;
            }
            pushing.Add(name);
            Uri? deliveryEndpointUrl = transmitter.Push.DeliveryEndpointUrl;
            string expected = ((path == "/") ? "" : path) + "/" + name;
            if (which == SsfPushEndpoints.PerTransmitter && deliveryEndpointUrl is not null
                    && !deliveryEndpointUrl.AbsolutePath.EndsWith(expected, StringComparison.Ordinal))
            {
                logger?.LogWarning("The push delivery endpoint URL of the SSF transmitter '{Name}', {Url}, does not end with {Expected}, the path"
                    + " of the push endpoint of that transmitter. The shared endpoint at {Path} is switched off ({Setting}).",
                    name, SsfUris.ForMessage(deliveryEndpointUrl), expected, path, SsfReceiverDefaults.ConfigurationSection + ":Push:Endpoints");
            }
        }
        return pushing;
    }
}
