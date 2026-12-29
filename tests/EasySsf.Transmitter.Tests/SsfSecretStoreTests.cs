using System.Text.Json;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// The <c>Authorization</c> header a receiver wants on its pushes, kept somewhere else than with
/// the stream (<see cref="ISsfSecretStore"/>).
/// </summary>
public sealed class SsfSecretStoreTests
{
    private const string Header = "Bearer push-secret";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private static string PushStream(string? header, string? streamId = null)
    {
        return "{" + ((streamId is null) ? "" : "\"stream_id\":\"" + streamId + "\",")
            + "\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\""
            + ((header is null) ? "" : ",\"authorization_header\":\"" + header + "\"") + "}}";
    }

    private static ISsfEvent SessionRevoked()
    {
        return SsfCaepEvent.Of("CaepSessionRevoked", null)!;
    }

    // ---- what is refused

    [Fact]
    public async Task StreamWhoseHeaderCannotBeKeptIsRefusedAndNotCreated()
    {
        Vault vault = new() { FailStore = true };
        await using TransmitterFixture fixture = new(secrets: vault);
        (int status, JsonElement? body, _) = await fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken, PushStream(Header));
        Assert.Equal(503, status);
        // neither the header nor what the store said
        Assert.DoesNotContain("push-secret", body?.GetRawText() ?? "");
        Assert.DoesNotContain("vault", body?.GetRawText() ?? "");
        Assert.Empty(await fixture.Streams.ListAsync());
    }

    [Fact]
    public async Task ChangeWhoseHeaderCannotBeKeptLeavesTheStreamAndItsHeaderAsTheyWere()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        vault.FailStore = true;
        Assert.Equal(503, (await fixture.CallAsync("PUT", "/streams", TransmitterFixture.ManageToken, PushStream("Bearer another", streamId))).Status);
        Assert.Equal(503, (await fixture.CallAsync("PATCH", "/streams", TransmitterFixture.ManageToken, PushStream("Bearer another", streamId))).Status);
        Assert.Equal([Header], vault.Secrets.Values);
        await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        await fixture.Transmitter.DeliverDueAsync();
        Assert.Equal(Header, Assert.Single(fixture.Pusher.Pushes).Authorization);
    }

    [Fact]
    public async Task ChangeThatIsRefusedKeepsNoSecret()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        // an endpoint that is not https
        (int status, _, _) = await fixture.CallAsync("PATCH", "/streams", TransmitterFixture.ManageToken,
            "{\"stream_id\":\"" + streamId + "\",\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://receiver.example/ssf/push\","
            + "\"authorization_header\":\"Bearer another\"}}");
        Assert.Equal(400, status);
        Assert.Equal([Header], vault.Secrets.Values);
    }

    [Fact]
    public async Task SecretOfAStreamThatCouldNotBeSavedIsForgotten()
    {
        Vault vault = new();
        FailingStreamStore streams = new();
        await using TransmitterFixture fixture = new(secrets: vault, streams: streams);
        streams.FailSave = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken, PushStream(Header)));
        Assert.Empty(vault.Secrets);

        streams.FailSave = false;
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        streams.FailSave = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.CallAsync("PUT", "/streams", TransmitterFixture.ManageToken, PushStream("Bearer another", streamId)));
        // the stream stays as it was, with the secret it had
        Assert.Equal([Header], vault.Secrets.Values);
    }

    [Fact]
    public async Task PushWhoseHeaderCannotBeHadIsTriedAgainAndNeverSentWithoutIt()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        await fixture.CreatePushStreamAsync(authorization: Header);
        await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        vault.FailResolve = true;
        Assert.Equal(0, await fixture.Transmitter.DeliverDueAsync());
        Assert.Empty(fixture.Pusher.Pushes);
        SsfOutboxEntry waiting = Assert.Single(await fixture.Transmitter.Outbox.ListAsync());
        Assert.Equal(1, waiting.Attempts);
        // what went wrong is kept without the secret, the reference or what the store said
        Assert.DoesNotContain("push-secret", waiting.LastError);
        Assert.DoesNotContain("vault", waiting.LastError);

        vault.FailResolve = false;
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await fixture.Transmitter.DeliverDueAsync());
        Assert.Equal(Header, Assert.Single(fixture.Pusher.Pushes).Authorization);
    }

    // ---- what is kept

    [Fact]
    public async Task StreamIsKeptWithWhatStandsForItsHeaderAndPushedWithTheHeader()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        SsfEventStream stream = (await fixture.Streams.FindAsync(streamId))!;
        string reference = Assert.Single(vault.Secrets.Keys);
        Assert.Equal(reference, stream.Delivery.AuthorizationHeader);
        Assert.DoesNotContain("push-secret", stream.Request.ToJsonObject().ToJsonString());
        // asked for the stream it is for
        Assert.Equal(new SsfSecretContext(TransmitterFixture.Issuer, "receiver", streamId), Assert.Single(vault.Stored));

        // a receiver that reads its stream is shown neither
        foreach (string path in new[] { "/streams", "/streams?stream_id=" + streamId })
        {
            string shown = (await fixture.CallAsync("GET", path, TransmitterFixture.ManageToken)).Body!.Value.GetRawText();
            Assert.DoesNotContain("push-secret", shown);
            Assert.DoesNotContain(reference, shown);
            Assert.DoesNotContain("authorization_header", shown);
        }

        await fixture.Transmitter.PublishAsync(SessionRevoked(), Alice);
        Assert.Equal(1, await fixture.Transmitter.DeliverDueAsync());
        Assert.Equal(Header, Assert.Single(fixture.Pusher.Pushes).Authorization);
    }

    [Fact]
    public async Task SecretIsForgottenWhenItsStreamGetsAnotherOrNoneOrIsDeleted()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);

        // an update that names no delivery keeps the header
        Assert.Equal(200, (await fixture.CallAsync("PATCH", "/streams", TransmitterFixture.ManageToken,
            "{\"stream_id\":\"" + streamId + "\",\"description\":\"second\"}")).Status);
        Assert.Equal([Header], vault.Secrets.Values);

        Assert.Equal(200, (await fixture.CallAsync("PATCH", "/streams", TransmitterFixture.ManageToken, PushStream("Bearer another", streamId))).Status);
        Assert.Equal(["Bearer another"], vault.Secrets.Values);
        Assert.Equal(Assert.Single(vault.Secrets.Keys), (await fixture.Streams.FindAsync(streamId))!.Delivery.AuthorizationHeader);

        // a delivery is replaced as a whole: one without a header has none
        Assert.Equal(200, (await fixture.CallAsync("PUT", "/streams", TransmitterFixture.ManageToken, PushStream(null, streamId))).Status);
        Assert.Empty(vault.Secrets);
        Assert.Null((await fixture.Streams.FindAsync(streamId))!.Delivery.AuthorizationHeader);

        Assert.Equal(200, (await fixture.CallAsync("PUT", "/streams", TransmitterFixture.ManageToken, PushStream(Header, streamId))).Status);
        Assert.Single(vault.Secrets);
        Assert.Equal(204, (await fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, TransmitterFixture.ManageToken)).Status);
        Assert.Empty(vault.Secrets);
    }

    [Fact]
    public async Task SecretThatCannotBeDeletedDoesNotKeepItsStream()
    {
        Vault vault = new();
        await using TransmitterFixture fixture = new(secrets: vault);
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        vault.FailDelete = true;
        Assert.Equal(204, (await fixture.CallAsync("DELETE", "/streams?stream_id=" + streamId, TransmitterFixture.ManageToken)).Status);
        Assert.Empty(await fixture.Streams.ListAsync());
    }

    [Fact]
    public async Task PlainStoreKeepsTheHeaderWithTheStream()
    {
        await using TransmitterFixture fixture = new();
        string streamId = await fixture.CreatePushStreamAsync(authorization: Header);
        Assert.Equal(Header, (await fixture.Streams.FindAsync(streamId))!.Delivery.AuthorizationHeader);
        SsfSecretContext context = new(TransmitterFixture.Issuer, "receiver", streamId);
        Assert.Equal(Header, await SsfSecretStores.Plain.StoreAsync(context, Header));
        Assert.Equal(Header, await SsfSecretStores.Plain.ResolveAsync(context, Header));
    }

    /// <summary>
    /// Keeps secrets under a reference that says nothing about them.
    /// </summary>
    private sealed class Vault : ISsfSecretStore
    {
        private int _next;

        public Dictionary<string, string> Secrets { get; } = [];

        public List<SsfSecretContext> Stored { get; } = [];

        public bool FailStore { get; set; }

        public bool FailResolve { get; set; }

        public bool FailDelete { get; set; }

        public ValueTask<string> StoreAsync(SsfSecretContext context, string secret, CancellationToken cancellationToken = default)
        {
            if (FailStore)
            {
                throw new IOException("the vault is away and was given " + secret);
            }
            string reference = "ref-" + (++_next);
            Secrets[reference] = secret;
            Stored.Add(context);
            return ValueTask.FromResult(reference);
        }

        public ValueTask<string> ResolveAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            return FailResolve ? throw new IOException("the vault is away, asked for " + reference) : ValueTask.FromResult(Secrets[reference]);
        }

        public ValueTask DeleteAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
        {
            if (FailDelete)
            {
                throw new IOException("the vault is away");
            }
            Secrets.Remove(reference);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingStreamStore : ISsfStreamStore
    {
        private readonly InMemorySsfStreamStore _streams = new();

        public bool FailSave { get; set; }

        public ValueTask<SsfEventStream?> FindAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _streams.FindAsync(streamId, cancellationToken);
        }

        public ValueTask<IReadOnlyList<SsfEventStream>> ListAsync(string? receiver = null, CancellationToken cancellationToken = default)
        {
            return _streams.ListAsync(receiver, cancellationToken);
        }

        public ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
        {
            return FailSave ? throw new IOException("the database is away") : _streams.SaveAsync(stream, cancellationToken);
        }

        public ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
        {
            return _streams.DeleteAsync(streamId, cancellationToken);
        }

        public ValueTask AddSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
        {
            return _streams.AddSubjectAsync(streamId, subject, cancellationToken);
        }

        public ValueTask RemoveSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
        {
            return _streams.RemoveSubjectAsync(streamId, subject, cancellationToken);
        }

        public ValueTask<bool> HasSubjectAsync(string streamId, SsfSubject subject, bool allByDefault, CancellationToken cancellationToken = default)
        {
            return _streams.HasSubjectAsync(streamId, subject, allByDefault, cancellationToken);
        }
    }
}
