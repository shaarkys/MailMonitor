using System.Text.Json;
using System.Text.Json.Serialization;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Security;

namespace MailMonitor.Infrastructure.Configuration;

/// <summary>
/// Source-generated (reflection-free, trim-safe) serializer metadata for the configuration file.
/// Enums are written as their names and integers are rejected on read, so an undefined numeric
/// value (for example a transport security mode this build does not know) can never be loaded.
/// Computed get-only properties (e.g. <c>IsConfigured</c>) are not written.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    IgnoreReadOnlyProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    Converters =
    [
        typeof(AccountIdJsonConverter),
        typeof(SecretReferenceJsonConverter),
        typeof(StrictEnumConverter<MailProtocol>),
        typeof(StrictEnumConverter<TransportSecurity>),
        typeof(StrictEnumConverter<AuthenticationKind>),
        typeof(StrictEnumConverter<OAuthConfigurationMode>),
        typeof(StrictEnumConverter<AccessMode>),
        typeof(StrictEnumConverter<ThemePreference>),
        typeof(StrictEnumConverter<RuleField>),
        typeof(StrictEnumConverter<RuleOperator>),
        typeof(StrictEnumConverter<RuleGroupMode>),
        typeof(StrictEnumConverter<RuleActionKind>),
        typeof(StrictEnumConverter<RuleExecutionMode>),
        typeof(StrictEnumConverter<OAuthClientKind>),
        typeof(StrictEnumConverter<OAuthAccountTypes>),
    ])]
[JsonSerializable(typeof(AppConfiguration))]
internal sealed partial class ConfigurationJsonContext : JsonSerializerContext;

/// <summary>Enum converter that accepts and writes names only (no integers).</summary>
internal sealed class StrictEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public StrictEnumConverter()
        : base(namingPolicy: null, allowIntegerValues: false)
    {
    }
}

/// <summary>Serializes <see cref="AccountId"/> as its 32-digit "N" GUID string. Invalid or empty IDs are rejected.</summary>
internal sealed class AccountIdJsonConverter : JsonConverter<AccountId>
{
    public override AccountId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !AccountId.TryParse(reader.GetString(), out var id))
        {
            throw new JsonException("Invalid account identifier.");
        }

        return id;
    }

    public override void Write(Utf8JsonWriter writer, AccountId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// Serializes <c>SecretReference?</c> as its opaque string. A value that is not a valid reference is
/// read as <c>null</c> instead of failing the whole file: such a value may be a plaintext password a
/// user pasted into the file, and dropping it guarantees it is neither kept in memory nor written
/// back. The store logs a warning (without the value) when it detects this.
/// </summary>
internal sealed class SecretReferenceJsonConverter : JsonConverter<SecretReference?>
{
    public override bool HandleNull => true;

    public override SecretReference? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && SecretReference.TryParse(reader.GetString(), out var reference))
        {
            return reference;
        }

        // Skip objects/arrays entirely so the reader stays positioned correctly.
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, SecretReference? value, JsonSerializerOptions options)
    {
        if (value is { } reference && !string.IsNullOrEmpty(reference.Id))
        {
            writer.WriteStringValue(reference.Id);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
