using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>One registry entry in the "Advanced: OAuth registrations" list.</summary>
internal sealed record OAuthRegistrationRow(
    string Id,
    string DisplayName,
    string ProviderText,
    string OriginText,
    string ClientIdText,
    string HostText,
    bool IsConfigured,
    bool IsUserDefined,
    bool IsRejected,
    string StatusText,
    OAuthProviderRegistration? Stored)
{
    public bool HasStatus => StatusText.Length > 0;
}

/// <summary>
/// "Advanced: OAuth registrations": lists every registry entry with its source and whether a client ID is set (only a
/// short prefix is shown), and edits the user's own registrations. Saving validates with the same rules as the registry
/// loader (<see cref="OAuthRegistrationInspector.ValidateCustom"/>) and reloads the registry, so changes apply without a
/// restart. A Google desktop client secret goes to the OS-protected secret store, never to settings.json.
/// </summary>
internal sealed partial class OAuthRegistrationsViewModel : ObservableObject
{
    /// <summary>Characters of a client ID shown in the list; the rest is never displayed.</summary>
    public const int ClientIdPrefixLength = 8;

    private static readonly Uri GoogleAuthorizationEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");
    private static readonly Uri GoogleTokenEndpoint = new("https://oauth2.googleapis.com/token");
    private static readonly Uri GoogleRevocationEndpoint = new("https://oauth2.googleapis.com/revoke");
    private static readonly Uri LoopbackRedirect = new("http://127.0.0.1");

    // Microsoft Entra global cloud; the registry accepts no other MSAL authority host.
    private const string MicrosoftAuthorityHost = "login.microsoftonline.com";

    private readonly OAuthRegistrationStore _store;
    private readonly IAccountService _accounts;
    private readonly IDialogService _dialogs;
    private readonly ILogger<OAuthRegistrationsViewModel> _logger;
    private string? _editingId;
    private bool _hasStoredSecret;

    public OAuthRegistrationsViewModel(OAuthRegistrationStore store, IAccountService accounts, IDialogService dialogs, ILogger<OAuthRegistrationsViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _accounts = accounts;
        _dialogs = dialogs;
        _logger = logger;
        ProviderOptions =
        [
            new Option<OAuthProviderFamily>(OAuthProviderFamily.Microsoft, Strings.OAuthSettings_Provider_Microsoft),
            new Option<OAuthProviderFamily>(OAuthProviderFamily.Google, Strings.OAuthSettings_Provider_Google),
            new Option<OAuthProviderFamily>(OAuthProviderFamily.Other, Strings.OAuthSettings_Provider_Other),
        ];
        SelectedProvider = ProviderOptions[0];
        EditId = EditDisplayName = EditClientId = EditTenant = EditClientSecret = string.Empty;
        EditAuthorizationEndpoint = EditTokenEndpoint = EditRevocationEndpoint = EditImapHosts = EditPop3Hosts = EditScopes = string.Empty;
        ErrorText = string.Empty;
    }

    public ObservableCollection<OAuthRegistrationRow> Registrations { get; } = [];

