using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Who may operate a transmitter: what the application does with the streams and the outbox asks
/// an authorizer first, what a receiver and the transmitter itself do does not.
/// </summary>
public sealed class SsfTransmitterAuthorizerTests : IAsyncLifetime
{
    private const string Issuer = "https://tx.example/tenants/acme";

    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    private readonly Asked _authorizer = new();

    private readonly SsfTransmitter _transmitter;

    private string _streamId = "";

    public SsfTransmitterAuthorizerTests()
    {
        _transmitter = new SsfTransmitter(new SsfTransmitterSettings(Issuer) { EventsSupported = ["CaepSessionRevoked"] }, _signer,
            new SsfTransmitterParts { Authorizer = _authorizer });
    }

    public async Task InitializeAsync()
    {
        _streamId = (await _transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}"))).StreamId!;
    }

    public async Task DisposeAsync()
    {
        await _transmitter.DisposeAsync();
        _signer.Dispose();
    }

    /// <summary>
    /// Notes what it is asked, and refuses what a test names.
    /// </summary>
    private sealed class Asked : ISsfTransmitterAuthorizer
    {
        public List<string> Operations { get; } = [];

        public List<SsfAuthorizationContext> Contexts { get; } = [];

        public HashSet<SsfTransmitterOperation> Refused { get; } = [];

        public ValueTask AuthorizeAsync(SsfTransmitterOperation operation, SsfAuthorizationContext context, CancellationToken cancellationToken = default)
        {
            Operations.Add(operation.Value());
            Contexts.Add(context);
            if (Refused.Contains(operation))
            {
                throw new SsfAccessDeniedException("not for you: " + operation.Value());
            }
            return ValueTask.CompletedTask;
        }
    }

    // ---- what is refused

