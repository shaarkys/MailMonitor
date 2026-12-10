using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>A selectable account colour.</summary>
internal sealed record ColorOption(string Hex)
{
    public IBrush Brush { get; } = new ImmutableSolidColorBrush(Color.Parse(Hex));

    public override string ToString() => Hex;
}

/// <summary>
/// Phase 1 account management: rename, access mode, poll interval, colour, enable/disable, duplicate
/// and remove. Adding real IMAP/POP3/OAuth accounts arrives in Phase 2; only demo accounts can be added.
/// </summary>
internal sealed partial class AccountsViewModel : ObservableObject
{
    public static IReadOnlyList<ColorOption> Palette { get; } =
    [
        new("#2E7D32"), new("#1565C0"), new("#C62828"), new("#6A1B9A"), new("#EF6C00"),
        new("#00838F"), new("#AD1457"), new("#4E342E"), new("#455A64"), new("#9E9D24"),
    ];

    private readonly IAccountService _accounts;
    private readonly IDialogService _dialogs;
    private readonly ILogger _logger;

    public AccountsViewModel(IAccountService accounts, IDialogService dialogs, ILogger<AccountsViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(logger);
        _accounts = accounts;
        _dialogs = dialogs;
        _logger = logger;
        AccessModeOptions =
        [
            new Option<AccessMode>(AccessMode.ReadOnly, Strings.AccessMode_ReadOnly),
            new Option<AccessMode>(AccessMode.Manage, Strings.AccessMode_Manage),
        ];
        StatusText = string.Empty;
    }

    public ObservableCollection<AccountEditorViewModel> Items { get; } = [];

    public IReadOnlyList<Option<AccessMode>> AccessModeOptions { get; }

