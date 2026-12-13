using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>Import from PopMan or Thunderbird. Closing the window before "Import" writes nothing.</summary>
internal sealed partial class ImportWindow : Window
{
    private ImportViewModel? _viewModel;

    public ImportWindow()
    {
        InitializeComponent();
        CancelButton.Click += (_, _) => Close();
    }

    public void Attach(ImportViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += OnCloseRequested;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ImportViewModel.Page))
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
            viewModel.CancelWork();
        }

        base.OnClosed(e);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
