using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;

using EasySsf.Receiver.AspNetCore;
using EasySsf.Receiver.Hosting;
using EasySsf.Testing;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.AspNetCore.Tests;

/// <summary>
/// A resource server whose access tokens, and an OIDC client whose cookie sessions, end when the
/// identity provider revokes the session or changes a credential.
/// </summary>
public sealed class RevocationTests : IDisposable
{
    private readonly TestTransmitter _transmitter = new();

    public void Dispose()
    {
        _transmitter.Dispose();
    }

    /// <summary>
    /// AddSsfTokenRevocation() is for one scheme. An application with a second JwtBearer scheme
    /// that was not given the check accepts the tokens of a revoked session there until they
    /// expire, and nothing but a warning at the start can tell it.
    /// </summary>
    [Fact]
    public async Task JwtBearerSchemeThatChecksNoRevocationIsWarnedAboutAtTheStart()
    {
        foreach ((Action<JwtBearerOptions> partner, Action<IServiceCollection> services, bool warned) in new (Action<JwtBearerOptions>, Action<IServiceCollection>, bool)[]
        {
            (_ => { }, _ => { }, true),
            (_ => { }, all => all.AddSsfTokenRevocation("partner"), false),
            // given the check by the application itself
            (options => options.UseSsfTokenRevocation(), _ => { }, false),
            // no revocations are kept: nothing a scheme could check
            (_ => { }, all => all.Configure<SsfReceiverOptions>(receiver => receiver.Revocation.Enabled = false), false),
        })
        {
            Warnings warnings = new();
            await using ReceiverApp app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
            {
                ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
                ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            }, configure: builder =>
            {
                builder.Logging.AddProvider(warnings);
                builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                    .AddJwtBearer(options => options.Authority = "https://idp.example")
                    .AddJwtBearer("partner", options =>
                    {
                        options.Authority = "https://partner.example";
                        partner(options);
                    });
                builder.Services.AddSsfTokenRevocation();
                services(builder.Services);
            }, map: web => web.MapSsfPush(), _transmitter);

            IEnumerable<string> about = warnings.Messages.Where(message => message.Contains("revoked", StringComparison.Ordinal)
                && message.Contains("JwtBearer", StringComparison.Ordinal));
            if (warned)
            {
                string warning = Assert.Single(about);
                Assert.Contains("partner", warning);
                Assert.Contains("AddSsfTokenRevocation(\"partner\")", warning);
            }
            else
            {
                Assert.Empty(about);
            }
        }
    }

    /// <summary>
    /// Keeps the warnings an application logs.
    /// </summary>
    private sealed class Warnings : ILoggerProvider, ILogger
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (_messages)
                {
                    _messages.Add(formatter(state, exception));
                }
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task SessionRevokedEventInvalidatesAccessTokensOfThatSession()
    {
        await using ReceiverApp app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
        }, configure: builder =>
        {
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = _transmitter.Issuer,
                    ValidateAudience = false,
                    IssuerSigningKey = new RsaSecurityKey(_transmitter.Key.Rsa.ExportParameters(false)),
                };
                options.MapInboundClaims = false;
            });
            builder.Services.AddSsfTokenRevocation();
            builder.Services.AddAuthorization();
        }, map: web =>
        {
            web.UseAuthentication();
            web.UseAuthorization();
            web.MapSsfPush();
            web.MapGet("/api/me", (ClaimsPrincipal user) => Results.Text(user.FindFirst("sub")!.Value)).RequireAuthorization();
        }, _transmitter);

        string aliceSession1 = _transmitter.AccessToken("alice", "session-1", DateTimeOffset.UtcNow.AddMinutes(-1));
        string aliceSession2 = _transmitter.AccessToken("alice", "session-2", DateTimeOffset.UtcNow.AddMinutes(-1));
        string bob = _transmitter.AccessToken("bob", "session-3", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, aliceSession1));
        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, null));

        string set = _transmitter.Set("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(set)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, aliceSession1));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, aliceSession2));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, bob));

        // an event that names only the user revokes the tokens issued up to the event
        string userSet = _transmitter.Set("CaepSessionRevoked", IssSub(_transmitter.Issuer, "alice"));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(userSet)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, aliceSession2));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, _transmitter.AccessToken("alice", "session-4", DateTimeOffset.UtcNow.AddSeconds(5))));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, bob));
    }

    /// <summary>
    /// The events of the application, as a class it registers (<c>EventsType</c>): the handler
    /// takes them from the services and does not look at <c>options.Events</c>.
    /// </summary>
    private sealed class ApplicationJwtEvents(List<string> seen) : JwtBearerEvents
    {
        public override Task TokenValidated(TokenValidatedContext context)
        {
            seen.Add("validated " + context.Principal!.FindFirst("sub")!.Value);
            // as an application that has decided: the token is good
            context.Success();
            return Task.CompletedTask;
        }

        public override Task Challenge(JwtBearerChallengeContext context)
        {
            seen.Add("challenge");
            return base.Challenge(context);
        }
    }

    private sealed class ApplicationCookieEvents(List<string> seen) : CookieAuthenticationEvents
    {
        public override Task ValidatePrincipal(CookieValidatePrincipalContext context)
        {
            seen.Add("validated " + context.Principal!.FindFirst("sub")!.Value);
            return Task.CompletedTask;
        }

        public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
    }

    private Task<ReceiverApp> ResourceServerAsync(Action<JwtBearerOptions> events, Action<IServiceCollection>? services = null)
    {
        return ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
        }, configure: builder =>
        {
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = _transmitter.Issuer,
                    ValidateAudience = false,
                    IssuerSigningKey = new RsaSecurityKey(_transmitter.Key.Rsa.ExportParameters(false)),
                };
                options.MapInboundClaims = false;
                events(options);
            });
            services?.Invoke(builder.Services);
            builder.Services.AddSsfTokenRevocation();
            builder.Services.AddAuthorization();
        }, map: web =>
        {
            web.UseAuthentication();
            web.UseAuthorization();
            web.MapSsfPush();
            web.MapGet("/api/me", (ClaimsPrincipal user) => Results.Text(user.FindFirst("sub")!.Value)).RequireAuthorization();
        }, _transmitter);
    }

    private async Task RevokedTokenIsRefusedAsync(ReceiverApp app)
    {
        string revoked = _transmitter.AccessToken("alice", "session-1", DateTimeOffset.UtcNow.AddMinutes(-1));
        string other = _transmitter.AccessToken("alice", "session-2", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, revoked));
        string set = _transmitter.Set("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(set)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, revoked));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, other));
    }

    [Fact]
    public async Task RevokedTokenIsRefusedAlsoWhenAHandlerOfTheApplicationSaidTheTokenIsGood()
    {
        await using ReceiverApp app = await ResourceServerAsync(options => options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                context.Success();
                return Task.CompletedTask;
            },
        });
        await RevokedTokenIsRefusedAsync(app);
    }

    [Fact]
    public async Task TokenAHandlerOfTheApplicationRefusedStaysRefused()
    {
        await using ReceiverApp app = await ResourceServerAsync(options => options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                if (context.Principal!.FindFirst("sub")!.Value == "mallory")
                {
                    context.Fail("not her");
                }
                else if (context.Principal.FindFirst("sub")!.Value == "nobody")
                {
                    context.NoResult();
                }
                return Task.CompletedTask;
            },
        });
        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, _transmitter.AccessToken("mallory", "session-9", DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, await ApiAsync(app, _transmitter.AccessToken("nobody", "session-8", DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.OK, await ApiAsync(app, _transmitter.AccessToken("alice", "session-1", DateTimeOffset.UtcNow.AddMinutes(-1))));
    }

    [Fact]
    public async Task RevokedTokenIsRefusedAlsoWhenTheEventsOfTheSchemeAreAClassOfTheApplication()
    {
        List<string> seen = [];
        await using ReceiverApp app = await ResourceServerAsync(options => options.EventsType = typeof(ApplicationJwtEvents),
            services => services.AddSingleton(seen).AddScoped<ApplicationJwtEvents>());
        await RevokedTokenIsRefusedAsync(app);
        // the events of the application are still the ones of the scheme, every one of them
        Assert.Contains("validated alice", seen);
        Assert.Contains("challenge", seen);
    }

    /// <summary>
    /// The events that stand in the place of a class of the application pass every event on to it:
    /// one they did not override would be answered by the defaults, not by the application.
    /// </summary>
    [Fact]
    public void EventsInThePlaceOfAClassOfTheApplicationPassEveryEventOn()
    {
        foreach ((Type events, string wrapper) in new[]
        {
            (typeof(JwtBearerEvents), "SsfTokenRevocationJwtBearerEvents"), (typeof(CookieAuthenticationEvents), "SsfSessionRevocationCookieEvents"),
        })
        {
            Type standIn = typeof(SsfJwtBearerOptionsExtensions).Assembly.GetType("EasySsf.Receiver.AspNetCore." + wrapper, true)!;
            string[] passedOn = [.. standIn.GetMethods().Where(method => method.DeclaringType == standIn).Select(method => method.Name).Order()];
            string[] all = [.. events.GetMethods().Where(method => method is { IsVirtual: true, IsFinal: false } && method.DeclaringType == events
                && method.ReturnType == typeof(Task)).Select(method => method.Name).Order()];
            Assert.NotEmpty(all);
            Assert.Equal(all, passedOn);
        }
    }

    [Fact]
    public void EventsClassOfTheApplicationIsNotPassedOverSilently()
    {
        // the options alone cannot chain a class the handler takes from the services
        JwtBearerOptions jwt = new() { EventsType = typeof(ApplicationJwtEvents) };
        Assert.Contains("AddSsfTokenRevocation", Assert.Throws<InvalidOperationException>(() => jwt.UseSsfTokenRevocation()).Message);
        CookieAuthenticationOptions cookie = new() { EventsType = typeof(ApplicationCookieEvents) };
        Assert.Contains("AddSsfSessionRevocation", Assert.Throws<InvalidOperationException>(() => cookie.UseSsfSessionRevocation()).Message);
    }

    [Fact]
    public async Task RevokedCookieSessionIsSignedOutAlsoWhenTheEventsOfTheSchemeAreAClassOfTheApplication()
    {
        List<string> seen = [];
        await using ReceiverApp app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Revocation:Ttl"] = "15.00:00:00",
        }, configure: builder =>
        {
            builder.Services.AddSingleton(seen).AddScoped<ApplicationCookieEvents>();
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options => options.EventsType = typeof(ApplicationCookieEvents));
            builder.Services.AddSsfSessionRevocation();
            builder.Services.AddAuthorization();
        }, map: web =>
        {
            web.UseAuthentication();
            web.UseAuthorization();
            web.MapSsfPush();
            web.MapGet("/login", async (HttpContext context, string sub, string sid) =>
            {
                ClaimsIdentity identity = new([new Claim("iss", _transmitter.Issuer), new Claim("sub", sub), new Claim("sid", sid)],
                    CookieAuthenticationDefaults.AuthenticationScheme);
                await context.SignInAsync(new ClaimsPrincipal(identity));
                return Results.Ok();
            });
            web.MapGet("/me", (ClaimsPrincipal user) => Results.Text(user.FindFirst("sub")!.Value)).RequireAuthorization();
        }, _transmitter);

        string alice1 = await LoginAsync(app, "alice", "session-1");
        string alice2 = await LoginAsync(app, "alice", "session-2");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, alice1));
        string set = _transmitter.Set("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(set)).StatusCode);
        // refused with the answer the events of the application give
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(app, alice1));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, alice2));
        Assert.Contains("validated alice", seen);
    }

    /// <summary>
    /// A receiver that is switched off takes no SETs: neither is there a push endpoint, shared or
    /// of a transmitter, nor is anything handled or revoked.
    /// </summary>
    [Theory]
    [InlineData("Shared")]
    [InlineData("Both")]
    public async Task ReceiverThatIsSwitchedOffTakesNoPush(string endpoints)
    {
        List<string> handled = [];
        await using ReceiverApp app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:Enabled"] = "false",
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Push:Endpoints"] = endpoints,
        }, configure: builder => builder.Services.AddSingleton(EasySsf.Receiver.Event.SsfEventHandler.For("CaepSessionRevoked", (context, _) =>
        {
            handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        })), transmitters: _transmitter);
        string set = _transmitter.Set("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
        Assert.Equal(HttpStatusCode.NotFound, (await app.PushAsync(set)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.PushAsync(set, path: "/ssf/push/default")).StatusCode);
        Assert.Empty(handled);
        EasySsf.Receiver.Revocation.ISsfTokenRevocationStore revocations = app.Services.GetRequiredService<EasySsf.Receiver.Revocation.ISsfTokenRevocationStore>();
        Assert.False(await revocations.IsRevokedAsync(_transmitter.Issuer, "session-1", "alice", DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    [Fact]
    public async Task CookiesThatOutliveTheRevocationTtlFailTheStart()
    {
        // the default TTL of 24 hours is shorter than the default cookie lifetime of 14 days: a
        // revoked cookie would be accepted again once the revocation is forgotten
        SsfReceiverConfigurationException ex = await Assert.ThrowsAsync<SsfReceiverConfigurationException>(() => ReceiverApp.StartAsync(
            new Dictionary<string, string?>
            {
                ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
                ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            }, configure: builder =>
            {
                builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
                builder.Services.AddSsfSessionRevocation();
            }, map: web => web.MapSsfPush(), _transmitter));
        Assert.Contains("EasySsf:Receiver:Revocation:Ttl", ex.Message);
        Assert.Contains("14.00:00:00", ex.Message);
    }

    [Fact]
    public async Task RevokedCookieSessionIsSignedOutOnItsNextRequest()
    {
        await using ReceiverApp app = await ReceiverApp.StartAsync(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:ExpectedAudience"] = TestTransmitter.Audience,
            ["EasySsf:Receiver:Revocation:UserEventTypes:0"] = "CaepCredentialChange",
            // a revocation must outlive the cookies (14 days by default)
            ["EasySsf:Receiver:Revocation:Ttl"] = "15.00:00:00",
        }, configure: builder =>
        {
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
            {
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            });
            builder.Services.AddSsfSessionRevocation();
            builder.Services.AddAuthorization();
        }, map: web =>
        {
            web.UseAuthentication();
            web.UseAuthorization();
            web.MapSsfPush();
            web.MapGet("/login", async (HttpContext context, string sub, string sid) =>
            {
                ClaimsIdentity identity = new(
                [
                    new Claim("iss", _transmitter.Issuer), new Claim("sub", sub), new Claim("sid", sid),
                ], CookieAuthenticationDefaults.AuthenticationScheme);
                await context.SignInAsync(new ClaimsPrincipal(identity));
                return Results.Ok();
            });
            web.MapGet("/me", (ClaimsPrincipal user) => Results.Text(user.FindFirst("sub")!.Value)).RequireAuthorization();
        }, _transmitter);

        string alice1 = await LoginAsync(app, "alice", "session-1");
        string alice2 = await LoginAsync(app, "alice", "session-2");
        string bob = await LoginAsync(app, "bob", "session-3");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, alice1));

        string set = _transmitter.Set("CaepSessionRevoked", Complex(IssSub(_transmitter.Issuer, "alice"), Opaque("session-1")));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(set)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(app, alice1));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, alice2));

        // a credential change ends every session of the user that started before it
        string changed = _transmitter.Set("CaepCredentialChange", IssSub(_transmitter.Issuer, "alice"));
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.Accepted, (await app.PushAsync(changed)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(app, alice2));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, bob));
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(app, await LoginAsync(app, "alice", "session-5")));
    }

    private static async Task<HttpStatusCode> ApiAsync(ReceiverApp app, string? accessToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/api/me");
        if (accessToken is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        }
        using HttpResponseMessage response = await app.Client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<string> LoginAsync(ReceiverApp app, string sub, string sid)
    {
        using HttpResponseMessage response = await app.Client.GetAsync($"/login?sub={sub}&sid={sid}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        return setCookie.Split(';')[0];
    }

    private static async Task<HttpStatusCode> MeAsync(ReceiverApp app, string cookie)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/me");
        request.Headers.Add("Cookie", cookie);
        using HttpResponseMessage response = await app.Client.SendAsync(request);
        return response.StatusCode;
    }
}
