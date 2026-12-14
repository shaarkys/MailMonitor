using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>The rules window (Tools > Rules). Closing with unsaved edits asks first, like the accounts window.</summary>
internal sealed partial class RulesWindow : Window
{
    private bool _closeConfirmed;
    private bool _confirmingClose;
    private RuleEditorViewModel? _observedEditor;

    public RulesWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    /// <summary>The close prompt started by the last attempt to close with unsaved edits (tests).</summary>
    internal Task PendingClose { get; private set; } = Task.CompletedTask;

    public void Attach(RulesViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, e) =>
        {
            // After Cancel in the "save changes?" prompt the list is moved back to the edited rule explicitly (the binding
            // may not push a value it considers unchanged).
            if (e.PropertyName == nameof(RulesViewModel.ListSelectedItem)
                && !ReferenceEquals(RuleList.SelectedItem, viewModel.ListSelectedItem))
            {
                RuleList.SelectedItem = viewModel.ListSelectedItem;
            }

            if (e.PropertyName == nameof(RulesViewModel.SelectedItem))
            {
                EditorScroller.Offset = default;
                ObserveEditor(viewModel.SelectedItem);
            }
        };
        ObserveEditor(viewModel.SelectedItem);
    }

    /// <summary>Choosing an action that moves mail scrolls its warning and authorization into view (they are at the bottom).</summary>
    private void ObserveEditor(RuleEditorViewModel? editor)
    {
        if (_observedEditor is not null)
        {
            _observedEditor.PropertyChanged -= OnEditorPropertyChanged;
        }

        _observedEditor = editor;
        if (editor is not null)
        {
            editor.PropertyChanged += OnEditorPropertyChanged;
        }
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RuleEditorViewModel.SelectedDestructive) && sender is RuleEditorViewModel { HasDestructive: true })
        {
            // After layout, so the panel that just became visible has its final position.
            Dispatcher.UIThread.Post(() => AuthorizationPanel.BringIntoView(), DispatcherPriority.Background);
        }
    }

    /// <summary>Closing with unsaved edits asks; application or OS shutdown is not delayed by a prompt.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_closeConfirmed
            && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined
            && DataContext is RulesViewModel { HasUnsavedChanges: true } viewModel)
        {
            e.Cancel = true;
            if (!_confirmingClose)
            {
                PendingClose = ConfirmCloseAsync(viewModel);
            }
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        // A running rule test is not needed any more.
        (DataContext as RulesViewModel)?.Test.Cancel();
        ObserveEditor(null);
        base.OnClosed(e);
    }

    private async Task ConfirmCloseAsync(RulesViewModel viewModel)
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
