using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Headless checks of the owner-reported problems: the column chooser versus the row menu, and unsaved edits in the
/// accounts and settings windows.
/// </summary>
public sealed class ContextMenuAndUnsavedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task A_context_request_on_a_column_header_opens_only_the_column_chooser()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow();
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            var rowMenu = grid.ContextMenu!;
            Assert.NotEmpty(viewModel.Messages);
            grid.SelectedIndex = 0; // the reported case: a message is selected
            Dispatcher.UIThread.RunJobs();

            var header = grid.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => h.IsVisible && h.Bounds.Width > 0);
            header.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = header });
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.ColumnMenu.IsOpen);
            Assert.False(rowMenu.IsOpen);
            window.ColumnMenu.Close();
            Dispatcher.UIThread.RunJobs();

            // A row still gets the row menu, and not the column chooser.
            var cell = grid.GetVisualDescendants().OfType<DataGridCell>().First(c => c.IsVisible && c.Bounds.Width > 0);
            cell.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = cell });
            Dispatcher.UIThread.RunJobs();

            Assert.True(rowMenu.IsOpen);
            Assert.False(window.ColumnMenu.IsOpen);
            rowMenu.Close();
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task The_message_grid_follows_the_account_colour_style()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow();
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = window.FindControl<DataGrid>("MessageGrid")!;

            viewModel.AccountColorStyle = MessageListAccountColorStyle.LeftBorder;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("accountEdge", grid.Classes);
            Assert.Contains("noAccountStripe", grid.Classes);
            var row = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.IsVisible);
            Assert.Equal(4, row.BorderThickness.Left);

            viewModel.AccountColorStyle = MessageListAccountColorStyle.RowTint;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("accountEdge", grid.Classes);
            Assert.DoesNotContain("noAccountStripe", grid.Classes);
            row = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.IsVisible && !r.IsSelected && r.DataContext is MessageRowViewModel);
            var message = (MessageRowViewModel)row.DataContext!;
            Assert.NotNull(message.RowBackground);
            Assert.Same(message.RowBackground, row.Background);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Cancel_in_the_prompt_moves_the_account_list_back_to_the_edited_account()
    {
        var dialogs = Substitute.For<IDialogService>();
        dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var (window, viewModel, _) = await OpenAccountsAsync(dialogs);
        try
        {
            var list = window.FindControl<ListBox>("AccountList")!;
            viewModel.SelectedItem!.DisplayName = "Edited";
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<Control>("UnsavedIndicator")!.IsVisible);
            Assert.True(window.FindControl<Button>("SaveButton")!.IsEffectivelyEnabled);

            list.SelectedIndex = 1;
            await viewModel.PendingNavigation;
            Dispatcher.UIThread.RunJobs();

            Assert.Same(viewModel.Items[0], list.SelectedItem);
            Assert.Same(viewModel.Items[0], viewModel.SelectedItem);
            Assert.Equal("Edited", viewModel.SelectedItem!.DisplayName);
            await dialogs.Received(1).AskUnsavedChangesAsync(Arg.Any<string>(), Arg.Any<string>());

            // Don't save: the list moves on and the edits are gone.
            dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Discard);
            list.SelectedIndex = 1;
            await viewModel.PendingNavigation;
            Dispatcher.UIThread.RunJobs();

            Assert.Same(viewModel.Items[1], list.SelectedItem);
            Assert.Same(viewModel.Items[1], viewModel.SelectedItem);
            Assert.Equal("First", viewModel.Items[0].DisplayName);
            Assert.False(window.FindControl<Control>("UnsavedIndicator")!.IsVisible);
            Assert.False(window.FindControl<Button>("SaveButton")!.IsEffectivelyEnabled);
        }
        finally
        {
            ForceClose(window, viewModel);
        }
    }

    [AvaloniaFact]
    public async Task Closing_the_accounts_window_with_edits_asks_first()
    {
        var dialogs = Substitute.For<IDialogService>();
        dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var (window, viewModel, accounts) = await OpenAccountsAsync(dialogs);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        viewModel.SelectedItem!.DisplayName = "Edited";

        window.Close();
        await window.PendingClose;
        Dispatcher.UIThread.RunJobs();
        Assert.False(closed);
        Assert.True(window.IsVisible);

        dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        window.Close();
        await window.PendingClose;
        Dispatcher.UIThread.RunJobs();

        Assert.True(closed);
        await accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.DisplayName == "Edited"), Arg.Any<CancellationToken>());
    }

    [AvaloniaFact]
    public async Task Closing_the_settings_window_with_edits_asks_and_cancel_discards_explicitly()
    {
        var dialogs = Substitute.For<IDialogService>();
        dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var store = new InMemoryConfigurationStore();
        using var updater = new ConfigurationUpdater(store);
        var settings = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance, dialogs: dialogs);
        await settings.LoadAsync(Ct);
        var window = new SettingsWindow();
        window.Attach(settings);
        window.Show();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        settings.SelectedAccountColorStyle = settings.AccountColorStyleOptions.Single(o => o.Value == MessageListAccountColorStyle.RowTint);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, window.FindControl<Border>("AccountColorPreview")!.GetVisualDescendants().OfType<ContentPresenter>().Count(p => p.DataContext is AccountColorPreviewRow));

        window.Close();
        await window.PendingClose;
        Dispatcher.UIThread.RunJobs();
        Assert.False(closed);

        // The Cancel button is an explicit "discard": no prompt.
        dialogs.ClearReceivedCalls();
        window.FindControl<Button>("CancelButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.True(closed);
        await dialogs.DidNotReceiveWithAnyArgs().AskUnsavedChangesAsync(default!, default!);
        Assert.Equal(0, store.SaveCount);
    }

    private static async Task<(AccountsWindow Window, AccountsViewModel ViewModel, IAccountService Accounts)> OpenAccountsAsync(IDialogService dialogs)
    {
        AccountSettings Account(string name, int order) => MainViewModelFixture.Account(name) with
        {
            Protocol = MailProtocol.Imap,
            SortOrder = order,
            Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
        };

        var list = new List<AccountSettings> { Account("First", 0), Account("Second", 1) };
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>([.. list]));
        accounts.UpdateAsync(Arg.Any<AccountSettings>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var updated = call.Arg<AccountSettings>();
            list[list.FindIndex(a => a.Id == updated.Id)] = updated;
            return Task.FromResult(updated);
        });
        var secrets = Substitute.For<ISecretStore>();
        secrets.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        var viewModel = new AccountsViewModel(accounts, dialogs, Substitute.For<IAccountWizardLauncher>(), Substitute.For<IConnectionTester>(), secrets, NullLogger<AccountsViewModel>.Instance);
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, viewModel, accounts);
    }

    private static void ForceClose(AccountsWindow window, AccountsViewModel viewModel)
    {
        viewModel.SelectedItem?.RevertEdits();
        window.Close();
    }
}
