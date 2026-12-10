using Avalonia.Markup.Xaml;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.Localization;

/// <summary>
/// AXAML access to localized strings: <c>Text="{loc:Str Menu_File}"</c>. The value is read once when
/// the view is created; a language change therefore applies after a restart.
/// </summary>
internal sealed class StrExtension : MarkupExtension
{
    public StrExtension()
    {
    }

    public StrExtension(string key) => Key = key;

    public string Key { get; set; } = string.Empty;

    public static string Lookup(string key) =>
        Strings.ResourceManager.GetString(key, Strings.Culture) is { Length: > 0 } value ? value : $"[{key}]";

    public override object ProvideValue(IServiceProvider serviceProvider) => Lookup(Key);
}
