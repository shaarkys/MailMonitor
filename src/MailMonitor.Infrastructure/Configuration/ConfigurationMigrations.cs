using System.Text.Json.Nodes;

namespace MailMonitor.Infrastructure.Configuration;

/// <summary>
/// One forward step of the configuration schema, operating on the raw JSON tree so that a step can
/// rename, move or reshape properties that no longer exist in the current object model.
/// </summary>
public interface IConfigurationMigration
{
    /// <summary>Schema version this step reads. The step produces <c>FromVersion + 1</c>.</summary>
    int FromVersion { get; }

    /// <summary>Transforms the document. Must not perform I/O; may modify and return <paramref name="document"/>.</summary>
    JsonObject Migrate(JsonObject document);
}

/// <summary>Ordered set of built-in migrations.</summary>
public static class ConfigurationMigrations
{
    /// <summary>All built-in steps, ordered by <see cref="IConfigurationMigration.FromVersion"/>.</summary>
    public static IReadOnlyList<IConfigurationMigration> BuiltIn { get; } = [new V0ToV1Migration()];
}

/// <summary>
/// Version 0 is a file without "schemaVersion" (hand-written or produced by pre-release builds).
/// Its layout equals version 1, so the step only normalizes: it removes a stray non-object
/// "general"/"ui" value that would otherwise fail the whole file and stamps the version.
/// </summary>
internal sealed class V0ToV1Migration : IConfigurationMigration
{
    public int FromVersion => 0;

    public JsonObject Migrate(JsonObject document)
    {
        foreach (var sectionName in new[] { "general", "ui" })
        {
            if (document[sectionName] is { } section && section is not JsonObject)
            {
                document.Remove(sectionName);
            }
        }

        foreach (var listName in new[] { "accounts", "rules", "customOAuthRegistrations" })
        {
            if (document[listName] is { } list && list is not JsonArray)
            {
                document.Remove(listName);
            }
        }

        document["schemaVersion"] = 1;
        return document;
    }
}
