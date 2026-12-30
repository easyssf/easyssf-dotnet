using EasySsf.Core.Event;
using EasySsf.Core.Support;
using EasySsf.Receiver.Set;

namespace EasySsf.Receiver.Tests.Set;

public class InMemorySsfJtiDedupStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-05T10:00:00Z");

    private readonly TestClock _clock = new(Now);

    private readonly InMemorySsfJtiDedupStore _store;

    public InMemorySsfJtiDedupStoreTests()
    {
        _store = new InMemorySsfJtiDedupStore(10, timeProvider: _clock);
    }

    [Fact]
    public async Task ClaimInProgressProcessedForget()
    {
        SsfJtiClaim claim = await _store.ClaimAsync(Set("jti-1"));
        Assert.True(claim.IsNew);
        Assert.Equal(SsfJtiClaim.InProgress, await _store.ClaimAsync(Set("jti-1")));
        await _store.ProcessedAsync(Set("jti-1"), claim);
        Assert.Equal(SsfJtiClaim.Processed, await _store.ClaimAsync(Set("jti-1")));
        // a processed SET is not forgotten, the claim is over
        await _store.ForgetAsync(Set("jti-1"), claim);
        Assert.Equal(SsfJtiClaim.Processed, await _store.ClaimAsync(Set("jti-1")));
        SsfJtiClaim second = await _store.ClaimAsync(Set("jti-2"));
        await _store.ForgetAsync(Set("jti-2"), second);
        Assert.Equal(SsfJtiClaimState.New, (await _store.ClaimAsync(Set("jti-2"))).State);
        // a jti is only unique per issuer
        Assert.Equal(SsfJtiClaimState.New, (await _store.ClaimAsync(Set("https://other.example", "jti-1"))).State);
        Assert.Equal(3, _store.Count);
    }

    [Fact]
    public async Task RenewedClaimOutlivesTheLease()
    {
        InMemorySsfJtiDedupStore store = new(10, TimeSpan.FromSeconds(30), _clock);
        SsfJtiClaim claim = await store.ClaimAsync(Set("jti-1"));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(claim, await store.RenewAsync(Set("jti-1"), claim));
        // 40 seconds after the claim, 20 after the renewal: still held
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        // 30 seconds after the renewal: abandoned
        _clock.Advance(TimeSpan.FromSeconds(10));
        SsfJtiClaim taker = await store.ClaimAsync(Set("jti-1"));
        Assert.True(taker.IsNew);
        // the late holder can neither renew nor complete the claim taken over from it
        Assert.Null(await store.RenewAsync(Set("jti-1"), claim));
        await store.ProcessedAsync(Set("jti-1"), claim);
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        await store.ProcessedAsync(Set("jti-1"), taker);
        Assert.Null(await store.RenewAsync(Set("jti-1"), taker));
    }

    [Fact]
    public async Task AbandonedClaimIsTakenOverAfterTheLease()
    {
        InMemorySsfJtiDedupStore store = new(10, TimeSpan.FromSeconds(30), _clock);
        SsfJtiClaim first = await store.ClaimAsync(Set("jti-1"));
        Assert.True(first.IsNew);
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        _clock.Advance(TimeSpan.FromSeconds(1));
        SsfJtiClaim second = await store.ClaimAsync(Set("jti-1"));
        Assert.True(second.IsNew);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        // processed rows do not expire with the lease
        await store.ProcessedAsync(Set("jti-1"), second);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(SsfJtiClaim.Processed, await store.ClaimAsync(Set("jti-1")));
    }

    [Fact]
    public async Task LateHolderCanNeitherCompleteNorForgetTheClaimTakenOverFromIt()
    {
        InMemorySsfJtiDedupStore store = new(10, TimeSpan.FromSeconds(30), _clock);
        SsfJtiClaim late = await store.ClaimAsync(Set("jti-1"));
        _clock.Advance(TimeSpan.FromSeconds(30));
        SsfJtiClaim current = await store.ClaimAsync(Set("jti-1"));
        Assert.True(current.IsNew);
        // the late holder's handlers succeed: the SET still belongs to the current holder
        await store.ProcessedAsync(Set("jti-1"), late);
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        // the late holder's handlers fail: the current claim stays
        await store.ForgetAsync(Set("jti-1"), late);
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-1")));
        await store.ProcessedAsync(Set("jti-1"), current);
        Assert.Equal(SsfJtiClaim.Processed, await store.ClaimAsync(Set("jti-1")));
    }

    [Fact]
    public async Task SuccessOfAnEvictedClaimIsRecorded()
    {
        InMemorySsfJtiDedupStore small = new(1);
        SsfJtiClaim claim = await small.ClaimAsync(Set("jti-1"));
        await small.ClaimAsync(Set("jti-2"));
        Assert.Equal(1, small.Count);
        await small.ProcessedAsync(Set("jti-1"), claim);
        Assert.Equal(SsfJtiClaim.Processed, await small.ClaimAsync(Set("jti-1")));
    }

    [Fact]
    public async Task EvictsOldestEntryWhenFull()
    {
        InMemorySsfJtiDedupStore store = new(2);
        Assert.True((await store.ClaimAsync(Set("jti-1"))).IsNew);
        Assert.True((await store.ClaimAsync(Set("jti-2"))).IsNew);
        Assert.True((await store.ClaimAsync(Set("jti-3"))).IsNew);
        Assert.Equal(2, store.Count);
        Assert.Equal(SsfJtiClaim.InProgress, await store.ClaimAsync(Set("jti-3")));
        Assert.True((await store.ClaimAsync(Set("jti-1"))).IsNew);
    }

    [Fact]
    public void RejectsNonPositiveLease()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemorySsfJtiDedupStore(10, TimeSpan.Zero));
        Assert.Equal(InMemorySsfJtiDedupStore.DefaultLease, new InMemorySsfJtiDedupStore(0).Lease);
    }

    /// <summary>
    /// The issuer and the jti joined with "::" are the same text for these two SETs, which are of
    /// two transmitters: neither is a duplicate of the other.
    /// </summary>
    [Fact]
    public async Task TellsSetsApartWhoseIssuerAndJtiJoinToTheSameText()
    {
        InMemorySsfJtiDedupStore store = new(10);
        SsfEventToken first = Set("https://a", "b::c");
        SsfEventToken second = Set("https://a::b", "c");
        Assert.Equal(first.IdempotencyKey, second.IdempotencyKey);
        SsfJtiClaim claim = await store.ClaimAsync(first);
        await store.ProcessedAsync(first, claim);

        Assert.True((await store.ClaimAsync(second)).IsNew);
        Assert.Equal(SsfJtiClaimState.Processed, (await store.ClaimAsync(first)).State);
        Assert.Equal(2, store.Count);
    }

    private static SsfEventToken Set(string jti)
    {
        return Set("https://idp.example", jti);
    }

    private static SsfEventToken Set(string issuer, string jti)
    {
        return new SsfEventToken(jti, issuer, Now, null, [], null, null, SsfJson.EmptyObject);
    }

    /// <summary>
    /// A store that is full forgets its oldest SET for every new one. That takes the same time
    /// however much the store remembers: a store that moved everything it has for each of them
    /// would spend a hundred times as long on the large store here, seconds, and all of its time
    /// once a receiver is busy. Measured against a small store in the same run, as the time
    /// itself says little on a machine that is busy with other tests.
    /// </summary>
    [Fact]
    public async Task FullStoreForgetsItsOldestSetWithoutLookingAtTheOthers()
    {
        const int sets = 200_000;
        await FillAsync(new InMemorySsfJtiDedupStore(500), 20_000);
        InMemorySsfJtiDedupStore large = new(50_000);
        TimeSpan ofTheSmall = await FillAsync(new InMemorySsfJtiDedupStore(500), sets);
        TimeSpan ofTheLarge = await FillAsync(large, sets);

        Assert.True(ofTheLarge < (ofTheSmall * 20) + TimeSpan.FromSeconds(1), "took " + ofTheLarge + " with 50000 SETs remembered, " + ofTheSmall + " with 500");
        Assert.InRange(large.Count, 1, 50_000);
    }

    private static async Task<TimeSpan> FillAsync(InMemorySsfJtiDedupStore store, int sets)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < sets; i++)
        {
            EasySsf.Core.Event.SsfEventToken set = new("jti-" + i, "https://tx.example", DateTimeOffset.UnixEpoch, null, [], null, null,
                EasySsf.Core.Support.SsfJson.EmptyObject);
            SsfJtiClaim claim = await store.ClaimAsync(set);
            if (i % 4 != 0)
            {
                await store.ProcessedAsync(set, claim);
            }
            else
            {
                // from the middle of what is remembered, not from its end
                await store.ForgetAsync(set, claim);
            }
        }
        return watch.Elapsed;
    }
}
