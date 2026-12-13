using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>The account wizard window. Closing it cancels a running discovery or test; nothing is saved.</summary>
internal sealed partial class AccountWizardWindow : Window
{
    private AccountWizardViewModel? _viewModel;

    public AccountWizardWindow()
    {
        InitializeComponent();
        Opened += (_, _) => EmailBox.Focus();
    }

    public void Attach(AccountWizardViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += OnCloseRequested;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AccountWizardViewModel.Page))
            {
                PageScroller.Offset = default;
            }
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is { } viewModel)
        {
            viewModel.CloseRequested -= OnCloseRequested;
            if (viewModel.CancelWorkCommand.CanExecute(null))
            {
                viewModel.CancelWorkCommand.Execute(null);
            }
        }

        base.OnClosed(e);
    }

    private void OnCloseRequested(object? sender, bool saved) => Close(saved);
}
