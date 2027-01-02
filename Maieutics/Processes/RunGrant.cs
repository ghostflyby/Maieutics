using Maieutics.Permissions;

namespace Maieutics.Processes;

/// <summary>The executable gate for kernel-owned process starts. Explicit deny rules take
/// precedence over grants. An explicit allowlist restricts the requested executable, while
/// an absent allowlist permits it subject to the denials. The sandbox and any required
/// approval are decided separately. Native Deno permission requests use the broker.</summary>
internal static class RunGrant
{
    /// <summary>Whether the effective policy permits starting <paramref name="command"/>. Deny
    /// rules are judged through the shared kind matcher, so the gate and the broker resolve the
    /// same pattern identically.</summary>
    internal static bool Allows(EffectivePolicy policy, string command)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        var run = policy.For(PermissionKind.Run);
        if (run.DenyAll)
            return false;
        if (PermissionMatching.MatchesAny(PermissionKind.Run, run.Deny, command))
            return false;
        if (policy.Contributions.Count == 0)
            return run.AllowAll || run.Allow.Count == 0 || PermissionMatching.MatchesAny(PermissionKind.Run, run.Allow, command);

        return !HasRestrictedAllowlist(policy) || PermissionMatching.MatchesAny(PermissionKind.Run, run.Allow, command);
    }

    /// <summary>Whether a non-plugin layer restricts process execution to an explicit allowlist
    /// (without a non-plugin <c>AllowAll</c>).</summary>
    internal static bool HasRestrictedAllowlist(EffectivePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Contributions.Count == 0)
        {
            var run = policy.For(PermissionKind.Run);
            return run.Allow.Count > 0 && !run.AllowAll;
        }

        var nonPluginAllowAll = false;
        var nonPluginRestricted = false;
        foreach (var layer in policy.Contributions)
        {
            if (layer.PluginProfile is not null) continue;
            if (!layer.Kinds.TryGetValue(PermissionKind.Run, out var layerRules)) continue;
            if (layerRules.AllowAll) nonPluginAllowAll = true;
            else if (layerRules.Allow.Count > 0) nonPluginRestricted = true;
        }

        return nonPluginRestricted && !nonPluginAllowAll;
    }
}
