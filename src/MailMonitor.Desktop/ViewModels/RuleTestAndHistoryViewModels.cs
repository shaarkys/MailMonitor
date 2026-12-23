using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>One message the tested rule matches, with what would happen to it.</summary>
/// <param name="AccountName">Display name of the message's account.</param>
/// <param name="Subject">Subject (already truncated by the engine, sanitized here).</param>
/// <param name="EffectText">The rule's actions for this message and whether each would run, be recorded or be blocked.</param>
internal sealed record RuleTestResultItem(string AccountName, string Subject, string EffectText);

/// <summary>
/// "Test rule": a dry run of the rule being edited (also unsaved) against the newest cached messages of one or all accounts
/// through <see cref="IRuleProcessingService.SimulateAsync"/>. Nothing is stored, executed or downloaded.
/// </summary>
internal sealed partial class RuleTestViewModel : ObservableObject
{
    /// <summary>Newest cached messages tested per run.</summary>
    public const int MaxMessages = RuleSimulationRequest.MaxMessagesLimit;

    private readonly IRuleProcessingService? _processing;
    private readonly Func<RuleEditorViewModel?> _currentEditor;
    private readonly ILogger _logger;
    private IReadOnlyDictionary<AccountId, AccountSettings> _accounts = new Dictionary<AccountId, AccountSettings>();
    private CancellationTokenSource? _runCancellation;

    public RuleTestViewModel(IRuleProcessingService? processing, Func<RuleEditorViewModel?> currentEditor, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(currentEditor);
        ArgumentNullException.ThrowIfNull(logger);
        _processing = processing;
        _currentEditor = currentEditor;
        _logger = logger;
        AccountOptions = [new Option<AccountId?>(null, Strings.RuleTest_AllAccounts)];
        SelectedAccount = AccountOptions[0];
        SummaryText = string.Empty;
    }

    public bool IsAvailable => _processing is not null;

    [ObservableProperty]
    public partial IReadOnlyList<Option<AccountId?>> AccountOptions { get; private set; }

    [ObservableProperty]
    public partial Option<AccountId?> SelectedAccount { get; set; }

