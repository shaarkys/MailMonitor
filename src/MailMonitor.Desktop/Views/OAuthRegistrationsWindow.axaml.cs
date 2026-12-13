using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>"Advanced: OAuth registrations". Each editor Save applies immediately; Close discards an unsaved edit.</summary>
internal sealed partial class OAuthRegistrationsWindow : Window
{
    public OAuthRegistrationsWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public void Attach(OAuthRegistrationsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OAuthRegistrationsViewModel.IsEditing) && viewModel.IsEditing)
            {
                EditorScroller.Offset = default;
                NameBox.Focus();
            }
        };
    }
}
