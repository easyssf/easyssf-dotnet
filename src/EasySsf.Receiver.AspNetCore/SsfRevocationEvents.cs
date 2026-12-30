using System.Runtime.CompilerServices;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Receiver.AspNetCore;

/// <summary>
/// The events of a JwtBearer scheme whose events are a class of the application
/// (<see cref="AuthenticationSchemeOptions.EventsType"/>): the handler takes such events from the
/// services of the request and never looks at <c>options.Events</c>, so a hook that is set there
/// is not asked. These events stand in the place of the class of the application, pass every event
/// on to it, and check a token for a revocation after it was validated.
/// </summary>
internal sealed class SsfTokenRevocationJwtBearerEvents : JwtBearerEvents
{
    private static readonly ConditionalWeakTable<JwtBearerOptions, Type> EventsOfTheApplication = [];

    private readonly Dictionary<Type, JwtBearerEvents> _inner = [];

    /// <summary>
    /// Puts these events in the place of the class the options name.
    /// </summary>
    internal static void Wrap(JwtBearerOptions options)
    {
        if (options.EventsType is { } type && type != typeof(SsfTokenRevocationJwtBearerEvents))
        {
            EventsOfTheApplication.AddOrUpdate(options, type);
            options.EventsType = typeof(SsfTokenRevocationJwtBearerEvents);
        }
    }

    private JwtBearerEvents Inner(HttpContext context, JwtBearerOptions options)
    {
        if (!EventsOfTheApplication.TryGetValue(options, out Type? type))
        {
            throw new InvalidOperationException("The events of the JwtBearer scheme were not set up by AddSsfTokenRevocation()");
        }
        // one for a request, as the handler has it
        if (!_inner.TryGetValue(type, out JwtBearerEvents? events))
        {
            events = (JwtBearerEvents)context.RequestServices.GetRequiredService(type);
            _inner[type] = events;
        }
        return events;
    }

    public override Task MessageReceived(MessageReceivedContext context)
    {
        return Inner(context.HttpContext, context.Options).MessageReceived(context);
    }

    public override async Task TokenValidated(TokenValidatedContext context)
    {
        await Inner(context.HttpContext, context.Options).TokenValidated(context).ConfigureAwait(false);
        await SsfJwtBearerOptionsExtensions.RejectRevokedAsync(context).ConfigureAwait(false);
    }

    public override Task AuthenticationFailed(AuthenticationFailedContext context)
    {
        return Inner(context.HttpContext, context.Options).AuthenticationFailed(context);
    }

    public override Task Challenge(JwtBearerChallengeContext context)
    {
        return Inner(context.HttpContext, context.Options).Challenge(context);
    }

    public override Task Forbidden(ForbiddenContext context)
    {
        return Inner(context.HttpContext, context.Options).Forbidden(context);
    }
}

/// <summary>
/// The same for a cookie scheme whose events are a class of the application: every event is passed
/// on to that class, and a principal is checked for a revocation after it was validated.
/// </summary>
internal sealed class SsfSessionRevocationCookieEvents : CookieAuthenticationEvents
{
    private static readonly ConditionalWeakTable<CookieAuthenticationOptions, Type> EventsOfTheApplication = [];

    private readonly Dictionary<Type, CookieAuthenticationEvents> _inner = [];

    /// <summary>
    /// Puts these events in the place of the class the options name.
    /// </summary>
    internal static void Wrap(CookieAuthenticationOptions options)
    {
        if (options.EventsType is { } type && type != typeof(SsfSessionRevocationCookieEvents))
        {
            EventsOfTheApplication.AddOrUpdate(options, type);
            options.EventsType = typeof(SsfSessionRevocationCookieEvents);
        }
    }

    private CookieAuthenticationEvents Inner(HttpContext context, CookieAuthenticationOptions options)
    {
        if (!EventsOfTheApplication.TryGetValue(options, out Type? type))
        {
            throw new InvalidOperationException("The events of the cookie scheme were not set up by AddSsfSessionRevocation()");
        }
        if (!_inner.TryGetValue(type, out CookieAuthenticationEvents? events))
        {
            events = (CookieAuthenticationEvents)context.RequestServices.GetRequiredService(type);
            _inner[type] = events;
        }
        return events;
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        await Inner(context.HttpContext, context.Options).ValidatePrincipal(context).ConfigureAwait(false);
        await SsfCookieAuthenticationOptionsExtensions.RejectRevokedAsync(context).ConfigureAwait(false);
    }

    public override Task CheckSlidingExpiration(CookieSlidingExpirationContext context)
    {
        return Inner(context.HttpContext, context.Options).CheckSlidingExpiration(context);
    }

    public override Task SigningIn(CookieSigningInContext context)
    {
        return Inner(context.HttpContext, context.Options).SigningIn(context);
    }

    public override Task SignedIn(CookieSignedInContext context)
    {
        return Inner(context.HttpContext, context.Options).SignedIn(context);
    }

    public override Task SigningOut(CookieSigningOutContext context)
    {
        return Inner(context.HttpContext, context.Options).SigningOut(context);
    }

    public override Task RedirectToLogout(RedirectContext<CookieAuthenticationOptions> context)
    {
        return Inner(context.HttpContext, context.Options).RedirectToLogout(context);
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        return Inner(context.HttpContext, context.Options).RedirectToLogin(context);
    }

    public override Task RedirectToReturnUrl(RedirectContext<CookieAuthenticationOptions> context)
    {
        return Inner(context.HttpContext, context.Options).RedirectToReturnUrl(context);
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        return Inner(context.HttpContext, context.Options).RedirectToAccessDenied(context);
    }
}
