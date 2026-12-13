using System.Text;

namespace MailMonitor.Infrastructure.Import.Thunderbird;

/// <summary>A profile listed in <c>profiles.ini</c>, with its folder resolved.</summary>
internal sealed record ThunderbirdProfile(string Name, string Folder, bool IsDefault);

/// <summary>
/// <c>profiles.ini</c> / <c>installs.ini</c> reader (UTF-8, <c>[Section]</c> and <c>key=value</c>, <c>;</c>/<c>#</c>
/// comments). <c>[ProfileN]</c> sections give <c>Name</c>, <c>IsRelative</c>, <c>Path</c>, <c>Default</c>;
/// <c>[Install…]</c> sections (and installs.ini) give the per-installation default profile path. Relative paths are
/// resolved against the folder of <c>profiles.ini</c> and must not contain <c>..</c>; UNC and other non-local absolute
/// paths are rejected so that a crafted file cannot make the importer read from a network share.
/// </summary>
internal static class ThunderbirdProfiles
{
    public static Dictionary<string, Dictionary<string, string>> ParseIni(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '﻿')
        {
            text = text[1..];
        }

        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                var end = line.IndexOf(']', StringComparison.Ordinal);
                var name = end < 0 ? line[1..] : line[1..end];
                if (!sections.TryGetValue(name, out current))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[name] = current;
                }

                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (current is null || equals <= 0)
            {
                continue;
            }

            current[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }

        return sections;
    }

    public static List<ThunderbirdProfile> Resolve(
        string profilesIniFolder,
        Dictionary<string, Dictionary<string, string>> profilesIni,
        Dictionary<string, Dictionary<string, string>>? installsIni)
    {
        ArgumentNullException.ThrowIfNull(profilesIni);
        var installDefaults = new List<string>();
        foreach (var (name, values) in profilesIni)
        {
            if (name.StartsWith("Install", StringComparison.OrdinalIgnoreCase) && values.TryGetValue("Default", out var path))
            {
                installDefaults.Add(NormalizeSeparators(path));
            }
        }

        if (installsIni is not null)
        {
            foreach (var values in installsIni.Values)
            {
                if (values.TryGetValue("Default", out var path))
                {
                    installDefaults.Add(NormalizeSeparators(path));
                }
            }
        }

        var profiles = new List<(string Name, string RawPath, string Folder, bool Flagged)>();
        foreach (var (section, values) in profilesIni.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!section.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) || !values.TryGetValue("Path", out var rawPath))
            {
                continue;
            }

            if (profiles.Count >= ImportLimits.MaxThunderbirdProfiles)
            {
                break;
            }

            var isRelative = !values.TryGetValue("IsRelative", out var relative) || relative != "0";
            var folder = ResolveFolder(profilesIniFolder, rawPath, isRelative);
            if (folder is null)
            {
                continue;
            }

            var name = values.TryGetValue("Name", out var profileName) ? profileName : section;
            profiles.Add((name, NormalizeSeparators(rawPath), folder, values.TryGetValue("Default", out var flag) && flag == "1"));
        }

        // The installation default (installs.ini / [Install...]) wins over the legacy Default=1 flag.
        var defaultIndex = profiles.FindIndex(p => installDefaults.Contains(p.RawPath, StringComparer.OrdinalIgnoreCase));
        if (defaultIndex < 0)
        {
            defaultIndex = profiles.FindIndex(p => p.Flagged);
        }

        return [.. profiles.Select((p, i) => new ThunderbirdProfile(p.Name, p.Folder, i == defaultIndex))];
    }

    /// <summary>Resolves a profile path; returns null for anything unsafe.</summary>
    internal static string? ResolveFolder(string baseFolder, string rawPath, bool isRelative)
    {
        var path = rawPath.Trim();
        if (path.Length is 0 or > 1024 || path.Any(char.IsControl) || IsUnc(path))
        {
            return null;
        }

        var segments = path.Split('/', '\\');
        if (segments.Any(s => s == ".."))
        {
            return null;
        }

        if (isRelative)
        {
            if (Path.IsPathRooted(path))
            {
                return null;
            }

            return Path.GetFullPath(Path.Combine([baseFolder, .. segments.Where(s => s.Length > 0 && s != ".")]));
        }

        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
    }

    private static bool IsUnc(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    private static string NormalizeSeparators(string path) => path.Trim().Replace('\\', '/');
}
