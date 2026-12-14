using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>How the message list marks accounts right now: the configured style and the effective theme variant.</summary>
internal readonly record struct MessageListAppearance(MessageListAccountColorStyle Style, bool IsDarkTheme)
{
    public static MessageListAppearance Default { get; } = new(MessageListAccountColorStyle.Stripe, IsDarkTheme: false);

    /// <summary>An undefined value from a hand-edited file falls back to the default style.</summary>
    public static MessageListAccountColorStyle Normalize(MessageListAccountColorStyle style) =>
        Enum.IsDefined(style) ? style : MessageListAccountColorStyle.Stripe;
}

/// <summary>
/// Immutable account-colour brushes shared by all rows: one solid brush per colour and one row tint per colour and theme
/// variant, so a list of thousands of rows allocates a brush only per distinct colour. Thread-safe (rows are built off
/// the UI thread).
/// <para>
/// The tint alphas keep every text colour of the message list (primary, muted, error, success, sync) at a contrast of at
/// least 4.5:1 against the tinted row for every palette colour, in the light and in the dark theme (checked by
/// <c>AccountColorBrushesTests</c>). The dark theme needs a stronger tint to be visible on the dark surface.
/// </para>
/// </summary>
internal sealed class AccountColorBrushes
{
    /// <summary>Tint alpha over the light content surface (about 12 %).</summary>
    public const byte LightTintAlpha = 0x1F;

    /// <summary>Tint alpha over the dark content surface (about 16 %).</summary>
    public const byte DarkTintAlpha = 0x29;

    /// <summary>
    /// Alpha of a rule highlight over the light surface (about 18 %): stronger than an account tint, so a rule highlight
    /// stands out in the row-tint style; the 5 px rule stripe in the Subject column is the second cue for similar hues.
    /// </summary>
    public const byte LightHighlightAlpha = 0x2E;

    /// <summary>Alpha of a rule highlight over the dark surface (about 18 %); both are the strongest alphas that keep every row text colour at 4.5:1 for the palette.</summary>
    public const byte DarkHighlightAlpha = 0x2F;

    /// <summary>Marker of a message whose account is unknown (removed meanwhile).</summary>
    public static IBrush Neutral { get; } = new ImmutableSolidColorBrush(Color.FromRgb(0x75, 0x75, 0x75));

    private readonly ConcurrentDictionary<uint, IBrush> _solid = new();
    private readonly ConcurrentDictionary<uint, IBrush> _lightTints = new();
    private readonly ConcurrentDictionary<uint, IBrush> _darkTints = new();
    private readonly ConcurrentDictionary<uint, IBrush> _lightHighlights = new();
    private readonly ConcurrentDictionary<uint, IBrush> _darkHighlights = new();

    /// <summary>Parses a configuration colour (<c>#RRGGBB</c>); null for anything else.</summary>
    public static Color? Parse(string? hex) =>
        AccountColorPalette.Normalize(hex) is { } normalized && Color.TryParse(normalized, out var color) ? color : null;

    /// <summary>The row tint colour of <paramref name="color"/> for a theme variant.</summary>
    public static Color TintColor(Color color, bool darkTheme) =>
        Color.FromArgb(darkTheme ? DarkTintAlpha : LightTintAlpha, color.R, color.G, color.B);

    /// <summary>The row background colour of a rule highlight for a theme variant (stronger than <see cref="TintColor"/>).</summary>
    public static Color HighlightTintColor(Color color, bool darkTheme) =>
        Color.FromArgb(darkTheme ? DarkHighlightAlpha : LightHighlightAlpha, color.R, color.G, color.B);

    public IBrush HighlightTint(Color color, bool darkTheme) =>
        (darkTheme ? _darkHighlights : _lightHighlights).GetOrAdd(Opaque(color), static (_, c) => new ImmutableSolidColorBrush(c), HighlightTintColor(color, darkTheme));

    public IBrush Solid(Color color) =>
        _solid.GetOrAdd(Opaque(color), static (_, c) => new ImmutableSolidColorBrush(c), Color.FromRgb(color.R, color.G, color.B));

    public IBrush Tint(Color color, bool darkTheme) =>
        (darkTheme ? _darkTints : _lightTints).GetOrAdd(Opaque(color), static (_, c) => new ImmutableSolidColorBrush(c), TintColor(color, darkTheme));

    /// <summary>Number of brushes created so far (tests: brushes are shared, not allocated per row).</summary>
    internal int Count => _solid.Count + _lightTints.Count + _darkTints.Count + _lightHighlights.Count + _darkHighlights.Count;

    private static uint Opaque(Color color) => (uint)((color.R << 16) | (color.G << 8) | color.B);
}
