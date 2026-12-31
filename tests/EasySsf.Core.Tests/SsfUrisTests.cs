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
    /// In a message that is stored or shown, an exception of easyssf says what its message says,
    /// and any other one is named by its type: its message is text of somebody else, which may
    /// quote a URL as it is.
    /// </summary>
    [Fact]
    public void ExceptionThatIsNoneOfEasyssfIsNamedByItsType()
    {
        Assert.Equal("System.IO.IOException", SsfUris.ReasonOf(Thrown(new IOException("GET https://idp.example/poll?token=s3cr3t failed"))));
        Assert.Equal("System.TimeoutException", SsfUris.ReasonOf(new TimeoutException()));
        Assert.Equal("unknown", SsfUris.ReasonOf(null));
        // what kind of failure it was is a value of .NET, and no text
        Assert.Equal("System.Net.Http.HttpRequestException (ConnectionError)",
            SsfUris.ReasonOf(new HttpRequestException(HttpRequestError.ConnectionError, "POST https://idp.example/poll?token=s3cr3t")));
        Assert.Equal("System.Net.Http.HttpRequestException", SsfUris.ReasonOf(new HttpRequestException("POST https://idp.example/poll?token=s3cr3t")));
    }

    /// <summary>
    /// An application can make an exception of easyssf, in a store or a token provider of its
    /// own. What it says there are not the words of easyssf.
    /// </summary>
    [Fact]
    public void ExceptionOfEasyssfIsShownOnlyIfEasyssfThrewIt()
    {
        const string words = "GET https://vault.example/v1?token=s3cr3t failed";
        // thrown here, in a namespace of easyssf: shown
        Assert.Contains("s3cr3t", SsfUris.ReasonOf(Thrown(new EasySsf.Core.Stream.SsfStreamRequestException("delivery", words))));
        // never thrown, so that nobody can say who made it
        Assert.Equal("EasySsf.Core.Stream.SsfStreamRequestException", SsfUris.ReasonOf(new EasySsf.Core.Stream.SsfStreamRequestException("delivery", words)));
        // thrown by somebody else, into a call of easyssf
        Exception ofAnApplication = System.Runtime.ExceptionServices.ExceptionDispatchInfo.SetRemoteStackTrace(
            new EasySsf.Core.Stream.SsfStreamRequestException("delivery", words),
            "   at Acme.Vault.Read()" + Environment.NewLine + "   at EasySsf.Receiver.Poll.SsfPoller.PollAsync()" + Environment.NewLine);
        Assert.Equal("EasySsf.Core.Stream.SsfStreamRequestException", SsfUris.ReasonOf(ofAnApplication));
        // the exceptions of the database stores quote what the database said
        Assert.Equal("EasySsf.Core.Data.SsfDbException", SsfUris.ReasonOf(Thrown(new EasySsf.Core.Data.SsfDbException("duplicate key " + words, null, null))));
    }

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception thrown)
        {
            return thrown;
        }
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
