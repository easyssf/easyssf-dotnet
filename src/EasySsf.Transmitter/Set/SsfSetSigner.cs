using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;

namespace EasySsf.Transmitter.Set;

/// <summary>
/// Signs SETs and publishes the keys they are verified with. Replace it to sign in a KMS or HSM.
/// </summary>
public interface ISsfSetSigner
{
    /// <summary>
    /// Signs the claims of a SET as a JWS in compact serialization, typed <c>secevent+jwt</c>
    /// (RFC 8417, section 2.3), with a <c>kid</c> that is in <see cref="JwkSet"/>.
    /// </summary>
    /// <param name="claims">the claims of the SET</param>
    string Sign(JsonObject claims);

    /// <summary>
    /// The public keys as a JWK Set (RFC 7517, section 5), which the transmitter serves.
    /// </summary>
    JsonObject JwkSet();
}

/// <summary>
/// Signs SETs with an RSA key (<c>RS256</c>) or an elliptic curve key (<c>ES256</c>,
/// <c>ES384</c>, <c>ES512</c> by its curve) held in memory. Keys that are no longer signed with
/// stay in the JWK Set for the SETs that are on their way.
/// </summary>
public sealed class SsfSetSigner : ISsfSetSigner, IDisposable
{
    private readonly AsymmetricAlgorithm _key;

    private readonly string _keyId;

    private readonly string _algorithm;

    private readonly List<JsonObject> _retired = [];

    /// <param name="key">an <see cref="RSA"/> or <see cref="ECDsa"/> key with its private part; the signer disposes it</param>
    /// <param name="keyId">the <c>kid</c> of the key</param>
    /// <param name="algorithm">the JWS algorithm, by default <c>RS256</c> for RSA and the one of the curve for an elliptic curve key</param>
    public SsfSetSigner(AsymmetricAlgorithm key, string keyId, string? algorithm = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        _key = key;
        _keyId = keyId;
        _algorithm = algorithm ?? key switch
        {
            RSA => "RS256",
            ECDsa ec => ec.KeySize switch { 256 => "ES256", 384 => "ES384", 521 => "ES512", _ => throw new ArgumentException("Unsupported curve", nameof(key)) },
            _ => throw new ArgumentException("The key must be an RSA or an elliptic curve key", nameof(key)),
        };
        if (key is RSA rsa && rsa.KeySize < 2048)
        {
            throw new ArgumentException("An RSA key that signs SETs has 2048 bits at least", nameof(key));
        }
    }

    /// <summary>
    /// A signer with a new RSA key of 2048 bits.
    /// </summary>
    public static SsfSetSigner Generate(string keyId = "ssf-1")
    {
        return new SsfSetSigner(RSA.Create(2048), keyId);
    }

    /// <summary>
    /// Keeps the public key of a signer that was replaced in the JWK Set, so that SETs signed with
    /// it that are still on their way can be verified.
    /// </summary>
    public SsfSetSigner Retiring(ISsfSetSigner former)
    {
        ArgumentNullException.ThrowIfNull(former);
        if (former.JwkSet()["keys"] is JsonArray keys)
        {
            _retired.AddRange(keys.OfType<JsonObject>().Select(key => (JsonObject)key.DeepClone()));
        }
        return this;
    }

    /// <inheritdoc/>
    public string Sign(JsonObject claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        JsonObject header = new() { ["alg"] = _algorithm, ["typ"] = SsfDeliveryProtocol.SetJwtType, ["kid"] = _keyId };
        string signingInput = Encode(header) + "." + Encode(claims);
        byte[] data = Encoding.ASCII.GetBytes(signingInput);
        HashAlgorithmName hash = _algorithm[2..] switch
        {
            "384" => HashAlgorithmName.SHA384,
            "512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA256,
        };
        byte[] signature = _key switch
        {
            RSA rsa => rsa.SignData(data, hash, _algorithm.StartsWith("PS", StringComparison.Ordinal) ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1),
            // the signature of a JWS is R and S concatenated (RFC 7518, section 3.4), not DER
            ECDsa ec => ec.SignData(data, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation),
            _ => throw new InvalidOperationException("Unsupported key"),
        };
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }

    /// <inheritdoc/>
    public JsonObject JwkSet()
    {
        JsonArray keys = [PublicJwk()];
        foreach (JsonObject retired in _retired)
        {
            keys.Add((JsonNode)retired.DeepClone());
        }
        return new JsonObject { ["keys"] = keys };
    }

    private JsonObject PublicJwk()
    {
        JsonObject jwk = new() { ["kid"] = _keyId, ["use"] = "sig", ["alg"] = _algorithm };
        if (_key is RSA rsa)
        {
            RSAParameters parameters = rsa.ExportParameters(false);
            jwk["kty"] = "RSA";
            jwk["n"] = Base64Url.EncodeToString(parameters.Modulus);
            jwk["e"] = Base64Url.EncodeToString(parameters.Exponent);
        }
        else if (_key is ECDsa ec)
        {
            ECParameters parameters = ec.ExportParameters(false);
            jwk["kty"] = "EC";
            jwk["crv"] = ec.KeySize switch { 256 => "P-256", 384 => "P-384", _ => "P-521" };
            jwk["x"] = Base64Url.EncodeToString(parameters.Q.X);
            jwk["y"] = Base64Url.EncodeToString(parameters.Q.Y);
        }
        return jwk;
    }

    private static string Encode(JsonObject json)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            json.WriteTo(writer);
        }
        return Base64Url.EncodeToString(buffer.ToArray());
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _key.Dispose();
    }
}
