namespace MailMonitor.Desktop.Composition;

/// <summary>A fatal problem found before the host could start; shown in an error window, then the process exits.</summary>
/// <param name="Title">Localized window title.</param>
/// <param name="Message">Localized explanation (no secrets).</param>
/// <param name="ExitCode">Process exit code (see <c>Program.Main</c>).</param>
internal sealed record StartupFailure(string Title, string Message, int ExitCode);
