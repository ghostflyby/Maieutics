using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Compatibility;

internal sealed record CompatibilityPromptArgument(
    string Name,
    string? Description = null,
    bool Required = false,
    string? Default = null);

internal sealed record CompatibilityPromptTemplate(
    string Name,
    string Description,
    CompatibilityPromptArgument[] Arguments,
    string Template);

internal sealed record CompatibilitySubagentProfile(
    string Name,
    string Description,
    string Instructions,
    string[]? Tools = null,
    string[]? ExcludeTools = null,
    int? MaxTurnDurationSeconds = null,
    int? MaxDepth = null);

internal sealed record CompatibilitySystemPrompt(string Name, string Content, string[]? Globs = null);

internal sealed record CompatibilitySkillsRoots(string[] Roots);

internal sealed record CompatibilityExternalHook(
    string Name,
    string Event,
    string Type,
    string? Matcher = null,
    string? Command = null,
    string? Prompt = null,
    int TimeoutMs = 5_000);

internal sealed record CompatibilityClaudePluginManifest(
    string? Name = null,
    string? Version = null,
    string? Description = null);

internal sealed record CompatibilityHooksFile(
    Dictionary<string, CompatibilityHookMatcherGroup[]>? Hooks = null);

internal sealed record CompatibilityHookMatcherGroup(
    string? Matcher = null,
    CompatibilityHookHandler[]? Hooks = null);

internal sealed record CompatibilityHookHandler(
    string? Type = null,
    string? Command = null,
    string? Prompt = null,
    int? Timeout = null);

internal sealed record CompatibilityPluginLockFile(
    int Version,
    Dictionary<string, CompatibilityLockedPlugin> Plugins);

internal sealed record CompatibilityLockedPlugin(
    string PluginId,
    string SourceUri,
    string? PinnedRef,
    string? ResolvedCommit,
    string ContentHash,
    string? CompatibilityFormat,
    DateTimeOffset InstalledAt,
    string? ImportKey = null)
{
    public bool? ImportOwned { get; init; }
}

internal sealed record CompatibilityPluginRecommendationFile(
    IReadOnlyList<CompatibilityPluginRecommendation>? Plugins = null,
    IReadOnlyList<CompatibilityPluginRecommendation>? Recommendations = null);

internal sealed record CompatibilityPluginRecommendation(
    string? Name = null,
    string? Source = null,
    string? Ref = null,
    string? PinnedRef = null,
    string? Commit = null,
    string? Rationale = null,
    string? PluginId = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(CompatibilityPromptTemplate))]
[JsonSerializable(typeof(CompatibilityPromptArgument))]
[JsonSerializable(typeof(CompatibilitySubagentProfile))]
[JsonSerializable(typeof(CompatibilitySystemPrompt))]
[JsonSerializable(typeof(CompatibilitySkillsRoots))]
[JsonSerializable(typeof(CompatibilityExternalHook))]
[JsonSerializable(typeof(CompatibilityClaudePluginManifest))]
[JsonSerializable(typeof(CompatibilityHooksFile))]
[JsonSerializable(typeof(CompatibilityHookMatcherGroup))]
[JsonSerializable(typeof(CompatibilityHookHandler))]
[JsonSerializable(typeof(CompatibilityPluginLockFile))]
[JsonSerializable(typeof(CompatibilityLockedPlugin))]
[JsonSerializable(typeof(CompatibilityPluginRecommendationFile))]
[JsonSerializable(typeof(CompatibilityPluginRecommendation))]
internal sealed partial class CompatibilityJsonContext : JsonSerializerContext;

internal static class CompatibilityJson
{
    internal static JsonElement Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.SerializeToElement(value, typeInfo);

    internal static T? Deserialize<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(json, typeInfo);
}
