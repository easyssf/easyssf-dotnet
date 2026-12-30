using EasySsf.Core.Support;

namespace EasySsf.Core.Tests;

public class SsfUrisTests
{
    [Fact]
    public void UrlInAMessageHasNoQueryFragmentOrUserInformation()
    {
        foreach (string secret in new[]
        {
            "https://transmitter.example/poll?token=s3cr3t", "https://transmitter.example/poll#s3cr3t",
            "https://user:s3cr3t@transmitter.example/poll", "https://transmitter.example/poll?a=1&token=s3cr3t#s3cr3t",
        })
        {
            Assert.Equal("https://transmitter.example/poll (the rest of the URL is left out)", SsfUris.ForMessage(new Uri(secret)));
            Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage(secret));
        }
        // what holds no secret is as it was, and says nothing was left out
        Assert.Equal("https://transmitter.example:8443/tenants/a/poll", SsfUris.ForMessage(new Uri("https://transmitter.example:8443/tenants/a/poll")));
        Assert.Equal("https://transmitter.example", SsfUris.ForMessage("https://transmitter.example"));
        Assert.Equal("http://[::1]:9000/poll (the rest of the URL is left out)", SsfUris.ForMessage(new Uri("http://[::1]:9000/poll?x=s3cr3t")));
    }

    [Fact]
    public void WhatIsNoUrlWithAHostIsNotQuoted()
    {
        Assert.Equal("(none)", SsfUris.ForMessage((Uri?)null));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage(new Uri("urn:s3cr3t")));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage(new Uri("/poll?token=s3cr3t", UriKind.Relative)));
    }

    [Fact]
    public void TextThatIsNoUrlIsLeftAsItIs()
    {
        Assert.Equal("acme", SsfUris.ForMessage("acme"));
        Assert.Equal("(none)", SsfUris.ForMessage((string?)null));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage("https://transmitter.example/poll?token=s3cr3t"));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage("https://not a url/?token=s3cr3t"));
    }
}
