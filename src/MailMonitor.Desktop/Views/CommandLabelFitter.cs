using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace MailMonitor.Desktop.Views;

/// <summary>Hides the labels of a command bar that do not fit; icons, tooltips and accessible names stay.</summary>
internal static class CommandLabelFitter
{
    /// <summary>
    /// Shows every label of <paramref name="bar"/> that fits: label groups are hidden by priority (Tag 1 first) until
    /// <paramref name="parts"/> together need no more than <paramref name="available"/>.
    /// </summary>
    public static void Fit(Control bar, double available, params Control[] parts)
    {
        if (available <= 0)
        {
            return;
        }

        var labels = Labels(bar).ToList();
        labels.ForEach(l => SetVisible(bar, l, true));
        foreach (var level in labels.Select(Priority).Distinct().Order())
        {
            if (Measure(parts) <= available)
            {
                break;
            }

            foreach (var label in labels.Where(l => Priority(l) == level))
            {
                SetVisible(bar, label, false);
            }
        }
    }

    public static IEnumerable<TextBlock> Labels(Control bar) =>
        bar.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("commandLabel"));

    private static double Measure(Control[] parts)
    {
        var width = 0d;
        foreach (var part in parts)
        {
            part.Measure(Size.Infinity);
            width += part.DesiredSize.Width;
        }

        return width;
    }

    private static int Priority(TextBlock label) =>
        label.Tag is string text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : int.MaxValue;

    /// <summary>Invalidates every element up to the bar, so the next measurement does not return a cached size.</summary>
    private static void SetVisible(Control bar, TextBlock label, bool visible)
    {
        if (label.IsVisible == visible)
        {
            return;
        }

        label.IsVisible = visible;
        for (Visual? element = label; element is not null && !ReferenceEquals(element, bar); element = element.GetVisualParent())
        {
            (element as Layoutable)?.InvalidateMeasure();
        }
    }
}
