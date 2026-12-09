using Microsoft.Extensions.Configuration;

namespace Maieutics.Permissions;

/// <summary>Reads the active workspace permission preset from
/// <c>Maieutics:Permissions:Preset</c> on every access, so a configuration reload is observed by
/// the next acquisition instead of being frozen at composition. An absent value selects
/// <see cref="PermissionPreset.WorkspaceWrite"/>; an invalid value fails with the typed
/// <see cref="PermissionException"/> from <see cref="PermissionPresets.Parse"/>.</summary>
internal sealed class PermissionPresetSource(IConfiguration configuration)
{
    internal const string ConfigurationKey = $"{MaieuticsOptions.SectionName}:Permissions:Preset";

    internal PermissionPreset Current => PermissionPresets.Parse(configuration[ConfigurationKey]);
}
