using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Prefill of a new rule created from a message ("Create rule from message…").</summary>
/// <param name="AccountId">The message's account (the new rule applies to it).</param>
/// <param name="SenderAddress">Sender address, if known.</param>
/// <param name="Subject">Subject, if any.</param>
internal sealed record RuleSeed(AccountId AccountId, string? SenderAddress, string? Subject);

/// <summary>
/// The rules window (master-detail like the accounts window): ordered rule list with enable switches and badges, the rule
/// editor, a dry-run test panel and the execution history, JSON import/export and PopMan rule text conversion.
/// <para>
/// Editor changes are saved per rule with Save; the enabled switch, the order, Delete and imports are stored at once.
/// Unsaved edits are never dropped silently: selecting another rule, closing the window, New, Duplicate and the imports
/// first ask "Save changes?" (<see cref="ConfirmLeaveAsync"/>), like the accounts window. Every stored change asks the
/// rule engine to re-evaluate the cached messages (<see cref="IRuleProcessingService.RequestRecompute"/>).
/// </para>
/// </summary>
internal sealed partial class RulesViewModel : ObservableObject
{
    private readonly ConfigurationUpdater _configuration;
    private readonly IAccountService _accounts;
    private readonly IDialogService _dialogs;
    private readonly IRuleTransferService _transfer;
    private readonly IPopManRulePasteLauncher _paste;
    private readonly IMailProviderRegistry _providers;
    private readonly IRuleProcessingService? _processing;
    private readonly ILogger<RulesViewModel> _logger;
    private RuleEditorContext _context = new([], new GeneralSettings().MaxDestructiveRuleActionsPerRun, false, new RuleEvaluatorOptions());
    private IReadOnlyList<AccountSettings> _accountList = [];
    private bool _navigating;
    private bool _suppressEnabledSave;

