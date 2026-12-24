using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Automation;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Themes;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// Main window. View-only concerns live here: DataGrid column layout and sorting, selection
/// hand-over to the view model, window bounds, splitters and close/minimize-to-tray behaviour.
/// </summary>
internal sealed partial class MainWindow : Window
{
    private const double MinColumnWidth = 16;
    private const double MaxColumnWidth = 2000;
    private const string CompactClass = "compact";
    private const double SearchWidth = 260;
    private const double CompactSearchWidth = 180;

    /// <summary>Subject width below which optional columns are hidden automatically.</summary>
    private const double SubjectComfortWidth = 200;

    /// <summary>Extra room needed before an automatically hidden column comes back (avoids flicker).</summary>
    private const double ColumnRestoreHysteresis = 24;

    /// <summary>Allowance for the vertical scroll bar and borders of the message list.</summary>
    private const double GridChromeWidth = 20;

    /// <summary>Columns hidden automatically when the list is narrow, least important first.</summary>
    private static readonly string[] AutoHideOrder = ["Status", "Account", "Size"];

    /// <summary>Label groups up to this priority are hidden before the search box shrinks (0: the search box shrinks first, so every label fits at the default width).</summary>
    private const int SearchShrinkAfterPriority = 0;

    private readonly ContextMenu _columnMenu = new();
    private readonly HashSet<DataGridColumn> _autoHiddenColumns = [];
    private bool _fittingColumns;
    private DataGridCollectionView? _view;
    private MainWindowViewModel? _viewModel;
    private Func<bool> _hideOnClose = () => false;
    private Func<bool> _hideOnMinimize = () => false;
    private Action _requestExit = () => { };
    private bool _exitRequested;
    private bool _restoringSelection;
    private bool _folderColumnAutoShown;
    private bool _hasBeenShown;
    private double _previewHeight = 220;

    private const double MinPreviewHeight = 60;
    private const double MinNavigationWidth = 80;

    // What the panes were last set to (0 while hidden); less than wanted in a small window.
    private double _shownPreviewHeight = 220;
    private double _shownNavigationWidth = 220;

    /// <summary>Width of the navigation tree while it is hidden by the account tabs (restored when the tree comes back).</summary>
    private double _navigationWidth = 220;
    private PixelRect? _normalBounds;

    /// <summary>Windows (settings, accounts, rules, ...) that were hidden together with this one and come back with it.</summary>
    private readonly List<Window> _hiddenWithOwner = [];
    private WindowState _lastVisibleState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();

