using EasySsf.Core.Metadata;
using EasySsf.Receiver.Transmitter;
using EasySsf.Testing;

namespace EasySsf.Receiver.Tests.Transmitter;

public class SsfTransmitterMetadataResolverTests
{
    [Fact]
    public void InsertsWellKnownPathBetweenHostAndIssuerPath()
    {
        Assert.Equal([new Uri("https://tr.example.com/.well-known/ssf-configuration/issuer1"),
            new Uri("https://tr.example.com/issuer1/.well-known/ssf-configuration")],
            SsfTransmitterMetadataResolver.DeriveMetadataUris("https://tr.example.com/issuer1"));
    }

    [Fact]
    public void IssuerWithoutPathHasSingleLocation()
    {
        Uri expected = new("https://tr.example.com/.well-known/ssf-configuration");
        Assert.Equal([expected], SsfTransmitterMetadataResolver.DeriveMetadataUris("https://tr.example.com"));
        Assert.Equal([expected], SsfTransmitterMetadataResolver.DeriveMetadataUris("https://tr.example.com/"));
    }

    [Fact]
    public void RejectsRelativeIssuer()
    {
        Assert.Throws<ArgumentException>(() => SsfTransmitterMetadataResolver.DeriveMetadataUris("/realms/test"));
    }

    [Fact]
    public async Task ResolvesMetadataFromSsfLocation()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf);
        using HttpClient http = transmitter.CreateHttpClient();
        using SsfTransmitterMetadataResolver resolver = new(transmitter.Issuer, null, http);
        Assert.Null(resolver.ResolvedMetadata);
        SsfTransmitterMetadata metadata = await resolver.ResolveAsync();
        Assert.Equal(transmitter.Issuer, metadata.Issuer);
        Assert.Equal(transmitter.JwksUri, metadata.JwksUri!.ToString());
        Assert.Same(metadata, resolver.ResolvedMetadata);
        int requests = transmitter.Requests;
        Assert.Same(metadata, await resolver.ResolveAsync());
        Assert.Equal(requests, transmitter.Requests);
    }

    [Fact]
    public async Task FallsBackToLocationAppendedToIssuer()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.OidcStyle);
        using HttpClient http = transmitter.CreateHttpClient();
        using SsfTransmitterMetadataResolver resolver = new(transmitter.Issuer, null, http);
        Assert.Equal(transmitter.JwksUri, (await resolver.ResolveAsync()).JwksUri!.ToString());
    }

    [Fact]
    public async Task UnresolvableMetadataIsReportedAsUnavailableAndRetried()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.None);
        using HttpClient http = transmitter.CreateHttpClient();
        using SsfTransmitterMetadataResolver resolver = new(transmitter.Issuer, null, http);
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => resolver.ResolveAsync());
        await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => resolver.ResolveAsync());
        Assert.Equal(4, transmitter.Requests);
        transmitter.PublishMetadata(TestTransmitter.MetadataLocation.Ssf);
        Assert.NotNull(await resolver.ResolveAsync());
    }

    [Fact]
    public async Task RejectsMetadataOfAnotherIssuer()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.Ssf);
        using HttpClient http = transmitter.CreateHttpClient();
        Uri metadataUri = SsfTransmitterMetadataResolver.DeriveMetadataUris(transmitter.Issuer)[0];
        using SsfTransmitterMetadataResolver resolver = new("https://other.example", metadataUri, http);
        SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => resolver.ResolveAsync());
        Assert.Contains("does not match the configured transmitter issuer", ex.InnerException!.Message);
    }

    [Fact]
    public async Task RejectsMetadataWithInsecureEndpoints()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.None);
        transmitter.PublishDocument("/.well-known/ssf-configuration/realms/test",
            $$$"""{"issuer":"{{{transmitter.Issuer}}}","jwks_uri":"http://keys.example/jwks"}""");
        using HttpClient http = transmitter.CreateHttpClient();
        using SsfTransmitterMetadataResolver resolver = new(transmitter.Issuer, null, http);
        SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => resolver.ResolveAsync());
        Assert.Contains("jwks_uri", ex.InnerException!.Message);
        using SsfTransmitterMetadataResolver insecure = new(transmitter.Issuer, null, http, SsfTransmitterUriPolicy.Insecure);
        Assert.Equal(new Uri("http://keys.example/jwks"), (await insecure.ResolveAsync()).JwksUri);
    }

    [Fact]
    public async Task MetadataFailureDoesNotDiscloseTheQuery()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.None);
        using HttpClient http = transmitter.CreateHttpClient();
        RecordingLogger<SsfTransmitterMetadataResolver> logger = new();
        using SsfTransmitterMetadataResolver resolver = new(transmitter.Issuer, new Uri(transmitter.Issuer + "/metadata?token=example-secret"), http,
            logger: logger);
        SsfTransmitterUnavailableException ex = await Assert.ThrowsAsync<SsfTransmitterUnavailableException>(() => resolver.ResolveAsync());
        Assert.Contains(transmitter.Issuer + "/metadata", ex.Message);
        Assert.DoesNotContain("example-secret", ex.Message);
        Assert.DoesNotContain(logger.Messages(Microsoft.Extensions.Logging.LogLevel.Debug), message => message.Contains("example-secret", StringComparison.Ordinal));

        // nor the line that says where the metadata came from
        transmitter.PublishDocument("/realms/test/metadata", $$$"""{"issuer":"{{{transmitter.Issuer}}}","jwks_uri":"{{{transmitter.Issuer}}}/jwks"}""");
        await resolver.ResolveAsync();
        string resolved = Assert.Single(logger.Messages(Microsoft.Extensions.Logging.LogLevel.Information));
        Assert.Contains(transmitter.Issuer + "/metadata", resolved);
        Assert.DoesNotContain("example-secret", resolved);
    }

    /// <summary>
    /// The warning about endpoints without TLS names them by what they are, not by their URLs,
    /// which are the transmitter's.
    /// </summary>
    [Fact]
    public async Task WarningAboutInsecureEndpointsNamesThemAndNotTheirUrls()
    {
        using TestTransmitter transmitter = TestTransmitter.WithMetadata(TestTransmitter.MetadataLocation.None);
        transmitter.PublishDocument("/.well-known/ssf-configuration/realms/test",
            $$$"""{"issuer":"{{{transmitter.Issuer}}}","jwks_uri":"http://keys.example/jwks?token=s3cr3t"}""");
        using HttpClient http = transmitter.CreateHttpClient();
        RecordingLogger<SsfTransmitterMetadataResolver> logger = new();
        using SsfTransmitterMetadataResolver insecure = new(transmitter.Issuer, null, http, SsfTransmitterUriPolicy.Insecure, logger);
        await insecure.ResolveAsync();
        string warning = Assert.Single(logger.Warnings);
        Assert.Contains("jwks_uri", warning);
        Assert.DoesNotContain("keys.example", warning);
        Assert.DoesNotContain("s3cr3t", warning);
    }
}
