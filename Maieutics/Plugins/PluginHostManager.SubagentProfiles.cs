using Maieutics.Plugins.Contributions;

namespace Maieutics.Plugins;

/// <summary>One active declarative profile contributed by a plugin manifest.</summary>
internal sealed record PluginSubagentProfile(
    string PluginId,
    bool IsBuiltIn,
    SubagentProfileDeclaration Declaration);

internal sealed partial class PluginHostManager
{
    /// <summary>The currently active approved declarative subagent profiles, ordered by
    /// plugin id and manifest order.</summary>
    internal IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfiles() =>
        ForWorkspace(null).SnapshotSubagentProfiles();

    private IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfilesCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        lock (_lifecycleGate)
            if (_externallyStopped || _stopping is not null) return [];
        lock (_gate)
        {
            return _contributions.ActiveDescriptors
                .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot))
                .OrderBy(static descriptor => descriptor.Id, StringComparer.Ordinal)
                .SelectMany(descriptor => descriptor.Extensions
                    .Where(static entry => entry.Kind == SubagentProfileContributionKind.ExtensionKind)
                    .Select(entry => new PluginSubagentProfile(
                        descriptor.Id,
                        descriptor.IsBuiltIn,
                        SubagentProfileContributionKind.Parse(entry.Data))))
                .ToArray();
        }
    }
}
