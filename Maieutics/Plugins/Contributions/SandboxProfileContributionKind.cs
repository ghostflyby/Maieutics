using System.Text.Json;
using Maieutics.Permissions;

namespace Maieutics.Plugins.Contributions;

internal sealed record SandboxRoots(
    string Name,
    string[] ReadPaths,
    string[] WritePaths,
    IReadOnlyDictionary<string, string>? EnvironmentTemplates = null,
    string[]? ReadDeniedPaths = null,
    string[]? WriteDeniedPaths = null,
    VariableTable? TemplateVariables = null);

internal sealed record SandboxProfileDeclaration(
    string Name,
    string[] Platforms,
    string[] DetectFiles,
    string[] ReadPaths,
    string[] WritePaths,
    IReadOnlyDictionary<string, string> Environment,
    string[] ReadDeniedPaths,
    string[] WriteDeniedPaths);

internal sealed class SandboxProfileContributionKind : ContributionKindContract
{
    private static readonly HashSet<string> AllowedPlatforms = new(StringComparer.Ordinal)
    {
        "macos",
        "linux",
        "windows"
    };

    private static readonly HashSet<string> BlockedEnvironmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "HOME",
        "USERPROFILE",
        "HOMEDRIVE",
        "HOMEPATH",
        "TMPDIR",
        "TMP",
        "TEMP",
        "TERM",
        "SHELL",
        "IFS",
        "BASH_ENV",
        "ENV",
        "ZDOTDIR",
        "NODE_OPTIONS",
        "PYTHONPATH",
        "PYTHONHOME",
        "RUBYOPT",
        "PERL5OPT",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "GIT_EXEC_PATH",
        "GIT_TEMPLATE_DIR",
        "GIT_ASKPASS",
        "GIT_CONFIG_COUNT",
        "GIT_CONFIG_PARAMETERS",
        "SSH_ASKPASS",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "CURL_CA_BUNDLE",
        "NODE_EXTRA_CA_CERTS"
    };

    internal static readonly SandboxProfileContributionKind Instance = new();
    public override string KindName => "SandboxProfile";
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(null, null, false, false, null, true);

    internal static SandboxProfileDeclaration ParseDeclaration(JsonElement entry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in entry.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("name" or "platforms" or "detectFiles" or "read" or "write" or "env"))
                throw new JsonException("SandboxProfile contains an unknown or repeated field.");

        if (!entry.TryGetProperty("name", out var label) || label.ValueKind != JsonValueKind.String ||
            label.GetString() is not { Length: > 0 and <= 64 } name ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
            throw new JsonException("SandboxProfile requires a short profile name.");

        var platforms = ParsePlatforms(entry);
        var detectFiles = ParseDetectFiles(entry);
        var (readAllow, readDeny) = ParsePathRules(entry, "read", platforms.Length > 0);
        var (writeAllow, writeDeny) = ParsePathRules(entry, "write", platforms.Length > 0);
        var env = ParseEnvironment(entry);
        if (readAllow.Length + readDeny.Length + writeAllow.Length + writeDeny.Length + env.Count == 0)
            throw new JsonException("SandboxProfile requires at least one read path, write path, or environment entry.");

        return new SandboxProfileDeclaration(name, platforms, detectFiles, readAllow, writeAllow, env, readDeny, writeDeny);
    }

    internal static SandboxRoots Parse(JsonElement entry)
    {
        var declaration = ParseDeclaration(entry);
        return new SandboxRoots(
            declaration.Name,
            declaration.ReadPaths,
            declaration.WritePaths,
            declaration.Environment.Count > 0 ? declaration.Environment : null,
            declaration.ReadDeniedPaths.Length > 0 ? declaration.ReadDeniedPaths : null,
            declaration.WriteDeniedPaths.Length > 0 ? declaration.WriteDeniedPaths : null);
    }

    internal static SandboxRoots? Resolve(
        SandboxProfileDeclaration declaration,
        VariableTable variables,
        string? workspaceRoot = null,
        IReadOnlyList<string>? projectRoots = null,
        string? modeOverride = null)
    {
        if (string.Equals(modeOverride, "off", StringComparison.OrdinalIgnoreCase))
            return null;

        if (declaration.Platforms.Length > 0 && !MatchesCurrentPlatform(declaration.Platforms))
            return null;

        if (!string.Equals(modeOverride, "on", StringComparison.OrdinalIgnoreCase) &&
            declaration.DetectFiles.Length > 0 &&
            !MatchesWorkspaceMarkers(declaration.DetectFiles, workspaceRoot, projectRoots))
            return null;

        var requireLiteral = declaration.Platforms.Length == 0;
        var read = ResolvePaths(declaration.ReadPaths, variables, declaration.Name, "read", requireLiteral);
        var write = ResolvePaths(declaration.WritePaths, variables, declaration.Name, "write", requireLiteral);
        var readDeny = ResolvePaths(declaration.ReadDeniedPaths, variables, declaration.Name, "read.deny");
        var writeDeny = ResolvePaths(declaration.WriteDeniedPaths, variables, declaration.Name, "write.deny");
        if (read.Length + write.Length + readDeny.Length + writeDeny.Length + declaration.Environment.Count == 0)
            return null;

        return new SandboxRoots(
            declaration.Name,
            read,
            write,
            declaration.Environment.Count > 0 ? declaration.Environment : null,
            readDeny.Length > 0 ? readDeny : null,
            writeDeny.Length > 0 ? writeDeny : null,
            declaration.Environment.Count > 0 ? variables : null);
    }

    internal static bool IsBlockedEnvironmentName(string name) =>
        BlockedEnvironmentNames.Contains(name) ||
        name.StartsWith("LD_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("GIT_CONFIG_KEY_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("GIT_CONFIG_VALUE_", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesCurrentPlatform(string[] platforms)
    {
        var current = OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsWindows() ? "windows"
            : null;
        return current is not null && platforms.Contains(current, StringComparer.Ordinal);
    }

    private static bool MatchesWorkspaceMarkers(
        string[] markers,
        string? workspaceRoot,
        IReadOnlyList<string>? projectRoots)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
            roots.Add(workspaceRoot);
        if (projectRoots is not null)
        {
            foreach (var root in projectRoots)
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                    roots.Add(root);
        }

        foreach (var root in roots.Distinct(StringComparer.Ordinal))
        {
            foreach (var marker in markers)
            {
                try
                {
                    if (marker.IndexOfAny(['*', '?']) >= 0)
                    {
                        if (Directory.EnumerateFileSystemEntries(root, marker, SearchOption.TopDirectoryOnly).Any())
                            return true;
                    }
                    else
                    {
                        var candidate = Path.Combine(root, marker);
                        if (File.Exists(candidate) || Directory.Exists(candidate))
                            return true;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        return false;
    }

    private static string[] ResolvePaths(string[] templates, VariableTable variables, string profile, string field,
        bool requireLiteral = false)
    {
        if (templates.Length == 0) return [];
        var deny = field.EndsWith(".deny", StringComparison.Ordinal);
        var resolved = new List<string>(templates.Length);
        foreach (var template in templates)
        {
            var path = ResolvePath(template, variables);
            if (path is null)
            {
                if (deny)
                    throw new PermissionException("sandbox_profile_invalid_denial",
                        $"SandboxProfile '{profile}' has an unresolved {field} path. Sandboxed launches are blocked.");
                continue;
            }

            if (deny)
            {
                resolved.Add(path);
                continue;
            }

            var literal = !template.Contains("${", StringComparison.Ordinal);
            var exists = Path.Exists(path);
            if (!exists || IsSymbolicLink(path))
            {
                if (literal && (requireLiteral || exists))
                    throw new PermissionException("sandbox_profile_invalid_grant",
                        $"SandboxProfile '{profile}' has an unavailable {field} path. Sandboxed launches are blocked.");
                continue;
            }
            resolved.Add(path);
        }

        return resolved.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string? ResolvePath(string template, VariableTable variables)
    {
        try
        {
            var expanded = variables.Expand(template);
            if (string.IsNullOrWhiteSpace(expanded) || expanded.Any(char.IsControl) ||
                expanded.StartsWith("//", StringComparison.Ordinal) ||
                expanded.StartsWith(@"\\", StringComparison.Ordinal) ||
                !Path.IsPathFullyQualified(expanded) || ContainsParentSegment(expanded))
                return null;

            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            return Path.GetPathRoot(normalized) == normalized ? null : normalized;
        }
        catch (Exception exception) when (exception is PermissionException or ArgumentException or
                                          NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string[] ParsePlatforms(JsonElement entry)
    {
        if (!entry.TryGetProperty("platforms", out var array)) return [];
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is 0 or > 4)
            throw new JsonException("SandboxProfile platforms must be a non-empty array of supported OS names.");
        var result = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { } platform ||
                !AllowedPlatforms.Contains(platform))
                throw new JsonException("SandboxProfile platforms must contain only 'macos', 'linux', or 'windows'.");
            result.Add(platform);
        }

        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string[] ParseDetectFiles(JsonElement entry)
    {
        if (!entry.TryGetProperty("detectFiles", out var array)) return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new JsonException("SandboxProfile detectFiles must be an array.");
        var result = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 and <= 128 } pattern ||
                pattern.Any(char.IsControl) ||
                pattern.Contains('/') || pattern.Contains('\\') ||
                pattern is "." or ".." ||
                pattern.Contains("..", StringComparison.Ordinal))
                throw new JsonException("SandboxProfile detectFiles entries must be single-segment filenames or globs.");
            result.Add(pattern);
        }

        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static (string[] Allow, string[] Deny) ParsePathRules(JsonElement entry, string key, bool hasPlatformFilter)
    {
        if (!entry.TryGetProperty(key, out var section)) return ([], []);
        if (section.ValueKind == JsonValueKind.Array)
            return (ParsePathArray(section, key, requireExistingLiteral: !hasPlatformFilter), []);

        if (section.ValueKind != JsonValueKind.Object)
            throw new JsonException($"SandboxProfile {key} must be an array of paths or an object with allow/deny arrays.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in section.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("allow" or "deny"))
                throw new JsonException($"SandboxProfile {key} contains an unknown or repeated field.");

        var allow = section.TryGetProperty("allow", out var allowArray)
            ? ParsePathArray(allowArray, $"{key}.allow", requireExistingLiteral: !hasPlatformFilter)
            : [];
        var deny = section.TryGetProperty("deny", out var denyArray)
            ? ParsePathArray(denyArray, $"{key}.deny", requireExistingLiteral: false)
            : [];
        return (allow, deny);
    }

    private static string[] ParsePathArray(JsonElement array, string fieldName, bool requireExistingLiteral)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new JsonException($"SandboxProfile {fieldName} must be an array.");
        var paths = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 and <= 2048 } path || path.Any(char.IsControl))
                throw new JsonException("SandboxProfile requires valid paths or interpolated templates.");

            if (path.Contains("${", StringComparison.Ordinal))
            {
                try { VariableTable.ValidateSyntax(path); }
                catch (PermissionException exception) { throw new JsonException(exception.Message, exception); }
                if (ContainsParentSegment(path))
                    throw new JsonException("SandboxProfile path templates cannot contain parent directory segments.");
                paths.Add(path);
                continue;
            }

            if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) ||
                Path.GetFullPath(path) != path || Path.GetPathRoot(path) == path)
                throw new JsonException("SandboxProfile requires normalized absolute local paths below the volume root.");

            if (requireExistingLiteral && (!Path.Exists(path) || IsSymbolicLink(path)))
                throw new JsonException("SandboxProfile requires existing, normalized absolute local paths below the volume root.");

            if (!requireExistingLiteral && !fieldName.EndsWith(".deny", StringComparison.Ordinal) &&
                Path.Exists(path) && IsSymbolicLink(path))
                throw new JsonException("SandboxProfile paths cannot be symbolic links.");

            paths.Add(Path.TrimEndingDirectorySeparator(path));
        }

        return paths.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsSymbolicLink(string path)
    {
        FileSystemInfo info = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path);
        return info.LinkTarget is not null;
    }

    private static Dictionary<string, string> ParseEnvironment(JsonElement entry)
    {
        if (!entry.TryGetProperty("env", out var obj)) return new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj.ValueKind != JsonValueKind.Object)
            throw new JsonException("SandboxProfile env must be an object mapping variable names to strings.");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            var name = property.Name;
            if (!IsValidEnvironmentName(name) || IsBlockedEnvironmentName(name))
                throw new JsonException($"SandboxProfile environment variable '{name}' is invalid or disallowed.");
            if (property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { Length: <= 2048 } value ||
                value.Any(char.IsControl))
                throw new JsonException($"SandboxProfile environment value for '{name}' must be a string without control characters.");
            if (value.Contains("${", StringComparison.Ordinal))
            {
                try { VariableTable.ValidateSyntax(value); }
                catch (PermissionException exception) { throw new JsonException(exception.Message, exception); }
            }
            if (!result.TryAdd(name, value))
                throw new JsonException($"SandboxProfile contains a duplicate environment variable '{name}'.");
        }

        return result;
    }

    private static bool IsValidEnvironmentName(string name) =>
        name is { Length: > 0 and <= 128 } &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool ContainsParentSegment(string path) =>
        path.Split(['/', '\\']).Any(static segment => segment == "..");
}
