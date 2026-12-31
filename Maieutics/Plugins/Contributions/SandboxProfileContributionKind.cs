using System.Text.Json;
using Maieutics.Permissions;

namespace Maieutics.Plugins.Contributions;

internal sealed record SandboxRoots(
    string Name,
    string[] ReadOnlyRoots,
    string[] CacheRoots,
    IReadOnlyDictionary<string, string>? EnvironmentTemplates = null);

internal sealed record SandboxProfileDeclaration(
    string Name,
    string[] Platforms,
    string[] DetectFiles,
    string[] ReadOnlyRoots,
    string[] CacheRoots,
    IReadOnlyDictionary<string, string> Environment);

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
    public override ContributionKindMetadata Metadata { get; } = new(16, null, false, false, null, true);

    internal static SandboxProfileDeclaration ParseDeclaration(JsonElement entry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in entry.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("name" or "platforms" or "detectFiles" or "readOnlyRoots" or "cacheRoots" or "env"))
                throw new JsonException("SandboxProfile contains an unknown or repeated field.");

        if (!entry.TryGetProperty("name", out var label) || label.ValueKind != JsonValueKind.String ||
            label.GetString() is not { Length: > 0 and <= 64 } name ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
            throw new JsonException("SandboxProfile requires a short toolchain name.");

        var platforms = ParsePlatforms(entry);
        var detectFiles = ParseDetectFiles(entry);
        var read = ParseRoots(entry, "readOnlyRoots", platforms.Length > 0);
        var cache = ParseRoots(entry, "cacheRoots", platforms.Length > 0);
        var env = ParseEnvironment(entry);
        if (read.Length + cache.Length + env.Count == 0)
            throw new JsonException("SandboxProfile requires at least one root or environment entry.");

        return new SandboxProfileDeclaration(name, platforms, detectFiles, read, cache, env);
    }

    internal static SandboxRoots Parse(JsonElement entry)
    {
        var declaration = ParseDeclaration(entry);
        return new SandboxRoots(
            declaration.Name,
            declaration.ReadOnlyRoots,
            declaration.CacheRoots,
            declaration.Environment.Count > 0 ? declaration.Environment : null);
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

        var read = ResolveRoots(declaration.ReadOnlyRoots, variables);
        var cache = ResolveRoots(declaration.CacheRoots, variables);
        if (read.Length + cache.Length + declaration.Environment.Count == 0)
            return null;

        return new SandboxRoots(
            declaration.Name,
            read,
            cache,
            declaration.Environment.Count > 0 ? declaration.Environment : null);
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

    private static string[] ResolveRoots(string[] templates, VariableTable variables)
    {
        if (templates.Length == 0) return [];
        var resolved = new List<string>(templates.Length);
        foreach (var template in templates)
        {
            string expanded;
            try
            {
                expanded = variables.Expand(template);
            }
            catch (PermissionException)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(expanded)) continue;
            if (expanded.Any(char.IsControl)) continue;
            if (expanded.StartsWith("//", StringComparison.Ordinal) ||
                expanded.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            if (!Path.IsPathFullyQualified(expanded)) continue;
            if (ContainsParentSegment(expanded)) continue;

            string normalized;
            try
            {
                normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            }
            catch (ArgumentException) { continue; }
            catch (NotSupportedException) { continue; }
            catch (PathTooLongException) { continue; }

            if (Path.GetPathRoot(normalized) == normalized) continue;
            if (!Directory.Exists(normalized)) continue;
            if (new DirectoryInfo(normalized).LinkTarget is not null) continue;
            resolved.Add(normalized);
        }

        return resolved.Distinct(StringComparer.Ordinal).ToArray();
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
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 16)
            throw new JsonException("SandboxProfile accepts up to 16 detectFiles patterns.");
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

    private static string[] ParseRoots(JsonElement entry, string key, bool hasPlatformFilter)
    {
        if (!entry.TryGetProperty(key, out var array)) return [];
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 16)
            throw new JsonException("SandboxProfile accepts up to 16 roots per access mode.");
        var roots = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 and <= 2048 } path || path.Any(char.IsControl))
                throw new JsonException("SandboxProfile requires valid root paths or interpolated templates.");

            if (path.Contains("${", StringComparison.Ordinal))
            {
                try { VariableTable.ValidateSyntax(path); }
                catch (PermissionException exception) { throw new JsonException(exception.Message, exception); }
                if (ContainsParentSegment(path))
                    throw new JsonException("SandboxProfile path templates cannot contain parent directory segments.");
                roots.Add(path);
                continue;
            }

            if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) ||
                Path.GetFullPath(path) != path || Path.GetPathRoot(path) == path)
                throw new JsonException("SandboxProfile requires existing, normalized absolute local directories below the volume root.");

            if (!hasPlatformFilter &&
                (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null))
                throw new JsonException("SandboxProfile requires existing, normalized absolute local directories below the volume root.");

            if (hasPlatformFilter && Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null)
                throw new JsonException("SandboxProfile roots cannot be symbolic links.");

            roots.Add(Path.TrimEndingDirectorySeparator(path));
        }

        return roots.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, string> ParseEnvironment(JsonElement entry)
    {
        if (!entry.TryGetProperty("env", out var obj)) return new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj.ValueKind != JsonValueKind.Object)
            throw new JsonException("SandboxProfile env must be an object mapping variable names to strings.");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (result.Count >= 16)
                throw new JsonException("SandboxProfile accepts up to 16 environment entries.");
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
