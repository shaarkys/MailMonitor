using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>What the rule editor needs from its window: accounts, safeguard limits and an optional folder loader.</summary>
/// <param name="Accounts">The configured accounts (scope choices).</param>
/// <param name="DestructiveCap">
/// <c>general.maxDestructiveRuleActionsPerRun</c>: the most destructive rule actions per account and run (shown in the warning).
/// </param>
/// <param name="ReportSpamSupported">At least one account's provider can report spam; otherwise the action is not offered.</param>
/// <param name="Options">Evaluator limits (regex timeout, pattern length) used for validation.</param>
/// <param name="LoadFolders">Lists the folders of one account (user-initiated; may contact the server); null hides the picker.</param>
internal sealed record RuleEditorContext(
    IReadOnlyList<AccountSettings> Accounts,
    int DestructiveCap,
    bool ReportSpamSupported,
    RuleEvaluatorOptions Options,
    Func<AccountSettings, CancellationToken, Task<IReadOnlyList<MailFolder>>>? LoadFolders = null);

/// <summary>An account in the "applies to" list of a rule.</summary>
internal sealed partial class AccountScopeChoice : ObservableObject
{
    private readonly Action? _changed;

    public AccountScopeChoice(AccountSettings account, string? color, bool isSelected, Action changed)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(changed);
        Account = account;
        Name = DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100);
        Brush = AccountColorBrushes.Parse(color) is { } parsed ? new ImmutableSolidColorBrush(parsed) : AccountColorBrushes.Neutral;
        IsSelected = isSelected;
        _changed = changed;
    }

    public AccountSettings Account { get; }

    public AccountId Id => Account.Id;

    public string Name { get; }

    public IBrush Brush { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _changed?.Invoke();
}

/// <summary>
/// Editor of one rule (detail pane of the rules window). Conditions are a root group (all / any / none) with condition rows
/// and one level of nested groups; actions are one switch per kind, destructive actions a single choice that needs an
/// explicit authorization. Dirty tracking compares the rule the editor would save with the one it would save right after
/// loading, so a rule that only differs in normalization is not reported as changed. Unchanged conditions and actions are
/// saved exactly as loaded, so renaming a rule does not change its content fingerprint (rule ledger).
/// </summary>
internal sealed partial class RuleEditorViewModel : ObservableObject
{
    /// <summary>Separator of several categories in the category box.</summary>
    public const char CategorySeparator = ';';

    private readonly RuleEditorContext _context;
    private readonly IReadOnlyList<AccountId> _unknownScopeAccounts;
    private bool _loading = true;
    private bool _conditionsTouched;
    private string _baselineKey = string.Empty;
    private Option<RuleGroupChoice> _rootMode;
    private Option<RuleActionKind?> _selectedDestructive;

