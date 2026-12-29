using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics;

internal sealed record ResolvedApplicationPaths(
    ApplicationPaths Paths,
    bool IsCustomDataRoot,
    bool IsCustomUserSkillsRoot)
{
    /// <summary>Applies <c>Maieutics:DataRoot</c> from loaded configuration when neither CLI nor
    /// environment overrode <see cref="ApplicationPaths.DataRoot" />, keeping
    /// <see cref="IsCustomDataRoot" /> in sync so secret stores and CLI commands share the exact
    /// same isolation boundary.</summary>
    internal ResolvedApplicationPaths ApplyConfiguredDataRoot(
        IConfiguration configuration,
        string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);

        if (IsCustomDataRoot) return this;
        var configuredDataRoot = configuration["Maieutics:DataRoot"];
        if (string.IsNullOrWhiteSpace(configuredDataRoot)) return this;
        return this with
        {
            Paths = Paths with { DataRoot = ApplicationPaths.NormalizePath(configuredDataRoot, currentDirectory) },
            IsCustomDataRoot = true
        };
    }
}

internal interface IConfigRootPath { string ConfigRoot { get; } }
internal interface IPluginsRootPath { string PluginsRoot { get; } }
internal interface IDataRootPath { string DataRoot { get; } }
internal interface ICacheRootPath { string CacheRoot { get; } }
internal interface IRuntimeRootPath { string? RuntimeRoot { get; } }
internal interface ITempRootPath { string TempRoot { get; } }
internal interface IShareRootPath { string? ShareRoot { get; } }
internal interface ILogDirectoryPath { string? LogDirectory { get; } }
internal interface IUserSkillsRootPath { string? UserSkillsRoot { get; } }
internal interface IPluginDataRootPath { string PluginDataRoot { get; } }
internal interface IPluginApprovalsPath { string PluginApprovalsPath { get; } }
internal interface IPluginsLockPath { string PluginsLockPath { get; } }
internal interface IEndpointProbesPath { string EndpointProbesPath { get; } }
internal interface ICredentialsRootPath { string CredentialsRoot { get; } }
internal interface IChatGptAccountsPath { string ChatGptAccountsPath { get; } }
internal interface ISecretsRootPath { string SecretsRoot { get; } }
internal interface IAgentRootPath { string AgentRoot { get; } }
internal interface IAgentFamiliesRootPath { string AgentFamiliesRoot { get; } }
internal interface IAgentViewSessionsRootPath { string AgentViewSessionsRoot { get; } }
internal interface IAgentObjectsRootPath { string AgentObjectsRoot { get; } }
internal interface IAgentStagingRootPath { string AgentStagingRoot { get; } }
internal interface IAgentMemoryPath { string AgentMemoryPath { get; } }
internal interface IAgentCheckpointsPath { string AgentCheckpointsPath { get; } }
internal interface IWorkspacesRootPath { string WorkspacesRoot { get; } }
internal interface IOutputRendererStagingRootPath { string OutputRendererStagingRoot { get; } }
internal interface IOutputRendererDenoCachePath { string OutputRendererDenoCacheRoot { get; } }
internal interface IDenoRuntimeCachePath { string DenoRuntimeCacheRoot { get; } }
internal interface IPluginImportsCachePath { string PluginImportsCacheRoot { get; } }
internal interface IPresenterComponentCachePath { string PresenterComponentCacheRoot { get; } }

