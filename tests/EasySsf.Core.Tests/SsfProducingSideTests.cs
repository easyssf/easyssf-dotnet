using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Metadata;
using EasySsf.Core.Support;

namespace EasySsf.Core.Tests;

/// <summary>
/// What the code that produces SETs and metadata needs of the core, and reads back what it wrote.
/// </summary>
public class SsfProducingSideTests
{
    private static JsonElement J(string json)
    {
        return SsfJson.Parse(json);
    }

    [Fact]
    public void TokenIsNotReadFromClaimsWithoutIssuerJtiIatOrAnEvent()
    {
        const string valid = "\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"iat\":1700000000,\"events\":{\"urn:example:event\":{}}";
        foreach (string claims in new[]
        {
            "{\"jti\":\"jti-1\",\"iat\":1700000000,\"events\":{\"urn:example:event\":{}}}",
            "{\"iss\":\"https://tx.example\",\"iat\":1700000000,\"events\":{\"urn:example:event\":{}}}",
            "{\"iss\":\"https://tx.example\",\"jti\":\" \",\"iat\":1700000000,\"events\":{\"urn:example:event\":{}}}",
            "{\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"events\":{\"urn:example:event\":{}}}",
            "{\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"iat\":\"now\",\"events\":{\"urn:example:event\":{}}}",
            "{\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"iat\":1700000000}",
            "{\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"iat\":1700000000,\"events\":{}}",
            "{" + valid + ",\"aud\":1}",
            "{" + valid + ",\"aud\":[\"a\",1]}",
            "[]",
        })
        {
            Assert.Throws<ArgumentException>(() => SsfEventToken.Parse(J(claims)));
        }
    }

