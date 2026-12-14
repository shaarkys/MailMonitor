using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Pages of the import window.</summary>
internal enum ImportPage
{
    Source = 0,
    Preview = 1,
    Result = 2,
}

/// <summary>A localized notice line with its severity.</summary>
internal sealed record ImportNoticeLine(string Text, ImportNoticeSeverity Severity)
{
    public bool IsWarning => Severity == ImportNoticeSeverity.Warning;

    public bool IsError => Severity == ImportNoticeSeverity.Error;

    public bool IsInfo => Severity == ImportNoticeSeverity.Info;

    public static IReadOnlyList<ImportNoticeLine> From(IEnumerable<ImportNotice> notices) =>
        [.. notices
            .OrderByDescending(n => n.Severity)
            .Select(n => new ImportNoticeLine(DisplayFormat.ImportNotice(n), n.Severity))
            .DistinctBy(n => n.Text, StringComparer.Ordinal)];
}

/// <summary>A discovered (or browsed) import source.</summary>
internal sealed record ImportLocationItem(ImportSourceLocation Location, string Title, string PathText, bool IsDefault)
{
    public bool HasPath => PathText.Length > 0;

    public override string ToString() => Title;
}

/// <summary>An account of the import preview.</summary>
internal sealed partial class ImportAccountItem : ObservableObject
{
    public ImportAccountItem(ImportedAccountDraft draft)
    {
        Draft = draft;
        Name = DisplayTextSanitizer.CleanSingleLine(draft.Settings.DisplayName, 120);
        var server = draft.Settings.Server is { } endpoint
            ? DisplayTextSanitizer.CleanSingleLine(endpoint.Host, 120) + ":" + endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        Caption = server is null
            ? DisplayFormat.Protocol(draft.Settings.Protocol)
            : UiCulture.Format(Strings.Import_Account_Caption, DisplayFormat.Protocol(draft.Settings.Protocol), server, DisplayFormat.TransportSecurity(draft.Settings.Server!.Security));
        Notices = ImportNoticeLine.From(draft.Notices);
        AlternativeText = draft.Alternative is { } alternative ? DescribeAlternative(draft.Settings, alternative) : string.Empty;
        IsSelected = draft.IsSelectedByDefault;
    }

    public ImportedAccountDraft Draft { get; }

    public string Name { get; }

    public string Caption { get; }

    public IReadOnlyList<ImportNoticeLine> Notices { get; }

    public bool HasNotices => Notices.Count > 0;

    public bool RequiresPassword => Draft.RequiresPassword;

    public bool RequiresSignIn => Draft.RequiresSignIn;

    public bool SecurityUpgraded => Draft.SecurityUpgraded;

    public bool IsDuplicate => Draft.Status == ImportItemStatus.Duplicate;

    public bool NeedsReview => Draft.Status == ImportItemStatus.NeedsReview;

    /// <summary>For a duplicate, checking the item means "add it as a new account anyway".</summary>
    public string SelectText => IsDuplicate ? Strings.Import_AddAsNew : Strings.Import_Include;

    public bool HasAlternative => Draft.Alternative is not null;

    public string AlternativeText { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool UseAlternative { get; set; }

    private static string DescribeAlternative(AccountSettings primary, AccountSettings alternative)
    {
        if (alternative.Authentication.Kind != primary.Authentication.Kind && alternative.Authentication.Kind == AuthenticationKind.Password)
        {
            return UiCulture.Format(Strings.Import_Alternative_Password, DisplayFormat.Protocol(alternative.Protocol));
        }

        return alternative.Server is { } server
            ? UiCulture.Format(Strings.Import_Alternative_Server, DisplayFormat.TransportSecurity(server.Security), server.Port)
            : Strings.Import_Alternative_Other;
    }
}

/// <summary>A rule (or sender-list rule) of the import preview.</summary>
internal sealed partial class ImportRuleItem : ObservableObject
{
    public ImportRuleItem(ImportedRuleDraft draft)
    {
        Draft = draft;
        Name = DisplayTextSanitizer.CleanSingleLine(draft.Rule.Name, 120);
        Notices = ImportNoticeLine.From(draft.Notices);
        IsSelected = draft.IsSelectedByDefault;
    }

