using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using MailMonitor.Core.Configuration;

namespace MailMonitor.Desktop.Services;

/// <summary>Applies theme variant and density to the running application (live, no restart).</summary>
internal sealed class ThemeManager
{
    public const string FontSizeResource = "ControlContentThemeFontSize";
    public const string AppFontSizeResource = "AppFontSize";
    public const string RowHeightResource = "MessageRowHeight";

    private readonly Avalonia.Application _application;

    public ThemeManager(Avalonia.Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
    }

    public static ThemeVariant ToVariant(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => ThemeVariant.Light,
        ThemePreference.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    public void Apply(GeneralSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ApplyTheme(settings.Theme);
        ApplyDensity(settings.CompactMode);
    }

    public void ApplyTheme(ThemePreference preference) => _application.RequestedThemeVariant = ToVariant(preference);

    public void ApplyDensity(bool compact)
    {
        foreach (var style in _application.Styles)
        {
            if (style is FluentTheme fluent)
            {
                fluent.DensityStyle = compact ? DensityStyle.Compact : DensityStyle.Normal;
            }
        }

        _application.Resources[FontSizeResource] = compact ? 12d : 14d;
        _application.Resources[AppFontSizeResource] = compact ? 12d : 14d;
        _application.Resources[RowHeightResource] = compact ? 22d : 28d;
    }
}
