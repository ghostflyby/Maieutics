using Maieutics.Agent;
using Maieutics.Permissions;

namespace Maieutics.Web;

/// <summary>
///     Judges one web fetch target against the session's composed <c>net</c> policy. Denials
///     always win; an explicit allowlist narrows the tool to the hosts it names. A policy with
///     neither an allowlist nor a denial leaves the tool available, because the web fetch tool
///     is not a child process and the absence of a network rule is not a grant of local access.
///     The match is host-exact (plus an optional port), deliberately stricter than the Deno
///     prefix spelling: granting <c>example.com</c> must not admit <c>example.com.evil</c>.
/// </summary>
internal static class WebPermissionSurface
{
    internal static void Enforce(EffectivePolicy policy, Uri uri, bool denyWhenUnconfigured = false)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(uri);
        if (IsAllowed(policy, uri, denyWhenUnconfigured)) return;
        throw new AgentToolException(
            "web_fetch_forbidden",
            $"The session's net permission policy denies the host '{uri.DnsSafeHost}'.");
    }

    internal static bool IsAllowed(EffectivePolicy policy, Uri uri, bool denyWhenUnconfigured = false)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(uri);
        var rules = policy.For(PermissionKind.Net);
        if (rules.DenyAll) return false;

        var host = uri.DnsSafeHost.Trim('[', ']');
        var port = uri.IsDefaultPort ? DefaultPort(uri) : uri.Port;
        if (rules.Deny.Any(pattern => Matches(pattern, host, port))) return false;
        if (rules.AllowAll) return true;
        if (rules.Allow.Count == 0) return !denyWhenUnconfigured;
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
