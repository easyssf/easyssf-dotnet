using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The verification events a transmitter sends of its own accord, and those it sends whatever the
/// status of the stream (SSF 1.0, sections 8.1.2 and 8.1.4).
/// </summary>
public sealed class SsfStreamVerificationSettingsTests : IAsyncLifetime
{
    private const string Token = TransmitterFixture.ManageToken;

    private readonly List<TransmitterFixture> _fixtures = [];

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (TransmitterFixture fixture in _fixtures)
        {
            await fixture.DisposeAsync();
        }
    }

    private TransmitterFixture Fixture(bool verifyAfterCreation = false, TimeSpan? delay = null)
    {
        TransmitterFixture fixture = new(_ => new SsfTransmitterSettings(TransmitterFixture.Issuer)
        {
            TimeProvider = _.TimeProvider,
            EventsSupported = ["CaepSessionRevoked"],
            VerifyStreamAfterCreation = verifyAfterCreation,
            VerifyStreamAfterCreationDelay = delay ?? TimeSpan.FromMilliseconds(1500),
            // a receiver may ask at once
            MinVerificationInterval = TimeSpan.Zero,
        });
        _fixtures.Add(fixture);
        return fixture;
    }

    private static async Task<List<JsonObject>> PolledAsync(TransmitterFixture fixture, string streamId, string token = Token)
    {
        (_, JsonElement? body, _) = await fixture.CallAsync("POST", "/poll/" + streamId, token, "{}");
        return [.. body!.Value.GetProperty("sets").EnumerateObject().Select(set => TransmitterFixture.Claims(set.Value.GetString()!))];
    }

    private static Task<(int Status, JsonElement? Body, IReadOnlyDictionary<string, string> Headers)> SetStatusAsync(TransmitterFixture fixture, string streamId,
            string status)
    {
        return fixture.CallAsync("POST", "/status", Token, "{\"stream_id\":\"" + streamId + "\",\"status\":\"" + status + "\"}");
    }

    private static Task<(int Status, JsonElement? Body, IReadOnlyDictionary<string, string> Headers)> AskAsync(TransmitterFixture fixture, string streamId,
            string state)
    {
        return fixture.CallAsync("POST", "/verify", Token, "{\"stream_id\":\"" + streamId + "\",\"state\":\"" + state + "\"}");
    }

    private static string[] States(IEnumerable<JsonObject> sets)
    {
        return [.. sets.Where(set => set["events"]!.AsObject().ContainsKey(SsfEventTypes.SsfStreamVerification))
            .Select(set => set["events"]![SsfEventTypes.SsfStreamVerification]!["state"]?.GetValue<string>() ?? "(none)")];
    }

    // ---- what is not sent

    [Fact]
    public async Task NewStreamGetsNoVerificationEventUnlessTheTransmitterOrTheRegistrationSaysSo()
    {
        TransmitterFixture quiet = Fixture();
        Assert.Empty(await PolledAsync(quiet, await quiet.CreateStreamAsync()));
        Assert.Empty(await quiet.Transmitter.Outbox.ListAsync());

        // the registration of a receiver says no where the transmitter says yes
        TransmitterFixture fixture = Fixture(verifyAfterCreation: true);
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { VerifyStreamAfterCreation = false });
        Assert.Empty(await PolledAsync(fixture, await fixture.CreateStreamAsync()));
        Assert.Single(await PolledAsync(fixture, await fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken), TransmitterFixture.OtherToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SsfTransmitterSettings(TransmitterFixture.Issuer) { VerifyStreamAfterCreationDelay = TimeSpan.FromSeconds(-1) });
    }

    [Fact]
    public async Task VerificationOfANewStreamIsNotPushedBeforeItsReceiverCanKnowTheStream()
    {
        TransmitterFixture fixture = Fixture(verifyAfterCreation: true);
        await fixture.CreatePushStreamAsync();
        Assert.Equal(0, await fixture.Transmitter.DeliverDueAsync());
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1499));
        Assert.Equal(0, await fixture.Transmitter.DeliverDueAsync());
        Assert.Empty(fixture.Pusher.Pushes);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, await fixture.Transmitter.DeliverDueAsync());
        JsonObject claims = TransmitterFixture.Claims(Assert.Single(fixture.Pusher.Pushes).Set);
        // without a state: nobody asked for it (SSF 1.0, section 8.1.4.1)
        Assert.Empty(claims["events"]![SsfEventTypes.SsfStreamVerification]!.AsObject());
    }

    [Fact]
    public async Task DisabledStreamGetsNoVerificationEventAndAPausedOneKeepsItByDefault()
    {
        TransmitterFixture fixture = Fixture();
        string streamId = await fixture.CreateStreamAsync();
        Assert.Equal(200, (await SetStatusAsync(fixture, streamId, "paused")).Status);
        Assert.Equal(204, (await AskAsync(fixture, streamId, "while-paused")).Status);
        Assert.Empty(await PolledAsync(fixture, streamId));
        Assert.Equal(200, (await SetStatusAsync(fixture, streamId, "disabled")).Status);
        Assert.Equal(204, (await AskAsync(fixture, streamId, "while-disabled")).Status);
        Assert.False(await fixture.Transmitter.StreamAdministration.SendVerificationAsync(streamId));
        Assert.Empty(await PolledAsync(fixture, streamId));
        // enabled again, it has nothing of before it was disabled
        Assert.Equal(200, (await SetStatusAsync(fixture, streamId, "enabled")).Status);
        Assert.Empty(await PolledAsync(fixture, streamId));

        // a stream that starts disabled gets none after its creation either
        TransmitterFixture verifying = Fixture(verifyAfterCreation: true);
        await verifying.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { DefaultStreamStatus = SsfStreamState.Disabled });
        await verifying.CreateStreamAsync();
        Assert.Empty(await verifying.Transmitter.Outbox.ListAsync());
    }

    // ---- what is sent

    [Fact]
    public async Task NewStreamOfARegistrationThatSaysSoGetsAVerificationEvent()
    {
        TransmitterFixture fixture = Fixture();
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { VerifyStreamAfterCreation = true });
        string streamId = await fixture.CreateStreamAsync();
        Assert.Equal(["(none)"], States(await PolledAsync(fixture, streamId)));
        // and none for the receiver the transmitter decides for
        Assert.Empty(await PolledAsync(fixture, await fixture.CreateStreamAsync(token: TransmitterFixture.OtherToken), TransmitterFixture.OtherToken));
        // the receiver may ask for its own at once: the one nobody asked for is not held against it
        Assert.Equal(204, (await AskAsync(fixture, streamId, "mine")).Status);
    }

    [Fact]
    public async Task ReceiverRegisteredForItGetsItsVerificationEventWhateverTheStatusOfItsStream()
    {
        TransmitterFixture fixture = Fixture();
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { VerificationRegardlessOfStatus = true });
        string streamId = await fixture.CreateStreamAsync();
        Assert.Equal(200, (await SetStatusAsync(fixture, streamId, "paused")).Status);
        Assert.Equal(204, (await AskAsync(fixture, streamId, "while-paused")).Status);
        Assert.Equal(["while-paused"], States(await PolledAsync(fixture, streamId)));
        Assert.Equal(200, (await SetStatusAsync(fixture, streamId, "disabled")).Status);
        // what waited is not dropped with the events of the stream
        Assert.Equal(["while-paused"], States(await PolledAsync(fixture, streamId)));
        Assert.Equal(204, (await AskAsync(fixture, streamId, "while-disabled")).Status);
        Assert.True(await fixture.Transmitter.StreamAdministration.SendVerificationAsync(streamId));
        Assert.Equal(["while-paused", "while-disabled", "(none)"], States(await PolledAsync(fixture, streamId)));
        // the events of the stream are still not delivered
        Assert.Equal(0, await fixture.Transmitter.PublishAsync(EasySsf.Core.Caep.SsfCaepEvent.Of("CaepSessionRevoked", null)!,
            SsfSubject.ForIssSub("https://idp.example", "alice")));

        // pushed to as well, while the stream is paused
        TransmitterFixture pushing = Fixture();
        await pushing.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { VerificationRegardlessOfStatus = true });
        string pushed = await pushing.CreatePushStreamAsync();
        Assert.Equal(200, (await SetStatusAsync(pushing, pushed, "paused")).Status);
        Assert.Equal(204, (await AskAsync(pushing, pushed, "pushed")).Status);
        Assert.Equal(1, await pushing.Transmitter.DeliverDueAsync());
        Assert.Equal(["pushed"], States([TransmitterFixture.Claims(Assert.Single(pushing.Pusher.Pushes).Set)]));
    }
}
