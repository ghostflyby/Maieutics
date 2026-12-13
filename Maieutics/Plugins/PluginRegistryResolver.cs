namespace Maieutics.Plugins;

/// <summary>Retains successful toolchain locations across sequential host generations.
/// Manifests and approval inputs are always read again.</summary>
internal sealed class PluginRegistryResolver(
    Func<string, string, CancellationToken, Task<PluginRegistryDiscovery.NpmPackageInfo?>>? npm = null)
{
    private sealed record Context(string Executable, string Directory, string? Cache, string? Path,
        DateTime ProjectLock, DateTime WorkingLock);

    private sealed class Locations
    {
        internal Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        internal PluginRegistryDiscovery.NpmPackageInfo? Package { get; set; }
    }

    internal sealed record Result(PluginDescriptor? Descriptor, List<string> Diagnostics);

    private Context? _context;
    private Dictionary<PluginImportEntry, Locations> _locations = [];

    internal async Task<Result[]> ResolveAsync(PluginImportEntry[] entries, string executable, string root,
        CancellationToken cancellationToken)
    {
        var context = new Context(executable, Environment.CurrentDirectory,
            Environment.GetEnvironmentVariable("DENO_DIR"), Environment.GetEnvironmentVariable("PATH"),
            File.GetLastWriteTimeUtc(Path.Combine(root, "deno.lock")), File.GetLastWriteTimeUtc("deno.lock"));
        var locations = entries.Distinct().ToDictionary(entry => entry, entry =>
            context == _context && _locations.TryGetValue(entry, out var existing) ? existing : new Locations());
        var unique = locations.Keys.ToArray();
        var results = new Result[unique.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, unique.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var entry = unique[index];
                var cache = locations[entry];
                var diagnostics = new List<string>();

                async Task<string?> LocalAsync(string url, CancellationToken ct)
                {
                    if (cache.Files.TryGetValue(url, out var path) && File.Exists(path)) return path;
                    var resolved = await PluginRegistryDiscovery.DenoInfoLocalPathAsync(executable, url, ct)
                        .ConfigureAwait(false);
                    if (resolved is not null) cache.Files[url] = resolved;
                    return resolved;
                }

                async Task<PluginRegistryDiscovery.NpmPackageInfo?> PackageAsync(string deno, string value,
                    CancellationToken ct)
                {
                    if (cache.Package is { } package && Directory.Exists(package.LocalPath)) return package;
                    cache.Package = await (npm ?? PluginRegistryDiscovery.NpmPackageAsync)(deno, value, ct)
                        .ConfigureAwait(false);
                    return cache.Package;
                }

                var descriptor = entry.Value.StartsWith("jsr:", StringComparison.Ordinal)
                    ? await PluginRegistryDiscovery.TryLoadJsrAsync(entry.Key, entry.Value, executable, LocalAsync,
                        diagnostics, token).ConfigureAwait(false)
                    : await PluginRegistryDiscovery.TryLoadNpmAsync(entry.Key, entry.Value, executable, diagnostics,
                        token, PackageAsync).ConfigureAwait(false);
                results[index] = new Result(descriptor, diagnostics);
            }).ConfigureAwait(false);
        _locations = locations;
        _context = context;
        return results;
    }
}
