namespace Maieutics.Permissions;

/// <summary>Exposes the workspace permission preset accepted by the active configuration
/// generation. The runtime binds <c>Maieutics:Permissions:Preset</c>, validates it while building
/// each candidate (an invalid value rejects the reload and keeps the last-known-good snapshot),
/// and this source reads the accepted value on every access so the next acquisition observes a
/// reload instead of a composition-time snapshot. An absent value selects
/// <see cref="PermissionPreset.WorkspaceWrite"/>.</summary>
internal sealed class PermissionPresetSource(IPermissionLayerSource layers)
{
    internal PermissionPreset Current => layers.Preset;
}
