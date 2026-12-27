using Maieutics.Configuration;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging;

namespace Maieutics.Execution;

/// <summary>One resolved subagent role preset with its precedence source and enablement.</summary>
internal sealed record SubagentProfileDefinition(
    string Name,
    string Description,
    string Instructions,
    IReadOnlyList<string>? Tools,
    IReadOnlyList<string>? ExcludeTools,
    TimeSpan? MaxTurnDuration,
    int? MaxDepth,
    string Source,
    bool IsBuiltIn,
    bool Enabled);

/// <summary>One configuration override loaded from a runtime snapshot.</summary>
internal sealed record SubagentProfileOverride(
    string Name,
    bool? Enabled,
    string? Description,
    string? Instructions,
    IReadOnlyList<string>? Tools,
    IReadOnlyList<string>? ExcludeTools,
    int? MaxTurnDurationSeconds,
    int? MaxDepth);

/// <summary>Resolves plugin-declared subagent profiles against configuration overrides with
/// deterministic precedence: configuration &gt; built-in plugin &gt; external plugin ID.</summary>
internal sealed class SubagentProfileRegistry
{
    private readonly Func<PluginHostManager?> _pluginsAccessor;
    private readonly Func<IMaieuticsRuntimeConfiguration?>? _runtimeAccessor;
    private readonly ILogger<SubagentProfileRegistry>? _logger;

    public SubagentProfileRegistry(
        PluginHostManager plugins,
        IMaieuticsRuntimeConfiguration runtime,
        ILogger<SubagentProfileRegistry> logger)
        : this(() => plugins, () => runtime, logger)
    {
    }

    internal SubagentProfileRegistry(
        Func<PluginHostManager?> pluginsAccessor,
        Func<IMaieuticsRuntimeConfiguration?>? runtimeAccessor = null,
        ILogger<SubagentProfileRegistry>? logger = null)
    {
        _pluginsAccessor = pluginsAccessor;
        _runtimeAccessor = runtimeAccessor;
        _logger = logger;
    }

    internal SubagentProfileDefinition? Resolve(string name, string? workspaceRoot = null)
    {
        foreach (var profile in Snapshot(workspaceRoot))
            if (profile.Enabled && string.Equals(profile.Name, name, StringComparison.Ordinal))
                return profile;
        return null;
    }

    internal IReadOnlyList<SubagentProfileDefinition> Snapshot(string? workspaceRoot = null)
    {
        var declared = new Dictionary<string, PluginSubagentProfile>(StringComparer.Ordinal);
        foreach (var profile in _pluginsAccessor()?.ForWorkspace(workspaceRoot).SnapshotSubagentProfiles() ?? [])
        {
            if (declared.TryGetValue(profile.Declaration.Name, out var existing) &&
                (!profile.IsBuiltIn || existing.IsBuiltIn) &&
                (!profile.IsBuiltIn && existing.IsBuiltIn ||
                 string.CompareOrdinal(profile.PluginId, existing.PluginId) >= 0))
            {
                _logger?.LogWarning(
                    "Subagent profile '{Name}' from plugin '{PluginId}' is shadowed by '{ExistingPluginId}'.",
                    profile.Declaration.Name, profile.PluginId, existing.PluginId);
                continue;
            }

            declared[profile.Declaration.Name] = profile;
        }

        var workspaceSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in _pluginsAccessor()?.ForWorkspace(workspaceRoot).SnapshotWorkspaceSubagentProfiles() ?? [])
        {
            var name = profile.Declaration.Name;
            if (!workspaceSeen.Add(name))
            {
                _logger?.LogWarning(
                    "Workspace subagent profile '{Name}' from '{Source}' is shadowed by a higher-precedence workspace asset.",
                    name, profile.PluginId);
                continue;
            }

            if (declared.TryGetValue(name, out var existing))
            {
                _logger?.LogWarning(
                    "Subagent profile '{Name}' from plugin '{PluginId}' is shadowed by workspace asset '{Source}'.",
                    name, existing.PluginId, profile.PluginId);
            }

            declared[name] = profile;
        }

        var overrides = new Dictionary<string, SubagentProfileOverride>(StringComparer.Ordinal);
        foreach (var profile in _runtimeAccessor?.Invoke()?.SnapshotSubagentProfileOverrides() ?? [])
            overrides[profile.Name] = profile;

        var result = new List<SubagentProfileDefinition>();
        foreach (var (name, pluginProfile) in declared)
        {
            overrides.Remove(name, out var config);
            var declaration = pluginProfile.Declaration;
            var enabled = config?.Enabled ?? true;
            var description = config?.Description ?? declaration.Description;
            var instructions = config?.Instructions ?? declaration.Instructions;
            var tools = config?.Tools ?? declaration.Tools;
            var excludeTools = config?.ExcludeTools ?? declaration.ExcludeTools;
            var maxTurn = config?.MaxTurnDurationSeconds ?? declaration.MaxTurnDurationSeconds;
            var maxDepth = config?.MaxDepth ?? declaration.MaxDepth;
            result.Add(new SubagentProfileDefinition(
                name, description, instructions, tools, excludeTools,
                maxTurn is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                maxDepth, pluginProfile.PluginId, pluginProfile.IsBuiltIn, enabled));
        }

        foreach (var (name, config) in overrides)
        {
            if (config.Description is not { } description || config.Instructions is not { } instructions)
            {
                _logger?.LogWarning(
                    "Subagent profile override '{Name}' has no matching plugin profile and no description/instructions.",
                    name);
                continue;
            }

            result.Add(new SubagentProfileDefinition(
                name, description, instructions, config.Tools, config.ExcludeTools,
                config.MaxTurnDurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                config.MaxDepth, "maieutics.json", IsBuiltIn: false, config.Enabled ?? true));
        }

        return result
            .OrderBy(static profile => profile.Name, StringComparer.Ordinal)
            .ToArray();
    }
}
