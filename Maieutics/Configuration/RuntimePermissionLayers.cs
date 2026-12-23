using Maieutics.Agent;
using Maieutics.Permissions;

namespace Maieutics.Configuration;

/// <summary>Holds the configuration-owned permission layers and preset for the active
/// snapshot, published by the configuration runtime after each accepted reload.</summary>
internal sealed class RuntimePermissionLayers(PermissionOverrideRegistry? overrides = null) : IPermissionLayerSource
{
    private readonly Lock _gate = new();
    private PermissionLayer? _appDefaults;
    private PermissionLayer? _workspaceProfile;
    private PermissionPreset _preset = PermissionPreset.WorkspaceWrite;
    private PermissionPreset? _presetOverride;

    internal PermissionPreset ConfiguredPreset
    {
        get
        {
            lock (_gate)
            {
                return _preset;
            }
        }
    }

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

    internal void Publish(
        PermissionLayer? appDefaults,
        PermissionLayer? workspaceProfile,
        PermissionPreset preset)
    {
        lock (_gate)
        {
            _appDefaults = appDefaults;
            _workspaceProfile = workspaceProfile;
            _preset = preset;
        }
    }

    internal void SetPresetOverride(PermissionPreset? preset)
    {
        lock (_gate)
        {
            _presetOverride = preset;
        }
    }

    PermissionLayer? IPermissionLayerSource.AppDefaults
    {
        get
        {
            lock (_gate)
            {
                return _appDefaults;
            }
        }
    }

    PermissionLayer? IPermissionLayerSource.WorkspaceProfile
    {
        get
        {
            lock (_gate)
            {
                return _workspaceProfile;
            }
        }
    }

    PermissionPreset IPermissionLayerSource.Preset
    {
        get
        {
            lock (_gate)
            {
                return _presetOverride ?? _preset;
            }
        }
    }

    PermissionLayer? IPermissionLayerSource.GetSessionOverride(AgentSessionId sessionId)
    {
        return overrides?.TryGet(sessionId);
    }
}