    public RulesViewModel(
        ConfigurationUpdater configuration,
        IAccountService accounts,
        IDialogService dialogs,
        IRuleTransferService transfer,
        IPopManRulePasteLauncher paste,
        IMailProviderRegistry providers,
        ILogger<RulesViewModel> logger,
        IRuleProcessingService? processing = null,
        IRuleHistoryStore? history = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentNullException.ThrowIfNull(paste);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _accounts = accounts;
        _dialogs = dialogs;
        _transfer = transfer;
        _paste = paste;
        _providers = providers;
        _processing = processing;
        _logger = logger;
        Test = new RuleTestViewModel(processing, () => SelectedItem, logger);
        History = new RuleHistoryViewModel(history, dialogs, () => SelectedItem, timeProvider ?? TimeProvider.System, logger);
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowSelectionPrompt));
            NotifyListCommands();
        };
        StatusText = string.Empty;
    }

    public ObservableCollection<RuleEditorViewModel> Items { get; } = [];

    public RuleTestViewModel Test { get; }

    public RuleHistoryViewModel History { get; }

    /// <summary>Most destructive actions per account and run (shown in the editor's warning).</summary>
    public int DestructiveCap => _context.DestructiveCap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ShowSelectionPrompt), nameof(HasUnsavedChanges), nameof(ListSelectedItem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RevertCommand), nameof(DuplicateCommand), nameof(DeleteCommand),
        nameof(MoveUpCommand), nameof(MoveDownCommand))]
    public partial RuleEditorViewModel? SelectedItem { get; set; }

    /// <summary>Detail tab: 0 = rule, 1 = test, 2 = history.</summary>
    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; }

    public bool HasSelection => SelectedItem is not null;

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    public bool ShowSelectionPrompt => Items.Count > 0 && SelectedItem is null;

    public bool HasUnsavedChanges => SelectedItem?.IsDirty == true;

    /// <summary>
    /// The list's selection. Choosing another rule while the shown one has unsaved edits asks first; on Cancel (or a failed
    /// save) the list returns to the edited rule.
    /// </summary>
    public RuleEditorViewModel? ListSelectedItem
    {
        get => SelectedItem;
        set
        {
            if (ReferenceEquals(value, SelectedItem))
            {
                return;
            }

            if (_navigating)
            {
                OnPropertyChanged(nameof(ListSelectedItem));
                return;
            }

            if (SelectedItem is not { IsDirty: true } || !Items.Contains(SelectedItem))
            {
                SelectedItem = value;
                return;
            }

            PendingNavigation = SwitchSelectionAsync(value);
        }
    }

    /// <summary>The last "save changes?" navigation started from the list (tests).</summary>
    public Task PendingNavigation { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool IsError { get; set; }

    public bool HasStatus => StatusText.Length > 0;

    partial void OnSelectedItemChanged(RuleEditorViewModel? oldValue, RuleEditorViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.Edited -= OnEditorEdited;
        }

        if (newValue is not null)
        {
            newValue.Edited += OnEditorEdited;
        }

        Test.Reset();
        if (SelectedTabIndex == 2)
        {
            _ = History.RefreshAsync();
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 2)
        {
            _ = History.RefreshAsync();
        }
    }

    private void OnEditorEdited(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Loads accounts, limits and rules. <paramref name="selectId"/> selects a rule (otherwise the first).</summary>
    public async Task LoadAsync(CancellationToken cancellationToken, Guid? selectId = null)
    {
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(true);
        _accountList = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(true);
        _context = new RuleEditorContext(
            _accountList,
            Math.Clamp(configuration.General.MaxDestructiveRuleActionsPerRun, 0, 1000),
            _accountList.Any(SupportsReportSpam),
            new RuleEvaluatorOptions(),
            LoadFoldersAsync);
        OnPropertyChanged(nameof(DestructiveCap));
        Test.SetAccounts(_accountList);
        History.SetAccounts(_accountList);

        var keep = selectId ?? SelectedItem?.Id;
        foreach (var item in Items)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }

        SelectedItem = null;
        Items.Clear();
        foreach (var rule in configuration.Rules.Where(r => r is not null).OrderBy(r => r.Order).ThenBy(r => r.Id))
        {
            Add(new RuleEditorViewModel(rule, _context, isNew: false));
        }

        SelectedItem = Items.FirstOrDefault(i => i.Id == keep) ?? Items.FirstOrDefault();
    }

    /// <summary>
    /// Asks what happens to unsaved edits of the shown rule before it is left. Save validates and stores; Don't save reverts
    /// (a never-saved rule is removed); Cancel stays. Returns true when the caller may continue.
    /// </summary>
    public async Task<bool> ConfirmLeaveAsync()
    {
        if (SelectedItem is not { IsDirty: true } item || !Items.Contains(item))
        {
            return true;
        }

        if (_navigating)
        {
            return false;
        }

        _navigating = true;
        try
        {
            var choice = await _dialogs.AskUnsavedChangesAsync(Strings.Unsaved_Title, UiCulture.Format(Strings.Rules_UnsavedMessage, item.ListName))
                .ConfigureAwait(true);
            switch (choice)
            {
                case UnsavedChangesChoice.Save:
                    return await SaveEditorAsync(item).ConfigureAwait(true);
                case UnsavedChangesChoice.Discard:
                    Discard(item);
                    return true;
                default:
                    return false;
            }
        }
        finally
        {
            _navigating = false;
        }
    }

    /// <summary>Selects a rule after asking about unsaved edits. False when it does not exist or the user stayed.</summary>
    public async Task<bool> SelectRuleAsync(Guid ruleId)
    {
        if (Items.FirstOrDefault(i => i.Id == ruleId) is null)
        {
            return false;
        }

        if (SelectedItem?.Id != ruleId && !await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return false;
        }

        SelectedItem = Items.FirstOrDefault(i => i.Id == ruleId);
        return SelectedItem is not null;
    }

    /// <summary>Starts a new, unsaved rule (prefilled from a message when <paramref name="seed"/> is given).</summary>
    public async Task<bool> StartNewRuleAsync(RuleSeed? seed)
    {
        if (!await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return false;
        }

        var rule = seed is null ? NewRule() : RuleFromMessage(seed);
        var editor = new RuleEditorViewModel(rule, _context, isNew: true);
        Add(editor);
        SelectedItem = editor;
        SelectedTabIndex = 0;
        return true;
    }

    // ----- Commands ----------------------------------------------------------------------------------------------------

    [RelayCommand]
    private async Task NewRuleAsync() => await StartNewRuleAsync(seed: null);

    private bool CanSave() => SelectedItem is { IsDirty: true };

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (SelectedItem is { } item)
        {
            await SaveEditorAsync(item).ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Revert()
    {
        if (SelectedItem is { } item)
        {
            Discard(item);
        }
    }

    private bool CanEdit() => SelectedItem is not null;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DuplicateAsync()
    {
        if (SelectedItem is not { } source || !await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return;
        }

        // A copy never inherits the authorization or active mode: it is reviewed like a new rule.
        var current = Items.FirstOrDefault(i => i.Id == source.Id) ?? source;
        var copy = current.BuildRule() with
        {
            Id = Guid.NewGuid(),
            Name = UiCulture.Format(Strings.Rules_CopyName, current.Name.Trim()),
            Mode = RuleExecutionMode.Simulation,
            DestructiveActionsAuthorized = false,
        };
        var editor = new RuleEditorViewModel(copy, _context, isNew: true);
        Items.Insert(Items.IndexOf(current) + 1, editor);
        editor.PropertyChanged += OnItemPropertyChanged;
        SelectedItem = editor;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DeleteAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        var index = Items.IndexOf(item);
        if (!item.IsNew)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                Strings.Rules_DeleteTitle,
                UiCulture.Format(Strings.Rules_DeleteMessage, item.ListName),
                Strings.Rules_Delete,
                isDestructive: true).ConfigureAwait(true);
            if (!confirmed)
            {
                return;
            }

            var id = item.Id;
            if (!await StoreAsync(c => [.. c.Rules.Where(r => r is not null && r.Id != id)]).ConfigureAwait(true))
            {
                return;
            }

            RulesLog.Deleted(_logger, id);
            Report(Strings.Rules_Deleted, isError: false);
        }

        Remove(item);
        SelectedItem = Items.Count == 0 ? null : Items[Math.Clamp(index, 0, Items.Count - 1)];
    }

    private bool CanMoveUp() => SelectedItem is { } item && Items.IndexOf(item) > 0;

    private bool CanMoveDown() => SelectedItem is { } item && Items.IndexOf(item) < Items.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private Task MoveUpAsync() => MoveAsync(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private Task MoveDownAsync() => MoveAsync(+1);

    /// <summary>Moves the selected rule one place and stores the order of all saved rules (unsaved edits stay).</summary>
    internal async Task MoveAsync(int delta)
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        var index = Items.IndexOf(item);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Items.Count)
        {
            return;
        }

        Items.Move(index, target);
        NotifyListCommands();
        var order = Items.Where(i => !i.IsNew).Select(i => i.Id).ToList();
        if (await StoreAsync(c => Reorder(c.Rules, order)).ConfigureAwait(true))
        {
            Report(Strings.Rules_OrderSaved, isError: false);
        }
        else
        {
            Items.Move(target, index);
            NotifyListCommands();
        }
    }

    /// <summary>Writes all stored rules to a JSON file chosen by the user.</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        try
        {
            var rules = (await _configuration.LoadAsync(CancellationToken.None).ConfigureAwait(true)).Rules
                .Where(r => r is not null).OrderBy(r => r.Order).ThenBy(r => r.Id).ToList();
            if (rules.Count == 0)
            {
                Report(Strings.Rules_ExportNothing, isError: true);
                return;
            }

            using var buffer = new MemoryStream();
            await _transfer.ExportAsync(rules, buffer, CancellationToken.None).ConfigureAwait(true);
            if (await _dialogs.SaveFileAsync(Strings.Rules_ExportFileName, Strings.Rules_JsonFileType, "json", buffer.ToArray()).ConfigureAwait(true))
            {
                RulesLog.Exported(_logger, rules.Count);
                Report(UiCulture.Format(Strings.Rules_Exported, rules.Count), isError: false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.TransferFailed(_logger, ex.GetType().Name);
            Report(Strings.Rules_ExportFailed, isError: true);
        }
    }

    /// <summary>Imports rules from a JSON export: always in simulation mode without destructive authorization.</summary>
    [RelayCommand]
    private async Task ImportAsync()
    {
        if (!await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return;
        }

        string? path;
        try
        {
            path = await _dialogs.PickFileAsync(Strings.Rules_ImportTitle, Strings.Rules_JsonFileType, ["*.json"]).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.TransferFailed(_logger, ex.GetType().Name);
            Report(Strings.Rules_ImportFailed, isError: true);
            return;
        }

        if (path is null)
        {
            return;
        }

        RuleImportResult result;
        try
        {
            var existing = (await _configuration.LoadAsync(CancellationToken.None).ConfigureAwait(true)).Rules.Select(r => r.Id).ToList();
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            result = await _transfer.ImportAsync(stream, existing, _accountList, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            RulesLog.TransferFailed(_logger, ex.GetType().Name);
            Report(Strings.Rules_ImportFailed, isError: true);
            return;
        }

        await ImportResultAsync(result).ConfigureAwait(true);
    }

    /// <summary>Shows the import notices and, after confirmation, adds the imported rules.</summary>
    internal async Task ImportResultAsync(RuleImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var notices = string.Join(Environment.NewLine, result.Notices.Take(30).Select(n => "• " + RuleText.TransferNotice(n)));
        if (result.Rules.Count == 0)
        {
            await _dialogs.ShowMessageAsync(Strings.Rules_ImportTitle, notices.Length > 0 ? Strings.Rules_ImportNothing + Environment.NewLine + Environment.NewLine + notices : Strings.Rules_ImportNothing)
                .ConfigureAwait(true);
            return;
        }

        var message = UiCulture.Format(Strings.Rules_ImportConfirmMessage, result.Rules.Count);
        if (notices.Length > 0)
        {
            message += Environment.NewLine + Environment.NewLine + notices;
        }

        if (!await _dialogs.ConfirmAsync(Strings.Rules_ImportTitle, message, Strings.Rules_ImportConfirm, isDestructive: false).ConfigureAwait(true))
        {
            return;
        }

        await AddRulesAsync(result.Rules, "json").ConfigureAwait(true);
    }

    /// <summary>Converts pasted PopMan rule text; the selected rules are added in simulation mode.</summary>
    [RelayCommand]
    private async Task PastePopManAsync()
    {
        if (!await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return;
        }

        IReadOnlyList<MailRule> rules;
        try
        {
            rules = await _paste.ShowAsync(_accountList, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.TransferFailed(_logger, ex.GetType().Name);
            Report(Strings.Rules_ImportFailed, isError: true);
            return;
        }

        if (rules.Count > 0)
        {
            await AddRulesAsync(rules, "popman-text").ConfigureAwait(true);
        }
    }

    /// <summary>Appends rules (made safe, fresh IDs on conflicts) after the existing ones and selects the first.</summary>
    internal async Task AddRulesAsync(IReadOnlyList<MailRule> rules, string source)
    {
        ArgumentNullException.ThrowIfNull(rules);
        List<MailRule> added = [];
        var stored = await StoreAsync(c =>
        {
            added.Clear();
            var existing = c.Rules.Where(r => r is not null).ToList();
            var used = existing.Select(r => r.Id).ToHashSet();
            var order = existing.Count == 0 ? 0 : existing.Max(r => r.Order) + 1;
            foreach (var rule in rules.Where(r => r is not null))
            {
                var id = rule.Id == Guid.Empty || used.Contains(rule.Id) ? Guid.NewGuid() : rule.Id;
                used.Add(id);
                added.Add(RuleSafety.AsImportedSafe(rule) with { Id = id, Order = order++ });
            }

            return [.. existing, .. added];
        }).ConfigureAwait(true);
        if (!stored)
        {
            return;
        }

        RulesLog.Added(_logger, added.Count, source);
        await LoadAsync(CancellationToken.None, added.FirstOrDefault()?.Id).ConfigureAwait(true);
        Report(UiCulture.Format(Strings.Rules_Added, added.Count), isError: false);
    }

    // ----- Saving ------------------------------------------------------------------------------------------------------

    /// <summary>Validates and stores one editor; true when it was saved.</summary>
    private async Task<bool> SaveEditorAsync(RuleEditorViewModel item)
    {
        if (!item.Revalidate())
        {
            Report(Strings.Rules_FixProblems, isError: true);
            SelectedTabIndex = 0;
            return false;
        }

        var rule = item.BuildRule();
        MailRule? stored = null;
        var ok = await StoreAsync(c =>
        {
            var rules = c.Rules.Where(r => r is not null).ToList();
            var index = rules.FindIndex(r => r.Id == rule.Id);
            if (index >= 0)
            {
                // The stored order wins: the list may have been reordered while this rule was being edited.
                stored = rule with { Order = rules[index].Order };
                rules[index] = stored;
            }
            else
            {
                stored = rule with { Order = rules.Count == 0 ? 0 : rules.Max(r => r.Order) + 1 };
                rules.Add(stored);
            }

            return rules;
        }).ConfigureAwait(true);
        if (!ok || stored is null)
        {
            return false;
        }

        _suppressEnabledSave = true;
        try
        {
            item.MarkSaved(stored);
        }
        finally
        {
            _suppressEnabledSave = false;
        }

        RulesLog.Saved(_logger, stored.Id, stored.Mode, stored.IsEnabled);
        Report(Strings.Rules_Saved, isError: false);
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        return true;
    }

    /// <summary>Stores the enabled switch of a saved rule at once (list checkbox).</summary>
    private async Task StoreEnabledAsync(RuleEditorViewModel item)
    {
        var id = item.Id;
        var enabled = item.IsEnabled;
        if (await StoreAsync(c => [.. c.Rules.Where(r => r is not null).Select(r => r.Id == id ? r with { IsEnabled = enabled } : r)]).ConfigureAwait(true))
        {
            item.AcceptEnabledState(enabled);
            Report(enabled ? Strings.Rules_Enabled : Strings.Rules_Disabled, isError: false);
        }
        else
        {
            _suppressEnabledSave = true;
            try
            {
                item.IsEnabled = !enabled;
            }
            finally
            {
                _suppressEnabledSave = false;
            }
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The last enabled-switch save (tests).</summary>
    internal Task PendingEnabledSave { get; private set; } = Task.CompletedTask;

    private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RuleEditorViewModel.IsEnabled)
            && !_suppressEnabledSave
            && sender is RuleEditorViewModel { IsNew: false } item
            && item.IsEnabled != item.Original.IsEnabled)
        {
            PendingEnabledSave = StoreEnabledAsync(item);
        }
    }

    private async Task<bool> StoreAsync(Func<AppConfiguration, IReadOnlyList<MailRule>> change)
    {
        try
        {
            await _configuration.UpdateRulesAsync(change, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.SaveFailed(_logger, ex.GetType().Name);
            Report(Strings.Rules_SaveFailed, isError: true);
            return false;
        }

        // Annotations of cached messages follow the new rule set (also detected at the next cycle).
        _processing?.RequestRecompute();
        return true;
    }

    // ----- Helpers -----------------------------------------------------------------------------------------------------

    private void Discard(RuleEditorViewModel item)
    {
        if (item.IsNew)
        {
            var index = Items.IndexOf(item);
            Remove(item);
            if (ReferenceEquals(SelectedItem, item) || SelectedItem is null)
            {
                SelectedItem = Items.Count == 0 ? null : Items[Math.Clamp(index - 1, 0, Items.Count - 1)];
            }

            return;
        }

        _suppressEnabledSave = true;
        try
        {
            item.RevertEdits();
        }
        finally
        {
            _suppressEnabledSave = false;
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
    }

    private async Task SwitchSelectionAsync(RuleEditorViewModel? target)
    {
        var leave = await ConfirmLeaveAsync().ConfigureAwait(true);
        await Task.Yield();
        if (leave)
        {
            SelectedItem = target is null ? null : Items.FirstOrDefault(i => i.Id == target.Id) ?? SelectedItem;
        }

        OnPropertyChanged(nameof(ListSelectedItem));
    }

    private void Add(RuleEditorViewModel editor)
    {
        editor.PropertyChanged += OnItemPropertyChanged;
        Items.Add(editor);
    }

    private void Remove(RuleEditorViewModel editor)
    {
        editor.PropertyChanged -= OnItemPropertyChanged;
        if (ReferenceEquals(SelectedItem, editor))
        {
            SelectedItem = null;
        }

        Items.Remove(editor);
    }

    private void NotifyListCommands()
    {
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    private void Report(string text, bool isError)
    {
        StatusText = text;
        IsError = isError;
    }

    private static IReadOnlyList<MailRule> Reorder(IReadOnlyList<MailRule> stored, IReadOnlyList<Guid> order)
    {
        var position = order.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var ordered = stored.Where(r => r is not null)
            .OrderBy(r => position.TryGetValue(r.Id, out var p) ? p : int.MaxValue)
            .ThenBy(r => r.Order)
            .ThenBy(r => r.Id)
            .ToList();
        return [.. ordered.Select((rule, index) => rule with { Order = index })];
    }

    private static MailRule NewRule() => new()
    {
        Id = Guid.NewGuid(),
        Name = Strings.Rules_NewRuleName,
        Mode = RuleExecutionMode.Simulation,
        Conditions = new RuleConditionGroup(),
        Actions = [],
    };

    /// <summary>A rule for messages like the given one: same sender, subject containing the subject; highlight by default.</summary>
    internal static MailRule RuleFromMessage(RuleSeed seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var sender = DisplayTextSanitizer.CleanSingleLine(seed.SenderAddress, 320);
        var subject = DisplayTextSanitizer.CleanSingleLine(seed.Subject, 200);
        var conditions = new List<RuleCondition>();
        if (sender.Length > 0)
        {
            conditions.Add(new RuleCondition { Field = RuleField.SenderAddress, Operator = RuleOperator.Equals, Value = sender });
        }

        if (subject.Length > 0)
        {
            conditions.Add(new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = subject });
        }

        var name = sender.Length > 0
            ? UiCulture.Format(Strings.Rules_FromMessageName, DisplayTextSanitizer.CleanSingleLine(sender, 60))
            : Strings.Rules_NewRuleName;
        return new MailRule
        {
            Id = Guid.NewGuid(),
            Name = name,
            Mode = RuleExecutionMode.Simulation,
            AccountScope = [seed.AccountId],
            Conditions = new RuleConditionGroup { Mode = RuleGroupMode.All, Conditions = conditions },
            Actions = [new RuleAction { Kind = RuleActionKind.Highlight, Argument = AccountColorPalette.Colors[0] }],
        };
    }

    private bool SupportsReportSpam(AccountSettings account)
    {
        try
        {
            using var lease = _providers.AcquireProvider(account);
            return (lease.Provider.Capabilities & ProviderCapabilities.ReportSpam) != 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or MailProviderException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<MailFolder>> LoadFoldersAsync(AccountSettings account, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(
                async () =>
                {
                    using var lease = _providers.AcquireProvider(account);
                    return await lease.Provider.GetFoldersAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            RulesLog.FoldersFailed(_logger, account.Id, ex.GetType().Name);
            throw;
        }
    }
}
