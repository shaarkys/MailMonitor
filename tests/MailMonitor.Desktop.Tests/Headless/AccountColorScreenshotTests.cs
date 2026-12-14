using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of the column chooser, the unsaved-changes prompt, the account-colour setting and the account-colour
/// styles of the message list (opt-in, same harness and output directory as <see cref="ScreenshotTests"/>).
/// </summary>
public sealed class AccountColorScreenshotTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Column_chooser_from_a_header_with_a_selected_message(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = Math.Min(1, viewModel.Messages.Count - 1);
            Dispatcher.UIThread.RunJobs();

            var header = grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                .First(h => h.IsVisible && h.Bounds.Width > 0 && h.Content is string { Length: > 0 });
            header.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = header });
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.ColumnMenu.IsOpen);
            Assert.False(grid.ContextMenu!.IsOpen);

            var position = header.TranslatePoint(new Point(0, header.Bounds.Height), window) ?? default;
            SaveComposite(window, window.ColumnMenu, position, $"column-chooser-{language}-{theme.ToLowerInvariant()}");
            window.ColumnMenu.Close();
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", "Light")]
    [InlineData("en", "Dark")]
    public async Task Accounts_window_with_unsaved_changes(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow { Height = 700 };
        window.Attach(viewModel);
        window.Show();
        try
        {
            var item = viewModel.SelectedItem!;
            item.DisplayName = language == "cs" ? "Osobní pošta – domov" : "Personal mail – home";
            item.PollIntervalMinutes = 15;
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.HasUnsavedChanges);
            ScreenshotTests.Save(window, $"accounts-unsaved-{language}-{theme.ToLowerInvariant()}");

            var dialog = MessageDialog.CreateUnsavedChanges(
                Strings.Unsaved_Title,
                UiCulture.Format(Strings.Accounts_UnsavedMessage, item.OriginalName),
                Strings.Unsaved_Save,
                Strings.Unsaved_Discard);
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            ScreenshotTests.Save(dialog, $"dialog-unsaved-{language}-{theme.ToLowerInvariant()}");
            var dialogSize = dialog.ClientSize;
            var centre = new Point(
                Math.Max(0, (window.ClientSize.Width - dialogSize.Width) / 2),
                Math.Max(0, (window.ClientSize.Height - dialogSize.Height) / 2));
            SaveComposite(window, dialog, centre, $"accounts-unsaved-prompt-{language}-{theme.ToLowerInvariant()}");
            dialog.Close();
        }
        finally
        {
            viewModel.SelectedItem?.RevertEdits();
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", "Light", MessageListAccountColorStyle.RowTint)]
    [InlineData("en", "Dark", MessageListAccountColorStyle.RowTint)]
    [InlineData("cs", "Dark", MessageListAccountColorStyle.LeftBorder)]
    [InlineData("en", "Light", MessageListAccountColorStyle.Stripe)]
    public async Task Settings_account_colour_style(string language, string theme, MessageListAccountColorStyle style)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;
        var viewModel = new SettingsViewModel(
            services.GetRequiredService<ConfigurationUpdater>(),
            services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            services.GetRequiredService<ILogger<SettingsViewModel>>());
        await viewModel.LoadAsync(Ct);
        viewModel.SelectedAccountColorStyle = viewModel.AccountColorStyleOptions.Single(o => o.Value == style);
        var window = new SettingsWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("AccountColorPreview")!.BringIntoView();
        ScreenshotTests.Save(window, $"settings-account-colour-{style.ToString().ToLowerInvariant()}-{language}-{theme.ToLowerInvariant()}");
        viewModel.SelectedAccountColorStyle = viewModel.AccountColorStyleOptions[0];
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Light", MessageListAccountColorStyle.RowTint)]
    [InlineData("en", "Dark", MessageListAccountColorStyle.RowTint)]
    [InlineData("cs", "Light", MessageListAccountColorStyle.LeftBorder)]
    [InlineData("en", "Dark", MessageListAccountColorStyle.LeftBorder)]
    public async Task Main_window_account_colour_style(string language, string theme, MessageListAccountColorStyle style)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        await environment.Services.GetRequiredService<ConfigurationUpdater>().UpdateGeneralAsync(g => g with { AccountColorStyle = style }, Ct);

        // The large demo account has the newest messages; without it the list interleaves the other two accounts,
        // which is what the account colours are for.
        var accounts = environment.Services.GetRequiredService<IAccountService>();
        var large = (await accounts.GetAccountsAsync(Ct)).First(a => a.AccessMode == AccessMode.ReadOnly);
        await accounts.RemoveAsync(large.Id, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(style, viewModel.AccountColorStyle);
            Assert.IsType<AllAccountsNodeViewModel>(viewModel.SelectedNode);
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = Math.Min(1, viewModel.Messages.Count - 1);
            await ScreenshotTests.WaitForPreviewAsync(viewModel, grid);
            ScreenshotTests.Save(window, $"main-{style.ToString().ToLowerInvariant()}-{language}-{theme.ToLowerInvariant()}-1280x720");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    /// <summary>
    /// Saves the window with a popup or dialog (rendered by the headless platform as a separate top level) drawn on top
    /// at <paramref name="position"/> (window coordinates).
    /// </summary>
    private static void SaveComposite(Window window, Visual overlay, Point position, string name)
    {
        var overlayTop = overlay as TopLevel ?? TopLevel.GetTopLevel(overlay)
            ?? throw new InvalidOperationException("The overlay has no top level.");
        if (ReferenceEquals(overlayTop, window))
        {
            // Popups of the headless platform are drawn in the window's overlay layer: the window frame has both.
            ScreenshotTests.Save(window, name);
            return;
        }

        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
            overlayTop.CaptureRenderedFrame()?.Dispose();
        }

        using var background = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No window frame was rendered.");
        using var foreground = overlayTop.CaptureRenderedFrame() ?? throw new InvalidOperationException("No overlay frame was rendered.");
        using var target = new RenderTargetBitmap(background.PixelSize);
        using (var context = target.CreateDrawingContext())
        {
            context.DrawImage(background, new Rect(background.Size));
            var bounds = new Rect(position, foreground.Size);
            context.DrawImage(foreground, bounds);

            // The headless platform draws no window frame: outline the dialog so it stands out from the window below.
            context.DrawRectangle(null, new Avalonia.Media.Pen(Avalonia.Media.Brushes.Gray, 1), bounds.Deflate(0.5));
        }

        target.Save(Path.Combine(ScreenshotTests.OutputDirectory, name + ".png"), new PngBitmapEncoderOptions());
    }
}
