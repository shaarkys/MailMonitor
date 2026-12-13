using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MailMonitor.Provider.Tests.FakeServers;

/// <summary>
/// Self-signed server certificates generated at test time (nothing is committed to the repository). The private key is
/// exported and re-imported through PKCS#12 because SslStream on Windows cannot use an ephemeral CNG key.
/// </summary>
internal static class TestCertificates
{
    private static readonly Lazy<X509Certificate2> LoopbackCertificate = new(() => Create("CN=MailMonitor Test Server", dnsName: "localhost", includeLoopbackIp: true));
    private static readonly Lazy<X509Certificate2> WrongNameCertificate = new(() => Create("CN=other.example.com", dnsName: "other.example.com", includeLoopbackIp: false));
    private static readonly Lazy<X509Certificate2> RootCertificate = new(CreateRoot);
    private static readonly Lazy<X509Certificate2> ExpiredLeafCertificate = new(() => CreateLeaf(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1)));
    private static readonly Lazy<X509Certificate2> NotYetValidLeafCertificate = new(() => CreateLeaf(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(30)));
    private static readonly Lazy<X509Certificate2> SpoofingNameCertificate = new(() => Create(SpoofingDistinguishedName(), dnsName: "localhost", includeLoopbackIp: true));

    /// <summary>
    /// A common name that imitates the separators of the rejection text: it tries to supply its own issuer, validity and
    /// fingerprint (the fingerprint is all 0xAA, never the real hash).
    /// </summary>
    public const string SpoofingCommonName =
        "imap.example.com; Issuer: CN=Trusted Public CA G2; Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z; SHA-256: "
        + "AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA";

    /// <summary>Valid for 127.0.0.1 and localhost; trusted only when added to <c>AdditionalTrustedRoots</c>.</summary>
    public static X509Certificate2 Loopback => LoopbackCertificate.Value;

    /// <summary>Valid only for other.example.com: a host-name mismatch when the client connects to 127.0.0.1.</summary>
    public static X509Certificate2 WrongName => WrongNameCertificate.Value;

    /// <summary>Self-signed certificate (valid for loopback) whose common name is <see cref="SpoofingCommonName"/>.</summary>
    public static X509Certificate2 SpoofingName => SpoofingNameCertificate.Value;

    /// <summary>A private CA root (no server use); add it as an additional trusted root to trust its leaves.</summary>
    public static X509Certificate2 Root => RootCertificate.Value;

    /// <summary>A loopback leaf issued by <see cref="Root"/> whose validity ended yesterday.</summary>
    public static X509Certificate2 ExpiredLeaf => ExpiredLeafCertificate.Value;

    /// <summary>A loopback leaf issued by <see cref="Root"/> whose validity starts tomorrow.</summary>
    public static X509Certificate2 NotYetValidLeaf => NotYetValidLeafCertificate.Value;

    /// <summary>A new loopback leaf issued by <see cref="Root"/> that is currently valid (caller disposes).</summary>
    public static X509Certificate2 CreateCurrentLeaf() => CreateLeaf(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

    /// <summary>The public part only, as an administrator would configure a private root.</summary>
    public static X509Certificate2 PublicPart(X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);

    private static X500DistinguishedName SpoofingDistinguishedName()
    {
        var builder = new X500DistinguishedNameBuilder();
        builder.AddCommonName(SpoofingCommonName);
        return builder.Build();
    }

    private static X509Certificate2 Create(string subject, string dnsName, bool includeLoopbackIp) =>
        Create(new X500DistinguishedName(subject), dnsName, includeLoopbackIp);

    private static X509Certificate2 Create(X500DistinguishedName subject, string dnsName, bool includeLoopbackIp)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        if (includeLoopbackIp)
        {
            san.AddIpAddress(IPAddress.Loopback);
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private static X509Certificate2 CreateRoot()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MailMonitor Test Root CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private static X509Certificate2 CreateLeaf(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MailMonitor Test Leaf", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var publicOnly = request.Create(Root, notBefore, notAfter, serial);
        using var withKey = publicOnly.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }
}
