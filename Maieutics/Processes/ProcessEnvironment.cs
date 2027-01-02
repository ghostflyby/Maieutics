using System.Collections;
using Maieutics.Permissions;

namespace Maieutics.Processes;

/// <summary>Builds the child environment for a general (terminal or MCP) process from the
/// effective policy's <c>env</c> rules. By default, processes inherit the host environment minus
/// a built-in blocklist of secrets, credentials, host-internal configuration, dangerous loaders,
/// and ambient capability sockets. When a non-plugin layer declares an explicit <c>env.allow</c>
/// allowlist, only those granted names are forwarded. Explicit <c>env.deny</c> / <c>denyAll</c>
/// rules always win, and <c>TERM</c> is pinned for PTY rendering.</summary>
internal static class ProcessEnvironment
{
    internal const string TermName = "xterm-256color";

    private static readonly string[] CoreTempNames = ["TMPDIR", "TMP", "TEMP"];

    private static readonly HashSet<string> SafeBaselineNames = new(StringComparer.OrdinalIgnoreCase)
    {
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
        "LC_CTYPE",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "CURL_CA_BUNDLE",
        "NODE_EXTRA_CA_CERTS",
        "REQUESTS_CA_BUNDLE",
        "SYSTEMROOT",
        "WINDIR",
        "COMSPEC",
        "PATHEXT",
        "PROCESSOR_ARCHITECTURE",
        "PROGRAMFILES",
        "SYSTEMDRIVE",
        "USERNAME",
        "USER",
        "LOGNAME",
        "SHELL",
        "TERM",
        "COLORTERM",
        "NO_COLOR",
        "FORCE_COLOR",
        "CLICOLOR",
        "TZ",
        "PWD",
        "OLDPWD",
        "SHLVL",
        "EDITOR",
        "VISUAL",
        "PAGER"
    };

