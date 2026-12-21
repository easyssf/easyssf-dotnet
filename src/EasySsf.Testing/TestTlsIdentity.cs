using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace EasySsf.Testing;

/// <summary>
/// A key with a self-signed certificate for tests with TLS and certificates: for a server that
/// serves <c>https</c>, for a receiver that authenticates with its certificate in the TLS handshake
/// (OAuth 2.0 Mutual-TLS Client Authentication, RFC 8705), and for one that signs its client
/// assertion with the key of a certificate. The certificate is valid for <c>127.0.0.1</c> and
/// <c>localhost</c>, for two days.
/// </summary>
public sealed class TestTlsIdentity : IDisposable
{
    private TestTlsIdentity(string name, X509Certificate2 certificate)
    {
        Name = name;
        Certificate = certificate;
    }

    /// <summary>
    /// The common name of the certificate.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The certificate with its private key.
    /// </summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>
    /// The certificate in PEM format, without the key.
    /// </summary>
    public string CertificatePem => Certificate.ExportCertificatePem();

    /// <summary>
    /// The private key in PEM format (PKCS #8).
    /// </summary>
    public string PrivateKeyPem => ((AsymmetricAlgorithm?)Certificate.GetRSAPrivateKey() ?? Certificate.GetECDsaPrivateKey())!.ExportPkcs8PrivateKeyPem();

    /// <summary>
    /// Creates an RSA key of 2048 bits and its self-signed certificate.
    /// </summary>
    /// <param name="name">the common name of the certificate</param>
    public static TestTlsIdentity Create(string name)
    {
        using RSA key = RSA.Create(2048);
        return Create(name, new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    /// <summary>
    /// Creates an elliptic curve key and its self-signed certificate.
    /// </summary>
    /// <param name="name">the common name of the certificate</param>
    /// <param name="curve">the curve by its JWK name: <c>P-256</c>, <c>P-384</c> or <c>P-521</c></param>
    public static TestTlsIdentity CreateEc(string name, string curve)
    {
        (ECCurve named, HashAlgorithmName hash) = curve switch
        {
            "P-256" => (ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
            "P-384" => (ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
            "P-521" => (ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512),
            _ => throw new ArgumentException("Not a curve of RFC 7518: " + curve, nameof(curve)),
        };
        using ECDsa key = ECDsa.Create(named);
        return Create(name, new CertificateRequest("CN=" + name, key, hash));
    }

    private static TestTlsIdentity Create(string name, CertificateRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        // a certificate whose key the TLS stack of every platform can use: the key of the one
        // just created only lives in memory, which Windows does not accept in a handshake
        return new TestTlsIdentity(name, X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable));
    }

    public void Dispose()
    {
        Certificate.Dispose();
    }

    public override string ToString()
    {
        return Name;
    }
}
