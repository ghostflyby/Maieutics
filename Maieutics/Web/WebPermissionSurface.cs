using Maieutics.Agent;
using Maieutics.Permissions;

namespace Maieutics.Web;

/// <summary>
///     Judges one web fetch target against the session's composed <c>net</c> policy. The tool is
///     local network egress, so it fails closed: an empty policy grants nothing, and only
///     <c>AllowAll</c> or an explicit host allowlist admits a target. Denials always win over
///     either grant, and an allowlist narrows the tool to the hosts it names. The match is
///     host-exact (plus an optional port), deliberately stricter than the Deno prefix spelling:
///     granting <c>example.com</c> must not admit <c>example.com.evil</c>.
/// </summary>
internal static class WebPermissionSurface
{
    /// <summary>Builds the consumer baseline for the web fetch tool. Full-Access contributes
    /// its documented network grant; the tighter presets contribute none, so the tool fails
    /// closed unless configuration or a session override explicitly allows the host.</summary>
    internal static PermissionLayer Baseline(PermissionPreset preset)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        if (PermissionPresets.NetGrant(preset) is { } net) kinds[PermissionKind.Net] = net;
        return kinds.Count == 0
            ? PermissionLayer.Empty
            : new PermissionLayer { Kinds = kinds };
    }

    internal static void Enforce(EffectivePolicy policy, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(uri);
        if (IsAllowed(policy, uri)) return;
        throw new AgentToolException(
            "web_fetch_forbidden",
            $"The session's net permission policy does not allow the host '{uri.DnsSafeHost}'.");
    }

    internal static bool IsAllowed(EffectivePolicy policy, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(uri);
        var rules = policy.For(PermissionKind.Net);
        if (rules.DenyAll) return false;

        var host = uri.DnsSafeHost.Trim('[', ']');
        var port = uri.IsDefaultPort ? DefaultPort(uri) : uri.Port;
        if (rules.Deny.Any(pattern => Matches(pattern, host, port))) return false;
        if (rules.AllowAll) return true;
        return rules.Allow.Any(pattern => Matches(pattern, host, port));
    }

    private static int DefaultPort(Uri uri) => uri.Scheme == "https" ? 443 : 80;

    private static bool Matches(string pattern, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        var candidate = pattern.Trim();
        if (candidate.StartsWith("unix:", StringComparison.OrdinalIgnoreCase)) return false;

        string patternHost;
        int? patternPort = null;
        if (candidate.StartsWith('['))
        {
            var closing = candidate.IndexOf(']');
            if (closing < 0) return false;
            patternHost = candidate[1..closing];
            var remainder = candidate[(closing + 1)..];
            if (remainder.StartsWith(':') && int.TryParse(remainder[1..], out var bracketedPort))
                patternPort = bracketedPort;
        }
        else
        {
            var colon = candidate.LastIndexOf(':');
            if (colon > 0 && candidate.Count(static value => value == ':') == 1 &&
                int.TryParse(candidate[(colon + 1)..], out var declaredPort))
            {
                patternHost = candidate[..colon];
                patternPort = declaredPort;
            }
            else patternHost = candidate;
        }

        if (!patternHost.Equals(host, StringComparison.OrdinalIgnoreCase)) return false;
        return patternPort is null || patternPort == port;
    }
}
