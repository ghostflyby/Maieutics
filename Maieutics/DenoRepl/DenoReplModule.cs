using Maieutics.DenoExecution;

namespace Maieutics.DenoRepl;

internal sealed class DenoReplModule(DenoModuleCache cache, ITempRootPath tempRoot) : IDisposable
{
    private readonly Lazy<MaterializedModules> _modules =
        new(() => Materialize(cache.Root));

    private readonly Lock _gate = new();
    private Task? _warmup;

    internal Task StartWarmup(Func<Task> warm)
    {
        lock (_gate) return _warmup ??= warm();
    }

    internal Task WaitForWarmupAsync(CancellationToken cancellationToken)
    {
        Task? warmup;
        lock (_gate) warmup = _warmup;
        return warmup?.WaitAsync(cancellationToken) ?? Task.CompletedTask;
    }

    internal string ClientUrl => _modules.Value.ClientUrl;

    internal string MainUrl => _modules.Value.MainUrl;

    /// <summary>File URL of the REPL <em>process</em> entry (<c>process_main.ts</c>), the child
    /// module the plugin host derives via the internal actor runtime's <c>spawnProcess</c> (ADR 0020). It is
    /// materialized beside <c>deno.json</c>, so the host-derived child resolves its
    /// <c>@maieutics/plugin-sdk/actor</c> import through the config discovered upward from the entry
    /// module.</summary>
    internal string ProcessMainUrl => _modules.Value.ProcessMainUrl;

    internal string ConfigFile => _modules.Value.ConfigFile;

    // Deno prunes the workspace lock to the standalone REPL graph on first use.
    private readonly Lazy<string> _lockFile = new(() =>
    {
        var root = cache.Root;
        var folder = ApplicationPaths.CreateTempSubdirectory(tempRoot, "mc-repl-lock-");
        var path = Path.Combine(folder, "deno.lock");
        try
        {
            File.Copy(Path.Combine(root, "maieutics-deno-repl/deno.lock"), path);
            return path;
        }
        catch
        {
            Directory.Delete(folder, true);
            throw;
        }
    });

    internal string LockFile => _lockFile.Value;

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_lockFile.IsValueCreated && Path.GetDirectoryName(_lockFile.Value) is { } folder)
            Directory.Delete(folder, true);
    }

    internal string ModuleDirectory => _modules.Value.ModuleDirectory;

    private static MaterializedModules Materialize(string root)
    {
        return new MaterializedModules(
            new Uri(Path.Combine(root, "maieutics-repl-client/mod.ts")).AbsoluteUri,
            new Uri(Path.Combine(root, "maieutics-deno-repl/main.ts")).AbsoluteUri,
            new Uri(Path.Combine(root, "maieutics-deno-repl/process_main.ts")).AbsoluteUri,
            Path.Combine(root, "maieutics-deno-repl/deno.json"),
            root);
    }

    private sealed record MaterializedModules(
        string ClientUrl,
        string MainUrl,
        string ProcessMainUrl,
        string ConfigFile,
        string ModuleDirectory);
}
