using MailMonitor.Core.Accounts;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The rule editor: field/operator typing, validation, dirty tracking and the destructive authorization gate.</summary>
public sealed class RuleEditorTests
{
    private static readonly AccountSettings Personal = MainViewModelFixture.Account("Personal");
    private static readonly AccountSettings Work = MainViewModelFixture.Account("Work");

    [Fact]
    public void Mark_for_deletion_is_loaded_built_and_described()
    {
        var editor = new RuleEditorViewModel(SavedRule(new RuleAction { Kind = RuleActionKind.MarkForDeletion }), Context(), isNew: false);
        Assert.True(editor.MarkForDeletion);
        Assert.Contains(editor.BuildRule().Actions, a => a.Kind == RuleActionKind.MarkForDeletion);
        // Not destructive: the rule needs no authorization for it.
        Assert.False(editor.BuildRule().DestructiveActionsAuthorized);

        editor.MarkForDeletion = false;
        Assert.DoesNotContain(editor.BuildRule().Actions, a => a.Kind == RuleActionKind.MarkForDeletion);
        Assert.Equal(Strings.RuleAction_MarkForDeletion, RuleText.Action(RuleActionKind.MarkForDeletion));
    }

    private static RuleEditorContext Context(int cap = 25, bool reportSpam = false) =>
        new([Personal, Work], cap, reportSpam, new RuleEvaluatorOptions());

    private static MailRule SavedRule(params RuleAction[] actions) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Newsletters",
        Conditions = new RuleConditionGroup
        {
            Conditions = [new RuleCondition { Field = RuleField.SenderDomain, Operator = RuleOperator.EndsWith, Value = "news.example.com" }],
        },
        Actions = actions.Length == 0 ? [new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#2E7D32" }] : actions,
    };

    [Theory]
    [InlineData(RuleField.SizeBytes, 1)]
    [InlineData(RuleField.AgeMinutes, 1)]
    [InlineData(RuleField.HasAttachments, 2)]
    [InlineData(RuleField.IsRead, 2)]
    [InlineData(RuleField.Subject, 0)]
    [InlineData(RuleField.Body, 0)]
    [InlineData(RuleField.Header, 0)]
    public void Every_offered_operator_fits_the_field_type(RuleField field, int expected)
    {
        var type = RuleEditorCatalog.TypeOf(field);
        Assert.Equal((RuleFieldType)expected, type);
        var operators = RuleEditorCatalog.OperatorsFor(type);
        Assert.NotEmpty(operators);
        Assert.All(operators, o => Assert.True(RuleEditorCatalog.IsCompatible(type, o.Operator)));
    }

    [Fact]
    public void Numeric_fields_offer_comparisons_and_booleans_offer_only_yes_or_no()
    {
        var numeric = RuleEditorCatalog.OperatorsFor(RuleFieldType.Number).Select(o => o.Operator).ToHashSet();
        Assert.Contains(RuleOperator.GreaterThan, numeric);
        Assert.Contains(RuleOperator.LessOrEqual, numeric);
        Assert.DoesNotContain(RuleOperator.Regex, numeric);

        var boolean = RuleEditorCatalog.OperatorsFor(RuleFieldType.Boolean).Select(o => o.Operator).ToList();
        Assert.Equal([RuleOperator.IsTrue, RuleOperator.IsFalse], boolean);

        var text = RuleEditorCatalog.OperatorsFor(RuleFieldType.Text);
        Assert.Contains(text, o => o.Operator == RuleOperator.Contains && o.Negate);
        Assert.Contains(text, o => o.Operator == RuleOperator.Regex);
        Assert.Contains(text, o => o.Operator == RuleOperator.Wildcard);
        Assert.DoesNotContain(text, o => o.Operator == RuleOperator.GreaterThan);
    }

    [Fact]
    public void Changing_the_field_to_another_type_picks_a_fitting_operator_and_validates_the_value()
    {
        var edits = 0;
        var row = new ConditionRowViewModel(
            new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "abc" },
            new RuleEvaluatorOptions(),
            () => edits++);
        Assert.Equal(0, edits);
        Assert.True(row.Validate());

        row.SelectedField = row.FieldOptions.Single(o => o.Value == RuleField.SizeBytes);

        Assert.True(edits > 0);
        Assert.True(RuleEditorCatalog.IsCompatible(RuleFieldType.Number, row.SelectedOperator.Operator));
        Assert.False(row.Validate());
        Assert.Equal(Strings.RuleValidation_NumberInvalid, row.Error);
        Assert.Equal(Strings.RuleEditor_UnitBytes, row.ValueUnit);

