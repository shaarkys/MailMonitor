using Avalonia;
using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// The new-mail popup window: borderless, topmost, in the bottom-right corner of the primary screen's working area. It is
/// shown without activation; on Windows it is also a no-activate tool window, so a click does not take the keyboard focus
/// from the current application and it appears neither in the taskbar nor in Alt+Tab.
/// </summary>
internal sealed partial class NewMailPopupWindow : Window
{
    /// <summary>Distance from the edges of the working area (device-independent units).</summary>
    internal const double ScreenMargin = 12;

    // Extended window styles (winuser.h).
    private const uint ExToolWindow = 0x00000080;
    private const uint ExAppWindow = 0x00040000;
    private const uint ExNoActivate = 0x08000000;

    public NewMailPopupWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) => (style, (exStyle & ~ExAppWindow) | ExToolWindow | ExNoActivate));
            Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);
        }

        // The height follows the content, so the window moves with every size change (also before it is first shown).
        SizeChanged += (_, _) => MoveToCorner();
        ScalingChanged += (_, _) => MoveToCorner();
        Opened += (_, _) =>
        {
            MoveToCorner();
            Screens.Changed += OnScreensChanged;
        };
        Closed += (_, _) => Screens.Changed -= OnScreensChanged;
        PointerEntered += (_, _) => (DataContext as NewMailPopupViewModel)?.SetPointerOver(true);
        PointerExited += (_, _) => (DataContext as NewMailPopupViewModel)?.SetPointerOver(false);
    }

    /// <summary>
    /// Top-left corner (physical pixels) of a window of <paramref name="size"/> (device-independent units) in the
    /// bottom-right corner of <paramref name="workingArea"/>. A window larger than the area starts at its top-left corner.
    /// </summary>
    internal static PixelPoint BottomRight(PixelRect workingArea, double scaling, Size size)
    {
        var margin = (int)Math.Round(ScreenMargin * scaling);
        var x = workingArea.Right - margin - (int)Math.Ceiling(size.Width * scaling);
        var y = workingArea.Bottom - margin - (int)Math.Ceiling(size.Height * scaling);
        return new PixelPoint(Math.Max(workingArea.X, x), Math.Max(workingArea.Y, y));
    }

    private void OnScreensChanged(object? sender, EventArgs e) => MoveToCorner();

    private void MoveToCorner()
    {
        if ((Screens.Primary ?? (Screens.All is [var first, ..] ? first : null)) is { } screen)
        {
            Position = BottomRight(screen.WorkingArea, screen.Scaling, Bounds.Size);
        }
    }
}
