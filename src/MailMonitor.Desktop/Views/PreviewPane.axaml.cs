using System.ComponentModel;
using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// Safe preview of one message (<see cref="PreviewViewModel"/>); used by the main window and the message windows. Text by
/// default; the formatted view is created only when the user chose it, and removed (with its process) when it is not needed.
/// </summary>
internal sealed partial class PreviewPane : UserControl
{
    private PreviewViewModel? _viewModel;
    private FormattedMessageView? _formatted;

    public PreviewPane()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PictureLoaded -= OnPictureLoaded;
        }

        _viewModel = DataContext as PreviewViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.PictureLoaded += OnPictureLoaded;
        }

        UpdateFormattedView();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewViewModel.IsFormattedVisible) or nameof(PreviewViewModel.KeepsFormattedView) or nameof(PreviewViewModel.Formatted))
        {
            UpdateFormattedView();
        }
    }

    private void OnPictureLoaded(object? sender, LoadedPicture picture) => _formatted?.Add(picture);

    private void UpdateFormattedView()
    {
        if (_viewModel is not { KeepsFormattedView: true, FormattedOptions: { } options })
        {
            _formatted = null;
            FormattedHost.Child = null;
            return;
        }

        if (_formatted is null && _viewModel.IsFormattedVisible)
        {
            var view = new FormattedMessageView(options);
            view.LinkClicked += (_, address) => _ = _viewModel?.OpenFormattedLinkAsync(address);
            view.Failed += (_, _) =>
            {
                if (ReferenceEquals(view, _formatted))
                {
                    _viewModel?.OnFormattedViewFailed();
                }
            };
            _formatted = view;
            FormattedHost.Child = view;
        }

        _formatted?.Show(_viewModel.Formatted?.Html, _viewModel.LoadedPictures);
    }
}