    private static readonly HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Ambient capability handles and credential file pointers that can bypass the sandbox.
        "SSH_AUTH_SOCK",
        "SSH_AGENT_PID",
        "SSH_ASKPASS",
        "GPG_AGENT_INFO",
        "DOCKER_HOST",
        "DOCKER_AUTH_CONFIG",
        "DOCKER_CERT_PATH",
        "KUBECONFIG",
        "AWS_SHARED_CREDENTIALS_FILE",
        "AWS_CONFIG_FILE",
        "AWS_WEB_IDENTITY_TOKEN_FILE",
        "GOOGLE_APPLICATION_CREDENTIALS",
        "CLOUDSDK_AUTH_ACCESS_TOKEN",
        "NETRC",
        // Common connection strings and DSNs that frequently embed credentials.
        "DATABASE_URL",
        "DB_URL",
        "DB_URI",
        "REDIS_URL",
        "MONGO_URL",
        "MONGODB_URI",
        "AMQP_URL",
        "SENTRY_DSN",
        "CONNECTION_STRING",
        // Runtime/shell injection and TLS verification bypass vectors.
        "IFS",
        "BASH_ENV",
        "ENV",
        "ZDOTDIR",
        "NODE_OPTIONS",
        "NODE_TLS_REJECT_UNAUTHORIZED",
        "PYTHONSTARTUP",
        "RUBYOPT",
        "PERL5OPT",
        "JAVA_TOOL_OPTIONS",
        "_JAVA_OPTIONS",
        "JDK_JAVA_OPTIONS",
        "DOTNET_STARTUP_HOOKS",
        "RUSTC_WRAPPER",
        "RUSTC_WORKSPACE_WRAPPER",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "GIT_ASKPASS",
        "GIT_EXTERNAL_DIFF",
        "GIT_PROXY_COMMAND",
        "GIT_SSL_NO_VERIFY"
    };

    private static readonly string[] BlockedPrefixes =
    [
        "MAIEUTICS_",
        "LD_",
        "DYLD_",
        "CORECLR_",
        "DENO_PERMISSION_",
        "GIT_CONFIG_"
    ];

    private static readonly string[] BlockedNameSubstrings =
    [
        "SECRET",
        "TOKEN",
        "PASSWORD",
        "PASSWD",
        "CREDENTIAL",
        "PRIVATE",
        "COOKIE",
        "APIKEY",
        "OAUTH",
        "BEARER",
        "WEBHOOK"
    ];

    private static readonly HashSet<string> BlockedNameSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "KEY",
        "KEYS",
        "AUTH",
        "PASS",
        "PWD",
        "PAT",
        "JWT",
        "DSN",
        "CERT",
        "CERTS"
    };

    private static readonly string[] SensitiveValuePrefixes =
    [
        "sk-",
        "sk_live_",
        "sk_test_",
        "rk_live_",
        "rk_test_",
        "ghp_",
        "gho_",
        "ghu_",
        "ghs_",
        "ghr_",
        "github_pat_",
        "glpat-",
        "xoxb-",
        "xoxp-",
        "xoxa-",
        "xoxr-",
        "xoxs-",
        "npm_",
        "pypi-"
    ];

    /// <summary>Captures the child environment from <paramref name="policy"/>: every name granted
    /// by an explicit non-plugin <c>env.allow</c> allowlist, otherwise the inherited host
    /// environment filtered through the built-in secret/capability blocklist. Denials always win
    /// and <c>TERM</c> is pinned to the VT terminal name.</summary>
    internal static IReadOnlyDictionary<string, string?> Capture(EffectivePolicy policy)
        => Capture(policy, []);

    /// <summary>Captures the child environment from <paramref name="policy"/> with an optional
    /// call-site name list. When a non-plugin layer carries an explicit <c>env.allow</c>
    /// allowlist it is authoritative; otherwise host variables are inherited minus the built-in
    /// blocklist and any explicit <c>env.deny</c> rules. <c>TERM</c> is always pinned.</summary>
    internal static IReadOnlyDictionary<string, string?> Capture(
        EffectivePolicy policy,
        IReadOnlyList<string> additionalNames)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _ = additionalNames;
        var rules = policy.For(PermissionKind.Env);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, string?>(comparer);

        if (!rules.DenyAll)
        {
            if (HasRestrictedAllowlist(policy))
            {
                foreach (var name in rules.Allow.Distinct(comparer))
                {
                    if (PermissionMatching.MatchesAny(PermissionKind.Env, rules.Deny, name)) continue;
                    var value = Environment.GetEnvironmentVariable(name);
                    if (!string.IsNullOrEmpty(value)) result[name] = value;
                }
            }
            else
            {
                foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
                {
                    if (entry.Key is not string name || entry.Value is not string value ||
                        name.Length == 0 || value.Length == 0)
                        continue;
                    if (PermissionMatching.MatchesAny(PermissionKind.Env, rules.Deny, name)) continue;
                    if (IsDefaultBlocked(name, value)) continue;
                    result[name] = value;
                }
            }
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
        foreach (var name in CoreTempNames)
        {
            if (IsAdmittedSyntheticName(policy, name))
                result[name] = temporaryDirectory;
        }
        if (hasTerminal && IsAdmittedSyntheticName(policy, "XDG_STATE_HOME"))
            result["XDG_STATE_HOME"] = Path.Combine(temporaryDirectory, "state");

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

        foreach (var (name, value) in defaults)
        {
            if (IsAdmittedSyntheticName(policy, name))
                result.TryAdd(name, value);
        }

        return result;
    }

    /// <summary>Whether a non-plugin layer restricts child environment inheritance to an explicit
    /// allowlist instead of using the default filtered host inheritance.</summary>
    internal static bool HasRestrictedAllowlist(EffectivePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var rules = policy.For(PermissionKind.Env);
        if (policy.Contributions.Count == 0)
            return rules.Allow.Count > 0 && !rules.AllowAll;

        var nonPluginAllowAll = false;
        var nonPluginRestricted = false;
        foreach (var layer in policy.Contributions)
        {
            if (layer.PluginProfile is not null) continue;
            if (!layer.Kinds.TryGetValue(PermissionKind.Env, out var layerRules)) continue;
            if (layerRules.AllowAll) nonPluginAllowAll = true;
            else if (layerRules.Allow.Count > 0) nonPluginRestricted = true;
        }

        return nonPluginRestricted && !nonPluginAllowAll;
    }

    /// <summary>Determines whether a host environment entry is excluded by the default
    /// secret, capability, and injection blocklist.</summary>
    internal static bool IsDefaultBlocked(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (SafeBaselineNames.Contains(name)) return false;
        if (BlockedNames.Contains(name)) return true;
        foreach (var prefix in BlockedPrefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var substring in BlockedNameSubstrings)
            if (name.Contains(substring, StringComparison.OrdinalIgnoreCase)) return true;
        if (HasBlockedSegment(name)) return true;
        return !string.IsNullOrEmpty(value) && HasSensitiveValue(value);
    }

    private static bool IsAdmittedSyntheticName(EffectivePolicy policy, string name)
    {
        var rules = policy.For(PermissionKind.Env);
        if (rules.DenyAll || PermissionMatching.MatchesAny(PermissionKind.Env, rules.Deny, name))
            return false;
        if (!HasRestrictedAllowlist(policy))
            return true;
        return PermissionMatching.MatchesAny(PermissionKind.Env, rules.Allow, name);
    }

    private static bool HasBlockedSegment(string name)
    {
        var start = 0;
        for (var i = 0; i <= name.Length; i++)
        {
            if (i < name.Length && name[i] is not ('_' or '-' or '.')) continue;
            if (i > start && BlockedNameSegments.Contains(name[start..i]))
                return true;
            start = i + 1;
        }
        return false;
    }

    private static bool HasSensitiveValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Contains("-----BEGIN ", StringComparison.Ordinal) &&
            trimmed.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
            return true;
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && trimmed.Length >= 16)
            return true;
        if (trimmed.Length >= 16)
        {
            foreach (var prefix in SensitiveValuePrefixes)
                if (trimmed.StartsWith(prefix, StringComparison.Ordinal)) return true;
            if (trimmed.Length >= 30 && trimmed.StartsWith("AIza", StringComparison.Ordinal))
                return true;
            if ((trimmed.StartsWith("AKIA", StringComparison.Ordinal) ||
                 trimmed.StartsWith("ASIA", StringComparison.Ordinal)) &&
                trimmed.Length >= 16 &&
                trimmed.All(static c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
                return true;
        }

        // URL / connection string with embedded userinfo (e.g. http://user:pass@host or postgres://u:p@host/db).
        var schemeDelimiter = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeDelimiter > 0)
        {
            var authorityStart = schemeDelimiter + 3;
            var authorityEnd = trimmed.AsSpan(authorityStart).IndexOfAny('/', '?', '#');
            var authority = authorityEnd < 0
                ? trimmed.AsSpan(authorityStart)
                : trimmed.AsSpan(authorityStart, authorityEnd);
            if (authority.Contains('@')) return true;
        }

        return false;
    }
}
