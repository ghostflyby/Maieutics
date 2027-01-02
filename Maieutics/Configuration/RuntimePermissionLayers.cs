using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Configuration;

/// <summary>Exposes the configuration-owned permission layers and preset alongside the
/// process-local preset override, reading directly from pure configuration.</summary>
internal sealed class RuntimePermissionLayers(
    IMaieuticsRuntimeConfiguration configuration,
    PermissionOverrideRegistry overrides,
    SessionWorkspaceRouter workspaces,
    WorkspacePermissionProfileStore workspaceProfiles,
    Func<Plugins.PluginHostManager>? plugins = null) : IPermissionLayerSource
{
    private readonly Lock _gate = new();
    private PermissionPreset? _presetOverride;

    internal PermissionPreset ConfiguredPreset => configuration.ConfiguredPermissionPreset;

    internal PermissionPreset? PresetOverride
    {
        get
        {
            lock (_gate)
            {
                return _presetOverride;
            }
        }
    }

    internal void SetPresetOverride(PermissionPreset? preset)
    {
        lock (_gate)
        {
            _presetOverride = preset;
        }
    }

    PermissionLayer? IPermissionLayerSource.AppDefaults => configuration.AppPermissionsDefaults;

    IReadOnlyList<PermissionLayer> IPermissionLayerSource.GetPluginProfiles(AgentSessionId? sessionId, string? workspaceRoot)
    {
        if (plugins is null) return [];
        if (workspaceRoot is null && sessionId is { } id) workspaceRoot = workspaces.TryResolveValidatedWorkspaceRoot(id);
        return workspaceRoot is null ? [] : plugins().ForWorkspace(workspaceRoot).SnapshotPermissionProfiles();
    }

    PermissionLayer? IPermissionLayerSource.GetWorkspaceProfileForRoot(string root) => workspaceProfiles.GetProfile(root);

    PermissionLayer? IPermissionLayerSource.WorkspaceProfile => configuration.WorkspacePermissionsProfile;

    PermissionLayer? IPermissionLayerSource.GetWorkspaceProfile(AgentSessionId? sessionId)
    {
        var workspaceRoot = sessionId is { } addressed
            ? workspaces.TryResolveValidatedWorkspaceRoot(addressed)
            : workspaces.TryResolve(null)?.RootPath;
        return workspaceRoot is not null
            ? workspaceProfiles.GetProfile(workspaceRoot)
            : null;
    }

    PermissionPreset IPermissionLayerSource.Preset
    {
        get
        {
            lock (_gate)
            {
                return _presetOverride ?? configuration.ConfiguredPermissionPreset;
            }
        }
    }

    PermissionLayer? IPermissionLayerSource.GetSessionOverride(AgentSessionId sessionId)
    {
        return overrides.TryGet(sessionId);
    }
}
