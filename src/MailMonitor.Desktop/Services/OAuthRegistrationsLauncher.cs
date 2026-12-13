using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;

namespace MailMonitor.Desktop.Services;

/// <summary>Opens the "Advanced: OAuth registrations" window (settings, account wizard).</summary>
internal interface IOAuthRegistrationsLauncher
{
    /// <summary>Shows the window modally and returns when it is closed. Changes are saved and applied immediately.</summary>
    Task ShowAsync(CancellationToken cancellationToken);
}

/// <inheritdoc cref="IOAuthRegistrationsLauncher"/>
internal sealed class OAuthRegistrationsLauncher : IOAuthRegistrationsLauncher
{
    private readonly Func<OAuthRegistrationsViewModel> _createViewModel;

    public OAuthRegistrationsLauncher(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _createViewModel = () => (OAuthRegistrationsViewModel)services.GetService(typeof(OAuthRegistrationsViewModel))!;
    }

    public async Task ShowAsync(CancellationToken cancellationToken)
    {
        var viewModel = _createViewModel();
        await viewModel.LoadAsync(cancellationToken).ConfigureAwait(true);
        var window = new OAuthRegistrationsWindow();
        window.Attach(viewModel);
        await ModalWindowHost.ShowAsync(window, cancellationToken).ConfigureAwait(true);
    }
}
