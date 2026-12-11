namespace Maieutics.Permissions;

/// <summary>The workspace access tier selected by <c>Maieutics:Permissions:Preset</c>. The preset
/// switches the workspace plane of the model tools, the Deno REPL broker baseline, and the
/// process sandbox: the workspace root and every mounted <c>projects/&lt;name&gt;</c> target stay
/// readable under every tier, while writes are granted only outside
/// <see cref="ReadOnly"/>. Explicit configuration and session rules still layer on top of the
/// preset, and denials always win.</summary>
internal enum PermissionPreset
{
    ReadOnly,
    WorkspaceWrite,
    FullAccess
}

/// <summary>The canonical preset spellings accepted by configuration: case-insensitive
/// <c>read-only</c>, <c>workspace-write</c>, and <c>full-access</c>. An unrecognized spelling is
/// rejected with a typed <see cref="PermissionException"/> rather than silently selecting a
/// tier, so a typo can never widen workspace writes.</summary>
internal static class PermissionPresets
{
    internal const string DefaultName = "workspace-write";

    /// <summary>Returns the canonical configuration spelling of <paramref name="preset"/>.</summary>
    internal static string GetName(PermissionPreset preset)
    {
        return preset switch
        {
            PermissionPreset.ReadOnly => "read-only",
            PermissionPreset.WorkspaceWrite => DefaultName,
            PermissionPreset.FullAccess => "full-access",
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unknown permission preset.")
        };
    }

    /// <summary>Parses a canonical preset spelling case-insensitively. Null or a non-matching
    /// value yields false; surrounding whitespace is tolerated.</summary>
    internal static bool TryParse(string? value, out PermissionPreset preset)
    {
        if (value is not null)
        {
            var candidate = value.Trim();
            foreach (var kind in Enum.GetValues<PermissionPreset>())
            {
                if (!string.Equals(GetName(kind), candidate, StringComparison.OrdinalIgnoreCase)) continue;
                preset = kind;
                return true;
            }
        }

        preset = default;
        return false;
    }

    /// <summary>Resolves the configured preset; an absent value selects
    /// <see cref="PermissionPreset.WorkspaceWrite"/>. Any other unparseable value throws a typed
    /// <see cref="PermissionException"/> with code <c>permission_preset_invalid</c>.</summary>
    internal static PermissionPreset Parse(string? value)
    {
        if (value is null) return PermissionPreset.WorkspaceWrite;
        if (TryParse(value, out var preset)) return preset;

        throw new PermissionException(
            "permission_preset_invalid",
            $"The permission preset '{value}' is not recognized; use read-only, workspace-write, or full-access.");
    }

    /// <summary>The network rule a model-tool baseline contributes for one preset.
    /// <see cref="PermissionPreset.FullAccess"/> documents network as allowed, so its baseline
    /// explicitly grants every host; the tighter presets leave network to explicit
    /// configuration and therefore contribute nothing.</summary>
    internal static PermissionKindRules? NetGrant(PermissionPreset preset) =>
        preset == PermissionPreset.FullAccess ? new() { AllowAll = true } : null;
}
