using System.Text;
using Maieutics.Agent;
using Maieutics.Execution;

namespace Maieutics.Permissions;

/// <summary>Single-source variable table for permission path patterns. <c>${env.X}</c> resolves
/// from the kernel process environment at expansion time; <c>${var.X}</c> resolves from the fixed
/// internal set (<c>dataDir</c>, <c>pluginsDir</c>), the live workspace/custom-variable seam
/// (<c>workspace</c>, <c>project.*</c>, configured custom variables), or the built-in platform
/// roots (<c>home</c>, <c>cacheDir</c>, <c>configDir</c>, <c>tempDir</c>, and macOS
/// <c>xcodeDeveloper</c>). Bash-style fallback <c>${env.X:-default}</c> / <c>${var.X:-default}</c>
/// evaluates the fallback template when the referenced variable is unset or empty; references
/// without <c>:-</c> fail expansion with a typed error so a typo cannot silently narrow or widen
/// a grant (ADR 0018 §4).</summary>
internal sealed class VariableTable(
    IPermissionVariableSource source,
    IReadOnlyDictionary<string, string>? fixedVariables = null,
    Func<string, string?>? getEnvironmentVariable = null,
    bool passthrough = false,
    AgentSessionId? sessionId = null)
{
    private const int MaxExpansionDepth = 16;

    private static readonly HashSet<string> ReservedVariableNames = new(StringComparer.Ordinal)
    {
        "workspace",
        "dataDir",
        "pluginsDir",
        "home",
        "cacheDir",
        "configDir",
        "tempDir",
        "xcodeDeveloper"
    };

    /// <summary>A table whose patterns are already expanded: <see cref="Expand"/> returns each
    /// pattern verbatim, for composing layers whose values came out of an earlier build (a
    /// derived deny overlay on a composed policy) — re-expanding literal paths would misread any
    /// <c>${</c> in them as a token.</summary>
    internal static VariableTable Expanded { get; } = new(new NullVariableSource(), passthrough: true);

    /// <summary>Whether <see cref="Expand"/> returns patterns verbatim without variable expansion.</summary>
    internal bool IsPassthrough => passthrough;

    private readonly IReadOnlyDictionary<string, string> _fixedVariables =
        fixedVariables ?? new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Func<string, string?> _getEnvironmentVariable =
        getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

    /// <summary>Returns whether <paramref name="name"/> is a kernel-reserved <c>var.*</c> name
    /// that user configuration cannot override.</summary>
    internal static bool IsReservedVariableName(string name) =>
        ReservedVariableNames.Contains(name) ||
        name.StartsWith("project.", StringComparison.Ordinal);

    /// <summary>Returns whether <paramref name="name"/> is a valid user-defined global variable
    /// identifier for <c>var.*</c>.</summary>
    internal static bool IsValidCustomVariableName(string name) =>
        name is { Length: > 0 and <= 64 } &&
        !IsReservedVariableName(name) &&
        name.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    /// <summary>Returns a derived table whose <c>${var.workspace}</c> expands to
    /// <paramref name="workspaceRoot" /> while preserving all other fixed variables.</summary>
    internal VariableTable WithWorkspace(string workspaceRoot, WorkspaceSnapshot? snapshot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var updated = new Dictionary<string, string>(_fixedVariables, StringComparer.Ordinal)
        {
            ["workspace"] = WorkspacePaths.Normalize(workspaceRoot)
        };
        if (snapshot is null)
            return new VariableTable(source, updated, _getEnvironmentVariable, passthrough, sessionId);

        if (!WorkspacePaths.Equals(workspaceRoot, snapshot.RootPath))
            throw new ArgumentException("The project snapshot belongs to a different workspace.", nameof(snapshot));
        var projects = WorkspacePermissionSurface.MountedProjectLinks(snapshot)
            .ToDictionary(static link => link.Name, static link => link.Target, StringComparer.OrdinalIgnoreCase);
        return new VariableTable(new SnapshotSource(source, projects), updated, _getEnvironmentVariable, passthrough, sessionId);
    }

    private sealed class SnapshotSource(
        IPermissionVariableSource parent,
        IReadOnlyDictionary<string, string> projects) : IPermissionVariableSource
    {
        public string? GetVariable(string name) => GetVariable(name, null);

        public string? GetVariable(string name, AgentSessionId? addressed) =>
            name.StartsWith("project.", StringComparison.Ordinal)
                ? projects.GetValueOrDefault(name["project.".Length..])
                : parent.GetVariable(name, addressed);
    }

    /// <summary>Returns a derived table whose <c>${var.tempDir}</c> expands to
    /// <paramref name="tempDirectory" /> (for example a launch-private sandbox temporary
    /// directory). Environment references read only the admitted child environment.</summary>
    internal VariableTable ForLaunch(string tempDirectory, IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);
        var updated = new Dictionary<string, string>(_fixedVariables, StringComparer.Ordinal)
        {
            ["tempDir"] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempDirectory))
        };
        return new VariableTable(source, updated, environment.GetValueOrDefault, sessionId: sessionId);
    }

    /// <summary>Expands every <c>${...}</c> token in <paramref name="pattern"/>. Patterns without
    /// tokens are returned unchanged. A malformed token or an unresolvable variable without a
    /// fallback throws <see cref="PermissionException"/> with a <c>permission_variable_*</c> code.</summary>
    internal string Expand(string pattern) => ExpandCore(pattern, 0);

    /// <summary>Validates that every <c>${...}</c> token in <paramref name="pattern"/> has
    /// balanced braces, bounded nesting, and a valid <c>env.*</c> or <c>var.*</c> target without
    /// evaluating runtime values.</summary>
    internal static void ValidateSyntax(string pattern) => ValidateSyntaxCore(pattern, 0);

    private static void ValidateSyntaxCore(string pattern, int depth)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (depth > MaxExpansionDepth)
            throw Malformed($"The permission pattern '{pattern}' exceeds maximum variable nesting depth.");
        if (pattern.IndexOf("${", StringComparison.Ordinal) < 0) return;

        var position = 0;
        while (position < pattern.Length)
        {
            var start = pattern.IndexOf("${", position, StringComparison.Ordinal);
            if (start < 0) break;

            var end = FindClosingBrace(pattern, start + 2);
            if (end < 0) throw Malformed(pattern);

            var expression = pattern[(start + 2)..end];
            var separator = FindFallbackOperator(expression);
            var target = separator < 0 ? expression : expression[..separator];
            ValidateTargetName(target);
            if (separator >= 0) ValidateSyntaxCore(expression[(separator + 2)..], depth + 1);
            position = end + 1;
        }
    }

    private static void ValidateTargetName(string name)
    {
        if (name.StartsWith("env.", StringComparison.Ordinal))
        {
            if (name.Length == "env.".Length) throw Malformed(name);
            return;
        }

        if (name.StartsWith("var.", StringComparison.Ordinal))
        {
            if (name.Length == "var.".Length) throw Malformed(name);
            return;
        }

        throw Malformed($"The variable '{name}' is not in the env.* or var.* namespace.");
    }

    private string ExpandCore(string pattern, int depth)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (depth > MaxExpansionDepth)
            throw Malformed($"The permission pattern '{pattern}' exceeds maximum variable nesting depth.");
        if (passthrough || pattern.IndexOf("${", StringComparison.Ordinal) < 0) return pattern;

        var builder = new StringBuilder(pattern.Length);
        var position = 0;
        while (position < pattern.Length)
        {
            var start = pattern.IndexOf("${", position, StringComparison.Ordinal);
            if (start < 0)
            {
                builder.Append(pattern, position, pattern.Length - position);
                break;
            }

            builder.Append(pattern, position, start - position);
            var end = FindClosingBrace(pattern, start + 2);
            if (end < 0) throw Malformed(pattern);

            var expression = pattern[(start + 2)..end];
            builder.Append(EvaluateExpression(expression, depth));
            position = end + 1;
        }

        return builder.ToString();
    }

    private static int FindClosingBrace(string pattern, int startIndex)
    {
        var nested = 0;
        for (var i = startIndex; i < pattern.Length; i++)
        {
            if (pattern[i] == '$' && i + 1 < pattern.Length && pattern[i + 1] == '{')
            {
                nested++;
                i++;
                continue;
            }

            if (pattern[i] != '}') continue;
            if (nested == 0) return i;
            nested--;
        }

        return -1;
    }

    private static int FindFallbackOperator(string expression)
    {
        var nested = 0;
        for (var i = 0; i < expression.Length; i++)
        {
            if (expression[i] == '$' && i + 1 < expression.Length && expression[i + 1] == '{')
            {
                nested++;
                i++;
                continue;
            }

            if (expression[i] == '}' && nested > 0)
            {
                nested--;
                continue;
            }

            if (nested == 0 && expression[i] == ':' && i + 1 < expression.Length && expression[i + 1] == '-')
                return i;
        }

        return -1;
    }

    private string EvaluateExpression(string expression, int depth)
    {
        var separator = FindFallbackOperator(expression);
        if (separator < 0)
            return ResolveStrict(expression, depth);

        var target = expression[..separator];
        var fallback = expression[(separator + 2)..];
        var resolved = TryResolve(target, depth);
        return resolved is { Length: > 0 } ? resolved : ExpandCore(fallback, depth + 1);
    }

    private string ResolveStrict(string name, int depth)
    {
        var value = TryResolve(name, depth);
        if (value is not null) return value;

        if (name.StartsWith("env.", StringComparison.Ordinal))
            throw Unknown($"Environment variable {name["env.".Length..]} is not set.");
        throw Unknown($"Internal variable {name["var.".Length..]} is not defined.");
    }

    private string? TryResolve(string name, int depth)
    {
        if (name.StartsWith("env.", StringComparison.Ordinal))
        {
            var environmentName = name["env.".Length..];
            if (environmentName.Length == 0) throw Malformed(name);

            // Environment values are returned verbatim and never re-expanded.
            return _getEnvironmentVariable(environmentName);
        }

        if (name.StartsWith("var.", StringComparison.Ordinal))
        {
            var variableName = name["var.".Length..];
            if (variableName.Length == 0) throw Malformed(name);

            if (_fixedVariables.TryGetValue(variableName, out var fixedValue)) return fixedValue;

            var liveValue = source.GetVariable(variableName, sessionId);
            if (liveValue is not null)
            {
                return !IsReservedVariableName(variableName) && liveValue.Contains("${", StringComparison.Ordinal)
                    ? ExpandCore(liveValue, depth + 1)
                    : liveValue;
            }

            return ResolveBuiltIn(variableName);
        }

        throw Malformed($"The variable '{name}' is not in the env.* or var.* namespace.");
    }

    private string? ResolveBuiltIn(string variableName)
    {
        return variableName switch
        {
            "home" => ResolveHome(),
            "cacheDir" => ResolveCacheDir(),
            "configDir" => ResolveConfigDir(),
            "tempDir" => ResolveTempDir(),
            "xcodeDeveloper" => ResolveXcodeDeveloper(),
            _ => null
        };
    }

    private string? ResolveHome()
    {
        var candidate = _getEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = _getEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return NormalizeRootedPath(candidate);
    }

    private string? ResolveCacheDir()
    {
        if (OperatingSystem.IsMacOS())
            return ResolveHome() is { } home ? Path.Combine(home, "Library", "Caches") : null;
        if (OperatingSystem.IsWindows())
        {
            var localAppData = _getEnvironmentVariable("LOCALAPPDATA");
            if (NormalizeRootedPath(localAppData) is { } rooted) return rooted;
            return NormalizeRootedPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }

        if (NormalizeRootedPath(_getEnvironmentVariable("XDG_CACHE_HOME")) is { } xdgCache)
            return xdgCache;
        return ResolveHome() is { } unixHome ? Path.Combine(unixHome, ".cache") : null;
    }

    private string? ResolveConfigDir()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = _getEnvironmentVariable("APPDATA");
            if (NormalizeRootedPath(appData) is { } rooted) return rooted;
            return NormalizeRootedPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        }

        if (NormalizeRootedPath(_getEnvironmentVariable("XDG_CONFIG_HOME")) is { } xdgConfig)
            return xdgConfig;
        return ResolveHome() is { } unixHome ? Path.Combine(unixHome, ".config") : null;
    }

    private string? ResolveTempDir()
    {
        var candidate = _getEnvironmentVariable("TMPDIR");
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = _getEnvironmentVariable("TEMP");
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = _getEnvironmentVariable("TMP");
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = Path.GetTempPath();
        return NormalizeRootedPath(candidate);
    }

    private static string? ResolveXcodeDeveloper()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        const string selectLink = "/private/var/db/xcode_select_link";
        try
        {
            var info = new FileInfo(selectLink);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is { } target && Directory.Exists(target.FullName))
                return Path.TrimEndingDirectorySeparator(target.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        if (Directory.Exists("/Applications/Xcode.app/Contents/Developer"))
            return "/Applications/Xcode.app/Contents/Developer";
        return Directory.Exists("/Library/Developer/CommandLineTools")
            ? "/Library/Developer/CommandLineTools"
            : null;
    }

    private static string? NormalizeRootedPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }

    private sealed class NullVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name)
        {
            return null;
        }
    }

    private static PermissionException Unknown(string message)
    {
        return new PermissionException("permission_variable_unknown", message);
    }

    private static PermissionException Malformed(string pattern)
    {
        return new PermissionException(
            "permission_variable_malformed",
            $"The permission pattern '{pattern}' contains a malformed variable token.");
    }
}
