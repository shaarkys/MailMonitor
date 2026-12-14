using Avalonia.Controls;
using Avalonia.Styling;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

internal sealed partial class SettingsWindow : Window
{
    private bool _closeConfirmed;
    private bool _confirmingClose;

    public SettingsWindow()
    {
        InitializeComponent();

        // Cancel (and Esc) discards the edits explicitly; only other ways of closing ask.
        CancelButton.Click += (_, _) =>
        {
            _closeConfirmed = true;
            Close();
        };
        ActualThemeVariantChanged += (_, _) => PushThemeVariant();
    }

    /// <summary>The close prompt started by the last attempt to close with unsaved edits (for tests).</summary>
    internal Task PendingClose { get; private set; } = Task.CompletedTask;

    public void Attach(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        PushThemeVariant();
        viewModel.Saved += (_, _) =>
        {
            _closeConfirmed = true;
            Close();
        };
    }

    /// <summary>
    /// Closing with unsaved edits from the title bar (or Alt+F4) asks Save / Don't save / Cancel. Application or OS shutdown
    /// is not delayed by a prompt.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_closeConfirmed
            && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined
            && DataContext is SettingsViewModel { HasUnsavedChanges: true } viewModel)
        {
            e.Cancel = true;
            if (!_confirmingClose)
            {
                PendingClose = ConfirmCloseAsync(viewModel);
            }
        }

        base.OnClosing(e);
    }

    private async Task ConfirmCloseAsync(SettingsViewModel viewModel)
    {
        _confirmingClose = true;
        bool close;
        try
        {
            close = await viewModel.ConfirmCloseAsync().ConfigureAwait(true);
        }
        finally
        {
            _confirmingClose = false;
        }

        if (close)
        {
            _closeConfirmed = true;
            Close();
        }
    }

    private void PushThemeVariant()
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            viewModel.IsDarkTheme = ActualThemeVariant == ThemeVariant.Dark;
        }
    }
}