        // The product name is a build property (-p:ProductName); it is not a translatable resource.
        Title = ProductInfo.ProductName;
        LabelGlyphColumns();
        MessageGrid.SelectionChanged += OnGridSelectionChanged;
        // Tunnel: runs before the grid's own ContextMenu (rows) handles the request on the way back up.
        MessageGrid.AddHandler(ContextRequestedEvent, OnGridContextRequested, RoutingStrategies.Tunnel);
        MessageGrid.AddHandler(PointerReleasedEvent, OnGridPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        MessageGrid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
        MessageGrid.DoubleTapped += OnGridDoubleTapped;
        SearchBox.KeyDown += OnSearchKeyDown;

        // Account tab strip: the mouse wheel scrolls it sideways, chevrons show (and scroll) the hidden side.
        AccountTabList.AddHandler(PointerWheelChangedEvent, OnTabStripWheel, RoutingStrategies.Tunnel);
        AccountTabList.TemplateApplied += (_, _) => AttachTabScrollViewer();
        TabScrollLeftButton.Click += (_, _) => ScrollTabs(-1);
        TabScrollRightButton.Click += (_, _) => ScrollTabs(1);

        // Tunnel: Ctrl+Tab must reach the account tabs before keyboard navigation (Tab) or the message grid handle it.
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        // Shift+click on the Trash button or a Delete menu item deletes permanently (see OnDeletePointerReleased).
        foreach (var deleteControl in new Control[] { TrashButton, DeleteMenuItem, ContextDeleteMenuItem, ActionDeleteButton })
        {
            deleteControl.AddHandler(PointerReleasedEvent, OnDeletePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        CommandBarGrid.SizeChanged += (_, _) => UpdateCommandBarMode();
        MessageGrid.SizeChanged += (_, _) => FitColumnsToWidth();
        ContentGrid.SizeChanged += (_, _) => FitPreviewHeight();
        PreviewArea.SizeChanged += (_, _) => FitMessageActions();
        BodyGrid.SizeChanged += (_, _) => FitNavigationWidth();
        PositionChanged += (_, _) => RememberNormalBounds();
        PropertyChanged += OnWindowPropertyChanged;
        ActualThemeVariantChanged += (_, _) => PushThemeVariant();
    }

    private const double MinHeightWithActions = 130;

    /// <summary>The column chooser shown by a right-click (or the context-menu key) on a column header.</summary>
    internal ContextMenu ColumnMenu => _columnMenu;

    /// <summary>Row tints depend on the effective theme variant (light or dark).</summary>
    private void PushThemeVariant()
    {
        if (_viewModel is not null)
        {
            _viewModel.IsDarkTheme = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        }
    }

    public MainWindowViewModel? ViewModel => _viewModel;

    /// <summary>True when the command bar shows only icons because no label fits.</summary>
    internal bool IsCommandBarCompact => CommandBar.Classes.Contains(CompactClass);

    /// <summary>Tags of the columns hidden only because the message list is too narrow (not the user's choice).</summary>
    internal IReadOnlyList<string> AutoHiddenColumns => [.. _autoHiddenColumns.Select(c => (string)c.Tag!)];

    /// <summary>Number of command labels that are currently hidden (0 = every label visible).</summary>
    internal int HiddenCommandLabelCount => CommandLabels().Count(l => !l.IsVisible);

    /// <summary>Diagnostic text for layout tests: command width with every label, space for the commands, search width.</summary>
    internal string CommandBarDiagnostics
    {
        get
        {
            var hidden = CommandLabels().Where(l => !l.IsVisible).ToList();
            hidden.ForEach(l => SetLabelVisible(l, true));
            var full = MeasureCommands();
            hidden.ForEach(l => SetLabelVisible(l, false));
            return FormattableString.Invariant($"commands={full:0} bar={CommandBarGrid.Bounds.Width:0} search={SearchBox.Width:0}");
        }
    }

    /// <summary>Command bar label text blocks; their <c>Tag</c> is the collapse priority (1 collapses first).</summary>
    private IEnumerable<TextBlock> CommandLabels() =>
        CommandPanel.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("commandLabel"));

    private static int CollapsePriority(TextBlock label) =>
        label.Tag is string text && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : int.MaxValue;

    /// <summary>
    /// Fits the command bar into the space left of the search box: labels are hidden group by group,
    /// lowest priority first (view toggles, then the message-file tools), then the search box shrinks
    /// to its compact width, then the message actions and finally the refresh labels are hidden. Every
    /// button keeps its icon, tooltip and accessible name. Widths are measured each time, so language
    /// and density changes need no cached values.
    /// </summary>
    private void UpdateCommandBarMode()
    {
        var total = CommandBarGrid.Bounds.Width;
        if (total <= 0)
        {
            return;
        }

        var labels = CommandLabels().ToList();
        foreach (var label in labels)
        {
            SetLabelVisible(label, true);
        }

        SearchBox.Width = SearchWidth;
        double Available() => total - SearchBox.Width - SearchBox.Margin.Left - SearchBox.Margin.Right;

        foreach (var level in labels.Select(CollapsePriority).Distinct().Order())
        {
            if (MeasureCommands() <= Available())
            {
                break;
            }

            if (level > SearchShrinkAfterPriority && SearchBox.Width > CompactSearchWidth)
            {
                SearchBox.Width = CompactSearchWidth;
                if (MeasureCommands() <= Available())
                {
                    break;
                }
            }

            foreach (var label in labels.Where(l => CollapsePriority(l) == level))
            {
                SetLabelVisible(label, false);
            }
        }

        if (MeasureCommands() > Available())
        {
            SearchBox.Width = CompactSearchWidth;
        }

        CommandBar.Classes.Set(CompactClass, labels.Count > 0 && labels.All(l => !l.IsVisible));
        CommandPanel.InvalidateMeasure();
    }

    /// <summary>
    /// Changes a label's visibility and invalidates the measure of every element up to the command
    /// panel, so the next <see cref="MeasureCommands"/> does not return a cached size.
    /// </summary>
    private void SetLabelVisible(TextBlock label, bool visible)
    {
        if (label.IsVisible == visible)
        {
            return;
        }

        label.IsVisible = visible;
        for (Visual? element = label; element is not null; element = element.GetVisualParent())
        {
            if (element is Layoutable layoutable)
            {
                layoutable.InvalidateMeasure();
            }

            if (ReferenceEquals(element, CommandPanel))
            {
                break;
            }
        }
    }

    private double MeasureCommands()
    {
        CommandPanel.Measure(Size.Infinity);
        return CommandPanel.DesiredSize.Width;
    }

    /// <summary>Connects the view model, restores the saved layout and wires shell behaviour.</summary>
    public void Attach(MainWindowViewModel viewModel, Func<bool> hideOnClose, Func<bool> hideOnMinimize, Action requestExit)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(hideOnClose);
        ArgumentNullException.ThrowIfNull(hideOnMinimize);
        ArgumentNullException.ThrowIfNull(requestExit);
        _viewModel = viewModel;
        _hideOnClose = hideOnClose;
        _hideOnMinimize = hideOnMinimize;
        _requestExit = requestExit;
        DataContext = viewModel;
        PushThemeVariant();

        _view = new DataGridCollectionView(viewModel.Messages);
        MessageGrid.ItemsSource = _view;
        viewModel.MessagesReplaced += OnMessagesReplaced;
        viewModel.RevealRequested += OnRevealRequested;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.DisplayOrderProvider = () => _view is { } view ? [.. view.OfType<MessageRowViewModel>()] : viewModel.Messages;

        ApplyUiPreferences(viewModel.InitialUiPreferences);
        ApplyNavigationLayout(viewModel.IsTabsLayout);
        BuildColumnMenu();
        ApplyPreviewVisibility(viewModel.IsPreviewVisible);
        ApplyFolderColumn(viewModel.ShowFolderColumn);
        MessageGrid.LoadingRowGroup += (_, e) => e.RowGroupHeader.IsPropertyNameVisible = false;
        ApplyGroups(viewModel.GroupByAccount, viewModel.GroupByFolder);

        // Sorting runs in the cache (ADR 0009): the grid's sort column selects the cache query order.
        _view.SortDescriptions.CollectionChanged += (_, _) => PushSortToViewModel();
        PushSortToViewModel();

        // A window that stays active for a moment acknowledges the new messages (PopMan semantics).
        Activated += (_, _) => _viewModel?.SetWindowActive(true);
        Deactivated += (_, _) => _viewModel?.SetWindowActive(false);
    }

