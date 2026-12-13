namespace MailMonitor.Core.Import;

/// <summary>
/// A machine-readable remark about an import source or item. The UI localizes <see cref="Code"/> (a constant from
/// <see cref="ImportNoticeCodes"/>) and may show <see cref="Argument"/> (a key name, protocol name, folder name or
/// similar non-secret token). Notices never contain passwords, tokens, password-like values or full e-mail addresses.
/// </summary>
public sealed record ImportNotice
{
    public required string Code { get; init; }

    public ImportNoticeSeverity Severity { get; init; } = ImportNoticeSeverity.Info;

    /// <summary>Optional non-secret detail (key name, protocol name, rule area, ...); never a value of a secret key.</summary>
    public string? Argument { get; init; }

    /// <summary>1-based line number in the source file, when the notice refers to a line.</summary>
    public int? Line { get; init; }

    public static ImportNotice Info(string code, string? argument = null, int? line = null) =>
        new() { Code = code, Severity = ImportNoticeSeverity.Info, Argument = argument, Line = line };

    public static ImportNotice Warning(string code, string? argument = null, int? line = null) =>
        new() { Code = code, Severity = ImportNoticeSeverity.Warning, Argument = argument, Line = line };

    public static ImportNotice Error(string code, string? argument = null, int? line = null) =>
        new() { Code = code, Severity = ImportNoticeSeverity.Error, Argument = argument, Line = line };
}

/// <summary>
/// Stable notice codes. The desktop maps each to a localized string (suggested resource key
/// <c>Import_Notice_&lt;Code&gt;</c>); <see cref="ImportNotice.Argument"/> fills the placeholder where one exists.
/// </summary>
public static class ImportNoticeCodes
{
    // Source-level
    public const string SourceEncodingUtf8 = nameof(SourceEncodingUtf8);
    public const string SourceEncodingUtf8Detected = nameof(SourceEncodingUtf8Detected);
    public const string SourceEncodingCodePage = nameof(SourceEncodingCodePage);
    public const string SourceLineEndingsNotCrlf = nameof(SourceLineEndingsNotCrlf);
    public const string SourceEmptyIniUseRegistry = nameof(SourceEmptyIniUseRegistry);
    public const string SourceAppMayBeRunning = nameof(SourceAppMayBeRunning);
    public const string SourceUnknownSection = nameof(SourceUnknownSection);
    public const string SourceUnknownKey = nameof(SourceUnknownKey);
    public const string SourceValueNameCaseMismatch = nameof(SourceValueNameCaseMismatch);
    public const string SourceValueIgnoredByPopMan = nameof(SourceValueIgnoredByPopMan);
    public const string SourcePossiblyDoubleEscaped = nameof(SourcePossiblyDoubleEscaped);
    public const string SourceUnsupportedValueType = nameof(SourceUnsupportedValueType);
    public const string SourceLimitExceeded = nameof(SourceLimitExceeded);
    public const string SourceFileMissing = nameof(SourceFileMissing);
    public const string SourceFileTooLarge = nameof(SourceFileTooLarge);
    public const string SourceFileUnreadable = nameof(SourceFileUnreadable);
    public const string SourceBinaryContent = nameof(SourceBinaryContent);
    public const string SourceParseErrors = nameof(SourceParseErrors);
    public const string SourcePasswordsNotImported = nameof(SourcePasswordsNotImported);
    public const string SourceNoAccounts = nameof(SourceNoAccounts);
    public const string SourceRulesFileNameRejected = nameof(SourceRulesFileNameRejected);