    [Fact]
    public void TokenIsReadFromItsClaims()
    {
        SsfEventToken token = SsfEventToken.Parse(J("{\"iss\":\"https://tx.example\",\"jti\":\"jti-1\",\"iat\":1700000000.9,\"aud\":\"receiver\","
            + "\"txn\":\"txn-1\",\"sub_id\":{\"format\":\"opaque\",\"id\":\"s-1\"},\"events\":{\"urn:example:a\":{\"x\":1},\"urn:example:b\":{}}}"));
        Assert.Equal("jti-1", token.Jti);
        Assert.Equal("https://tx.example", token.Iss);
        // a NumericDate may have a fraction; a SET is issued at a second
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), token.Iat);
        Assert.Equal(["receiver"], token.Aud);
        Assert.Equal("txn-1", token.Txn);
        Assert.Equal(["urn:example:a", "urn:example:b"], token.Events.Keys);
        Assert.Equal("s-1", SsfSubject.From(token.SubjectId).OpaqueId);
        Assert.Equal(["a", "b"], SsfEventToken.Parse(J("{\"iss\":\"i\",\"jti\":\"j\",\"iat\":1,\"aud\":[\"a\",\"b\"],\"events\":{\"e\":{}}}")).Aud);
        Assert.Empty(SsfEventToken.Parse(J("{\"iss\":\"i\",\"jti\":\"j\",\"iat\":1,\"events\":{\"e\":{}}}")).Aud);
    }

    [Fact]
    public void SubjectIsNamedAndReadBack()
    {
        Assert.Equal("alice", SsfSubject.ForIssSub("https://idp.example", "alice").Subject);
        Assert.Equal("https://idp.example", SsfSubject.ForIssSub("https://idp.example", "alice").Issuer);
        Assert.Equal("alice@example.com", SsfSubject.ForEmail("alice@example.com").Email);
        Assert.Equal("s-1", SsfSubject.ForOpaque("s-1").OpaqueId);
        SsfSubject both = SsfSubject.ForUserAndSession(SsfSubjectIdentifiers.IssSub("https://idp.example", "alice"), SsfSubjectIdentifiers.Opaque("session-1"));
        Assert.Equal("session-1", both.SessionId);
        Assert.Equal("alice", both.Subject);
        Assert.Equal(1700000000, SsfEventTimestamps.ToSeconds(DateTimeOffset.FromUnixTimeMilliseconds(1700000000999)));
    }

    [Fact]
    public void MetadataIsWrittenInTheOrderOfTheSpecificationAndReadBack()
    {
        SsfTransmitterMetadata metadata = SsfTransmitterMetadata.CreateBuilder("https://tx.example/tenant")
            .Claim("x_vendor", "yes")
            .DefaultSubjects("NONE")
            .AuthorizationSchemes(["urn:ietf:rfc:6749"])
            .VerificationEndpoint(new Uri("https://tx.example/tenant/ssf/verify"))
            .ConfigurationEndpoint(new Uri("https://tx.example/tenant/ssf/streams"))
            .DeliveryMethodsSupported([SsfDeliveryMethod.Push, SsfDeliveryMethod.Poll])
            .JwksUri(new Uri("https://tx.example/tenant/jwks"))
            .SpecVersion(SsfVersion.Ssf10)
            .Build();
        Assert.Equal("{\"spec_version\":\"1_0\",\"issuer\":\"https://tx.example/tenant\",\"jwks_uri\":\"https://tx.example/tenant/jwks\","
            + "\"delivery_methods_supported\":[\"urn:ietf:rfc:8935\",\"urn:ietf:rfc:8936\"],"
            + "\"configuration_endpoint\":\"https://tx.example/tenant/ssf/streams\",\"verification_endpoint\":\"https://tx.example/tenant/ssf/verify\","
            + "\"authorization_schemes\":[{\"spec_urn\":\"urn:ietf:rfc:6749\"}],\"default_subjects\":\"NONE\",\"x_vendor\":\"yes\"}",
            metadata.Claims.GetRawText());
        SsfTransmitterMetadata read = SsfTransmitterMetadata.Parse(metadata.Claims);
        Assert.Equal(metadata, read);
        Assert.Equal(SsfVersion.Ssf10, read.Version);
        Assert.True(read.SupportsDeliveryMethod(SsfDeliveryMethod.Poll));
        Assert.Equal(new Uri("https://tx.example/tenant/jwks"), read.JwksUri);
        Assert.Null(read.StatusEndpoint);
    }

    [Fact]
    public void MetadataThatCannotBeReadIsRefusedOrNone()
    {
        Assert.Throws<ArgumentException>(() => SsfTransmitterMetadata.Parse(J("{}")));
        Assert.Throws<ArgumentException>(() => SsfTransmitterMetadata.Parse(J("{\"issuer\":\"https://tx.example\",\"jwks_uri\":1}")));
        Assert.Throws<ArgumentException>(() => SsfTransmitterMetadata.Parse(J("[]")));
        Assert.Null(SsfTransmitterMetadata.From(J("{}")));
        Assert.Null(SsfTransmitterMetadata.From(null));
    }

    [Fact]
    public void VersionIsTheFirstDraftIfNoneIsNamedAndNoneIfItIsNotKnown()
    {
        Assert.Equal(SsfVersion.Ssf10Id1, SsfVersions.From(null));
        Assert.Equal(SsfVersion.Ssf10Id1, SsfTransmitterMetadata.Parse(J("{\"issuer\":\"https://tx.example\"}")).Version);
        Assert.Null(SsfVersions.From("2_0"));
        Assert.True(SsfVersion.Ssf10Id3.IsDraft());
        Assert.False(SsfVersion.Ssf10.IsDraft());
        foreach (SsfVersion version in Enum.GetValues<SsfVersion>())
        {
            Assert.Equal(version, SsfVersions.From(version.Value()));
        }
    }

    [Theory]
    [InlineData("http://localhost:8080/x", true)]
    [InlineData("http://app.localhost/x", true)]
    [InlineData("http://127.0.0.1/x", true)]
    [InlineData("http://127.5.5.5/x", true)]
    [InlineData("http://[::1]:8080/x", true)]
    [InlineData("http://localhost.example/x", false)]
    [InlineData("http://128.0.0.1/x", false)]
    [InlineData("https://tx.example/x", false)]
    public void LoopbackIsLocalhostAndItsAddresses(string uri, bool loopback)
    {
        Assert.Equal(loopback, SsfUris.IsLoopback(new Uri(uri)));
    }
}
