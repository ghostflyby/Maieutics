using Maieutics.Execution;

namespace Maieutics.Plugins;

/// <summary>
///     Structured identity of a discovered plugin separating discovery scope, raw manifest id,
///     and owning workspace root. String encoding (<c>workspace:&lt;hash8&gt;/&lt;rawId&gt;</c>)
///     is confined to the <see cref="WireId" /> serialization boundary.
/// </summary>
internal readonly record struct PluginKey(
    PluginScope Scope,
    string RawId,
    string? WorkspaceRoot = null)
{
    internal string WireId => Scope == PluginScope.Workspace && WorkspaceRoot is { Length: > 0 }
        ? $"workspace:{WorkspacePaths.HashKey(WorkspaceRoot)[..8]}/{RawId}"
        : RawId;

    internal bool IsVisibleToWorkspace(string? workspaceRoot) =>
        IsScopeVisibleToWorkspace(Scope, WorkspaceRoot, workspaceRoot);

    internal static bool IsScopeVisibleToWorkspace(
        PluginScope scope,
        string? ownerWorkspaceRoot,
        string? workspaceRoot)
    {
        if (scope != PluginScope.Workspace) return true;
        return !string.IsNullOrWhiteSpace(workspaceRoot) &&
               ownerWorkspaceRoot is { Length: > 0 } &&
               WorkspacePaths.Equals(ownerWorkspaceRoot, workspaceRoot);
    }

    internal static PluginKey ForWorkspace(string workspaceRoot, string rawId) =>
        new(PluginScope.Workspace, rawId, WorkspacePaths.Normalize(workspaceRoot));

    internal PluginKey WithReloadedRawId(string rawId) =>
        Scope == PluginScope.Workspace && WorkspaceRoot is { Length: > 0 }
            ? new(PluginScope.Workspace, rawId, WorkspaceRoot)
            : new(Scope, rawId, null);
}
