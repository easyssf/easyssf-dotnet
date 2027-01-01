using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Metadata;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Delivery;
using EasySsf.Transmitter.Http;
using EasySsf.Transmitter.Set;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The parts of a transmitter an application replaces: where its endpoints are, and how a poll is
/// answered.
/// </summary>
public sealed class SsfReplaceablePartsTests : IDisposable
{
    private const string Issuer = "https://tx.example/tenants/acme";

    private const string Polled = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    public void Dispose()
    {
        _signer.Dispose();
    }

    private SsfTransmitter Transmitter(SsfTransmitterParts parts, string issuer = Issuer)
    {
        return new SsfTransmitter(new SsfTransmitterSettings(issuer) { EventsSupported = ["CaepSessionRevoked"] }, _signer, parts);
    }

    /// <summary>
    /// The endpoints of an application that serves them itself, below <c>/ssf/v1</c>.
    /// </summary>
    private sealed class OwnPaths : ISsfTransmitterMetadataProvider
    {
        public string? IssuerOfTheMetadata { get; init; }

        public string PollEndpoint { get; init; } = "{0}/ssf/v1/events/{1}";

        public SsfTransmitterMetadata GetMetadata(SsfTransmitterSettings settings)
        {
            string issuer = settings.Issuer;
            return SsfTransmitterMetadata.CreateBuilder(IssuerOfTheMetadata ?? issuer)
                .SpecVersion(EasySsf.Core.SsfVersion.Ssf10)
                .JwksUri(new Uri(issuer + "/ssf/v1/keys"))
                .DeliveryMethodsSupported(settings.DeliveryMethods)
                .ConfigurationEndpoint(new Uri(issuer + "/ssf/v1/stream"))
                .StatusEndpoint(new Uri(issuer + "/ssf/v1/stream/status"))
                .VerificationEndpoint(new Uri(issuer + "/ssf/v1/stream/verification"))
                .AuthorizationSchemes(settings.AuthorizationSchemes)
                .DefaultSubjects(settings.DefaultSubjects)
                .Build();
        }

        public Uri GetPollEndpoint(SsfTransmitterSettings settings, string streamId)
        {
            return new Uri(string.Format(System.Globalization.CultureInfo.InvariantCulture, PollEndpoint, settings.Issuer, streamId), UriKind.RelativeOrAbsolute);
        }
    }

    // ---- where the endpoints are

