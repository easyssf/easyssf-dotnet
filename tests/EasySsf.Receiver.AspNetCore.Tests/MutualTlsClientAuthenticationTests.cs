using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Receiver.Event;
using EasySsf.Receiver.Hosting;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.AspNetCore.Tests;

/// <summary>
/// A receiver that authenticates at the token endpoint with its TLS client certificate (OAuth 2.0
/// Mutual-TLS Client Authentication, RFC 8705), over real TLS, from the token request to an
/// acknowledged SET. The <see cref="TestTransmitter"/> answers in-process and sees no handshake, so
/// an authorization server on Kestrel stands in front of it: it takes the certificate of the
/// handshake for the client secret (RFC 8705, section 2), binds the access token to it and accepts
/// the token at the stream management and poll endpoints only with that certificate (section 3).
/// </summary>
public sealed class MutualTlsClientAuthenticationTests : IAsyncLifetime
{
    private readonly TestTlsIdentity _server = TestTlsIdentity.Create("transmitter");

    private readonly TestTlsIdentity _client = TestTlsIdentity.Create("receiver");

    private readonly List<string> _failures = [];

    private readonly List<string> _handled = [];

    private TestTransmitter _transmitter = null!;

    private WebApplication _frontend = null!;

    private volatile string? _boundCertificate;

