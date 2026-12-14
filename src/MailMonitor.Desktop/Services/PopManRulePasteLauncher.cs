using MailMonitor.Core.Accounts;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>Opens the "Paste PopMan rules" dialog (rules window).</summary>
internal interface IPopManRulePasteLauncher
{
    /// <summary>Shows the dialog modally; returns the converted rules the user chose to add (empty when cancelled).</summary>
    Task<IReadOnlyList<MailRule>> ShowAsync(IReadOnlyList<AccountSettings> accounts, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IPopManRulePasteLauncher"/>
internal sealed class PopManRulePasteLauncher : IPopManRulePasteLauncher
{
    private readonly IRuleTextConverter _converter;
    private readonly ILogger<PopManRulePasteLauncher> _logger;

    public PopManRulePasteLauncher(IRuleTextConverter converter, ILogger<PopManRulePasteLauncher> logger)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(logger);
        _converter = converter;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MailRule>> ShowAsync(IReadOnlyList<AccountSettings> accounts, CancellationToken cancellationToken)
    {
        var viewModel = new PopManRulePasteViewModel(_converter, accounts, _logger);
        var window = new PopManRulePasteWindow();
        window.Attach(viewModel);
        await ModalWindowHost.ShowAsync(window, cancellationToken).ConfigureAwait(true);
        return viewModel.Result;
    }
}
