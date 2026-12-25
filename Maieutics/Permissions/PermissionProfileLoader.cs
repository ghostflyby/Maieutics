using System.Text.Json;

namespace Maieutics.Permissions;

/// <summary>Loads a workspace <c>permissions.json</c> profile into a <see cref="PermissionLayer"/>.
/// The format is aligned with Deno's config-permissions object shape (ADR 0018 decision 3):
/// per-kind <c>{"allow":[...],"deny":[...]}</c> inside named sets, with the <c>default</c> set
/// applied unless another is selected. Relative paths are resolved against the profile file's
/// directory, matching Deno's config semantics. A missing file yields an empty layer; an invalid
/// file throws a typed <see cref="PermissionException"/> (the caller keeps last-known-good).</summary>
internal static class PermissionProfileLoader
{
    /// <summary>Loads the profile at <paramref name="path"/> and converts the selected set into a
    /// <see cref="PermissionLayer"/>. Returns an empty layer when the file does not exist.</summary>
    internal static PermissionLayer Load(string path, string? selectedSet = null, string? baseDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) return new PermissionLayer();

        PermissionProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize(
                File.ReadAllBytes(path),
                PermissionJsonContext.Default.PermissionProfile);
        }
        catch (JsonException exception)
        {
            throw new PermissionException(
                "permission_profile_invalid",
                $"The permissions profile '{path}' is not valid JSON: {exception.Message}");
        }

        if (profile is null)
            throw new PermissionException(
                "permission_profile_invalid",
                $"The permissions profile '{path}' is empty.");

        var setName = selectedSet ?? profile.DefaultSet;
        if (string.IsNullOrWhiteSpace(setName))
            throw new PermissionException(
                "permission_profile_invalid",
                $"The permissions profile '{path}' does not declare a default set.");

        if (profile.Sets is null || !profile.Sets.TryGetValue(setName, out var set))
            throw new PermissionException(
                "permission_profile_invalid",
                $"The permissions profile '{path}' does not declare the set '{setName}'.");

        return ToLayer(set, baseDirectory ?? Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty);
    }

    private static PermissionLayer ToLayer(PermissionProfileSet set, string baseDirectory)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        AddKind(kinds, PermissionKind.Read, set.Read, baseDirectory);
        AddKind(kinds, PermissionKind.Write, set.Write, baseDirectory);
        AddKind(kinds, PermissionKind.Net, set.Net, baseDirectory);
        AddKind(kinds, PermissionKind.Env, set.Env, baseDirectory);
        AddKind(kinds, PermissionKind.Run, set.Run, baseDirectory);
        AddKind(kinds, PermissionKind.Ffi, set.Ffi, baseDirectory);
        AddKind(kinds, PermissionKind.Sys, set.Sys, baseDirectory);
        AddKind(kinds, PermissionKind.Import, set.Import, baseDirectory);
        AddKind(kinds, PermissionKind.Instructions, set.Instructions, baseDirectory);
        return new PermissionLayer { Kinds = kinds };
    }

    private static void AddKind(
        Dictionary<PermissionKind, PermissionKindRules> kinds,
        PermissionKind kind,
        PermissionProfileKindRules? rules,
        string baseDirectory)
    {
        if (rules is null) return;

        // Path kinds (read, write, ffi) resolve relative values against the profile directory;
        // env, run, net, sys, and import values are names or host patterns, never paths (ADR 0018 §4).
        var resolvePaths = PermissionKinds.IsFilePathKind(kind);
        var allowAll = rules.Allow is { Length: 1 } && IsAllowAll(rules.Allow[0]);
        var denyAll = rules.Deny is { Length: 1 } && IsAllowAll(rules.Deny[0]);
        RejectStrayWildcards(kind, rules.Allow, allowAll);
        RejectStrayWildcards(kind, rules.Deny, denyAll);
        kinds[kind] = new PermissionKindRules
        {
            // The sole "*" (or empty) entry is consumed by its flag; the lists carry only real
            // patterns so the store never sees a stray "*" as a list entry.
            AllowAll = allowAll,
            DenyAll = denyAll,
            Allow = allowAll ? [] : ResolveValues(rules.Allow, baseDirectory, resolvePaths),
            Deny = denyAll ? [] : ResolveValues(rules.Deny, baseDirectory, resolvePaths)
        };
    }

    /// <summary>A <c>*</c> listed among other entries is rejected at load time: the path kinds
    /// would otherwise mangle it into a silent junk pattern during path resolution, and no kind
    /// gives it list-entry meaning — <c>*</c> is only the sole-entry allow-all spelling.</summary>
    private static void RejectStrayWildcards(PermissionKind kind, string[]? values, bool flagSet)
    {
        if (flagSet || values is not { Length: > 1 } || !values.Contains("*"))
            return;

        throw new PermissionException(
            "permission_profile_invalid",
            $"The '{PermissionKinds.GetName(kind)}' rules list '*' among other entries; " +
            "'*' is only valid as the sole entry.");
    }

    private static IReadOnlyList<string> ResolveValues(string[]? values, string baseDirectory, bool resolvePaths)
    {
        return resolvePaths ? ResolvePaths(values, baseDirectory) : Literal(values);
    }

    private static IReadOnlyList<string> Literal(string[]? values)
    {
        return values is null || values.Length == 0 ? [] : values.Where(static value => value.Length > 0).ToArray();
    }

    private static bool IsAllowAll(string value)
    {
        return value.Length == 0 || value == "*";
    }

    private static IReadOnlyList<string> ResolvePaths(string[]? values, string baseDirectory)
    {
        if (values is null || values.Length == 0) return [];

        return values
            .Where(static value => value.Length > 0)
            .Select(value =>
                // Variable-prefixed patterns (such as ${var.workspace}/...) are expanded later
                // against the owning scope's VariableTable and must not be resolved as relative
                // paths against the profile file's directory.
                value.StartsWith("${", StringComparison.Ordinal)
                    ? value
                    : Path.IsPathRooted(value)
                        ? Path.GetFullPath(value)
                        : Path.GetFullPath(value, baseDirectory))
            .ToArray();
    }
}
