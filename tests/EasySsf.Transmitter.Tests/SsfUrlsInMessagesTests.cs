using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Http;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// A URL in a message or a log has no query, fragment or user information: a URL of an
/// authorization server or a push endpoint may hold a secret there, and a request of a receiver a
/// token (which RFC 6750, section 2.3 allows a client to try).
/// </summary>
public class SsfUrlsInMessagesTests
{
    [Fact]
    public void RefusedIssuerOfAnAuthorizationServerIsNamedWithoutItsQuery()
    {
        foreach (string issuer in new[]
        {
            "https://login.example/realm?access_token=s3cr3t", "https://login.example/realm#s3cr3t", "ftp://user:s3cr3t@login.example/realm",
            "https:///realm?access_token=s3cr3t", "https://login example/?access_token=s3cr3t", "https://user:s3cr3t@login.example/realm",
        })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer(issuer));
            Assert.DoesNotContain("s3cr3t", ex.Message);
        }
        Assert.Contains("https://login.example/realm (the rest of the URL is left out)",
            Assert.Throws<ArgumentException>(() => JwtAccessTokenSsfReceiverAuthenticator.CheckIssuer("https://login.example/realm?access_token=s3cr3t")).Message);
    }

    [Fact]
    public void RefusedUrlPatternIsNamedWithoutItsQuery()
    {
        foreach (string pattern in new[]
        {
            "https://receiver.example/push?token=s3cr3t*", "https://user:s3cr3t@receiver.example/push", "https://receiver.example/push#s3cr3t",
            "receiver.example/push?token=s3cr3t",
        })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => SsfUrlPatterns.Validate([pattern]));
            Assert.DoesNotContain("s3cr3t", ex.Message);
        }
    }

    /// <summary>
    /// A record prints all its members, and these two have the credentials of the caller. What
    /// logs a request, or an exception that names one, gets the method, the URL without its
    /// query, and which credentials there are.
    /// </summary>
    [Fact]
    public void RequestOfAReceiverIsShownWithoutItsQueryAndItsCredentials()
    {
        Uri url = new("https://transmitter.example/streams?stream_id=1&access_token=s3cr3t");
        string endpoint = new SsfEndpointRequest("GET", url, "Bearer s3cr3t-token", "{\"s3cr3t\":1}"u8.ToArray(), "s3cr3t.dpop.proof",
            Headers: new Dictionary<string, string> { ["Origin"] = "https://page.example" }).ToString();
        Assert.Contains("https://transmitter.example/streams", endpoint);
        Assert.Contains("GET", endpoint);
        Assert.DoesNotContain("s3cr3t", endpoint);
        string authentication = new SsfAuthenticationRequest("GET", url, "Bearer s3cr3t-token", "s3cr3t.dpop.proof").ToString();
        Assert.Contains("https://transmitter.example/streams", authentication);
        Assert.DoesNotContain("s3cr3t", authentication);
    }
}
