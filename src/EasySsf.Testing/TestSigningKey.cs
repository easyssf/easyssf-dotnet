using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace EasySsf.Testing;

/// <summary>
/// A key pair a <see cref="TestTransmitter"/> signs with, together with its <c>kid</c>: an RSA key
/// of any size, so that tests can sign with keys a receiver has to reject, or an elliptic curve key
/// for a transmitter that does not sign with RSA.
/// </summary>
public sealed class TestSigningKey : IDisposable
{
    private readonly RSA? _rsa;

    private TestSigningKey(string keyId, RSA? rsa, ECDsa? ec, string? curve)
    {
        KeyId = keyId;
        _rsa = rsa;
        Ec = ec;
        Curve = curve;
    }

    /// <summary>
    /// The <c>kid</c> of the key, in the JWK Set and in the header of every token signed with it.
    /// </summary>
    public string KeyId { get; }

    /// <summary>
    /// The RSA key pair.
    /// </summary>
    /// <exception cref="InvalidOperationException">if this is an elliptic curve key</exception>
    public RSA Rsa => _rsa ?? throw new InvalidOperationException("The key " + KeyId + " is an elliptic curve key");

    /// <summary>
    /// The elliptic curve key pair, <see langword="null"/> for an RSA key.
    /// </summary>
    public ECDsa? Ec { get; }

    /// <summary>
    /// The curve of an elliptic curve key by its JWK name (<c>P-256</c>, <c>P-384</c>,
    /// <c>P-521</c>), <see langword="null"/> for an RSA key.
    /// </summary>
    public string? Curve { get; }

    /// <summary>
    /// The size of the key in bits.
    /// </summary>
    public int KeySize => _rsa?.KeySize ?? Ec!.KeySize;

    /// <summary>
    /// Generates an RSA key pair.
    /// </summary>
    /// <param name="bits">the size of the key, 2048 for a key a receiver accepts by default</param>
    /// <param name="keyId">the <c>kid</c> of the key</param>
    public static TestSigningKey Generate(int bits, string keyId)
    {
        return new TestSigningKey(keyId, RSA.Create(bits), null, null);
    }

    /// <summary>
    /// Generates an elliptic curve key pair, to sign with <c>ES256</c>, <c>ES384</c> or
    /// <c>ES512</c>.
    /// </summary>
    /// <param name="curve">the curve by its JWK name (RFC 7518, section 6.2.1.1): <c>P-256</c>, <c>P-384</c> or <c>P-521</c></param>
    /// <param name="keyId">the <c>kid</c> of the key</param>
    public static TestSigningKey GenerateEc(string curve, string keyId)
    {
        ECCurve named = curve switch
        {
            "P-256" => ECCurve.NamedCurves.nistP256,
            "P-384" => ECCurve.NamedCurves.nistP384,
            "P-521" => ECCurve.NamedCurves.nistP521,
            _ => throw new ArgumentException("Not a curve of RFC 7518: " + curve, nameof(curve)),
        };
        return new TestSigningKey(keyId, null, ECDsa.Create(named), curve);
    }

    /// <summary>
    /// The key of a certificate, for a transmitter that knows a client by its certificate: the
    /// private key if the certificate has one, else the public key, which verifies only.
    /// </summary>
    /// <param name="certificate">a certificate with an RSA key or an elliptic curve key on P-256, P-384 or P-521</param>
    /// <param name="keyId">the <c>kid</c> of the key</param>
    public static TestSigningKey FromCertificate(X509Certificate2 certificate, string keyId)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        RSA? rsa = (certificate.HasPrivateKey ? certificate.GetRSAPrivateKey() : null) ?? certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return new TestSigningKey(keyId, rsa, null, null);
        }
        ECDsa ec = (certificate.HasPrivateKey ? certificate.GetECDsaPrivateKey() : null) ?? certificate.GetECDsaPublicKey()
            ?? throw new ArgumentException("The certificate has neither an RSA nor an elliptic curve key", nameof(certificate));
        string curve = ec.KeySize switch
        {
            256 => "P-256",
            384 => "P-384",
            521 => "P-521",
            _ => throw new ArgumentException("Not a curve of RFC 7518: " + ec.KeySize + " bits", nameof(certificate)),
        };
        return new TestSigningKey(keyId, null, ec, curve);
    }

    /// <summary>
    /// The public key as a JWK (RFC 7517): <c>kty</c>, <c>kid</c> and <c>n</c> and <c>e</c> of an
    /// RSA key, <c>crv</c>, <c>x</c> and <c>y</c> of an elliptic curve key.
    /// </summary>
    public JsonObject ToPublicJwk()
    {
        if (Ec is not null)
        {
            ECParameters point = Ec.ExportParameters(false);
            return new JsonObject
            {
                ["kty"] = "EC",
                ["kid"] = KeyId,
                ["crv"] = Curve,
                ["x"] = Base64Url.EncodeToString(point.Q.X),
                ["y"] = Base64Url.EncodeToString(point.Q.Y),
            };
        }
        RSAParameters parameters = Rsa.ExportParameters(false);
        return new JsonObject
        {
            ["kty"] = "RSA",
            ["kid"] = KeyId,
            ["n"] = Base64Url.EncodeToString(parameters.Modulus),
            ["e"] = Base64Url.EncodeToString(parameters.Exponent),
        };
    }

    public void Dispose()
    {
        _rsa?.Dispose();
        Ec?.Dispose();
    }
}
