namespace Maieutics.Permissions;

/// <summary>Computes the effective permission for a scope by overlaying layers in order.
/// Semantics: denials always win over grants; within one kind, later allowlists and deny lists are
/// appended to earlier ones and <c>AllowAll</c>/<c>DenyAll</c> are preserved. Patterns with
/// variable tokens are expanded at build time against the scope's <see cref="VariableTable"/> so a
/// layer typo fails loudly before any launch instead of silently widening a grant. A pattern that
/// is empty, expands to empty, expands to <c>*</c>, or contains a comma also fails the build: the
/// first would match everything, the second two are the allow-all flag's spelling and the Deno
/// flag grammar's list separator, neither of which is expressible as a list entry.</summary>
internal static class PermissionLayerStore
{
    /// <summary>Builds the effective policy from <paramref name="layers"/> (already ordered from
    /// most general to most specific). All patterns in all layers are expanded against the
    /// variable table here; a malformed or unresolvable token throws <see cref="PermissionException"/>.
    /// A pattern that is empty (or expands to empty) also fails the build: an empty path prefix
    /// would silently match everything, so the gap must be surfaced before any launch.</summary>
    internal static EffectivePolicy Build(
        IReadOnlyList<PermissionLayer> layers,
        VariableTable variables,
        PermissionScope scope = PermissionScope.Workspace,
        PermissionPreset preset = PermissionPreset.WorkspaceWrite)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(variables);

