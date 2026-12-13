namespace MailMonitor.Core.Import;

/// <summary>
/// A place an import can be read from: either discovered (<see cref="IImportService.DiscoverAsync"/>) or chosen by
/// the user (create with the factory methods). Locations are plain data; nothing is read until
/// <see cref="IImportService.ReadAsync"/>.
/// </summary>
public sealed record ImportSourceLocation
{
    public required ImportSourceKind Source { get; init; }

    public required ImportLocationKind Kind { get; init; }

    /// <summary>
    /// File or folder path (<c>PopMan.ini</c>, PopMan program folder, data folder, Thunderbird profile folder).
    /// Null for <see cref="ImportLocationKind.PopManRegistry"/>.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>Data folder for rules and sender lists (PopMan registry mode); null when it derives from <see cref="Path"/>.</summary>
    public string? DataFolder { get; init; }

    /// <summary>Short non-secret label: the Thunderbird profile name, or null for PopMan.</summary>
    public string? Label { get; init; }

    /// <summary>True for the default Thunderbird profile (installs.ini / profiles.ini <c>Default</c>).</summary>
    public bool IsDefault { get; init; }

    /// <summary>Remarks found during discovery (for example "PopMan may be running").</summary>
    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    /// <summary>A <c>PopMan.ini</c> chosen by the user (portable mode; data in the <c>Data</c> folder beside it).</summary>
    public static ImportSourceLocation ForPopManIniFile(string iniPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(iniPath);
        return new() { Source = ImportSourceKind.PopMan, Kind = ImportLocationKind.PopManIniFile, Path = iniPath };
    }

    /// <summary>A PopMan program folder chosen by the user; only <c>PopMan.ini</c> and <c>Data</c> in it are used.</summary>
    public static ImportSourceLocation ForPopManProgramFolder(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        return new() { Source = ImportSourceKind.PopMan, Kind = ImportLocationKind.PopManProgramFolder, Path = folderPath };
    }

    /// <summary>A Thunderbird profile folder chosen by the user; only <c>prefs.js</c> in it is read.</summary>
    public static ImportSourceLocation ForThunderbirdProfile(string profileFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileFolder);
        return new() { Source = ImportSourceKind.Thunderbird, Kind = ImportLocationKind.ThunderbirdProfile, Path = profileFolder };
    }
}

/// <summary>Result of <see cref="IImportService.DiscoverAsync"/>.</summary>
public sealed record ImportDiscoveryResult(IReadOnlyList<ImportSourceLocation> Candidates, IReadOnlyList<ImportNotice> Notices)
{
    public static ImportDiscoveryResult Empty { get; } = new([], []);
}

/// <summary>Options for reading a source.</summary>
public sealed record ImportReadOptions
{
    /// <summary>
    /// Windows code page used for PopMan's ANSI files (<c>PopMan.ini</c>, sender lists) instead of the detected one;
    /// must be one of <see cref="SupportedLegacyCodePages"/>. Ignored for Thunderbird (UTF-8).
    /// </summary>
    public int? CodePageOverride { get; init; }

    /// <summary>Code pages offered for manual override (docs/migration/popman.md §3.4).</summary>
    public static IReadOnlyList<int> SupportedLegacyCodePages { get; } = [1250, 1251, 1252, 1253, 1254, 1257, 932, 936, 949, 950];
}
