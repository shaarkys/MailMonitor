using Avalonia.Controls;
using Avalonia.Threading;
using MailMonitor.Core.Accounts;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

internal sealed partial class AccountsWindow : Window
{
    private bool _closeConfirmed;
    private bool _confirmingClose;

    public AccountsWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    /// <summary>The close prompt started by the last attempt to close with unsaved edits (for tests).</summary>
    internal Task PendingClose { get; private set; } = Task.CompletedTask;

    public void Attach(AccountsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, e) =>
        {
            // After Cancel in the "save changes?" prompt the view model keeps the edited account. The binding may not
            // push a value it considers unchanged back to the list, so the list is moved back explicitly.
            if (e.PropertyName == nameof(AccountsViewModel.ListSelectedItem)
                && !ReferenceEquals(AccountList.SelectedItem, viewModel.ListSelectedItem))
            {
                AccountList.SelectedItem = viewModel.ListSelectedItem;
            }
        };
    }

    /// <summary>Selects the account and scrolls its View card into sight (navigation context menu).</summary>
    public async Task SelectAccountAsync(AccountId accountId)
    {
        if (DataContext is AccountsViewModel viewModel)
        {
            Activate();
            if (await viewModel.SelectAccountAsync(accountId).ConfigureAwait(true))
            {
                Dispatcher.UIThread.Post(() => ViewCard.BringIntoView(), DispatcherPriority.Background);
            }
        }
    }

    /// <summary>
    /// Closing with unsaved edits (Close button, Esc, title bar) asks first: Save or Don't save closes, Cancel keeps the
    /// window open. Application or OS shutdown is not delayed by a prompt.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_closeConfirmed
            && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined
            && DataContext is AccountsViewModel { HasUnsavedChanges: true } viewModel)
        {
            e.Cancel = true;
            if (!_confirmingClose)
            {
                PendingClose = ConfirmCloseAsync(viewModel);
            }
        }

        base.OnClosing(e);
    }

    private async Task ConfirmCloseAsync(AccountsViewModel viewModel)
    {
        _confirmingClose = true;
        try
        {
            if (!await viewModel.ConfirmLeaveAsync().ConfigureAwait(true))
            {
                return;
            }
        }
        finally
        {
            _confirmingClose = false;
        }

        _closeConfirmed = true;
        Close();
    }
}