        row.Value = "1048576";
        Assert.True(row.Validate());
        var built = row.Build();
        Assert.Equal(RuleField.SizeBytes, built.Field);
        Assert.False(built.CaseSensitive);

        row.SelectedField = row.FieldOptions.Single(o => o.Value == RuleField.HasAttachments);
        Assert.False(row.ShowsValue);
        Assert.Contains(row.SelectedOperator.Operator, new[] { RuleOperator.IsTrue, RuleOperator.IsFalse });
        Assert.True(row.Validate());
    }

    [Fact]
    public void A_broken_regex_and_a_missing_header_name_are_reported_in_the_ui_language()
    {
        var row = new ConditionRowViewModel(
            new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Regex, Value = "([a-z" },
            new RuleEvaluatorOptions(),
            () => { });
        Assert.False(row.Validate());
        Assert.Equal(Strings.RuleValidation_RegexInvalid, row.Error);
        Assert.DoesNotContain("([a-z", row.Error, StringComparison.Ordinal);
        Assert.Contains("ms", row.Note, StringComparison.Ordinal); // the timeout note

        row.SelectedField = row.FieldOptions.Single(o => o.Value == RuleField.Header);
        row.SelectedOperator = row.Operators.First(o => o.Operator == RuleOperator.Contains && !o.Negate);
        row.Value = "yes";
        Assert.False(row.Validate());
        Assert.Equal(Strings.RuleValidation_HeaderNameMissing, row.Error);
        row.HeaderName = "List-Unsubscribe";
        Assert.True(row.Validate());
    }

    [Fact]
    public void A_negated_operator_round_trips_to_the_model()
    {
        var row = new ConditionRowViewModel(null, new RuleEvaluatorOptions(), () => { });
        row.SelectedField = row.FieldOptions.Single(o => o.Value == RuleField.Subject);
        row.SelectedOperator = row.Operators.Single(o => o.Operator == RuleOperator.Contains && o.Negate);
        row.Value = "invoice";

        var built = row.Build();
        Assert.Equal(RuleOperator.Contains, built.Operator);
        Assert.True(built.Negate);
        Assert.Equal(Strings.RuleOp_NotContains, row.SelectedOperator.Label);
    }

    [Fact]
    public void A_none_of_group_is_saved_as_a_negated_any_group()
    {
        var editor = new RuleEditorViewModel(SavedRule(), Context(), isNew: false);
        editor.AddGroupCommand.Execute(null);
        var group = Assert.Single(editor.Groups);
        group.SelectedMode = group.ModeOptions.Single(o => o.Value == RuleGroupChoice.None);
        group.Conditions[0].Value = "a@example.com";
        group.AddConditionCommand.Execute(null);
        group.Conditions[1].Value = "b@example.com";

        Assert.True(editor.Revalidate());
        var rule = editor.BuildRule();
        var nested = Assert.Single(rule.Conditions.Groups);
        Assert.Equal(RuleGroupMode.Any, nested.Mode);
        Assert.True(nested.Negate);
        Assert.Equal(2, nested.Conditions.Count);
        Assert.Empty(RuleValidator.Validate(rule));
    }

    [Fact]
    public void A_loaded_rule_is_clean_and_renaming_it_keeps_the_content_fingerprint()
    {
        var original = SavedRule();
        var editor = new RuleEditorViewModel(original, Context(), isNew: false);
        Assert.False(editor.IsDirty);
        Assert.Same(original.Conditions, editor.BuildRule().Conditions);

        editor.Name = "Renamed";
        Assert.True(editor.IsDirty);
        Assert.Equal(RuleFingerprint.ComputeRule(original), RuleFingerprint.ComputeRule(editor.BuildRule()));

        editor.Name = original.Name;
        Assert.False(editor.IsDirty);

        editor.Flag = true;
        Assert.True(editor.IsDirty);
        editor.RevertEdits();
        Assert.False(editor.IsDirty);
        Assert.False(editor.Flag);
    }

    [Fact]
    public void Validation_lists_missing_parts_in_the_ui_language()
    {
        var editor = new RuleEditorViewModel(
            new MailRule { Id = Guid.NewGuid(), Name = " ", Conditions = new RuleConditionGroup(), Actions = [] },
            Context(),
            isNew: true);
        editor.AppliesToSelectedAccounts = true;

        Assert.False(editor.Revalidate());
        Assert.Contains(Strings.RuleValidation_NameEmpty, editor.Errors);
        Assert.Contains(Strings.RuleValidation_NoAccountSelected, editor.Errors);
        Assert.Contains(Strings.RuleValidation_NoActions, editor.Errors);
        Assert.Contains(Strings.RuleValidation_ConditionErrors, editor.Errors); // the new empty row

        editor.Name = "Rule";
        editor.AccountChoices[0].IsSelected = true;
        editor.Conditions[0].Value = "x@example.com";
        editor.Highlight = true;
        editor.HighlightColor = "red";
        Assert.False(editor.Revalidate());
        Assert.Equal([Strings.RuleValidation_ColorInvalid], editor.Errors);

        editor.HighlightColor = "#123abc";
        Assert.True(editor.Revalidate());
        var rule = editor.BuildRule();
        Assert.Equal([Personal.Id], rule.AccountScope);
        Assert.Equal("#123ABC", Assert.Single(rule.Actions).Argument, ignoreCase: true);
    }

    [Fact]
    public void A_destructive_action_needs_the_explicit_authorization_and_changing_it_withdraws_it()
    {
        var editor = new RuleEditorViewModel(SavedRule(), Context(cap: 7, reportSpam: true), isNew: false);
        Assert.False(editor.HasDestructive);
        Assert.DoesNotContain(editor.DestructiveOptions, o => o.Value is null && o.Label != Strings.RuleEditor_DestructiveNone);

        editor.SelectedDestructive = editor.DestructiveOptions.Single(o => o.Value == RuleActionKind.MoveToTrash);
        editor.IsActiveMode = true;
        Assert.True(editor.HasDestructive);
        Assert.Contains("7", editor.DestructiveWarningText, StringComparison.Ordinal);
        Assert.Equal(Strings.RuleEditor_Authorize_MoveToTrash, editor.AuthorizationText);

        // Without the checkbox the rule is saved unauthorized and the editor says so.
        Assert.True(editor.Revalidate());
        Assert.Contains(Strings.RuleNotice_NotAuthorized, editor.Notices);
        Assert.False(editor.BuildRule().DestructiveActionsAuthorized);

        editor.DestructiveAuthorized = true;
        Assert.True(editor.Revalidate());
        Assert.DoesNotContain(Strings.RuleNotice_NotAuthorized, editor.Notices);
        var rule = editor.BuildRule();
        Assert.True(rule.DestructiveActionsAuthorized);
        Assert.Contains(rule.Actions, a => a.Kind == RuleActionKind.MoveToTrash);

        // Another destructive kind never inherits the authorization.
        editor.SelectedDestructive = editor.DestructiveOptions.Single(o => o.Value == RuleActionKind.ReportSpam);
        Assert.False(editor.DestructiveAuthorized);
        Assert.False(editor.BuildRule().DestructiveActionsAuthorized);

        // Removing the destructive action never leaves an authorization behind.
        editor.DestructiveAuthorized = true;
        editor.SelectedDestructive = editor.DestructiveOptions.Single(o => o.Value is null);
        Assert.False(editor.BuildRule().DestructiveActionsAuthorized);
    }

    [Fact]
    public void Report_spam_is_offered_only_when_a_provider_supports_it()
    {
        var without = new RuleEditorViewModel(SavedRule(), Context(reportSpam: false), isNew: false);
        Assert.DoesNotContain(without.DestructiveOptions, o => o.Value == RuleActionKind.ReportSpam);

        var with = new RuleEditorViewModel(SavedRule(), Context(reportSpam: true), isNew: false);
        Assert.Contains(with.DestructiveOptions, o => o.Value == RuleActionKind.ReportSpam);
    }

    [Fact]
    public void Move_to_folder_needs_a_folder_and_one_scoped_account_to_list_folders()
    {
        var loads = 0;
        var context = Context() with
        {
            LoadFolders = (_, _) =>
            {
                loads++;
                return Task.FromResult<IReadOnlyList<Core.Messages.MailFolder>>(
                    [new Core.Messages.MailFolder("f1", "Archive", Core.Messages.FolderRole.Archive, Core.Messages.FolderKind.Folder)]);
            },
        };
        var editor = new RuleEditorViewModel(SavedRule(), context, isNew: false);
        editor.SelectedDestructive = editor.DestructiveOptions.Single(o => o.Value == RuleActionKind.MoveToFolder);
        Assert.False(editor.Revalidate());
        Assert.Contains(Strings.RuleValidation_FolderMissing, editor.Errors);

        editor.LoadFoldersCommand.Execute(null);
        Assert.Equal(0, loads);
        Assert.Equal(Strings.RuleEditor_FoldersNeedOneAccount, editor.FolderStatus);

        editor.AppliesToSelectedAccounts = true;
        editor.AccountChoices[1].IsSelected = true;
        editor.LoadFoldersCommand.Execute(null);
        Assert.Equal(1, loads);
        editor.SelectedFolderChoice = Assert.Single(editor.FolderChoices);
        Assert.Equal("f1", editor.MoveFolder);
        Assert.True(editor.Revalidate());
        Assert.Equal("f1", editor.BuildRule().Actions.Single(a => a.Kind == RuleActionKind.MoveToFolder).Argument);
    }

    [Fact]
    public void Play_sound_offers_the_known_sounds_and_keeps_an_unknown_name()
    {
        var editor = new RuleEditorViewModel(SavedRule(), Context(), isNew: false);
        editor.PlaySound = true;
        editor.SoundName = "chime";
        Assert.True(editor.Revalidate());
        Assert.Contains(editor.BuildRule().Actions, a => a.Kind == RuleActionKind.PlaySound && a.Argument == "chime");
        Assert.Equal("mail", editor.SelectedSound.Value); // what is played for it

        editor.SelectedSound = editor.RuleSoundOptions.Single(o => o.Value == "reminder");
        Assert.Contains(editor.BuildRule().Actions, a => a.Kind == RuleActionKind.PlaySound && a.Argument == "reminder");
        editor.SelectedSound = editor.RuleSoundOptions[0];
        Assert.Contains(editor.BuildRule().Actions, a => a.Kind == RuleActionKind.PlaySound && a.Argument is null);
    }

    [Fact]
    public void Unknown_scope_accounts_are_kept_so_the_rule_never_widens()
    {
        var removed = AccountId.New();
        var rule = SavedRule() with { AccountScope = [removed] };
        var editor = new RuleEditorViewModel(rule, Context(), isNew: false);
        Assert.True(editor.AppliesToSelectedAccounts);
        Assert.True(editor.HasUnknownScopeAccounts);
        Assert.True(editor.Revalidate());
        Assert.Equal([removed], editor.BuildRule().AccountScope);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void A_condition_tree_deeper_than_the_editor_is_kept_unchanged()
    {
        var deep = new RuleConditionGroup
        {
            Groups =
            [
                new RuleConditionGroup
                {
                    Groups = [new RuleConditionGroup { Conditions = [new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "x" }] }],
                },
            ],
        };
        var rule = SavedRule() with { Conditions = deep };
        var editor = new RuleEditorViewModel(rule, Context(), isNew: false);
        Assert.True(editor.IsConditionTreeTooComplex);
        editor.Name = "Changed";
        Assert.Same(deep, editor.BuildRule().Conditions);
        Assert.NotEmpty(editor.ComplexConditionsText);
    }

    [Fact]
    public void List_caption_puts_server_actions_first_and_omits_the_colour_code()
    {
        var editor = new RuleEditorViewModel(
            SavedRule(
                new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#C62828" },
                new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = "Suspicious" },
                new RuleAction { Kind = RuleActionKind.MoveToTrash }),
            Context(),
            isNew: false);

        Assert.StartsWith(RuleText.Action(RuleActionKind.MoveToTrash), editor.ListCaption, StringComparison.Ordinal);
        Assert.DoesNotContain("#C62828", editor.ListCaption, StringComparison.Ordinal);
        Assert.Contains(RuleText.Action(RuleActionKind.Highlight), editor.ListCaption, StringComparison.Ordinal);
    }

    [Fact]
    public void Destructive_badge_says_when_the_rule_is_not_authorized()
    {
        var editor = new RuleEditorViewModel(SavedRule(new RuleAction { Kind = RuleActionKind.MoveToTrash }), Context(), isNew: false);
        Assert.True(editor.HasDestructiveBadge);
        Assert.False(editor.IsDestructiveBadgeWarning);
        Assert.Equal(Strings.Rules_Badge_DestructiveNotAuthorized, editor.DestructiveBadgeText);
        Assert.Contains(Strings.RuleEditor_DestructiveTrashNote, editor.DestructiveWarningText, StringComparison.Ordinal);

        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        editor.DestructiveAuthorized = true;

        Assert.True(editor.IsDestructiveBadgeWarning);
        Assert.Equal(Strings.Rules_Badge_Destructive, editor.DestructiveBadgeText);
        Assert.Contains(nameof(RuleEditorViewModel.DestructiveBadgeText), changes);
    }

    [Fact]
    public void Colour_swatches_have_a_localized_accessible_name()
    {
        var option = new ColorOption("#2E7D32");
        Assert.Equal(UiCulture.Format(Strings.Common_ColorSwatch, "#2E7D32"), option.AccessibleName);
        Assert.NotEqual(option.Hex, option.AccessibleName);
    }
}