        var merged = new Dictionary<PermissionKind, PermissionKindRules>();
        var contributions = new List<PermissionLayer>();
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var parent in layers)
        {
            if (parent is null) throw new ArgumentException("A permission layer cannot be null.", nameof(layers));
            foreach (var layer in parent.Fragments.Count == 0 ? [parent] : parent.Fragments)
            {
                if (!layer.Applies || (layer.Scopes & scope) == 0) continue;
                var resolved = new Dictionary<PermissionKind, PermissionKindRules>();
                foreach (var (kind, rules) in layer.Kinds)
                {
                    ArgumentNullException.ThrowIfNull(rules);
                    var next = Resolve(kind, rules, variables, parent.PluginProfile, layer.PlatformSpecific, preset);
                    if (parent.PluginProfile is not null &&
                        next is { AllowAll: false, DenyAll: false, Allow.Count: 0, Deny.Count: 0 }) continue;
                    resolved[kind] = next;
                    var current = merged.GetValueOrDefault(kind, PermissionKindRules.Empty);
                    merged[kind] = new PermissionKindRules
                    {
                        AllowAll = current.AllowAll || next.AllowAll,
                        DenyAll = current.DenyAll || next.DenyAll,
                        Allow = [.. current.Allow, .. next.Allow],
                        Deny = [.. current.Deny, .. next.Deny]
                    };
                }
                if (scope == PermissionScope.Process)
                    foreach (var (name, value) in layer.EnvironmentDefaults) environment[name] = value;
                if (parent.PluginProfile is not null && resolved.Count == 0 &&
                    (scope != PermissionScope.Process || layer.EnvironmentDefaults.Count == 0)) continue;
                contributions.Add(layer with { Source = parent.Source, Kinds = resolved, PluginProfile = parent.PluginProfile });
            }
        }

        return new EffectivePolicy(merged, variables) { Contributions = contributions, EnvironmentDefaults = environment };
    }

    private static PermissionKindRules Resolve(
        PermissionKind kind,
        PermissionKindRules next,
        VariableTable variables,
        string? plugin,
        bool platformSpecific,
        PermissionPreset preset)
    {
        var suppressAllow = plugin is not null && preset == PermissionPreset.ReadOnly &&
                            kind is PermissionKind.Write or PermissionKind.Net or PermissionKind.UnixSocket
                                or PermissionKind.Ffi or PermissionKind.Instructions;
        return next with
        {
            AllowAll = !suppressAllow && next.AllowAll,
            Allow = suppressAllow ? [] : ExpandList(next.Allow, false),
            Deny = ExpandList(next.Deny, true)
        };

        IReadOnlyList<string> ExpandList(IReadOnlyList<string> patterns, bool deny)
        {
            var result = new List<string>(patterns.Count);
            foreach (var pattern in patterns)
            {
                if (kind == PermissionKind.UnixSocket && pattern == "${var.tempDir}")
                {
                    result.Add(pattern);
                    continue;
                }
                if (variables.IsPassthrough && pattern.Contains("${", StringComparison.Ordinal))
                {
                    result.Add(pattern);
                    continue;
                }
                var interpolated = pattern.Contains("${", StringComparison.Ordinal);
                var optionalAllow = !deny && plugin is not null && (interpolated || platformSpecific);
                string value;
                try { value = Expand(pattern); }
                catch (PermissionException exception) when (plugin is not null && PermissionKinds.IsFilePathKind(kind))
                {
                    if (!deny && exception.Code is "permission_variable_unknown" or "permission_pattern_empty") continue;
                    throw InvalidPath(deny);
                }
                if (value.Any(char.IsControl) &&
                    (PermissionKinds.IsFilePathKind(kind) || kind == PermissionKind.MachLookup))
                    throw InvalidPath(deny);
                if ((plugin is not null && PermissionKinds.IsFilePathKind(kind)) || kind == PermissionKind.UnixSocket)
                {
                    if (!Path.IsPathFullyQualified(value) || value.Split('/', '\\').Contains("..") ||
                        value.StartsWith("//", StringComparison.Ordinal) || value.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        if (optionalAllow && PermissionKinds.IsFilePathKind(kind)) continue;
                        throw InvalidPath(deny);
                    }
                    value = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                    if (Path.GetPathRoot(value) == value)
                    {
                        if (optionalAllow && PermissionKinds.IsFilePathKind(kind)) continue;
                        throw InvalidPath(deny);
                    }
                    if (!deny && plugin is not null && kind is PermissionKind.Read or PermissionKind.Write)
                    {
                        var isLink = PermissionProfileLoader.IsSymbolicLinkPath(value);
                        var exists = !isLink && Path.Exists(value);
                        if (exists)
                        {
                            result.Add(value);
                            continue;
                        }
                        if (optionalAllow) continue;
                        throw InvalidPath(false);
                    }
                    if (!deny && plugin is not null && PermissionKinds.IsFilePathKind(kind) &&
                        PermissionProfileLoader.IsSymbolicLinkPath(value))
                    {
                        if (optionalAllow) continue;
                        throw InvalidPath(false);
                    }
                }
                result.Add(value);
            }
            return result;
        }

        PermissionException InvalidPath(bool deny) => new("permission_profile_invalid",
            plugin is { Length: > 0 }
                ? $"Permission profile '{plugin}' has an invalid {PermissionKinds.GetName(kind)}.{(deny ? "deny" : "allow")} rule."
                : $"Permission rules contain an invalid {PermissionKinds.GetName(kind)}.{(deny ? "deny" : "allow")} rule.");

        string Expand(string pattern)
        {
            var expanded = variables.Expand(pattern);
            if (expanded.Length == 0)
                throw new PermissionException(
                    "permission_pattern_empty",
                    $"The permission pattern '{pattern}' expands to an empty value; " +
                    "an empty pattern would match everything and is rejected.");
            // The flag-grammar rejections (a stray '*', a comma inside a pattern) exist only
            // because the renderer joins a Deno kind's list into one comma-separated flag. The
            // kernel-internal instructions domain never renders, and its derived deny overlay
            // carries real workspace file names — a file literally named '*' or 'a,b' must not
            // fail the build.
            if (PermissionKinds.IsDenoKind(kind))
            {
                if (expanded == "*")
                    throw new PermissionException(
                        "permission_pattern_invalid",
                        $"The permission pattern '{pattern}' expands to '*'; allow-all and deny-all " +
                        "are expressed by their dedicated flags, never as a list entry.");
                if (expanded.Contains(','))
                    throw new PermissionException(
                        "permission_pattern_invalid",
                        $"The permission pattern '{pattern}' expands to a value containing a comma; " +
                        "Deno renders a kind's list as one comma-separated flag, so such a pattern " +
                        "cannot be expressed and is rejected.");
            }

            return expanded;
        }
    }
}