    public ObservableCollection<RuleTestResultItem> Results { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSummary))]
    public partial string SummaryText { get; private set; }

    public bool HasSummary => SummaryText.Length > 0;

    [ObservableProperty]
    public partial bool IsError { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    public partial bool IsRunning { get; private set; }

    /// <summary>The last run (tests).</summary>
    public Task LastRun { get; private set; } = Task.CompletedTask;

    public void SetAccounts(IReadOnlyList<AccountSettings> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        _accounts = accounts.ToDictionary(a => a.Id);
        var selected = SelectedAccount?.Value;
        AccountOptions =
        [
            new Option<AccountId?>(null, Strings.RuleTest_AllAccounts),
            .. accounts.Select(a => new Option<AccountId?>(a.Id, DisplayTextSanitizer.CleanSingleLine(a.DisplayName, 100))),
        ];
        SelectedAccount = AccountOptions.FirstOrDefault(o => o.Value == selected) ?? AccountOptions[0];
    }

    /// <summary>Clears the results and cancels a running test (another rule was selected).</summary>
    public void Reset()
    {
        Cancel();
        Results.Clear();
        SummaryText = string.Empty;
        IsError = false;
    }

    /// <summary>Cancels a running test (rule switched, window closed).</summary>
    public void Cancel()
    {
        var running = _runCancellation;
        _runCancellation = null;
        if (running is not null)
        {
            running.Cancel();
            running.Dispose();
        }
    }

    private bool CanRun() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RunAsync()
    {
        LastRun = RunCoreAsync();
        return LastRun;
    }

    private async Task RunCoreAsync()
    {
        Reset();
        if (_processing is null)
        {
            Show(Strings.RuleTest_Unavailable, isError: true);
            return;
        }

        if (_currentEditor() is not { } editor)
        {
            return;
        }

        if (!editor.Revalidate())
        {
            Show(Strings.RuleTest_FixProblems, isError: true);
            return;
        }

        // The rule is tested as if enabled: a disabled rule is often exactly the one being tried out.
        var rule = editor.BuildRule() with { IsEnabled = true, Order = 0 };
        var cancellation = new CancellationTokenSource();
        _runCancellation = cancellation;
        IsRunning = true;
        try
        {
            var result = await _processing.SimulateAsync(
                [rule],
                new RuleSimulationRequest { AccountId = SelectedAccount?.Value, MaxMessages = MaxMessages },
                cancellation.Token).ConfigureAwait(true);
            foreach (var item in result.Matches)
            {
                var account = _accounts.GetValueOrDefault(item.Key.AccountId);
                var match = item.Result.Matches.FirstOrDefault(m => m.Rule.Id == rule.Id);
                Results.Add(new RuleTestResultItem(
                    account is null ? Strings.Common_UnknownAccount : DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100),
                    DisplayTextSanitizer.CleanSingleLine(item.Subject, RuleHistoryEntry.MaxSubjectLength) is { Length: > 0 } subject ? subject : Strings.Common_NoSubject,
                    match is null ? string.Empty : DescribeEffect(rule, match, account)));
            }

            var summary = UiCulture.Format(Strings.RuleTest_Summary, result.Matches.Count, result.MessagesEvaluated);
            if (result.Warnings.Count > 0)
            {
                summary += " " + UiCulture.Format(Strings.RuleTest_Warnings, RuleText.WarningSummary(result.Warnings));
            }

            Show(summary, isError: false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Another rule was selected or the window closed; the results were cleared.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.TestFailed(_logger, ex.GetType().Name);
            Show(Strings.RuleTest_Failed, isError: true);
        }
        finally
        {
            if (ReferenceEquals(_runCancellation, cancellation))
            {
                _runCancellation = null;
                cancellation.Dispose();
            }

            IsRunning = false;
        }
    }

    /// <summary>
    /// What the rule would do to one message: display actions (highlight, category) always apply; notification actions
    /// (no notification, sound) and server actions only in active mode; server actions never run on read-only accounts, and
    /// destructive ones need the authorization. "Mark read" on POP3 is local only and therefore applies in any access mode.
    /// </summary>
    internal static string DescribeEffect(MailRule rule, RuleMatch match, AccountSettings? account)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(match);
        var parts = new List<string>();
        foreach (var action in rule.Actions.Where(a => a is not null))
        {
            var text = RuleText.ActionWithArgument(action);
            if (!action.IsExecutedPerMessage)
            {
                parts.Add(match.IsSimulation && action.Kind is RuleActionKind.SuppressNotification or RuleActionKind.PlaySound
                    ? UiCulture.Format(Strings.RuleTest_ActionState, text, Strings.RuleTest_SimulationOnly)
                    : text);
                continue;
            }

            string state;
            if (!match.Actions.Any(a => a.Kind == action.Kind))
            {
                state = action.IsDestructive && !rule.DestructiveActionsAuthorized
                    ? Strings.RuleHistory_Reason_NotAuthorized
                    : rule.Actions.Any(a => a?.Kind == RuleActionKind.Protect)
                        ? Strings.RuleHistory_Reason_Protected
                        : Strings.RuleHistory_Reason_ConflictingDestructiveAction;
            }
            else if (match.IsSimulation)
            {
                state = Strings.RuleTest_SimulationOnly;
            }
            else if (action.Kind == RuleActionKind.MarkForDeletion
                || (action.Kind == RuleActionKind.MarkRead && account?.Protocol == MailProtocol.Pop3))
            {
                // POP3 has no server read state: the rule marks the message read in this application, in any access mode.
                state = Strings.RuleHistory_Reason_LocalOnly;
            }
            else if (account?.AccessMode != AccessMode.Manage)
            {
                state = Strings.RuleHistory_Reason_ReadOnlyAccount;
            }
            else
            {
                state = Strings.RuleTest_WouldRun;
            }

            parts.Add(UiCulture.Format(Strings.RuleTest_ActionState, text, state));
        }

        return string.Join(" · ", parts);
    }

    private void Show(string text, bool isError)
    {
        SummaryText = text;
        IsError = isError;
    }
}

/// <summary>One history row (localized, sanitized).</summary>
internal sealed record RuleHistoryItem(
    string TimeText,
    string RuleName,
    string AccountName,
    string Subject,
    string ActionText,
    string OutcomeText,
    string ReasonText,
    bool IsFailure)
{
    public bool HasReason => ReasonText.Length > 0;
}

/// <summary>The rule execution history (<see cref="IRuleHistoryStore"/>) of the selected rule or of all rules.</summary>
internal sealed partial class RuleHistoryViewModel : ObservableObject
{
    /// <summary>Entries shown at most.</summary>
    public const int MaxEntries = 500;

    private readonly IRuleHistoryStore? _store;
    private readonly IDialogService _dialogs;
    private readonly Func<RuleEditorViewModel?> _currentEditor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private IReadOnlyDictionary<AccountId, AccountSettings> _accounts = new Dictionary<AccountId, AccountSettings>();

    public RuleHistoryViewModel(IRuleHistoryStore? store, IDialogService dialogs, Func<RuleEditorViewModel?> currentEditor, TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(currentEditor);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _dialogs = dialogs;
        _currentEditor = currentEditor;
        _time = time;
        _logger = logger;
        StatusText = string.Empty;
    }

