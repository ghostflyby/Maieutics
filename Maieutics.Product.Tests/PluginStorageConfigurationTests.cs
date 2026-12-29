using System.Text.Json;
using Maieutics.Compatibility;
using Maieutics.DenoRepl;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Maieutics.Secrets;
using Maieutics.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class PluginStorageConfigurationTests
{
    // —— ApplicationPaths (platform root resolution, CLI > Env > default overrides, narrow interfaces) ——

    [Theory]
    [InlineData(true, false, @"C:\Users\u\AppData\Local", @"C:\Users\u\AppData\Roaming", null, "/Users/u",
        "C:/Users/u/AppData/Local/Maieutics")]
    [InlineData(false, true, "", "/Users/u/Library/Application Support", null, "/Users/u",
        "/Users/u/Library/Application Support/Maieutics")]
    [InlineData(false, false, "", "/home/u/.config", "/xdg/data", "/home/u",
        "/xdg/data/Maieutics")]
    [InlineData(false, false, "", "/home/u/.config", "relative/path", "/home/u",
        "/home/u/.local/share/Maieutics")]
    [InlineData(false, false, "", "/home/u/.config", null, "/home/u",
        "/home/u/.local/share/Maieutics")]
    public void ResolvesThePlatformDataRoot(
        bool isWindows,
        bool isMacOs,
        string localApplicationData,
        string applicationData,
        string? xdgDataHome,
        string userProfile,
        string expected)
    {
        var root = ApplicationPaths.ResolveDataRoot(
            isWindows,
            isMacOs,
            localApplicationData,
            applicationData,
            xdgDataHome,
            userProfile);
        BeSamePath(root, expected);
    }

    [Fact]
    public void DerivesLegacyAndAgentPathsFromTheDataRoot()
    {
        // The resolved data root already carries the product segment (<base>/Maieutics).
        var paths = new ApplicationPaths("/base/Maieutics", "/cache/Maieutics", "/run/Maieutics", "/tmp/Maieutics", "/cfg/Maieutics");
        BeSamePath(paths.ConfigRoot, "/cfg/Maieutics");
        BeSamePath(paths.PluginsRoot, "/cfg/Maieutics/plugins");
        BeSamePath(paths.PluginDataRoot, "/base/Maieutics/plugin-data");
        BeSamePath(paths.PluginApprovalsPath, "/base/Maieutics/plugin-approvals.json");
        BeSamePath(paths.PluginsLockPath, "/base/Maieutics/plugins.lock.json");
        BeSamePath(paths.EndpointProbesPath, "/base/Maieutics/endpoint-probes.json");
        BeSamePath(paths.CredentialsRoot, "/base/Maieutics/credentials");
        BeSamePath(paths.ChatGptAccountsPath, "/base/Maieutics/credentials/chatgpt-accounts.json");
        BeSamePath(paths.SecretsRoot, "/base/Maieutics/secrets");
        BeSamePath(paths.AgentRoot, "/base/Maieutics/agent");
        BeSamePath(paths.AgentFamiliesRoot, "/base/Maieutics/agent/families");
        BeSamePath(paths.AgentViewSessionsRoot, "/base/Maieutics/agent/view/sessions");
        BeSamePath(paths.AgentObjectsRoot, "/base/Maieutics/agent/objects");
        BeSamePath(paths.AgentStagingRoot, "/base/Maieutics/agent/objects/.staging");
        BeSamePath(paths.AgentMemoryPath, "/base/Maieutics/agent/memory.json");
        BeSamePath(paths.AgentCheckpointsPath, "/base/Maieutics/agent/checkpoints.db");
        BeSamePath(paths.WorkspacesRoot, "/base/Maieutics/workspaces");
        BeSamePath(paths.OutputRendererStagingRoot, "/tmp/Maieutics/rendering");
        BeSamePath(paths.OutputRendererDenoCacheRoot, "/cache/Maieutics/output-renderer/deno");
        BeSamePath(paths.DenoRuntimeCacheRoot, "/cache/Maieutics/runtime");
        BeSamePath(paths.PluginImportsCacheRoot, "/cache/Maieutics/plugin-imports");
        BeSamePath(paths.PresenterComponentCacheRoot, "/cache/Maieutics/plugin-components");
    }

    [Theory]
    [InlineData(true, false, @"C:\Users\u\AppData\Roaming", null, "/Users/u",
        "C:/Users/u/AppData/Roaming/Maieutics")]
    [InlineData(false, true, "/Users/u/Library/Application Support", null, "/Users/u",
        "/Users/u/Library/Application Support/Maieutics")]
    [InlineData(false, false, "/home/u/.config", "/xdg/config", "/home/u",
        "/xdg/config/Maieutics")]
    [InlineData(false, false, "/home/u/.config", "relative/config", "/home/u",
        "/home/u/.config/Maieutics")]
    [InlineData(false, false, "", null, "/home/u",
        "/home/u/.config/Maieutics")]
    public void ResolvesThePlatformConfigRoot(
        bool isWindows,
        bool isMacOs,
        string applicationData,
        string? xdgConfigHome,
        string userProfile,
        string expected)
    {
        var root = ApplicationPaths.ResolveConfigRoot(
            isWindows,
            isMacOs,
            applicationData,
            xdgConfigHome,
            userProfile);
        BeSamePath(root, expected);
    }

    [Theory]
    [InlineData(true, false, @"C:\Users\u\AppData\Local", null, "/Users/u",
        "C:/Users/u/AppData/Local/Maieutics/cache")]
    [InlineData(false, true, "", null, "/Users/u",
        "/Users/u/Library/Caches/Maieutics")]
    [InlineData(false, false, "", "/xdg/cache", "/home/u",
        "/xdg/cache/Maieutics")]
    [InlineData(false, false, "", "relative/cache", "/home/u",
        "/home/u/.cache/Maieutics")]
    [InlineData(false, false, "", null, "/home/u",
        "/home/u/.cache/Maieutics")]
    public void ResolvesThePlatformCacheRoot(
        bool isWindows,
        bool isMacOs,
        string localApplicationData,
        string? xdgCacheHome,
        string userProfile,
        string expected)
    {
        var root = ApplicationPaths.ResolveCacheRoot(
            isWindows,
            isMacOs,
            localApplicationData,
            xdgCacheHome,
            userProfile);
        BeSamePath(root, expected);
    }

    [Theory]
    [InlineData(true, null, "/tmp", "u",
        null)]
    [InlineData(false, "/run/user/1000", "/tmp", "u",
        "/run/user/1000/Maieutics")]
    [InlineData(false, "relative/run", "/tmp", "u",
        "/tmp/Maieutics-runtime-u")]
    [InlineData(false, null, "/tmp", "u",
        "/tmp/Maieutics-runtime-u")]
    public void ResolvesThePlatformRuntimeRoot(
        bool isWindows,
        string? xdgRuntimeDir,
        string tempPath,
        string userName,
        string? expected)
    {
        var root = ApplicationPaths.ResolveRuntimeRoot(
            isWindows,
            xdgRuntimeDir,
            tempPath,
            userName);
        if (expected is null)
        {
            Assert.Null(root);
            return;
        }

        BeSamePath(root!, expected);
    }

    [Fact]
    public void CliArgumentsOverrideEnvironmentVariablesForAllStorageRoots()
    {
        using var area = TempArea.Create("storage-precedence");
        var envRoot = Path.Combine(area.Path, "env");
        var cliRoot = Path.Combine(area.Path, "cli");
        var envShare = Path.Combine(envRoot, "share");
        var cliShare = Path.Combine(cliRoot, "share");
        Directory.CreateDirectory(envShare);
        Directory.CreateDirectory(cliShare);

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MAIEUTICS_CONFIG_DIR"] = Path.Combine(envRoot, "config"),
            ["MAIEUTICS_PLUGINS_ROOT"] = Path.Combine(envRoot, "plugins"),
            ["MAIEUTICS_DATA_DIR"] = Path.Combine(envRoot, "data"),
            ["MAIEUTICS_CACHE_DIR"] = Path.Combine(envRoot, "cache"),
            ["MAIEUTICS_RUNTIME_DIR"] = Path.Combine(envRoot, "run"),
            ["MAIEUTICS_TEMP_DIR"] = Path.Combine(envRoot, "tmp"),
            ["MAIEUTICS_SHARE_DIR"] = envShare,
            ["MAIEUTICS_PLUGIN_APPROVALS"] = Path.Combine(envRoot, "approvals.json"),
            ["MAIEUTICS_LOG_DIR"] = Path.Combine(envRoot, "logs"),
            ["MAIEUTICS_USER_SKILLS_DIR"] = Path.Combine(envRoot, "skills"),
        };

        var fromEnv = ApplicationPaths.Resolve(
            [],
            key => env.GetValueOrDefault(key),
            area.Path,
            null,
            area.Path,
            out var envIsCustomDataRoot);

        Assert.True(envIsCustomDataRoot);
        BeSamePath(fromEnv.ConfigRoot, Path.Combine(envRoot, "config"));
        BeSamePath(fromEnv.PluginsRoot, Path.Combine(envRoot, "plugins"));
        BeSamePath(fromEnv.DataRoot, Path.Combine(envRoot, "data"));
        BeSamePath(fromEnv.CacheRoot, Path.Combine(envRoot, "cache"));
        BeSamePath(fromEnv.TempRoot, Path.Combine(envRoot, "tmp"));
        Assert.NotNull(fromEnv.ShareRoot);
        BeSamePath(fromEnv.ShareRoot, envShare);
        BeSamePath(fromEnv.PluginApprovalsPath, Path.Combine(envRoot, "approvals.json"));
        Assert.NotNull(fromEnv.LogDirectory);
        BeSamePath(fromEnv.LogDirectory, Path.Combine(envRoot, "logs"));
        Assert.NotNull(fromEnv.UserSkillsRoot);
        BeSamePath(fromEnv.UserSkillsRoot, Path.Combine(envRoot, "skills"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotNull(fromEnv.RuntimeRoot);
            BeSamePath(fromEnv.RuntimeRoot, Path.Combine(envRoot, "run"));
        }

        string[] args =
        [
            "--config-dir", Path.Combine(cliRoot, "config"),
            "--plugins-dir", Path.Combine(cliRoot, "plugins"),
            "--data-dir", Path.Combine(cliRoot, "data"),
            "--cache-dir", Path.Combine(cliRoot, "cache"),
            "--runtime-dir", Path.Combine(cliRoot, "run"),
            "--temp-dir", Path.Combine(cliRoot, "tmp"),
            "--share-dir", cliShare,
            "--plugin-approvals", Path.Combine(cliRoot, "approvals.json"),
            "--log-dir", Path.Combine(cliRoot, "logs"),
            "--user-skills-dir", Path.Combine(cliRoot, "skills"),
        ];

        var fromCli = ApplicationPaths.Resolve(
            args,
            key => env.GetValueOrDefault(key),
            area.Path,
            null,
            area.Path,
            out var cliIsCustomDataRoot);

        Assert.True(cliIsCustomDataRoot);
        BeSamePath(fromCli.ConfigRoot, Path.Combine(cliRoot, "config"));
        BeSamePath(fromCli.PluginsRoot, Path.Combine(cliRoot, "plugins"));
        BeSamePath(fromCli.DataRoot, Path.Combine(cliRoot, "data"));
        BeSamePath(fromCli.CacheRoot, Path.Combine(cliRoot, "cache"));
        BeSamePath(fromCli.TempRoot, Path.Combine(cliRoot, "tmp"));
        Assert.NotNull(fromCli.ShareRoot);
        BeSamePath(fromCli.ShareRoot, cliShare);
        BeSamePath(fromCli.PluginApprovalsPath, Path.Combine(cliRoot, "approvals.json"));
        Assert.NotNull(fromCli.LogDirectory);
        BeSamePath(fromCli.LogDirectory, Path.Combine(cliRoot, "logs"));
        Assert.NotNull(fromCli.UserSkillsRoot);
        BeSamePath(fromCli.UserSkillsRoot, Path.Combine(cliRoot, "skills"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotNull(fromCli.RuntimeRoot);
            BeSamePath(fromCli.RuntimeRoot, Path.Combine(cliRoot, "run"));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task HostDiResolvesEveryNarrowPathInterfaceAndBundledAssetsFromOneInstance()
    {
        await using var area = TempArea.Create("storage-di");
        var root = area.Path;
        var configDir = Path.Combine(root, "config");
        var configPath = Path.Combine(configDir, "maieutics.json");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(configPath, "{}", TestContext.Current.CancellationToken);

        var runDir = OperatingSystem.IsWindows()
            ? Path.Combine(root, "run")
            : Path.Combine("/tmp", $"mc-di-{Guid.NewGuid():N}"[..16]);

        string[] args =
        [
            "--config", configPath,
            "--config-dir", configDir,
            "--plugins-dir", Path.Combine(root, "plugins"),
            "--data-dir", Path.Combine(root, "data"),
            "--cache-dir", Path.Combine(root, "cache"),
            "--runtime-dir", runDir,
            "--temp-dir", Path.Combine(root, "tmp"),
            "--plugin-approvals", Path.Combine(root, "approvals.json"),
            "--log-dir", Path.Combine(root, "logs"),
            "--user-skills-dir", Path.Combine(root, "skills"),
        ];

        try
        {
            var builder = MaieuticsHost.CreateApplicationBuilder(args);
            await using var app = builder.Build();
            var services = app.Services;

            var dataRoot = services.GetRequiredService<IDataRootPath>();
            Assert.Same(dataRoot, services.GetRequiredService<IConfigRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPluginsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<ICacheRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IRuntimeRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<ITempRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IShareRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<ILogDirectoryPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IUserSkillsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPluginDataRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPluginApprovalsPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPluginsLockPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IEndpointProbesPath>());
            Assert.Same(dataRoot, services.GetRequiredService<ICredentialsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IChatGptAccountsPath>());
            Assert.Same(dataRoot, services.GetRequiredService<ISecretsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentFamiliesRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentViewSessionsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentObjectsRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentStagingRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentMemoryPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IAgentCheckpointsPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IWorkspacesRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IOutputRendererStagingRootPath>());
            Assert.Same(dataRoot, services.GetRequiredService<IOutputRendererDenoCachePath>());
            Assert.Same(dataRoot, services.GetRequiredService<IDenoRuntimeCachePath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPluginImportsCachePath>());
            Assert.Same(dataRoot, services.GetRequiredService<IPresenterComponentCachePath>());

            Assert.Null(services.GetService<ApplicationPaths>());
            Assert.IsType<BundledAssets>(services.GetRequiredService<IBundledAssets>());
            var lockStore = services.GetRequiredService<PluginLockStore>();
            BeSamePath(lockStore.Path, Path.Combine(root, "data", "plugins.lock.json"));
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) TempArea.DeleteTree(runDir);
        }
    }

    [Fact]
    public void CreateUnixSocketPathUsesRuntimeRootAndEnforcesLengthBudget()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix domain socket paths apply only on Unix platforms.");

        using var area = TempArea.Create("runtime-sock");
        var runDir = Path.Combine("/tmp", $"mc-rt-{Guid.NewGuid():N}"[..16]);
        try
        {
            var paths = new ApplicationPaths(area.Path, area.Path, runDir, area.Path);
            var socketPath = ApplicationPaths.CreateUnixSocketPath(paths, "c");

            Assert.True(Directory.Exists(runDir));
            var socketParent = Path.GetDirectoryName(socketPath);
            Assert.NotNull(socketParent);
            BeSamePath(socketParent, runDir);
            Assert.StartsWith("c-", Path.GetFileName(socketPath));
            Assert.EndsWith(".sock", socketPath);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(runDir));
            }
        }
        finally
        {
            TempArea.DeleteTree(runDir);
        }

        var tooLongRuntime = Path.Combine(area.Path, new string('a', 110));
        var tooLongPaths = new ApplicationPaths(area.Path, area.Path, tooLongRuntime, area.Path);
        var error = Assert.Throws<InvalidOperationException>(() => ApplicationPaths.CreateUnixSocketPath(tooLongPaths, "c"));
        Assert.Contains("MAIEUTICS_RUNTIME_DIR", error.Message);
    }

    [Theory]
    [InlineData(true, @"C:\Users\u\AppData\Local\Temp", "u",
        "C:/Users/u/AppData/Local/Temp/Maieutics")]
    [InlineData(false, "/tmp", "alice",
        "/tmp/Maieutics-temp-alice")]
    public void ResolvesThePlatformTempRoot(
        bool isWindows,
        string tempPath,
        string userName,
        string expected)
    {
        var root = ApplicationPaths.ResolveTempRoot(isWindows, tempPath, userName);
        BeSamePath(root, expected);
    }

    [Fact]
    public void CreateUnixSocketPathRejectsExistingUnsafeRuntimeDirectoryWithoutModifyingItsPermissions()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix directory modes and symlinks apply only on Unix platforms.");

        var sharedDir = Path.Combine("/tmp", $"mc-sh-{Guid.NewGuid():N}"[..16]);
        var linkPath = Path.Combine("/tmp", $"mc-lk-{Guid.NewGuid():N}"[..16]);
        try
        {
            Directory.CreateDirectory(sharedDir);
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode sharedSticky =
                    UnixFileMode.StickyBit |
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(sharedDir, sharedSticky);

                var sharedPaths = new ApplicationPaths(sharedDir, sharedDir, sharedDir, sharedDir);
                var error = Assert.Throws<InvalidOperationException>(() =>
                    ApplicationPaths.CreateUnixSocketPath(sharedPaths, "c"));
                Assert.Contains("unsafe permissions", error.Message);
                Assert.Equal(sharedSticky, File.GetUnixFileMode(sharedDir));

                var privateTarget = Path.Combine("/tmp", $"mc-pt-{Guid.NewGuid():N}"[..16]);
                try
                {
                    Directory.CreateDirectory(privateTarget,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    Directory.CreateSymbolicLink(linkPath, privateTarget);
                    var linkPaths = new ApplicationPaths(sharedDir, sharedDir, linkPath, sharedDir);
                    var linkError = Assert.Throws<InvalidOperationException>(() =>
                        ApplicationPaths.CreateUnixSocketPath(linkPaths, "c"));
                    Assert.Contains("symbolic link", linkError.Message);
                }
                finally
                {
                    TempArea.DeleteTree(privateTarget);
                }
            }
        }
        finally
        {
            if (new FileInfo(linkPath).LinkTarget is not null) File.Delete(linkPath);
            TempArea.DeleteTree(sharedDir);
        }
    }

    [Fact]
    public void CreateTempSubdirectoryEnforcesOwnerOnlyPermissionsAndValidatesTempRoot()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix directory modes apply only on Unix platforms.");

        using var area = TempArea.Create("temp-perms");
        var tempRoot = Path.Combine(area.Path, "private-tmp");
        var paths = new ApplicationPaths(area.Path, area.Path, null, tempRoot);
        var created = ApplicationPaths.CreateTempSubdirectory(paths, "maieutics-spawn-");

        Assert.True(Directory.Exists(created));
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal(ownerOnly, File.GetUnixFileMode(tempRoot));
            Assert.Equal(ownerOnly, File.GetUnixFileMode(created));

            var sharedTemp = Path.Combine(area.Path, "shared-tmp");
            Directory.CreateDirectory(sharedTemp);
            const UnixFileMode worldReadable =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(sharedTemp, worldReadable);

            var sharedPaths = new ApplicationPaths(area.Path, area.Path, null, sharedTemp);
            var error = Assert.Throws<InvalidOperationException>(() =>
                ApplicationPaths.CreateTempSubdirectory(sharedPaths, "maieutics-spawn-"));
            Assert.Contains("unsafe permissions", error.Message);
            Assert.Equal(worldReadable, File.GetUnixFileMode(sharedTemp));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task HostBuilderNormalizesRelativeUserSkillsDirFromCliAndOverridesJson()
    {
        await using var area = TempArea.Create("relative-skills");
        var root = area.Path;
        var configDir = Path.Combine(root, "config");
        var configPath = Path.Combine(configDir, "maieutics.json");
        Directory.CreateDirectory(configDir);
        var jsonSkillsRoot = Path.Combine(root, "from-json-skills");
        await File.WriteAllTextAsync(
            configPath,
            JsonSerializer.Serialize(new { Maieutics = new { Skills = new { UserRoot = jsonSkillsRoot } } }),
            TestContext.Current.CancellationToken);

        var relativeSkills = Path.Combine(".", "relative-user-skills-test");
        var expectedSkills = Path.GetFullPath(relativeSkills, Directory.GetCurrentDirectory());
        var runDir = OperatingSystem.IsWindows()
            ? Path.Combine(root, "run")
            : Path.Combine("/tmp", $"mc-sk-{Guid.NewGuid():N}"[..16]);

        string[] args =
        [
            "--config", configPath,
            "--data-dir", Path.Combine(root, "data"),
            "--runtime-dir", runDir,
            "--temp-dir", Path.Combine(root, "tmp"),
            "--user-skills-dir", relativeSkills,
        ];

        try
        {
            var builder = MaieuticsHost.CreateApplicationBuilder(args);
            await using var app = builder.Build();
            var userSkillsPath = app.Services.GetRequiredService<IUserSkillsRootPath>();
            var skillsOptions = app.Services.GetRequiredService<SkillsOptions>();

            Assert.NotNull(userSkillsPath.UserSkillsRoot);
            BeSamePath(userSkillsPath.UserSkillsRoot, expectedSkills);
            Assert.NotNull(skillsOptions.UserRoot);
            BeSamePath(skillsOptions.UserRoot, expectedSkills);
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) TempArea.DeleteTree(runDir);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task PluginCliHonorsConfiguredDataRootFromMaieuticsJsonAndCliOverride()
    {
        await using var area = TempArea.Create("plugin-cli-dataroot");
        var root = area.Path;
        var configPath = Path.Combine(root, "maieutics.json");
        await File.WriteAllTextAsync(
            configPath,
            """{"Maieutics":{"DataRoot":"./json-data"}}""",
            TestContext.Current.CancellationToken);

        var expectedJsonData = Path.GetFullPath(Path.Combine(root, "json-data"));
        var fromJson = PluginCli.ResolveContext(
            ["--config", configPath],
            AppContext.BaseDirectory,
            root,
            Environment.ProcessPath,
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        BeSamePath(fromJson.Paths.DataRoot, expectedJsonData);
        BeSamePath(fromJson.Paths.PluginsLockPath, Path.Combine(expectedJsonData, "plugins.lock.json"));
        BeSamePath(fromJson.Paths.PluginApprovalsPath, Path.Combine(expectedJsonData, "plugin-approvals.json"));
        BeSamePath(fromJson.ManifestVariables.Expand("${var.dataDir}"), expectedJsonData);

        var expectedCliData = Path.GetFullPath(Path.Combine(root, "cli-data"));
        var fromCli = PluginCli.ResolveContext(
            ["--config", configPath, "--data-dir", "./cli-data"],
            AppContext.BaseDirectory,
            root,
            Environment.ProcessPath,
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        BeSamePath(fromCli.Paths.DataRoot, expectedCliData);
        BeSamePath(fromCli.Paths.PluginsLockPath, Path.Combine(expectedCliData, "plugins.lock.json"));
        BeSamePath(fromCli.ManifestVariables.Expand("${var.dataDir}"), expectedCliData);
    }

    [Fact]
    public void HierarchicalEnvironmentVariablesOverrideShortcutAliasesForAllStorageRoots()
    {
        using var area = TempArea.Create("storage-env-precedence");
        var shortcutRoot = Path.Combine(area.Path, "shortcut");
        var hierarchicalRoot = Path.Combine(area.Path, "hierarchical");
        var shortcutShare = Path.Combine(shortcutRoot, "share");
        var hierarchicalShare = Path.Combine(hierarchicalRoot, "share");
        Directory.CreateDirectory(shortcutShare);
        Directory.CreateDirectory(hierarchicalShare);

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MAIEUTICS_CONFIG_DIR"] = Path.Combine(shortcutRoot, "config"),
            ["Maieutics__ConfigRoot"] = Path.Combine(hierarchicalRoot, "config"),
            ["MAIEUTICS_PLUGINS_ROOT"] = Path.Combine(shortcutRoot, "plugins"),
            ["Maieutics__PluginsRoot"] = Path.Combine(hierarchicalRoot, "plugins"),
            ["MAIEUTICS_DATA_DIR"] = Path.Combine(shortcutRoot, "data"),
            ["Maieutics__DataRoot"] = Path.Combine(hierarchicalRoot, "data"),
            ["MAIEUTICS_CACHE_DIR"] = Path.Combine(shortcutRoot, "cache"),
            ["Maieutics__CacheRoot"] = Path.Combine(hierarchicalRoot, "cache"),
            ["MAIEUTICS_RUNTIME_DIR"] = Path.Combine(shortcutRoot, "run"),
            ["Maieutics__RuntimeRoot"] = Path.Combine(hierarchicalRoot, "run"),
            ["MAIEUTICS_TEMP_DIR"] = Path.Combine(shortcutRoot, "tmp"),
            ["Maieutics__TempRoot"] = Path.Combine(hierarchicalRoot, "tmp"),
            ["MAIEUTICS_SHARE_DIR"] = shortcutShare,
            ["Maieutics__ShareRoot"] = hierarchicalShare,
            ["MAIEUTICS_PLUGIN_APPROVALS"] = Path.Combine(shortcutRoot, "approvals.json"),
            ["Maieutics__PluginApprovalsPath"] = Path.Combine(hierarchicalRoot, "approvals.json"),
            ["MAIEUTICS_LOG_DIR"] = Path.Combine(shortcutRoot, "logs"),
            ["Maieutics__LogDirectory"] = Path.Combine(hierarchicalRoot, "logs"),
            ["MAIEUTICS_USER_SKILLS_DIR"] = Path.Combine(shortcutRoot, "skills"),
            ["Maieutics__Skills__UserRoot"] = Path.Combine(hierarchicalRoot, "skills"),
        };

        var resolved = ApplicationPaths.ResolveDetailed(
            [],
            key => env.GetValueOrDefault(key),
            area.Path,
            null,
            area.Path);

        Assert.True(resolved.IsCustomDataRoot);
        Assert.True(resolved.IsCustomUserSkillsRoot);
        BeSamePath(resolved.Paths.ConfigRoot, Path.Combine(hierarchicalRoot, "config"));
        BeSamePath(resolved.Paths.PluginsRoot, Path.Combine(hierarchicalRoot, "plugins"));
        BeSamePath(resolved.Paths.DataRoot, Path.Combine(hierarchicalRoot, "data"));
        BeSamePath(resolved.Paths.CacheRoot, Path.Combine(hierarchicalRoot, "cache"));
        BeSamePath(resolved.Paths.TempRoot, Path.Combine(hierarchicalRoot, "tmp"));
        Assert.NotNull(resolved.Paths.ShareRoot);
        BeSamePath(resolved.Paths.ShareRoot, hierarchicalShare);
        BeSamePath(resolved.Paths.PluginApprovalsPath, Path.Combine(hierarchicalRoot, "approvals.json"));
        Assert.NotNull(resolved.Paths.LogDirectory);
        BeSamePath(resolved.Paths.LogDirectory, Path.Combine(hierarchicalRoot, "logs"));
        Assert.NotNull(resolved.Paths.UserSkillsRoot);
        BeSamePath(resolved.Paths.UserSkillsRoot, Path.Combine(hierarchicalRoot, "skills"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotNull(resolved.Paths.RuntimeRoot);
            BeSamePath(resolved.Paths.RuntimeRoot, Path.Combine(hierarchicalRoot, "run"));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task JsonConfiguredDataRootIsolatesSecretStoreScope()
    {
        await using var area = TempArea.Create("json-dataroot-secrets");
        var root = area.Path;
        var configDir = Path.Combine(root, "config");
        var configPath = Path.Combine(configDir, "maieutics.json");
        var jsonDataRoot = Path.Combine(root, "json-data");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(
            configPath,
            JsonSerializer.Serialize(new { Maieutics = new { DataRoot = jsonDataRoot } }),
            TestContext.Current.CancellationToken);

        var runDir = OperatingSystem.IsWindows()
            ? Path.Combine(root, "run")
            : Path.Combine("/tmp", $"mc-sc-{Guid.NewGuid():N}"[..16]);

        string[] args =
        [
            "--config", configPath,
            "--runtime-dir", runDir,
            "--temp-dir", Path.Combine(root, "tmp"),
        ];

        try
        {
            var builder = MaieuticsHost.CreateApplicationBuilder(args);
            await using var app = builder.Build();
            var dataRoot = app.Services.GetRequiredService<IDataRootPath>();
            BeSamePath(dataRoot.DataRoot, jsonDataRoot);

            var expectedScope = SecretStoreScope.ForDataRoot(jsonDataRoot, isCustomDataRoot: true);
            Assert.NotEqual(SecretStoreScope.DefaultPrefix, expectedScope);

            var secretStore = app.Services.GetRequiredService<ISecretStore>();
            if (OperatingSystem.IsMacOS() && secretStore is MacOsKeychainSecretStore macStore)
                Assert.Equal(expectedScope, macStore.ScopePrefix);
            else if (OperatingSystem.IsWindows() && secretStore is WindowsDpapiSecretStore winStore)
                Assert.Equal(expectedScope, winStore.ScopePrefix);
            else if (OperatingSystem.IsLinux() && secretStore is LinuxSecretServiceStore linuxStore)
                Assert.Equal(expectedScope, linuxStore.ScopePrefix);
            else
                Assert.IsType<RestrictedFileSecretStore>(secretStore);
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) TempArea.DeleteTree(runDir);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task OutputRendererRejectsUnsafeTempRootBeforeCreatingStagingDirectory()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix directory modes apply only on Unix platforms.");

        await using var area = TempArea.Create("renderer-unsafe-temp");
        var sharedTemp = Path.Combine(area.Path, "shared-tmp");
        Directory.CreateDirectory(sharedTemp);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode worldReadable =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(sharedTemp, worldReadable);

            var paths = new ApplicationPaths(area.Path, Path.Combine(area.Path, "cache"), null, sharedTemp);
            await using var renderer = new FrontendOutputRenderer(
                FrontendOptions.Create(null),
                new DenoReplOptions { Executable = "deno" },
                paths,
                paths,
                paths,
                TestApplicationPaths.BundledAssets,
                TestPermissionPolicies.Unconfigured(),
                NullLogger<FrontendOutputRenderer>.Instance);

            var error = await Assert.ThrowsAsync<FrontendFailureException>(() =>
                renderer.RenderAsync(
                    new FrontendRenderMarkdown(1, "doc1", "# hi"),
                    TestContext.Current.CancellationToken));
            Assert.Equal("render_unavailable", error.Code);
            Assert.False(Directory.Exists(paths.OutputRendererStagingRoot));
            Assert.Equal(worldReadable, File.GetUnixFileMode(sharedTemp));
        }
    }

    [Fact]
    public void PluginApprovalStoreEmptyDoesNotTouchDisk()
    {
        var store = PluginApprovalStore.Empty();
        Assert.False(store.IsUsable);
        Assert.Empty(store.Snapshot());
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    /// <summary>Asserts two path spellings match after separator normalization: the production
    /// code joins with the platform separator, so on Windows a POSIX-styled root produces mixed
    /// separators that only compare equal once normalized.</summary>
    private static void BeSamePath(string actual, string expected) =>
        Assert.Equal(Normalize(expected), Normalize(actual));

    // —— PluginStoragePaths (identity → directory naming) ——

    [Fact]
    public void KeepsSafeManifestNamesVerbatim()
    {
        BeSamePath(PluginStoragePaths.DirectoryFor("/data", "my-plugin"), "/data/my-plugin");
    }

    [Fact]
    public void SanitizedNamesCarryAStableIdentityHash()
    {
        var directory = PluginStoragePaths.DirectoryFor("/data", "@maieutics/example");
        var fileName = Path.GetFileName(directory);
        Assert.StartsWith(PluginStoragePaths.Sanitize("@maieutics/example") + "-", fileName);
        Assert.DoesNotContain("@", fileName);
        // Recomputing for the same identity is deterministic, and a distinct
        // identity never lands on the same directory name.
        Assert.Equal(directory, PluginStoragePaths.DirectoryFor("/data", "@maieutics/example"));
        Assert.NotEqual(directory, PluginStoragePaths.DirectoryFor("/data", "@maieutics/other"));
    }

    [Fact]
    public void SanitizeCollapsesUnsupportedCharacters()
    {
        Assert.Equal("_scope_name_v2", PluginStoragePaths.Sanitize("@scope/name v2"));
        Assert.Equal("plugin", PluginStoragePaths.Sanitize(".."));
        Assert.Equal("___", PluginStoragePaths.Sanitize("///"));
    }

    [Fact]
    public void AssignDisablesStorageForACollidingGroupInsteadOfSharing()
    {
        // Distinct safe names keep their own directories.
        var distinct = PluginStoragePaths.Assign("/data", ["alpha", "beta"]);
        BeSamePath(distinct["alpha"]!, "/data/alpha");
        BeSamePath(distinct["beta"]!, "/data/beta");

        // One identity listed twice is still one store, not a collision.
        BeSamePath(PluginStoragePaths.Assign("/data", ["alpha", "alpha"])["alpha"]!, "/data/alpha");

        // A real directory collision needs two distinct identities whose
        // derived directory names coincide (an 8-hex hash-prefix collision,
        // reachable by birthday search within a few tens of thousands of
        // candidates). The whole colliding group must start WITHOUT storage
        // instead of silently sharing one store.
        var (first, second) = FindDirectoryCollisionPair();
        Assert.NotEqual(second, first);
        var assignment = PluginStoragePaths.Assign("/data", [first, second]);
        Assert.Null(assignment[first]);
        Assert.Null(assignment[second]);
    }

    /// <summary>Brute-forces two distinct identities whose
    /// <see cref="PluginStoragePaths.DirectoryFor"/> results are equal, using
    /// the public API only. Candidates are <c>probe</c> plus one non-ASCII
    /// code unit — every variant sanitizes to the same form, so the 8-hex
    /// identity hash is the only remaining entropy and a birthday search
    /// finds a collision within tens of thousands of candidates.</summary>
    private static (string First, string Second) FindDirectoryCollisionPair()
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var offset = 0; offset < 0xF0000; offset++)
        {
            // Astral-plane code points: each candidate is distinct, and both
            // UTF-16 code units are non-ASCII, so every candidate sanitizes to
            // the same form and the 8-hex identity hash is the only entropy.
            var candidate = "probe" + char.ConvertFromUtf32(0x10000 + offset);
            var directory = PluginStoragePaths.DirectoryFor("/data", candidate);
            if (seen.TryGetValue(directory, out var owner))
            {
                return (owner, candidate);
            }
            seen[directory] = candidate;
        }
        throw new InvalidOperationException(
            "No storage-directory collision found within the search budget; the hash prefix is wider than expected.");
    }

    // —— Host config wire format ——

    [Fact]
    public void SerializesTheStorageSectionInCamelCase()
    {
        var emptyGrant = JsonSerializer.SerializeToElement(Array.Empty<string>());
        var config = new PluginHostConfigFile([
            new PluginHostConfigPlugin(
                "example",
                "/plugins/example",
                [new PluginHostConfigWorker("./main", "file:///plugins/example/mod.ts", "example/main")],
                new PluginHostConfigPermissions(
                    emptyGrant,
                    emptyGrant,
                    emptyGrant,
                    emptyGrant,
                    emptyGrant,
                    emptyGrant,
                    emptyGrant,
                    emptyGrant),
                [],
                new PluginHostConfigStorage("/data/plugin-data/example")),
        ]);
        var json = JsonSerializer.Serialize(config, PluginHostJsonContext.Default.PluginHostConfigFile);
        Assert.Contains("\"storage\":{\"dataDir\":", json);
    }

    [Fact]
    public void ToleratesAConfigWithoutTheStorageSection()
    {
        // An older kernel writing the pre-storage wire shape must still parse.
        const string json = """
            {"plugins":[{"id":"example","rootDir":"/plugins/example","workers":[],"permissions":
            {"env":[],"net":[],"read":[],"write":[],"run":[],"ffi":[],"sys":[],"import":[]},"dependencies":[]}]}
            """;
        var config = JsonSerializer.Deserialize(json, PluginHostJsonContext.Default.PluginHostConfigFile);
        Assert.NotNull(config);
        var item = Assert.Single(config.Plugins);
        Assert.Null(item.Storage);
    }
}
