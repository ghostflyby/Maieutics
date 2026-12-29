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