    public bool IsAvailable => _store is not null;

    /// <summary>Show the history of every rule instead of the selected one.</summary>
    [ObservableProperty]
    public partial bool ShowAllRules { get; set; }

    public ObservableCollection<RuleHistoryItem> Entries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; private set; }

    public bool HasStatus => StatusText.Length > 0;

    public bool IsEmpty => Entries.Count == 0;

    /// <summary>The last refresh (tests).</summary>
    public Task LastRefresh { get; private set; } = Task.CompletedTask;

    public void SetAccounts(IReadOnlyList<AccountSettings> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        _accounts = accounts.ToDictionary(a => a.Id);
    }

    partial void OnShowAllRulesChanged(bool value) => _ = RefreshAsync();

    [RelayCommand]
    public Task RefreshAsync()
    {
        LastRefresh = RefreshCoreAsync();
        return LastRefresh;
    }

    private async Task RefreshCoreAsync()
    {
        Entries.Clear();
        StatusText = string.Empty;
        if (_store is null)
        {
            StatusText = Strings.RuleHistory_Unavailable;
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        var editor = _currentEditor();
        if (!ShowAllRules && (editor is null || editor.IsNew))
        {
            StatusText = Strings.RuleHistory_Empty;
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        try
        {
            var entries = await _store.QueryAsync(
                new RuleHistoryQuery { RuleId = ShowAllRules ? null : editor!.Id, Limit = MaxEntries },
                CancellationToken.None).ConfigureAwait(true);
            var zone = _time.LocalTimeZone;
            foreach (var entry in entries)
            {
                var account = _accounts.GetValueOrDefault(entry.Message.AccountId);
                Entries.Add(new RuleHistoryItem(
                    DisplayFormat.LocalDateTime(entry.TimeUtc, zone),
                    DisplayTextSanitizer.CleanSingleLine(entry.RuleName, 100),
                    account is null ? Strings.Common_UnknownAccount : DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100),
                    DisplayTextSanitizer.CleanSingleLine(entry.Subject, RuleHistoryEntry.MaxSubjectLength) is { Length: > 0 } subject ? subject : Strings.Common_NoSubject,
                    RuleText.ActionWithArgument(new RuleAction { Kind = entry.Action, Argument = entry.ActionArgument }),
                    RuleText.HistoryOutcome(entry.Outcome),
                    UiCulture.Capitalize(RuleText.HistoryReason(entry.Reason)),
                    entry.Outcome == RuleHistoryOutcome.Failed));
            }

            StatusText = Entries.Count == 0 ? Strings.RuleHistory_Empty : UiCulture.Format(Strings.RuleHistory_Count, Entries.Count);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.HistoryFailed(_logger, ex.GetType().Name);
            StatusText = Strings.RuleHistory_Failed;
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (_store is null)
        {
            return;
        }

        var editor = _currentEditor();
        var ruleId = ShowAllRules ? (Guid?)null : editor?.Id;
        if (!ShowAllRules && (editor is null || editor.IsNew))
        {
            return;
        }

        var message = ruleId is null
            ? Strings.RuleHistory_ClearAllConfirm
            : UiCulture.Format(Strings.RuleHistory_ClearRuleConfirm, editor!.ListName);
        if (!await _dialogs.ConfirmAsync(Strings.RuleHistory_ClearTitle, message, Strings.RuleHistory_Clear, isDestructive: true).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await _store.ClearAsync(ruleId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.HistoryFailed(_logger, ex.GetType().Name);
            StatusText = Strings.RuleHistory_Failed;
            return;
        }

        await RefreshAsync().ConfigureAwait(true);
    }
}

internal static partial class RulesLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Loading the rules failed ({ErrorType})")]
    public static partial void LoadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving the rules failed ({ErrorType})")]
    public static partial void SaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rule {RuleId} saved ({Mode}, enabled {Enabled})")]
    public static partial void Saved(ILogger logger, Guid ruleId, RuleExecutionMode mode, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rule {RuleId} deleted")]
    public static partial void Deleted(ILogger logger, Guid ruleId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} rule(s) added from {Source}")]
    public static partial void Added(ILogger logger, int count, string source);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} rule(s) exported")]
    public static partial void Exported(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rule import or export failed ({ErrorType})")]
    public static partial void TransferFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rule test failed ({ErrorType})")]
    public static partial void TestFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading or clearing the rule history failed ({ErrorType})")]
    public static partial void HistoryFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Listing folders of account {AccountId} for a rule failed ({ErrorType})")]
    public static partial void FoldersFailed(ILogger logger, AccountId accountId, string errorType);
}
