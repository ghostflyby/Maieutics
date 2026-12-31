using System.Collections.Concurrent;
using Maieutics.Configuration;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

public sealed class DenoStartupTests
{
    [Fact(Timeout = 30_000)]
    public async Task ConcurrentReadersReuseCompleteTreesAndRecoverInterruptedWrites()
    {
        await using var area = TempArea.Create("runtime-cache");
        var areaPath = area.Path;
        var files = new Dictionary<string, byte[]> { ["pkg/main.ts"] = [1, 2], ["pkg/lib.ts"] = [3] };
        string Load() => DenoModuleCache.Materialize(areaPath, files);
        var paths = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(Load, TestContext.Current.CancellationToken)));
        var root = Assert.Single(paths.Distinct());
        var entry = Path.Combine(root, "pkg/main.ts");
        var sibling = Path.Combine(root, "pkg/lib.ts");
        File.SetLastWriteTimeUtc(entry, DateTime.UnixEpoch);
        var stamp = File.GetLastWriteTimeUtc(entry);
        var stale = $"{root}.tmp-{Guid.NewGuid():N}";
        Directory.CreateDirectory(stale);
        Assert.Equal(root, Load());
        Assert.False(Directory.Exists(stale));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(entry));
        File.WriteAllBytes(entry, [2, 1]);
        Assert.Equal(root, Load());
        Assert.Equal(files["pkg/main.ts"], File.ReadAllBytes(entry));
        File.Delete(sibling);
        Assert.Equal(root, Load());
        Assert.Equal(files["pkg/main.ts"], File.ReadAllBytes(entry));
        Assert.Equal(files["pkg/lib.ts"], File.ReadAllBytes(sibling));
        files["pkg/lib.ts"] = [4];
        Assert.NotEqual(root, Load());
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(sibling));
    }

    [Fact]
    public void FreshHostsReuseEmbeddedSourcesAndRetireOnlyTheirOwnLocks()
    {
        using var area = TempArea.Create("embedded-runtime");
        var paths = ApplicationPaths.Resolve() with { CacheRoot = area.Path };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = new DenoModuleCache(paths, paths, TestApplicationPaths.BundledAssets);
        var root = first.Root;
        var cold = clock.Elapsed;
        clock.Restart();
        var next = new DenoModuleCache(paths, paths, TestApplicationPaths.BundledAssets);
        Assert.Equal(root, next.Root);
        TestContext.Current.TestOutputHelper?.WriteLine($"Embedded sources cold {cold}, warm {clock.Elapsed}");
        using var second = new DenoReplModule(next, paths);
        string path;
        using (var repl = new DenoReplModule(first, paths))
        {
            path = repl.LockFile;
            Assert.NotEqual(path, second.LockFile);
            Assert.True(File.Exists(path));
        }
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(second.LockFile));
        Assert.True(File.Exists(second.ConfigFile));
    }

    [Fact]
    public void WorkspaceImportsDoNotModifySharedModules()
    {
        var left = new PluginHostModule(TestApplicationPaths.DenoModuleCache);
        var right = new PluginHostModule(TestApplicationPaths.DenoModuleCache);
        using var repl = new DenoReplModule(TestApplicationPaths.DenoModuleCache, TestApplicationPaths.Default);
        Assert.Equal(repl.ModuleDirectory, left.ModuleDirectory);
        left.WriteRootConfig([new("dep", "npm:one")]);
        var original = File.ReadAllText(left.ConfigFile);
        right.WriteRootConfig([new("dep", "npm:two")]);
        Assert.NotEqual(left.ConfigFile, right.ConfigFile);
        Assert.Equal(original, File.ReadAllText(left.ConfigFile));
        Assert.False(File.Exists(Path.Combine(left.ModuleDirectory, "deno.json")));
    }

    [Fact(Timeout = 30_000)]
    public async Task DiscoveryBoundsParallelQueriesAndInvalidatesChangedInputs()
    {
        await using var area = TempArea.Create("registry");
        var areaPath = area.Path;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queries = new ConcurrentQueue<string>();
        var token = TestContext.Current.CancellationToken;
        var resolver = new PluginRegistryResolver(async (_, name, ct) =>
        {
            queries.Enqueue(name);
            if (queries.Count >= 4) started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new PluginRegistryDiscovery.NpmPackageInfo(name, "1.0.0", areaPath);
        });
        var entries = Enumerable.Range(0, 6).Select(i => new PluginImportEntry($"p{i}", $"npm:p{i}@1", false)).ToArray();
        Task<PluginRegistryResolver.Result[]> Scan() => resolver.ResolveAsync(entries, "deno", areaPath, token);
        var first = Scan();
        await started.Task.WaitAsync(token);
        var beforeRelease = queries.Count;
        release.TrySetResult();
        var results = await first;
        Assert.Equal(4, beforeRelease);
        for (var i = 0; i < entries.Length; i++)
            Assert.Contains(entries[i].Value, Assert.Single(results[i].Diagnostics));
        Assert.Equal(entries.Select(entry => entry.Value).Order(), queries.Order());
        queries.Clear();
        await Scan();
        Assert.Empty(queries);
        entries[0] = entries[0] with { Value = "npm:p0@2" };
        await Scan();
        Assert.Equal(entries[0].Value, Assert.Single(queries));
        queries.Clear();
        await File.WriteAllTextAsync(Path.Combine(areaPath, "deno.lock"), "{}", token);
        await Scan();
        Assert.Equal(entries.Select(entry => entry.Value).Order(), queries.Order());
    }

    [Fact(Timeout = 10_000)]
    public async Task ConcurrentWarmupRequestsShareOneTask()
    {
        using var modules = new DenoReplModule(TestApplicationPaths.DenoModuleCache, TestApplicationPaths.Default);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = modules.StartWarmup(() => completion.Task);
        Assert.Same(task, modules.StartWarmup(() => throw new InvalidOperationException()));
        using var cancellation = new CancellationTokenSource();
        var wait = task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(task.IsCompleted);
        completion.SetResult();
        await task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigurationWatchSurvivesAtomicReplacement(bool polling)
    {
        await using var area = TempArea.Create("config-watch");
        var path = Path.Combine(area.Path, "maieutics.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "{}", token);
        using var provider = MaieuticsConfigurationFileProvider.Create(path, polling);
        if (!polling && provider.Provider is Microsoft.Extensions.FileProviders.PhysicalFileProvider physical)
            Assert.False(physical.UsePollingFileWatcher);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = provider.Provider.Watch(provider.RelativePath)
            .RegisterChangeCallback(_ => changed.TrySetResult(), null);
        await File.WriteAllTextAsync(path + ".new", """{"Maieutics": {}}""", token);
        File.Move(path + ".new", path, true);
        await changed.Task.WaitAsync(token);
    }
}
