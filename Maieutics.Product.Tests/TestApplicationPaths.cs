using Maieutics.Control;
using Maieutics.DenoExecution;

namespace Maieutics.Product.Tests;

internal static class TestApplicationPaths
{
    private static readonly Lazy<ApplicationPaths> DefaultPaths = new(() => ApplicationPaths.Resolve());
    private static readonly Lazy<IBundledAssets> DefaultAssets = new(() => new BundledAssets(Default));
    private static readonly Lazy<DenoModuleCache> DefaultModuleCache = new(() => new DenoModuleCache(Default, Default, BundledAssets));

    internal static ApplicationPaths Default => DefaultPaths.Value;
    internal static IBundledAssets BundledAssets => DefaultAssets.Value;
    internal static DenoModuleCache DenoModuleCache => DefaultModuleCache.Value;

    /// <summary>Creates a test control socket path: uses <see cref="IRuntimeRootPath" /> on Unix
    /// and a short socket file under <see cref="ITempRootPath" /> on Windows (where
    /// <c>RuntimeRoot</c> is null because production uses named pipes, while test hosts still bind
    /// <c>ListenUnixSocket</c>).</summary>
    internal static string CreateControlSocketPath() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(ApplicationPaths.EnsureTempRoot(Default), $"c-{Guid.NewGuid():N}"[..10] + ".sock")
            : ReplControlHost.CreateSocketPath(Default);

    internal static ApplicationPaths Isolated(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        return new ApplicationPaths(
            DataRoot: Path.Combine(fullRoot, "data"),
            CacheRoot: Path.Combine(fullRoot, "cache"),
            RuntimeRoot: OperatingSystem.IsWindows() ? null : Path.Combine(fullRoot, "run"),
            TempRoot: Path.Combine(fullRoot, "tmp"),
            ConfiguredConfigRoot: Path.Combine(fullRoot, "config"),
            ShareRoot: Default.ShareRoot,
            UserSkillsRoot: Path.Combine(fullRoot, "skills"));
    }
}