    /// <summary>
    /// An operation the authorizer refuses is not done, and returns nothing: whoever may not look
    /// does not learn whether a stream or an entry is there.
    /// </summary>
    [Fact]
    public async Task OperationThatIsRefusedIsNotDoneAndAnswersNothing()
    {
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        SsfOutboxEntry entry = Assert.Single(await _transmitter.Outbox.ListAsync(), queued => !queued.AboutStream);
        foreach (SsfTransmitterOperation operation in Enum.GetValues<SsfTransmitterOperation>())
        {
            _authorizer.Refused.Add(operation);
        }
        SsfStreamAdministration streams = _transmitter.StreamAdministration;
        SsfOutboxAdministration outbox = _transmitter.OutboxAdministration;

        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await streams.GetStreamsAsync());
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await streams.FindStreamAsync(_streamId));
        // a stream that is not there is refused the same way
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await streams.FindStreamAsync("no-such-stream"));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => streams.DeleteStreamAsync("no-such-stream"));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => streams.UpdateStatusAsync(_streamId, SsfStreamState.Disabled));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => streams.DeleteStreamAsync(_streamId));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => streams.SendVerificationAsync(_streamId));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => streams.ExpireInactiveStreamsAsync());
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.CountsAsync());
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.DeadLettersAsync(10));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.EntryAsync(_streamId, entry.Jti));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.EntryAsync(_streamId, "no-such-jti"));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.RetryAsync(_streamId, entry.Jti));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await outbox.DeleteAsync(_streamId, entry.Jti));

        // nothing happened
        _authorizer.Refused.Clear();
        EasySsf.Transmitter.Stream.SsfEventStream stream = (await streams.FindStreamAsync(_streamId))!;
        Assert.Equal(SsfStreamState.Enabled, stream.Status);
        Assert.Equal(SsfOutboxStatus.Pending, (await outbox.EntryAsync(_streamId, entry.Jti))!.Status);
        Assert.DoesNotContain(await _transmitter.Outbox.ListAsync(), queued => queued.EventType == SsfEventTypes.SsfStreamVerification);
    }

    // ---- what is asked, and what is not

    [Fact]
    public async Task EveryOperationOfTheApplicationIsAskedWithWhatItIsDoneTo()
    {
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        SsfOutboxEntry entry = Assert.Single(await _transmitter.Outbox.ListAsync(), queued => !queued.AboutStream);
        SsfStreamAdministration streams = _transmitter.StreamAdministration;
        SsfOutboxAdministration outbox = _transmitter.OutboxAdministration;
        _authorizer.Operations.Clear();
        _authorizer.Contexts.Clear();

        await streams.GetStreamsAsync();
        await streams.FindStreamAsync(_streamId);
        await streams.SendVerificationAsync(_streamId);
        await streams.UpdateStatusAsync(_streamId, SsfStreamState.Paused);
        await streams.ExpireInactiveStreamsAsync();
        await outbox.CountsAsync();
        await outbox.DeadLettersAsync(10);
        await outbox.EntryAsync(_streamId, entry.Jti);
        await outbox.RetryAsync(_streamId, entry.Jti);
        await outbox.DeleteAsync(_streamId, entry.Jti);
        await streams.DeleteStreamAsync(_streamId);

        Assert.Equal(
        [
            "stream:read", "stream:read", "stream:verify", "stream:status", "stream:expire", "outbox:read", "outbox:read", "outbox:read", "outbox:retry",
            "outbox:delete", "stream:delete",
        ], _authorizer.Operations);
        Assert.All(_authorizer.Contexts, context => Assert.Equal(Issuer, context.Issuer));
        // all streams: no receiver and no stream; one stream: both
        Assert.Equal(new SsfAuthorizationContext(Issuer), _authorizer.Contexts[0]);
        Assert.Equal(new SsfAuthorizationContext(Issuer, "receiver", _streamId), _authorizer.Contexts[1]);
        Assert.Equal(new SsfAuthorizationContext(Issuer, "receiver", _streamId), _authorizer.Contexts[^1]);
        // the outbox as a whole, and an entry by the stream it is of and the receiver of that
        Assert.Equal(new SsfAuthorizationContext(Issuer), _authorizer.Contexts[5]);
        Assert.Equal(new SsfAuthorizationContext(Issuer, "receiver", _streamId), _authorizer.Contexts[7]);
        Assert.Equal(new SsfAuthorizationContext(Issuer, "receiver", _streamId), _authorizer.Contexts[9]);
    }

    /// <summary>
    /// What a receiver does with its own stream is decided by its authenticator, and publishing
    /// and what the transmitter does by itself is nobody's to allow.
    /// </summary>
    [Fact]
    public async Task ReceiverAndTransmitterItselfAreNotAsked()
    {
        foreach (SsfTransmitterOperation operation in Enum.GetValues<SsfTransmitterOperation>())
        {
            _authorizer.Refused.Add(operation);
        }
        await _transmitter.GetStreamsAsync("receiver");
        await _transmitter.GetStatusAsync("receiver", _streamId);
        await _transmitter.VerifyAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + _streamId + "\"}"));
        await _transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice);
        await _transmitter.PollAsync("receiver", _streamId, SsfJson.Parse("{\"returnImmediately\":true}"));
        await _transmitter.DeliverDueAsync();
        await _transmitter.DeleteStreamAsync("receiver", _streamId);
        Assert.Empty(_authorizer.Operations);
    }

    /// <summary>
    /// Code of the application that runs without a caller says so, and is not asked: for what it
    /// does and what it awaits, and no longer once it has returned.
    /// </summary>
    [Fact]
    public async Task ApplicationItselfIsNotAskedWhileItSaysSoAndIsAskedAgainAfterwards()
    {
        _authorizer.Refused.Add(SsfTransmitterOperation.StreamRead);
        _authorizer.Refused.Add(SsfTransmitterOperation.StreamStatus);

        IReadOnlyList<EasySsf.Transmitter.Stream.SsfEventStream> streams = await SsfTransmitterAuthorizers.AsSystemAsync(async () =>
        {
            await Task.Yield();
            // nested, as a job that calls another
            await SsfTransmitterAuthorizers.AsSystemAsync(() => _transmitter.StreamAdministration.UpdateStatusAsync(_streamId, SsfStreamState.Paused));
            return await _transmitter.StreamAdministration.GetStreamsAsync();
        });
        Assert.Equal(SsfStreamState.Paused, Assert.Single(streams).Status);
        Assert.Empty(_authorizer.Operations);

        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await _transmitter.StreamAdministration.GetStreamsAsync());
        // and not for a call that runs next to it
        Task<IReadOnlyList<EasySsf.Transmitter.Stream.SsfEventStream>> other = Task.Run(async () => await _transmitter.StreamAdministration.GetStreamsAsync());
        await SsfTransmitterAuthorizers.AsSystemAsync(() => Task.Delay(20));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(() => other);
        // what the action throws is the caller's, and it runs as the application no longer
        await Assert.ThrowsAsync<InvalidOperationException>(() => SsfTransmitterAuthorizers.AsSystemAsync(() => throw new InvalidOperationException("no")));
        await Assert.ThrowsAsync<SsfAccessDeniedException>(async () => await _transmitter.StreamAdministration.GetStreamsAsync());
    }

    [Fact]
    public async Task EverythingIsAllowedWhereNobodyIsAsked()
    {
        await using SsfTransmitter open = new(new SsfTransmitterSettings(Issuer), _signer, new SsfTransmitterParts());
        Assert.Empty(await open.StreamAdministration.GetStreamsAsync());
        Assert.Empty(await open.OutboxAdministration.CountsAsync());
        Assert.Empty(await new SsfOutboxAdministration(new InMemorySsfOutboxStore()).DeadLettersAsync(1));
        await SsfTransmitterAuthorizers.AllowAll.CheckAsync(SsfTransmitterOperation.OutboxDelete, new SsfAuthorizationContext(Issuer));
    }

    [Fact]
    public void OperationIsAnActionOnAKindOfThing()
    {
        Assert.Equal(
        [
            "stream:read", "stream:status", "stream:delete", "stream:verify", "stream:expire", "outbox:read", "outbox:retry", "outbox:delete",
        ], Enum.GetValues<SsfTransmitterOperation>().Select(operation => operation.Value()));
        Assert.Equal(("outbox", "retry", false), (SsfTransmitterOperation.OutboxRetry.Resource(), SsfTransmitterOperation.OutboxRetry.Action(), SsfTransmitterOperation.OutboxRetry.IsRead()));
        Assert.True(SsfTransmitterOperation.StreamRead.IsRead());
        Assert.True(SsfTransmitterOperation.OutboxRead.IsRead());
    }
}