    /// <summary>
    /// A receiver holds the issuer of the metadata against the one it asked for (SSF 1.0, section
    /// 7.2.3): metadata of another issuer is no metadata of this transmitter.
    /// </summary>
    [Fact]
    public void MetadataOfAnotherIssuerThanTheOneOfTheSettingsIsRefused()
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => Transmitter(
            new SsfTransmitterParts { MetadataProvider = new OwnPaths { IssuerOfTheMetadata = "https://other.example" } }));
        Assert.DoesNotContain("other.example", refused.Message);
    }

    [Fact]
    public async Task PollEndpointThatIsNoUrlIsNotHandedToAReceiver()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { MetadataProvider = new OwnPaths { PollEndpoint = "/events/{1}" } });
        await Assert.ThrowsAsync<InvalidOperationException>(() => transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Polled)));
    }

    [Fact]
    public async Task MetadataAndPollEndpointAreThoseOfWhateverServesTheEndpoints()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { MetadataProvider = new OwnPaths() });
        Assert.Equal(Issuer + "/ssf/v1/keys", transmitter.Metadata.JwksUri!.ToString());
        Assert.Equal(Issuer + "/ssf/v1/stream", transmitter.Metadata.ConfigurationEndpoint!.ToString());
        // this one names no endpoints for subjects, whatever the settings say
        Assert.Null(transmitter.Metadata.AddSubjectEndpoint);
        EasySsf.Core.Stream.SsfStreamConfiguration stream = await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Polled));
        Assert.Equal(Issuer + "/ssf/v1/events/" + stream.StreamId, stream.DeliveryEndpointUrl!.ToString());
        Assert.Equal(stream.DeliveryEndpointUrl, (await transmitter.GetStreamAsync("receiver", stream.StreamId!)).DeliveryEndpointUrl);
    }

    [Fact]
    public async Task EndpointsAreAtTheDefaultPathsUnlessAnApplicationSaysOtherwise()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts());
        SsfTransmitterMetadata metadata = transmitter.Metadata;
        Assert.Equal(
        [
            Issuer + "/jwks", Issuer + "/streams", Issuer + "/status", Issuer + "/subjects/add", Issuer + "/subjects/remove", Issuer + "/verify",
        ], new[]
        {
            metadata.JwksUri, metadata.ConfigurationEndpoint, metadata.StatusEndpoint, metadata.AddSubjectEndpoint, metadata.RemoveSubjectEndpoint,
            metadata.VerificationEndpoint,
        }.Select(endpoint => endpoint!.ToString()));
        Assert.Equal(metadata.Claims.GetRawText(), DefaultSsfTransmitterMetadataProvider.Instance.GetMetadata(transmitter.Settings).Claims.GetRawText());
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Polled))).StreamId!;
        Assert.Equal(Issuer + SsfTransmitterEndpointPaths.Poll + "/" + streamId,
            DefaultSsfTransmitterMetadataProvider.Instance.GetPollEndpoint(transmitter.Settings, streamId).ToString());
        // and what the endpoints serve is what the metadata names
        foreach (string path in new[]
        {
            SsfTransmitterEndpointPaths.Jwks, SsfTransmitterEndpointPaths.Configuration, SsfTransmitterEndpointPaths.Status, SsfTransmitterEndpointPaths.AddSubject,
            SsfTransmitterEndpointPaths.RemoveSubject, SsfTransmitterEndpointPaths.Verification, SsfTransmitterEndpointPaths.Poll + "/" + streamId,
        })
        {
            Assert.True(SsfTransmitterEndpoints.MayHandle("/tenants/acme" + path), path);
        }
    }

    // ---- how a poll is answered

    /// <summary>
    /// Holds a poll that asks for it until there is something to fetch, or for a while.
    /// </summary>
    private sealed class LongPolling(ISsfPollService ofTheTransmitter, TimeSpan patience) : ISsfPollService
    {
        public int Polls { get; private set; }

        public async Task<JsonObject> PollAsync(string receiver, string streamId, JsonElement request, CancellationToken cancellationToken = default)
        {
            Polls++;
            JsonObject answer = await ofTheTransmitter.PollAsync(receiver, streamId, request, cancellationToken);
            if (request.ValueKind != JsonValueKind.Object || (request.TryGetProperty("returnImmediately", out JsonElement now) && now.ValueKind == JsonValueKind.True))
            {
                return answer;
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            // what was acknowledged is acknowledged once: asked again without it
            JsonElement again = SsfJson.Parse("{}");
            while (answer["sets"]!.AsObject().Count == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) < patience)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
                answer = await ofTheTransmitter.PollAsync(receiver, streamId, again, cancellationToken);
            }
            return answer;
        }
    }

    /// <summary>
    /// A poll service of the application answers through the one of the transmitter, which asks
    /// whose stream it is as before: another receiver's stream, and one that is pushed, are not
    /// to be polled through it.
    /// </summary>
    [Fact]
    public async Task PollServiceOfTheApplicationCannotPollWhatTheTransmitterWouldNot()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { PollService = own => new LongPolling(own, TimeSpan.FromMilliseconds(100)) });
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Polled))).StreamId!;
        string pushed = (await transmitter.CreateStreamAsync("pushed",
            SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/push\"}}"))).StreamId!;
        JsonElement request = SsfJson.Parse("{\"returnImmediately\":false}");

        Assert.Equal(404, (await Assert.ThrowsAsync<SsfTransmitterException>(() => transmitter.PollAsync("somebody-else", streamId, request))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<SsfTransmitterException>(() => transmitter.PollAsync("pushed", pushed, request))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<SsfTransmitterException>(() => transmitter.PollAsync("receiver", streamId, SsfJson.Parse("[]")))).Status);
    }

    [Fact]
    public async Task PollServiceOfTheApplicationHoldsARequestUntilThereIsSomethingToFetch()
    {
        LongPolling? service = null;
        await using SsfTransmitter transmitter = Transmitter(
            new SsfTransmitterParts { PollService = own => service = new LongPolling(own, TimeSpan.FromSeconds(10)) }, "https://tx.example");
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Polled))).StreamId!;
        await transmitter.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
        SsfTransmitterEndpoints endpoints = new(transmitter, new FixedTokenSsfReceiverAuthenticator("receiver", "token"));

        // through the endpoint, as a receiver polls
        Task<SsfEndpointResponse> held = endpoints.HandleAsync(new SsfEndpointRequest("POST", new Uri("https://tx.example/poll/" + streamId), "Bearer token",
            Encoding.UTF8.GetBytes("{\"returnImmediately\":false}")));
        await Task.Delay(100);
        Assert.False(held.IsCompleted);
        await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        SsfEndpointResponse answer = await held.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(200, answer.Status);
        Assert.Single(JsonNode.Parse(answer.Body!)!["sets"]!.AsObject());
        Assert.Equal(2, service!.Polls);

        // the one of the transmitter answers at once, whatever the request says
        JsonObject atOnce = await transmitter.DefaultPollService.PollAsync("receiver", streamId, SsfJson.Parse("{\"returnImmediately\":false,\"maxEvents\":0}"));
        Assert.Empty(atOnce["sets"]!.AsObject());
    }
}
