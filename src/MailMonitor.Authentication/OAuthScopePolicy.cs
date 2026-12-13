namespace MailMonitor.Authentication;

/// <summary>
/// Least-privilege guard applied to every scope set before it is requested (spec §7.1/§10, oauth-scope-inventory.md).
/// The registry is the only source of scopes; this policy additionally refuses scopes that the application never needs
/// in any mode, so that a mistaken or hostile registry entry (developer file, advanced settings) cannot widen the
/// grant: sending mail, "all statically configured permissions" (<c>/.default</c>) and identity-only sets.
/// </summary>
public static class OAuthScopePolicy
{
    // Compared case-insensitively against the scope's last path segment (or the whole scope when it has no path).
    private static readonly string[] ForbiddenScopeNames =
    [
        "Mail.Send",
        "Mail.Send.Shared",
        "SMTP.Send",
        "SMTP.SendAsApp",
        "gmail.send",
        "gmail.compose",
        ".default",
    ];

    private static readonly string[] IdentityScopes = ["openid", "profile", "offline_access", "email"];

    /// <summary>Returns null when the scope set may be requested, otherwise a log-safe reason.</summary>
    public static string? Check(IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Count == 0)
        {
            return "the scope set is empty";
        }

        var hasResourceScope = false;
        foreach (var scope in scopes)
        {
            if (string.IsNullOrWhiteSpace(scope) || scope.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return "a scope is empty or contains whitespace";
            }

            var name = LastSegment(scope);
            if (ForbiddenScopeNames.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)))
            {
                return $"the scope '{name}' is broader than this application needs and is never requested";
            }

            if (!IdentityScopes.Contains(scope, StringComparer.OrdinalIgnoreCase))
            {
                hasResourceScope = true;
            }
        }

        // MSAL/WAM fails without a resource scope (MSAL client error 5376), and an identity-only token has no audience
        // that could be checked against the resource's hosts.
        return hasResourceScope ? null : "the scope set contains no resource scope";
    }

    private static string LastSegment(string scope)
    {
        var trimmed = scope.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
    }
}
