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
    /// The source revision (commit hash) from the assembly metadata the Desktop project adds, or null when the build had
    /// none (for example a build outside a Git work tree).
    /// </summary>
    public static string? SourceRevision
    {
        get
        {
            var revision = GetMetadata("SourceRevision");
            return revision is not null && revision.All(char.IsAsciiLetterOrDigit) ? revision : null;
        }
    }

    /// <summary>The project website from the MSBuild property <c>ProjectUrl</c> (assembly metadata); null when not set.</summary>
    public static string? ProjectUrl => GetMetadata("ProjectUrl");

    public static string AvaloniaVersion =>
        typeof(Avalonia.Application).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(Avalonia.Application).Assembly.GetName().Version?.ToString()
        ?? "?";

    private static string? GetMetadata(string key) =>
        typeof(ProductInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))?.Value is { Length: > 0 } value
            ? value
            : null;
}
