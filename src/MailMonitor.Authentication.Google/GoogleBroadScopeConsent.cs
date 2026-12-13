using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication.Google;

/// <summary>How the broad-scope rule of ADR 0007 applies to a registration and protocol.</summary>
public enum GoogleBroadScopeRequirement
{
    /// <summary>The resource uses least-privilege scopes (Gmail API); no warning is needed.</summary>
    NotRequired = 0,

    /// <summary>
    /// The resource needs <c>https://mail.google.com/</c> (Gmail IMAP/POP XOAUTH2). Sign-in is possible only for an
    /// account in <see cref="OAuthConfigurationMode.Advanced"/> mode after the UI has shown the broad-access warning
    /// and the user confirmed it (<see cref="GoogleBroadScopeConsent.Acknowledge"/>).
    /// </summary>
    AdvancedModeAndAcknowledgementRequired = 1,
}

/// <summary>
/// Gatekeeper for the full-mailbox scope <c>https://mail.google.com/</c> (Instructions.MD §7.2, ADR 0007).
/// Standard mode never requests it. In advanced mode, the UI shows the broad-access warning ("This grants full mailbox
/// access, including permanent deletion. Prefer the Gmail API profile."), and when the user confirms it calls
/// <see cref="Acknowledge"/> immediately before starting the interactive sign-in:
/// <code>
/// using (consent.Acknowledge(registrationId, resource.Id, OAuthConfigurationMode.Advanced))
/// {
///     await tokenProvider.SignInInteractiveAsync(request, cancellationToken);
/// }
/// </code>
/// The acknowledgement is single-use (consumed by the next Google sign-in for that registration and resource), expires
/// after <see cref="AcknowledgementLifetime"/> and is withdrawn when disposed. Without it the sign-in fails with
/// <see cref="TokenFailureKind.ConsentRequired"/> before the browser opens.
/// </summary>
public sealed class GoogleBroadScopeConsent
{
    /// <summary>How long an unconsumed acknowledgement stays valid.</summary>
    public static readonly TimeSpan AcknowledgementLifetime = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private Pending? _pending;

    public GoogleBroadScopeConsent(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>Whether signing in to <paramref name="protocol"/> through <paramref name="registration"/> needs the broad-scope warning.</summary>
    public static GoogleBroadScopeRequirement GetRequirement(OAuthProviderRegistration registration, MailProtocol protocol)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var resource = registration.FindResource(protocol);
        return resource is not null && IsBroad(resource)
            ? GoogleBroadScopeRequirement.AdvancedModeAndAcknowledgementRequired
            : GoogleBroadScopeRequirement.NotRequired;
    }

    /// <summary>
    /// True when <paramref name="resource"/> is marked <see cref="OAuthResource.RequiresBroadScope"/> or any of its scope
    /// sets contains <c>https://mail.google.com/</c> (a registry entry that forgot the flag is treated as broad).
    /// </summary>
    public static bool IsBroad(OAuthResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.RequiresBroadScope
            || resource.Scopes.ReadOnly.Concat(resource.Scopes.Manage).Any(IsFullMailScope);
    }

    internal static bool IsFullMailScope(string scope) =>
        string.Equals(scope.TrimEnd('/'), GoogleOAuthConstants.FullMailScope.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Records that the user confirmed the broad-access warning for the next sign-in to <paramref name="resourceId"/> of
    /// <paramref name="registrationId"/>. <paramref name="mode"/> is the account's configuration mode; only
    /// <see cref="OAuthConfigurationMode.Advanced"/> permits the broad scope. Replaces any earlier unconsumed
    /// acknowledgement. Dispose the result to withdraw it if the sign-in is not started.
    /// </summary>
    public IDisposable Acknowledge(string registrationId, string resourceId, OAuthConfigurationMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        var pending = new Pending(registrationId, resourceId, mode, _timeProvider.GetUtcNow() + AcknowledgementLifetime);
        lock (_gate)
        {
            _pending = pending;
        }

        return new Withdrawal(this, pending);
    }

    /// <summary>Consumes a matching, unexpired acknowledgement and returns its mode; null when there is none.</summary>
    internal OAuthConfigurationMode? TryConsume(string registrationId, string resourceId)
    {
        lock (_gate)
        {
            var pending = _pending;
            _pending = null;
            if (pending is null
                || pending.ExpiresAt <= _timeProvider.GetUtcNow()
                || !string.Equals(pending.RegistrationId, registrationId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(pending.ResourceId, resourceId, StringComparison.Ordinal))
            {
                return null;
            }

            return pending.Mode;
        }
    }

    private void Withdraw(Pending pending)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pending, pending))
            {
                _pending = null;
            }
        }
    }

    private sealed record Pending(string RegistrationId, string ResourceId, OAuthConfigurationMode Mode, DateTimeOffset ExpiresAt);

    private sealed class Withdrawal(GoogleBroadScopeConsent owner, Pending pending) : IDisposable
    {
        public void Dispose() => owner.Withdraw(pending);
    }
}
