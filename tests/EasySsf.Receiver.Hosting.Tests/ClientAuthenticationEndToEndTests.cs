using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Receiver.Event;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Hosting.Tests;

/// <summary>
/// A receiver that authenticates at the token endpoint without a secret, from the token request to
/// an acknowledged SET: it registers its stream and polls it with the access token it obtained
/// with <c>private_key_jwt</c> or with a client assertion of its platform, and the transmitter
/// verifies the assertion.
/// </summary>
public sealed class ClientAuthenticationEndToEndTests : IDisposable
{
    private const string Platform = "https://kubernetes.example";

    private const string ServiceAccount = "system:serviceaccount:apps:receiver";

    private readonly TestTransmitter _transmitter = new();

    private readonly string _directory = Directory.CreateTempSubdirectory("easyssf-client-auth").FullName;

    private readonly List<string> _handled = [];

    public void Dispose()
    {
        _transmitter.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ClientWithAKeyTheTransmitterDoesNotKnowGetsNoToken()
    {
        using TestSigningKey registered = TestSigningKey.Generate(2048, "registered");
        using TestSigningKey other = TestSigningKey.Generate(2048, "registered");
        _transmitter.RequirePrivateKeyJwt(registered);
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", other.Rsa.ExportPkcs8PrivateKeyPem()),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:KeyId", "registered"));
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAssertedAsync(() => Assert.NotEmpty(_transmitter.ClientAuthenticationFailures));
            Assert.Contains("not signed with a key of the client", _transmitter.ClientAuthenticationFailures[0]);
            Assert.Equal(0, _transmitter.TokenRequests);
            Assert.Empty(_transmitter.Streams);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClientWithASecretIsRefusedWhereAnAssertionIsRequired()
    {
        using TestSigningKey registered = TestSigningKey.Generate(2048, "registered");
        _transmitter.RequirePrivateKeyJwt(registered);
        using ServiceProvider provider = Receiver(("EasySsf:Receiver:OAuth2:ClientSecret", TestTransmitter.ClientSecret));
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAssertedAsync(() => Assert.NotEmpty(_transmitter.ClientAuthenticationFailures));
            Assert.Contains("client_assertion", _transmitter.ClientAuthenticationFailures[0]);
            Assert.Empty(_transmitter.Streams);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PrivateKeyJwtWithAnRsaKeyFromAFile()
    {
        using TestSigningKey key = TestSigningKey.Generate(2048, "receiver-key");
        string file = Path.Combine(_directory, "receiver.key");
        await File.WriteAllTextAsync(file, key.Rsa.ExportPkcs8PrivateKeyPem());
        _transmitter.RequirePrivateKeyJwt(key);
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", file),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:KeyId", "receiver-key"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Algorithm", "PS256"));
        await DeliversASetAsync(provider);
    }

    [Fact]
    public async Task PrivateKeyJwtWithAnEncryptedEcKeyAndTheIssuerAsAudience()
    {
        using TestSigningKey key = TestSigningKey.GenerateEc("P-384", "receiver-key");
        string pem = key.Ec!.ExportEncryptedPkcs8PrivateKeyPem("s3cr3t",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));
        _transmitter.RequirePrivateKeyJwt(key);
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", pem),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKeyPassword", "s3cr3t"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Audience", _transmitter.Issuer));
        await DeliversASetAsync(provider);
    }

