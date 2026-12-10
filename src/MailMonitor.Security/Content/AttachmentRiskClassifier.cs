using MailMonitor.Security.Text;

namespace MailMonitor.Security.Content;

/// <summary>
/// Flags attachment names that are commonly used to deliver malware: executable, script,
/// installer, shortcut, disk-image and macro-enabled Office extensions, and decoy double
/// extensions such as "invoice.pdf.exe" or "photo.jpg.zip". This is a warning aid only; it does
/// not make other files safe.
/// </summary>
public static class AttachmentRiskClassifier
{
    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows executables, libraries and control-panel items
        "exe", "com", "scr", "pif", "cpl", "dll", "sys", "ocx", "drv", "msc", "gadget", "application",
        // Scripts
        "js", "jse", "vbs", "vbe", "wsf", "wsh", "ws", "wsc", "ps1", "psm1", "psd1", "ps1xml", "ps2", "psc1",
        "bat", "cmd", "sct", "hta", "jar", "py", "pyw", "pl", "rb", "sh", "bash", "zsh", "csh", "ksh", "command", "run", "applescript", "scpt",
        // Installers and packages
        "msi", "msp", "mst", "msix", "msixbundle", "appx", "appxbundle", "appinstaller", "apk", "app", "dmg", "pkg", "deb", "rpm", "xll", "vsto", "reg", "inf", "ins", "isp",
        // Shortcuts and shell links
        "lnk", "url", "scf", "website", "settingcontent-ms", "library-ms", "searchconnector-ms", "search-ms", "desktop", "diagcab", "shb", "shs",
        // Disk images and containers often used to bypass Mark-of-the-Web
        "iso", "img", "vhd", "vhdx", "udf", "cab", "one", "onepkg",
        // Macro-enabled Office documents and add-ins
        "docm", "dotm", "xlsm", "xltm", "xlam", "xlsb", "pptm", "potm", "ppam", "ppsm", "sldm",
        // Active content that opens in a browser or help viewer
        "htm", "html", "xhtml", "xht", "mht", "mhtml", "svg", "chm", "hlp",
    };

    // Extensions that phishing mail places before the real one to look harmless.
    private static readonly HashSet<string> DecoyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "rtf", "txt", "csv",
        "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "heic", "mp3", "mp4", "wav", "mov", "avi",
    };

    // Extensions that legitimately follow a decoy-looking one ("report.pdf.p7m" is not suspicious).
    private static readonly HashSet<string> BenignSecondExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "txt", "p7m", "p7s", "asc", "sig", "gpg", "pgp", "bak", "old",
    };

    /// <summary>True when the extension is in the dangerous list.</summary>
    public static bool HasDangerousExtension(string? fileName)
    {
        var extension = GetLastExtension(fileName);
        return extension is not null && DangerousExtensions.Contains(extension);
    }

    /// <summary>True for decoy double extensions such as "invoice.pdf.exe" or "scan.jpg.zip".</summary>
    public static bool HasDecoyDoubleExtension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        var trimmed = fileName.TrimEnd(' ', '.');
        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot <= 0)
        {
            return false;
        }

        var last = trimmed[(lastDot + 1)..];
        var rest = trimmed[..lastDot].TrimEnd(' ', '_');
        var previousDot = rest.LastIndexOf('.');
        if (previousDot < 0)
        {
            return false;
        }

        var previous = rest[(previousDot + 1)..].Trim();
        return DecoyExtensions.Contains(previous)
            && !string.Equals(previous, last, StringComparison.OrdinalIgnoreCase)
            && !BenignSecondExtensions.Contains(last);
    }

    /// <summary>
    /// Combined check used for <see cref="AttachmentInfo.IsPotentiallyDangerous"/>. The original
    /// (unsanitized) name is considered too, because bidi tricks such as "invoice[RLO]fdp.exe" are
    /// themselves a strong signal.
    /// </summary>
    public static bool IsPotentiallyDangerous(string sanitizedFileName, string? originalFileName) =>
        HasDangerousExtension(sanitizedFileName)
        || HasDecoyDoubleExtension(sanitizedFileName)
        || DisplayTextSanitizer.ContainsBidiOrInvisible(originalFileName);

    private static string? GetLastExtension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var trimmed = fileName.TrimEnd(' ', '.');
        var lastDot = trimmed.LastIndexOf('.');
        return lastDot >= 0 && lastDot < trimmed.Length - 1 ? trimmed[(lastDot + 1)..] : null;
    }
}
