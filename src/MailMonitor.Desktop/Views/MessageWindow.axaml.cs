using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// Non-modal window with one message. View-only concerns live here: restoring and capturing the shared window placement,
/// cascading several windows, hiding command labels that do not fit, activation and close requests of the view model.
/// </summary>
internal sealed partial class MessageWindow : Window
{
    /// <summary>Offset between cascaded message windows.</summary>
    internal const int CascadeOffset = 28;

    private MessageWindowViewModel? _viewModel;
    private PixelRect? _normalBounds;
    private bool _closedReported;

    public MessageWindow()
    {
        InitializeComponent();
        CommandBar.SizeChanged += (_, _) => FitCommandLabels();

        // Shift+click on the Delete button deletes permanently (same rule as the main window's Trash button).
        DeleteButton.AddHandler(PointerReleasedEvent, OnDeletePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        PositionChanged += (_, _) => RememberNormalBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ClientSizeProperty)
            {
                RememberNormalBounds();
            }
        };
    }

    public MessageWindowViewModel? ViewModel => _viewModel;

    /// <summary>Number of command labels currently hidden for lack of space (layout tests).</summary>
    internal int HiddenCommandLabelCount => CommandLabels().Count(l => !l.IsVisible);

    /// <summary>
    /// Connects the view model and applies the shared placement. <paramref name="cascadeIndex"/> (the number of other open
    /// message windows) shifts the window so several windows do not cover each other exactly.
    /// </summary>
    public void Attach(MessageWindowViewModel viewModel, WindowPlacement? placement, int cascadeIndex)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.ActivationRequested += OnActivationRequested;
        viewModel.CloseRequested += OnCloseRequested;
        ApplyPlacement(placement, Math.Clamp(cascadeIndex, 0, 10));
    }

    /// <summary>The window's normal-state bounds in the persisted format.</summary>
    internal WindowPlacement CapturePlacement()
    {
        var scaling = DesktopScaling;
        var bounds = _normalBounds;
        return new WindowPlacement
        {
            X = bounds?.X ?? Position.X,
            Y = bounds?.Y ?? Position.Y,
            Width = bounds is { } b ? b.Width / scaling : Width,
            Height = bounds is { } h ? h.Height / scaling : Height,
            Maximized = WindowState == WindowState.Maximized,
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is { } viewModel && !_closedReported)
        {
            _closedReported = true;
            viewModel.ActivationRequested -= OnActivationRequested;
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.OnClosed(CapturePlacement());
        }

        base.OnClosed(e);
    }

    private void ApplyPlacement(WindowPlacement? placement, int cascadeIndex)
    {
        if (placement?.Width is { } width && placement.Height is { } height
            && width >= MinWidth && height >= MinHeight && width <= 20000 && height <= 20000)
        {
            Width = width;
            Height = height;
        }

        if (placement?.X is { } x && placement.Y is { } y && IsOnSomeScreen(x, y))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var offset = cascadeIndex * CascadeOffset;
            Position = new PixelPoint((int)x + offset, (int)y + offset);
        }

        if (placement?.Maximized == true)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private bool IsOnSomeScreen(double x, double y)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || Math.Abs(x) > 100_000 || Math.Abs(y) > 100_000)
        {
            return false;
        }

        var probe = new PixelRect((int)x, (int)y, 120, 40);
        return Screens.All.Any(s => s.WorkingArea.Intersects(probe));
    }

    private void RememberNormalBounds()
    {
        if (WindowState == WindowState.Normal && IsVisible)
        {
            _normalBounds = new PixelRect(Position, PixelSize.FromSize(ClientSize, DesktopScaling));
        }
    }

    private void OnActivationRequested(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    /// <summary>
    /// Records whether Shift is held when the left button is released over the Delete button. The button runs the Delete
    /// command during this same input event; the flag is reset right after it, so it never applies to a later click or key.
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

    private IEnumerable<TextBlock> CommandLabels() =>
        CommandBar.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("commandLabel"));

    /// <summary>Shows every label that fits; hides label groups by priority (Tag 1 first) until the commands fit.</summary>
    private void FitCommandLabels()
    {
        var available = CommandBar.Bounds.Width - CommandBar.Padding.Left - CommandBar.Padding.Right;
        if (available <= 0)
        {
            return;
        }

        var labels = CommandLabels().ToList();
        labels.ForEach(l => SetLabelVisible(l, true));
        foreach (var level in labels.Select(Priority).Distinct().Order())
        {
            if (Measure() <= available)
            {
                break;
            }

            foreach (var label in labels.Where(l => Priority(l) == level))
            {
                SetLabelVisible(label, false);
            }
        }

        double Measure()
        {
            CommandPanel.Measure(Size.Infinity);
            CloseButton.Measure(Size.Infinity);
            return CommandPanel.DesiredSize.Width + CloseButton.DesiredSize.Width + 8;
        }
    }

    private static int Priority(TextBlock label) =>
        label.Tag is string text && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : int.MaxValue;

    private void SetLabelVisible(TextBlock label, bool visible)
    {
        if (label.IsVisible == visible)
        {
            return;
        }

        label.IsVisible = visible;
        for (Visual? element = label; element is not null && !ReferenceEquals(element, CommandBar); element = element.GetVisualParent())
        {
            if (element is Layoutable layoutable)
            {
                layoutable.InvalidateMeasure();
            }
        }
    }
}
