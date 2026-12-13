using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailMonitor.Security.Text;

namespace MailMonitor.Providers.MailKit.Internal;

/// <summary>
/// Server certificate validation for one connection attempt (imap-pop3.md §2.2, threat model T-NET-2).
/// Accepts a certificate when the operating system reported no policy error. When the only error is an
/// untrusted chain and <see cref="MailKitProviderOptions.AdditionalTrustedRoots"/> is configured, the chain
/// is rebuilt with those roots as the only trust anchors. Everything else is rejected: there is no
/// "accept anyway" path. The reason of a rejection is kept in <see cref="Failure"/> so the error shown to
/// the user can explain it (subject, issuer, validity, SHA-256 fingerprint, policy and chain errors).
/// </summary>
internal sealed class TlsCertificateValidator
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    private readonly X509Certificate2Collection _additionalRoots;
    private readonly bool _checkRevocation;

    public TlsCertificateValidator(X509Certificate2Collection additionalRoots, bool checkRevocation)
    {
        _additionalRoots = additionalRoots;
        _checkRevocation = checkRevocation;
    }

    /// <summary>Description of the last rejected certificate, or null when none was rejected.</summary>
    public string? Failure { get; private set; }

    /// <summary>Whether the last accepted certificate was trusted only through an additional root.</summary>
    public bool TrustedViaAdditionalRoot { get; private set; }

    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        Failure = null;
        TrustedViaAdditionalRoot = false;
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null)
        {
            Failure = "The server did not present a certificate.";
            return false;
        }

        var leaf = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            string? chainDetail = DescribeChainStatus(chain);
            if (errors == SslPolicyErrors.RemoteCertificateChainErrors && _additionalRoots.Count > 0)
            {
                if (BuildWithAdditionalRoots(leaf, chain, out var customStatus))
                {
                    TrustedViaAdditionalRoot = true;
                    return true;
                }

                chainDetail = customStatus;
            }

            Failure = Describe(leaf, errors, chainDetail);
            return false;
        }
        finally
        {
            if (!ReferenceEquals(leaf, certificate))
            {
                leaf.Dispose();
            }
        }
    }

    /// <summary>
    /// Formats the identifying data of a certificate for the user (no secrets). Uses
    /// <see cref="CertificateRejectionText"/>, whose layout keeps the server-chosen names from spoofing the
    /// fingerprint, validity or issuer.
    /// </summary>
    internal static string Describe(X509Certificate2 certificate, SslPolicyErrors errors, string? chainDetail)
    {
        var reason = string.IsNullOrEmpty(chainDetail) ? errors.ToString() : errors + ": " + chainDetail;
        return CertificateRejectionText.Format(
            reason,
            certificate.GetCertHash(HashAlgorithmName.SHA256),
            new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            certificate.Issuer,
            certificate.Subject);
    }

    private static string? DescribeChainStatus(X509Chain? chain)
    {
        if (chain is null || chain.ChainStatus.Length == 0)
        {
            return null;
        }

        var flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
        return flags == X509ChainStatusFlags.NoError ? null : flags.ToString();
    }

    private bool BuildWithAdditionalRoots(X509Certificate2 leaf, X509Chain? osChain, out string? status)
    {
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.AddRange(_additionalRoots);
        custom.ChainPolicy.RevocationMode = _checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        custom.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        custom.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        if (osChain is not null)
        {
            // Intermediates sent by the server may be needed to reach the private root.
            foreach (var element in osChain.ChainElements)
            {
                if (!element.Certificate.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span))
                {
                    custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }
        }

        if (custom.Build(leaf))
        {
            status = null;
            return true;
        }

        status = DescribeChainStatus(custom) ?? "the chain does not lead to a configured trusted root";
        return false;
    }
}
