using System.Security.Cryptography;
using System.Text;

namespace Maieutics.DenoExecution;

internal sealed class DenoModuleCache(ApplicationPaths paths)
{
    internal static DenoModuleCache Default { get; } = new(ApplicationPaths.Resolve());
    private readonly Lazy<string> _modules = new(() => Extract(Path.Combine(paths.CacheRoot, "runtime")));

    internal string Root => _modules.Value;

    /// <summary>Rebuildable cache directory for compiled presenter component bundles.</summary>
    internal string PresenterComponentRoot => Path.Combine(paths.CacheRoot, "plugin-components");

    internal string StoreConfig(byte[] config) =>
        Path.Combine(Materialize(Path.Combine(paths.CacheRoot, "plugin-imports"),
            new Dictionary<string, byte[]> { ["deno.json"] = config }), "deno.json");

    private static string Extract(string directory)
    {
        var assembly = typeof(DenoModuleCache).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith("Deno/", StringComparison.Ordinal)) continue;
            var path = name["Deno/".Length..];
            if (path.Split('/')[0] is not ("maieutics-deno-repl" or "maieutics-plugin-host" or
                "maieutics-plugin-sdk" or "maieutics-runtime" or "shared" or "maieutics-repl-client" or
                "maieutics-builtin-plugins")) continue;
            using var source = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Missing resource '{name}'.");
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            files.Add(path, buffer.ToArray());
        }
        return Materialize(directory, files);
    }

    internal static string Materialize(string directory, IReadOnlyDictionary<string, byte[]> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, bytes) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Any(p => p is "" or "." or ".."))
                throw new InvalidDataException("Invalid module path.");
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData([0]);
            hash.AppendData(SHA256.HashData(bytes));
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
                if (IsComplete(target, files)) return target;
                Directory.Move(target, $"{target}.tmp-{Guid.NewGuid():N}");
            }
            var staging = $"{target}.tmp-{Guid.NewGuid():N}";
            Directory.CreateDirectory(staging);
            foreach (var (path, bytes) in files)
            {
                var file = Path.Combine(staging, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file) ?? staging);
                File.WriteAllBytes(file, bytes);
            }
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    private static bool IsComplete(string target, IReadOnlyDictionary<string, byte[]> files)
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
                if (!files.TryGetValue(path, out var expected) || new FileInfo(entry).Length != expected.Length ||
                    !File.ReadAllBytes(entry).AsSpan().SequenceEqual(expected)) return false;
                count++;
            }
        }
        return count == files.Count;
    }
}
