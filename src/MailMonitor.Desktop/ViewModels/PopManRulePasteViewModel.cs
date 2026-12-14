using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>One converted PopMan rule in the preview: what it does, its notices, and whether it is added.</summary>
internal sealed partial class PastedRuleItemViewModel : ObservableObject
{
    public PastedRuleItemViewModel(ImportedRuleDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var rule = RuleSafety.AsImportedSafe(draft.Rule);
        Rule = LocalizeDefaultName(rule.Name) is { } localized ? rule with { Name = localized } : rule;
        Name = DisplayTextSanitizer.CleanSingleLine(Rule.Name, 200) is { Length: > 0 } name ? name : Strings.Rules_Unnamed;
        LineText = draft.Line is { } line and > 0 ? UiCulture.Format(Strings.PopManPaste_Line, line) : string.Empty;
        ConditionsText = RuleText.Conditions(Rule.Conditions);
        ActionsText = RuleText.Actions(Rule.Actions);
        Notices = [.. draft.Notices.Select(DisplayFormat.ImportNotice)];
        HasWarnings = draft.Notices.Any(n => n.Severity >= ImportNoticeSeverity.Warning) || draft.Status == ImportItemStatus.NeedsReview;
        IsSelected = draft.IsSelectedByDefault && Rule.IsEnabled;
    }

    public MailRule Rule { get; }

    public string Name { get; }

    public string LineText { get; }

    public bool HasLine => LineText.Length > 0;

    public string ConditionsText { get; }

    public string ActionsText { get; }

    public IReadOnlyList<string> Notices { get; }

    public bool HasNotices => Notices.Count > 0;

    public bool HasWarnings { get; }

    public bool IsDestructive => RuleSafety.HasDestructiveActions(Rule);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// The PopMan mapper names a rule without a <c>[Name="…"]</c> attribute with the invariant fallback "Rule #N"; this
    /// returns the localized form of such a name, or null when <paramref name="name"/> is not that fallback.
    /// </summary>
    internal static string? LocalizeDefaultName(string? name)
    {
        const string prefix = "Rule #";
        if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length == prefix.Length || name.Length > prefix.Length + 9)
        {
            return null;
        }

        var number = name.AsSpan(prefix.Length);
        foreach (var c in number)
        {
            if (!char.IsAsciiDigit(c))
            {
                return null;
            }
        }

        return UiCulture.Format(Strings.PopManPaste_DefaultRuleName, number.ToString());
    }
}

/// <summary>
/// "Paste PopMan rules…": the user pastes the content of a PopMan <c>Rules.txt</c>; the text is converted with the same
/// parser and mapping as the PopMan import (<see cref="IRuleTextConverter"/>) and previewed rule by rule with notices.
/// Every rule is added in simulation mode without destructive authorization. The text is untrusted and length-limited.
/// </summary>
internal sealed partial class PopManRulePasteViewModel : ObservableObject
{
    public const int MaxTextLength = PopManRuleTextConverter.MaxTextLength;

    private readonly IRuleTextConverter _converter;
    private readonly IReadOnlyList<AccountSettings> _accounts;
    private readonly ILogger _logger;

    public PopManRulePasteViewModel(IRuleTextConverter converter, IReadOnlyList<AccountSettings> accounts, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(logger);
        _converter = converter;
        _accounts = accounts;
        _logger = logger;
        Text = string.Empty;
        SummaryText = string.Empty;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand))]
    public partial string Text { get; set; }

    public ObservableCollection<PastedRuleItemViewModel> Items { get; } = [];

    /// <summary>Rules or parts that are not converted (Open/Print, raw Mail/Header areas, syntax errors) with the reason.</summary>
    public ObservableCollection<string> Unsupported { get; } = [];

    /// <summary>Notices about the text as a whole.</summary>
    public ObservableCollection<string> GeneralNotices { get; } = [];

    public bool HasUnsupported => Unsupported.Count > 0;

    public bool HasGeneralNotices => GeneralNotices.Count > 0;

    public bool HasPreview => Items.Count > 0 || Unsupported.Count > 0 || GeneralNotices.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSummary))]
    public partial string SummaryText { get; private set; }

    public bool HasSummary => SummaryText.Length > 0;

    [ObservableProperty]
    public partial bool IsError { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand), nameof(AddCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>The rules the user chose to add; empty until <see cref="AddCommand"/> ran.</summary>
    public IReadOnlyList<MailRule> Result { get; private set; } = [];

    /// <summary>Raised when the dialog should close (Add or Cancel).</summary>
    public event EventHandler? CloseRequested;

    private bool CanConvert() => !IsBusy && !string.IsNullOrWhiteSpace(Text);

    [RelayCommand(CanExecute = nameof(CanConvert))]
    public async Task ConvertAsync()
    {
        IsBusy = true;
        foreach (var item in Items)
        {
            item.PropertyChanged -= OnItemChanged;
        }

        Items.Clear();
        Unsupported.Clear();
        GeneralNotices.Clear();
        try
        {
            var text = Text ?? string.Empty;
            if (text.Length > MaxTextLength)
            {
                Show(Strings.PopManPaste_TooLong, isError: true);
                return;
            }

            // Parsing is CPU work on untrusted text: off the UI thread.
            var conversion = await Task.Run(() => _converter.ConvertPopManRules(text, _accounts)).ConfigureAwait(true);
            foreach (var draft in conversion.Rules)
            {
                var item = new PastedRuleItemViewModel(draft);
                item.PropertyChanged += OnItemChanged;
                Items.Add(item);
            }

            foreach (var unsupported in conversion.Unsupported)
            {
                var name = PastedRuleItemViewModel.LocalizeDefaultName(unsupported.Name)
                    ?? DisplayTextSanitizer.CleanSingleLine(unsupported.Name, 100);
                var reason = DisplayFormat.ImportNotice(unsupported.Reason);
                Unsupported.Add(name.Length > 0 ? UiCulture.Format(Strings.PopManPaste_UnsupportedItem, name, reason) : reason);
            }

            foreach (var notice in conversion.Notices)
            {
                GeneralNotices.Add(DisplayFormat.ImportNotice(notice));
            }

            Show(Items.Count == 0 ? Strings.PopManPaste_NoRules : UiCulture.Format(Strings.PopManPaste_Summary, Items.Count, Unsupported.Count),
                isError: Items.Count == 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RulesLog.TransferFailed(_logger, ex.GetType().Name);
            Show(Strings.PopManPaste_Failed, isError: true);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasUnsupported));
            OnPropertyChanged(nameof(HasGeneralNotices));
            OnPropertyChanged(nameof(HasPreview));
            AddCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanAdd() => !IsBusy && Items.Any(i => i.IsSelected);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        Result = [.. Items.Where(i => i.IsSelected).Select(i => i.Rule)];
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        Result = [];
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PastedRuleItemViewModel.IsSelected))
        {
            AddCommand.NotifyCanExecuteChanged();
        }
    }

    private void Show(string text, bool isError)
    {
        SummaryText = text;
        IsError = isError;
    }
}