    // Accounts
    public const string AccountPasswordRequired = nameof(AccountPasswordRequired);
    public const string AccountPasswordWasSaved = nameof(AccountPasswordWasSaved);
    public const string AccountSignInRequired = nameof(AccountSignInRequired);
    public const string AccountSecurityUpgraded = nameof(AccountSecurityUpgraded);
    public const string AccountImplicitTlsAvailable = nameof(AccountImplicitTlsAvailable);
    public const string AccountApopNotSupported = nameof(AccountApopNotSupported);
    public const string AccountPluginProtocol = nameof(AccountPluginProtocol);
    public const string AccountProtocolCaseMismatch = nameof(AccountProtocolCaseMismatch);
    public const string AccountProtocolUnsupported = nameof(AccountProtocolUnsupported);
    public const string AccountMissingRequiredKey = nameof(AccountMissingRequiredKey);
    public const string AccountNumberingGap = nameof(AccountNumberingGap);
    public const string AccountHostInvalid = nameof(AccountHostInvalid);
    public const string AccountHostIpLiteral = nameof(AccountHostIpLiteral);
    public const string AccountPortInvalid = nameof(AccountPortInvalid);
    public const string AccountUserNameMissing = nameof(AccountUserNameMissing);
    public const string AccountMicrosoftOAuth = nameof(AccountMicrosoftOAuth);
    public const string AccountGoogleGmailApi = nameof(AccountGoogleGmailApi);
    public const string AccountOAuthRegistrationUnavailable = nameof(AccountOAuthRegistrationUnavailable);
    public const string AccountOAuthProviderUnsupported = nameof(AccountOAuthProviderUnsupported);
    public const string AccountAuthMethodUnsupported = nameof(AccountAuthMethodUnsupported);
    public const string AccountRetrievalPolicyNotMapped = nameof(AccountRetrievalPolicyNotMapped);
    public const string AccountTimeoutNotMapped = nameof(AccountTimeoutNotMapped);
    public const string AccountMessageLimitNotMapped = nameof(AccountMessageLimitNotMapped);
    public const string AccountUidlSettingIgnored = nameof(AccountUidlSettingIgnored);
    public const string AccountFolderFromParameters = nameof(AccountFolderFromParameters);
    public const string AccountParameterNotImported = nameof(AccountParameterNotImported);
    public const string AccountExpungeNotImported = nameof(AccountExpungeNotImported);
    public const string AccountDuplicateExisting = nameof(AccountDuplicateExisting);
    public const string AccountDuplicateInSource = nameof(AccountDuplicateInSource);
    public const string AccountPreviouslyImported = nameof(AccountPreviouslyImported);
    public const string AccountSameAddressExists = nameof(AccountSameAddressExists);
    public const string AccountDisplayNameExists = nameof(AccountDisplayNameExists);
    public const string AccountAllFoldersCheckNotMapped = nameof(AccountAllFoldersCheckNotMapped);
    public const string AccountAutoCheckDisabled = nameof(AccountAutoCheckDisabled);
    public const string AccountIsDefault = nameof(AccountIsDefault);
    public const string AccountServerTypeUnsupported = nameof(AccountServerTypeUnsupported);
    public const string AccountLocalFoldersSkipped = nameof(AccountLocalFoldersSkipped);
    public const string AccountDeferredToOtherAccount = nameof(AccountDeferredToOtherAccount);
    public const string AccountPollIntervalClamped = nameof(AccountPollIntervalClamped);
    public const string AccountDisabledInSource = nameof(AccountDisabledInSource);
    public const string AccountValidationFailed = nameof(AccountValidationFailed);

    // Rules and sender lists
    public const string RuleSyntaxError = nameof(RuleSyntaxError);
    public const string RuleUndefinedReference = nameof(RuleUndefinedReference);
    public const string RuleFileWouldBeRejectedByPopMan = nameof(RuleFileWouldBeRejectedByPopMan);
    public const string RuleAreaApproximated = nameof(RuleAreaApproximated);
    public const string RuleAreaUnsupported = nameof(RuleAreaUnsupported);
    public const string RuleRequiresBody = nameof(RuleRequiresBody);
    public const string RuleWordMatchApproximated = nameof(RuleWordMatchApproximated);
    public const string RuleRegexVerify = nameof(RuleRegexVerify);
    public const string RuleRegexInvalid = nameof(RuleRegexInvalid);
    public const string RuleConcatenationUnsupported = nameof(RuleConcatenationUnsupported);
    public const string RuleDeleteWasImmediate = nameof(RuleDeleteWasImmediate);
    public const string RuleSimulationMode = nameof(RuleSimulationMode);
    public const string RuleMarkReadChangesServer = nameof(RuleMarkReadChangesServer);
    public const string RulePrependSubjectAsCategory = nameof(RulePrependSubjectAsCategory);
    public const string RuleActionUnsupported = nameof(RuleActionUnsupported);
    public const string RuleSoundFileNotImported = nameof(RuleSoundFileNotImported);
    public const string RuleColorInvalid = nameof(RuleColorInvalid);
    public const string RuleAccountUnmatched = nameof(RuleAccountUnmatched);
    public const string RuleDisabledUnsupported = nameof(RuleDisabledUnsupported);
    public const string RuleNoSupportedActions = nameof(RuleNoSupportedActions);
    public const string RuleDuplicate = nameof(RuleDuplicate);
    public const string RuleTooLarge = nameof(RuleTooLarge);
    public const string RuleBlackListWasDelete = nameof(RuleBlackListWasDelete);
    public const string RuleWhiteListPartial = nameof(RuleWhiteListPartial);
    public const string RuleListEntryInvalid = nameof(RuleListEntryInvalid);

    // Global settings
    public const string SettingNotSupported = nameof(SettingNotSupported);
    public const string SettingObsolete = nameof(SettingObsolete);
    public const string SettingStartupPasswordPresent = nameof(SettingStartupPasswordPresent);
    public const string SettingValueOutOfRange = nameof(SettingValueOutOfRange);
    public const string SettingLanguageUnsupported = nameof(SettingLanguageUnsupported);
    public const string SettingSoundFileNotImported = nameof(SettingSoundFileNotImported);
    public const string SettingNotifyPolicyDiffers = nameof(SettingNotifyPolicyDiffers);
    public const string SettingAutoCheckDisabled = nameof(SettingAutoCheckDisabled);
    public const string SettingLayoutNotImported = nameof(SettingLayoutNotImported);
    public const string SettingDeleteAlwaysSafe = nameof(SettingDeleteAlwaysSafe);

    // Apply
    public const string ApplyLedgerNotWritten = nameof(ApplyLedgerNotWritten);
    public const string ApplyRuleScopeUnresolved = nameof(ApplyRuleScopeUnresolved);
}
