using System.Reflection;

namespace Maieutics;

/// <summary>
///     Service boundary for reading packaged runtime assets (Web UI, output renderer, Deno
///     runtime modules, and built-in skills) from either an external <c>share/maieutics</c>
///     directory or embedded assembly resources.
/// </summary>
internal interface IBundledAssets
{
    Stream? OpenRead(string logicalPath);

    IReadOnlyList<string> List(string prefix);
}

/// <summary>
///     Resolves packaged runtime assets from the injected <see cref="IShareRootPath" /> with
///     per-file fallback to embedded assembly resources.
/// </summary>
internal sealed class BundledAssets(IShareRootPath shareRoot) : IBundledAssets
{
    private const string RelativeShareDirectory = "share/maieutics";

    private readonly string? _externalRoot = shareRoot.ShareRoot;
    private readonly Assembly _assembly = typeof(BundledAssets).Assembly;

    public Stream? OpenRead(string logicalPath) =>
        OpenRead(logicalPath, _externalRoot, _assembly);

    public IReadOnlyList<string> List(string prefix) =>
        List(prefix, _externalRoot, _assembly);

    internal static Stream? OpenRead(string logicalPath, string? externalRoot, Assembly assembly)
    {
        if (!IsValidLogicalPath(logicalPath))
            throw new InvalidDataException($"Invalid bundled asset path '{logicalPath}'.");

        if (externalRoot is not null && TryResolveExternalFile(externalRoot, logicalPath) is { } filePath)
            return File.OpenRead(filePath);

        return assembly.GetManifestResourceStream(logicalPath);
    }

    internal static IReadOnlyList<string> List(string prefix, string? externalRoot, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var trimmedPrefix = prefix.TrimEnd('/');
        if (!string.IsNullOrEmpty(trimmedPrefix) && !IsValidLogicalPath(trimmedPrefix))
            throw new InvalidDataException($"Invalid bundled asset prefix '{prefix}'.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (externalRoot is not null)
        {
            var searchRoot = string.IsNullOrEmpty(trimmedPrefix)
                ? externalRoot
                : Path.Combine(externalRoot, trimmedPrefix.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(searchRoot))
            {
                var fullRoot = Path.GetFullPath(externalRoot);
                foreach (var file in Directory.EnumerateFiles(searchRoot, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                    if (relative.StartsWith(prefix, StringComparison.Ordinal))
                        names.Add(relative);
                }
            }
        }

        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                names.Add(name);
        }

        var sorted = names.ToArray();
        Array.Sort(sorted, StringComparer.Ordinal);
        return sorted;
    }

    internal static string? ResolveExternalRoot(
        string? configuredShareDir,
        string? processPath,
        string? baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredShareDir) && Path.IsPathRooted(configuredShareDir))
        {
            var full = Path.GetFullPath(configuredShareDir);
            if (Directory.Exists(full))
                return full;
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var realDirectory = TryResolveRealDirectory(processPath);
            if (realDirectory is not null)
                AddShareCandidates(candidates, realDirectory);
            var rawDirectory = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(rawDirectory) &&
                !string.Equals(rawDirectory, realDirectory, StringComparison.Ordinal))
                AddShareCandidates(candidates, rawDirectory);
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory))
            AddShareCandidates(candidates, baseDirectory);

        foreach (var candidate in candidates)
        {
            if (IsAssetShareRoot(candidate))
                return candidate;
        }

        return null;
    }

    private static void AddShareCandidates(List<string> candidates, string directory)
    {
        var full = Path.GetFullPath(directory);
        // Prefer standard Unix / Homebrew layout (<prefix>/bin/maieutics -> <prefix>/share/maieutics),
        // then side-by-side portable layout (<dir>/share/maieutics).
        var parent = Directory.GetParent(full)?.FullName;
        if (parent is not null)
            AddUnique(candidates, Path.GetFullPath(Path.Combine(parent, RelativeShareDirectory)));
        AddUnique(candidates, Path.GetFullPath(Path.Combine(full, RelativeShareDirectory)));
    }

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }

    private static string? TryResolveRealDirectory(string executablePath)
    {
        try
        {
            var resolved = File.ResolveLinkTarget(executablePath, returnFinalTarget: true);
            var targetPath = resolved?.FullName ?? Path.GetFullPath(executablePath);
            return Path.GetDirectoryName(targetPath);
        }
        catch (IOException)
        {
            return Path.GetDirectoryName(executablePath);
        }
        catch (UnauthorizedAccessException)
        {
            return Path.GetDirectoryName(executablePath);
        }
    }

    private static bool IsAssetShareRoot(string directory) =>
        Directory.Exists(directory) &&
        (Directory.Exists(Path.Combine(directory, "Browser")) ||
         Directory.Exists(Path.Combine(directory, "Deno")) ||
         Directory.Exists(Path.Combine(directory, "Skills")));

    private static string? TryResolveExternalFile(string externalRoot, string logicalPath)
    {
        var fullRoot = Path.GetFullPath(externalRoot);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, logicalPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(rootPrefix, StringComparison.Ordinal))
            return null;
        return File.Exists(candidate) ? candidate : null;
    }

    private static bool IsValidLogicalPath(string logicalPath)
    {
        if (string.IsNullOrWhiteSpace(logicalPath) ||
            logicalPath.Contains('\\') ||
            Path.IsPathRooted(logicalPath))
            return false;

        foreach (var segment in logicalPath.Split('/'))
        {
            if (segment is "" or "." or "..")
                return false;
        }

        return true;
    }
}
