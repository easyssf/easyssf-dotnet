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

    /// <summary>
    /// A value that is refused for not being a URL is quoted in the message that refuses it, and
    /// is as likely to hold a token as one that is a URL.
    /// </summary>
    [Fact]
    public void TextThatIsMeantToBeAUrlHasNoQueryAndNoUserInformationEither()
    {
        Assert.Equal("/poll (the rest of the URL is left out)", SsfUris.ForMessage("/poll?token=s3cr3t"));
        Assert.Equal("tx.example/poll (the rest of the URL is left out)", SsfUris.ForMessage("tx.example/poll#s3cr3t"));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage("https://bad_host/poll?token=s3cr3t"));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage("user:s3cr3t@tx.example/poll"));
        Assert.DoesNotContain("s3cr3t", SsfUris.ForMessage("https://user:s3cr3t@not a url/poll"));
    }

    /// <summary>
    /// What another exception says is quoted in a message of the library, and an HTTP client may
    /// name the URL it called there.
    /// </summary>
    [Fact]
    public void MessageOfAnotherExceptionIsQuotedWithoutWhatTheUrlHolds()
    {
        Uri called = new("https://user:pw0rd@tx.example/poll?token=s3cr3t#part");
        string quoted = SsfUris.WithoutSecretsOf("GET " + called + " failed, see " + called.AbsoluteUri + " (token=s3cr3t, user:pw0rd)", called)!;
        Assert.DoesNotContain("s3cr3t", quoted);
        Assert.DoesNotContain("pw0rd", quoted);
        Assert.Contains("https://tx.example/poll (the rest of the URL is left out)", quoted);
        // nothing to take out
        Assert.Equal("Connection refused", SsfUris.WithoutSecretsOf("Connection refused", called));
        Assert.Equal("Connection refused", SsfUris.WithoutSecretsOf("Connection refused", null));
        Assert.Null(SsfUris.WithoutSecretsOf(null, called));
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
