using System.Reflection;
using MailMonitor.Infrastructure.Paths;

namespace MailMonitor.Desktop.Services;

/// <summary>Product identity from assembly metadata (set centrally in Directory.Build.props).</summary>
internal static class ProductInfo
{
    public static string ProductName
    {
        get
        {
            var product = typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
            return string.IsNullOrWhiteSpace(product) ? AppPaths.DefaultProductName : product;
        }
    }

    /// <summary>Informational version without the source-revision suffix.</summary>
    public static string Version
    {
        get
        {
            var assembly = typeof(ProductInfo).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrWhiteSpace(informational))
            {
                return assembly.GetName().Version?.ToString() ?? "0.0.0";
            }

            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informational[..plus] : informational;
        }
    }

    /// <summary>
    /// The source revision (commit hash) the SDK appended to the informational version ("0.1.0+&lt;hash&gt;", from
    /// <c>SourceRevisionId</c>), or null when the build had none (for example a build outside a Git work tree).
    /// </summary>
    public static string? SourceRevision
    {
        get
        {
            var informational = typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var plus = informational?.IndexOf('+', StringComparison.Ordinal) ?? -1;
            if (informational is null || plus < 0 || plus == informational.Length - 1)
            {
                return null;
            }

            var revision = informational[(plus + 1)..];
            return revision.All(char.IsAsciiLetterOrDigit) ? revision : null;
        }
    }

    /// <summary>The project website from the MSBuild property <c>ProjectUrl</c> (assembly metadata); null when not set.</summary>
    public static string? ProjectUrl =>
        typeof(ProductInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "ProjectUrl", StringComparison.Ordinal))?.Value is { Length: > 0 } url
            ? url
            : null;

    public static string AvaloniaVersion =>
        typeof(Avalonia.Application).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(Avalonia.Application).Assembly.GetName().Version?.ToString()
        ?? "?";
}