    public ImportedRuleDraft Draft { get; }

    public string Name { get; }

    public IReadOnlyList<ImportNoticeLine> Notices { get; }

    public bool HasNotices => Notices.Count > 0;

    public bool IsDuplicate => Draft.Status == ImportItemStatus.Duplicate;

    public string SelectText => IsDuplicate ? Strings.Import_AddAsNew : Strings.Import_Include;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// Import from PopMan or Thunderbird: choose a found (or browsed) source, preview every account, rule and setting with
/// its warnings, choose what to import, apply, and show the result. Nothing is written before "Import"; passwords are
/// never imported; rules always arrive in simulation mode.
/// </summary>
internal sealed partial class ImportViewModel : ObservableObject, IDisposable
{
    private readonly IImportService _import;
    private readonly IDialogService _dialogs;
    private readonly ILogger<ImportViewModel> _logger;
    private readonly IAccountService? _accounts;
    private readonly IRuleProcessingService? _rules;
    private CancellationTokenSource _cts = new();
    private ImportPlan? _plan;
    private bool _disposed;

    /// <param name="accounts">
    /// Existing accounts, used to give imported accounts without a source colour a palette colour that is not used yet.
    /// Optional: without it the palette is assigned from its start.
    /// </param>
    /// <param name="rules">
    /// Rule processing, asked to re-evaluate the cached messages after an import that added rules or accounts (the import
    /// writes the configuration directly). Optional.
    /// </param>
    public ImportViewModel(
        IImportService import,
        IDialogService dialogs,
        ILogger<ImportViewModel> logger,
        IAccountService? accounts = null,
        IRuleProcessingService? rules = null)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(logger);
        _import = import;
        _dialogs = dialogs;
        _logger = logger;
        _accounts = accounts;
        _rules = rules;
        Title = SourceTitle = SourceHelp = StatusText = ErrorText = ResultSummary = string.Empty;
    }

    /// <summary>Raised when the window should close.</summary>
    public event EventHandler? CloseRequested;

    public ImportSourceKind SourceKind { get; private set; }

    /// <summary>The applied result; null until "Import" succeeded.</summary>
    public ImportResult? Result { get; private set; }

    /// <summary>The discovery started by <see cref="Start"/> (for tests).</summary>
    public Task DiscoveryTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string SourceTitle { get; set; }

