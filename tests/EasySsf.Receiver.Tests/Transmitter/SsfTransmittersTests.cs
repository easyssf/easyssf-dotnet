using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Core.Stream;
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

using static EasySsf.Core.Event.SsfSubjectIdentifiers;

namespace EasySsf.Receiver.Tests.Transmitter;

/// <summary>
/// A receiver with two transmitters, assembled by hand: SETs are verified by the transmitter that
/// issued them, and each transmitter authenticates with its own header.
/// </summary>
public sealed class SsfTransmittersTests : IDisposable
{
    private readonly TestTransmitter _keycloak = new();

    private readonly TestTransmitter _okta = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.OidcStyle, "okta.example");

    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        _disposables.ForEach(disposable => disposable.Dispose());
        _keycloak.Dispose();
        _okta.Dispose();
    }

    [Fact]
    public async Task VerifiesSetsOfEveryTransmitterByIssuer()
    {
        SsfTransmitters transmitters = Transmitters();
        Assert.Equal(_keycloak.Issuer, (await transmitters.Verifier.VerifyAsync(Set(_keycloak))).Iss);
        Assert.Equal(_okta.Issuer, (await transmitters.Verifier.VerifyAsync(Set(_okta))).Iss);
    }

    [Fact]
    public async Task RejectsSetsOfUnknownIssuersAndGarbage()
    {
        SsfTransmitters transmitters = Transmitters();
        using TestTransmitter stranger = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf, "stranger.example");
        SsfSetVerificationException ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => transmitters.Verifier.VerifyAsync(Set(stranger)));
        Assert.Equal(SsfSetVerificationException.InvalidIssuer, ex.ErrorCode);
        ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => transmitters.Verifier.VerifyAsync("not a jwt"));
        Assert.Equal(SsfSetVerificationException.InvalidRequest, ex.ErrorCode);
        // a SET without an issuer is not a SET (RFC 8417 requires iss): invalid_request, not
        // invalid_issuer, which is for an issuer the receiver does not know
        JsonObject claims = _keycloak.SetClaims("CaepSessionRevoked", Opaque("session-1"));
        claims.Remove("iss");
        ex = await Assert.ThrowsAsync<SsfSetVerificationException>(() => transmitters.Verifier.VerifyAsync(_keycloak.SignSet(claims)));
        Assert.Equal(SsfSetVerificationException.InvalidRequest, ex.ErrorCode);
    }

    [Fact]
    public async Task PushAuthenticatesEveryTransmitterWithItsOwnHeader()
    {
        SsfTransmitters transmitters = Transmitters();
        SsfSetProcessor processor = new(transmitters.Verifier, new InMemorySsfJtiDedupStore(10),
            [SsfEventHandler.Of((_, _) => Task.CompletedTask)]);
        SsfPushHandler pushHandler = new(processor, transmitters.PushAuthorizationHeader);
        Assert.Equal(202, (await pushHandler.HandleAsync("Bearer keycloak-secret", Bytes(Set(_keycloak)))).Status);
        Assert.Equal(401, (await pushHandler.HandleAsync("Bearer okta-secret", Bytes(Set(_keycloak)))).Status);
        Assert.Equal(401, (await pushHandler.HandleAsync(null, Bytes(Set(_keycloak)))).Status);
        // okta expects no header
        Assert.Equal(202, (await pushHandler.HandleAsync(null, Bytes(Set(_okta)))).Status);
        Assert.Equal(400, (await pushHandler.HandleAsync(null, Bytes("not a jwt"))).Status);
    }

    [Fact]
    public void LooksUpTransmittersByNameAndIssuer()
    {
        SsfTransmitters transmitters = Transmitters();
        Assert.Equal(["keycloak", "okta"], transmitters.All.Select(t => t.Name));
        Assert.Equal(_okta.Issuer, transmitters.Get("okta")!.Issuer);
        Assert.Equal("keycloak", transmitters.ByIssuer(_keycloak.Issuer)!.Name);
        Assert.Null(transmitters.Get("auth0"));
        Assert.Null(transmitters.Primary);
        Assert.NotNull(transmitters.StreamVerification(_okta.Issuer));
        Assert.Null(transmitters.StreamVerification("https://other.example"));
        Assert.Equal("okta", transmitters.NameOf(_okta.Issuer));
        Assert.Equal("https://other.example", transmitters.NameOf("https://other.example"));
        Assert.Empty(transmitters.CriticalSubjectMembers(_okta.Issuer));
        Assert.Equal("keycloak (" + _keycloak.Issuer + ")", transmitters.Get("keycloak")!.ToString());
    }

    [Fact]
    public void TransmitterIsResponsibleForItsOwnIssuerUnlessGivenOthers()
    {
        SsfTransmitters transmitters = Transmitters();
        Assert.Equal([_keycloak.Issuer], transmitters.SubjectIssuers(_keycloak.Issuer));
        Assert.Empty(transmitters.SubjectIssuers("https://other.example"));
        Assert.Empty(transmitters.SubjectIssuers(null));
        SsfTransmitter service = Transmitter("okta", _okta, null, ["https://tokens.example", "", null, _okta.Issuer]);
        Assert.Equal([_okta.Issuer, "https://tokens.example"], service.SubjectIssuers);
    }

    /// <summary>
    /// Two tenants with an identity provider each: the one of a tenant is not responsible for the
    /// users of the other, whatever it writes into the subject of an event.
    /// </summary>
    [Fact]
    public async Task HandlersAreToldTheIssuersTheTransmitterOfASetIsResponsibleFor()
    {
        SsfTransmitters transmitters = Transmitters();
        List<IReadOnlyList<string>> issuers = [];
        SsfSetProcessor processor = new(transmitters.Verifier, null, [SsfEventHandler.Of((context, _) =>
        {
            issuers.Add(context.SubjectIssuers);
            return Task.CompletedTask;
        })]);
        await processor.ProcessAsync(Set(_keycloak));
        processor.Options.SubjectIssuers = transmitters.SubjectIssuers;
        await processor.ProcessAsync(Set(_okta));
        processor.Options.SubjectIssuers = _ => ["https://tokens.example"];
        await processor.ProcessAsync(Set(_okta));
        Assert.Equal<IEnumerable<string>>([[_keycloak.Issuer], [_okta.Issuer], [_okta.Issuer, "https://tokens.example"]], issuers);
    }

    /// <summary>
    /// A part that fails to stop, here a poller that was disposed of before, keeps neither the
    /// stream registration of its transmitter nor the transmitters after it from stopping.
    /// </summary>
    [Fact]
    public async Task EveryPartOfEveryTransmitterIsStoppedWhateverTheOneBeforeDid()
    {
        RecordingLogger<SsfTransmitter> log = new();
        SsfTransmitter failing = Stoppable("keycloak", _keycloak, log);
        SsfTransmitter fine = Stoppable("okta", _okta, log);
        SsfTransmitters transmitters = new([failing, fine]);
        transmitters.Start();
        Assert.True(failing.StreamRegistrar!.IsRunning);
        Assert.True(fine.StreamRegistrar!.IsRunning);
        failing.Poller!.Dispose();

        await transmitters.StopAsync();

        Assert.False(failing.StreamRegistrar.IsRunning);
        Assert.False(fine.StreamRegistrar.IsRunning);
        Assert.Contains("Could not stop the poller of the SSF transmitter keycloak", Assert.Single(log.Warnings));

        // a stop that is cancelled is not a part that failed
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transmitters.StopAsync(cancelled.Token));
    }

    private SsfTransmitter Stoppable(string name, TestTransmitter transmitter, RecordingLogger<SsfTransmitter> log)
    {
        HttpClient http = transmitter.CreateHttpClient();
        _disposables.Add(http);
        SsfTransmitterMetadataResolver metadataResolver = new(transmitter.Issuer, null, http);
        _disposables.Add(metadataResolver);
        JwtSsfSetVerifier verifier = new(transmitter.Issuer, new Uri(transmitter.JwksUri), http);
        _disposables.Add(verifier);
        SsfReceiverStream receiverStream = new();
        // no token the transmitter takes: the registrar keeps trying until it is stopped
        ISsfTransmitterTokenProvider noToken = SsfTransmitterTokenProviders.Fixed("no-token");
        SsfStreamClient streamClient = new(http, noToken, metadataResolver);
        SsfStreamRegistrar registrar = SsfStreamRegistrar.ForManagedStream(streamClient, receiverStream,
            SsfStreamConfiguration.Poll(["CaepSessionRevoked"], null));
        SsfPoller poller = new(http, noToken, () => null, new SsfSetProcessor(verifier, null, []));
        return new SsfTransmitterBuilder(name, transmitter.Issuer)
        {
            MetadataResolver = metadataResolver,
            Verifier = verifier,
            StreamClient = streamClient,
            ReceiverStream = receiverStream,
            StreamRegistrar = registrar,
            Poller = poller,
            AutoStartPolling = false,
            Logger = log,
        }.Build();
    }

    [Fact]
    public void PrimaryIsTheOnlyOrTheDefaultTransmitter()
    {
        SsfTransmitter only = Transmitter("okta", _okta, null);
        Assert.Same(only, new SsfTransmitters([only]).Primary);
        SsfTransmitter dflt = Transmitter(SsfTransmitter.DefaultName, _keycloak, null);
        Assert.Same(dflt, new SsfTransmitters([only, dflt]).Primary);
    }

    [Fact]
    public void RejectsDuplicateNamesAndIssuers()
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(
            () => new SsfTransmitters([Transmitter("a", _keycloak, null), Transmitter("a", _okta, null)]));
        Assert.Contains("named 'a'", ex.Message);
        ex = Assert.Throws<ArgumentException>(
            () => new SsfTransmitters([Transmitter("a", _keycloak, null), Transmitter("b", _keycloak, null)]));
        Assert.Contains("same issuer", ex.Message);
        Assert.Throws<ArgumentException>(() => new SsfTransmitters([]));
    }

    [Fact]
    public void BuilderRequiresResolverAndVerifier()
    {
        Assert.Throws<ArgumentNullException>(() => new SsfTransmitterBuilder("a", _keycloak.Issuer).Build());
    }

    private SsfTransmitters Transmitters()
    {
        return new SsfTransmitters([Transmitter("keycloak", _keycloak, "Bearer keycloak-secret"), Transmitter("okta", _okta, null)]);
    }

    private SsfTransmitter Transmitter(string name, TestTransmitter transmitter, string? pushHeader, IEnumerable<string?>? subjectIssuers = null)
    {
        HttpClient http = transmitter.CreateHttpClient();
        _disposables.Add(http);
        SsfTransmitterMetadataResolver metadataResolver = new(transmitter.Issuer, null, http);
        _disposables.Add(metadataResolver);
        SsfSetVerifierOptions options = new();
        options.ExpectedAudiences.Add(TestTransmitter.Audience);
        JwtSsfSetVerifier verifier = new(transmitter.Issuer,
            async ct => (await metadataResolver.ResolveAsync(ct)).JwksUri!, http, options);
        _disposables.Add(verifier);
        return new SsfTransmitterBuilder(name, transmitter.Issuer)
        {
            MetadataResolver = metadataResolver,
            Verifier = verifier,
            PushAuthorizationHeader = pushHeader,
            SubjectIssuers = subjectIssuers,
        }.Build();
    }

    private static string Set(TestTransmitter transmitter)
    {
        return transmitter.Set("CaepSessionRevoked", Opaque("session-1"));
    }

    private static byte[] Bytes(string set)
    {
        return Encoding.UTF8.GetBytes(set);
    }
}
