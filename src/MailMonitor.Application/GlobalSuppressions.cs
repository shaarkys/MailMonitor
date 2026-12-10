using System.Diagnostics.CodeAnalysis;

// ISyncCoordinator is a frozen contract (Application/Abstractions) whose Pause/Resume pair is part of
// the public API used by the Desktop shell. "Resume" is only reserved in Visual Basic, which this
// application does not target, so the CA1716 finding is accepted for that single member.
[assembly: SuppressMessage(
    "Naming",
    "CA1716:Identifiers should not match keywords",
    Justification = "Frozen contract; VB-only keyword, no VB consumers.",
    Scope = "member",
    Target = "~M:MailMonitor.Application.Abstractions.ISyncCoordinator.Resume")]