    public async Task InitializeAsync()
    {
        int port = FreePort();
        _transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "127.0.0.1:" + port);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(https =>
        {
            https.ServerCertificate = _server.Certificate;
            // the certificate is asked for, not required: a client without one is refused by the
            // token endpoint, as an authorization server with other authentication methods does
            https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
            // self_signed_tls_client_auth: the certificate is compared, not validated against a CA
            https.ClientCertificateValidation = (_, _, _) => true;
        })));
        _frontend = builder.Build();
        _frontend.Run(HandleAsync);
        await _frontend.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _frontend.StopAsync();
        await _frontend.DisposeAsync();
        _transmitter.Dispose();
        _server.Dispose();
        _client.Dispose();
    }

    [Fact]
    public async Task ClientWithoutCertificateGetsNoToken()
    {
        using ServiceProvider provider = Receiver(tokenCertificate: null, pollCertificate: null);
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => Failures().Count > 0);
            Assert.Equal("The client presented no certificate", Failures()[0]);
            Assert.Equal(0, _transmitter.TokenRequests);
            Assert.Empty(_transmitter.Streams);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClientWithAnotherCertificateGetsNoToken()
    {
        using TestTlsIdentity other = TestTlsIdentity.Create("other");
        using ServiceProvider provider = Receiver(other, other);
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => Failures().Count > 0);
            Assert.Equal("The certificate CN=other is not the one of the client", Failures()[0]);
            Assert.Equal(0, _transmitter.TokenRequests);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AccessTokenIsOfNoUseWithoutTheCertificateItIsBoundTo()
    {
        // the client of the token endpoint and of stream management has the certificate, the one
        // that polls has not
        using ServiceProvider provider = Receiver(_client, pollCertificate: null);
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            SsfTransmitter transmitter = provider.GetRequiredService<SsfTransmitters>().Primary!;
            await EventuallyAsync(() => transmitter.ReceiverStream.StreamId is not null);
            await EventuallyAsync(() => Failures().Count > 0);
            Assert.Equal("The access token is bound to a certificate the client did not present at poll", Failures()[0]);
            Assert.Equal(0, _transmitter.PollRequests);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClientAuthenticatesWithItsCertificateFromTheTokenToAnAcknowledgedSet()
    {
        using ServiceProvider provider = Receiver(_client, _client);
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            SsfReceiverStream receiverStream = provider.GetRequiredService<SsfTransmitters>().Primary!.ReceiverStream;
            await EventuallyAsync(() => receiverStream.StreamId is not null);
            JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
            claims["aud"] = receiverStream.Audience[0];
            string jti = claims["jti"]!.GetValue<string>();
            _transmitter.QueueSet(_transmitter.SignSet(claims));
            await EventuallyAsync(() => _transmitter.AcknowledgedSets.Contains(jti));
            Assert.Equal([jti], _handled);
            Assert.Empty(Failures());
            Assert.Equal(_client.Certificate.Thumbprint, _boundCertificate);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// A receiver that registers its stream and polls it, with <c>TlsClientAuth</c> and the given
    /// certificates on its two HTTP clients.
    /// </summary>
    private ServiceProvider Receiver(TestTlsIdentity? tokenCertificate, TestTlsIdentity? pollCertificate)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSsfReceiver(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:DeliveryMethod"] = "Poll",
            ["EasySsf:Receiver:Stream:Management"] = "Receiver",
            ["EasySsf:Receiver:Stream:EventsRequested:0"] = "CaepSessionRevoked",
            ["EasySsf:Receiver:Poll:Interval"] = "00:00:00.100",
            ["EasySsf:Receiver:Poll:InitialDelay"] = "00:00:00",
            ["EasySsf:Receiver:OAuth2:TokenUri"] = _transmitter.TokenUri,
            ["EasySsf:Receiver:OAuth2:ClientId"] = TestTransmitter.ClientId,
            ["EasySsf:Receiver:OAuth2:ClientAuthenticationMethod"] = "TlsClientAuth",
        }).Build().GetSection(SsfReceiverDefaults.ConfigurationSection)).AddEventHandler(SsfEventHandler.Of((context, _) =>
        {
            _handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        }));
        // the way an application gives the receiver its certificate: on the handlers of its clients
        services.AddHttpClient(SsfReceiverDefaults.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Handler(tokenCertificate));
        services.AddHttpClient(SsfReceiverDefaults.PollHttpClientName).ConfigurePrimaryHttpMessageHandler(() => Handler(pollCertificate));
        return services.BuildServiceProvider();
    }

    private SocketsHttpHandler Handler(TestTlsIdentity? certificate)
    {
        SslClientAuthenticationOptions ssl = new()
        {
            // the certificate of the test server is self-signed: it is the one trusted
            RemoteCertificateValidationCallback = (_, presented, _, _) =>
                presented is not null && presented.GetCertHashString() == _server.Certificate.Thumbprint,
        };
        if (certificate is not null)
        {
            ssl.ClientCertificates = [certificate.Certificate];
        }
        return new SocketsHttpHandler { SslOptions = ssl };
    }

    /// <summary>
    /// The authorization server and transmitter over TLS: checks the certificate of the handshake
    /// and passes the request on to the <see cref="TestTransmitter"/>.
    /// </summary>
    private async Task HandleAsync(HttpContext context)
    {
        X509Certificate2? presented = context.Connection.ClientCertificate;
        string body = await new StreamReader(context.Request.Body, Encoding.UTF8).ReadToEndAsync(context.RequestAborted);
        bool token = context.Request.Path.Value!.EndsWith("/token", StringComparison.Ordinal);
        if (token)
        {
            // RFC 8705, section 2: the certificate in the handshake, client_id in the request
            string? failure = (presented is null) ? "The client presented no certificate"
                : (presented.Thumbprint != _client.Certificate.Thumbprint) ? "The certificate " + presented.Subject + " is not the one of the client"
                : !body.Split('&').Contains("client_id=" + TestTransmitter.ClientId) ? "client_id is missing or wrong"
                : body.Contains("client_secret", StringComparison.Ordinal) ? "A client that authenticates with its certificate sends no secret"
                : null;
            if (failure is not null)
            {
                await RefuseAsync(context, failure, "{\"error\":\"invalid_client\"}");
                return;
            }
            // RFC 8705, section 3: the token is bound to the certificate it was issued to
            _boundCertificate = presented!.Thumbprint;
            // the transmitter behind knows the client by its secret
            body += "&client_secret=" + TestTransmitter.ClientSecret;
        }
        else if (context.Request.Headers.Authorization.Count > 0 && _boundCertificate is { } bound && presented?.Thumbprint != bound)
        {
            // RFC 8705, section 3: the token is of no use without the certificate it is bound to
            context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
            await RefuseAsync(context, "The access token is bound to a certificate the client did not present at "
                + context.Request.Path.Value[(context.Request.Path.Value.LastIndexOf('/') + 1)..], null);
            return;
        }
        using HttpRequestMessage request = new(new HttpMethod(context.Request.Method),
            new Uri(new Uri(_transmitter.Issuer), context.Request.Path.Value + context.Request.QueryString.Value));
        if (context.Request.Headers.Authorization.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Authorization", context.Request.Headers.Authorization.ToString());
        }
        if (body.Length > 0)
        {
            request.Content = new StringContent(body, Encoding.UTF8, token ? "application/x-www-form-urlencoded" : "application/json");
        }
        using HttpMessageInvoker transmitter = new(_transmitter.Handler, disposeHandler: false);
        using HttpResponseMessage response = await transmitter.SendAsync(request, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is { } contentType)
        {
            context.Response.ContentType = contentType.ToString();
        }
        await context.Response.WriteAsync(await response.Content.ReadAsStringAsync(context.RequestAborted), context.RequestAborted);
    }

    private async Task RefuseAsync(HttpContext context, string failure, string? body)
    {
        lock (_failures)
        {
            _failures.Add(failure);
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        if (body is not null)
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body, context.RequestAborted);
        }
    }

    private List<string> Failures()
    {
        lock (_failures)
        {
            return _failures.ToList();
        }
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "timed out");
            await Task.Delay(20);
        }
    }
}