    public IReadOnlyList<ColorOption> Colors { get; } = Palette;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DuplicateCommand), nameof(RemoveCommand), nameof(ToggleEnabledCommand))]
    public partial AccountEditorViewModel? SelectedItem { get; set; }

    public bool HasSelection => SelectedItem is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial bool IsError { get; set; }

    public bool HasStatus => StatusText.Length > 0;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var selectedId = SelectedItem?.Id;
        var accounts = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(true);
        Items.Clear();
        foreach (var account in accounts)
        {
            Items.Add(new AccountEditorViewModel(account, AccessModeOptions));
        }

        SelectedItem = Items.FirstOrDefault(i => i.Id == selectedId) ?? Items.FirstOrDefault();
    }

    private bool CanEdit() => SelectedItem is not null;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        if (item.Validate() is { } error)
        {
            Report(error, isError: true);
            return;
        }

        await RunAsync(async () =>
        {
            var updated = await _accounts.UpdateAsync(item.BuildSettings(), CancellationToken.None).ConfigureAwait(true);
            AccountsLog.Updated(_logger, updated.Id);
            Report(Strings.Accounts_Saved, isError: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task ToggleEnabledAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _accounts.SetEnabledAsync(item.Id, !item.IsEnabled, CancellationToken.None).ConfigureAwait(true);
            Report(item.IsEnabled ? Strings.Accounts_Disabled : Strings.Accounts_Enabled, isError: false);
        }).ConfigureAwait(true);
    }

    /// <summary>Credentials are never copied (handled by the account service).</summary>
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DuplicateAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var copy = await _accounts.DuplicateAsync(item.Id, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            SelectedItem = Items.FirstOrDefault(i => i.Id == copy.Id) ?? SelectedItem;
            Report(Strings.Accounts_Duplicated, isError: false);
        }, reload: false).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task RemoveAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
                Strings.Accounts_RemoveTitle,
                UiCulture.Format(Strings.Accounts_RemoveMessage, item.OriginalName),
                Strings.Accounts_RemoveButton,
                isDestructive: true)
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await RunAsync(async () =>
        {
            try
            {
                await _accounts.RemoveAsync(item.Id, CancellationToken.None).ConfigureAwait(true);
                Report(Strings.Accounts_Removed, isError: false);
            }
            catch (AccountCleanupException ex)
            {
                // The account is gone from the configuration; some cleanup steps failed.
                AccountsLog.CleanupIncomplete(_logger, ex.AccountId, ex.FailedSteps.Count);
                Report(UiCulture.Format(Strings.Accounts_RemoveIncomplete, string.Join("; ", ex.Steps.Select(DisplayFormat.CleanupStep))), isError: true);
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddDemoAccountAsync()
    {
        await RunAsync(async () =>
        {
            var added = await DemoAccountSeeder.AddDemoAccountAsync(_accounts, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            SelectedItem = Items.FirstOrDefault(i => i.Id == added.Id) ?? SelectedItem;
            Report(Strings.Accounts_DemoAdded, isError: false);
        }, reload: false).ConfigureAwait(true);
    }

    private async Task RunAsync(Func<Task> action, bool reload = true)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (AccountValidationException ex)
        {
            Report(string.Join(" ", ex.Codes.Select(DisplayFormat.ValidationError)), isError: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            Report(Strings.Accounts_Error, isError: true);
        }

        if (reload)
        {
            try
            {
                await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AccountsLog.Failed(_logger, ex.GetType().Name);
            }
        }
    }

    private void Report(string text, bool isError)
    {
        StatusText = text;
        IsError = isError;
    }
}

/// <summary>Editable copy of one account's Phase 1 settings.</summary>
internal sealed partial class AccountEditorViewModel : ObservableObject
{
    private readonly AccountSettings _settings;

    public AccountEditorViewModel(AccountSettings settings, IReadOnlyList<Option<AccessMode>> accessModes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(accessModes);
        _settings = settings;
        OriginalName = DisplayTextSanitizer.CleanSingleLine(settings.DisplayName, 100);
        DisplayName = settings.DisplayName;
        SelectedAccessMode = accessModes.First(o => o.Value == settings.AccessMode);
        PollIntervalMinutes = (decimal)Math.Round(settings.PollInterval.TotalMinutes);
        SelectedColor = AccountsViewModel.Palette.FirstOrDefault(c => string.Equals(c.Hex, settings.Color, StringComparison.OrdinalIgnoreCase))
            ?? (settings.Color is not null && Color.TryParse(settings.Color, out _) ? new ColorOption(settings.Color.ToUpperInvariant()) : null);
    }

    public AccountId Id => _settings.Id;

    public string OriginalName { get; }

    public bool IsEnabled => _settings.IsEnabled;

    public string ProtocolText => _settings.Protocol == MailProtocol.Mock ? Strings.Protocol_Mock : _settings.Protocol.ToString();

    public string EnabledText => IsEnabled ? Strings.Accounts_StateEnabled : Strings.Accounts_StateDisabled;

    public string ToggleEnabledText => IsEnabled ? Strings.Accounts_Disable : Strings.Accounts_Enable;

    public IBrush MarkerBrush => SelectedColor?.Brush ?? Brushes.Gray;

    [ObservableProperty]
    public partial string DisplayName { get; set; }

    [ObservableProperty]
    public partial Option<AccessMode> SelectedAccessMode { get; set; }

    [ObservableProperty]
    public partial decimal? PollIntervalMinutes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkerBrush))]
    public partial ColorOption? SelectedColor { get; set; }

    internal string? Validate()
    {
        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            return Strings.Accounts_Error_NameRequired;
        }

        if (DisplayName.Trim().Length > 100)
        {
            return Strings.Accounts_Error_NameTooLong;
        }

        var minimum = (decimal)AccountSettings.MinimumPollInterval.TotalMinutes;
        if (PollIntervalMinutes is not { } minutes || minutes != decimal.Truncate(minutes) || minutes < minimum || minutes > 24 * 60)
        {
            return UiCulture.Format(Strings.Accounts_Error_PollInterval, minimum, 24 * 60);
        }

        return null;
    }

    internal AccountSettings BuildSettings() => _settings with
    {
        DisplayName = DisplayName.Trim(),
        AccessMode = SelectedAccessMode.Value,
        PollInterval = TimeSpan.FromMinutes((double)(PollIntervalMinutes ?? (decimal)_settings.PollInterval.TotalMinutes)),
        Color = SelectedColor?.Hex,
    };
}

internal static partial class AccountsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} updated from the accounts dialog")]
    public static partial void Updated(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId} removed with {Count} incomplete cleanup step(s)")]
    public static partial void CleanupIncomplete(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account action failed ({ErrorType})")]
    public static partial void Failed(ILogger logger, string errorType);
}
