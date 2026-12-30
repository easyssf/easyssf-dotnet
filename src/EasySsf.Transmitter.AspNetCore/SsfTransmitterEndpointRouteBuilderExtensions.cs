using System.Security.Cryptography.X509Certificates;

using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Http;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.AspNetCore;

/// <summary>
/// Maps the endpoints of the transmitter.
/// </summary>
public static class SsfTransmitterEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the endpoints of the transmitter: its metadata at <c>/.well-known/ssf-configuration</c>
    /// before the path of its issuer (SSF 1.0, section 7.2), and everything below that path. The
    /// endpoints are open to anonymous requests as far as ASP.NET Core is concerned: the
    /// transmitter asks who is calling itself, and its metadata and keys are public.
    /// <para>
    /// A request is taken for one to the issuer whatever host it came to: behind a reverse proxy
    /// the application is not called by the name of its issuer. The URL a DPoP proof is held
    /// against is the issuer's with the path of the request.
    /// </para>
    /// </summary>
    /// <returns>a builder for conventions that apply to every endpoint of the transmitter, a rate limit for instance</returns>
    public static IEndpointConventionBuilder MapSsfTransmitter(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        RouteGroupBuilder group = endpoints.MapGroup("");
        SsfTransmitterOptions options = endpoints.ServiceProvider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value;
        if (!options.Enabled)
        {
            return group;
        }
        Uri issuer = endpoints.ServiceProvider.GetRequiredService<SsfTransmitter>().Settings.IssuerUri;
        string path = issuer.AbsolutePath.TrimEnd('/');
        group.Map("/.well-known/ssf-configuration" + path, HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter metadata");
        group.Map(path + "/{**endpoint}", HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter");
        return group;
    }

    private static async Task HandleAsync(HttpContext context)
    {
        SsfTransmitterEndpoints endpoints = context.RequestServices.GetRequiredService<SsfTransmitterEndpoints>();
        Uri issuer = context.RequestServices.GetRequiredService<SsfTransmitter>().Settings.IssuerUri;
        HttpRequest request = context.Request;
        // one byte more than the largest body, so that one that is too large is told from one that fits
        byte[] buffer = new byte[SsfTransmitterEndpoints.MaxRequestSize + 1];
        int read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, context.RequestAborted).ConfigureAwait(false);
        X509Certificate2? certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted).ConfigureAwait(false);
        // several DPoP headers are one too many (RFC 9449, section 4.3), which the comma tells
        string? dpop = request.Headers.TryGetValue("DPoP", out Microsoft.Extensions.Primitives.StringValues proofs) ? string.Join(",", proofs.ToArray()) : null;
        Uri url = new(issuer.GetLeftPart(UriPartial.Authority) + request.PathBase.ToUriComponent() + request.Path.ToUriComponent() + request.QueryString.ToUriComponent());
        SsfEndpointResponse answer = await endpoints.HandleAsync(new SsfEndpointRequest(request.Method, url,
            request.Headers.Authorization.Count > 0 ? request.Headers.Authorization.ToString() : null,
            (read > 0) ? buffer.AsMemory(0, read) : null, dpop, certificate), context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = answer.Status;
        foreach ((string name, string value) in answer.Headers)
        {
            context.Response.Headers[name] = value;
        }
        if (answer.Body is not null)
        {
            context.Response.ContentType = "application/json";
            if (request.Headers.Authorization.Count > 0)
            {
                // metadata and keys may be cached by whoever is in between, what a receiver is told may not
                context.Response.Headers.CacheControl = "no-store";
            }
            await context.Response.WriteAsync(answer.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