/// <summary>
///     Platform application directories owned by the composition root. Every machine-local
///     storage root can be overridden via CLI argument (highest priority) or environment variable,
///     and each path property is exposed through a dedicated narrow interface so services inject
///     only the exact path boundary they own.
/// </summary>
internal sealed record ApplicationPaths(
    string DataRoot,
    string CacheRoot,
    string? RuntimeRoot,
    string TempRoot,
    string? ConfiguredConfigRoot = null,
    string? ConfiguredPluginsRoot = null,
    string? ConfiguredPluginApprovalsPath = null,
    string? ShareRoot = null,
    string? LogDirectory = null,
    string? UserSkillsRoot = null)
    : IConfigRootPath,
      IPluginsRootPath,
      IDataRootPath,
      ICacheRootPath,
      IRuntimeRootPath,
      ITempRootPath,
      IShareRootPath,
      ILogDirectoryPath,
      IUserSkillsRootPath,
      IPluginDataRootPath,
      IPluginApprovalsPath,
      IPluginsLockPath,
      IEndpointProbesPath,
      ICredentialsRootPath,
      IChatGptAccountsPath,
      ISecretsRootPath,
      IAgentRootPath,
      IAgentFamiliesRootPath,
      IAgentViewSessionsRootPath,
      IAgentObjectsRootPath,
      IAgentStagingRootPath,
      IAgentMemoryPath,
      IAgentCheckpointsPath,
      IWorkspacesRootPath,
      IOutputRendererStagingRootPath,
      IOutputRendererDenoCachePath,
      IDenoRuntimeCachePath,
      IPluginImportsCachePath,
      IPresenterComponentCachePath
{
    public string ConfigRoot => ConfiguredConfigRoot ?? DataRoot;

    public string PluginsRoot => ConfiguredPluginsRoot ?? Path.Combine(ConfigRoot, "plugins");

    public string PluginDataRoot => Path.Combine(DataRoot, "plugin-data");

    /// <summary>The persisted plugin approval registry: one consent record per plugin identity,
    /// keyed by declaration fingerprint.</summary>
    public string PluginApprovalsPath => ConfiguredPluginApprovalsPath ?? Path.Combine(DataRoot, "plugin-approvals.json");

    /// <summary>The persisted lockfile pinning installed external plugins.</summary>
    public string PluginsLockPath => Path.Combine(DataRoot, "plugins.lock.json");

    /// <summary>The persisted endpoint capability probe cache: one record per endpoint and
    /// model, TTL-bound and clearable from the GUI.</summary>
    public string EndpointProbesPath => Path.Combine(DataRoot, "endpoint-probes.json");

    /// <summary>Non-secret account metadata directory (tokens live in <see cref="Secrets.ISecretStore" />).</summary>
    public string CredentialsRoot => Path.Combine(DataRoot, "credentials");

    /// <summary>Non-secret ChatGPT subscription account metadata.</summary>
    public string ChatGptAccountsPath => Path.Combine(CredentialsRoot, "chatgpt-accounts.json");

    /// <summary>Protected secret storage directory used by DPAPI blobs and restricted-file fallback.</summary>
    public string SecretsRoot => Path.Combine(DataRoot, "secrets");

    public string AgentRoot => Path.Combine(DataRoot, "agent");

    /// <summary>Per-family transcript databases: one <c>history.db</c> per fork family, keyed
    /// by the family root session id.</summary>
    public string AgentFamiliesRoot => Path.Combine(AgentRoot, "families");

    /// <summary>Derived inspection view: per-session relative links into the object store.</summary>
    public string AgentViewSessionsRoot => Path.Combine(AgentRoot, "view", "sessions");

    /// <summary>Content-addressed blob objects.</summary>
    public string AgentObjectsRoot => Path.Combine(AgentRoot, "objects");

    /// <summary>Same-volume ingest staging for atomic blob publication.</summary>
    public string AgentStagingRoot => Path.Combine(AgentObjectsRoot, ".staging");

    /// <summary>The user- and project-scoped persistent memory notes.</summary>
    public string AgentMemoryPath => Path.Combine(AgentRoot, "memory.json");

    /// <summary>Run workspace checkpoints: bounded before-image metadata over the object store.</summary>
    public string AgentCheckpointsPath => Path.Combine(AgentRoot, "checkpoints.db");

    /// <summary>Managed workspaces root and isolated external workspace state.</summary>
    public string WorkspacesRoot => Path.Combine(DataRoot, "workspaces");

    /// <summary>Process-private, rebuildable renderer staging under <see cref="TempRoot" />.</summary>
    public string OutputRendererStagingRoot => Path.Combine(TempRoot, "rendering");

    /// <summary>Dedicated Deno cache directory for the output renderer child.</summary>
    public string OutputRendererDenoCacheRoot => Path.Combine(CacheRoot, "output-renderer", "deno");

    /// <summary>Materialized Deno runtime and built-in plugin modules cache.</summary>
    public string DenoRuntimeCacheRoot => Path.Combine(CacheRoot, "runtime");

    /// <summary>Content-addressed plugin host root import-map cache.</summary>
    public string PluginImportsCacheRoot => Path.Combine(CacheRoot, "plugin-imports");

    /// <summary>Compiled presenter component bundle cache.</summary>
    public string PresenterComponentCacheRoot => Path.Combine(CacheRoot, "plugin-components");

    /// <summary>Creates the directory that backs <see cref="AgentFamiliesRoot" /> when persistence is enabled.</summary>
    public void EnsureAgentRoot()
    {
        Directory.CreateDirectory(AgentRoot);
    }

    /// <summary>Registers this <see cref="ApplicationPaths" /> instance strictly under its narrow
    /// path interfaces so every service injects only the path boundary it owns.</summary>
    internal void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<IConfigRootPath>(this);
        services.AddSingleton<IPluginsRootPath>(this);
        services.AddSingleton<IDataRootPath>(this);
        services.AddSingleton<ICacheRootPath>(this);
        services.AddSingleton<IRuntimeRootPath>(this);
        services.AddSingleton<ITempRootPath>(this);
        services.AddSingleton<IShareRootPath>(this);
        services.AddSingleton<ILogDirectoryPath>(this);
        services.AddSingleton<IUserSkillsRootPath>(this);
        services.AddSingleton<IPluginDataRootPath>(this);
        services.AddSingleton<IPluginApprovalsPath>(this);
        services.AddSingleton<IPluginsLockPath>(this);
        services.AddSingleton<IEndpointProbesPath>(this);
        services.AddSingleton<ICredentialsRootPath>(this);
        services.AddSingleton<IChatGptAccountsPath>(this);
        services.AddSingleton<ISecretsRootPath>(this);
        services.AddSingleton<IAgentRootPath>(this);
        services.AddSingleton<IAgentFamiliesRootPath>(this);
        services.AddSingleton<IAgentViewSessionsRootPath>(this);
        services.AddSingleton<IAgentObjectsRootPath>(this);
        services.AddSingleton<IAgentStagingRootPath>(this);
        services.AddSingleton<IAgentMemoryPath>(this);
        services.AddSingleton<IAgentCheckpointsPath>(this);
        services.AddSingleton<IWorkspacesRootPath>(this);
        services.AddSingleton<IOutputRendererStagingRootPath>(this);
        services.AddSingleton<IOutputRendererDenoCachePath>(this);
        services.AddSingleton<IDenoRuntimeCachePath>(this);
        services.AddSingleton<IPluginImportsCachePath>(this);
        services.AddSingleton<IPresenterComponentCachePath>(this);
    }

    /// <summary>Creates a unique socket path inside <paramref name="runtimeRoot" />, creating
    /// the directory with owner-only 0700 permissions when absent, rejecting symlinks or unsafe
    /// permissions on existing directories without modifying them, and verifying the OS Unix
    /// socket path budget.</summary>
    internal static string CreateUnixSocketPath(IRuntimeRootPath runtimeRoot, string prefix)
    {
        ArgumentNullException.ThrowIfNull(runtimeRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var root = runtimeRoot.RuntimeRoot
            ?? throw new InvalidOperationException("RuntimeRoot is unavailable on this platform.");
        EnsureOwnerOnlyDirectory(root, "--runtime-dir or MAIEUTICS_RUNTIME_DIR");
        var socketPath = Path.Combine(root, $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)] + ".sock");
        const int unixSocketPathLimit = 103;
        if (Encoding.UTF8.GetByteCount(socketPath) > unixSocketPathLimit)
            throw new InvalidOperationException(
                $"Unix socket path '{socketPath}' exceeds the {unixSocketPathLimit}-byte OS limit; set --runtime-dir or MAIEUTICS_RUNTIME_DIR to a shorter directory.");
        return socketPath;
    }

    /// <summary>Ensures <paramref name="tempRoot" /> exists as a private owner-only (0700 on
    /// Unix) non-symlink directory without mutating permissions of existing directories.</summary>
    internal static string EnsureTempRoot(ITempRootPath tempRoot)
    {
        ArgumentNullException.ThrowIfNull(tempRoot);
        EnsureOwnerOnlyDirectory(tempRoot.TempRoot, "--temp-dir or MAIEUTICS_TEMP_DIR");
        return tempRoot.TempRoot;
    }

    /// <summary>Creates a unique private subdirectory (0700 on Unix) under
    /// <paramref name="tempRoot" />.</summary>
    internal static string CreateTempSubdirectory(ITempRootPath tempRoot, string prefix)
    {
        ArgumentNullException.ThrowIfNull(tempRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var root = EnsureTempRoot(tempRoot);
        var path = Path.Combine(root, $"{prefix}{Guid.NewGuid():N}");
        EnsureOwnerOnlyDirectory(path, "--temp-dir or MAIEUTICS_TEMP_DIR");
        return path;
    }

    internal static void EnsureOwnerOnlyDirectory(string directoryPath, string settingHint)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directoryPath);
            return;
        }

        const UnixFileMode ownerOnlyMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode nonOwnerAccessMask =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        var info = new DirectoryInfo(directoryPath);
        if (info.LinkTarget is not null)
        {
            throw new InvalidOperationException(
                $"Directory '{directoryPath}' must not be a symbolic link; set {settingHint} to a private owner-only (0700) directory.");
        }

        if (!info.Exists)
        {
            Directory.CreateDirectory(directoryPath, ownerOnlyMode);
            info.Refresh();
            if (info.LinkTarget is not null)
            {
                throw new InvalidOperationException(
                    $"Directory '{directoryPath}' must not be a symbolic link; set {settingHint} to a private owner-only (0700) directory.");
            }
        }

        var mode = File.GetUnixFileMode(directoryPath);
        if ((mode & nonOwnerAccessMask) != 0 || (mode & ownerOnlyMode) != ownerOnlyMode)
        {
            var octal = Convert.ToString((int)mode, 8).PadLeft(4, '0');
            throw new InvalidOperationException(
                $"Directory '{directoryPath}' has unsafe permissions ({octal}); set {settingHint} to a private owner-only (0700) directory.");
        }
    }

    public static ApplicationPaths Resolve() =>
        Resolve(
            [],
            Environment.GetEnvironmentVariable,
            Directory.GetCurrentDirectory(),
            Environment.ProcessPath,
            AppContext.BaseDirectory);

    internal static ResolvedApplicationPaths ResolveDetailed(
        IReadOnlyList<string> args,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory,
        string? processPath,
        string? baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);

        var isWindows = OperatingSystem.IsWindows();
        // The platform is spelled macOS.
        // ReSharper disable once InconsistentNaming
        var isMacOS = OperatingSystem.IsMacOS();
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tempPath = Path.GetTempPath();
        var userName = Environment.UserName;

        var defaultConfigRoot = ResolveConfigRoot(
            isWindows, isMacOS, applicationData, getEnvironmentVariable("XDG_CONFIG_HOME"), userProfile);
        var defaultDataRoot = ResolveDataRoot(
            isWindows, isMacOS, localApplicationData, applicationData, getEnvironmentVariable("XDG_DATA_HOME"), userProfile);
        var defaultCacheRoot = ResolveCacheRoot(
            isWindows, isMacOS, localApplicationData, getEnvironmentVariable("XDG_CACHE_HOME"), userProfile);
        var defaultRuntimeRoot = ResolveRuntimeRoot(
            isWindows, getEnvironmentVariable("XDG_RUNTIME_DIR"), tempPath, userName);
        var defaultTempRoot = ResolveTempRoot(isWindows, tempPath, userName);
        var defaultUserSkillsRoot = string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, ".agents", "skills");

        // Standard .NET hierarchical environment variables (Maieutics__*) outrank shortcut aliases
        // (MAIEUTICS_*), matching MaieuticsConfigurationSources.AddSharedSources.
        var configRoot = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--config-dir", "--Maieutics:ConfigRoot"],
            ["Maieutics__ConfigRoot", "MAIEUTICS_CONFIG_DIR"]) ?? defaultConfigRoot;
        var pluginsRoot = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--plugins-dir", "--Maieutics:PluginsRoot"],
            ["Maieutics__PluginsRoot", "MAIEUTICS_PLUGINS_ROOT"]) ?? Path.Combine(configRoot, "plugins");
        var dataRootOverride = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--data-dir", "--Maieutics:DataRoot"],
            ["Maieutics__DataRoot", "MAIEUTICS_DATA_DIR"]);
        var dataRoot = dataRootOverride ?? defaultDataRoot;
        var isCustomDataRoot = dataRootOverride is not null;
        var cacheRoot = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--cache-dir", "--Maieutics:CacheRoot"],
            ["Maieutics__CacheRoot", "MAIEUTICS_CACHE_DIR"]) ?? defaultCacheRoot;
        var runtimeRoot = isWindows
            ? null
            : ResolveOverride(args, getEnvironmentVariable, currentDirectory,
                ["--runtime-dir", "--Maieutics:RuntimeRoot"],
                ["Maieutics__RuntimeRoot", "MAIEUTICS_RUNTIME_DIR"]) ?? defaultRuntimeRoot;
        var tempRoot = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--temp-dir", "--Maieutics:TempRoot"],
            ["Maieutics__TempRoot", "MAIEUTICS_TEMP_DIR"]) ?? defaultTempRoot;
        var configuredShareRoot = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--share-dir", "--Maieutics:ShareRoot"],
            ["Maieutics__ShareRoot", "MAIEUTICS_SHARE_DIR"]);
        var shareRoot = BundledAssets.ResolveExternalRoot(configuredShareRoot, processPath, baseDirectory);
        var pluginApprovalsPath = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--plugin-approvals", "--Maieutics:PluginApprovalsPath"],
            ["Maieutics__PluginApprovalsPath", "MAIEUTICS_PLUGIN_APPROVALS"]);
        var logDirectory = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--log-dir", "--Maieutics:LogDirectory"],
            ["Maieutics__LogDirectory", "MAIEUTICS_LOG_DIR"]);
        var userSkillsOverride = ResolveOverride(args, getEnvironmentVariable, currentDirectory,
            ["--user-skills-dir", "--Maieutics:Skills:UserRoot"],
            ["Maieutics__Skills__UserRoot", "MAIEUTICS_USER_SKILLS_DIR"]);
        var userSkillsRoot = userSkillsOverride ?? defaultUserSkillsRoot;
        var isCustomUserSkillsRoot = userSkillsOverride is not null;

        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: cacheRoot,
            RuntimeRoot: runtimeRoot,
            TempRoot: tempRoot,
            ConfiguredConfigRoot: configRoot,
            ConfiguredPluginsRoot: pluginsRoot,
            ConfiguredPluginApprovalsPath: pluginApprovalsPath,
            ShareRoot: shareRoot,
            LogDirectory: logDirectory,
            UserSkillsRoot: userSkillsRoot);
        return new ResolvedApplicationPaths(paths, isCustomDataRoot, isCustomUserSkillsRoot);
    }

    internal static ApplicationPaths Resolve(
        IReadOnlyList<string> args,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory,
        string? processPath,
        string? baseDirectory,
        out bool isCustomDataRoot)
    {
        var resolved = ResolveDetailed(args, getEnvironmentVariable, currentDirectory, processPath, baseDirectory);
        isCustomDataRoot = resolved.IsCustomDataRoot;
        return resolved.Paths;
    }

    internal static ApplicationPaths Resolve(
        IReadOnlyList<string> args,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory,
        string? processPath,
        string? baseDirectory) =>
        Resolve(args, getEnvironmentVariable, currentDirectory, processPath, baseDirectory, out _);

    internal static string? ResolveOverride(
        IReadOnlyList<string> args,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory,
        string[] cliOptionNames,
        string[] environmentNames)
    {
        var cliValue = GetCommandLineValue(args, cliOptionNames);
        if (!string.IsNullOrWhiteSpace(cliValue))
            return NormalizePath(cliValue, currentDirectory);

        foreach (var envName in environmentNames)
        {
            var envValue = getEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envValue))
                return NormalizePath(envValue, currentDirectory);
        }

        return null;
    }

    private static string? GetCommandLineValue(IReadOnlyList<string> args, string[] optionNames)
    {
        string? result = null;
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            foreach (var option in optionNames)
            {
                if (string.Equals(argument, option, StringComparison.OrdinalIgnoreCase))
                {
                    if (++index >= args.Count || args[index].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"The {option} option requires a path.", nameof(args));
                    result = args[index];
                    break;
                }

                if (argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
                {
                    result = argument[(option.Length + 1)..];
                    break;
                }
            }
        }

        return result;
    }

    internal static string NormalizePath(string path, string currentDirectory) =>
        Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(path, currentDirectory);

    /// <summary>Pure resolver for the configuration root (<c>maieutics.json</c> and default
    /// <c>plugins/</c>). Windows uses roaming AppData, macOS uses Application Support, and Linux
    /// follows <c>$XDG_CONFIG_HOME</c> with <c>~/.config</c> fallback.</summary>
    internal static string ResolveConfigRoot(
        bool isWindows,
        // The platform is spelled macOS.
        // ReSharper disable once InconsistentNaming
        bool isMacOS,
        string applicationData,
        string? xdgConfigHome,
        string userProfile)
    {
        var baseDirectory = (isWindows, isMacOS) switch
        {
            (true, _) => applicationData,
            (_, true) => applicationData,
            _ => !string.IsNullOrWhiteSpace(xdgConfigHome) && Path.IsPathRooted(xdgConfigHome)
                ? xdgConfigHome
                : !string.IsNullOrWhiteSpace(applicationData)
                    ? applicationData
                    : Path.Combine(userProfile, ".config"),
        };
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new InvalidOperationException(
                "Cannot resolve the platform configuration directory for Maieutics.");
        }

        return Path.Combine(baseDirectory, "Maieutics");
    }

    /// <summary>Pure resolver so tests can pin each platform shape without changing the OS.
    /// Windows stores per-machine data in the local application-data root (it must not roam),
    /// macOS uses the application-support root, and Linux follows XDG Base Directory with
    /// <c>$XDG_DATA_HOME</c> (absolute paths only) and the <c>~/.local/share</c> default.</summary>
    internal static string ResolveDataRoot(
        bool isWindows,
        // The platform is spelled macOS.
        // ReSharper disable once InconsistentNaming
        bool isMacOS,
        string localApplicationData,
        string applicationData,
        string? xdgDataHome,
        string userProfile)
    {
        var baseDirectory = ResolvePosixLikeRoot(isWindows, isMacOS, localApplicationData, applicationData, xdgDataHome, userProfile);
        return Path.Combine(baseDirectory, "Maieutics");
    }

    /// <summary>Windows isolates caches in <c>Maieutics\cache</c> under local application data so
    /// caches never overlap persistent data; macOS uses the dedicated caches root the OS may purge;
    /// Linux follows <c>$XDG_CACHE_HOME</c> (absolute paths only).</summary>
    internal static string ResolveCacheRoot(
        bool isWindows,
        // The platform is spelled macOS.
        // ReSharper disable once InconsistentNaming
        bool isMacOS,
        string localApplicationData,
        string? xdgCacheHome,
        string userProfile)
    {
        if (isWindows)
        {
            if (string.IsNullOrWhiteSpace(localApplicationData))
                throw new InvalidOperationException("Cannot resolve the platform cache directory for Maieutics.");
            return Path.Combine(localApplicationData, "Maieutics", "cache");
        }

        var baseDirectory = isMacOS
            ? Path.Combine(userProfile, "Library", "Caches")
            : !string.IsNullOrWhiteSpace(xdgCacheHome) && Path.IsPathRooted(xdgCacheHome)
                ? xdgCacheHome
                : Path.Combine(userProfile, ".cache");
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new InvalidOperationException(
                "Cannot resolve the platform cache directory for Maieutics.");
        }

        return Path.Combine(baseDirectory, "Maieutics");
    }

    /// <summary>Linux prefers <c>$XDG_RUNTIME_DIR</c> (absolute paths only) with a private
    /// temporary fallback; macOS parks runtime endpoints in the per-user temporary directory;
    /// Windows returns <see langword="null" /> because named pipes carry no filesystem path.</summary>
    internal static string? ResolveRuntimeRoot(
        bool isWindows,
        string? xdgRuntimeDir,
        string tempPath,
        string userName)
    {
        if (isWindows) return null;
        if (!string.IsNullOrWhiteSpace(xdgRuntimeDir) && Path.IsPathRooted(xdgRuntimeDir))
        {
            return Path.Combine(xdgRuntimeDir, "Maieutics");
        }

        return Path.Combine(tempPath, $"Maieutics-runtime-{userName}");
    }

    /// <summary>Windows uses the per-user temporary directory directly; Unix isolates the default
    /// temporary root per OS user so multi-user hosts sharing <c>/tmp</c> never collide.</summary>
    internal static string ResolveTempRoot(
        bool isWindows,
        string tempPath,
        string userName)
    {
        return isWindows
            ? Path.Combine(tempPath, "Maieutics")
            : Path.Combine(tempPath, $"Maieutics-temp-{userName}");
    }

    // The platform is spelled macOS.
    // ReSharper disable once InconsistentNaming
    private static string ResolvePosixLikeRoot(
        bool isWindows,
        bool isMacOS,
        string localApplicationData,
        string applicationData,
        string? xdgDataHome,
        string userProfile)
    {
        var baseDirectory = (isWindows, isMacOS) switch
        {
            (true, _) => localApplicationData,
            (_, true) => applicationData,
            _ => !string.IsNullOrWhiteSpace(xdgDataHome) && Path.IsPathRooted(xdgDataHome)
                ? xdgDataHome
                : Path.Combine(userProfile, ".local", "share"),
        };
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new InvalidOperationException(
                "Cannot resolve the platform application-data directory for Maieutics.");
        }

        return baseDirectory;
    }
}