    public RuleEditorViewModel(MailRule rule, RuleEditorContext context, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        Original = rule;
        IsNew = isNew;
        Palette = AccountsViewModel.Palette;

        Name = rule.Name ?? string.Empty;
        IsEnabled = rule.IsEnabled;
        StopProcessing = rule.StopProcessing;
        IsActiveMode = rule.Mode == RuleExecutionMode.Active;

        // Scope: unknown (removed) accounts stay in the scope, so the rule never silently widens to all accounts.
        var scope = (rule.AccountScope ?? []).ToHashSet();
        var colors = AccountColorPalette.ResolveAccounts(context.Accounts);
        foreach (var account in context.Accounts)
        {
            AccountChoices.Add(new AccountScopeChoice(account, colors.GetValueOrDefault(account.Id), scope.Contains(account.Id), OnEdited));
        }

        _unknownScopeAccounts = [.. scope.Where(id => context.Accounts.All(a => a.Id != id))];
        AppliesToAllAccounts = scope.Count == 0;

        // Conditions
        RootModeOptions = RuleEditorCatalog.GroupChoices(root: true);
        var conditions = rule.Conditions ?? new RuleConditionGroup();
        IsConditionTreeTooComplex = !RuleEditorCatalog.IsRepresentable(conditions);
        ComplexConditionsText = IsConditionTreeTooComplex ? RuleText.Conditions(conditions, maxLength: 2000) : string.Empty;
        _rootMode = RootModeOptions.First(o => o.Value == (IsConditionTreeTooComplex ? RuleGroupChoice.All : RuleEditorCatalog.ChoiceOf(conditions)));
        if (!IsConditionTreeTooComplex)
        {
            foreach (var condition in conditions.Conditions ?? [])
            {
                if (condition is not null)
                {
                    Conditions.Add(new ConditionRowViewModel(condition, context.Options, OnConditionsEdited));
                }
            }

            foreach (var group in conditions.Groups ?? [])
            {
                if (group is not null)
                {
                    Groups.Add(new ConditionGroupViewModel(group, context.Options, OnConditionsEdited));
                }
            }

            if (isNew && Conditions.Count == 0 && Groups.Count == 0)
            {
                Conditions.Add(new ConditionRowViewModel(null, context.Options, OnConditionsEdited));
            }
        }

        // Actions
        var actions = (rule.Actions ?? []).Where(a => a is not null).ToList();
        var highlight = actions.FirstOrDefault(a => a.Kind == RuleActionKind.Highlight);
        Highlight = highlight is not null;
        HighlightColor = highlight?.Argument ?? AccountColorPalette.Colors[0];
        var categories = actions.Where(a => a.Kind == RuleActionKind.AssignCategory).Select(a => a.Argument ?? string.Empty).ToList();
        AssignCategory = categories.Count > 0;
        CategoryText = string.Join(CategorySeparator + " ", categories);
        SuppressNotification = actions.Any(a => a.Kind == RuleActionKind.SuppressNotification);
        var sound = actions.FirstOrDefault(a => a.Kind == RuleActionKind.PlaySound);
        PlaySound = sound is not null;
        SoundName = sound?.Argument ?? string.Empty;
        Flag = actions.Any(a => a.Kind == RuleActionKind.Flag);
        MarkRead = actions.Any(a => a.Kind == RuleActionKind.MarkRead);
        Protect = actions.Any(a => a.Kind == RuleActionKind.Protect);
        MarkForDeletion = actions.Any(a => a.Kind == RuleActionKind.MarkForDeletion);

        var destructive = actions.FirstOrDefault(a => a.IsDestructive);
        DestructiveOptions =
        [
            new(null, Strings.RuleEditor_DestructiveNone),
            new(RuleActionKind.MoveToTrash, Strings.RuleAction_MoveToTrash),
            new(RuleActionKind.MoveToFolder, Strings.RuleAction_MoveToFolder),
            .. context.ReportSpamSupported || destructive?.Kind == RuleActionKind.ReportSpam
                ? [new Option<RuleActionKind?>(RuleActionKind.ReportSpam, Strings.RuleAction_ReportSpam)]
                : Array.Empty<Option<RuleActionKind?>>(),
        ];
        _selectedDestructive = DestructiveOptions.FirstOrDefault(o => o.Value == destructive?.Kind) ?? DestructiveOptions[0];
        MoveFolder = destructive?.Kind == RuleActionKind.MoveToFolder ? destructive.Argument ?? string.Empty : string.Empty;
        DestructiveAuthorized = rule.DestructiveActionsAuthorized;
        FolderStatus = string.Empty;

        _loading = false;
        _baselineKey = KeyOf(BuildRule());
        Revalidate();
    }

    /// <summary>The rule as stored (or as created, for a new rule); the editor never changes it.</summary>
    public MailRule Original { get; private set; }

    public Guid Id => Original.Id;

    /// <summary>A rule that is not saved yet (New, Duplicate, Create from message).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    public partial bool IsNew { get; private set; }

    /// <summary>Raised after any edit (the window re-evaluates its Save command).</summary>
    public event EventHandler? Edited;

    // ----- General ---------------------------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListName), nameof(AutomationName))]
    public partial string Name { get; set; }

