using System.Buffers.Text;
using System.Text.Json;

namespace MailMonitor.Authentication.Google.Internal;

/// <summary>Identity claims read from a validated Google ID token.</summary>
internal sealed record GoogleIdentity(string Subject, string Email, bool EmailVerified, string? HostedDomain)
{
    public override string ToString() => "GoogleIdentity([REDACTED])";
}

/// <summary>The ID token is missing, malformed or failed claim validation.</summary>
internal sealed class IdTokenValidationException : Exception
{
    public IdTokenValidationException(string message) : base(message) { }

    public IdTokenValidationException() { }

    public IdTokenValidationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Reads <c>sub</c> and <c>email</c> from the ID token returned by the token endpoint after
/// validating <c>iss</c>, <c>aud</c>/<c>azp</c>, <c>exp</c>, <c>iat</c> and <c>nonce</c> (OIDC Core
/// §3.1.3.7). The signature is <b>not</b> verified: the token is received directly from Google's
/// token endpoint over a validated TLS connection, which OIDC Core §3.1.3.7 item 6 and Google's
/// OpenID Connect guide accept in place of signature validation. The token is used only to bind
/// the account identity, never as a credential towards any resource.
/// </summary>
internal static class GoogleIdTokenReader
{
    private const int MaxTokenLength = 16 * 1024;
    private const int MaxClaimLength = 512;

    public static GoogleIdentity Read(string? idToken, string clientId, string expectedNonce, DateTimeOffset now, TimeSpan clockSkew)
    {
        if (string.IsNullOrEmpty(idToken) || idToken.Length > MaxTokenLength)
        {
            throw new IdTokenValidationException("The token response contains no usable ID token.");
        }

        var parts = idToken.Split('.');
        if (parts.Length != 3 || parts[1].Length == 0)
        {
            throw new IdTokenValidationException("The ID token is not a JWS compact serialization.");
        }

        byte[] payload;
        try
        {
            payload = Base64Url.DecodeFromChars(parts[1]);
        }
        catch (FormatException ex)
        {
            throw new IdTokenValidationException("The ID token payload is not valid base64url.", ex);
        }

        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new IdTokenValidationException("The ID token payload is not a JSON object.");
            }

            var issuer = RequireString(root, "iss");
            if (issuer is not (GoogleOAuthConstants.Issuer or GoogleOAuthConstants.LegacyIssuer))
            {
                throw new IdTokenValidationException("The ID token was issued by an unexpected issuer.");
            }

            ValidateAudience(root, clientId);

            var expires = RequireUnixTime(root, "exp");
            if (expires + clockSkew <= now)
            {
                throw new IdTokenValidationException("The ID token has expired.");
            }

            var issuedAt = RequireUnixTime(root, "iat");
            if (issuedAt - clockSkew > now)
            {
                throw new IdTokenValidationException("The ID token was issued in the future.");
            }

            if (!string.Equals(RequireString(root, "nonce"), expectedNonce, StringComparison.Ordinal))
            {
                throw new IdTokenValidationException("The ID token nonce does not match the authorization request.");
            }

            var subject = RequireString(root, "sub");
            var email = RequireString(root, "email");
            if (!email.Contains('@', StringComparison.Ordinal))
            {
                throw new IdTokenValidationException("The ID token e-mail claim is not an address.");
            }

            var verified = root.TryGetProperty("email_verified", out var verifiedElement) && verifiedElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.String => string.Equals(verifiedElement.GetString(), "true", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };

            var hostedDomain = root.TryGetProperty("hd", out var hd) && hd.ValueKind == JsonValueKind.String ? Limit(hd.GetString()) : null;
            return new GoogleIdentity(subject, email, verified, hostedDomain);
        }
        catch (JsonException ex)
        {
            throw new IdTokenValidationException("The ID token payload is not valid JSON.", ex);
        }
    }

    private static void ValidateAudience(JsonElement root, string clientId)
    {
        if (!root.TryGetProperty("aud", out var aud))
        {
            throw new IdTokenValidationException("The ID token has no audience.");
        }

        var audiences = aud.ValueKind switch
        {
            JsonValueKind.String => [aud.GetString()],
            JsonValueKind.Array => aud.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null).ToArray(),
            _ => Array.Empty<string?>(),
        };

        if (!audiences.Contains(clientId, StringComparer.Ordinal))
        {
            throw new IdTokenValidationException("The ID token was issued for a different client.");
        }

        // OIDC Core §3.1.3.7 items 4/5: with several audiences, azp must be present and be our client.
        if (audiences.Length > 1 || root.TryGetProperty("azp", out _))
        {
            if (!root.TryGetProperty("azp", out var azp) || azp.ValueKind != JsonValueKind.String
                || !string.Equals(azp.GetString(), clientId, StringComparison.Ordinal))
            {
                throw new IdTokenValidationException("The ID token's authorized party is a different client.");
            }
        }
    }

    private static string RequireString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new IdTokenValidationException($"The ID token has no '{name}' claim.");
        }

        return Limit(element.GetString()) ?? throw new IdTokenValidationException($"The ID token '{name}' claim is empty or too long.");
    }

    private static DateTimeOffset RequireUnixTime(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt64(out var seconds) || seconds is < 0 or > 253402300799)
        {
            throw new IdTokenValidationException($"The ID token has no valid '{name}' claim.");
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static string? Limit(string? value) => string.IsNullOrEmpty(value) || value.Length > MaxClaimLength ? null : value;
}
