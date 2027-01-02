using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Permissions;

/// <summary>Wire shape of one kind entry in a <c>permissions.json</c> profile layer, aligned with
/// Deno's config-permissions object form: <c>{"allow":[...],"deny":[...]}</c> per kind (decision 3,
/// ADR 0018; verified against Deno 2.9.5). Relative paths are resolved against the profile file's
/// directory by the Phase 5 loader, so these DTOs carry the declared patterns verbatim.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PermissionProfileKindRules
{
    [JsonPropertyName("allow")]
    public string[]? Allow { get; init; }

    [JsonPropertyName("deny")]
    public string[]? Deny { get; init; }
}

/// <summary>A named permission set inside a <c>permissions.json</c> profile. The <c>default</c> set
/// is what a profile applies unless the profile selects another set; matching Deno's <c>-P</c>
/// semantics, the store always renders to CLI flags and/or the broker (ADR 0018 §12).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PermissionProfileSet
{
    [JsonPropertyName("dynamic")]
    public bool? Dynamic { get; init; }

    [JsonPropertyName("scopes")]
    public string[]? Scopes { get; init; }

    [JsonPropertyName("platforms")]
    public string[]? Platforms { get; init; }

    [JsonPropertyName("environment")]
    public Dictionary<string, string?>? Environment { get; init; }

    [JsonPropertyName("unixSocket")]
    public PermissionProfileKindRules? UnixSocket { get; init; }

    [JsonPropertyName("machLookup")]
    public PermissionProfileKindRules? MachLookup { get; init; }

    [JsonPropertyName("read")]
    public PermissionProfileKindRules? Read { get; init; }

    [JsonPropertyName("write")]
    public PermissionProfileKindRules? Write { get; init; }

    [JsonPropertyName("net")]
    public PermissionProfileKindRules? Net { get; init; }

    [JsonPropertyName("env")]
    public PermissionProfileKindRules? Env { get; init; }

    [JsonPropertyName("run")]
    public PermissionProfileKindRules? Run { get; init; }

    [JsonPropertyName("ffi")]
    public PermissionProfileKindRules? Ffi { get; init; }

    [JsonPropertyName("sys")]
    public PermissionProfileKindRules? Sys { get; init; }

    [JsonPropertyName("import")]
    public PermissionProfileKindRules? Import { get; init; }

    /// <summary>The kernel-internal instruction-surface domain (ADR 0032): a physical-path kind
    /// like read/write — the profile loader resolves relatives against the profile directory —
    /// judged by the instruction gates, never rendered as a Deno flag.</summary>
    [JsonPropertyName("instructions")]
    public PermissionProfileKindRules? Instructions { get; init; }
}

/// <summary>Named permission sets and the set to apply when none is selected.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PermissionProfile
{
    [JsonPropertyName("sets")]
    public JsonElement Sets { get; init; }

    [JsonPropertyName("default")]
    public string? DefaultSet { get; init; }
}

internal sealed record PermissionProfileFingerprint(string Name, int Index, JsonElement Rules);

/// <summary>Source-generated JSON contract for the Phase 5 workspace <c>permissions.json</c> schema
/// (NativeAOT-safe; AGENTS.md: use source-generated serialization on protocol and persisted paths).</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(PermissionProfile))]
[JsonSerializable(typeof(PermissionProfileFingerprint))]
[JsonSerializable(typeof(PermissionProfileSet))]
[JsonSerializable(typeof(PermissionProfileKindRules))]
internal sealed partial class PermissionJsonContext : JsonSerializerContext
{
}