    /// <summary>
    /// An authorization server that finds the key of a client by its certificate does not find it
    /// by a kid: an assertion that names no certificate, or another one, is refused.
    /// </summary>
    [Fact]
    public async Task ClientThatDoesNotNameItsCertificateIsRefusedWhereTheServerLooksForIt()
    {
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        using TestTlsIdentity other = TestTlsIdentity.Create("someone-else");
        _transmitter.RequirePrivateKeyJwt(identity.Certificate);
        foreach ((string, string?)[] settings in new (string, string?)[][]
        {
            // the right key, named by a kid only
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", identity.PrivateKeyPem), ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:KeyId", "receiver")],
            // a certificate the server does not know
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", other.PrivateKeyPem), ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Certificate", other.CertificatePem)],
        })
        {
            int failures = _transmitter.ClientAuthenticationFailures.Count;
            using ServiceProvider provider = Receiver([("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"), .. settings]);
            IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
            await hosted.StartAsync(CancellationToken.None);
            try
            {
                await Eventually.UntilAssertedAsync(() => Assert.True(_transmitter.ClientAuthenticationFailures.Count > failures));
                Assert.Contains("x5t#S256", _transmitter.ClientAuthenticationFailures[failures]);
                Assert.Empty(_transmitter.Streams);
            }
            finally
            {
                await hosted.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task PrivateKeyJwtIsFoundByTheCertificateTheAssertionNames()
    {
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        _transmitter.RequirePrivateKeyJwt(identity.Certificate);
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", identity.PrivateKeyPem),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Certificate", identity.CertificatePem));
        await DeliversASetAsync(provider);
        AssertNamesTheCertificate(identity, "PS256");
    }

    /// <summary>
    /// A client the authorization server knows by its certificate, as Microsoft Entra ID does: the
    /// assertion names the certificate by its thumbprint.
    /// </summary>
    [Fact]
    public async Task PrivateKeyJwtWithTheCertificateOfTheKey()
    {
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        using TestSigningKey key = TestSigningKey.FromCertificate(identity.Certificate, "receiver-certificate");
        string certificateFile = Path.Combine(_directory, "receiver.crt");
        await File.WriteAllTextAsync(certificateFile, identity.CertificatePem);
        _transmitter.RequirePrivateKeyJwt(key);
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", identity.PrivateKeyPem),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Certificate", certificateFile));
        await DeliversASetAsync(provider);
        AssertNamesTheCertificate(identity, "PS256");
    }

    /// <summary>
    /// The certificate and its key from the certificate store of the operating system. Not on
    /// macOS, where the store is the keychain of the user who runs the tests, which a test should
    /// not write to.
    /// </summary>
    [Fact]
    public async Task PrivateKeyJwtWithACertificateOfTheCertificateStore()
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }
        using TestTlsIdentity identity = TestTlsIdentity.Create("easyssf-test-" + Guid.NewGuid());
        using TestSigningKey key = TestSigningKey.FromCertificate(identity.Certificate, "receiver-certificate");
        _transmitter.RequirePrivateKeyJwt(key);
        using X509Store store = new(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(identity.Certificate);
        try
        {
            // as the certificate store of Windows shows a thumbprint
            string thumbprint = string.Join(' ', identity.Certificate.Thumbprint.Chunk(2).Select(pair => new string(pair))).ToLowerInvariant();
            using ServiceProvider provider = Receiver(
                ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
                ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint", thumbprint),
                ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Algorithm", "RS256"));
            await DeliversASetAsync(provider);
            AssertNamesTheCertificate(identity, "RS256");
        }
        finally
        {
            store.Remove(identity.Certificate);
        }
    }

    [Fact]
    public void CertificateThatIsMissingOrNotTheOneOfTheKeyIsReported()
    {
        using TestTlsIdentity identity = TestTlsIdentity.Create("receiver");
        using TestTlsIdentity other = TestTlsIdentity.Create("other");
        using ServiceProvider notInStore = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint", "00112233445566778899AABBCCDDEEFF00112233"));
        SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(() => notInStore.GetRequiredService<SsfTransmitters>());
        Assert.Equal("EasySsf:Receiver:OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint", ex.Key);
        Assert.Contains("CurrentUser\\My", ex.Message);

        using ServiceProvider mismatch = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", identity.PrivateKeyPem),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Certificate", other.CertificatePem));
        ex = Assert.Throws<SsfReceiverConfigurationException>(() => mismatch.GetRequiredService<SsfTransmitters>());
        Assert.Equal("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Certificate", ex.Key);
        Assert.DoesNotContain("BEGIN", ex.Message);

        // the key comes from one place
        using ServiceProvider both = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", identity.PrivateKeyPem),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint", identity.Certificate.Thumbprint));
        Exception invalid = Assert.ThrowsAny<Exception>(() => both.GetRequiredService<SsfTransmitters>());
        Assert.Contains("EasySsf:Receiver:OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint", invalid.Message);
        Assert.Contains("not from both", invalid.Message);
    }

    /// <summary>
    /// The assertion the transmitter accepted carries what Microsoft Entra ID asks for.
    /// </summary>
    private void AssertNamesTheCertificate(TestTlsIdentity identity, string algorithm)
    {
        string[] parts = _transmitter.LastClientAssertion!.Split('.');
        using JsonDocument header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using JsonDocument claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        Assert.Equal(algorithm, header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.RootElement.GetProperty("typ").GetString());
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(identity.Certificate.RawData)), header.RootElement.GetProperty("x5t#S256").GetString());
        Assert.True(claims.RootElement.TryGetProperty("nbf", out _));
    }

    [Fact]
    public async Task ClientAssertionOfThePlatformFromAFileWithoutAClientId()
    {
        using TestSigningKey platformKey = TestSigningKey.Generate(2048, "cluster-key");
        _transmitter.RequireClientAssertion(Platform, ServiceAccount, platformKey);
        string file = Path.Combine(_directory, "token");
        await File.WriteAllTextAsync(file,
            _transmitter.SignClientAssertion(platformKey, Platform, ServiceAccount, DateTimeOffset.UtcNow.AddMinutes(10)) + "\n");
        using ServiceProvider provider = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientId", null),
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "ClientAssertion"),
            ("EasySsf:Receiver:OAuth2:ClientAssertion:File", file));
        await DeliversASetAsync(provider);
    }

    [Fact]
    public async Task ClientAssertionOfAProviderOfTheApplication()
    {
        using TestSigningKey platformKey = TestSigningKey.Generate(2048, "cluster-key");
        _transmitter.RequireClientAssertion(Platform, ServiceAccount, platformKey);
        // the first assertion is one of another workload: refused, asked for again
        Queue<string> subjects = new(["system:serviceaccount:apps:other"]);
        using ServiceProvider provider = Receiver(services => services.AddSingleton<ISsfClientAssertionProvider>(new PlatformAssertions(
                () => _transmitter.SignClientAssertion(platformKey, Platform, subjects.TryDequeue(out string? other) ? other : ServiceAccount,
                    DateTimeOffset.UtcNow.AddMinutes(10)))),
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "ClientAssertion"));
        await DeliversASetAsync(provider);
        Assert.Contains("iss and sub of the client assertion must be", Assert.Single(_transmitter.ClientAuthenticationFailures));
    }

    [Fact]
    public void PrivateKeyThatCannotBeReadIsReportedWithoutItsValue()
    {
        using TestSigningKey key = TestSigningKey.GenerateEc("P-384", "receiver-key");
        string encrypted = key.Ec!.ExportEncryptedPkcs8PrivateKeyPem("s3cr3t",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));
        (string Key, string? Value)[][] unreadable =
        [
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", Path.Combine(_directory, "missing.key"))],
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", "-----BEGIN PRIVATE KEY-----\nbm90IGEga2V5\n-----END PRIVATE KEY-----")],
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", encrypted)],
            [("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", encrypted), ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKeyPassword", "wrong")],
        ];
        foreach ((string Key, string? Value)[] settings in unreadable)
        {
            using ServiceProvider provider = Receiver([("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"), .. settings]);
            SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(() => provider.GetRequiredService<SsfTransmitters>());
            Assert.Equal("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", ex.Key);
            Assert.Null(ex.Value);
            Assert.Contains("could not be read", ex.Message);
            Assert.DoesNotContain("BEGIN", ex.Message);
        }
    }

    [Fact]
    public void AlgorithmThatDoesNotFitTheKeyAndAMissingAssertionSourceAreReported()
    {
        using TestSigningKey key = TestSigningKey.GenerateEc("P-384", "receiver-key");
        using ServiceProvider unfit = Receiver(
            ("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "PrivateKeyJwt"),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:PrivateKey", key.Ec!.ExportPkcs8PrivateKeyPem()),
            ("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Algorithm", "RS256"));
        SsfReceiverConfigurationException ex = Assert.Throws<SsfReceiverConfigurationException>(() => unfit.GetRequiredService<SsfTransmitters>());
        Assert.Equal("EasySsf:Receiver:OAuth2:PrivateKeyJwt:Algorithm", ex.Key);
        Assert.Contains("does not fit", ex.Message);

        // neither a file nor a provider of the application
        using ServiceProvider noSource = Receiver(("EasySsf:Receiver:OAuth2:ClientAuthenticationMethod", "ClientAssertion"));
        ex = Assert.Throws<SsfReceiverConfigurationException>(() => noSource.GetRequiredService<SsfTransmitters>());
        Assert.Equal("EasySsf:Receiver:OAuth2:ClientAssertion:File", ex.Key);
        Assert.Contains("ISsfClientAssertionProvider", ex.Message);
    }

    /// <summary>
    /// Starts the receiver and waits for it to register its stream, poll a SET and acknowledge it.
    /// </summary>
    private async Task DeliversASetAsync(ServiceProvider provider)
    {
        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            SsfReceiverStream receiverStream = provider.GetRequiredService<SsfTransmitters>().Primary!.ReceiverStream;
            await Eventually.UntilAsync(() => receiverStream.StreamId is not null);
            JsonObject claims = _transmitter.SetClaims("CaepSessionRevoked", Opaque("session-1"));
            claims["aud"] = receiverStream.Audience[0];
            string jti = claims["jti"]!.GetValue<string>();
            _transmitter.QueueSet(_transmitter.SignSet(claims));
            await Eventually.UntilAssertedAsync(() => Assert.Contains(jti, _transmitter.AcknowledgedSets));
            Assert.Equal([jti], _handled);
            Assert.True(_transmitter.TokenRequests >= 1);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    private ServiceProvider Receiver(params (string Key, string? Value)[] settings)
    {
        return Receiver(_ => { }, settings);
    }

    private ServiceProvider Receiver(Action<IServiceCollection> configure, params (string Key, string? Value)[] more)
    {
        Dictionary<string, string?> settings = new()
        {
            ["EasySsf:Receiver:TransmitterIssuer"] = _transmitter.Issuer,
            ["EasySsf:Receiver:DeliveryMethod"] = "Poll",
            ["EasySsf:Receiver:Stream:Management"] = "Receiver",
            ["EasySsf:Receiver:Stream:EventsRequested:0"] = "CaepSessionRevoked",
            ["EasySsf:Receiver:Poll:Interval"] = "00:00:00.100",
            ["EasySsf:Receiver:Poll:InitialDelay"] = "00:00:00",
            ["EasySsf:Receiver:OAuth2:TokenUri"] = _transmitter.TokenUri,
            ["EasySsf:Receiver:OAuth2:ClientId"] = TestTransmitter.ClientId,
        };
        foreach ((string key, string? value) in more)
        {
            settings[key] = value;
        }
        ServiceCollection services = new();
        configure(services);
        services.AddReceiver(settings, _transmitter).AddEventHandler(SsfEventHandler.Of((context, _) =>
        {
            _handled.Add(context.EventToken.Jti);
            return Task.CompletedTask;
        }));
        return services.BuildServiceProvider();
    }

    private sealed class PlatformAssertions(Func<string> assertion) : ISsfClientAssertionProvider
    {
        public ValueTask<string?> GetClientAssertionAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<string?>(assertion());
        }
    }
}