    private void PushSortToViewModel()
    {
        if (_viewModel is null || _view is null)
        {
            return;
        }

        var sort = _view.SortDescriptions.FirstOrDefault();
        _viewModel.SetSort(SortColumnId(sort), sort?.Direction == ListSortDirection.Descending);
    }

    private string? SortColumnId(DataGridSortDescription? sort) =>
        sort is null
            ? null
            : MessageGrid.Columns.FirstOrDefault(c => string.Equals(c.SortMemberPath, sort.PropertyPath, StringComparison.Ordinal))?.Tag as string;

    /// <summary>Creates the in-window toast host used for Phase 1 notifications.</summary>
    public WindowNotificationManager CreateNotificationManager() =>
        new(this) { Position = NotificationPosition.BottomRight, MaxItems = 3 };

    /// <summary>Closes the window for real (application exit).</summary>
    public void CloseForExit()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>
    /// Hides the window. The platform hides and detaches the windows it owns with it, so they are remembered (with any
    /// unsaved edits) for <see cref="ShowAndActivate"/>. While one of them waits for an answer in a dialog, nothing is hidden
    /// and that dialog is brought to the front.
    /// </summary>
    /// <returns>False when an open dialog prevented it.</returns>
    public bool HideToTray()
    {
        var owned = OwnedWindows.Where(w => w.IsVisible).ToList();
        if (owned.SelectMany(w => w.OwnedWindows).FirstOrDefault(w => w.IsVisible) is { } dialog)
        {
            dialog.Activate();
            return false;
        }

        foreach (var window in owned)
        {
            _hiddenWithOwner.Add(window);
            window.Closed += OnHiddenWindowClosed;
        }

        Hide();
        return true;
    }

    /// <summary>Shows a window that is owned by this one, or that was hidden with it, and activates it.</summary>
    public void ShowOwned(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ForgetHidden(window);
        if (!window.IsVisible)
        {
            if (IsVisible)
            {
                window.Show(this);
            }
            else
            {
                if (window.WindowStartupLocation == WindowStartupLocation.CenterOwner)
                {
                    window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                window.Show();
            }
        }

        window.Activate();
    }

    private void OnHiddenWindowClosed(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            ForgetHidden(window);
        }
    }

    private void ForgetHidden(Window window)
    {
        if (_hiddenWithOwner.Remove(window))
        {
            window.Closed -= OnHiddenWindowClosed;

            // It was already placed (and possibly moved by the user): show it where it was.
            window.WindowStartupLocation = WindowStartupLocation.Manual;
        }
    }

