using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// Which URLs a transmitter is willing to call: the push endpoint of a stream is chosen by its
/// receiver, and the transmitter calls it from where it runs.
/// </summary>
public sealed class SsfUrlPatternsTests
{
    private static readonly string[] Patterns = ["https://receiver.example/ssf/*", "https://exact.example/ssf/push?tenant=a"];

    private static bool Matches(string url, params string[] patterns)
    {
        return SsfUrlPatterns.Matches((patterns.Length > 0) ? patterns : Patterns, new Uri(url));
    }

    // ---- what is refused

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("receiver.example/ssf/*")]
    // a pattern says where: scheme, host and a path
    [InlineData("https://receiver.example")]
    [InlineData("https://receiver.example*")]
    // no wildcard for a part of a host, or in the middle
    [InlineData("https://*.example/ssf/*")]
    [InlineData("https://receiver.example/*/push")]
    [InlineData("https://user@receiver.example/ssf/*")]
    [InlineData("https://receiver.example/ssf/#fragment")]
    [InlineData("*")]
    [InlineData("://*")]
    // a prefix is the path a URL begins with, which has no query
    [InlineData("https://receiver.example/push?tenant=*")]
    [InlineData("https://receiver.example/push?*")]
    // a pattern no push endpoint fits: its path is one no URL may have
    [InlineData("https://receiver.example/ssf/.")]
    [InlineData("https://receiver.example/ssf/..")]
    [InlineData("https://receiver.example/ssf/../*")]
    [InlineData("https://receiver.example/ssf/a%5Cb")]
    [InlineData("https://receiver.example/ssf/a%5cb*")]
    [InlineData("https://receiver.example/ssf/a\\b*")]
    [InlineData("https://receiver.example/ssf/%2e%2e/*")]
    public void WhatIsNoPatternIsRefused(string pattern)
    {
        Assert.Throws<ArgumentException>(() => SsfUrlPatterns.Validate([pattern]));
        // where patterns are set as well
        Assert.Throws<ArgumentException>(() => new SsfTransmitterSettings("https://tx.example") { InsecurePushEndpointPatterns = [pattern] });
        Assert.Throws<ArgumentException>(() => new SsfReceiverRegistration("receiver") { PushEndpointPatterns = [pattern] });
    }

    [Theory]
    // the host of the pattern, and no other that begins or ends like it
    [InlineData("https://receiver.example.attacker.example/ssf/push")]
    [InlineData("https://attacker.example/ssf/push")]
    [InlineData("https://receiver.example@attacker.example/ssf/push")]
    [InlineData("https://user:secret@receiver.example/ssf/push")]
    // scheme and port are the ones of the pattern
    [InlineData("http://receiver.example/ssf/push")]
    [InlineData("https://receiver.example:8443/ssf/push")]
    [InlineData("https://receiver.example/other/push")]
    [InlineData("https://receiver.example/ssf")]
    [InlineData("https://receiver.example/ssf/push#fragment")]
    // a path that names another place than it looks like (RFC 3986, section 5.2.4)
    [InlineData("https://receiver.example/ssf/../admin")]
    [InlineData("https://receiver.example/ssf/x/..")]
    [InlineData("https://receiver.example/ssf/./push")]
    [InlineData("https://receiver.example/ssf/push/.")]
    [InlineData("https://receiver.example/ssf/%2e%2e/admin")]
    [InlineData("https://receiver.example/ssf/%2E%2E/admin")]
    [InlineData("https://receiver.example/ssf/..\\admin")]
    [InlineData("https://receiver.example/ssf/..%5cadmin")]
    [InlineData("https://receiver.example/ssf/..%5Cadmin")]
    // exactly the URL of a pattern without a star, its query included
    [InlineData("https://exact.example/ssf/push")]
    [InlineData("https://exact.example/ssf/push?tenant=b")]
    [InlineData("https://exact.example/ssf/push/more?tenant=a")]
    public void UrlThatFitsNoPatternOrNamesAnotherPlaceIsNotCalled(string url)
    {
        Assert.False(Matches(url));
    }

    [Fact]
    public void PatternThatEndsWithADotBeforeItsStarStandsForNamesThatBeginWithOne()
    {
        string[] wellKnown = ["https://receiver.example/.*"];
        SsfUrlPatterns.Validate(wellKnown);
        Assert.True(SsfUrlPatterns.Matches(wellKnown, new Uri("https://receiver.example/.well-known/push")));
        // and still for no path that names another place
        Assert.False(SsfUrlPatterns.Matches(wellKnown, new Uri("https://receiver.example/./push")));
        Assert.False(SsfUrlPatterns.Matches(wellKnown, new Uri("https://receiver.example/../push")));
        Assert.False(SsfUrlPatterns.Matches(wellKnown, new Uri("https://receiver.example/.")));
    }

    [Fact]
    public void QueryOfAUrlIsWhateverItIsUnderAPrefixAndPartOfAUrlThatIsNamedExactly()
    {
        string[] patterns = ["https://receiver.example/ssf/*", "https://receiver.example/exact?tenant=a"];
        SsfUrlPatterns.Validate(patterns);
        Assert.True(SsfUrlPatterns.Matches(patterns, new Uri("https://receiver.example/ssf/push?tenant=b")));
        Assert.True(SsfUrlPatterns.Matches(patterns, new Uri("https://receiver.example/exact?tenant=a")));
        Assert.False(SsfUrlPatterns.Matches(patterns, new Uri("https://receiver.example/exact?tenant=b")));
        Assert.False(SsfUrlPatterns.Matches(patterns, new Uri("https://receiver.example/exact")));
    }

    [Fact]
    public void NoPatternsFitNothing()
    {
        Assert.False(SsfUrlPatterns.Matches([], new Uri("https://receiver.example/ssf/push")));
    }

    // ---- what is called

    [Theory]
    [InlineData("https://receiver.example/ssf/push")]
    [InlineData("https://receiver.example/ssf/")]
    [InlineData("https://receiver.example/ssf/a/b?x=1")]
    [InlineData("https://RECEIVER.example:443/ssf/push")]
    [InlineData("https://exact.example/ssf/push?tenant=a")]
    public void UrlThatFitsAPatternIsCalled(string url)
    {
        Assert.True(Matches(url));
    }

    [Fact]
    public void EveryUrlOfASchemeIsForDevelopment()
    {
        Assert.True(Matches("http://anywhere.example:8080/push", "http://*"));
        Assert.True(Matches("HTTP://anywhere.example/push", "http://*"));
        Assert.False(Matches("https://anywhere.example/push", "http://*"));
        // also then: nothing that names another place
        Assert.False(Matches("http://anywhere.example/a/../b", "http://*"));
        Assert.False(Matches("http://user@anywhere.example/push", "http://*"));
        SsfUrlPatterns.Validate(["http://*", "https://receiver.example/ssf/*", "https://receiver.example/ssf/push"]);
    }

    /// <summary>
    /// Where the transmitter pushes for a receiver: a path that leaves the place that was agreed is
    /// refused when the stream asks for it.
    /// </summary>
    [Fact]
    public async Task StreamIsNotPushedToAPathThatLeavesWhatWasAgreedWithItsReceiver()
    {
        await using TransmitterFixture fixture = new();
        await fixture.Transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("receiver") { PushEndpointPatterns = ["https://receiver.example/ssf/*"] });
        foreach (string elsewhere in new[]
        {
            "https://receiver.example/ssf/..%5cadmin", "https://receiver.example/ssf/x/.", "https://receiver.example/ssf/%2e%2e/admin",
            "https://receiver.example@attacker.example/ssf/push",
        })
        {
            (int status, _, _) = await fixture.CallAsync("POST", "/streams", TransmitterFixture.ManageToken,
                "{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + elsewhere.Replace("\\", "\\\\") + "\"}}");
            Assert.Equal(400, status);
        }
        Assert.Empty(await fixture.Streams.ListAsync());
        await fixture.CreatePushStreamAsync("https://receiver.example/ssf/push");
    }
}
