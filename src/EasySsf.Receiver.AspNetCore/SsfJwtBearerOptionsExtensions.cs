using System.Security.Claims;

using EasySsf.Receiver.Revocation;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasySsf.Receiver.AspNetCore;

/// <summary>
/// Rejects access tokens that were revoked by a security event: tokens bound to a revoked session
/// (<c>sid</c> claim) and tokens of a revoked subject (<c>sub</c> claim) that were issued at or
/// before the revocation.
/// </summary>
public static class SsfJwtBearerOptionsExtensions
{
    /// <summary>
    /// Makes the JwtBearer scheme consult the <see cref="ISsfTokenRevocationStore"/> after a token
    /// was validated, and fail the authentication of a revoked token. Keeps an
    /// <c>OnTokenValidated</c> handler that is already set; call it after that handler is assigned,
    /// or use <see cref="SsfAuthenticationServiceCollectionExtensions.AddSsfTokenRevocation"/>, which
    /// runs after the scheme is configured.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// if the events of the scheme are a class of the application (<c>EventsType</c>), which only
    /// <see cref="SsfAuthenticationServiceCollectionExtensions.AddSsfTokenRevocation"/> can put the
    /// check around
    /// </exception>
    public static JwtBearerOptions UseSsfTokenRevocation(this JwtBearerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.EventsType is { } type && type != typeof(SsfTokenRevocationJwtBearerEvents))
        {
            // the handler would take the events from the services and never ask the hook
            throw new InvalidOperationException($"The events of the JwtBearer scheme are the class {type.Name} (EventsType), which the handler takes from"
                + " the services: a hook in options.Events would never be asked, and revoked tokens would be accepted. Use"
                + " services.AddSsfTokenRevocation(), which puts the check around that class");
        }
        Checking.AddOrUpdate(options, options);
        options.Events ??= new JwtBearerEvents();
        Func<TokenValidatedContext, Task> previous = options.Events.OnTokenValidated;
        options.Events.OnTokenValidated = async context =>
        {
            await previous(context).ConfigureAwait(false);
            await RejectRevokedAsync(context).ConfigureAwait(false);
        };
        return options;
    }

    /// <summary>
    /// The options the check was put on, for what tells an application of a scheme without it.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JwtBearerOptions, object> Checking = [];

    /// <summary>
    /// Whether <see cref="UseSsfTokenRevocation"/> was called for the options. Not whether the
    /// check is still there: an application that replaces the events of the options afterwards
    /// takes it away unseen.
    /// </summary>
    internal static bool ChecksRevocation(JwtBearerOptions options)
    {
        return Checking.TryGetValue(options, out _);
    }

    /// <summary>
    /// Fails the authentication of a token that was revoked, after the handlers of the application
    /// had their say. A token they refused, or left without a result, stays as they left it; one
    /// they said is good (<c>context.Success()</c>) is still asked about: that a token is valid
    /// does not say that it was not revoked.
    /// </summary>
    internal static async Task RejectRevokedAsync(TokenValidatedContext context)
    {
        if (context.Result is { Succeeded: false })
        {
            return;
        }
        ClaimsPrincipal? principal = context.Result?.Principal ?? context.Principal;
        if (principal is null)
        {
            return;
        }
        if (await IsRevokedAsync(context.HttpContext.RequestServices, principal, SsfPrincipalClaims.IssuedAt(principal),
                context.HttpContext.RequestAborted).ConfigureAwait(false))
        {
            context.HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(SsfJwtBearerOptionsExtensions))
                .LogDebug("Rejecting a revoked access token of subject {Subject}", SsfPrincipalClaims.Subject(principal));
            context.Fail("The token was revoked");
        }
    }

    internal static async ValueTask<bool> IsRevokedAsync(IServiceProvider services, ClaimsPrincipal principal, DateTimeOffset? issuedAt,
            CancellationToken cancellationToken)
    {
        ISsfTokenRevocationStore store = services.GetRequiredService<ISsfTokenRevocationStore>();
        return await store.IsRevokedAsync(SsfPrincipalClaims.Issuer(principal), SsfPrincipalClaims.SessionId(principal),
            SsfPrincipalClaims.Subject(principal), issuedAt, cancellationToken).ConfigureAwait(false);
    }
}