    /// <summary>Shows and activates the window (tray, second instance), with the windows that were hidden with it.</summary>
    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _lastVisibleState;
        }

        Activate();
        foreach (var window in _hiddenWithOwner.ToList())
        {
            ShowOwned(window);
        }
    }

    public UiPreferences CaptureUiPreferences(UiPreferences basis)
    {
        ArgumentNullException.ThrowIfNull(basis);
        var sort = _view?.SortDescriptions.FirstOrDefault();
        var sortColumn = SortColumnId(sort);
        var sorting = basis with
        {
            SortColumn = sortColumn,
            SortDescending = sort?.Direction == ListSortDirection.Descending,
        };

        // A window that was never laid out (started in the tray and exited from there) has no
        // measured bounds, splitter positions or column widths: keep the stored layout instead of
        // overwriting it with zeros and nulls.
        if (!_hasBeenShown)
        {
            return sorting;
        }

        var bounds = _normalBounds;
        var scaling = DesktopScaling;
        var stored = basis.Columns
            .Where(c => c.Id is not null)
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // The tree is hidden (width 0) while account tabs are shown: store the width it comes back with.
        // A small window shows both panes smaller than wanted: the wanted size is stored, not the reduced one.
        RememberNavigationWidth();
        RememberPreviewHeight();
        var navigationWidth = _navigationWidth;
        var previewHeight = _previewHeight;

        return sorting with
        {
            WindowWidth = bounds is { } b ? b.Width / scaling : Width,
            WindowHeight = bounds is { } h ? h.Height / scaling : Height,
            WindowX = bounds?.X ?? basis.WindowX,
            WindowY = bounds?.Y ?? basis.WindowY,
            WindowMaximized = WindowState == WindowState.Maximized
                || (WindowState == WindowState.Minimized && _lastVisibleState == WindowState.Maximized),
            NavigationPaneWidth = navigationWidth > 0 ? navigationWidth : basis.NavigationPaneWidth,
            PreviewPaneHeight = previewHeight > 0 ? previewHeight : basis.PreviewPaneHeight,
            Columns =
            [
                .. MessageGrid.Columns
                    .Where(c => c.Tag is string)
                    .Select(c => new ColumnLayout(
                        (string)c.Tag!,
                        c.DisplayIndex,
                        MeasuredOrStoredWidth(c, stored.GetValueOrDefault((string)c.Tag!)),
                        (c.IsVisible && !(_folderColumnAutoShown && Equals(c.Tag, "Folder"))) || _autoHiddenColumns.Contains(c))),
            ],
        };
    }

    /// <summary>
    /// Hidden or unmeasured columns report a width of 0; keep the stored width for them. A width below the column's
    /// minimum (a column squeezed by a narrow window) is never stored.
    /// </summary>
    private static double MeasuredOrStoredWidth(DataGridColumn column, ColumnLayout? stored)
    {
        var minimum = Math.Max(MinColumnWidth, column.MinWidth);
        if (column.IsVisible && column.ActualWidth >= minimum)
        {
            return column.ActualWidth;
        }

        if (stored is { } entry && entry.Width >= minimum && entry.Width <= MaxColumnWidth)
        {
            return entry.Width;
        }

        return column.Width.IsAbsolute ? column.Width.Value : column.ActualWidth;
    }

    protected override void OnOpened(EventArgs e)
    {
        _hasBeenShown = true;
        base.OnOpened(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_exitRequested && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)
        {
            e.Cancel = true;
            if (_hideOnClose())
            {
                HideToTray();
            }
            else
            {
                // Closing the window ends the application; the shell saves the layout first.
                _requestExit();
            }
        }

        base.OnClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty && e.NewValue is WindowState state)
        {
            if (state != WindowState.Minimized)
            {
                _lastVisibleState = state;
            }
            else if (_hideOnMinimize())
            {
                HideToTray();
            }
        }
        else if (e.Property == ClientSizeProperty)
        {
            RememberNormalBounds();
        }
    }

    private void RememberNormalBounds()
    {
        if (WindowState == WindowState.Normal && IsVisible)
        {
            var scaling = DesktopScaling;
            _normalBounds = new PixelRect(Position, PixelSize.FromSize(ClientSize, scaling));
        }
    }

    private void ApplyUiPreferences(UiPreferences preferences)
    {
        if (preferences.WindowWidth is { } width && preferences.WindowHeight is { } height
            && width >= MinWidth && height >= MinHeight && width <= 20000 && height <= 20000)
        {
            Width = width;
            Height = height;
        }

        if (preferences.WindowX is { } x && preferences.WindowY is { } y && IsOnSomeScreen(x, y))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)x, (int)y);
        }

        if (preferences.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        if (preferences.NavigationPaneWidth is { } navigation && navigation is >= 80 and <= 1200)
        {
            _navigationWidth = navigation;
            SetNavigationWidth();
        }

        if (preferences.PreviewPaneHeight is { } preview && preview is >= 60 and <= 2000)
        {
            _previewHeight = preview;
            SetPreviewHeight();
        }

        ApplyColumnLayout(preferences.Columns);
        ApplySort(preferences.SortColumn, preferences.SortDescending);
    }

    private bool IsOnSomeScreen(double x, double y)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || Math.Abs(x) > 100_000 || Math.Abs(y) > 100_000)
        {
            return false;
        }

        // Require the title bar area to be visible on one of the current monitors.
        var probe = new PixelRect((int)x, (int)y, 120, 40);
        return Screens.All.Any(s => s.WorkingArea.Intersects(probe));
    }

    private void ApplyColumnLayout(IReadOnlyList<ColumnLayout> layout)
    {
        if (layout.Count == 0)
        {
            return;
        }

        _autoHiddenColumns.Clear();
        var columns = MessageGrid.Columns.Where(c => c.Tag is string).ToDictionary(c => (string)c.Tag!, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in layout.Where(l => l.Id is not null && columns.ContainsKey(l.Id)))
        {
            var column = columns[entry.Id];
            column.IsVisible = entry.IsVisible;
            if (!column.Width.IsStar && entry.Width is >= MinColumnWidth and <= MaxColumnWidth)
            {
                column.Width = new DataGridLength(Math.Max(entry.Width, column.MinWidth));
            }
        }

        if (!MessageGrid.Columns.Any(c => c.IsVisible))
        {
            columns["Subject"].IsVisible = true;
        }

        var ordered = layout
            .Where(l => l.Id is not null && columns.ContainsKey(l.Id))
            .OrderBy(l => l.DisplayIndex)
            .Select(l => columns[l.Id])
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            ordered[index].DisplayIndex = Math.Min(index, MessageGrid.Columns.Count - 1);
        }

        FitColumnsToWidth();
    }

    /// <summary>
    /// Keeps the subject readable in a narrow list: hides Status, then Account, then Size while the subject would get
    /// less than <see cref="SubjectComfortWidth"/>, and brings them back (in reverse order) when there is room again.
    /// Only columns the user left visible are hidden this way; the stored layout keeps them visible, and the column
    /// menu still shows them as chosen.
    /// </summary>
    private void FitColumnsToWidth()
    {
        var available = MessageGrid.Bounds.Width - GridChromeWidth;
        if (_fittingColumns || available <= 0)
        {
            return;
        }

        _fittingColumns = true;
        try
        {
            double OtherColumns() => MessageGrid.Columns.Where(c => c.IsVisible && !c.Width.IsStar).Sum(WidthOf);
            foreach (var tag in AutoHideOrder)
            {
                if (available - OtherColumns() >= SubjectComfortWidth)
                {
                    break;
                }

                if (FindColumn(tag) is { IsVisible: true } column)
                {
                    column.IsVisible = false;
                    _autoHiddenColumns.Add(column);
                }
            }

            foreach (var tag in AutoHideOrder.Reverse())
            {
                if (FindColumn(tag) is not { } column || !_autoHiddenColumns.Contains(column))
                {
                    continue;
                }

                if (available - OtherColumns() - WidthOf(column) < SubjectComfortWidth + ColumnRestoreHysteresis)
                {
                    break;
                }

                column.IsVisible = true;
                _autoHiddenColumns.Remove(column);
            }
        }
        finally
        {
            _fittingColumns = false;
        }
    }

    private DataGridColumn? FindColumn(string tag) =>
        MessageGrid.Columns.FirstOrDefault(c => string.Equals(c.Tag as string, tag, StringComparison.Ordinal));

    private static double WidthOf(DataGridColumn column) =>
        Math.Max(column.Width.IsAbsolute ? column.Width.Value : column.ActualWidth, column.MinWidth);

    private void ApplySort(string? columnId, bool descending)
    {
        if (columnId is null || _view is null)
        {
            return;
        }

        var column = MessageGrid.Columns.FirstOrDefault(c => string.Equals(c.Tag as string, columnId, StringComparison.OrdinalIgnoreCase));
        if (column?.SortMemberPath is { Length: > 0 } path)
        {
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(DataGridSortDescription.FromPath(
                path,
                descending ? ListSortDirection.Descending : ListSortDirection.Ascending));
        }
    }

    /// <summary>Descriptive name of a column (menu text, accessible name), also for glyph-only headers.</summary>
    internal static string ColumnName(DataGridColumn column) => column.Tag switch
    {
        "Read" => Strings.Column_Read_Name,
        "Flag" => Strings.Column_Flag_Name,
        "Attachment" => Strings.Column_Attachment_Name,
        _ => column.Header as string ?? column.Tag as string ?? string.Empty,
    };

    /// <summary>
    /// The read, flag and attachment headers show only an icon; give them a tooltip and an accessible
    /// name, so mouse and screen-reader users can tell what the column contains.
    /// </summary>
    private void LabelGlyphColumns()
    {
        foreach (var column in MessageGrid.Columns.Where(c => c.Tag is "Read" or "Flag" or "Attachment"))
        {
            var name = ColumnName(column);
            var icon = new PathIcon
            {
                Data = IconKeys.Find(column.Tag switch
                {
                    "Read" => IconKeys.Mail,
                    "Flag" => "Icon.Flag",
                    _ => IconKeys.Attachment,
                }),
                Width = 14,
                Height = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            icon.Classes.Add("muted");
            var header = new Panel { Background = Avalonia.Media.Brushes.Transparent, Children = { icon } };
            ToolTip.SetTip(header, name);
            AutomationProperties.SetName(header, name);
            column.Header = header;
        }
    }

    private void BuildColumnMenu()
    {
        ColumnsMenu.ItemsSource = MessageGrid.Columns.Where(c => c.Tag is string).Select(CreateColumnToggle).ToList();
        _columnMenu.ItemsSource = MessageGrid.Columns.Where(c => c.Tag is string).Select(CreateColumnToggle).ToList();
    }

    private MenuItem CreateColumnToggle(DataGridColumn column)
    {
        var item = new MenuItem
        {
            Header = ColumnName(column),
            Tag = column,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = column.IsVisible || _autoHiddenColumns.Contains(column),
        };
        item.Click += (_, _) =>
        {
            // A column hidden only for lack of space is shown as chosen; unchecking it hides it for good.
            if (_autoHiddenColumns.Remove(column))
            {
                SyncColumnMenus();
                return;
            }

            // Keep at least one column visible.
            if (column.IsVisible && MessageGrid.Columns.Count(c => c.IsVisible) <= 1)
            {
                item.IsChecked = true;
                return;
            }

            column.IsVisible = !column.IsVisible;
            FitColumnsToWidth();
            SyncColumnMenus();
        };
        return item;
    }

    private void SyncColumnMenus()
    {
        foreach (var menu in new[] { ColumnsMenu.ItemsSource, _columnMenu.ItemsSource })
        {
            if (menu is not IEnumerable<MenuItem> items)
            {
                continue;
            }

            foreach (var item in items)
            {
                if (item.Tag is DataGridColumn column)
                {
                    item.IsChecked = column.IsVisible || _autoHiddenColumns.Contains(column);
                }
            }
        }
    }

    /// <summary>
    /// A context request (right-button release, context-menu key, Shift+F10) on a column header opens only the column
    /// chooser: the request is handled here, so the grid's row menu does not open as well. Requests from rows reach the
    /// row menu unchanged.
    /// </summary>
    private void OnGridContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is not { } header)
        {
            return;
        }

        e.Handled = true;
        MessageGrid.ContextMenu?.Close();
        SyncColumnMenus();
        _columnMenu.Placement = e.TryGetPosition(header, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft;
        _columnMenu.Open(header);
    }

    private void OnGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_restoringSelection || _viewModel is null)
        {
            return;
        }

        _viewModel.SetSelection([.. MessageGrid.SelectedItems.OfType<MessageRowViewModel>()]);
    }

    private void OnMessagesReplaced(object? sender, MessagesReplacedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _restoringSelection = true;
        try
        {
            MessageGrid.SelectedItems.Clear();
            if (e.PreviouslySelected.Count > 0)
            {
                foreach (var row in _viewModel.Messages.Where(r => e.PreviouslySelected.Contains(r.Key)))
                {
                    MessageGrid.SelectedItems.Add(row);
                }
            }
        }
        finally
        {
            _restoringSelection = false;
        }

        _viewModel.SetSelection([.. MessageGrid.SelectedItems.OfType<MessageRowViewModel>()]);
    }

    /// <summary>Selects one message and scrolls to it, also when its group is collapsed or the window was just shown.</summary>
    private void OnRevealRequested(object? sender, MessageRowViewModel row)
    {
        MessageGrid.SelectedItem = row;

        // The grid can only scroll after its layout pass, which a window coming out of the tray has not had yet.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (ReferenceEquals(MessageGrid.SelectedItem, row))
                {
                    MessageGrid.ScrollIntoView(row, null);
                    MessageGrid.Focus();
                }
            },
            Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.AreMessageActionsVisible) or nameof(MainWindowViewModel.DeleteMarkedText)
            or nameof(MainWindowViewModel.ShowDeleteMarked) or nameof(MainWindowViewModel.DeleteButtonLabel))
        {
            FitMessageActions();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsPreviewVisible) && _viewModel is not null)
        {
            ApplyPreviewVisibility(_viewModel.IsPreviewVisible);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.ShowFolderColumn) && _viewModel is not null)
        {
            ApplyFolderColumn(_viewModel.ShowFolderColumn);
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.GroupByFolder) or nameof(MainWindowViewModel.GroupByAccount) && _viewModel is not null)
        {
            ApplyGroups(_viewModel.GroupByAccount, _viewModel.GroupByFolder);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsTabsLayout) && _viewModel is not null)
        {
            ApplyNavigationLayout(_viewModel.IsTabsLayout);
        }
    }

    /// <summary>
    /// Account tabs replace the navigation tree: its column (and the splitter) collapse to zero width and come back with the
    /// width they had. The selection is shared, so switching keeps the selected account or folder.
    /// </summary>
    private void ApplyNavigationLayout(bool tabs)
    {
        var navigation = BodyGrid.ColumnDefinitions[0];
        var splitter = BodyGrid.ColumnDefinitions[1];
        if (tabs)
        {
            RememberNavigationWidth();
            navigation.MinWidth = 0;
            navigation.Width = new GridLength(0);
            _shownNavigationWidth = 0;
            splitter.Width = new GridLength(0);
            if (AccountTabList.SelectedItem is { } selected)
            {
                AccountTabList.ScrollIntoView(selected);
            }
        }
        else
        {
            SetNavigationWidth();
            splitter.Width = new GridLength(1);
        }
    }

    private ScrollViewer? _tabScrollViewer;

    /// <summary>The scroll viewer of the account tab strip (from the list box template), or null before it is applied.</summary>
    internal ScrollViewer? TabScrollViewer =>
        _tabScrollViewer ??= AccountTabList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void AttachTabScrollViewer()
    {
        if (_tabScrollViewer is { } previous)
        {
            previous.ScrollChanged -= OnTabScrollChanged;
        }

        _tabScrollViewer = null;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (TabScrollViewer is { } viewer)
            {
                viewer.ScrollChanged -= OnTabScrollChanged;
                viewer.ScrollChanged += OnTabScrollChanged;
                UpdateTabScrollButtons();
            }
        });
    }

    private void OnTabScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateTabScrollButtons();

    /// <summary>Shows a chevron on each side where tabs are hidden, so a narrow window makes the scrolling visible.</summary>
    internal void UpdateTabScrollButtons()
    {
        if (TabScrollViewer is not { } viewer)
        {
            return;
        }

        var hidden = viewer.Extent.Width - viewer.Viewport.Width;
        TabScrollLeftButton.IsVisible = hidden > 0.5 && viewer.Offset.X > 0.5;
        TabScrollRightButton.IsVisible = hidden > 0.5 && viewer.Offset.X < hidden - 0.5;
    }

    /// <summary>Scrolls the strip by most of its visible width (chevron click).</summary>
    private void ScrollTabs(int direction)
    {
        if (TabScrollViewer is not { } viewer)
        {
            return;
        }

        var step = Math.Max(80, viewer.Viewport.Width * 0.8) * direction;
        var max = Math.Max(0, viewer.Extent.Width - viewer.Viewport.Width);
        viewer.Offset = viewer.Offset.WithX(Math.Clamp(viewer.Offset.X + step, 0, max));
    }

    /// <summary>A plain (vertical) mouse wheel over the account tabs scrolls them sideways when they do not fit.</summary>
    private void OnTabStripWheel(object? sender, PointerWheelEventArgs e)
    {
        if (TabScrollViewer is not { } viewer)
        {
            return;
        }

        var max = viewer.Extent.Width - viewer.Viewport.Width;
        if (max <= 0.5)
        {
            return;
        }

        var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        if (delta == 0)
        {
            return;
        }

        viewer.Offset = viewer.Offset.WithX(Math.Clamp(viewer.Offset.X - (delta * 48), 0, max));
        e.Handled = true;
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab switch the account tabs (tabs layout only; otherwise the keys keep their usual meaning).</summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { IsTabsLayout: true } viewModel || e.Key != Key.Tab)
        {
            return;
        }

        var command = e.KeyModifiers switch
        {
            KeyModifiers.Control => viewModel.NextAccountTabCommand,
            KeyModifiers.Control | KeyModifiers.Shift => viewModel.PreviousAccountTabCommand,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
        {
            return;
        }

        command.Execute(null);
        if (AccountTabList.SelectedItem is { } selected)
        {
            AccountTabList.ScrollIntoView(selected);
        }

        e.Handled = true;
    }

    /// <summary>
    /// A flat account mixes folders, so the Folder column is shown while it is selected, unless the user already shows it.
    /// The automatic state is not stored as the user's column choice.
    /// </summary>
    private void ApplyFolderColumn(bool show)
    {
        if (FindColumn("Folder") is not { } column)
        {
            return;
        }

        if (show && !column.IsVisible)
        {
            column.IsVisible = true;
            _folderColumnAutoShown = true;
            FitColumnsToWidth();
            SyncColumnMenus();
        }
        else if (!show && _folderColumnAutoShown)
        {
            column.IsVisible = false;
            _folderColumnAutoShown = false;
            FitColumnsToWidth();
            SyncColumnMenus();
        }
    }

    private void ApplyGroups(bool byAccount, bool byFolder)
    {
        List<string> wanted = [];
        if (byAccount)
        {
            wanted.Add(nameof(MessageRowViewModel.AccountName));
        }

        if (byFolder)
        {
            wanted.Add(nameof(MessageRowViewModel.FolderName));
        }

        if (_view is null || wanted.SequenceEqual(_view.GroupDescriptions.Select(g => g.PropertyName)))
        {
            return;
        }

        using (_view.DeferRefresh())
        {
            _view.GroupDescriptions.Clear();
            foreach (var property in wanted)
            {
                _view.GroupDescriptions.Add(new DataGridPathGroupDescription(property));
            }
        }
    }

    /// <summary>True while the Folder column is shown only because a flat account is selected (tests).</summary>
    internal bool IsFolderColumnAutoShown => _folderColumnAutoShown;

    private static MessageRowViewModel? RowFromSource(object? source) =>
        source is Visual visual && visual.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is null
            ? visual.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as MessageRowViewModel
            : null;

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel is not null && RowFromSource(e.Source) is { } row && _viewModel.ActivateMessage(row, MessageActivation.DoubleClick))
        {
            e.Handled = true;
        }
    }

    /// <summary>Single-click mode: a plain left click opens or updates the message window; Ctrl/Shift clicks only select.</summary>
    private void OnGridPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_viewModel is null || e.InitialPressMouseButton != MouseButton.Left || RowFromSource(e.Source) is not { } row)
        {
            return;
        }

        var modified = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0;
        _viewModel.ActivateMessage(row, modified ? MessageActivation.ModifiedClick : MessageActivation.Click);
    }

    /// <summary>Enter opens the selected message in a window (in the window modes) instead of moving to the next row.</summary>
    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || MessageGrid.SelectedItems.Count != 1)
        {
            return;
        }

        if (MessageGrid.SelectedItem is MessageRowViewModel row && _viewModel.ActivateMessage(row, MessageActivation.Keyboard))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Records whether Shift is held when the left button is released over the Trash button or a Delete menu item. The
    /// control raises its click (and runs the Delete command, which reads the flag) during this same input event; the flag
    /// is reset right after it, so it can never apply to a later click or key press.
    /// </summary>
    private void OnDeletePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_viewModel is not { } viewModel || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        viewModel.PermanentDeleteModifier = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => viewModel.PermanentDeleteModifier = false, Avalonia.Threading.DispatcherPriority.Input);
    }

    private void ApplyPreviewVisibility(bool visible)
    {
        var row = ContentGrid.RowDefinitions[2];
        if (visible)
        {
            SetPreviewHeight();
            ContentGrid.RowDefinitions[1].Height = new GridLength(1);
        }
        else
        {
            RememberPreviewHeight();
            row.Height = new GridLength(0);
            _shownPreviewHeight = 0;
            ContentGrid.RowDefinitions[1].Height = new GridLength(0);
        }
    }

    /// <summary>
    /// Keeps the message list usable in a small window: the preview gives up height first and gets the wanted height back
    /// when the window grows.
    /// </summary>
    private void FitPreviewHeight()
    {
        RememberPreviewHeight();
        if (_shownPreviewHeight > 0)
        {
            SetPreviewHeight();
        }
    }

    /// <summary>The bar needs room: a very low preview shows the message instead.</summary>
    private void FitMessageActions()
    {
        MessageActionBar.IsVisible = _viewModel?.AreMessageActionsVisible != false && PreviewArea.Bounds.Height >= MinHeightWithActions;
        if (MessageActionBar.IsVisible)
        {
            CommandLabelFitter.Fit(
                MessageActionBar, PreviewArea.Bounds.Width - MessageActionBar.Padding.Left - MessageActionBar.Padding.Right, MessageActionPanel);
        }
    }

    private void SetPreviewHeight()
    {
        var available = ContentGrid.Bounds.Height - 1 - ContentGrid.RowDefinitions[0].MinHeight;
        _shownPreviewHeight = ContentGrid.Bounds.Height > 0 ? Math.Max(MinPreviewHeight, Math.Min(_previewHeight, available)) : _previewHeight;
        ContentGrid.RowDefinitions[2].Height = new GridLength(_shownPreviewHeight);
    }

    /// <summary>A height other than the one set here comes from the splitter (mouse or keyboard): it is the new wanted height.</summary>
    private void RememberPreviewHeight()
    {
        var height = ContentGrid.RowDefinitions[2].Height;
        if (_shownPreviewHeight > 0 && height.IsAbsolute && Math.Abs(height.Value - _shownPreviewHeight) > 0.5)
        {
            _shownPreviewHeight = height.Value;
            _previewHeight = Math.Max(MinPreviewHeight, height.Value);
        }
    }

    /// <summary>The same for the account list and the width of the message list.</summary>
    private void FitNavigationWidth()
    {
        RememberNavigationWidth();
        if (_shownNavigationWidth > 0)
        {
            SetNavigationWidth();
        }
    }

    private void SetNavigationWidth()
    {
        var available = BodyGrid.Bounds.Width - 1 - BodyGrid.ColumnDefinitions[2].MinWidth;
        _shownNavigationWidth = BodyGrid.Bounds.Width > 0 ? Math.Max(MinNavigationWidth, Math.Min(_navigationWidth, available)) : _navigationWidth;
        BodyGrid.ColumnDefinitions[0].Width = new GridLength(_shownNavigationWidth);
    }

    private void RememberNavigationWidth()
    {
        var width = BodyGrid.ColumnDefinitions[0].Width;
        if (_shownNavigationWidth > 0 && width.IsAbsolute && Math.Abs(width.Value - _shownNavigationWidth) > 0.5)
        {
            _shownNavigationWidth = width.Value;
            _navigationWidth = Math.Max(MinNavigationWidth, width.Value);
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel is not null)
        {
            _viewModel.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            MessageGrid.Focus();
            e.Handled = true;
        }
    }
}
