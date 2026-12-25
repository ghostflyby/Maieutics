using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.DenoExecution;

namespace Maieutics.Plugins;

internal sealed class PluginHostModule(DenoModuleCache cache)
{
    internal PluginHostModule()
        : this(DenoModuleCache.Default)
    {
    }

    private readonly DenoModuleCache _cache = cache;

    /// <summary>Import-map keys owned by the host materialization itself. Plugin
    /// imports colliding with these are skipped: overriding them would redirect the
    /// host or the SDK away from the pinned copies.</summary>
    public static readonly IReadOnlySet<string> ReservedImportKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "@ghostflyby/worker-actor",
            "@ghostflyby/worker-actor/codec",
            "@ghostflyby/worker-actor/codecs",
            "@ghostflyby/worker-actor/browser",
            "@maieutics/plugin-sdk/actor",
            "@maieutics/plugin-sdk/actor/codec",
            "@maieutics/plugin-sdk/actor/codecs",
            "@maieutics/plugin-sdk/actor/browser",
            "@maieutics/plugin-sdk/actor/binary-graph",
            "@vue/reactivity",
            "@maieutics/plugin-sdk"
        };

    /// <summary>Resolves the immutable host import map for this plugin set and linked SDK,
    /// returning the content-addressed config file path.</summary>
    public string WriteRootConfig(
        IReadOnlyList<KeyValuePair<string, string>> mergedImports,
        IReadOnlyList<KeyValuePair<string, IReadOnlyList<KeyValuePair<string, string>>>>? scopedImports = null)
    {
        ArgumentNullException.ThrowIfNull(mergedImports);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("imports");
            foreach (var name in new[] { "@maieutics/plugin-sdk/actor", "@ghostflyby/worker-actor" })
            {
                writer.WriteString(name, $"{SdkDirectory}/actor-runtime/mod.ts");
                writer.WriteString($"{name}/codec", $"{SdkDirectory}/actor-runtime/codec.ts");
                writer.WriteString($"{name}/codecs", $"{SdkDirectory}/actor-runtime/codecs.ts");
                writer.WriteString($"{name}/browser", $"{SdkDirectory}/actor-runtime/browser.ts");
            }
            writer.WriteString(
                "@maieutics/plugin-sdk/actor/binary-graph",
                $"{SdkDirectory}/actor-runtime/binary_graph.ts");
            writer.WriteString("@vue/reactivity", "npm:@vue/reactivity@3.5.13/dist/reactivity.esm-browser.prod.js");
            foreach (var (key, value) in mergedImports)
            {
                writer.WriteString(key, value);
            }
            writer.WriteEndObject();
            if (scopedImports is { Count: > 0 })
            {
                writer.WriteStartObject("scopes");
                foreach (var (scopeUri, entries) in scopedImports)
                {
                    if (entries.Count == 0) continue;
                    writer.WriteStartObject(scopeUri);
                    foreach (var (key, value) in entries)
                    {
                        writer.WriteString(key, value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteStartArray("links");
            writer.WriteStringValue(SdkDirectory);
            writer.WriteEndArray();
            writer.WriteNumber("minimumDependencyAge", 0);
            writer.WriteEndObject();
        }
        var configFile = _cache.StoreConfig(stream.ToArray());
        _configFile = configFile;
        return configFile;
    }

    public string SdkUrl => $"{SdkDirectory}/mod.ts";
    public string HostUrl => new Uri(Path.Combine(ModuleDirectory, "maieutics-plugin-host/mod.ts")).AbsoluteUri;
    public string WorkerEntryUrl => new Uri(Path.Combine(ModuleDirectory, "maieutics-plugin-host/worker_entry.ts")).AbsoluteUri;
    public string ModuleDirectory => _cache.Root;
    /// <summary>Materialized embedded built-in plugin packages; each child directory carries
    /// its own maieutics.json and is registered under the reserved <c>builtin:</c> id namespace.</summary>
    public string BuiltinPluginsDirectory => Path.Combine(ModuleDirectory, "maieutics-builtin-plugins");
    public string ConfigFile => _configFile ?? throw new InvalidOperationException("Plugin imports have not been resolved.");
    private string? _configFile;
    private string SdkDirectory => new Uri(Path.Combine(ModuleDirectory, "maieutics-plugin-sdk")).AbsoluteUri;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PluginHostConfigFile))]
[JsonSerializable(typeof(PluginHostConfigPlugin))]
[JsonSerializable(typeof(PluginHostConfigWorker))]
[JsonSerializable(typeof(PluginHostConfigPermissions))]
[JsonSerializable(typeof(PluginHostConfigStorage))]
[JsonSerializable(typeof(PluginHostConfigTrigger))]
[JsonSerializable(typeof(PluginReloadPayload))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class PluginHostJsonContext : JsonSerializerContext;

internal sealed record PluginHostConfigFile(
    IReadOnlyList<PluginHostConfigPlugin> Plugins,
    string? StorageDataRoot = null,
    int? IdleGraceMs = null);

internal sealed record PluginHostConfigPlugin(
    string Id,
    string RootDir,
    IReadOnlyList<PluginHostConfigWorker> Workers,
    PluginHostConfigPermissions Permissions,
    IReadOnlyList<string> Dependencies,
    PluginHostConfigStorage? Storage = null,
    IReadOnlyList<PluginHostConfigTrigger>? Triggers = null);

internal sealed record PluginHostConfigWorker(string ExportName, string EntryUrl, string Specifier);

/// <summary>The kernel-assisted persistent-storage directory for one plugin (ADR 0022): the
/// authoritative store lives in the Deno host process and persists here. The kernel derives the
/// path; the host never does.</summary>
internal sealed record PluginHostConfigStorage(string DataDir);

internal sealed record PluginHostConfigPermissions(
    JsonElement Env,
    JsonElement Net,
    JsonElement Read,
    JsonElement Write,
    JsonElement Run,
    JsonElement Ffi,
    JsonElement Sys,
    JsonElement Import);

/// <summary>Payload for the in-process <c>plugin.reload</c> bus message: the target worker plus the
/// plugin's full replacement config (permissions, workers, dependencies) so the host can rebuild
/// the worker with the new grants. <see cref="Plugin"/> is null for a pure source-change reload
/// (same config, new module text). <see cref="Stop"/> selects the revocation form (ADR 0037):
/// the worker and its transitive dependents close without restarting and leave the host set, and a
/// replacement for a worker the host does not know creates and starts it (upsert — the approval
/// activation path).</summary>
internal sealed record PluginReloadPayload(
    string PluginId,
    string ExportName,
    PluginHostConfigPlugin? Plugin,
    bool Stop = false);
