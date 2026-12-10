using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Automation;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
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

    private readonly ContextMenu _columnMenu = new();
    private DataGridCollectionView? _view;
    private MainWindowViewModel? _viewModel;
    private Func<bool> _hideOnClose = () => false;
    private Func<bool> _hideOnMinimize = () => false;
    private Action _requestExit = () => { };
    private bool _exitRequested;
    private bool _restoringSelection;
    private bool _hasBeenShown;
    private double _previewHeight = 220;
    private PixelRect? _normalBounds;
    private WindowState _lastVisibleState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();

        // The product name is a build property (-p:ProductName); it is not a translatable resource.
        Title = ProductInfo.ProductName;
        LabelGlyphColumns();
        MessageGrid.SelectionChanged += OnGridSelectionChanged;
        MessageGrid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);
        SearchBox.KeyDown += OnSearchKeyDown;
        PositionChanged += (_, _) => RememberNormalBounds();
        PropertyChanged += OnWindowPropertyChanged;
    }

    public MainWindowViewModel? ViewModel => _viewModel;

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

        _view = new DataGridCollectionView(viewModel.Messages);
        MessageGrid.ItemsSource = _view;
        viewModel.MessagesReplaced += OnMessagesReplaced;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        ApplyUiPreferences(viewModel.InitialUiPreferences);
        BuildColumnMenu();
        ApplyPreviewVisibility(viewModel.IsPreviewVisible);

        // Sorting runs in the cache (ADR 0009): the grid's sort column selects the cache query order.
        _view.SortDescriptions.CollectionChanged += (_, _) => PushSortToViewModel();
        PushSortToViewModel();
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

    /// <summary>Shows and activates the window (tray, second instance).</summary>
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
        var navigationWidth = BodyGrid.ColumnDefinitions[0].ActualWidth;
        var previewHeight = _viewModel?.IsPreviewVisible == true ? ContentGrid.RowDefinitions[2].ActualHeight : _previewHeight;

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
                        c.IsVisible)),
            ],
        };
    }

    /// <summary>Hidden or unmeasured columns report a width of 0; keep the stored width for them.</summary>
    private static double MeasuredOrStoredWidth(DataGridColumn column, ColumnLayout? stored)
    {
        if (column.IsVisible && column.ActualWidth >= MinColumnWidth)
        {
            return column.ActualWidth;
        }

        if (stored is { Width: >= MinColumnWidth and <= MaxColumnWidth })
        {
            return stored.Width;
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
                Hide();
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
                Hide();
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
            BodyGrid.ColumnDefinitions[0].Width = new GridLength(navigation);
        }

        if (preferences.PreviewPaneHeight is { } preview && preview is >= 60 and <= 2000)
        {
            _previewHeight = preview;
            ContentGrid.RowDefinitions[2].Height = new GridLength(preview);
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

        var columns = MessageGrid.Columns.Where(c => c.Tag is string).ToDictionary(c => (string)c.Tag!, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in layout.Where(l => l.Id is not null && columns.ContainsKey(l.Id)))
        {
            var column = columns[entry.Id];
            column.IsVisible = entry.IsVisible;
            if (!column.Width.IsStar && entry.Width is >= MinColumnWidth and <= MaxColumnWidth)
            {
                column.Width = new DataGridLength(entry.Width);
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
    }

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
    /// The read, flag and attachment headers show only a glyph; give them a tooltip and an accessible
    /// name, so mouse and screen-reader users can tell what the column contains.
    /// </summary>
    private void LabelGlyphColumns()
    {
        foreach (var column in MessageGrid.Columns.Where(c => c.Tag is "Read" or "Flag" or "Attachment"))
        {
            var name = ColumnName(column);
            var glyph = new TextBlock { Text = column.Header as string ?? string.Empty };
            ToolTip.SetTip(glyph, name);
            AutomationProperties.SetName(glyph, name);
            column.Header = glyph;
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
            IsChecked = column.IsVisible,
        };
        item.Click += (_, _) =>
        {
            // Keep at least one column visible.
            if (column.IsVisible && MessageGrid.Columns.Count(c => c.IsVisible) <= 1)
            {
                item.IsChecked = true;
                return;
            }

            column.IsVisible = !column.IsVisible;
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
                    item.IsChecked = column.IsVisible;
                }
            }
        }
    }

    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Right-click on a column header opens the column chooser instead of the row menu.
        if (!e.GetCurrentPoint(MessageGrid).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is Visual source && source.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is not null)
        {
            SyncColumnMenus();
            _columnMenu.Open(MessageGrid);
            e.Handled = true;
        }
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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsPreviewVisible) && _viewModel is not null)
        {
            ApplyPreviewVisibility(_viewModel.IsPreviewVisible);
        }
    }

    private void ApplyPreviewVisibility(bool visible)
    {
        var row = ContentGrid.RowDefinitions[2];
        if (visible)
        {
            row.Height = new GridLength(_previewHeight);
            ContentGrid.RowDefinitions[1].Height = new GridLength(4);
        }
        else
        {
            if (row.ActualHeight >= 60)
            {
                _previewHeight = row.ActualHeight;
            }

            row.Height = new GridLength(0);
            ContentGrid.RowDefinitions[1].Height = new GridLength(0);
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
