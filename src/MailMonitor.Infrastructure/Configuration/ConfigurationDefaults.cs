using System.Text.Json;
using System.Text.Json.Nodes;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;

namespace MailMonitor.Infrastructure.Configuration;

/// <summary>
/// Fills properties that are missing (or <c>null</c> where the model has a non-null default) with the
/// model's default values before deserialization.
/// <para>
/// This is required because the source-generated deserializer assigns init-only properties through an
/// object initializer: a property absent from the file is set to its CLR default (<c>false</c>,
/// <c>null</c>, <see cref="TimeSpan.Zero"/>) instead of keeping the C# initializer value. Without this
/// step a hand-edited or older file that omits <c>isEnabled</c> would disable an account, and an omitted
/// list would become <c>null</c>. Required members are never filled, so a missing account ID still fails.
/// </para>
/// </summary>
internal static class ConfigurationDefaults
{
    // Templates are built once from default instances; callers only ever receive deep clones.
    private static readonly JsonObject RootTemplate = Template(new AppConfiguration(), "schemaVersion");

    private static readonly JsonObject AccountTemplate = Template(
        new AccountSettings { Id = AccountId.New(), DisplayName = "x", Protocol = MailProtocol.Imap },
        "id", "displayName", "protocol");

    private static readonly JsonObject RuleTemplate = Template(new MailRule { Id = Guid.NewGuid(), Name = "x" }, "id", "name");

    private static readonly JsonObject GroupTemplate = Template(new RuleConditionGroup());

    private static readonly JsonObject ConditionTemplate = Template(
        new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains },
        "field", "operator");

    private static readonly JsonObject RegistrationTemplate = Template(
        new OAuthProviderRegistration { Id = "x", DisplayName = "x", ClientKind = OAuthClientKind.Msal, Resources = [] },
        "id", "displayName", "clientKind", "resources");

    /// <summary>Completes <paramref name="document"/> in place.</summary>
    public static void Apply(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);

        Fill(document, RootTemplate);
        ForEachObject(document["accounts"], account => Fill(account, AccountTemplate));
        ForEachObject(document["rules"], rule =>
        {
            Fill(rule, RuleTemplate);
            FillGroup(rule["conditions"]);
        });
        ForEachObject(document["customOAuthRegistrations"], registration => Fill(registration, RegistrationTemplate));
    }

    // Recursion depth is bounded by the parser's MaxDepth.
    private static void FillGroup(JsonNode? node)
    {
        if (node is not JsonObject group)
        {
            return;
        }

        Fill(group, GroupTemplate);
        ForEachObject(group["conditions"], condition => Fill(condition, ConditionTemplate));
        ForEachObject(group["groups"], FillGroup);
    }

    private static void Fill(JsonObject target, JsonObject template)
    {
        foreach (var (name, templateValue) in template)
        {
            if (!target.TryGetPropertyValue(name, out var value) || (value is null && templateValue is not null))
            {
                target[name] = templateValue?.DeepClone();
            }
            else if (value is JsonObject valueObject && templateValue is JsonObject templateObject)
            {
                Fill(valueObject, templateObject);
            }
        }
    }

    private static void ForEachObject(JsonNode? node, Action<JsonObject> action)
    {
        if (node is not JsonArray array)
        {
            return;
        }

        foreach (var item in array)
        {
            if (item is JsonObject obj)
            {
                action(obj);
            }
        }
    }

    private static JsonObject Template<T>(T instance, params string[] requiredProperties)
    {
        var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)ConfigurationJsonContext.Default.GetTypeInfo(typeof(T))!;
        var template = JsonSerializer.SerializeToNode(instance, typeInfo)!.AsObject();
        foreach (var name in requiredProperties)
        {
            template.Remove(name);
        }

        return template;
    }
}
