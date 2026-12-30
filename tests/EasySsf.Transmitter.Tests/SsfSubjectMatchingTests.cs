using System.Text.Json;

using EasySsf.Core.Caep;
using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Set;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Which streams an event about a subject is for (SSF 1.0, sections 7.1 and 8.1.3).
/// </summary>
public sealed class SsfSubjectMatchingTests
{
    private const string Idp = "https://idp.example";

    private static readonly SsfSubject AliceInSession = SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub(Idp, "alice"), SsfSubjectIdentifiers.Opaque("s-1"));

    private static async Task<int> PublishAsync(SsfTransmitter transmitter, SsfSubject subject)
    {
        return await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, subject);
    }

    private static async Task<(SsfTransmitter Transmitter, string StreamId)> StartAsync(SsfSetSigner signer, string defaultSubjects,
            ISsfSubjectMatcher? matcher = null)
    {
        SsfTransmitter transmitter = new(new SsfTransmitterSettings("https://tx.example") { EventsSupported = ["CaepSessionRevoked"], DefaultSubjects = defaultSubjects },
            signer, new SsfTransmitterParts { SubjectMatcher = matcher ?? SsfSubjectMatchers.Exact });
        return (transmitter, (await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"))).StreamId!);
    }

    private static JsonElement Change(string streamId, SsfSubject subject)
    {
        return SsfJson.Parse("{\"stream_id\":\"" + streamId + "\",\"subject\":" + subject.Raw.GetRawText() + "}");
    }

    [Fact]
    public async Task StreamThatFollowsNothingGetsNothing()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        (SsfTransmitter transmitter, string streamId) = await StartAsync(signer, SsfTransmitterSettings.DefaultSubjectsNone);
        await using SsfTransmitter _ = transmitter;
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
        // removing what was never added adds nothing
        await transmitter.RemoveSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
        // a complex subject that is followed is not followed by half of it
        await transmitter.AddSubjectAsync("receiver", Change(streamId, AliceInSession));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub(Idp, "alice"), SsfSubjectIdentifiers.Opaque("s-2"))));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
    }

    [Fact]
    public async Task StreamThatFollowsAUserOrASessionGetsTheEventsOfAComplexSubjectWithIt()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        (SsfTransmitter transmitter, string streamId) = await StartAsync(signer, SsfTransmitterSettings.DefaultSubjectsNone);
        await using SsfTransmitter _ = transmitter;
        await transmitter.AddSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(1, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "bob")));
        await transmitter.RemoveSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(0, await PublishAsync(transmitter, AliceInSession));
        // a member by itself, whichever member it is, and a complex subject of the member
        await transmitter.AddSubjectAsync("receiver", Change(streamId, SsfSubject.ForOpaque("s-1")));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
        await transmitter.RemoveSubjectAsync("receiver", Change(streamId, SsfSubject.ForOpaque("s-1")));
        await transmitter.AddSubjectAsync("receiver", Change(streamId, SsfSubject.ForUserAndSession(null, SsfSubjectIdentifiers.Opaque("s-1"))));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
    }

    [Fact]
    public async Task StreamThatGetsEverythingLeavesOutWhatItsReceiverRemoved()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        (SsfTransmitter transmitter, string streamId) = await StartAsync(signer, SsfTransmitterSettings.DefaultSubjectsAll);
        await using SsfTransmitter _ = transmitter;
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
        await transmitter.RemoveSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(0, await PublishAsync(transmitter, AliceInSession));
        Assert.Equal(1, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "bob")));
        await transmitter.AddSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
        // gone with the stream
        await transmitter.RemoveSubjectAsync("receiver", Change(streamId, SsfSubject.ForIssSub(Idp, "alice")));
        await transmitter.DeleteStreamAsync("receiver", streamId);
        await transmitter.CreateStreamAsync("receiver", SsfJson.Parse("{}"));
        Assert.Equal(1, await PublishAsync(transmitter, AliceInSession));
    }

    [Fact]
    public async Task ApplicationSaysWhatElseStandsForASubject()
    {
        using SsfSetSigner signer = SsfSetSigner.Generate();
        (SsfTransmitter transmitter, string streamId) = await StartAsync(signer, SsfTransmitterSettings.DefaultSubjectsNone, SsfSubjectMatchers.UriOrigin);
        await using SsfTransmitter _ = transmitter;
        static SsfSubject Workload(string uri) => SsfSubject.From(SsfSubjectIdentifiers.Uri(uri));
        // the trust domain for its workloads
        await transmitter.AddSubjectAsync("receiver", Change(streamId, Workload("wimse://trust.example.com")));
        Assert.Equal(1, await PublishAsync(transmitter, Workload("wimse://trust.example.com/workload/payment")));
        Assert.Equal(0, await PublishAsync(transmitter, Workload("wimse://other.example.com/workload/payment")));
        Assert.Equal(0, await PublishAsync(transmitter, SsfSubject.ForIssSub(Idp, "alice")));
    }

    [Fact]
    public void UriOriginStandsForWhatIsUnderIt()
    {
        static string[] StandingFor(SsfSubject subject)
        {
            return [.. SsfSubjectMatchers.UriOrigin.StandingFor(subject).Select(one => one.Identifier!.Claims.GetProperty("uri").GetString()!)];
        }
        Assert.Equal(["wimse://trust.example.com", "wimse://trust.example.com/"],
            StandingFor(SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://trust.example.com/workload/payment"))));
        // an origin itself, a URI without an authority, another format, a member of a complex subject
        foreach (SsfSubject none in new[]
        {
            SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://trust.example.com")), SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://trust.example.com/")),
            SsfSubject.From(SsfSubjectIdentifiers.Uri("urn:example:workload")), SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse:///workload")),
            SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://trust.example.com?x=/y")), SsfSubject.ForIssSub(Idp, "alice"),
            SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.Uri("wimse://trust.example.com/workload"), null),
        })
        {
            Assert.Empty(StandingFor(none));
        }
        Assert.Empty(SsfSubjectMatchers.Exact.StandingFor(SsfSubject.ForIssSub(Idp, "alice")));
        Assert.Equal(2, SsfSubjectMatchers.AnyOf([SsfSubjectMatchers.Exact, SsfSubjectMatchers.UriOrigin])
            .StandingFor(SsfSubject.From(SsfSubjectIdentifiers.Uri("wimse://trust.example.com/w"))).Count);
    }

    [Fact]
    public void SubjectIsMatchedWithItselfItsMembersAndEveryComplexSubjectOfThem()
    {
        Assert.Equal([SsfSubject.ForIssSub(Idp, "alice")], SsfSubjects.Matching(SsfSubject.ForIssSub(Idp, "alice")));
        string[] matching = [.. SsfSubjects.Matching(AliceInSession).Select(subject => SsfSubjects.Canonical(subject.Raw))];
        string user = "{\"format\":\"iss_sub\",\"iss\":\"https://idp.example\",\"sub\":\"alice\"}";
        string session = "{\"format\":\"opaque\",\"id\":\"s-1\"}";
        Assert.Equal(new[]
        {
            "{\"format\":\"complex\",\"session\":" + session + ",\"user\":" + user + "}",
            user, "{\"format\":\"complex\",\"user\":" + user + "}",
            session, "{\"format\":\"complex\",\"session\":" + session + "}",
        }.Order(), matching.Distinct().Order());
        // the same subject in whatever order its members come
        Assert.Equal(SsfSubjects.Canonical(SsfJson.Parse("{\"sub\":\"alice\",\"iss\":\"https://idp.example\",\"format\":\"iss_sub\"}")), user);
    }
}
