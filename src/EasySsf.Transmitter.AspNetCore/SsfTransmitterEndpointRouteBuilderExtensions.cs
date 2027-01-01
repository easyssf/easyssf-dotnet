using System.Security.Cryptography.X509Certificates;

using EasySsf.Core;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Http;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        SsfTransmitterSettings settings = endpoints.ServiceProvider.GetRequiredService<SsfTransmitter>().Settings;
        Uri issuer = settings.IssuerUri;
        string path = issuer.AbsolutePath.TrimEnd('/');
        // the two public documents have routes of their own, so that they can be told from the
        // endpoints that need a token, see IsolateFromApplicationCors
        group.Map("/.well-known/ssf-configuration" + path, HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter metadata")
            .WithMetadata(SsfPublicDocument.Instance);
        group.Map(path + "/jwks", HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter keys").WithMetadata(SsfPublicDocument.Instance);
        if (settings.Profiles.Contains(SsfProfile.SseCaep))
        {
            // the metadata of the legacy profile, for the receivers of the drafts
            group.Map(SsfTransmitterEndpoints.SseWellKnownPath + path, HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter metadata of the legacy profile")
                .WithMetadata(SsfPublicDocument.Instance);
        }
        group.Map(path + "/{**endpoint}", HandleAsync).AllowAnonymous().WithDisplayName("SSF transmitter");
        return group;
    }

    /// <summary>
    /// What the CORS middleware of ASP.NET Core notes in the items of a request it looked at with
    /// its endpoint.
    /// </summary>
    private const string CorsMiddlewareInvoked = "__CorsMiddlewareWithEndpointInvoked";

    private static int _warnedOfApplicationCors;

    /// <summary>
    /// Says once that the CORS middleware of the application saw a request of another origin to
    /// an endpoint of the transmitter that was not kept from it: a policy the application has for
    /// all its endpoints then permits its origins for the endpoints that need a token as well.
    /// </summary>
    private static void WarnOfApplicationCors(HttpContext context)
    {
        if (Volatile.Read(ref _warnedOfApplicationCors) != 0 || !context.Request.Headers.ContainsKey("Origin")
                || !context.Items.ContainsKey(CorsMiddlewareInvoked) || context.GetEndpoint()?.Metadata.GetMetadata<ICorsMetadata>() is not null
                || Interlocked.Exchange(ref _warnedOfApplicationCors, 1) != 0)
        {
            return;
        }
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(SsfTransmitterEndpointRouteBuilderExtensions).FullName!).LogWarning(
            "The application has the CORS middleware, and its policy is not kept from the endpoints of the SSF transmitter: a policy for all"
            + " endpoints permits its origins for the endpoints a receiver authenticates for as well. Call"
            + " MapSsfTransmitter().IsolateFromApplicationCors()");
    }

    /// <summary>
    /// Marks the metadata and the JWK Set, which anyone may read.
    /// </summary>
    private sealed class SsfPublicDocument
    {
        internal static readonly SsfPublicDocument Instance = new();
    }

    /// <summary>
    /// Keeps a CORS policy the application has for all its endpoints
    /// (<c>app.UseCors("policy")</c>, or a default policy) from the endpoints of the transmitter:
    /// those a receiver authenticates for permit no request of another origin, whatever the
    /// application permits elsewhere (the draft of SSF 1.1, section 7.2), and the metadata and the
    /// JWK Set permit any origin to read them, without credentials, unless
    /// <c>EasySsf:Transmitter:Endpoints:Cors:Enabled</c> is off.
    /// <para>
    /// For an application that has the CORS middleware (<c>UseCors</c>) only: ASP.NET Core
    /// refuses a request to an endpoint with CORS metadata when the middleware did not run. An
    /// application without the middleware needs nothing, the transmitter answers for its public
    /// documents itself.
    /// </para>
    /// </summary>
    /// <param name="builder">what <see cref="MapSsfTransmitter"/> returned</param>
    public static TBuilder IsolateFromApplicationCors<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        // after everything else: the mark of a public document is there by then
        builder.Finally(endpoint =>
        {
            bool open = endpoint.Metadata.OfType<SsfPublicDocument>().Any()
                && endpoint.ApplicationServices.GetRequiredService<SsfTransmitterEndpoints>().CorsEnabled;
            if (open)
            {
                endpoint.Metadata.Add(new CorsPolicyMetadata(PublicDocuments));
            }
            else
            {
                endpoint.Metadata.Add(new DisableCorsAttribute());
            }
        });
        return builder;
    }

    /// <summary>
    /// What the transmitter says for its public documents itself, for the CORS middleware.
    /// </summary>
    private static readonly CorsPolicy PublicDocuments = new CorsPolicyBuilder().AllowAnyOrigin().WithMethods("GET").AllowAnyHeader()
        .SetPreflightMaxAge(TimeSpan.FromDays(1)).Build();

    /// <summary>
    /// Answers the requests to the endpoints of every transmitter of the application, one per
    /// tenant: a request is one for a transmitter when its URL is below the issuer of one that is
    /// known at that moment (<c>SsfTransmitters</c>, or the <c>ISsfTransmitterResolver</c> of the
    /// application), and every other request goes on to the application. No route is added per
    /// tenant, so tenants may come and go while the application runs.
    /// <para>
    /// Other than <see cref="MapSsfTransmitter"/>, which takes every request for one to the
    /// issuer of the configuration, the transmitter is found by the scheme and the host the
    /// request came with: behind a reverse proxy the application needs the forwarded headers
    /// (<c>UseForwardedHeaders</c>) before this. Put it before the CORS, authentication and
    /// authorization middleware of the application: the transmitters ask who is calling
    /// themselves, permit another origin for their metadata and keys only, and a policy of the
    /// application never reaches their endpoints then.
    /// </para>
    /// </summary>
    public static IApplicationBuilder UseSsfTransmitters(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            HttpRequest request = context.Request;
            string path = request.PathBase.ToUriComponent() + request.Path.ToUriComponent();
            // by its shape first, which looks nothing up: most requests are the application's
            if (request.Host.HasValue && SsfTransmitterEndpoints.MayHandle(path)
                    && Uri.TryCreate(request.Scheme + "://" + request.Host.ToUriComponent() + path + request.QueryString.ToUriComponent(), UriKind.Absolute, out Uri? url))
            {
                SsfTransmitterEndpoints endpoints = context.RequestServices.GetRequiredService<SsfTransmitterEndpoints>();
                if (await endpoints.HandlesAsync(url, context.RequestAborted).ConfigureAwait(false))
                {
                    await HandleAsync(context, endpoints, url).ConfigureAwait(false);
                    return;
                }
            }
            await next(context).ConfigureAwait(false);
        });
    }

    private static Task HandleAsync(HttpContext context)
    {
        SsfTransmitterEndpoints endpoints = context.RequestServices.GetRequiredService<SsfTransmitterEndpoints>();
        Uri issuer = context.RequestServices.GetRequiredService<SsfTransmitter>().Settings.IssuerUri;
        HttpRequest request = context.Request;
        WarnOfApplicationCors(context);
        return HandleAsync(context, endpoints,
            new Uri(issuer.GetLeftPart(UriPartial.Authority) + request.PathBase.ToUriComponent() + request.Path.ToUriComponent() + request.QueryString.ToUriComponent()));
    }

    private static async Task HandleAsync(HttpContext context, SsfTransmitterEndpoints endpoints, Uri url)
    {
        HttpRequest request = context.Request;
        // one byte more than the largest body, so that one that is too large is told from one that fits
        byte[] buffer = new byte[SsfTransmitterEndpoints.MaxRequestSize + 1];
        int read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, context.RequestAborted).ConfigureAwait(false);
        X509Certificate2? certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted).ConfigureAwait(false);
        // several DPoP headers are one too many (RFC 9449, section 4.3), which the comma tells
        string? dpop = request.Headers.TryGetValue("DPoP", out Microsoft.Extensions.Primitives.StringValues proofs) ? string.Join(",", proofs.ToArray()) : null;
        // what a page of another origin is told by (Fetch Standard, "CORS protocol")
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "Origin", "Access-Control-Request-Method", "Access-Control-Request-Headers" })
        {
            if (request.Headers.TryGetValue(name, out Microsoft.Extensions.Primitives.StringValues values) && values.Count > 0)
            {
                headers[name] = values.ToString();
            }
        }
        SsfEndpointResponse answer = await endpoints.HandleAsync(new SsfEndpointRequest(request.Method, url,
            request.Headers.Authorization.Count > 0 ? request.Headers.Authorization.ToString() : null,
            (read > 0) ? buffer.AsMemory(0, read) : null, dpop, certificate, headers), context.RequestAborted).ConfigureAwait(false);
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
