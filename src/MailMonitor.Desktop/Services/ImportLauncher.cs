using MailMonitor.Core.Import;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Desktop.Services;

/// <summary>What the import window ended with.</summary>
/// <param name="Result">The applied import, or null when nothing was imported.</param>
/// <param name="OpenAccounts">The user asked to open the accounts window (to enter passwords or sign in).</param>
internal sealed record ImportOutcome(ImportResult? Result, bool OpenAccounts);

/// <summary>Opens the import window (File menu, empty state of the main window).</summary>
internal interface IImportLauncher
{
    /// <summary>Runs the import flow for <paramref name="source"/> and returns when the window is closed.</summary>
    Task<ImportOutcome> ImportAsync(ImportSourceKind source, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IImportLauncher"/>
internal sealed class ImportLauncher : IImportLauncher
{
    private readonly IServiceProvider _services;

    public ImportLauncher(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public async Task<ImportOutcome> ImportAsync(ImportSourceKind source, CancellationToken cancellationToken)
    {
        // Created per run (not by the container, which would keep the disposable view model alive until shutdown).
        using var viewModel = ActivatorUtilities.CreateInstance<ImportViewModel>(_services);
        viewModel.Start(source);
        var window = new ImportWindow();
        window.Attach(viewModel);
        await ModalWindowHost.ShowAsync(window, cancellationToken).ConfigureAwait(true);
        return new ImportOutcome(viewModel.Result, viewModel.OpenAccountsAfterClose);
    }
}
