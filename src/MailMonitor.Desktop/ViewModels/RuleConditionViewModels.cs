using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Value type of a rule field as the editor presents it.</summary>
internal enum RuleFieldType
{
    Text = 0,
    Number = 1,
    Boolean = 2,
}

/// <summary>How the conditions of a group combine. "None" is an Any group that is negated (PopMan "none of").</summary>
internal enum RuleGroupChoice
{
    All = 0,
    Any = 1,
    None = 2,
}

/// <summary>An operator entry of a condition row: the operator, whether it is negated ("does not ..."), and its label.</summary>
internal sealed record OperatorChoice(RuleOperator Operator, bool Negate, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Field typing and the operator lists the editor offers (mirrors the evaluator's field/operator rules).</summary>
internal static class RuleEditorCatalog
{
    /// <summary>Fields in the order the editor lists them.</summary>
    public static IReadOnlyList<RuleField> Fields { get; } =
    [
        RuleField.SenderAddress, RuleField.SenderDisplayName, RuleField.SenderDomain, RuleField.Subject, RuleField.Recipient,
        RuleField.Header, RuleField.Body, RuleField.SizeBytes, RuleField.AgeMinutes, RuleField.HasAttachments,
        RuleField.IsRead, RuleField.Account, RuleField.Folder,
    ];

    public static RuleFieldType TypeOf(RuleField field) => field switch
    {
        RuleField.SizeBytes or RuleField.AgeMinutes => RuleFieldType.Number,
        RuleField.HasAttachments or RuleField.IsRead => RuleFieldType.Boolean,
        _ => RuleFieldType.Text,
    };

    /// <summary>The (operator, negate) pairs offered for a field type, in display order.</summary>
    public static IReadOnlyList<(RuleOperator Operator, bool Negate)> OperatorsFor(RuleFieldType type) => type switch
    {
        RuleFieldType.Number =>
        [
            (RuleOperator.GreaterThan, false), (RuleOperator.LessThan, false), (RuleOperator.GreaterOrEqual, false),
            (RuleOperator.LessOrEqual, false), (RuleOperator.Equals, false), (RuleOperator.Equals, true),
        ],
        RuleFieldType.Boolean => [(RuleOperator.IsTrue, false), (RuleOperator.IsFalse, false)],
        _ =>
        [
            (RuleOperator.Contains, false), (RuleOperator.Contains, true), (RuleOperator.Equals, false), (RuleOperator.Equals, true),
            (RuleOperator.StartsWith, false), (RuleOperator.StartsWith, true), (RuleOperator.EndsWith, false), (RuleOperator.EndsWith, true),
            (RuleOperator.Wildcard, false), (RuleOperator.Wildcard, true), (RuleOperator.Regex, false), (RuleOperator.Regex, true),
        ],
    };

    /// <summary>True when the evaluator accepts <paramref name="op"/> for a field of <paramref name="type"/>.</summary>
    public static bool IsCompatible(RuleFieldType type, RuleOperator op) => type switch
    {
        RuleFieldType.Number => op is RuleOperator.Equals or RuleOperator.GreaterThan or RuleOperator.LessThan
            or RuleOperator.GreaterOrEqual or RuleOperator.LessOrEqual,
        RuleFieldType.Boolean => op is RuleOperator.IsTrue or RuleOperator.IsFalse,
        _ => op is RuleOperator.Equals or RuleOperator.Contains or RuleOperator.StartsWith or RuleOperator.EndsWith
            or RuleOperator.Wildcard or RuleOperator.Regex,
    };

    public static IReadOnlyList<Option<RuleGroupChoice>> GroupChoices(bool root) =>
    [
        new(RuleGroupChoice.All, root ? Strings.RuleEditor_MatchAll : Strings.RuleEditor_GroupAll),
        new(RuleGroupChoice.Any, root ? Strings.RuleEditor_MatchAny : Strings.RuleEditor_GroupAny),
        new(RuleGroupChoice.None, root ? Strings.RuleEditor_MatchNone : Strings.RuleEditor_GroupNone),
    ];

    public static RuleGroupChoice ChoiceOf(RuleConditionGroup group) =>
        group.Negate ? RuleGroupChoice.None : group.Mode == RuleGroupMode.Any ? RuleGroupChoice.Any : RuleGroupChoice.All;

    /// <summary>
    /// The negated "all" form (NOT (a AND b)) has no choice of its own; it is shown as "none of" only when it really is an
    /// Any group. Callers check <see cref="IsRepresentable"/> first.
    /// </summary>
    public static (RuleGroupMode Mode, bool Negate) ToModel(RuleGroupChoice choice) => choice switch
    {
        RuleGroupChoice.Any => (RuleGroupMode.Any, false),
        RuleGroupChoice.None => (RuleGroupMode.Any, true),
        _ => (RuleGroupMode.All, false),
    };

    /// <summary>
    /// True when the editor can show <paramref name="root"/> without losing anything: the root and its direct child groups
    /// only, children without further groups, and no negated "all" groups.
    /// </summary>
    public static bool IsRepresentable(RuleConditionGroup? root)
    {
        if (root is null)
        {
            return true;
        }

        if (!IsGroupShapeRepresentable(root))
        {
            return false;
        }

        foreach (var child in root.Groups ?? [])
        {
            if (child is null)
            {
                continue;
            }

            if (!IsGroupShapeRepresentable(child) || (child.Groups ?? []).Any(g => g is not null))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsGroupShapeRepresentable(RuleConditionGroup group) =>
        Enum.IsDefined(group.Mode)
        && !(group.Negate && group.Mode == RuleGroupMode.All)
        && (group.Conditions ?? []).All(c => c is null || (Enum.IsDefined(c.Field) && Enum.IsDefined(c.Operator)));
}

/// <summary>
/// One condition row of the rule editor: [field] [operator incl. "does not"] [value] [case-sensitive]. Only operators that
/// fit the field's type are offered; validation messages are localized and never echo the pattern.
/// </summary>
internal sealed partial class ConditionRowViewModel : ObservableObject
{
    private readonly Action? _changed;
    private readonly RuleEvaluatorOptions _options;
    private Option<RuleField> _selectedField;
    private OperatorChoice _selectedOperator;
    private IReadOnlyList<OperatorChoice> _operators = [];

    public ConditionRowViewModel(RuleCondition? condition, RuleEvaluatorOptions options, Action changed)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(changed);
        _options = options;
        FieldOptions = [.. RuleEditorCatalog.Fields.Select(f => new Option<RuleField>(f, RuleText.Field(f)))];

        var field = condition?.Field ?? RuleField.SenderAddress;
        _selectedField = FieldOptions.FirstOrDefault(o => o.Value == field) ?? FieldOptions[0];
        Value = condition?.Value ?? string.Empty;
        HeaderName = condition?.HeaderName ?? string.Empty;
        CaseSensitive = condition?.CaseSensitive ?? false;
        _selectedOperator = RebuildOperators(condition is null ? null : (condition.Operator, condition.Negate));
        Validate();

        // Assigned last: the initial state is not an edit.
        _changed = changed;
    }

    public IReadOnlyList<Option<RuleField>> FieldOptions { get; }

    /// <summary>The selected field. Changing it keeps the operator when it still fits, otherwise picks the first one.</summary>
    public Option<RuleField> SelectedField
    {
        get => _selectedField;
        set
        {
            // A list control may push null while its items are replaced; the row always has a field.
            if (value is null || value == _selectedField)
            {
                OnPropertyChanged();
                return;
            }

            _selectedField = value;
            OnPropertyChanged();
            SelectedOperator = RebuildOperators((_selectedOperator.Operator, _selectedOperator.Negate));
            NotifyShape();
            Edited();
        }
    }

    public IReadOnlyList<OperatorChoice> Operators
    {
        get => _operators;
        private set => SetProperty(ref _operators, value);
    }

    public OperatorChoice SelectedOperator
    {
        get => _selectedOperator;
        set
        {
            if (value is null || value == _selectedOperator)
            {
                OnPropertyChanged();
                return;
            }

            _selectedOperator = value;
            OnPropertyChanged();
            NotifyShape();
            Edited();
        }
    }

    [ObservableProperty]
    public partial string Value { get; set; }

    [ObservableProperty]
    public partial string HeaderName { get; set; }

    [ObservableProperty]
    public partial bool CaseSensitive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    public RuleField Field => _selectedField.Value;

    public RuleFieldType FieldType => RuleEditorCatalog.TypeOf(Field);

    public bool IsHeaderField => Field == RuleField.Header;

    /// <summary>Boolean fields need no value; the operator says "yes" or "no".</summary>
    public bool ShowsValue => FieldType != RuleFieldType.Boolean;

    public bool ShowsCaseSensitive => FieldType == RuleFieldType.Text;

    /// <summary>Unit shown after numeric values.</summary>
    public string ValueUnit => Field switch
    {
        RuleField.SizeBytes => Strings.RuleEditor_UnitBytes,
        RuleField.AgeMinutes => Strings.RuleEditor_UnitMinutes,
        _ => string.Empty,
    };

    public bool HasValueUnit => ValueUnit.Length > 0;

    /// <summary>Explanation for regular expressions, wildcards and message-text conditions; empty otherwise.</summary>
    public string Note
    {
        get
        {
            var notes = new List<string>();
            if (_selectedOperator.Operator == RuleOperator.Regex)
            {
                notes.Add(UiCulture.Format(Strings.RuleEditor_RegexNote, (int)_options.RegexTimeout.TotalMilliseconds));
            }
            else if (_selectedOperator.Operator == RuleOperator.Wildcard)
            {
                notes.Add(Strings.RuleEditor_WildcardNote);
            }

            if (Field == RuleField.Body)
            {
                notes.Add(Strings.RuleEditor_BodyNote);
            }
            else if (Field == RuleField.Header)
            {
                notes.Add(Strings.RuleEditor_HeaderNote);
            }

            return string.Join(" ", notes);
        }
    }

    public bool HasNote => Note.Length > 0;

    public string ValueWatermark => FieldType == RuleFieldType.Number ? "0" : Strings.RuleEditor_ValueWatermark;

    /// <summary>The condition as configured. Values are kept as typed (trimmed only for numbers and header names).</summary>
    public RuleCondition Build() => new()
    {
        Field = Field,
        Operator = _selectedOperator.Operator,
        Negate = _selectedOperator.Negate,
        Value = FieldType switch
        {
            RuleFieldType.Boolean => string.Empty,
            RuleFieldType.Number => (Value ?? string.Empty).Trim(),
            _ => Value ?? string.Empty,
        },
        HeaderName = IsHeaderField ? (HeaderName ?? string.Empty).Trim() : null,
        CaseSensitive = FieldType == RuleFieldType.Text && CaseSensitive,
    };

    /// <summary>Checks the row; sets <see cref="Error"/> to a localized message or null.</summary>
    public bool Validate()
    {
        Error = ComputeError();
        return Error is null;
    }

    partial void OnValueChanged(string value) => Edited();

    partial void OnHeaderNameChanged(string value) => Edited();

    partial void OnCaseSensitiveChanged(bool value) => Edited();

    private string? ComputeError()
    {
        if (IsHeaderField && string.IsNullOrWhiteSpace(HeaderName))
        {
            return Strings.RuleValidation_HeaderNameMissing;
        }

        var value = Value ?? string.Empty;
        switch (FieldType)
        {
            case RuleFieldType.Number:
                return long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number >= 0
                    ? null
                    : Strings.RuleValidation_NumberInvalid;
            case RuleFieldType.Boolean:
                return null;
        }

        // An empty "contains"/"starts with"/pattern matches every message; "equals empty" is PopMan's "is empty".
        if (value.Length == 0 && _selectedOperator.Operator != RuleOperator.Equals)
        {
            return Strings.RuleValidation_ValueMissing;
        }

        if (_selectedOperator.Operator is RuleOperator.Regex or RuleOperator.Wildcard)
        {
            if (value.Length > _options.MaxPatternLength)
            {
                return UiCulture.Format(Strings.RuleValidation_PatternTooLong, _options.MaxPatternLength);
            }

            if (_selectedOperator.Operator == RuleOperator.Regex)
            {
                try
                {
                    // Parsing only; nothing is matched here.
                    _ = new Regex(value, RegexOptions.CultureInvariant, _options.RegexTimeout);
                }
                catch (ArgumentException)
                {
                    return Strings.RuleValidation_RegexInvalid;
                }
            }
        }

        return null;
    }

    private OperatorChoice RebuildOperators((RuleOperator Operator, bool Negate)? preferred)
    {
        var type = FieldType;
        var choices = RuleEditorCatalog.OperatorsFor(type)
            .Select(p => new OperatorChoice(p.Operator, p.Negate, RuleText.Operator(p.Operator, p.Negate)))
            .ToList();

        OperatorChoice? selected = null;
        if (preferred is { } wanted)
        {
            selected = choices.FirstOrDefault(c => c.Operator == wanted.Operator && c.Negate == wanted.Negate);
            if (selected is null && RuleEditorCatalog.IsCompatible(type, wanted.Operator))
            {
                // A valid combination the editor does not list (e.g. a negated boolean from an import): keep it selectable.
                selected = new OperatorChoice(wanted.Operator, wanted.Negate, RuleText.Operator(wanted.Operator, wanted.Negate));
                choices.Add(selected);
            }
        }

        Operators = choices;
        return selected ?? choices[0];
    }

    private void NotifyShape()
    {
        OnPropertyChanged(nameof(Field));
        OnPropertyChanged(nameof(FieldType));
        OnPropertyChanged(nameof(IsHeaderField));
        OnPropertyChanged(nameof(ShowsValue));
        OnPropertyChanged(nameof(ShowsCaseSensitive));
        OnPropertyChanged(nameof(ValueUnit));
        OnPropertyChanged(nameof(HasValueUnit));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(HasNote));
        OnPropertyChanged(nameof(ValueWatermark));
    }

    private void Edited()
    {
        if (_changed is null)
        {
            return;
        }

        Validate();
        _changed();
    }
}

/// <summary>A nested condition group ("any of" / "all of" / "none of" these conditions). One nesting level only.</summary>
internal sealed partial class ConditionGroupViewModel : ObservableObject
{
    private readonly Action _changed;
    private readonly RuleEvaluatorOptions _options;
    private Option<RuleGroupChoice> _selectedMode;

    public ConditionGroupViewModel(RuleConditionGroup? group, RuleEvaluatorOptions options, Action changed)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(changed);
        _options = options;
        _changed = changed;
        ModeOptions = RuleEditorCatalog.GroupChoices(root: false);
        var choice = group is null ? RuleGroupChoice.Any : RuleEditorCatalog.ChoiceOf(group);
        _selectedMode = ModeOptions.First(o => o.Value == choice);
        foreach (var condition in group?.Conditions ?? [])
        {
            if (condition is not null)
            {
                Conditions.Add(new ConditionRowViewModel(condition, options, changed));
            }
        }

        if (group is null)
        {
            Conditions.Add(new ConditionRowViewModel(null, options, changed));
        }
    }

    public IReadOnlyList<Option<RuleGroupChoice>> ModeOptions { get; }

    public Option<RuleGroupChoice> SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (value is null || value == _selectedMode)
            {
                OnPropertyChanged();
                return;
            }

            _selectedMode = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public ObservableCollection<ConditionRowViewModel> Conditions { get; } = [];

    public bool HasError => Conditions.Count == 0 || Conditions.Any(c => c.HasError);

    [RelayCommand]
    private void AddCondition()
    {
        Conditions.Add(new ConditionRowViewModel(null, _options, _changed));
        _changed();
    }

    [RelayCommand]
    private void RemoveCondition(ConditionRowViewModel? row)
    {
        if (row is not null && Conditions.Remove(row))
        {
            _changed();
        }
    }

    public RuleConditionGroup Build()
    {
        var (mode, negate) = RuleEditorCatalog.ToModel(_selectedMode.Value);
        return new RuleConditionGroup
        {
            Mode = mode,
            Negate = negate,
            Conditions = [.. Conditions.Select(c => c.Build())],
        };
    }
}
