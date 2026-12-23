using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>
/// Help > About: product name, version (with the source revision the build embedded), .NET runtime, operating system, the
/// data folder, the licence status, the third-party notices shipped next to the executable and the optional project link
/// (MSBuild property <c>ProjectUrl</c>). Nothing here accesses the network; the project link opens only on a click, through
/// the safe <see cref="IExternalLauncher"/>.
/// </summary>
internal sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>File name of the third-party notices copied next to the executable (Desktop project, content item).</summary>
    public const string ThirdPartyNoticesFileName = "THIRD-PARTY-NOTICES.md";

    /// <summary>A notices file larger than this is not shown (it is ours, but never read unbounded).</summary>
    public const long MaxNoticesBytes = 2 * 1024 * 1024;

    private readonly IDialogService _dialogs;
    private readonly IExternalLauncher _launcher;
    private readonly ILogger<AboutViewModel> _logger;
    private readonly string _noticesPath;

    public AboutViewModel(AppPaths paths, IPlatformInfo platform, IDialogService dialogs, IExternalLauncher launcher, ILogger<AboutViewModel> logger)
        : this(
            paths?.DataDirectory ?? throw new ArgumentNullException(nameof(paths)),
            paths.IsPortable,
            platform,
            dialogs,
            launcher,
            logger,
            Path.Combine(AppContext.BaseDirectory, ThirdPartyNoticesFileName),
            ProductInfo.ProjectUrl)
    {
    }

    /// <param name="dataDirectory">The data folder shown to the user.</param>
    /// <param name="isPortable">Portable mode (data next to the executable) or the standard per-user location.</param>
    /// <param name="platform">Operating-system facts.</param>
    /// <param name="dialogs">Shows the notices.</param>
    /// <param name="launcher">Opens the project link.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="noticesPath">Full path of the third-party notices file (tests use a temporary file).</param>
    /// <param name="projectUrl">The project website; null or empty hides the link.</param>
    internal AboutViewModel(
        string dataDirectory,
        bool isPortable,
        IPlatformInfo platform,
        IDialogService dialogs,
        IExternalLauncher launcher,
        ILogger<AboutViewModel> logger,
        string noticesPath,
        string? projectUrl)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(noticesPath);
        _dialogs = dialogs;
        _launcher = launcher;
        _logger = logger;
        _noticesPath = noticesPath;

        ProductName = ProductInfo.ProductName;
        Title = UiCulture.Format(Strings.About_Title, ProductName);
        Version = ProductInfo.Version;
        SourceRevision = ProductInfo.SourceRevision;
        VersionText = SourceRevision is { } revision
            ? UiCulture.Format(Strings.About_VersionWithCommit, Version, ShortRevision(revision))
            : UiCulture.Format(Strings.About_Version, Version);
        RuntimeText = UiCulture.Format(Strings.About_Runtime, RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture);
        OperatingSystemText = UiCulture.Format(Strings.About_OperatingSystem, platform.OperatingSystem);
        DataFolder = dataDirectory;
        DataFolderModeText = isPortable ? Strings.About_DataFolder_Portable : Strings.About_DataFolder_Standard;
        HasThirdPartyNotices = File.Exists(noticesPath);
        ProjectUri = ParseProjectUrl(projectUrl);
    }

    public string ProductName { get; }

    /// <summary>"About MailMonitor": window title and heading.</summary>
    public string Title { get; }

    /// <summary>The version without the source revision (e.g. "0.1.0").</summary>
    public string Version { get; }

    /// <summary>The source revision (commit hash) the build embedded, or null.</summary>
    public string? SourceRevision { get; }

    /// <summary>"Version 0.1.0 (commit 3d829e33ce3a)".</summary>
    public string VersionText { get; }

    public string RuntimeText { get; }

    public string OperatingSystemText { get; }

    public string DataFolder { get; }

    /// <summary>"Portable mode" or "Standard installation".</summary>
    public string DataFolderModeText { get; }

    public string LicenseText { get; } = Strings.About_License;

    /// <summary>The notices file is shipped next to the executable.</summary>
    public bool HasThirdPartyNotices { get; }

    /// <summary>The project website (http/https only), or null when the build has none.</summary>
    public Uri? ProjectUri { get; }

    public bool HasProjectUrl => ProjectUri is not null;

    public string ProjectUrlText => ProjectUri?.AbsoluteUri ?? string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; set; } = string.Empty;

    public bool HasStatus => StatusText.Length > 0;

    /// <summary>The source revision shortened to 12 characters, like most tools show a commit hash.</summary>
    internal static string ShortRevision(string revision) => revision.Length > 12 ? revision[..12] : revision;

    internal static Uri? ParseProjectUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;

    /// <summary>Shows THIRD-PARTY-NOTICES.md in the read-only text viewer.</summary>
    [RelayCommand]
    private async Task ShowThirdPartyNoticesAsync()
    {
        string text;
        try
        {
            text = await Task.Run(ReadNoticesAsync).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AboutLog.NoticesFailed(_logger, ex.GetType().Name);
            StatusText = Strings.About_NoticesUnavailable;
            return;
        }

        await _dialogs.ShowTextAsync(Strings.About_ThirdPartyNotices, text).ConfigureAwait(true);
    }

    private async Task<string> ReadNoticesAsync()
    {
        var info = new FileInfo(_noticesPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The third-party notices are not shipped with this build.");
        }

        if (info.Length > MaxNoticesBytes)
        {
            throw new InvalidDataException("The third-party notices file is unexpectedly large.");
        }

        return await File.ReadAllTextAsync(_noticesPath).ConfigureAwait(false);
    }

    /// <summary>Opens the project website in the default browser (only http/https; checked again by the launcher).</summary>
    [RelayCommand]
    private async Task OpenProjectUrlAsync()
    {
        if (ProjectUri is not { } uri)
        {
            return;
        }

        var opened = await _launcher.OpenUrlAsync(uri, CancellationToken.None).ConfigureAwait(true);
        StatusText = opened ? string.Empty : Strings.About_LinkFailed;
    }
}

internal static partial class AboutLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The third-party notices cannot be shown ({ErrorType})")]
    public static partial void NoticesFailed(ILogger logger, string errorType);
}