    public IReadOnlyList<Option<OAuthProviderFamily>> ProviderOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSelected))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(RemoveCommand))]
    public partial OAuthRegistrationRow? SelectedRegistration { get; set; }

    public bool CanEditSelected => SelectedRegistration is { IsUserDefined: true } && !IsEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSelected), nameof(IsListMode), nameof(EditorTitle), nameof(IsIdReadOnly), nameof(HasEditorError), nameof(HasWindowError))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand), nameof(EditCommand), nameof(RemoveCommand))]
    public partial bool IsEditing { get; set; }

    public bool IsListMode => !IsEditing;

    public string EditorTitle => _editingId is null ? Strings.OAuthSettings_Editor_AddTitle : Strings.OAuthSettings_Editor_EditTitle;

    /// <summary>The identifier is the key accounts refer to; it cannot change after creation.</summary>
    public bool IsIdReadOnly => _editingId is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrosoft), nameof(IsGoogle), nameof(IsGeneric), nameof(ProviderHelp))]
    public partial Option<OAuthProviderFamily> SelectedProvider { get; set; }

    public bool IsMicrosoft => SelectedProvider.Value == OAuthProviderFamily.Microsoft;

    public bool IsGoogle => SelectedProvider.Value == OAuthProviderFamily.Google;

    public bool IsGeneric => SelectedProvider.Value == OAuthProviderFamily.Other;

    public string ProviderHelp => SelectedProvider.Value switch
    {
        OAuthProviderFamily.Microsoft => Strings.OAuthSettings_Help_Microsoft,
        OAuthProviderFamily.Google => Strings.OAuthSettings_Help_Google,
        _ => Strings.OAuthSettings_Help_Generic,
    };

    [ObservableProperty]
    public partial string EditId { get; set; }

    [ObservableProperty]
    public partial string EditDisplayName { get; set; }

    [ObservableProperty]
    public partial string EditClientId { get; set; }

    [ObservableProperty]
    public partial string EditTenant { get; set; }

    /// <summary>Google desktop client secret; empty keeps a stored one unless <see cref="RemoveClientSecret"/> is set.</summary>
    [ObservableProperty]
    public partial string EditClientSecret { get; set; }

    [ObservableProperty]
    public partial bool RemoveClientSecret { get; set; }

    public bool HasStoredSecret => _hasStoredSecret;

    public string ClientSecretWatermark => _hasStoredSecret ? Strings.OAuthSettings_ClientSecret_Stored : Strings.OAuthSettings_ClientSecret_None;

    [ObservableProperty]
    public partial string EditAuthorizationEndpoint { get; set; }

    [ObservableProperty]
    public partial string EditTokenEndpoint { get; set; }

    [ObservableProperty]
    public partial string EditRevocationEndpoint { get; set; }

    [ObservableProperty]
    public partial string EditImapHosts { get; set; }

    [ObservableProperty]
    public partial string EditPop3Hosts { get; set; }

    [ObservableProperty]
    public partial string EditScopes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(HasEditorError), nameof(HasWindowError))]
    public partial string ErrorText { get; set; }

    public bool HasError => ErrorText.Length > 0;

    /// <summary>The error belongs to the open editor and is shown next to its Save button.</summary>
    public bool HasEditorError => HasError && IsEditing;

    /// <summary>The error belongs to the list (for example a failed removal) and is shown in the window's button row.</summary>
    public bool HasWindowError => HasError && !IsEditing;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>Reads the registry snapshot and the stored user registrations.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var stored = await _store.GetUserRegistrationsAsync(cancellationToken).ConfigureAwait(true);
        Populate(stored);
    }

    private void Populate(IReadOnlyList<OAuthProviderRegistration> stored)
    {
        var selectedId = SelectedRegistration?.Id;
        var snapshot = _store.Registry.Snapshot;
        Registrations.Clear();
        foreach (var registration in snapshot.Registrations)
        {
            var origin = snapshot.Origins.TryGetValue(registration.Id, out var o) ? o : OAuthRegistrationOrigin.BuiltIn;
            var own = origin == OAuthRegistrationOrigin.User
                ? stored.FirstOrDefault(r => string.Equals(r.Id, registration.Id, StringComparison.OrdinalIgnoreCase))
                : null;
            Registrations.Add(CreateRow(registration, OAuthTexts.Origin(origin), own, rejected: false));
        }

        // User registrations the loader refused (for example after a rule change) stay visible so they can be fixed or removed.
        foreach (var registration in stored)
        {
            if (registration is null || string.IsNullOrWhiteSpace(registration.Id)
                || snapshot.Registrations.Any(r => string.Equals(r.Id, registration.Id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Registrations.Add(CreateRow(registration, OAuthTexts.Origin(OAuthRegistrationOrigin.User), registration, rejected: true));
        }

        SelectedRegistration = Registrations.FirstOrDefault(r => string.Equals(r.Id, selectedId, StringComparison.OrdinalIgnoreCase));
    }

    private static OAuthRegistrationRow CreateRow(OAuthProviderRegistration registration, string originText, OAuthProviderRegistration? own, bool rejected)
    {
        var family = OAuthSignInService.FamilyOf(registration);
        var host = OAuthRegistrationInspector.GetAuthorizationHost(registration);
        return new OAuthRegistrationRow(
            registration.Id,
            DisplayTextSanitizer.CleanSingleLine(registration.DisplayName, 100),
            ProviderName(family),
            originText,
            ClientIdText(registration.ClientId),
            host is null ? Strings.OAuthSettings_Host_None : UiCulture.Format(Strings.OAuthSettings_Host, host),
            registration.IsConfigured,
            own is not null,
            rejected,
            rejected ? Strings.OAuthSettings_Status_Rejected
                : family == OAuthProviderFamily.Other ? Strings.OAuthSettings_Status_NoSignIn
                : registration.IsConfigured ? string.Empty
                : Strings.OAuthSettings_Status_NoClientId,
            own);
    }

    /// <summary>"Set (abcd1234…)" or "Not set". Never more than <see cref="ClientIdPrefixLength"/> characters of the ID.</summary>
    public static string ClientIdText(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return Strings.OAuthSettings_ClientId_NotSet;
        }

        var trimmed = clientId.Trim();
        var prefix = trimmed.Length > ClientIdPrefixLength ? trimmed[..ClientIdPrefixLength] + "…" : trimmed;
        return UiCulture.Format(Strings.OAuthSettings_ClientId_Set, DisplayTextSanitizer.CleanSingleLine(prefix, ClientIdPrefixLength + 1));
    }

    private static string ProviderName(OAuthProviderFamily family) => family switch
    {
        OAuthProviderFamily.Microsoft => Strings.OAuthSettings_Provider_Microsoft,
        OAuthProviderFamily.Google => Strings.OAuthSettings_Provider_Google,
        _ => Strings.OAuthSettings_Provider_Other,
    };

    private bool CanAdd() => !IsEditing;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        _editingId = null;
        _hasStoredSecret = false;
        SelectedProvider = ProviderOptions[0];
        EditId = NextId();
        EditDisplayName = string.Empty;
        EditClientId = string.Empty;
        EditTenant = "common";
        EditClientSecret = string.Empty;
        RemoveClientSecret = false;
        EditAuthorizationEndpoint = EditTokenEndpoint = EditRevocationEndpoint = string.Empty;
        EditImapHosts = EditPop3Hosts = EditScopes = string.Empty;
        ErrorText = string.Empty;
        OnPropertyChanged(nameof(HasStoredSecret));
        OnPropertyChanged(nameof(ClientSecretWatermark));
        IsEditing = true;
    }

    private bool CanEditOrRemove() => SelectedRegistration is { IsUserDefined: true } && !IsEditing;

    [RelayCommand(CanExecute = nameof(CanEditOrRemove))]
    private async Task EditAsync()
    {
        if (SelectedRegistration is not { Stored: { } registration })
        {
            return;
        }

        _editingId = registration.Id;
        _hasStoredSecret = await _store.HasClientSecretAsync(registration.Id, CancellationToken.None).ConfigureAwait(true);
        var family = OAuthSignInService.FamilyOf(registration);
        SelectedProvider = ProviderOptions.First(o => o.Value == family);
        EditId = registration.Id;
        EditDisplayName = registration.DisplayName;
        EditClientId = registration.ClientId ?? string.Empty;
        EditTenant = registration.Tenant ?? TenantOf(registration.Authority) ?? "common";
        EditClientSecret = string.Empty;
        RemoveClientSecret = false;
        EditAuthorizationEndpoint = registration.AuthorizationEndpoint?.OriginalString ?? string.Empty;
        EditTokenEndpoint = registration.TokenEndpoint?.OriginalString ?? string.Empty;
        EditRevocationEndpoint = registration.RevocationEndpoint?.OriginalString ?? string.Empty;
        EditImapHosts = string.Join(", ", registration.FindResource(MailProtocol.Imap)?.AllowedHosts ?? []);
        EditPop3Hosts = string.Join(", ", registration.FindResource(MailProtocol.Pop3)?.AllowedHosts ?? []);
        EditScopes = string.Join(' ', (registration.Resources.Count > 0 ? registration.Resources[0].Scopes.ReadOnly : null) ?? []);
        ErrorText = string.Empty;
        OnPropertyChanged(nameof(HasStoredSecret));
        OnPropertyChanged(nameof(ClientSecretWatermark));
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        EditClientSecret = string.Empty;
        ErrorText = string.Empty;
        IsEditing = false;
    }

    [RelayCommand]
    private async Task SaveEditAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorText = string.Empty;
        if (BuildRegistration(out var registration) is { } localError)
        {
            ErrorText = localError;
            return;
        }

        var existing = _store.Registry.Snapshot.Registrations
            .Where(r => _editingId is null || !string.Equals(r.Id, _editingId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (OAuthRegistrationInspector.ValidateCustom(registration!, existing) is { } reason)
        {
            ErrorText = LocalizeValidation(reason);
            return;
        }

        string? secret = null;
        if (IsGoogle && EditClientSecret.Trim().Length > 0)
        {
            secret = EditClientSecret.Trim();
        }
        else if (!IsGoogle || RemoveClientSecret)
        {
            // Only Google registrations carry a desktop client secret; anything else deletes a stored one.
            secret = _hasStoredSecret || RemoveClientSecret ? string.Empty : null;
        }

        IsBusy = true;
        try
        {
            await _store.SaveAsync(registration!, secret, CancellationToken.None).ConfigureAwait(true);
            OAuthRegistrationsLog.Saved(_logger, registration!.Id);
        }
        catch (SecretStoreException ex)
        {
            OAuthRegistrationsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.OAuth_Error_SecretStore;
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OAuthRegistrationsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.OAuthSettings_Error_SaveFailed;
            return;
        }
        finally
        {
            IsBusy = false;
        }

        EditClientSecret = string.Empty;
        IsEditing = false;
        await LoadAsync(CancellationToken.None).ConfigureAwait(true);
        SelectedRegistration = Registrations.FirstOrDefault(r => string.Equals(r.Id, registration!.Id, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand(CanExecute = nameof(CanEditOrRemove))]
    private async Task RemoveAsync()
    {
        if (SelectedRegistration is not { IsUserDefined: true } row)
        {
            return;
        }

        int inUse;
        try
        {
            var accounts = await _accounts.GetAccountsAsync(CancellationToken.None).ConfigureAwait(true);
            inUse = accounts.Count(a => a.Authentication.OAuth is { } oauth && string.Equals(oauth.RegistrationId, row.Id, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OAuthRegistrationsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.OAuthSettings_Error_SaveFailed;
            return;
        }

        var message = inUse > 0
            ? UiCulture.Format(Strings.OAuthSettings_Remove_InUse, row.DisplayName, inUse)
            : UiCulture.Format(Strings.OAuthSettings_Remove_Message, row.DisplayName);
        if (!await _dialogs.ConfirmAsync(Strings.OAuthSettings_Remove_Title, message, Strings.OAuthSettings_Remove, isDestructive: true).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await _store.RemoveAsync(row.Id, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OAuthRegistrationsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.OAuthSettings_Error_SaveFailed;
            return;
        }

        ErrorText = string.Empty;
        await LoadAsync(CancellationToken.None).ConfigureAwait(true);
    }

    /// <summary>Builds the registration from the editor fields. Returns a localized error, or null.</summary>
    internal string? BuildRegistration(out OAuthProviderRegistration? registration)
    {
        registration = null;
        var id = EditId.Trim();
        var displayName = EditDisplayName.Trim();
        var clientId = EditClientId.Trim();
        if (id.Length == 0)
        {
            return Strings.OAuthSettings_Validation_IdRequired;
        }

        if (displayName.Length == 0)
        {
            return Strings.OAuthSettings_Validation_NameRequired;
        }

        if (clientId.Length == 0)
        {
            return Strings.OAuthSettings_Validation_ClientIdRequired;
        }

        switch (SelectedProvider.Value)
        {
            case OAuthProviderFamily.Microsoft:
            {
                var tenant = EditTenant.Trim();
                if (tenant.Length == 0)
                {
                    tenant = "common";
                }

                registration = new OAuthProviderRegistration
                {
                    Id = id,
                    DisplayName = displayName,
                    ClientKind = OAuthClientKind.Msal,
                    ClientId = clientId,
                    Tenant = tenant,
                    Authority = "https://" + MicrosoftAuthorityHost + "/" + tenant,
                    AccountTypes = tenant.ToLowerInvariant() switch
                    {
                        "common" => OAuthAccountTypes.Both,
                        "consumers" => OAuthAccountTypes.Personal,
                        _ => OAuthAccountTypes.WorkOrSchool,
                    },
                    RedirectUris = [new Uri("http://localhost"), new Uri("ms-appx-web://microsoft.aad.brokerplugin/" + OAuthRegistryLoader.ClientIdPlaceholder)],
                    Resources = BuiltInResources("microsoft"),
                };
                return null;
            }

            case OAuthProviderFamily.Google:
                registration = new OAuthProviderRegistration
                {
                    Id = id,
                    DisplayName = displayName,
                    ClientKind = OAuthClientKind.NativeAppPkce,
                    ClientId = clientId,
                    AuthorizationEndpoint = GoogleAuthorizationEndpoint,
                    TokenEndpoint = GoogleTokenEndpoint,
                    RevocationEndpoint = GoogleRevocationEndpoint,
                    RedirectUris = [LoopbackRedirect],
                    Resources = BuiltInResources("google"),
                };
                return null;

            default:
                return BuildGeneric(id, displayName, clientId, out registration);
        }
    }

    private string? BuildGeneric(string id, string displayName, string clientId, out OAuthProviderRegistration? registration)
    {
        registration = null;
        if (!TryHttps(EditAuthorizationEndpoint, required: true, out var authorization)
            || !TryHttps(EditTokenEndpoint, required: true, out var token)
            || !TryHttps(EditRevocationEndpoint, required: false, out var revocation))
        {
            return Strings.OAuthSettings_Validation_Https;
        }

        var scopes = EditScopes.Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (scopes.Length == 0)
        {
            return Strings.OAuthSettings_Validation_ScopesRequired;
        }

        var resources = new List<OAuthResource>();
        AddResource(resources, "imap", MailProtocol.Imap, EditImapHosts, scopes);
        AddResource(resources, "pop3", MailProtocol.Pop3, EditPop3Hosts, scopes);
        if (resources.Count == 0)
        {
            return Strings.OAuthSettings_Validation_HostsRequired;
        }

        registration = new OAuthProviderRegistration
        {
            Id = id,
            DisplayName = displayName,
            ClientKind = OAuthClientKind.NativeAppPkce,
            ClientId = clientId,
            AuthorizationEndpoint = authorization,
            TokenEndpoint = token,
            RevocationEndpoint = revocation,
            RedirectUris = [LoopbackRedirect],
            Resources = resources,
        };
        return null;
    }

    private static void AddResource(List<OAuthResource> resources, string id, MailProtocol protocol, string hosts, string[] scopes)
    {
        var list = hosts.Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (list.Length > 0)
        {
            resources.Add(new OAuthResource
            {
                Id = id,
                Protocols = [protocol],
                AllowedHosts = list,
                Scopes = new OAuthScopeSets(scopes, scopes),
            });
        }
    }

    private static bool TryHttps(string text, bool required, out Uri? uri)
    {
        uri = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return !required;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    // The provider's own resources (token audiences, hosts and scopes) are copied from the built-in entry, so a user
    // registration can never widen the scopes or add token recipients for Microsoft or Google.
    private IReadOnlyList<OAuthResource> BuiltInResources(string builtInId) =>
        _store.Registry.Snapshot.Registrations.FirstOrDefault(r => r.IsBuiltIn && string.Equals(r.Id, builtInId, StringComparison.OrdinalIgnoreCase))?.Resources
        ?? [];

    private static string? TenantOf(string? authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri) ? uri.AbsolutePath.Trim('/') is { Length: > 0 } t ? t : null : null;

    private string NextId()
    {
        for (var i = 1; i < 1000; i++)
        {
            var candidate = "custom-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!Registrations.Any(r => string.Equals(r.Id, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }

        return "custom";
    }

    /// <summary>Maps a registry validation reason (English, from the loader rules) to localized text.</summary>
    internal static string LocalizeValidation(string reason)
    {
        if (reason.Contains("identifier must be", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_IdFormat;
        }

        if (reason.Contains("identifier is already used", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_IdInUse;
        }

        if (reason.Contains("display name", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_NameRequired;
        }

        if (reason.Contains("client ID contains", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_ClientIdFormat;
        }

        if (reason.Contains("tenant", StringComparison.Ordinal) || reason.Contains("MSAL authority", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_Tenant;
        }

        if (reason.Contains("genuine authorization server", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_BuiltInHosts;
        }

        if (reason.Contains("https", StringComparison.Ordinal) || reason.Contains("endpoints", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_Https;
        }

        if (reason.Contains("allowed host", StringComparison.Ordinal) || reason.Contains("DNS names", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_Hosts;
        }

        if (reason.Contains("scope", StringComparison.Ordinal))
        {
            return Strings.OAuthSettings_Validation_ScopesRequired;
        }

        return UiCulture.Format(Strings.OAuthSettings_Validation_Other, reason);
    }
}

internal static partial class OAuthRegistrationsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "OAuth registration {RegistrationId} saved from the advanced settings")]
    public static partial void Saved(ILogger logger, string registrationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving an advanced OAuth registration failed ({ErrorType})")]
    public static partial void SaveFailed(ILogger logger, string errorType);
}
