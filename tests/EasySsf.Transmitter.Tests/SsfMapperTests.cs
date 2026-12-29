using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// How a receiver knows a subject, and what an event says for it.
/// </summary>
public sealed class SsfMapperTests : IDisposable
{
    private static readonly SsfSubject Alice = SsfSubject.ForIssSub("https://idp.example", "alice");

    private readonly SsfSetSigner _signer = SsfSetSigner.Generate();

    public void Dispose()
    {
        _signer.Dispose();
    }

    /// <summary>
    /// A pairwise identifier (OpenID Connect Core 1.0, section 8.1): another one for every client.
    /// </summary>
    private static string Pairwise(string? clientId, string subject)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientId + "|" + subject)))[..16];
    }

    private static readonly ISsfSubjectMapper PairwiseSubjects = SsfMappers.Subjects(
        (context, subject) => (subject.Subject == "hidden") ? null
            : SsfSubjectIdentifiers.IssSub("https://idp.example", Pairwise(context.ClientId ?? context.Receiver, subject.Subject!)),
        (context, sent) =>
        {
            // back to the subject of the application: the receiver names the identifier it knows
            string? known = sent["sub"]?.GetValue<string>();
            foreach (string user in new[] { "alice", "bob" })
            {
                if (Pairwise(context.ClientId ?? context.Receiver, user) == known)
                {
                    return SsfSubjectIdentifiers.IssSub("https://idp.example", user);
                }
            }
            return null;
        });

    private SsfTransmitter Transmitter(SsfTransmitterParts parts, string defaultSubjects = SsfTransmitterSettings.DefaultSubjectsAll)
    {
        return new SsfTransmitter(new SsfTransmitterSettings("https://tx.example")
        {
            EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"],
            DefaultSubjects = defaultSubjects,
        }, _signer, parts);
    }

    private static async Task<JsonObject> OnlyClaimsAsync(SsfTransmitter transmitter, string streamId)
    {
        IReadOnlyList<SsfOutboxEntry> entries = await transmitter.Outbox.ListAsync();
        return TransmitterFixture.Claims(Assert.Single(entries, entry => entry.StreamId == streamId).Set);
    }

    [Fact]
    public async Task ReceiverThatIsNotToHearAboutASubjectGetsNoSet()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { SubjectMapper = PairwiseSubjects });
        await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"));
        Assert.Equal(0, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, SsfSubject.ForIssSub("https://idp.example", "hidden")));
        Assert.Empty(await transmitter.Outbox.ListAsync());
        // and neither one an event mapper keeps the event from
        await using SsfTransmitter filtered = Transmitter(new SsfTransmitterParts
        {
            EventMapper = SsfMappers.Events((context, payload) => (context.Receiver == "partner") ? null : payload),
        });
        await filtered.CreateStreamAsync("partner", SsfJson.Parse("{}"));
        string own = (await filtered.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!;
        Assert.Equal(1, await filtered.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        Assert.Equal(own, Assert.Single(await filtered.Outbox.ListAsync()).StreamId);
    }

    [Fact]
    public async Task SubjectAReceiverNamesThatIsNoneOfItsOwnIsAnsweredWith404()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { SubjectMapper = PairwiseSubjects }, SsfTransmitterSettings.DefaultSubjectsNone);
        string streamId = (await transmitter.CreateStreamAsync("receiver", "client-a", SsfJson.Parse("{}"))).StreamId!;
        // the identifier another client has for alice
        string body = "{\"stream_id\":\"" + streamId + "\",\"subject\":{\"format\":\"iss_sub\",\"iss\":\"https://idp.example\",\"sub\":\"" + Pairwise("client-b", "alice") + "\"}}";
        SsfTransmitterException ex = await Assert.ThrowsAsync<SsfTransmitterException>(() => transmitter.AddSubjectAsync("receiver", SsfJson.Parse(body)));
        Assert.Equal(404, ex.Status);
        Assert.Equal(0, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
    }

    [Fact]
    public async Task EveryReceiverGetsTheIdentifierItHasForASubjectAndNamesSubjectsByIt()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts { SubjectMapper = PairwiseSubjects }, SsfTransmitterSettings.DefaultSubjectsNone);
        string a = (await transmitter.CreateStreamAsync("receiver-a", "client-a", SsfJson.Parse("{}"))).StreamId!;
        string b = (await transmitter.CreateStreamAsync("receiver-b", "client-b", SsfJson.Parse("{}"))).StreamId!;
        // each adds alice by the identifier it knows her by
        foreach ((string receiver, string client, string streamId) in new[] { ("receiver-a", "client-a", a), ("receiver-b", "client-b", b) })
        {
            await transmitter.AddSubjectAsync(receiver, SsfJson.Parse("{\"stream_id\":\"" + streamId
                + "\",\"subject\":{\"format\":\"iss_sub\",\"iss\":\"https://idp.example\",\"sub\":\"" + Pairwise(client, "alice") + "\"}}"));
        }
        // the application publishes about alice as it knows her
        Assert.Equal(2, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, Alice));
        string subjectOfA = (await OnlyClaimsAsync(transmitter, a))["sub_id"]!["sub"]!.GetValue<string>();
        string subjectOfB = (await OnlyClaimsAsync(transmitter, b))["sub_id"]!["sub"]!.GetValue<string>();
        Assert.Equal(Pairwise("client-a", "alice"), subjectOfA);
        Assert.Equal(Pairwise("client-b", "alice"), subjectOfB);
        // two receivers cannot tell that they hear about the same user
        Assert.NotEqual(subjectOfA, subjectOfB);
        Assert.Equal(0, await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, SsfSubject.ForIssSub("https://idp.example", "bob")));
    }

    [Fact]
    public async Task SubjectInsideAPayloadIsMappedAsTheSubjectOfTheSetAndMappersAreChained()
    {
        ISsfEventMapper actor = SsfMappers.Events((context, payload) =>
        {
            if (payload["actor"] is JsonObject named)
            {
                payload["actor"] = context.ToReceiver(SsfSubject.From(named));
            }
            return payload;
        });
        ISsfEventMapper withoutInternals = SsfMappers.Events((context, payload) =>
        {
            Assert.Equal(SsfEventTypes.CaepCredentialChange, context.EventType);
            Assert.Equal("alice", context.Subject!.Subject);
            payload.Remove("internal_ticket");
            return payload;
        });
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts
        {
            SubjectMapper = PairwiseSubjects,
            EventMapper = actor.AndThen(withoutInternals),
        });
        string streamId = (await transmitter.CreateStreamAsync("receiver", "client-a", SsfJson.Parse("{}"))).StreamId!;
        ISsfEvent published = SsfCaepEvent.Of("CaepCredentialChange", SsfJson.Parse(
            "{\"change_type\":\"update\",\"internal_ticket\":\"T-1\",\"actor\":{\"format\":\"iss_sub\",\"iss\":\"https://idp.example\",\"sub\":\"bob\"}}"))!;
        Assert.Equal(1, await transmitter.PublishAsync(published, Alice));

        JsonObject claims = await OnlyClaimsAsync(transmitter, streamId);
        JsonNode payload = claims["events"]![SsfEventTypes.CaepCredentialChange]!;
        Assert.Equal(Pairwise("client-a", "alice"), claims["sub_id"]!["sub"]!.GetValue<string>());
        Assert.Equal(Pairwise("client-a", "bob"), payload["actor"]!["sub"]!.GetValue<string>());
        Assert.Equal("update", payload["change_type"]!.GetValue<string>());
        Assert.Null(payload["internal_ticket"]);
        // what the application published is not changed by it
        Assert.Equal("T-1", published.Payload.GetProperty("internal_ticket").GetString());
    }

    [Fact]
    public async Task EventsAboutTheStreamAreNotMapped()
    {
        await using SsfTransmitter transmitter = Transmitter(new SsfTransmitterParts
        {
            SubjectMapper = SsfMappers.Subjects((_, _) => null),
            EventMapper = SsfMappers.Events((_, _) => null),
        });
        string streamId = (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!;
        await transmitter.VerifyAsync("receiver", SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"state\":\"s\"}"));
        JsonObject claims = await OnlyClaimsAsync(transmitter, streamId);
        Assert.Equal(streamId, claims["sub_id"]!["id"]!.GetValue<string>());
        Assert.Equal("s", claims["events"]![SsfEventTypes.SsfStreamVerification]!["state"]!.GetValue<string>());
    }
}
