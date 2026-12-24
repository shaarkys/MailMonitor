using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Updates;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Themes;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>One entry of the folder combo box next to the account tabs: the whole account ("All folders") or one folder.</summary>
internal sealed record TabFolderOption(NavigationNodeViewModel Node, string Name, string IconKey)
{
    public override string ToString() => Name;
}

/// <summary>
/// Account tabs (<see cref="NavigationLayout.Tabs"/>): a horizontal strip with All accounts and every account, mirroring the
/// navigation tree. The tabs and the tree share one selection, <see cref="MainWindowViewModel.SelectedNode"/>: selecting a tab
/// selects the node the tree would select, and a folder is chosen in the combo box next to the tabs (folder-tree accounts only).
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private AccountNodeViewModel? _tabAccount;
    private bool _syncingTabs;

    /// <summary>The account navigation of the main window (Settings > Appearance, View > Account tabs).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabsLayout), nameof(IsSidePanelLayout), nameof(ShowTabFolderPicker))]
    [NotifyCanExecuteChangedFor(nameof(NextAccountTabCommand), nameof(PreviousAccountTabCommand))]
    public partial NavigationLayout NavigationLayout { get; set; }

    /// <summary>Account tabs above the message list instead of the navigation tree.</summary>
    public bool IsTabsLayout => NavigationLayout == NavigationLayout.Tabs;

    public bool IsSidePanelLayout => !IsTabsLayout;

    /// <summary>
    /// The tabs: All accounts first, then every account in the configured order. This is the top level of the navigation
    /// tree (<see cref="Navigation"/>), so both always list the same nodes in the same order.
    /// </summary>
    public IReadOnlyList<NavigationNodeViewModel> AccountTabs => Navigation;

    /// <summary>The selected tab: All accounts, or the account of the selected node (also when one of its folders is selected).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTabFolderPicker))]
    public partial NavigationNodeViewModel? SelectedTab { get; set; }

    /// <summary>The folder choices of the selected account tab ("All folders" first).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TabFolderOption> TabFolderOptions { get; private set; } = [];

    /// <summary>The selected folder choice (the account itself or one of its folders).</summary>
    [ObservableProperty]
    public partial TabFolderOption? SelectedTabFolder { get; set; }

    /// <summary>The folder combo box is shown in the tabs layout while an account with a folder tree is selected.</summary>
    public bool ShowTabFolderPicker => IsTabsLayout && SelectedTab is AccountNodeViewModel { IsFolderTree: true };

    /// <summary>Account colour markers on the tabs follow the account colour style; "None" hides them.</summary>
    public bool ShowTabColorMarkers => AccountColorStyle != MessageListAccountColorStyle.None;

    partial void OnNavigationLayoutChanged(NavigationLayout value)
    {
        if (value == NavigationLayout.Tabs)
        {
            RequestTabFolders();
        }

        ApplyFolderView();
    }

    private void ApplyNavigationSettings(GeneralSettings general) =>
        NavigationLayout = Enum.IsDefined(general.NavigationLayout) ? general.NavigationLayout : NavigationLayout.SidePanel;

    /// <summary>Mirrors <see cref="MainWindowViewModel.SelectedNode"/> into the tab and folder selection (called after every change).</summary>
    private void SyncTabsToSelection()
    {
        var node = SelectedNode ?? _allAccountsNode;
        NavigationNodeViewModel tab = node switch
        {
            FolderNodeViewModel folder => Navigation.OfType<AccountNodeViewModel>().FirstOrDefault(a => a.Settings.Id == folder.AccountId)
                ?? (NavigationNodeViewModel)_allAccountsNode,
            AccountNodeViewModel or AllAccountsNodeViewModel => node,
            _ => _allAccountsNode,
        };

        _syncingTabs = true;
        try
        {
            SelectedTab = tab;
            AttachTabAccount(tab as AccountNodeViewModel);
            RebuildTabFolders();
        }
        finally
        {
            _syncingTabs = false;
        }

        RequestTabFolders();
    }

    partial void OnSelectedTabChanged(NavigationNodeViewModel? value)
    {
        if (_syncingTabs)
        {
            return;
        }

        if (value is null or PlaceholderNodeViewModel)
        {
            // The tab strip clears its selection while the account list changes; the tab always mirrors the selected node.
            _dispatcher.Post(SyncTabsToSelection);
            return;
        }

        // Selecting the tab that already holds the selection (for example the account of the selected folder) keeps it.
        var current = SelectedNode;
        if (ReferenceEquals(current, value) || (value is AccountNodeViewModel account && current is FolderNodeViewModel folder && folder.AccountId == account.Settings.Id))
        {
            return;
        }

        SelectedNode = value;
    }

    partial void OnSelectedTabFolderChanged(TabFolderOption? value)
    {
        // A null selection comes from the combo box while its items are replaced; it never changes the list.
        if (_syncingTabs || value is null || ReferenceEquals(SelectedNode, value.Node))
        {
            return;
        }

        SelectedNode = value.Node;
    }

    /// <summary>In the tabs layout the folders of the selected folder-tree account are loaded (as expanding it in the tree does).</summary>
    private void RequestTabFolders()
    {
        if (IsTabsLayout && SelectedTab is AccountNodeViewModel { IsFolderTree: true, IsExpanded: false } account)
        {
            account.IsExpanded = true;
        }
    }

    private void AttachTabAccount(AccountNodeViewModel? account)
    {
        if (ReferenceEquals(_tabAccount, account))
        {
            return;
        }

        if (_tabAccount is { } previous)
        {
            previous.Children.CollectionChanged -= OnTabAccountChildrenChanged;
            previous.PropertyChanged -= OnTabAccountPropertyChanged;
        }

        _tabAccount = account;
        if (account is not null)
        {
            account.Children.CollectionChanged += OnTabAccountChildrenChanged;
            account.PropertyChanged += OnTabAccountPropertyChanged;
        }
    }

    private void DetachTabAccount() => AttachTabAccount(null);

    private void OnTabAccountChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshTabFolders();

    private void OnTabAccountPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccountNodeViewModel.IsFolderTree) or nameof(AccountNodeViewModel.Name))
        {
            OnPropertyChanged(nameof(ShowTabFolderPicker));
            RefreshTabFolders();
            RequestTabFolders();
        }
    }

    private void RefreshTabFolders()
    {
        _syncingTabs = true;
        try
        {
            RebuildTabFolders();
        }
        finally
        {
            _syncingTabs = false;
        }
    }

    /// <summary>Rebuilds the folder choices of the selected tab and selects the entry of the selected node.</summary>
    private void RebuildTabFolders()
    {
        if (SelectedTab is not AccountNodeViewModel { IsFolderTree: true } account)
        {
            SelectedTabFolder = null;
            TabFolderOptions = [];
            return;
        }

        List<TabFolderOption> options = [new TabFolderOption(account, Strings.Tabs_AllFolders, IconKeys.AllAccounts)];
        options.AddRange(account.Children.OfType<FolderNodeViewModel>().Select(f => new TabFolderOption(f, f.Name, f.IconKey)));
        var selected = options.FirstOrDefault(o => ReferenceEquals(o.Node, SelectedNode)) ?? options[0];
        if (!TabFolderOptions.Select(o => o.Node).SequenceEqual(options.Select(o => o.Node)))
        {
            SelectedTabFolder = null;
            TabFolderOptions = options;
        }

        SelectedTabFolder = TabFolderOptions.FirstOrDefault(o => ReferenceEquals(o.Node, selected.Node));
    }

    /// <summary>Ctrl+Tab: the next account tab (wraps around). Only in the tabs layout.</summary>
    [RelayCommand(CanExecute = nameof(IsTabsLayout))]
    private void NextAccountTab() => MoveTab(+1);

    /// <summary>Ctrl+Shift+Tab: the previous account tab (wraps around). Only in the tabs layout.</summary>
    [RelayCommand(CanExecute = nameof(IsTabsLayout))]
    private void PreviousAccountTab() => MoveTab(-1);

    private void MoveTab(int step)
    {
        var tabs = AccountTabs;
        if (tabs.Count == 0)
        {
            return;
        }

        var index = SelectedTab is { } tab ? IndexOf(tabs, tab) : -1;
        var next = index < 0 ? 0 : ((index + step) % tabs.Count + tabs.Count) % tabs.Count;
        SelectedTab = tabs[next];
    }

    private static int IndexOf(IReadOnlyList<NavigationNodeViewModel> tabs, NavigationNodeViewModel tab)
    {
        for (var i = 0; i < tabs.Count; i++)
        {
            if (ReferenceEquals(tabs[i], tab))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>View > Account tabs: switches between the tree and the tabs and saves the choice in settings.json.</summary>
    [RelayCommand]
    private async Task ToggleAccountTabsAsync()
    {
        var layout = IsTabsLayout ? NavigationLayout.SidePanel : NavigationLayout.Tabs;
        NavigationLayout = layout;
        try
        {
            await _configuration.UpdateGeneralAsync(g => g with { NavigationLayout = layout }, CancellationToken.None).ConfigureAwait(true);
            MainLog.NavigationLayoutSaved(_logger, layout);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.NavigationLayoutSaveFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Status_LayoutSaveFailed;
        }
    }

    /// <summary>Help > About.</summary>
    [RelayCommand]
    private Task OpenAboutAsync() => _navigator.ShowAboutAsync();

    /// <summary>Status bar: a newer version was found ("Version 1.2.3 is available"); empty when not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate))]
    public partial string UpdateText { get; set; }

    public bool HasUpdate => UpdateText.Length > 0;

    private void OnUpdateChecked(object? sender, EventArgs e) => _dispatcher.Post(() =>
        UpdateText = _updates?.Available is { } update ? UiCulture.Format(Strings.Updates_StatusAvailable, update.Version) : string.Empty);

    /// <summary>
    /// Help > Check for updates: asks the project's GitHub releases and shows the result. A newer version is only described;
    /// the button opens its page in the browser, where the user downloads it.
    /// </summary>
    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        var result = new UpdateCheckResult(UpdateCheckStatus.NotSupported);
        if (_updates is not null)
        {
            StatusMessage = Strings.Updates_Checking;
            try
            {
                result = await _updates.CheckAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MainLog.UpdateCheckFailed(_logger, ex.GetType().Name);
                result = new UpdateCheckResult(UpdateCheckStatus.ServerError);
            }
            finally
            {
                StatusMessage = string.Empty;
            }
        }

        if (result.Update is { } update)
        {
            await ShowUpdateAsync(update).ConfigureAwait(true);
            return;
        }

        var text = result.Status switch
        {
            UpdateCheckStatus.UpToDate => Strings.Updates_UpToDate,
            UpdateCheckStatus.NetworkError => Strings.Updates_NetworkError,
            UpdateCheckStatus.NotSupported => Strings.Updates_NotSupported,
            _ => Strings.Updates_ServerError,
        };
        await _dialogs.ShowMessageAsync(Strings.Updates_Title, UiCulture.Format(text, ProductInfo.ProductName, ProductInfo.Version)).ConfigureAwait(true);
    }

    /// <summary>Status bar: shows the newer version that was found.</summary>
    [RelayCommand]
    private Task ShowAvailableUpdateAsync() => _updates?.Available is { } update ? ShowUpdateAsync(update) : Task.CompletedTask;

    private async Task ShowUpdateAsync(AvailableUpdate update)
    {
        var message = UiCulture.Format(Strings.Updates_Available, ProductInfo.ProductName, update.Version, ProductInfo.Version);
        if (update.Notes.Length > 0)
        {
            message += Environment.NewLine + Environment.NewLine + update.Notes;
        }

        if (await _dialogs.ConfirmAsync(Strings.Updates_Title, message, Strings.Updates_OpenPage, isDestructive: false).ConfigureAwait(true)
            && !await _launcher.OpenUrlAsync(update.PageUri, CancellationToken.None).ConfigureAwait(true))
        {
            await _dialogs.ShowMessageAsync(Strings.Updates_Title, UiCulture.Format(Strings.Updates_OpenFailed, update.PageUri)).ConfigureAwait(true);
        }
    }

    /// <summary>"About MailMonitor" with the configured product name (Help menu).</summary>
    public string AboutMenuText { get; } = UiCulture.Format(Strings.Command_About, ProductInfo.ProductName);
}

internal static partial class MainLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Navigation layout saved ({Layout})")]
    public static partial void NavigationLayoutSaved(ILogger logger, NavigationLayout layout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving the navigation layout failed ({ErrorType})")]
    public static partial void NavigationLayoutSaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking for updates failed ({ErrorType})")]
    public static partial void UpdateCheckFailed(ILogger logger, string errorType);
}
