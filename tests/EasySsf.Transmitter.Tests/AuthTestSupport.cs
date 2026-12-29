using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

using EasySsf.Testing;
using EasySsf.Transmitter.Auth;

namespace EasySsf.Transmitter.Tests;

/// <summary>
/// What the tests of the authenticators share: a request from a header, and DPoP proofs.
/// </summary>
public static class AuthTestSupport
{
    public static readonly Uri StreamsUrl = new("https://tx.example/streams");

    public static ValueTask<SsfReceiverIdentity?> AuthenticateAsync(this ISsfReceiverAuthenticator authenticator, string? authorization,
            string? dpopProof = null, X509Certificate2? certificate = null, string method = "GET")
    {
        return authenticator.AuthenticateAsync(new SsfAuthenticationRequest(method, StreamsUrl, authorization, dpopProof, certificate));
    }

    /// <summary>
    /// The thumbprint of a key as a token bound to it names it (RFC 7638).
    /// </summary>
    public static string Thumbprint(TestSigningKey key)
    {
        JsonObject jwk = key.ToPublicJwk();
        string canonical = (key.Ec is null)
            ? "{\"e\":\"" + jwk["e"] + "\",\"kty\":\"RSA\",\"n\":\"" + jwk["n"] + "\"}"
            : "{\"crv\":\"" + jwk["crv"] + "\",\"kty\":\"EC\",\"x\":\"" + jwk["x"] + "\",\"y\":\"" + jwk["y"] + "\"}";
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>
    /// The hash of an access token a proof carries as <c>ath</c> (RFC 9449, section 4.2).
    /// </summary>
    public static string TokenHash(string accessToken)
    {
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
    }

    /// <summary>
    /// A DPoP proof (RFC 9449, section 4.2) of a key on the curve P-256, as a test changes it.
    /// </summary>
    public static string Proof(TestSigningKey key, string accessToken, Action<JsonObject, JsonObject>? change = null, string method = "GET",
            string? url = null, DateTimeOffset? issuedAt = null)
    {
        JsonObject jwk = key.ToPublicJwk();
        JsonObject header = new() { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = jwk };
        JsonObject claims = new()
        {
            ["jti"] = Guid.NewGuid().ToString(),
            ["htm"] = method,
            ["htu"] = url ?? StreamsUrl.ToString(),
            ["iat"] = (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
            ["ath"] = TokenHash(accessToken),
        };
        change?.Invoke(header, claims);
        string signingInput = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString())) + "."
            + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        byte[] signature = key.Ec!.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }
}
