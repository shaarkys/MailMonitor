using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MailMonitor.Authentication.Google.Internal;

/// <summary>CSPRNG values for one authorization request: PKCE S256 verifier/challenge (RFC 7636), state and nonce.</summary>
internal static class PkceGenerator
{
    /// <summary>32 random bytes = 43 base64url characters, the RFC 7636 §4.1 minimum length with 256 bits of entropy.</summary>
    private const int RandomByteCount = 32;

    public static string CreateRandomValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomByteCount));

    /// <summary>BASE64URL(SHA256(ASCII(verifier))) per RFC 7636 §4.2.</summary>
    public static string CreateS256Challenge(string verifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(verifier);
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }
}
