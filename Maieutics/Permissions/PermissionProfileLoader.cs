using System.Text.Json;

namespace Maieutics.Permissions;

/// <summary>Loads a workspace <c>permissions.json</c> profile into a <see cref="PermissionLayer"/>.
/// The format is aligned with Deno's config-permissions object shape (ADR 0018 decision 3):
/// per-kind <c>{"allow":[...],"deny":[...]}</c> inside named sets, with the <c>default</c> set
/// applied unless another is selected. File references resolve from the declaring file.
/// Grants resolve from the caller's fixed base directory. A missing root file yields an empty layer; an invalid
/// file throws a typed <see cref="PermissionException"/> (the caller keeps last-known-good).</summary>
internal static class PermissionProfileLoader
{
    /// <summary>Loads the profile at <paramref name="path"/> and converts the selected set into a
    /// <see cref="PermissionLayer"/>. Returns an empty layer when the file does not exist.</summary>
    internal static PermissionLayer Load(
        string path,
        string? selectedSet = null,
        string? baseDirectory = null,
        ICollection<string>? discoveredDependencies = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) return new PermissionLayer();

        var files = new List<string>();
        try
        {
            var profile = JsonSerializer.Deserialize(ReadFile(path), PermissionJsonContext.Default.PermissionProfile)
                ?? throw new JsonException("Empty permissions document.");
            var name = selectedSet ?? profile.DefaultSet;
            if (string.IsNullOrWhiteSpace(name)) throw new JsonException("Missing default permission set.");
            var root = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new JsonException("Invalid profile location.");
            var sets = ReadSets(profile.Sets, root, baseDirectory ?? root, false, files);
            var selected = sets.Where(item => item.Name == name).Select(item => item.Layer).ToArray();
            if (selected.Length == 0) throw new JsonException($"Unknown permission set '{name}'.");
            var layer = selected.Length == 1 ? selected[0] : new PermissionLayer { Fragments = selected };
            return layer with { Dependencies = files.Distinct(Execution.WorkspacePaths.PathComparer).ToArray() };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            throw new PermissionException(
                "permission_profile_invalid",
                exception is JsonException
                    ? $"The permissions profile '{path}' is not valid JSON: {exception.Message}"
                    : $"Cannot read the permissions profile '{path}': {exception.Message}");
        }
        finally
        {
            if (discoveredDependencies is not null)
                foreach (var file in files) discoveredDependencies.Add(file);
        }
    }

    internal sealed record Entry(string Name, PermissionLayer Layer, JsonElement Data, bool Dynamic);

    internal static PermissionLayer ReadDefaults(
        JsonElement value,
        string root,
        ICollection<string>? discoveredDependencies = null)
    {
        var dependencies = new List<string>();
        try
        {
            var entries = ReadSets(value, root, root, false, dependencies, "defaults");
            return new PermissionLayer
            {
                Fragments = entries.Select(entry => entry.Layer).ToArray(),
                Dependencies = dependencies.Distinct(Execution.WorkspacePaths.PathComparer).ToArray()
            };
        }
        finally
        {
            if (discoveredDependencies is not null)
                foreach (var file in dependencies) discoveredDependencies.Add(file);
        }
    }

    private static byte[] ReadFile(string path)
    {
        const int limit = 1024 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > limit) throw new JsonException("Permission file exceeds 1 MiB.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() >= 0) throw new JsonException("Permission file changed while reading.");
        return bytes;
    }

    internal static List<Entry> ReadSets(JsonElement value, string root, string baseDirectory, bool plugin,
        List<string>? dependencies = null, string? initialName = null)
    {
        var entries = new List<Entry>();
        var files = dependencies ?? [];
        var stack = new HashSet<string>(Execution.WorkspacePaths.PathComparer);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var directory = Path.GetFullPath(root);
        try
        {
            Read(value, directory, initialName, 0);
        }
        catch (Exception exception) when (exception is PermissionException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            throw new JsonException($"Invalid permission profile: {exception.Message}", exception);
        }
        return entries;

        void Read(JsonElement item, string parent, string? name, int depth)
        {
            if (depth > 32 || entries.Count >= 256)
                throw new JsonException("Permission declarations support up to 256 fragments and 32 levels.");
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    var relative = item.GetString();
                    if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
                        relative.Any(char.IsControl) || relative.IndexOfAny([':', '*', '?']) >= 0 ||
                        relative.Split('/', '\\').Contains("..") || files.Count >= 256)
                        throw new JsonException("Expected a confined relative permission file (maximum 256 references).");
                    var path = Path.GetFullPath(relative, parent);
                    var local = Path.GetRelativePath(directory, path);
                    if (Path.IsPathRooted(local) || local.Split(Path.DirectorySeparatorChar).Contains(".."))
                        throw new JsonException("Permission reference leaves its declaration root.");
                    var current = directory;
                    foreach (var segment in local.Split(Path.DirectorySeparatorChar))
                    {
                        current = Path.Combine(current, segment);
                        if (IsSymbolicLinkPath(current))
                            throw new JsonException("Permission references cannot follow symbolic links.");
                    }
                    if (!stack.Add(path)) throw new JsonException("Cyclic permission file reference.");
                    files.Add(path);
                    using (var document = JsonDocument.Parse(ReadFile(path), new JsonDocumentOptions { AllowDuplicateProperties = false }))
                        Read(document.RootElement, Path.GetDirectoryName(path) ?? directory, name, depth + 1);
                    stack.Remove(path);
                    break;
                case JsonValueKind.Array when item.GetArrayLength() > 0:
                    foreach (var fragment in item.EnumerateArray()) Read(fragment, parent, name, depth + 1);
                    break;
                case JsonValueKind.Object when name is null:
                    foreach (var property in item.EnumerateObject())
                    {
                        if (!names.Add(property.Name) || property.Name.Length is 0 or > 64 ||
                            property.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                            throw new JsonException("Invalid or duplicate permission set name.");
                        Read(property.Value, parent, property.Name, depth + 1);
                    }
                    break;
                case JsonValueKind.Object:
                    if (plugin) ValidatePluginPaths(item);
                    var set = item.Deserialize(PermissionJsonContext.Default.PermissionProfileSet)
                        ?? throw new JsonException("Expected a permission set.");
                    var layer = ToLayer(set, baseDirectory, plugin);
                    if (plugin && layer is { Kinds.Count: 0, EnvironmentDefaults.Count: 0 })
                        throw new JsonException("A permission profile must declare rules or environment defaults.");
                    if (set.Dynamic.HasValue && !plugin)
                        throw new JsonException("Only plugin permission sets can be published dynamically.");
                    var dynamicProfile = set.Dynamic == true;
                    if (entries.Any(entry => entry.Name == name && entry.Dynamic != dynamicProfile))
                        throw new JsonException("All fragments of a permission set must agree on dynamic activation.");
                    entries.Add(new Entry(name, layer, item.Clone(), dynamicProfile));
                    break;
                default:
                    throw new JsonException("Expected an inline object, a relative file or a non-empty list.");
            }
        }
    }

    private static void ValidatePluginPaths(JsonElement item)
    {
        foreach (var kind in Enum.GetValues<PermissionKind>())
        {
            if (!PermissionKinds.IsFilePathKind(kind) ||
                !item.TryGetProperty(PermissionKinds.GetName(kind), out var rules) ||
                rules.ValueKind != JsonValueKind.Object) continue;
            foreach (var field in rules.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var element in field.Value.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } path) continue;
                    if (path.Split('/', '\\').Contains("..") || path.StartsWith("//", StringComparison.Ordinal) ||
                        path.StartsWith(@"\\", StringComparison.Ordinal))
                        throw new JsonException("Plugin permission paths must be local and cannot contain parent segments.");
                }
            }
        }
    }

    internal static PermissionLayer ToLayer(PermissionProfileSet set, string? baseDirectory, bool plugin)
    {
        if (set.Platforms is { Length: 0 } || set.Platforms?.Any(static p => p is not ("macos" or "linux" or "windows")) == true)
            throw new JsonException("Invalid permission platforms.");
        var platform = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "windows";
        var applies = set.Platforms is null || set.Platforms.Contains(platform);
        var resolveBase = applies ? baseDirectory : null;

        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        AddKind(kinds, PermissionKind.Read, set.Read, resolveBase);
        AddKind(kinds, PermissionKind.Write, set.Write, resolveBase);
        AddKind(kinds, PermissionKind.Net, set.Net, resolveBase);
        AddKind(kinds, PermissionKind.Env, set.Env, resolveBase);
        AddKind(kinds, PermissionKind.Run, set.Run, resolveBase);
        AddKind(kinds, PermissionKind.Ffi, set.Ffi, resolveBase);
        AddKind(kinds, PermissionKind.Sys, set.Sys, resolveBase);
        AddKind(kinds, PermissionKind.Import, set.Import, resolveBase);
        AddKind(kinds, PermissionKind.Instructions, set.Instructions, resolveBase);
        AddKind(kinds, PermissionKind.UnixSocket, set.UnixSocket, resolveBase);
        AddKind(kinds, PermissionKind.MachLookup, set.MachLookup, resolveBase);
        if (plugin)
        {
            var normalizedBase = resolveBase is not null ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolveBase)) : null;
            foreach (var (kind, rules) in kinds)
            {
                if (!PermissionKinds.IsFilePathKind(kind)) continue;
                if (rules.AllowAll || rules.Allow.Concat(rules.Deny).Any(static value =>
                        Path.IsPathFullyQualified(value) && Path.GetPathRoot(value) == value))
                    throw new JsonException("Plugin file permissions must be bounded.");
                if (!applies) continue;
                foreach (var path in rules.Allow)
                {
                    if (path.Contains("${", StringComparison.Ordinal)) continue;
                    if (normalizedBase is not null && HasReparsePointWithinRoot(path, normalizedBase))
                        throw new JsonException("Plugin literal grants cannot traverse symbolic links inside the plugin root.");
                    if (kind is not (PermissionKind.Read or PermissionKind.Write)) continue;
                    if (IsSymbolicLinkPath(path))
                    {
                        if (set.Platforms is null)
                            throw new JsonException("Plugin literal grants require existing paths without symbolic links.");
                        continue;
                    }
                    if (!Path.Exists(path) && set.Platforms is null)
                        throw new JsonException("Plugin literal grants require existing paths without symbolic links.");
                }
            }
        }
        var scopes = set.Scopes is null ? (plugin ? PermissionScope.Process : PermissionScope.All) : PermissionScope.None;
        foreach (var scope in set.Scopes ?? [])
            scopes |= scope switch
            {
                "workspace" => PermissionScope.Workspace,
                "process" => PermissionScope.Process,
                "repl" => PermissionScope.Repl,
                "web" => PermissionScope.Web,
                _ => throw new JsonException("Unknown permission scope.")
            };
        if (scopes == PermissionScope.None) throw new JsonException("Empty permission scopes.");
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (set.Environment is not null)
        {
            foreach (var (key, value) in set.Environment)
            {
                if (!PermissionEnvironment.IsAllowedName(key) || value is null || value.Length > 2048 || value.Any(char.IsControl))
                    throw new JsonException("Invalid or protected environment default.");
                VariableTable.ValidateSyntax(value);
                if (!environment.TryAdd(key, value))
                    throw new JsonException($"Duplicate environment default '{key}'.");
            }
        }
        return new PermissionLayer
        {
            Kinds = kinds, Scopes = scopes, EnvironmentDefaults = environment,
            Applies = applies,
            PlatformSpecific = set.Platforms is not null
        };
    }

    internal static bool IsSymbolicLinkPath(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
            or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool HasReparsePointWithinRoot(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == "." ||
            relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            return false;

        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            if (segment.Length == 0) continue;
            current = Path.Combine(current, segment);
            if (IsSymbolicLinkPath(current)) return true;
        }
        return false;
    }

    private static void AddKind(
        Dictionary<PermissionKind, PermissionKindRules> kinds,
        PermissionKind kind,
        PermissionProfileKindRules? rules,
        string? baseDirectory)
    {
        if (rules is null) return;
        foreach (var pattern in (rules.Allow ?? []).Concat(rules.Deny ?? []))
        {
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 2048 || pattern.Any(char.IsControl))
                throw new JsonException("Invalid permission pattern.");
            VariableTable.ValidateSyntax(pattern);
        }

        var resolvePaths = PermissionKinds.IsFilePathKind(kind);
        var allowAll = rules.Allow is ["*"];
        var denyAll = rules.Deny is ["*"];
        RejectStrayWildcards(kind, rules.Allow, allowAll);
        RejectStrayWildcards(kind, rules.Deny, denyAll);
        var allow = allowAll ? [] : ResolveValues(rules.Allow, baseDirectory, resolvePaths);
        var deny = denyAll ? [] : ResolveValues(rules.Deny, baseDirectory, resolvePaths);
        if (!allowAll && !denyAll && allow.Count == 0 && deny.Count == 0) return;
        kinds[kind] = new PermissionKindRules
        {
            AllowAll = allowAll,
            DenyAll = denyAll,
            Allow = allow,
            Deny = deny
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

    private static IReadOnlyList<string> ResolveValues(string[]? values, string? baseDirectory, bool resolvePaths)
    {
        return resolvePaths && baseDirectory is not null ? ResolvePaths(values, baseDirectory) : values ?? [];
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
