using Maieutics.Permissions;

namespace Maieutics.Processes;

/// <summary>Builds the allowlisted environment for a general (terminal or MCP) child from the
/// effective policy's <c>env</c> grants. The default policy yields exactly the previous
/// <see cref="Capture(EffectivePolicy)"/> allowlist, so existing terminal behavior is unchanged; when a layer
/// restricts <c>env</c>, only the granted names are carried. Provider credentials never cross into
/// a shell child (AGENTS.md invariant 23: kinds a process sandbox cannot express are enforced by
/// their owning layer — env is enforced here at spawn time).</summary>
internal static class ProcessEnvironment
{
    internal const string TermName = "xterm-256color";

    private static readonly string[] DefaultAllowedEnvironmentNames =
    [
        "PATH",
        "HOME",
        "USERPROFILE",
        "HOMEDRIVE",
        "HOMEPATH",
        "LOCALAPPDATA",
        "APPDATA",
        "TMPDIR",
        "TMP",
        "TEMP",
        "LANG",
        "LC_ALL",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "SYSTEMROOT",
        "WINDIR",
        "COMSPEC",
        "PATHEXT",
        "TERM"
    ];

    /// <summary>Captures the child environment from <paramref name="policy"/>: every name granted by
    /// the <c>env</c> kind (when the kind has explicit grants), otherwise the default allowlist.
    /// Denials always win (AGENTS.md invariant 20): names matching an <c>env</c> deny pattern are
    /// removed from the candidate set regardless of the grant that carried them.
    /// <c>TERM</c> is always pinned to the VT terminal name so PTY children render correctly
    /// regardless of the policy.</summary>
    internal static IReadOnlyDictionary<string, string?> Capture(EffectivePolicy policy)
        => Capture(policy, []);

    /// <summary>Captures the child environment from <paramref name="policy"/> with the call
    /// site's declared increment over the shared allowlist. When the policy's <c>env</c> kind
    /// carries an explicit allowlist it is authoritative and the increment is not consulted —
    /// a call site may keep its own delta, but it may never widen the scope's grants. Otherwise
    /// the shared base allowlist plus the declared names are the candidates, and a denial still
    /// removes a candidate however it was declared (AGENTS.md invariant 20).
    /// <c>TERM</c> is always pinned to the VT terminal name so PTY children render correctly
    /// regardless of the policy.</summary>
    internal static IReadOnlyDictionary<string, string?> Capture(
        EffectivePolicy policy,
        IReadOnlyList<string> additionalNames)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var allowed = AllowedNames(policy, additionalNames);
        var result = new Dictionary<string, string?>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in allowed)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value)) result[name] = value;
        }

        result["TERM"] = TermName;
        return result;
    }

    /// <summary>Points policy-admitted temporary-directory variables at the launch-owned
    /// directory for the Unix sandbox launchers and applies policy-admitted toolchain defaults. Values and
    /// names denied by the environment policy are never introduced.</summary>
    internal static IReadOnlyDictionary<string, string?> CaptureSandbox(
        EffectivePolicy policy,
        string temporaryDirectory,
        bool hasTerminal = false)
    {
        var result = new Dictionary<string, string?>(
            Capture(policy),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in AllowedNames(policy, hasTerminal ? ["XDG_STATE_HOME"] : []))
        {
            if (name is "TMPDIR" or "TMP" or "TEMP")
                result[name] = temporaryDirectory;
            else if (hasTerminal && name == "XDG_STATE_HOME")
                result[name] = Path.Combine(temporaryDirectory, "state");
        }

        if (policy.EnvironmentDefaults.Count == 0) return result;

        // Resolve against the captured environment before adding any profile defaults.
        var defaults = new Dictionary<string, string>(result.Comparer);
        var variables = policy.Variables.ForLaunch(temporaryDirectory, result);
        foreach (var (name, template) in policy.EnvironmentDefaults)
        {
            if (!PermissionEnvironment.IsAllowedName(name) || result.ContainsKey(name)) continue;
            string value;
            try { value = variables.Expand(template); }
            catch (PermissionException) { continue; }
            if (!value.Any(char.IsControl)) defaults.TryAdd(name, value);
        }

        foreach (var name in AllowedNames(policy, defaults.Keys.ToArray()))
            if (defaults.TryGetValue(name, out var value)) result.TryAdd(name, value);

        return result;
    }

    private static IReadOnlyList<string> AllowedNames(
        EffectivePolicy policy,
        IReadOnlyList<string> additionalNames)
    {
        var rules = policy.For(PermissionKind.Env);
        if (rules.DenyAll) return [];

        var nonPluginAllowAll = false;
        var nonPluginRestricted = false;
        if (policy.Contributions.Count == 0)
        {
            nonPluginAllowAll = rules.AllowAll;
            nonPluginRestricted = rules.Allow.Count > 0;
        }
        else
        {
            foreach (var layer in policy.Contributions)
            {
                if (layer.PluginProfile is not null) continue;
                if (!layer.Kinds.TryGetValue(PermissionKind.Env, out var layerRules)) continue;
                if (layerRules.AllowAll) nonPluginAllowAll = true;
                else if (layerRules.Allow.Count > 0) nonPluginRestricted = true;
            }
        }
        IReadOnlyList<string> candidates = nonPluginRestricted && !nonPluginAllowAll
            ? rules.Allow
            : rules.Allow.Count > 0
                // Plugin env.allow entries are additive over the default allowlist so a plugin
                // forwarding one toolchain variable never strips PATH/HOME/TMPDIR from terminals.
                ? [.. DefaultAllowedEnvironmentNames, .. additionalNames, .. rules.Allow]
                : [.. DefaultAllowedEnvironmentNames, .. additionalNames];
        // The same prefix semantics the Deno permission resolver applies to env values, so a
        // profile deny cannot be widened or narrowed by a second matcher here.
        return candidates
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(name => !PermissionMatching.MatchesAny(PermissionKind.Env, rules.Deny, name))
            .ToArray();
    }
}