    [ObservableProperty]
    public partial string SourceHelp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSourcePage), nameof(IsPreviewPage), nameof(IsResultPage), nameof(CanGoBack), nameof(NextText), nameof(StepText))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    public partial ImportPage Page { get; set; }

    public bool IsSourcePage => Page == ImportPage.Source;

    public bool IsPreviewPage => Page == ImportPage.Preview;

    public bool IsResultPage => Page == ImportPage.Result;

    public bool CanGoBack => Page == ImportPage.Preview && !IsBusy;

    public string NextText => Page switch
    {
        ImportPage.Source => Strings.Import_Next,
        ImportPage.Preview => Strings.Import_Apply,
        _ => Strings.Common_Close,
    };

    public string StepText => UiCulture.Format(Strings.Import_Step, (int)Page + 1, 3);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(BrowseCommand))]
    public partial bool IsBusy { get; set; }

    public bool IsIdle => !IsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; set; }

    public bool HasStatus => StatusText.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; }

    public bool HasError => ErrorText.Length > 0;

    public ObservableCollection<ImportLocationItem> Locations { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial ImportLocationItem? SelectedLocation { get; set; }

    [ObservableProperty]
    public partial bool NoLocationsFound { get; set; }

    public IReadOnlyList<ImportNoticeLine> DiscoveryNotices { get; private set; } = [];

    public ObservableCollection<ImportAccountItem> Accounts { get; } = [];

    public ObservableCollection<ImportRuleItem> Rules { get; } = [];

    public bool HasAccounts => Accounts.Count > 0;

    public bool HasRules => Rules.Count > 0;

    public IReadOnlyList<ImportNoticeLine> PlanNotices { get; private set; } = [];

    public bool HasPlanNotices => PlanNotices.Count > 0;

    public IReadOnlyList<ImportNoticeLine> UnsupportedItems { get; private set; } = [];

    public bool HasUnsupported => UnsupportedItems.Count > 0;

    public bool HasGeneralSettings => _plan?.GeneralSettings is { HasChanges: true };

    public IReadOnlyList<ImportNoticeLine> GeneralSettingsNotices { get; private set; } = [];

    [ObservableProperty]
    public partial bool ApplyGeneralSettings { get; set; }

    [ObservableProperty]
    public partial string ResultSummary { get; set; }

    public IReadOnlyList<string> AttentionAccounts { get; private set; } = [];

    public bool HasAttentionAccounts => AttentionAccounts.Count > 0;

    public IReadOnlyList<ImportNoticeLine> ResultNotices { get; private set; } = [];

    public bool HasResultNotices => ResultNotices.Count > 0;

    /// <summary>True when the user asked to open the accounts window after closing (to add passwords or sign in).</summary>
    public bool OpenAccountsAfterClose { get; private set; }

    /// <summary>Starts the flow for <paramref name="source"/>: shows the source page and discovers known locations.</summary>
    public void Start(ImportSourceKind source)
    {
        SourceKind = source;
        Title = source == ImportSourceKind.PopMan ? Strings.Import_Title_PopMan : Strings.Import_Title_Thunderbird;
        SourceTitle = source == ImportSourceKind.PopMan ? Strings.Import_Source_PopManTitle : Strings.Import_Source_ThunderbirdTitle;
        SourceHelp = source == ImportSourceKind.PopMan ? Strings.Import_Source_PopManHelp : Strings.Import_Source_ThunderbirdHelp;
        Page = ImportPage.Source;
        DiscoveryTask = DiscoverAsync();
    }

    private async Task DiscoverAsync()
    {
        IsBusy = true;
        StatusText = Strings.Import_Discovering;
        ErrorText = string.Empty;
        try
        {
            var discovery = await _import.DiscoverAsync(_cts.Token).ConfigureAwait(true);
            Locations.Clear();
            foreach (var location in discovery.Candidates.Where(c => c.Source == SourceKind).OrderByDescending(c => c.IsDefault))
            {
                Locations.Add(CreateLocation(location));
            }

            DiscoveryNotices = ImportNoticeLine.From(discovery.Notices.Concat(discovery.Candidates.Where(c => c.Source == SourceKind).SelectMany(c => c.Notices)));
            OnPropertyChanged(nameof(DiscoveryNotices));
            SelectedLocation ??= Locations.FirstOrDefault();
            NoLocationsFound = Locations.Count == 0;
            ImportLog.Discovered(_logger, SourceKind, Locations.Count);
        }
        catch (OperationCanceledException)
        {
            // Window closed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportLog.DiscoveryFailed(_logger, ex.GetType().Name);
            NoLocationsFound = Locations.Count == 0;
            ErrorText = Strings.Import_Error_Discovery;
        }
        finally
        {
            StatusText = string.Empty;
            IsBusy = false;
        }
    }

    private static ImportLocationItem CreateLocation(ImportSourceLocation location)
    {
        var path = location.Kind == ImportLocationKind.PopManRegistry ? string.Empty : DisplayTextSanitizer.CleanSingleLine(location.Path ?? location.DataFolder ?? string.Empty, 260);
        var kind = location.Kind switch
        {
            ImportLocationKind.PopManIniFile => Strings.Import_Location_PopManIni,
            ImportLocationKind.PopManProgramFolder => Strings.Import_Location_PopManFolder,
            ImportLocationKind.PopManRegistry => Strings.Import_Location_PopManRegistry,
            ImportLocationKind.PopManDataFolder => Strings.Import_Location_PopManDataFolder,
            _ => Strings.Import_Location_ThunderbirdProfile,
        };
        var label = string.IsNullOrWhiteSpace(location.Label) ? null : DisplayTextSanitizer.CleanSingleLine(location.Label, 80);
        var title = label is null ? kind : UiCulture.Format(Strings.Import_Location_Labelled, kind, label);
        if (location.IsDefault)
        {
            title = UiCulture.Format(Strings.Import_Location_Default, title);
        }

        return new ImportLocationItem(location, title, path, location.IsDefault);
    }

    private bool CanBrowse() => !IsBusy && Page == ImportPage.Source;

    [RelayCommand(CanExecute = nameof(CanBrowse))]
    private async Task BrowseAsync()
    {
        string? path;
        try
        {
            path = SourceKind == ImportSourceKind.PopMan
                ? await _dialogs.PickFileAsync(Strings.Import_Browse_PopManTitle, Strings.Import_Browse_PopManType, ["*.ini"]).ConfigureAwait(true)
                : await _dialogs.PickFolderAsync(Strings.Import_Browse_ThunderbirdTitle).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportLog.BrowseFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Import_Error_Browse;
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var location = SourceKind == ImportSourceKind.PopMan
            ? ImportSourceLocation.ForPopManIniFile(path)
            : ImportSourceLocation.ForThunderbirdProfile(path);
        var item = CreateLocation(location with { Label = Strings.Import_Location_Chosen });
        Locations.Add(item);
        SelectedLocation = item;
        NoLocationsFound = false;
        ErrorText = string.Empty;
    }

    private bool CanNext() => !IsBusy && (Page != ImportPage.Source || SelectedLocation is not null);

    [RelayCommand(CanExecute = nameof(CanNext))]
    private async Task NextAsync()
    {
        switch (Page)
        {
            case ImportPage.Source:
                await ReadAsync().ConfigureAwait(true);
                break;
            case ImportPage.Preview:
                await ApplyAsync().ConfigureAwait(true);
                break;
            default:
                CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private bool CanBack() => CanGoBack;

    [RelayCommand(CanExecute = nameof(CanBack))]
    private void Back()
    {
        ErrorText = string.Empty;
        Page = ImportPage.Source;
    }

    [RelayCommand]
    private void OpenAccounts()
    {
        OpenAccountsAfterClose = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reads the selected source into a preview. Nothing is written.</summary>
    internal async Task ReadAsync()
    {
        if (SelectedLocation is not { } selected)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = Strings.Import_Reading;
        try
        {
            var plan = await _import.ReadAsync(selected.Location, options: null, _cts.Token).ConfigureAwait(true);
            ShowPlan(plan);
            Page = ImportPage.Preview;
            ImportLog.Read(_logger, SourceKind, plan.Accounts.Count, plan.Rules.Count);
        }
        catch (OperationCanceledException)
        {
            // Window closed.
        }
        catch (ImportSourceException ex)
        {
            ImportLog.ReadFailed(_logger, ex.Code);
            ErrorText = UiCulture.Format(Strings.Import_Error_Read, DisplayFormat.ImportNotice(ImportNotice.Error(ex.Code)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportLog.ReadFailed(_logger, ex.GetType().Name);
            ErrorText = UiCulture.Format(Strings.Import_Error_Read, Strings.Import_Notice_Other);
        }
        finally
        {
            StatusText = string.Empty;
            IsBusy = false;
        }
    }

    private void ShowPlan(ImportPlan plan)
    {
        _plan = plan;
        Accounts.Clear();
        foreach (var account in plan.Accounts)
        {
            Accounts.Add(new ImportAccountItem(account));
        }

        Rules.Clear();
        foreach (var rule in plan.Rules)
        {
            Rules.Add(new ImportRuleItem(rule));
        }

        PlanNotices = ImportNoticeLine.From(plan.Notices);
        UnsupportedItems =
        [
            .. plan.Unsupported.Select(u => new ImportNoticeLine(
                UiCulture.Format(Strings.Import_Unsupported_Item, DisplayTextSanitizer.CleanSingleLine(u.Name, 80), DisplayFormat.ImportNotice(u.Reason)),
                u.Reason.Severity)),
        ];
        GeneralSettingsNotices = ImportNoticeLine.From(plan.GeneralSettings?.Notices ?? []);
        ApplyGeneralSettings = plan.GeneralSettings is { HasChanges: true };
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(PlanNotices));
        OnPropertyChanged(nameof(HasPlanNotices));
        OnPropertyChanged(nameof(UnsupportedItems));
        OnPropertyChanged(nameof(HasUnsupported));
        OnPropertyChanged(nameof(HasGeneralSettings));
        OnPropertyChanged(nameof(GeneralSettingsNotices));
    }

    /// <summary>The selection the user made in the preview.</summary>
    internal ImportSelection BuildSelection()
    {
        var accounts = Accounts.Where(a => a.IsSelected).ToList();
        var rules = Rules.Where(r => r.IsSelected).ToList();
        var duplicates = new Dictionary<string, ImportDuplicateAction>(StringComparer.Ordinal);
        foreach (var item in accounts.Where(a => a.IsDuplicate))
        {
            duplicates[item.Draft.ItemId] = ImportDuplicateAction.AddAsNew;
        }

        foreach (var item in rules.Where(r => r.IsDuplicate))
        {
            duplicates[item.Draft.ItemId] = ImportDuplicateAction.AddAsNew;
        }

        return new ImportSelection
        {
            AccountItemIds = accounts.Select(a => a.Draft.ItemId).ToHashSet(StringComparer.Ordinal),
            UseAlternativeFor = accounts.Where(a => a.UseAlternative && a.HasAlternative).Select(a => a.Draft.ItemId).ToHashSet(StringComparer.Ordinal),
            RuleItemIds = rules.Select(r => r.Draft.ItemId).ToHashSet(StringComparer.Ordinal),
            ApplyGeneralSettings = ApplyGeneralSettings && HasGeneralSettings,
            DuplicateActions = duplicates,
        };
    }

    private async Task ApplyAsync()
    {
        if (_plan is not { } plan)
        {
            return;
        }

        var selection = BuildSelection();
        if (selection.AccountItemIds.Count == 0 && selection.RuleItemIds.Count == 0 && !selection.ApplyGeneralSettings)
        {
            ErrorText = Strings.Import_Error_NothingSelected;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = Strings.Import_Applying;
        try
        {
            plan = await WithDefaultColorsAsync(plan, selection.AccountItemIds, _cts.Token).ConfigureAwait(true);
            var result = await _import.ApplyAsync(plan, selection, _cts.Token).ConfigureAwait(true);
            if (result.ImportedRuleCount > 0 || result.ImportedAccountCount > 0)
            {
                // Highlights and categories of imported rules appear without waiting for new mail.
                _rules?.RequestRecompute();
            }

            ShowResult(plan, result);
            Page = ImportPage.Result;
            ImportLog.Applied(_logger, SourceKind, result.ImportedAccountCount, result.ImportedRuleCount);
        }
        catch (OperationCanceledException)
        {
            // Window closed.
        }
        catch (ImportSourceChangedException)
        {
            ImportLog.ApplyFailed(_logger, nameof(ImportSourceChangedException));
            ErrorText = Strings.Import_Error_SourceChanged;
            Page = ImportPage.Source;
        }
        catch (ImportSourceException ex)
        {
            ImportLog.ApplyFailed(_logger, ex.Code);
            ErrorText = UiCulture.Format(Strings.Import_Error_Apply, DisplayFormat.ImportNotice(ImportNotice.Error(ex.Code)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImportLog.ApplyFailed(_logger, ex.GetType().Name);
            ErrorText = UiCulture.Format(Strings.Import_Error_Apply, Strings.Import_Notice_Other);
        }
        finally
        {
            StatusText = string.Empty;
            IsBusy = false;
        }
    }

    /// <summary>
    /// Gives every account draft without a colour (PopMan without a custom colour, Thunderbird) a palette colour: the
    /// least used one among the existing accounts and the drafts coloured so far, so imported accounts are told apart.
    /// A colour from the source is kept. Only selected drafts are coloured (so they get consecutive palette colours); the
    /// alternative settings of a draft get the same colour.
    /// </summary>
    internal async Task<ImportPlan> WithDefaultColorsAsync(ImportPlan plan, IReadOnlySet<string> selectedItemIds, CancellationToken cancellationToken)
    {
        if (plan.Accounts.All(d => d.Settings.Color is not null || !selectedItemIds.Contains(d.ItemId)))
        {
            return plan;
        }

        var used = new List<string?>();
        if (_accounts is not null)
        {
            try
            {
                var existing = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(true);
                used.AddRange(existing.Select(a => a.Color));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // Colours are cosmetic: continue with the palette from its start.
                ImportLog.ColorAccountsFailed(_logger, ex.GetType().Name);
            }
        }

        used.AddRange(plan.Accounts.Select(d => d.Settings.Color).Where(c => c is not null));
        var drafts = new List<ImportedAccountDraft>(plan.Accounts.Count);
        foreach (var draft in plan.Accounts)
        {
            if (draft.Settings.Color is not null || !selectedItemIds.Contains(draft.ItemId))
            {
                drafts.Add(draft);
                continue;
            }

            var color = AccountColorPalette.NextColor(used);
            used.Add(color);
            drafts.Add(draft with
            {
                Settings = draft.Settings with { Color = color },
                Alternative = draft.Alternative is { } alternative && alternative.Color is null ? alternative with { Color = color } : draft.Alternative,
            });
        }

        return plan with { Accounts = drafts };
    }

    private void ShowResult(ImportPlan plan, ImportResult result)
    {
        Result = result;
        var skipped = result.Accounts.Count(a => a.Outcome is ImportItemOutcome.SkippedDuplicate or ImportItemOutcome.Invalid)
            + result.Rules.Count(r => r.Outcome is ImportItemOutcome.SkippedDuplicate or ImportItemOutcome.Invalid);
        ResultSummary = UiCulture.Format(Strings.Import_Result_Summary, result.ImportedAccountCount, result.ImportedRuleCount, skipped);
        if (result.GeneralSettingsApplied)
        {
            ResultSummary += " " + Strings.Import_Result_SettingsApplied;
        }

        var drafts = plan.Accounts.ToDictionary(a => a.ItemId, StringComparer.Ordinal);
        var alternatives = Accounts.Where(i => i.UseAlternative && i.HasAlternative).Select(i => i.Draft.ItemId).ToHashSet(StringComparer.Ordinal);
        var attention = new List<string>();
        foreach (var item in result.Accounts.Where(a => a.Outcome == ImportItemOutcome.Imported))
        {
            if (!drafts.TryGetValue(item.ItemId, out var draft))
            {
                continue;
            }

            var settings = alternatives.Contains(item.ItemId) && draft.Alternative is { } alternative ? alternative : draft.Settings;
            var name = DisplayTextSanitizer.CleanSingleLine(settings.DisplayName, 120);
            if (settings.Authentication.Kind == AuthenticationKind.OAuth2)
            {
                attention.Add(UiCulture.Format(Strings.Import_Result_NeedsSignIn, name));
            }
            else if (settings.Authentication.Kind == AuthenticationKind.Password)
            {
                // Passwords are never imported.
                attention.Add(UiCulture.Format(Strings.Import_Result_NeedsPassword, name));
            }
        }

        AttentionAccounts = attention;
        ResultNotices = ImportNoticeLine.From(result.Notices
            .Concat(result.Accounts.Where(a => a.Outcome == ImportItemOutcome.Invalid).SelectMany(a => a.Notices))
            .Concat(result.Rules.Where(r => r.Outcome == ImportItemOutcome.Invalid).SelectMany(r => r.Notices)));
        OnPropertyChanged(nameof(AttentionAccounts));
        OnPropertyChanged(nameof(HasAttentionAccounts));
        OnPropertyChanged(nameof(ResultNotices));
        OnPropertyChanged(nameof(HasResultNotices));
    }

    /// <summary>Cancels running work (window closed).</summary>
    public void CancelWork()
    {
        if (!_disposed)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }
}

internal static partial class ImportLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Import discovery for {Source} found {Count} location(s)")]
    public static partial void Discovered(ILogger logger, ImportSourceKind source, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Import discovery failed ({ErrorType})")]
    public static partial void DiscoveryFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Choosing an import source failed ({ErrorType})")]
    public static partial void BrowseFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Import preview of {Source}: {Accounts} account(s), {Rules} rule(s)")]
    public static partial void Read(ILogger logger, ImportSourceKind source, int accounts, int rules);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the import source failed ({Code})")]
    public static partial void ReadFailed(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Import from {Source} applied: {Accounts} account(s), {Rules} rule(s)")]
    public static partial void Applied(ILogger logger, ImportSourceKind source, int accounts, int rules);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Applying the import failed ({Code})")]
    public static partial void ApplyFailed(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the accounts for import colours failed ({ErrorType})")]
    public static partial void ColorAccountsFailed(ILogger logger, string errorType);
}
