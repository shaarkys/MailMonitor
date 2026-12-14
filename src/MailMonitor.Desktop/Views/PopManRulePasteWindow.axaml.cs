using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>"Paste PopMan rules": converts pasted rule text and adds the selected rules. Closing adds nothing.</summary>
internal sealed partial class PopManRulePasteWindow : Window
{
    private PopManRulePasteViewModel? _viewModel;

    public PopManRulePasteWindow()
    {
        InitializeComponent();
    }

    public void Attach(PopManRulePasteViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += OnCloseRequested;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is { } viewModel)
        {
            viewModel.CloseRequested -= OnCloseRequested;
        }

        base.OnClosed(e);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
