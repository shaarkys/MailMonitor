using System.Text.Json.Serialization;

namespace MailMonitor.Infrastructure.Storage;

/// <summary>Stored form of a recipient (the domain is derived, not stored).</summary>
internal sealed record StoredAddress(string? Name, string Address);

/// <summary>Stored local annotations; operation state and first-seen time live in their own columns.</summary>
internal sealed record StoredLocalState(string? HighlightColor, string[]? Categories, string[]? MatchedRules);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StoredAddress[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(StoredLocalState))]
internal sealed partial class CacheJsonContext : JsonSerializerContext;
