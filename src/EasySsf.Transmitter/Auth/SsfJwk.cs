using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// A public key as a JWK (RFC 7517): verifies a JWS signature with it and names it by its
/// thumbprint. RSA and elliptic curve keys, the ones access tokens and DPoP proofs are signed with.
/// </summary>
internal static class SsfJwk
{
    public static readonly string[] Algorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];

    /// <summary>
    /// Whether the signature of a JWS is one of the key, for the algorithm of its header. A key
    /// of the wrong kind, an RSA key of less than 2048 bits and an elliptic curve key of another
    /// curve than the algorithm's (RFC 7518, section 3.4) verify nothing.
    /// </summary>
    public static bool Verify(JsonElement key, string algorithm, byte[] signingInput, byte[] signature)
    {
        try
        {
            HashAlgorithmName hash = algorithm[2..] switch
            {
                "384" => HashAlgorithmName.SHA384,
                "512" => HashAlgorithmName.SHA512,
                _ => HashAlgorithmName.SHA256,
            };
            string? type = key.StringMember("kty");
            if (type == "RSA" && !algorithm.StartsWith("ES", StringComparison.Ordinal))
            {
                using RSA rsa = RSA.Create(new RSAParameters
                {
                    Modulus = Base64Url.DecodeFromChars(key.StringMember("n")),
                    Exponent = Base64Url.DecodeFromChars(key.StringMember("e")),
                });
                // NIST SP 800-131A: an RSA key of less than 2048 bits signs nothing any more
                return rsa.KeySize >= 2048 && rsa.VerifyData(signingInput, signature, hash,
                    algorithm.StartsWith("PS", StringComparison.Ordinal) ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
            }
            if (type == "EC" && algorithm.StartsWith("ES", StringComparison.Ordinal))
            {
                (string curve, ECCurve named) = algorithm switch
                {
                    "ES256" => ("P-256", ECCurve.NamedCurves.nistP256),
                    "ES384" => ("P-384", ECCurve.NamedCurves.nistP384),
                    _ => ("P-521", ECCurve.NamedCurves.nistP521),
                };
                if (key.StringMember("crv") != curve)
                {
                    return false;
                }
                using ECDsa ec = ECDsa.Create(new ECParameters
                {
                    Curve = named,
                    Q = new ECPoint { X = Base64Url.DecodeFromChars(key.StringMember("x")), Y = Base64Url.DecodeFromChars(key.StringMember("y")) },
                });
                return ec.VerifyData(signingInput, signature, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            return false;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            // not a key for this signature
            return false;
        }
    }

    /// <summary>
    /// The SHA-256 thumbprint of a key (RFC 7638): over its required members in the order of
    /// their names, which is what the <c>jkt</c> of a token bound to a key is (RFC 9449, section 6.1).
    /// </summary>
    /// <returns>the thumbprint, base64url; <see langword="null"/> for a key that is neither RSA nor elliptic curve, or lacks a member</returns>
    public static string? Thumbprint(JsonElement key)
    {
        string? type = key.StringMember("kty");
        string[] members = type switch
        {
            "RSA" => ["e", "kty", "n"],
            "EC" => ["crv", "kty", "x", "y"],
            _ => [],
        };
        if (members.Length == 0)
        {
            return null;
        }
        StringBuilder canonical = new("{");
        foreach (string member in members)
        {
            if (key.StringMember(member) is not { } value)
            {
                return null;
            }
            // base64url and the names of key types and curves: nothing JSON would escape
            if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return null;
            }
            canonical.Append((canonical.Length > 1) ? "," : "").Append('"').Append(member).Append("\":\"").Append(value).Append('"');
        }
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.Append('}').ToString())));
    }

    /// <summary>
    /// Whether the JWK holds a private key: one that came in a proof must not.
    /// </summary>
    public static bool IsPrivate(JsonElement key)
    {
        return key.Member("d") is not null || key.Member("p") is not null || key.Member("q") is not null || key.Member("k") is not null;
    }
}
