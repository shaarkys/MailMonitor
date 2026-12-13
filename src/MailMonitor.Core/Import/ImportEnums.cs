namespace MailMonitor.Core.Import;

/// <summary>Application whose settings are imported.</summary>
public enum ImportSourceKind
{
    PopMan = 0,
    Thunderbird = 1,
}

/// <summary>What an <see cref="ImportSourceLocation"/> points at.</summary>
public enum ImportLocationKind
{
    /// <summary>A <c>PopMan.ini</c> file (portable mode); the data folder is <c>Data\</c> next to it.</summary>
    PopManIniFile = 0,

    /// <summary>A PopMan program folder chosen by the user; only <c>PopMan.ini</c> and <c>Data\</c> inside it are used.</summary>
    PopManProgramFolder = 1,

    /// <summary><c>HKCU\Software\PopMan</c> (installed mode, Windows only) with the <c>%APPDATA%\PopMan</c> data folder.</summary>
    PopManRegistry = 2,

    /// <summary>Only a PopMan data folder (rules and sender lists, no account settings).</summary>
    PopManDataFolder = 3,

    /// <summary>A Thunderbird profile folder; only its <c>prefs.js</c> is read.</summary>
    ThunderbirdProfile = 4,
}

/// <summary>Severity of an <see cref="ImportNotice"/>.</summary>
public enum ImportNoticeSeverity
{
    /// <summary>A mapping detail the user may want to know.</summary>
    Info = 0,

    /// <summary>Behaviour differs from the source application or the user must act (e.g. enter a password).</summary>
    Warning = 1,

    /// <summary>The item cannot be imported as it is.</summary>
    Error = 2,
}

/// <summary>Proposed handling of an imported item, shown in the preview.</summary>
public enum ImportItemStatus
{
    /// <summary>Can be imported; selected by default.</summary>
    Ready = 0,

    /// <summary>Can be imported, but the user should review the notices (e.g. missing data, approximated rule semantics).</summary>
    NeedsReview = 1,

    /// <summary>Matches an existing account or an earlier import; skipped by default.</summary>
    Duplicate = 2,
}

/// <summary>What <see cref="IImportService.ApplyAsync"/> does with a selected item that is a duplicate.</summary>
public enum ImportDuplicateAction
{
    /// <summary>Do not import the item (default). Rules referring to the account are bound to the existing account.</summary>
    Skip = 0,

    /// <summary>Import the item as an additional, separate account or rule (explicit user choice).</summary>
    AddAsNew = 1,
}

/// <summary>Outcome of one item in <see cref="ImportResult"/>.</summary>
public enum ImportItemOutcome
{
    Imported = 0,

    /// <summary>Not selected by the user.</summary>
    NotSelected = 1,

    /// <summary>Skipped because it duplicates an existing account or rule.</summary>
    SkippedDuplicate = 2,

    /// <summary>Rejected by validation; see the notices.</summary>
    Invalid = 3,
}
