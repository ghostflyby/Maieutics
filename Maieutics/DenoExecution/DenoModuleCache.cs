using System.Security.Cryptography;
using System.Text;

namespace Maieutics.DenoExecution;

internal sealed class DenoModuleCache(
    IDenoRuntimeCachePath runtimeCachePath,
    IPluginImportsCachePath pluginImportsCachePath,
    IBundledAssets assets)
{
    private readonly Lazy<string> _modules = new(() => Extract(runtimeCachePath.DenoRuntimeCacheRoot, assets));

    internal string Root => _modules.Value;

    internal string StoreConfig(byte[] config) =>
        Path.Combine(Materialize(pluginImportsCachePath.PluginImportsCacheRoot,
            new Dictionary<string, byte[]> { ["deno.json"] = config }), "deno.json");

    private static string Extract(string directory, IBundledAssets assets)
    {
        var files = new Dictionary<string, Func<Stream>>(StringComparer.Ordinal);
        foreach (var name in assets.List("Deno/"))
        {
            var path = name["Deno/".Length..];
            if (path.Split('/')[0] is not ("maieutics-deno-repl" or "maieutics-plugin-host" or
                "maieutics-plugin-sdk" or "maieutics-runtime" or "shared" or "maieutics-repl-client" or
                "maieutics-builtin-plugins")) continue;
            files.Add(path, () => assets.OpenRead(name)
                ?? throw new InvalidOperationException($"Missing resource '{name}'."));
        }
        return Materialize(directory, files);
    }

    internal static string Materialize(string directory, IReadOnlyDictionary<string, byte[]> files) =>
        Materialize(directory, files.ToDictionary(static pair => pair.Key,
            static pair => (Func<Stream>)(() => new MemoryStream(pair.Value, writable: false)), StringComparer.Ordinal));

    private static string Materialize(string directory, IReadOnlyDictionary<string, Func<Stream>> files)
    {
        var digests = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, open) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Any(p => p is "" or "." or ".."))
                throw new InvalidDataException("Invalid module path.");
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData([0]);
            using var source = open();
            var digest = SHA256.HashData(source);
            digests.Add(path, digest);
            hash.AppendData(digest);
        }
        var key = Convert.ToHexString(hash.GetHashAndReset());
        var target = Path.Combine(directory, key);
        Directory.CreateDirectory(directory);
        using var gate = new Mutex(false, $"Maieutics-Deno-{key}");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("Deno cache is busy.");
        }
        catch (AbandonedMutexException)
        {
            // Ownership transferred after a writer exited. Validate its output below.
        }
        try
        {
            foreach (var stale in Directory.EnumerateDirectories(directory, $"{key}.tmp-*"))
            {
                if (!Guid.TryParseExact(Path.GetFileName(stale)[(key.Length + 5)..], "N", out _)) continue;
                try { Directory.Delete(stale, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (Directory.Exists(target))
            {
                if (IsComplete(target, digests)) return target;
                Directory.Move(target, $"{target}.tmp-{Guid.NewGuid():N}");
            }
            var staging = $"{target}.tmp-{Guid.NewGuid():N}";
            Directory.CreateDirectory(staging);
            foreach (var (path, open) in files)
            {
                var file = Path.Combine(staging, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file) ?? staging);
                using var source = open();
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                source.CopyTo(output);
            }
            if (!IsComplete(staging, digests))
                throw new IOException("Deno module sources changed during extraction.");
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    private static bool IsComplete(string target, IReadOnlyDictionary<string, byte[]> digests)
    {
        if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) return false;
        var pending = new Stack<string>();
        pending.Push(target);
        var count = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push(entry);
                    continue;
                }
                var path = Path.GetRelativePath(target, entry).Replace('\\', '/');
                if (!digests.TryGetValue(path, out var expected)) return false;
                using var source = File.OpenRead(entry);
                if (!SHA256.HashData(source).AsSpan().SequenceEqual(expected)) return false;
                count++;
            }
        }
        return count == digests.Count;
    }
}
