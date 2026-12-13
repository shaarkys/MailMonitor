using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Identifying data of a rejected server certificate, recovered from the provider's TLS failure detail (written by the
/// MailKit providers' certificate validator through <see cref="CertificateRejectionText"/>, whose format keeps the
/// attacker-chosen subject and issuer from spoofing the fingerprint or validity). Shown so the user can compare the
/// certificate with what the provider or administrator publishes. There is deliberately no way to accept the
/// certificate anyway.
/// </summary>
internal sealed record TlsFailureDetails(string Reason, string Subject, string Issuer, string ValidFrom, string ValidTo, string Fingerprint)
{
    private const int MaxFieldLength = 300;

    /// <summary>Parses the provider detail; false when it carries no certificate data (for example STARTTLS missing).</summary>
    public static bool TryParse(string? detail, out TlsFailureDetails? details)
    {
        details = null;
        if (!CertificateRejectionText.TryParse(detail, out var rejection) || rejection is null)
        {
            return false;
        }

        details = new TlsFailureDetails(
            Clean(rejection.Reason),
            Clean(rejection.Subject),
            Clean(rejection.Issuer),
            rejection.ValidFrom,
            rejection.ValidTo,
            rejection.Fingerprint);
        return true;
    }

    private static string Clean(string value) => DisplayTextSanitizer.CleanSingleLine(value, MaxFieldLength);
}