    /// <summary>Enabled state; for a saved rule the rules window stores a change at once (list checkbox).</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool StopProcessing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSimulationMode), nameof(ModeBadgeText), nameof(ShowsSimulationServerNote))]
    public partial bool IsActiveMode { get; set; }

    public bool IsSimulationMode
    {
        get => !IsActiveMode;
        set => IsActiveMode = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppliesToSelectedAccounts))]
    public partial bool AppliesToAllAccounts { get; set; }

    public bool AppliesToSelectedAccounts
    {
        get => !AppliesToAllAccounts;
        set => AppliesToAllAccounts = !value;
    }

    public ObservableCollection<AccountScopeChoice> AccountChoices { get; } = [];

    /// <summary>The scope names accounts that no longer exist (kept so the rule does not apply to every account).</summary>
    public bool HasUnknownScopeAccounts => _unknownScopeAccounts.Count > 0;

    public string UnknownScopeAccountsText => UiCulture.Format(Strings.RuleEditor_UnknownScopeAccounts, _unknownScopeAccounts.Count);

    // ----- Conditions ------------------------------------------------------------------------------------------------

    public IReadOnlyList<Option<RuleGroupChoice>> RootModeOptions { get; }

    public Option<RuleGroupChoice> RootMode
    {
        get => _rootMode;
        set
        {
            if (value is null || value == _rootMode)
            {
                OnPropertyChanged();
                return;
            }

            _rootMode = value;
            OnPropertyChanged();
            OnConditionsEdited();
        }
    }

    public ObservableCollection<ConditionRowViewModel> Conditions { get; } = [];

    public ObservableCollection<ConditionGroupViewModel> Groups { get; } = [];

    /// <summary>
    /// The stored conditions are nested deeper than the editor shows (imported rules); they are kept unchanged and shown as
    /// text until the user replaces them.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsConditionEditor))]
    public partial bool IsConditionTreeTooComplex { get; private set; }

    public bool ShowsConditionEditor => !IsConditionTreeTooComplex;

    public string ComplexConditionsText { get; }

    [RelayCommand]
    private void AddCondition()
    {
        Conditions.Add(new ConditionRowViewModel(null, _context.Options, OnConditionsEdited));
        OnConditionsEdited();
    }

    [RelayCommand]
    private void RemoveCondition(ConditionRowViewModel? row)
    {
        if (row is not null && Conditions.Remove(row))
        {
            OnConditionsEdited();
        }
    }

    [RelayCommand]
    private void AddGroup()
    {
        Groups.Add(new ConditionGroupViewModel(null, _context.Options, OnConditionsEdited));
        OnConditionsEdited();
    }

    [RelayCommand]
    private void RemoveGroup(ConditionGroupViewModel? group)
    {
        if (group is not null && Groups.Remove(group))
        {
            OnConditionsEdited();
        }
    }

    /// <summary>Discards conditions the editor cannot show and starts with one empty condition.</summary>
    [RelayCommand]
    private void ReplaceComplexConditions()
    {
        IsConditionTreeTooComplex = false;
        Conditions.Clear();
        Groups.Clear();
        Conditions.Add(new ConditionRowViewModel(null, _context.Options, OnConditionsEdited));
        OnConditionsEdited();
    }

    // ----- Actions ---------------------------------------------------------------------------------------------------

    /// <summary>Preset highlight colours (the account palette).</summary>
    public IReadOnlyList<ColorOption> Palette { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SwatchBrush), nameof(HasSwatch))]
    public partial bool Highlight { get; set; }

    /// <summary>Highlight colour as #RRGGBB (palette or typed).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HighlightPreviewBrush), nameof(SwatchBrush), nameof(HasSwatch))]
    public partial string HighlightColor { get; set; }

    /// <summary>Preview of the typed colour; null while it is not a valid #RRGGBB colour.</summary>
    public IBrush? HighlightPreviewBrush =>
        AccountColorBrushes.Parse(HighlightColor) is { } color ? new ImmutableSolidColorBrush(color) : null;

    [RelayCommand]
    private void SelectColor(ColorOption? option)
    {
        if (option is not null)
        {
            HighlightColor = option.Hex;
            Highlight = true;
        }
    }

    [ObservableProperty]
    public partial bool AssignCategory { get; set; }

    /// <summary>Category name; several categories are separated by <see cref="CategorySeparator"/>.</summary>
    [ObservableProperty]
    public partial string CategoryText { get; set; }

    [ObservableProperty]
    public partial bool SuppressNotification { get; set; }

    [ObservableProperty]
    public partial bool PlaySound { get; set; }

    /// <summary>Optional sound name (never a file path); empty = as in Settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSound))]
    public partial string SoundName { get; set; }

    public IReadOnlyList<Option<string?>> RuleSoundOptions { get; } = SoundOptions.Rule();

    /// <summary><see cref="SoundName"/> as a choice; an unknown stored name is kept until another sound is picked.</summary>
    public Option<string?> SelectedSound
    {
        get => SoundOptions.Find(RuleSoundOptions, string.IsNullOrWhiteSpace(SoundName) ? null : SoundName.Trim());
        set
        {
            if (value is not null && value != SelectedSound)
            {
                SoundName = value.Value ?? string.Empty;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSimulationServerNote))]
    public partial bool Flag { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSimulationServerNote))]
    public partial bool MarkRead { get; set; }

    [ObservableProperty]
    public partial bool Protect { get; set; }

    /// <summary>Local action: mark the message for deletion in this app (not destructive, no authorization needed).</summary>
    [ObservableProperty]
    public partial bool MarkForDeletion { get; set; }

    public IReadOnlyList<Option<RuleActionKind?>> DestructiveOptions { get; }

    /// <summary>
    /// The one destructive action (only one per message is ever executed). Choosing another kind withdraws the
    /// authorization: authorizing "move to Trash" never carries over to "report as spam".
    /// </summary>
    public Option<RuleActionKind?> SelectedDestructive
    {
        get => _selectedDestructive;
        set
        {
            if (value is null || value == _selectedDestructive)
            {
                OnPropertyChanged();
                return;
            }

            _selectedDestructive = value;
            OnPropertyChanged();
            if (!_loading)
            {
                DestructiveAuthorized = false;
            }

            OnPropertyChanged(nameof(HasDestructive));
            OnPropertyChanged(nameof(IsMoveToFolder));
            OnPropertyChanged(nameof(AuthorizationText));
            OnPropertyChanged(nameof(DestructiveWarningText));
            OnPropertyChanged(nameof(ShowsSimulationServerNote));
            OnPropertyChanged(nameof(HasDestructiveBadge));
            OnPropertyChanged(nameof(IsDestructiveBadgeWarning));
            OnEdited();
        }
    }

    public bool HasDestructive => _selectedDestructive.Value is not null;

    public bool IsMoveToFolder => _selectedDestructive.Value == RuleActionKind.MoveToFolder;

    [ObservableProperty]
    public partial string MoveFolder { get; set; }

    [ObservableProperty]
    public partial bool DestructiveAuthorized { get; set; }

    /// <summary>The authorization checkbox text, naming what the rule will do.</summary>
    public string AuthorizationText => _selectedDestructive.Value switch
    {
        RuleActionKind.MoveToFolder => Strings.RuleEditor_Authorize_MoveToFolder,
        RuleActionKind.ReportSpam => Strings.RuleEditor_Authorize_ReportSpam,
        _ => Strings.RuleEditor_Authorize_MoveToTrash,
    };

    /// <summary>The warning next to the authorization: what happens, the per-run cap and the safeguards.</summary>
    public string DestructiveWarningText
    {
        get
        {
            var text = UiCulture.Format(Strings.RuleEditor_DestructiveWarning, _context.DestructiveCap);
            return _selectedDestructive.Value == RuleActionKind.MoveToTrash ? text + " " + Strings.RuleEditor_DestructiveTrashNote : text;
        }
    }

    /// <summary>In simulation mode server actions are only recorded in the history.</summary>
    public bool ShowsSimulationServerNote => !IsActiveMode && (Flag || MarkRead || HasDestructive);

    // Folder picker for "move to folder": needs exactly one account in scope (folder IDs are per account).
    public ObservableCollection<MailFolder> FolderChoices { get; } = [];

    [ObservableProperty]
    public partial MailFolder? SelectedFolderChoice { get; set; }

    [ObservableProperty]
    public partial string FolderStatus { get; private set; }

    public bool CanPickFolders => _context.LoadFolders is not null;

    public bool HasFolderChoices => FolderChoices.Count > 0;

    partial void OnSelectedFolderChoiceChanged(MailFolder? value)
    {
        if (value is not null)
        {
            MoveFolder = value.Id;
        }
    }

    [RelayCommand]
    private async Task LoadFoldersAsync()
    {
        if (_context.LoadFolders is null)
        {
            return;
        }

        var scoped = AppliesToAllAccounts
            ? _context.Accounts
            : [.. AccountChoices.Where(c => c.IsSelected).Select(c => c.Account)];
        if (scoped.Count != 1)
        {
            FolderStatus = Strings.RuleEditor_FoldersNeedOneAccount;
            return;
        }

        FolderStatus = Strings.RuleEditor_FoldersLoading;
        try
        {
            var folders = await _context.LoadFolders(scoped[0], CancellationToken.None).ConfigureAwait(true);
            FolderChoices.Clear();
            foreach (var folder in folders.Where(f => f.Kind == FolderKind.Folder).OrderBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                FolderChoices.Add(folder);
            }

            OnPropertyChanged(nameof(HasFolderChoices));
            FolderStatus = FolderChoices.Count == 0 ? Strings.RuleEditor_FoldersNone : string.Empty;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The window logs nothing here: the loader (rules window) logs the category of the failure.
            FolderStatus = Strings.RuleEditor_FoldersFailed;
        }
    }

    // ----- List presentation -----------------------------------------------------------------------------------------

    public string ListName => string.IsNullOrWhiteSpace(Name) ? Strings.Rules_Unnamed : DisplayTextSanitizer.CleanSingleLine(Name, 200);

    public string AutomationName => ListName;

    public string ModeBadgeText => IsActiveMode ? Strings.Rules_Badge_Active : Strings.Rules_Badge_Simulation;

    public bool HasDestructiveBadge => HasDestructive;

    /// <summary>"Moves mail", or "Moves mail (not authorized)" while the authorization is missing.</summary>
    public string DestructiveBadgeText => DestructiveAuthorized ? Strings.Rules_Badge_Destructive : Strings.Rules_Badge_DestructiveNotAuthorized;

    /// <summary>The destructive badge is shown as a warning only when the rule may really move mail.</summary>
    public bool IsDestructiveBadgeWarning => HasDestructive && DestructiveAuthorized;

    /// <summary>Highlight swatch in the list; null when the rule does not highlight (or its colour is invalid).</summary>
    public IBrush? SwatchBrush => Highlight ? HighlightPreviewBrush : null;

    public bool HasSwatch => SwatchBrush is not null;

    /// <summary>Actions of the rule as the editor would save it (list caption).</summary>
    [ObservableProperty]
    public partial string ListCaption { get; private set; } = string.Empty;

    // ----- Validation and dirty state --------------------------------------------------------------------------------

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<string> Notices { get; } = [];

    public bool HasErrors => Errors.Count > 0;

    public bool HasNotices => Notices.Count > 0;

    /// <summary>Unsaved edits (always true for a rule that was never saved).</summary>
    public bool IsDirty => IsNew || KeyOf(BuildRule()) != _baselineKey;

    /// <summary>
    /// The rule as it would be saved. Unchanged conditions, actions and scope are taken over from <see cref="Original"/>
    /// unchanged (same fingerprint); the authorization is kept only while a destructive action is chosen.
    /// </summary>
    public MailRule BuildRule()
    {
        var conditions = _conditionsTouched || IsNew ? BuildConditions() : Original.Conditions;
        IReadOnlyList<RuleAction> actions = BuildActions();
        if (SameActions(actions, Original.Actions))
        {
            actions = Original.Actions;
        }

        IReadOnlyList<AccountId> scope = AppliesToAllAccounts
            ? []
            : [.. AccountChoices.Where(c => c.IsSelected).Select(c => c.Id), .. _unknownScopeAccounts];
        if ((Original.AccountScope ?? []).ToHashSet().SetEquals(scope) && (Original.AccountScope?.Count ?? 0) == scope.Count)
        {
            scope = Original.AccountScope ?? [];
        }

        return Original with
        {
            Name = (Name ?? string.Empty).Trim(),
            IsEnabled = IsEnabled,
            StopProcessing = StopProcessing,
            Mode = IsActiveMode ? RuleExecutionMode.Active : RuleExecutionMode.Simulation,
            DestructiveActionsAuthorized = HasDestructive && DestructiveAuthorized,
            AccountScope = scope,
            Conditions = conditions,
            Actions = actions,
        };
    }

    /// <summary>Recomputes the localized errors and safety notices; true when the rule can be saved.</summary>
    public bool Revalidate()
    {
        var errors = new List<string>();
        var notices = new List<string>();
        var rule = BuildRule();

        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add(Strings.RuleValidation_NameEmpty);
        }

        if (AppliesToSelectedAccounts && !AccountChoices.Any(c => c.IsSelected) && _unknownScopeAccounts.Count == 0)
        {
            errors.Add(Strings.RuleValidation_NoAccountSelected);
        }

        if (!IsConditionTreeTooComplex)
        {
            foreach (var row in Conditions)
            {
                row.Validate();
            }

            foreach (var row in Groups.SelectMany(g => g.Conditions))
            {
                row.Validate();
            }

            if (Conditions.Count == 0 && Groups.All(g => g.Conditions.Count == 0))
            {
                errors.Add(Strings.RuleValidation_NoConditions);
            }
            else if (Conditions.Any(c => c.HasError) || Groups.Any(g => g.Conditions.Any(c => c.HasError)))
            {
                errors.Add(Strings.RuleValidation_ConditionErrors);
            }

            if (Groups.Any(g => g.Conditions.Count == 0))
            {
                errors.Add(Strings.RuleValidation_EmptyGroup);
            }
        }

        if (rule.Actions.Count == 0)
        {
            errors.Add(Strings.RuleValidation_NoActions);
        }

        if (Highlight && AccountColorPalette.Normalize(HighlightColor) is null)
        {
            errors.Add(Strings.RuleValidation_ColorInvalid);
        }

        if (AssignCategory && SplitCategories(CategoryText).Count == 0)
        {
            errors.Add(Strings.RuleValidation_CategoryMissing);
        }

        if (IsMoveToFolder && string.IsNullOrWhiteSpace(MoveFolder))
        {
            errors.Add(Strings.RuleValidation_FolderMissing);
        }

        // The engine's own validation is the final gate; anything the checks above did not name is shown generically
        // (its text is invariant and describes only the rule configuration).
        if (errors.Count == 0)
        {
            foreach (var problem in RuleValidator.ValidateDetailed(rule, _context.Options).Where(p => p.IsError))
            {
                errors.Add(UiCulture.Format(Strings.RuleValidation_Other, problem.Message));
            }
        }

        if (HasDestructive && IsActiveMode && !DestructiveAuthorized)
        {
            notices.Add(Strings.RuleNotice_NotAuthorized);
        }

        if (HasDestructive && Protect)
        {
            notices.Add(Strings.RuleNotice_ProtectAndDestructive);
        }

        if (!IsEnabled)
        {
            notices.Add(Strings.RuleNotice_Disabled);
        }

        Replace(Errors, errors);
        Replace(Notices, notices);
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasNotices));
        ListCaption = RuleText.Actions(rule.Actions, compact: true);
        return errors.Count == 0;
    }

    /// <summary>Undoes all edits (the "Don't save" answer).</summary>
    public void RevertEdits() => Reload(Original);

    /// <summary>The rule was stored as <paramref name="saved"/>: it becomes the new baseline.</summary>
    public void MarkSaved(MailRule saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        IsNew = false;
        Reload(saved);
    }

    /// <summary>Only the enabled state changed in storage (list checkbox); other edits stay.</summary>
    public void AcceptEnabledState(bool isEnabled)
    {
        Original = Original with { IsEnabled = isEnabled };
        _baselineKey = KeyOf(BuildRuleFrom(Original));
        OnPropertyChanged(nameof(IsDirty));
        Revalidate();
    }

    partial void OnNameChanged(string value) => OnEdited();

    partial void OnIsEnabledChanged(bool value) => OnEdited();

    partial void OnStopProcessingChanged(bool value) => OnEdited();

    partial void OnIsActiveModeChanged(bool value) => OnEdited();

    partial void OnAppliesToAllAccountsChanged(bool value) => OnEdited();

    partial void OnHighlightChanged(bool value) => OnEdited();

    partial void OnHighlightColorChanged(string value) => OnEdited();

    partial void OnAssignCategoryChanged(bool value) => OnEdited();

    partial void OnCategoryTextChanged(string value) => OnEdited();

    partial void OnSuppressNotificationChanged(bool value) => OnEdited();

    partial void OnPlaySoundChanged(bool value) => OnEdited();

    partial void OnSoundNameChanged(string value) => OnEdited();

    partial void OnFlagChanged(bool value) => OnEdited();

    partial void OnMarkReadChanged(bool value) => OnEdited();

    partial void OnProtectChanged(bool value) => OnEdited();

    partial void OnMoveFolderChanged(string value) => OnEdited();

    partial void OnDestructiveAuthorizedChanged(bool value)
    {
        OnPropertyChanged(nameof(DestructiveBadgeText));
        OnPropertyChanged(nameof(IsDestructiveBadgeWarning));
        OnEdited();
    }

    private void OnConditionsEdited()
    {
        if (_loading)
        {
            return;
        }

        _conditionsTouched = true;
        OnEdited();
    }

    private void OnEdited()
    {
        if (_loading)
        {
            return;
        }

        Revalidate();
        OnPropertyChanged(nameof(IsDirty));
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void Reload(MailRule rule)
    {
        // A fresh editor computes every normalized value; copying them back keeps the bindings of this instance.
        var fresh = new RuleEditorViewModel(rule, _context, IsNew);
        _loading = true;
        try
        {
            Original = rule;
            Name = fresh.Name;
            IsEnabled = fresh.IsEnabled;
            StopProcessing = fresh.StopProcessing;
            IsActiveMode = fresh.IsActiveMode;
            AppliesToAllAccounts = fresh.AppliesToAllAccounts;
            foreach (var choice in AccountChoices)
            {
                choice.IsSelected = fresh.AccountChoices.FirstOrDefault(c => c.Id == choice.Id)?.IsSelected ?? false;
            }

            IsConditionTreeTooComplex = fresh.IsConditionTreeTooComplex;
            RootMode = RootModeOptions.First(o => o.Value == fresh.RootMode.Value);
            Conditions.Clear();
            Groups.Clear();
            var conditions = rule.Conditions ?? new RuleConditionGroup();
            if (!IsConditionTreeTooComplex)
            {
                foreach (var condition in (conditions.Conditions ?? []).Where(c => c is not null))
                {
                    Conditions.Add(new ConditionRowViewModel(condition, _context.Options, OnConditionsEdited));
                }

                foreach (var group in (conditions.Groups ?? []).Where(g => g is not null))
                {
                    Groups.Add(new ConditionGroupViewModel(group, _context.Options, OnConditionsEdited));
                }
            }

            Highlight = fresh.Highlight;
            HighlightColor = fresh.HighlightColor;
            AssignCategory = fresh.AssignCategory;
            CategoryText = fresh.CategoryText;
            SuppressNotification = fresh.SuppressNotification;
            PlaySound = fresh.PlaySound;
            SoundName = fresh.SoundName;
            Flag = fresh.Flag;
            MarkRead = fresh.MarkRead;
            Protect = fresh.Protect;
            MarkForDeletion = fresh.MarkForDeletion;
            SelectedDestructive = DestructiveOptions.FirstOrDefault(o => o.Value == fresh.SelectedDestructive.Value) ?? DestructiveOptions[0];
            MoveFolder = fresh.MoveFolder;
            DestructiveAuthorized = fresh.DestructiveAuthorized;
        }
        finally
        {
            _loading = false;
        }

        _conditionsTouched = false;
        _baselineKey = KeyOf(BuildRule());
        Revalidate();
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(HasDestructive));
        OnPropertyChanged(nameof(IsMoveToFolder));
        OnPropertyChanged(nameof(AuthorizationText));
        OnPropertyChanged(nameof(HasDestructiveBadge));
        OnPropertyChanged(nameof(DestructiveBadgeText));
        OnPropertyChanged(nameof(IsDestructiveBadgeWarning));
        OnPropertyChanged(nameof(ShowsSimulationServerNote));
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private MailRule BuildRuleFrom(MailRule rule) => new RuleEditorViewModel(rule, _context, isNew: false).BuildRule();

    private RuleConditionGroup BuildConditions()
    {
        if (IsConditionTreeTooComplex)
        {
            return Original.Conditions;
        }

        var (mode, negate) = RuleEditorCatalog.ToModel(_rootMode.Value);
        return new RuleConditionGroup
        {
            Mode = mode,
            Negate = negate,
            Conditions = [.. Conditions.Select(c => c.Build())],
            Groups = [.. Groups.Select(g => g.Build())],
        };
    }

    private List<RuleAction> BuildActions()
    {
        var actions = new List<RuleAction>();
        if (Protect)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.Protect });
        }

        if (Highlight)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.Highlight, Argument = AccountColorPalette.Normalize(HighlightColor) ?? (HighlightColor ?? string.Empty).Trim() });
        }

        if (AssignCategory)
        {
            actions.AddRange(SplitCategories(CategoryText).Select(c => new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = c }));
        }

        if (SuppressNotification)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.SuppressNotification });
        }

        if (PlaySound)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.PlaySound, Argument = string.IsNullOrWhiteSpace(SoundName) ? null : SoundName.Trim() });
        }

        if (Flag)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.Flag });
        }

        if (MarkRead)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.MarkRead });
        }

        if (MarkForDeletion)
        {
            actions.Add(new RuleAction { Kind = RuleActionKind.MarkForDeletion });
        }

        if (_selectedDestructive.Value is { } destructive)
        {
            actions.Add(new RuleAction
            {
                Kind = destructive,
                Argument = destructive == RuleActionKind.MoveToFolder ? (MoveFolder ?? string.Empty).Trim() : null,
            });
        }

        return actions;
    }

    internal static IReadOnlyList<string> SplitCategories(string? text) =>
        [.. (text ?? string.Empty).Split(CategorySeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>Same actions in any order (kind and argument, compared as a multiset).</summary>
    private static bool SameActions(IReadOnlyList<RuleAction> built, IReadOnlyList<RuleAction>? original)
    {
        var originalList = (original ?? []).Where(a => a is not null).ToList();
        if (originalList.Count != built.Count)
        {
            return false;
        }

        static string Key(RuleAction a) => ((int)a.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\u001f" + (a.Argument ?? string.Empty);
        return built.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(originalList.Select(Key).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>Identity of a rule for dirty tracking: content fingerprint plus the fields the fingerprint ignores.</summary>
    private static string KeyOf(MailRule rule) =>
        RuleFingerprint.ComputeRule(rule) + "\u001f" + rule.Name + "\u001f" + rule.IsEnabled + "\u001f" + rule.StopProcessing;

    private static void Replace(ObservableCollection<string> target, List<string> items)
    {
        if (target.SequenceEqual(items, StringComparer.Ordinal))
        {
            return;
        }

        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
