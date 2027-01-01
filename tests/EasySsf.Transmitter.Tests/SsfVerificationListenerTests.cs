using System.Text.Json;

using EasySsf.Core.Support;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What an application is told of a verification a receiver asked for, and what a transmitter
/// says of how its receivers are authorized.
/// </summary>
public sealed class SsfVerificationListenerTests
{
    private const string Poll = "{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}";

    [Fact]
    public async Task ListenerIsToldOfAVerificationOnceItsEventIsQueuedAndNotOfOneThatIsRefused()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        Noting listener = new();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://idp.example"), signer,
            new SsfTransmitterParts { VerificationListener = listener });
        listener.Outbox = transmitter;
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Poll))).StreamId!;
        JsonElement request = SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"state\":\"s-1\"}");

        await transmitter.VerifyAsync("receiver", request);
        (string told, int queued) = Assert.Single(listener.Told);
        Assert.Equal(streamId, told);
        // after the event was queued
        Assert.Equal(1, queued);

        // too soon after the one before: refused, and nobody is told
        await Assert.ThrowsAsync<SsfTransmitterException>(() => transmitter.VerifyAsync("receiver", request));
        Assert.Single(listener.Told);
    }

    /// <summary>
    /// A listener that fails does not fail the request of the receiver, whose event is queued.
    /// </summary>
    [Fact]
    public async Task ListenerThatFailsDoesNotFailTheRequest()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://idp.example"), signer,
            new SsfTransmitterParts { VerificationListener = new Noting { Fail = true } });
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Poll))).StreamId!;
        await transmitter.VerifyAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + streamId + "\"}"));
        Assert.Single(await transmitter.Outbox.ListAsync());
    }

    /// <summary>
    /// SSF 1.0, section 4.1.9: a transmitter should set the txn of a SET. A verification is a
    /// transaction of its own, and so is every other event about a stream.
    /// </summary>
    [Fact]
    public async Task EventAboutAStreamIsATransactionOfItsOwn()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        await using SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://idp.example") { MinVerificationInterval = TimeSpan.Zero }, signer);
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse(Poll))).StreamId!;
        JsonElement request = SsfJson.Parse("{\"stream_id\":\"" + streamId + "\"}");
        await transmitter.VerifyAsync("receiver", request);
        await transmitter.VerifyAsync("receiver", request);
        string[] transactions = [.. (await transmitter.Outbox.ListAsync()).Select(entry => TransmitterFixture.Claims(entry.Set)["txn"]!.GetValue<string>())];
        Assert.Equal(2, transactions.Length);
        Assert.All(transactions, txn => Assert.False(string.IsNullOrWhiteSpace(txn)));
        Assert.NotEqual(transactions[0], transactions[1]);
    }

    [Fact]
    public async Task MetadataNamesTheAuthorizationSchemesOfTheSettings()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        await using SsfTransmitter bearer = new(new SsfTransmitterSettings("https://idp.example"), signer);
        Assert.Equal("[{\"spec_urn\":\"urn:ietf:rfc:6750\"}]", bearer.Metadata.Claims.GetProperty("authorization_schemes").GetRawText());
        // CAEP Interoperability Profile 1.0, section 2.3.7: OAuth 2.0
        await using SsfTransmitter oauth = new(new SsfTransmitterSettings("https://idp.example") { AuthorizationSchemes = ["urn:ietf:rfc:6749"] }, signer);
        Assert.Equal("[{\"spec_urn\":\"urn:ietf:rfc:6749\"}]", oauth.Metadata.Claims.GetProperty("authorization_schemes").GetRawText());
        Assert.Throws<ArgumentException>(() => new SsfTransmitterSettings("https://idp.example") { AuthorizationSchemes = [" "] });
    }

    private sealed class Noting : ISsfVerificationListener
    {
        public List<(string StreamId, int Queued)> Told { get; } = [];

        public SsfTransmitter? Outbox { get; set; }

        public bool Fail { get; init; }

        public async ValueTask VerificationRequestedAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("https://vault.example/?token=s3cr3t");
            }
            Told.Add((stream.StreamId, (Outbox is null) ? 0 : (await Outbox.Outbox.ListAsync(cancellationToken)).Count));
        }
    }
}
