using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Prompts;
using Maieutics.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ToolApprovalWaitTimeoutPolicy = Maieutics.Frontend.ToolApprovalWaitTimeout;

namespace Maieutics.Configuration;

/// <summary>
///     Pure configuration state owner: binds, validates, and serves immutable configuration
///     snapshots (options, permission layers, prompt/compaction/subagent/plugin settings, tool
///     approval policy, sandbox options, and capability registry). Contains no model provider
///     clients, tools, plugin host references, or background loops.
/// </summary>
internal sealed class MaieuticsRuntimeConfiguration(
    IConfiguration configuration,
    MaieuticsConfigurationFile configurationFile,
    ILogger<MaieuticsRuntimeConfiguration> logger) : IMaieuticsRuntimeConfiguration
{
    private readonly Lock _gate = new();

    private readonly ConfigurationSnapshot _initial =
        CreateInitialSnapshot(configuration, configurationFile, logger);

    private ConfigurationSnapshot? _updated;
    private MaieuticsConfigurationReloadInfo? _lastReload;
    private string[] _candidatePermissionDependencies = [];

    private ConfigurationSnapshot CurrentSnapshot => Volatile.Read(ref _updated) ?? _initial;

    private bool StartupNativeRunEnabled =>
        _initial.Options.ProcessSandbox.Mode == MaieuticsProcessSandboxMode.Off;

    internal ConfigurationSnapshot Snapshot
        => CurrentSnapshot;

    public long Version
        => CurrentSnapshot.Version;

    public MaieuticsConfigurationReloadInfo LastReload
    {
        get
        {
            lock (_gate)
            {
                var snapshot = CurrentSnapshot;
                return _lastReload ?? new MaieuticsConfigurationReloadInfo(
                    0,
                    MaieuticsConfigurationReloadOutcome.NotAttempted,
                    snapshot.Version);
            }
        }
    }

    public MaieuticsOptions CurrentOptions
        => CurrentSnapshot.Options;

    public CapabilityRegistry CapabilityRegistry
        => CurrentSnapshot.CapabilityRegistry;

    public PermissionLayer? AppPermissionsDefaults
        => CurrentSnapshot.AppPermissionsDefaults;

    public PermissionLayer? WorkspacePermissionsProfile
        => CurrentSnapshot.WorkspacePermissionsProfile;

    internal IEnumerable<string> PermissionFiles()
    {
        if (configurationFile.Path is not { } file || Path.GetDirectoryName(file) is not { } directory) yield break;
        var snapshot = CurrentSnapshot;
        var candidateDependencies = Volatile.Read(ref _candidatePermissionDependencies);
        foreach (var path in (snapshot.AppPermissionsDefaults?.Dependencies ?? [])
                 .Concat(snapshot.WorkspacePermissionsProfile?.Dependencies ?? [])
                 .Concat(candidateDependencies)
                 .Distinct(WorkspacePaths.PathComparer))
            yield return Path.GetRelativePath(directory, path);
    }

    internal void ClearCandidatePermissionDependencies() =>
        Volatile.Write(ref _candidatePermissionDependencies, []);

    public PermissionPreset ConfiguredPermissionPreset
        => CurrentSnapshot.Key.Preset;

    public IReadOnlyDictionary<string, string> PermissionVariables
        => CurrentSnapshot.Options.Permissions.Variables is { Count: > 0 } configured
            ? configured
            : EmptyPermissionVariables;

    private static readonly IReadOnlyDictionary<string, string> EmptyPermissionVariables =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public AgentToolApprovalPolicy GetToolApprovalPolicy()
        => CurrentSnapshot.ToolApprovalPolicy;

    public TimeSpan ToolApprovalWaitTimeout
        => CurrentSnapshot.ToolApprovalWaitTimeout;

    public MaieuticsProcessSandboxOptions ProcessSandboxOptions
        => CurrentSnapshot.Options.ProcessSandbox;

    public MaieuticsCompatibilityOptions CompatibilityOptions
        => CurrentSnapshot.Options.Compatibility;

    public PromptContributorConfig? ResolvePromptContributor(string contributorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contributorId);
        var snapshot = CurrentSnapshot;
        var contributors = snapshot.Options.Prompts.Contributors;
        if (!contributors.TryGetValue(contributorId, out var configured))
        {
            var key = contributors.Keys.FirstOrDefault(candidate =>
                string.Equals(candidate, contributorId, StringComparison.OrdinalIgnoreCase));
            if (key is null) return null;
            configured = contributors[key];
        }

        return new PromptContributorConfig
        {
            Enabled = configured.Enabled ?? true,
            Phase = configured.Phase is { } phase && PromptPhases.TryParse(phase, out var parsed)
                ? parsed
                : null,
            Priority = configured.Priority,
            MaxCharacters = configured.MaxCharacters,
            Options = configured.RawOptions
        };
    }

    public IReadOnlyList<SubagentProfileOverride> SnapshotSubagentProfileOverrides()
    {
        var snapshot = CurrentSnapshot;
        return
        [
            .. snapshot.Options.Subagents.Profiles
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new SubagentProfileOverride(
                    pair.Key,
                    pair.Value.Enabled,
                    pair.Value.Description,
                    pair.Value.Instructions,
                    pair.Value.Tools,
                    pair.Value.ExcludeTools,
                    pair.Value.MaxTurnDurationSeconds,
                    pair.Value.MaxDepth))
        ];
    }

    public PluginModelCompleteSettings GetPluginModelCompleteSettings()
    {
        var options = CurrentSnapshot.Options.Plugins.ModelComplete;
        return new PluginModelCompleteSettings(
            options.MaxConcurrentPerPlugin,
            options.MaxOutputTokens,
            TimeSpan.FromSeconds(options.TimeoutSeconds));
    }

    public int MaxInputCharacters
        => CurrentSnapshot.Options.Agent.MaxInputCharacters;

    public bool IsCompactionContributorEnabled(string contributorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contributorId);
        var snapshot = CurrentSnapshot;
        foreach (var (id, options) in snapshot.Options.Compaction.Contributors)
            if (string.Equals(id, contributorId, StringComparison.OrdinalIgnoreCase))
                return options.Enabled ?? true;
        return true;
    }

    public bool IsPluginEnabled(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return (ResolvePromptContributor(pluginId)?.Enabled ?? true) &&
               IsCompactionContributorEnabled(pluginId);
    }

    public string GetSessionTitleProviderId()
        => CurrentSnapshot.Options.SessionTitle.Provider ?? "builtin:session-title";

    public PromptContributorConfig? Resolve(string contributorId) => ResolvePromptContributor(contributorId);

    internal ConfigurationCandidate PrepareCandidate()
    {
        var discoveredDependencies = new List<string>();
        try
        {
            var candidate = CreateCandidate(configuration, configurationFile, discoveredDependencies);
            if ((candidate.Options.ProcessSandbox.Mode == MaieuticsProcessSandboxMode.Off) != StartupNativeRunEnabled)
                throw new ArgumentException("Changing native REPL execution requires restarting Maieutics.");
            return candidate;
        }
        catch
        {
            Volatile.Write(
                ref _candidatePermissionDependencies,
                discoveredDependencies.Distinct(WorkspacePaths.PathComparer).ToArray());
            throw;
        }
    }

    internal bool HasSameConfiguration(ConfigurationCandidate candidate)
    {
        var snapshot = CurrentSnapshot;
        return snapshot.Key == candidate.Key &&
               snapshot.CapabilityRegistry == candidate.CapabilityRegistry;
    }

    internal ConfigurationSnapshot Commit(ConfigurationCandidate candidate, long version)
    {
        var snapshot = candidate.ToSnapshot(version);
        Volatile.Write(ref _updated, snapshot);
        Volatile.Write(ref _candidatePermissionDependencies, []);

        return snapshot;
    }

    internal void RecordReload(MaieuticsConfigurationReloadInfo reloadInfo)
    {
        lock (_gate)
        {
            _lastReload = reloadInfo;
        }
    }

    private static ConfigurationSnapshot CreateInitialSnapshot(
        IConfiguration configuration,
        MaieuticsConfigurationFile configurationFile,
        ILogger<MaieuticsRuntimeConfiguration> logger)
    {
        var candidate = CreateCandidate(configuration, configurationFile);
        logger.LogInformation(
            "Using Maieutics configuration file {ConfigurationPath} selected from {ConfigurationSource}.",
            configurationFile.Path ?? "(none)",
            configurationFile.Source);
        return candidate.ToSnapshot(version: 1);
    }

    private static ConfigurationCandidate CreateCandidate(
        IConfiguration configuration,
        MaieuticsConfigurationFile configurationFile,
        ICollection<string>? discoveredDependencies = null)
    {
        var root = configuration.GetSection(MaieuticsOptions.SectionName);
        var options = new MaieuticsOptions();
        root.Bind(options);
        using var document = ReadRawConfiguration(configurationFile);
        var raw = document?.RootElement ?? default;
        var rawPluginSettings = LoadRawPluginSettings(raw);
        options.Plugins.Settings = rawPluginSettings;
        options.Plugins.ConfigurationOverrides = LoadPluginSettingOverrides(configuration, rawPluginSettings);
        var legacyOverrideKeys = LoadConfigurationOverrideKeys(
            configuration, root.GetSection("Prompts:Contributors"));
        BindPromptContributorOptions(
            root.GetSection("Prompts:Contributors"), options.Prompts.Contributors, legacyOverrideKeys);
        LoadRawPromptContributorOptions(raw, options.Prompts.Contributors);
        BindCompactionContributorOptions(
            root.GetSection("Compaction:Contributors"), options.Compaction.Contributors);
        BindExplicitEmptySubagentToolArrays(root, options);
        var appPermissionsDefaults = CreatePermissionsDefaultsLayer(options.Permissions);
        Exception? permissionsFailure = null;
        if (raw.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(raw, MaieuticsOptions.SectionName, out var section) &&
            section.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(section, "Permissions", out var declared) &&
            declared.ValueKind is JsonValueKind.String or JsonValueKind.Array)
        {
            try
            {
                var directory = Path.GetDirectoryName(configurationFile.Path)
                    ?? throw new JsonException("Permission references require a configuration directory.");
                var referenced = PermissionProfileLoader.ReadDefaults(declared, directory, discoveredDependencies);
                appPermissionsDefaults = appPermissionsDefaults is null ? referenced : referenced with
                {
                    Fragments = [.. referenced.Fragments, appPermissionsDefaults]
                };
            }
            catch (Exception exception) when (exception is JsonException or PermissionException or IOException
                or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                permissionsFailure = exception;
            }
        }
        PermissionLayer? workspacePermissionsProfile = null;
        try
        {
            workspacePermissionsProfile = LoadWorkspacePermissionsProfile(configurationFile, discoveredDependencies);
        }
        catch (Exception exception) when (exception is JsonException or PermissionException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            permissionsFailure ??= exception;
        }
        if (permissionsFailure is not null)
            ExceptionDispatchInfo.Capture(permissionsFailure).Throw();
        NormalizeAgentHistoryLimit(root, options);
        options.ValidateCommon();
        var capabilityRegistry = CapabilityRegistry.Create(root);

        var hasNewSchema = !string.IsNullOrWhiteSpace(root["DefaultProfile"]) ||
                           root.GetSection("Profiles").GetChildren().Any() ||
                           root.GetSection("Sources").GetChildren()
                               .Any(static source => !string.IsNullOrWhiteSpace(source["Provider"]));
        var hasLegacySchema = root.GetSection("Model").GetChildren().Any() ||
                              root.GetSection("Providers").GetChildren().Any();
        if (hasNewSchema && hasLegacySchema)
            throw new InvalidOperationException(
                "The named Sources/Profiles configuration cannot be combined with legacy Model configuration.");

        var toolApprovalPolicy = CreateApprovalPolicy(configuration);
        var toolApprovalWaitTimeout = ToolApprovalWaitTimeoutPolicy.Read(configuration);
        var key = new ConfigurationKey(
            options.SystemPrompt,
            options.Agent.MaxRetainedTurns,
            options.Agent.MaxHistoryBytes,
            options.Agent.AutoCompactionThreshold,
            options.Agent.CompactionRetainTurns,
            options.Agent.CompactionMaxSummaryCharacters,
            options.Agent.CompactionInputCharacters,
            options.Agent.MaxInputCharacters,
            options.Agent.MaxResponseCharacters,
            options.Agent.MaxModelIterationsPerTurn,
            options.Agent.MaxTurnStopContinuations,
            options.Agent.MaxTurnDuration,
            options.Agent.MaxToolCallsPerTurn,
            options.Agent.MaxToolArgumentsBytes,
            options.Agent.MaxInstructionCharacters,
            options.Agent.MaxToolResultBytes,
            options.Agent.MaxToolProgressEventsPerCall,
            options.Agent.EventBufferCapacity,
            ComputePermissionsFingerprint(
                appPermissionsDefaults,
                workspacePermissionsProfile,
                options.Permissions.Variables),
            PermissionPresets.Parse(options.Permissions.Preset),
            ComputeToolApprovalFingerprint(toolApprovalPolicy, toolApprovalWaitTimeout),
            string.Join('\0', new[]
            {
                options.ProcessSandbox.Mode.ToString(),
                options.ProcessSandbox.ReadMode.ToString(),
                options.ProcessSandbox.BubblewrapPath ?? ""
            }.Concat(options.ProcessSandbox.BuildCachePaths)),
            ComputePromptsFingerprint(options.Prompts),
            ComputeCompanionFingerprint(options));

        return new ConfigurationCandidate(
            options,
            capabilityRegistry,
            appPermissionsDefaults,
            workspacePermissionsProfile,
            toolApprovalPolicy,
            toolApprovalWaitTimeout,
            key);
    }

    private static AgentToolApprovalPolicy CreateApprovalPolicy(IConfiguration configuration)
    {
        const string section = "Maieutics:Agent:ToolApproval";
        var configured = configuration.GetSection($"{section}:Require").Get<string[]>();
        return new AgentToolApprovalPolicy
        {
            Require = configured is { Length: > 0 } names
                ? [.. names.Where(static name => !string.IsNullOrWhiteSpace(name))]
                : [],
            RequireForDestructive = configuration.GetValue($"{section}:RequireForDestructive", true),
            RequireForMutating = configuration.GetValue($"{section}:RequireForMutating", false),
            ExemptReadOnly = configuration.GetValue($"{section}:ExemptReadOnly", true)
        };
    }

    private static string ComputeToolApprovalFingerprint(
        AgentToolApprovalPolicy policy,
        TimeSpan waitTimeout)
    {
        return string.Join('\n', policy.Require) +
               $"\n{policy.RequireForDestructive}|{policy.RequireForMutating}|{policy.ExemptReadOnly}|" +
               waitTimeout.Ticks;
    }

    private static void NormalizeAgentHistoryLimit(IConfigurationSection root, MaieuticsOptions options)
    {
        var agent = root.GetSection("Agent");
        var configuredKeys = agent.GetChildren()
            .Select(static section => section.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasMaxHistoryBytes = configuredKeys.Contains("MaxHistoryBytes");
        var hasMaxHistoryCharacters = configuredKeys.Contains("MaxHistoryCharacters");
        if (hasMaxHistoryBytes && hasMaxHistoryCharacters)
            throw new InvalidOperationException(
                "Maieutics:Agent:MaxHistoryBytes cannot be combined with legacy MaxHistoryCharacters.");

        if (!hasMaxHistoryCharacters) return;

        if (options.Agent.MaxHistoryCharacters is not { } maxHistoryCharacters)
            throw new InvalidOperationException(
                "Legacy Maieutics:Agent:MaxHistoryCharacters must be an integer.");

        try
        {
            options.Agent.MaxHistoryBytes = checked(maxHistoryCharacters * 2);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                "Legacy Maieutics:Agent:MaxHistoryCharacters is too large to convert to MaxHistoryBytes.",
                exception);
        }
    }

    private static string ComputePromptsFingerprint(MaieuticsPromptsOptions prompts)
    {
        var builder = new StringBuilder();
        foreach (var (id, contributor) in prompts.Contributors.OrderBy(static pair => pair.Key,
                     StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(id).Append('\0')
                .Append(contributor.Enabled).Append('\0')
                .Append(contributor.Phase).Append('\0')
                .Append(contributor.Priority).Append('\0')
                .Append(contributor.MaxCharacters).Append('\0')
                .Append(contributor.RawSourceOptions?.GetRawText()).Append('\0')
                .Append(contributor.RawOptions?.GetRawText()).Append('\n');
            foreach (var (path, value) in contributor.OverrideOptions.OrderBy(
                         static pair => pair.Key, StringComparer.Ordinal))
                builder.Append("override:").Append(path).Append('\0').Append(value).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string ComputeCompanionFingerprint(MaieuticsOptions options)
    {
        var builder = new StringBuilder();
        builder.Append(options.SessionTitle.Provider).Append('\0');
        builder.Append(options.Compatibility.ExternalPluginAdapters).Append('\0')
            .Append(options.Compatibility.MarkdownAssets).Append('\0')
            .Append(options.Compatibility.ClaudeWorkspace.ReadOnlyAssets).Append('\0')
            .Append(options.Compatibility.ClaudeWorkspace.ExternalHooks).Append('\0')
            .Append(string.Join('\n', options.Compatibility.ExternalPluginRoots ?? [])).Append('\0');
        builder.Append(options.Plugins.ModelComplete.MaxConcurrentPerPlugin).Append('\0')
            .Append(options.Plugins.ModelComplete.MaxOutputTokens).Append('\0')
            .Append(options.Plugins.ModelComplete.TimeoutSeconds).Append('\0');
        builder.Append(options.Plugins.Rendering.Enabled).Append('\0')
            .Append(options.Plugins.Rendering.InteractiveComponents).Append('\0')
            .Append(options.Plugins.Rendering.MaxPayloadBytes).Append('\0')
            .Append(options.Plugins.Rendering.SsrTimeoutMs).Append('\0');
        foreach (var (fence, target) in options.Plugins.Rendering.FenceOverrides
                     .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            builder.Append("fence-override:").Append(fence).Append('\0').Append(target).Append('\n');
        foreach (var (id, settings) in options.Plugins.Settings.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
            builder.Append("setting:").Append(id).Append('\0').Append(settings.GetRawText()).Append('\n');
        foreach (var (id, values) in options.Plugins.ConfigurationOverrides.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
            foreach (var (path, value) in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                builder.Append("setting-override:").Append(id).Append('\0').Append(path).Append('\0')
                    .Append(value).Append('\n');
        foreach (var (name, profile) in options.Subagents.Profiles.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append(name).Append('\0')
                .Append(profile.Enabled).Append('\0')
                .Append(profile.Description).Append('\0')
                .Append(profile.Instructions).Append('\0')
                .Append(profile.Tools is null ? "null" : string.Join(',', profile.Tools)).Append('\0')
                .Append(profile.ExcludeTools is null ? "null" : string.Join(',', profile.ExcludeTools)).Append('\0')
                .Append(profile.MaxTurnDurationSeconds).Append('\0')
                .Append(profile.MaxDepth).Append('\n');
        }

        foreach (var (id, contributor) in options.Compaction.Contributors.OrderBy(
                     static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            builder.Append(id).Append('\0').Append(contributor.Enabled).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void BindPromptContributorOptions(
        IConfigurationSection section,
        Dictionary<string, MaieuticsPromptContributorOptions> contributors,
        IReadOnlySet<string>? overrideKeys = null)
    {
        contributors.Clear();
        foreach (var child in section.GetChildren())
            BindPromptContributorOptions("", child, contributors, overrideKeys);
    }

    private static readonly HashSet<string> PromptContributorFieldNames =
        new(StringComparer.OrdinalIgnoreCase) { "Enabled", "Phase", "Priority", "MaxCharacters", "Options" };

    private static readonly HashSet<string> CompactionContributorFieldNames =
        new(StringComparer.OrdinalIgnoreCase) { "Enabled" };

    private static void BindExplicitEmptySubagentToolArrays(
        IConfigurationSection root,
        MaieuticsOptions options)
    {
        foreach (var section in root.GetSection("Subagents:Profiles").GetChildren())
        {
            if (!options.Subagents.Profiles.TryGetValue(section.Key, out var profile))
            {
                profile = new MaieuticsSubagentProfileOptions();
                options.Subagents.Profiles[section.Key] = profile;
            }

            if (IsExplicitEmptyArray(section.GetSection("Tools"))) profile.Tools = [];
            if (IsExplicitEmptyArray(section.GetSection("ExcludeTools"))) profile.ExcludeTools = [];
        }
    }

    private static bool IsExplicitEmptyArray(IConfigurationSection section) =>
        section.Exists() && section.Value is { Length: 0 } && !section.GetChildren().Any();

    private static void BindCompactionContributorOptions(
        IConfigurationSection section,
        Dictionary<string, MaieuticsCompactionContributorOptions> contributors)
    {
        contributors.Clear();
        foreach (var child in section.GetChildren())
            BindCompactionContributorOptions("", child, contributors);
    }

    private static void BindCompactionContributorOptions(
        string prefix,
        IConfigurationSection section,
        Dictionary<string, MaieuticsCompactionContributorOptions> contributors)
    {
        var id = prefix.Length == 0 ? section.Key : $"{prefix}:{section.Key}";
        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            if (section.Value is null) return;
            throw new InvalidOperationException(
                $"Compaction contributor '{id}' must be configured as an object, not a scalar value.");
        }

        if (!children.Any(child => CompactionContributorFieldNames.Contains(child.Key)))
        {
            foreach (var child in children)
                BindCompactionContributorOptions(id, child, contributors);
            return;
        }

        var options = new MaieuticsCompactionContributorOptions();
        foreach (var child in children)
        {
            if (child.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is null || !bool.TryParse(child.Value, out var enabled))
                    throw new InvalidOperationException(
                        $"Compaction contributor '{id}' has an invalid Enabled value; use true or false.");
                options.Enabled = enabled;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Compaction contributor '{id}' has an unknown option '{child.Key}'.");
            }
        }

        contributors[id] = options;
    }

    private static void BindPromptContributorOptions(
        string prefix,
        IConfigurationSection section,
        Dictionary<string, MaieuticsPromptContributorOptions> contributors,
        IReadOnlySet<string>? overrideKeys)
    {
        var id = prefix.Length == 0 ? section.Key : $"{prefix}:{section.Key}";
        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            if (section.Value is null) return;
            throw new InvalidOperationException(
                $"Prompt contributor '{id}' must be configured as an object, not a scalar value.");
        }

        if (!children.Any(child => PromptContributorFieldNames.Contains(child.Key)))
        {
            foreach (var child in children)
                BindPromptContributorOptions(id, child, contributors, overrideKeys);
            return;
        }

        var options = new MaieuticsPromptContributorOptions();
        foreach (var child in children)
        {
            if (child.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is null || !bool.TryParse(child.Value, out var enabled))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Enabled value; use true or false.");
                options.Enabled = enabled;
            }
            else if (child.Key.Equals("Phase", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any())
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Phase value; use a phase name string.");
                options.Phase = child.Value;
            }
            else if (child.Key.Equals("Priority", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any() ||
                    child.Value is not null &&
                    (!int.TryParse(child.Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var priority) || priority is < -1_000 or > 1_000))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Priority value; use an integer between -1000 and 1000.");
                options.Priority = child.Value is null ? null : int.Parse(child.Value,
                    NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
            else if (child.Key.Equals("MaxCharacters", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any() ||
                    child.Value is not null &&
                    (!int.TryParse(child.Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var maxCharacters) || maxCharacters < 1))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid MaxCharacters value; use a positive integer.");
                options.MaxCharacters = child.Value is null ? null : int.Parse(child.Value,
                    NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
            else if (child.Key.Equals("Options", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is not null)
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' Options must be a JSON object.");
                if (child.GetChildren().Any())
                {
                    var parsed = SerializeSection(child);
                    if (parsed.ValueKind != JsonValueKind.Object)
                        throw new InvalidOperationException(
                            $"Prompt contributor '{id}' Options must be a JSON object.");
                    options.RawOptions = parsed;
                    CollectFlattenedLeaves(child, [], options.OverrideOptions, overrideKeys);
                }
            }
            else
            {
                throw new InvalidOperationException(
                    $"Prompt contributor '{id}' has an unknown option '{child.Key}'.");
            }
        }

        contributors[id] = options;
    }

    private static void CollectFlattenedLeaves(
        IConfigurationSection section,
        List<string> path,
        Dictionary<string, string> leaves,
        IReadOnlySet<string>? overrideKeys)
    {
        if (section.Value is { } value &&
            path.Count > 0 && (overrideKeys is null || overrideKeys.Contains(section.Path)))
            leaves[string.Join(':', path)] = value;

        foreach (var child in section.GetChildren())
        {
            path.Add(child.Key);
            CollectFlattenedLeaves(child, path, leaves, overrideKeys);
            path.RemoveAt(path.Count - 1);
        }
    }

    private static JsonElement SerializeSection(IConfigurationSection section)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteSection(writer, section);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteSection(Utf8JsonWriter writer, IConfigurationSection section,
        bool stringifyScalar = false)
    {
        if (section.Value is not null)
        {
            WriteScalar(writer, section.Value, stringifyScalar);
            return;
        }

        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            WriteScalar(writer, section.Value, stringifyScalar);
            return;
        }

        if (children.All(static child => int.TryParse(child.Key, out _)))
        {
            writer.WriteStartArray();
            foreach (var child in children.OrderBy(static child => int.Parse(child.Key)))
                WriteSection(writer, child, stringifyScalar: true);
            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();
        foreach (var child in children)
        {
            writer.WritePropertyName(child.Key);
            WriteSection(writer, child, stringifyScalar: false);
        }

        writer.WriteEndObject();
    }

    private static void WriteScalar(Utf8JsonWriter writer, string? value, bool stringify = false)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (stringify)
        {
            writer.WriteStringValue(value);
            return;
        }

        if (bool.TryParse(value, out var boolean))
        {
            writer.WriteBooleanValue(boolean);
            return;
        }

        if (!IsCanonicalNumber(value))
        {
            writer.WriteStringValue(value);
            return;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            writer.WriteNumberValue(integer);
            return;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number))
        {
            writer.WriteNumberValue(number);
            return;
        }

        writer.WriteStringValue(value);
    }

    private static bool IsCanonicalNumber(string value)
    {
        if (value.Length == 0) return false;
        var index = 0;
        if (value[0] == '-')
        {
            index = 1;
            if (index == value.Length) return false;
        }

        if (value[index] == '0')
        {
            index++;
            if (index < value.Length && char.IsAsciiDigit(value[index])) return false;
        }
        else if (value[index] is >= '1' and <= '9')
        {
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
        }
        else
        {
            return false;
        }

        if (index < value.Length && value[index] == '.')
        {
            index++;
            var start = index;
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
            if (index == start) return false;
        }

        if (index < value.Length && value[index] is 'e' or 'E')
        {
            index++;
            if (index < value.Length && value[index] is '+' or '-') index++;
            var start = index;
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
            if (index == start) return false;
        }

        return index == value.Length;
    }

    private static JsonDocument? ReadRawConfiguration(MaieuticsConfigurationFile file)
    {
        if (file.Path is not { } path) return null;
        try
        {
            using var stream = OpenConfigurationRead(path);
            return JsonDocument.Parse(stream);
        }
        catch (Exception error) when (!file.Required && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static Dictionary<string, JsonElement> LoadRawPluginSettings(JsonElement root)
    {
        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(root, MaieuticsOptions.SectionName, out var maieutics) ||
            maieutics.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(maieutics, "Plugins", out var plugins) ||
            plugins.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(plugins, "Settings", out var values)) return settings;
        if (values.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Maieutics:Plugins:Settings must be a JSON object keyed by plugin id.");

        foreach (var property in values.EnumerateObject())
            settings[property.Name] = property.Value.Clone();
        return settings;
    }

    private static Dictionary<string, Dictionary<string, string>> LoadPluginSettingOverrides(
        IConfiguration configuration,
        Dictionary<string, JsonElement> rawSettings)
    {
        var overrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var section = configuration.GetSection($"{MaieuticsOptions.SectionName}:Plugins:Settings");
        var overrideKeys = LoadConfigurationOverrideKeys(configuration, section);
        var pairs = section.AsEnumerable()
            .Where(pair => pair.Value is not null && pair.Key.Length > section.Path.Length)
            .ToArray();

        foreach (var pair in pairs)
        {
            if (overrideKeys is not null && !overrideKeys.Contains(pair.Key)) continue;
            if (pair.Value is not { } value) continue;
            var relative = pair.Key[(section.Path.Length + 1)..];
            if (relative.Length == 0) continue;
            var pluginId = ResolvePluginIdPrefix(relative, rawSettings);
            if (pluginId.Length == 0 && relative.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
            {
                var secondColon = relative.IndexOf(':', "builtin:".Length);
                if (secondColon > "builtin:".Length) pluginId = relative[..secondColon];
            }

            var separator = pluginId.Length;
            if (separator >= relative.Length || relative[separator] != ':') pluginId = NextSegment(relative);
            var path = relative.Length > pluginId.Length ? relative[(pluginId.Length + 1)..] : string.Empty;
            if (pluginId.Length == 0 || path.Length == 0) continue;
            if (!overrides.TryGetValue(pluginId, out var values))
            {
                values = new Dictionary<string, string>(StringComparer.Ordinal);
                overrides[pluginId] = values;
            }

            values[path] = value;
        }

        return overrides;
    }

    private static HashSet<string>? LoadConfigurationOverrideKeys(
        IConfiguration configuration,
        IConfigurationSection section)
    {
        if (configuration is not IConfigurationRoot root) return null;
        var providers = root.Providers
            .Where(static provider => !string.Equals(provider.GetType().FullName,
                "Microsoft.Extensions.Configuration.Json.JsonConfigurationProvider",
                StringComparison.Ordinal))
            .ToArray();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in section.AsEnumerable())
            if (pair.Value is not null &&
                providers.Any(provider => provider.TryGet(pair.Key, out var value) && value is not null))
                keys.Add(pair.Key);
        return keys;
    }

    private static string ResolvePluginIdPrefix(
        string relative,
        Dictionary<string, JsonElement> rawSettings)
    {
        var best = string.Empty;
        foreach (var id in rawSettings.Keys)
            if (relative.Length > id.Length && relative[id.Length] == ':' &&
                relative.StartsWith(id, StringComparison.OrdinalIgnoreCase) && id.Length > best.Length)
                best = id;
        return best;
    }

    private static string NextSegment(string relative)
    {
        var index = relative.IndexOf(':');
        return index < 0 ? relative : relative[..index];
    }

    private static void LoadRawPromptContributorOptions(
        JsonElement root,
        Dictionary<string, MaieuticsPromptContributorOptions> contributors)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(root, MaieuticsOptions.SectionName, out var maieutics) ||
            maieutics.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(maieutics, "Prompts", out var prompts) ||
            prompts.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(prompts, "Contributors", out var values) ||
            values.ValueKind != JsonValueKind.Object) return;

        foreach (var contributor in values.EnumerateObject())
        {
            if (contributor.Value.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(contributor.Value, "Options", out var options) ||
                options.ValueKind != JsonValueKind.Object) continue;
            var key = contributors.Keys.FirstOrDefault(id =>
                string.Equals(id, contributor.Name, StringComparison.OrdinalIgnoreCase));
            if (key is not null) contributors[key].RawSourceOptions = options.Clone();
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }

        value = default;
        return false;
    }

    private static JsonElement? FindRawPluginSettings(MaieuticsPluginsOptions plugins, string pluginId)
    {
        if (plugins.Settings.TryGetValue(pluginId, out var exact)) return exact;
        foreach (var (id, value) in plugins.Settings)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static JsonElement? FindLegacyPromptOptions(MaieuticsPromptsOptions prompts, string pluginId)
    {
        if (prompts.Contributors.TryGetValue(pluginId, out var exact))
            return exact.RawSourceOptions;
        foreach (var (id, options) in prompts.Contributors)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase))
                return options.RawSourceOptions;
        return null;
    }

    private static Dictionary<string, string>? FindPluginSettingOverrides(
        MaieuticsPluginsOptions plugins,
        string pluginId)
    {
        if (plugins.ConfigurationOverrides.TryGetValue(pluginId, out var exact)) return exact;
        foreach (var (id, values) in plugins.ConfigurationOverrides)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase)) return values;
        return null;
    }

    private static Dictionary<string, string>? FindLegacyPromptOverrides(
        MaieuticsPromptsOptions prompts,
        string pluginId)
    {
        if (prompts.Contributors.TryGetValue(pluginId, out var exact))
            return exact.OverrideOptions.Count > 0 ? exact.OverrideOptions : null;
        foreach (var (id, candidate) in prompts.Contributors)
        {
            if (!string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
            return candidate.OverrideOptions.Count > 0 ? candidate.OverrideOptions : null;
        }

        return null;
    }

    public JsonElement? ResolvePluginSettings(string pluginId, PluginSettingsSchema? schema = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var diagnostics = new List<string>();
        var snapshot = CurrentSnapshot;
        var raw = FindRawPluginSettings(snapshot.Options.Plugins, pluginId);
        var effective = ResolvePluginSettingsLocked(
            snapshot, pluginId, raw, schema, diagnostics, overrideDiagnostics: null);

        foreach (var diagnostic in diagnostics.Distinct(StringComparer.Ordinal))
            logger.LogWarning("Plugin settings diagnostic for {PluginId}: {Diagnostic}", pluginId, diagnostic);
        return effective;
    }

    /// <summary>Validates a candidate raw plugin settings document against the schema with the
    /// current legacy options and configuration overrides applied. Invalid override diagnostics are
    /// ignored; only schema diagnostics from the candidate and legacy source are collected.</summary>
    internal JsonElement ResolvePluginSettingsCandidate(
        string pluginId,
        JsonElement raw,
        PluginSettingsSchema schema,
        List<string> diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return ResolvePluginSettingsLocked(
                   CurrentSnapshot, pluginId, raw, schema, diagnostics, new List<string>()) ??
               PluginSettingsSchema.ToElement(new JsonObject());
    }

    private static JsonElement? ResolvePluginSettingsLocked(
        ConfigurationSnapshot snapshot,
        string pluginId,
        JsonElement? raw,
        PluginSettingsSchema? schema,
        List<string> diagnostics,
        List<string>? overrideDiagnostics)
    {
        var legacy = FindLegacyPromptOptions(snapshot.Options.Prompts, pluginId);
        var legacyOverrides = FindLegacyPromptOverrides(snapshot.Options.Prompts, pluginId);
        var overrides = FindPluginSettingOverrides(snapshot.Options.Plugins, pluginId);
        if (schema is null)
        {
            var effective = MergeRawSettings(raw, legacy);
            if (legacyOverrides is { Count: > 0 })
                effective = ApplyUntypedSettingOverrides(effective, legacyOverrides);
            return ApplyUntypedSettingOverrides(effective, overrides);
        }

        var baseDiagnostics = new List<string>();
        var resolved = schema.Resolve(raw, legacy, baseDiagnostics);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        if (legacyOverrides is { Count: > 0 })
            resolved = ApplyTypedSettingOverrides(
                schema, resolved, legacyOverrides, diagnostics, covered, overrideDiagnostics);
        resolved = ApplyTypedSettingOverrides(
            schema, resolved, overrides, diagnostics, covered, overrideDiagnostics);
        foreach (var diagnostic in baseDiagnostics)
            if (!IsDiagnosticCovered(diagnostic, covered))
                diagnostics.Add(diagnostic);
        return resolved;
    }

    private static bool IsDiagnosticCovered(string diagnostic, HashSet<string> covered)
    {
        foreach (var path in covered)
        {
            var prefix = $"settings.{path}";
            if (diagnostic.Equals(prefix, StringComparison.Ordinal) ||
                diagnostic.StartsWith(prefix + " ", StringComparison.Ordinal) ||
                diagnostic.StartsWith(prefix + ":", StringComparison.Ordinal) ||
                diagnostic.StartsWith(prefix + ".", StringComparison.Ordinal))
                return true;
            var segments = path.Split('.');
            if (segments.Length < 2) continue;
            var parentPath = $"settings.{string.Join(": ", segments[..^1])}";
            if (!diagnostic.StartsWith(parentPath + ": ", StringComparison.Ordinal)) continue;
            var remainder = diagnostic[(parentPath.Length + 2)..];
            var leaf = segments[^1];
            if (remainder.StartsWith($"required property '{leaf}'", StringComparison.Ordinal) ||
                remainder.StartsWith($"{leaf}:", StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static JsonElement ApplyTypedSettingOverrides(
        PluginSettingsSchema schema,
        JsonElement effective,
        Dictionary<string, string>? overrides,
        List<string> diagnostics,
        HashSet<string> covered,
        List<string>? overrideDiagnostics)
    {
        if (overrides is not { Count: > 0 }) return effective;
        var root = JsonNode.Parse(effective.GetRawText()) as JsonObject ?? new JsonObject();
        var changed = false;
        foreach (var (relative, text) in overrides)
        {
            var segments = relative.Split(':');
            if (TryGetJsonPath(effective, segments, out var current) && current is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Array) } currentValue &&
                ScalarEquals(currentValue, text)) continue;
            if (text.Length == 0 &&
                TryGetJsonPath(effective, segments, out var emptyValue) && emptyValue is { } emptyContainer &&
                ((emptyContainer.ValueKind == JsonValueKind.Array && emptyContainer.GetArrayLength() == 0) ||
                 (emptyContainer.ValueKind == JsonValueKind.Object && !emptyContainer.EnumerateObject().Any())))
                continue;
            if (!schema.TryCoerceConfigurationPath(segments, text, out var coerced, out var canonical))
            {
                (overrideDiagnostics ?? diagnostics).Add(
                    $"Configuration override '{relative}' does not match the declared settingsSchema type and was ignored.");
                continue;
            }

            SetJsonPath(root, canonical, coerced);
            if (canonical.Length > 0) covered.Add(string.Join('.', canonical));
            changed = true;
        }

        return changed ? schema.Validate(PluginSettingsSchema.ToElement(root), diagnostics) : effective;
    }

    private static bool ScalarEquals(JsonElement value, string text)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => string.Equals(value.GetString(), text, StringComparison.Ordinal),
            JsonValueKind.Number => value.GetRawText() == text ||
                                    (double.TryParse(value.GetRawText(),
                                         NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out var left) &&
                                     double.TryParse(text, NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out var right) &&
                                     left.Equals(right)),
            JsonValueKind.True or JsonValueKind.False =>
                bool.TryParse(text, out var flag) && flag == value.GetBoolean(),
            _ => false
        };
    }

    private static bool TryGetJsonPath(JsonElement root, string[] segments, out JsonElement? value)
    {
        var current = root;
        foreach (var segment in segments)
        {
            if (current.ValueKind == JsonValueKind.Array &&
                int.TryParse(segment, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index) &&
                index >= 0 && index < current.GetArrayLength())
            {
                current = current[index];
                continue;
            }

            if (current.ValueKind != JsonValueKind.Object)
            {
                value = null;
                return false;
            }

            var found = false;
            foreach (var property in current.EnumerateObject())
            {
                if (!string.Equals(property.Name, segment, StringComparison.OrdinalIgnoreCase)) continue;
                current = property.Value;
                found = true;
                break;
            }

            if (!found)
            {
                value = null;
                return false;
            }
        }

        value = current;
        return true;
    }

    private static JsonElement ApplyUntypedSettingOverrides(
        JsonElement effective,
        Dictionary<string, string>? overrides)
    {
        if (overrides is not { Count: > 0 }) return effective;
        var root = JsonNode.Parse(effective.GetRawText()) as JsonObject ?? new JsonObject();
        foreach (var (relative, text) in overrides)
        {
            var segments = relative.Split(':');
            if (TryGetJsonPath(effective, segments, out var current) && current is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Array) } currentValue &&
                ScalarEquals(currentValue, text)) continue;
            JsonElement parsed;
            try
            {
                using var document = JsonDocument.Parse(text);
                parsed = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                parsed = PluginSettingsSchema.StringElement(text);
            }

            SetJsonPath(root, segments, parsed);
        }

        return PluginSettingsSchema.ToElement(root);
    }

    private static bool TryGetJsonProperty(
        JsonObject node,
        string name,
        out string actualName,
        out JsonNode? value)
    {
        foreach (var property in node)
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                actualName = property.Key;
                value = property.Value;
                return true;
            }

        actualName = name;
        value = null;
        return false;
    }

    private static JsonElement MergeRawSettings(JsonElement? raw, JsonElement? legacy)
    {
        var root = new JsonObject();
        CopySettings(raw, root);
        CopySettings(legacy, root);
        return PluginSettingsSchema.ToElement(root);
    }

    private static void CopySettings(JsonElement? source, JsonObject target)
    {
        if (source is not { ValueKind: JsonValueKind.Object } value) return;
        foreach (var property in value.EnumerateObject())
            target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
    }

    private static void SetJsonPath(JsonObject root, string[] segments, JsonElement value)
    {
        if (segments.Length == 0) return;
        JsonNode current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var segment = segments[index];
            var nextIsArray = int.TryParse(segments[index + 1], NumberStyles.None,
                CultureInfo.InvariantCulture, out _);
            if (current is JsonArray array)
            {
                if (!int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var arrayIndex) ||
                    arrayIndex is < 0 or > 1_024) return;
                while (array.Count <= arrayIndex) array.Add(null);
                if (array[arrayIndex] is not (JsonObject or JsonArray))
                    array[arrayIndex] = nextIsArray ? new JsonArray() : new JsonObject();
                var nextArrayValue = array[arrayIndex];
                if (nextArrayValue is null) return;
                current = nextArrayValue;
                continue;
            }

            if (current is not JsonObject node) return;
            if (!TryGetJsonProperty(node, segment, out var actual, out var existing) ||
                existing is not (JsonObject or JsonArray))
            {
                var created = nextIsArray ? new JsonArray() : (JsonNode)new JsonObject();
                node[actual] = created;
                current = created;
                continue;
            }

            current = existing;
        }

        var parsed = JsonNode.Parse(value.GetRawText());
        if (current is JsonArray targetArray)
        {
            if (!int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index is < 0 or > 1_024) return;
            while (targetArray.Count <= index) targetArray.Add(null);
            targetArray[index] = parsed;
            return;
        }

        if (current is not JsonObject target) return;
        _ = TryGetJsonProperty(target, segments[^1], out var lastActual, out _);
        target[lastActual] = parsed;
    }

    // Editors must be able to write or atomically replace the watched file during validation.
    internal static FileStream OpenConfigurationRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static PermissionLayer? LoadWorkspacePermissionsProfile(
        MaieuticsConfigurationFile configurationFile,
        ICollection<string>? discoveredDependencies = null)
    {
        if (configurationFile.Path is null) return null;

        var profilePath = Path.Combine(
            Path.GetDirectoryName(configurationFile.Path)
            ?? throw new InvalidOperationException(
                $"Cannot resolve the directory for '{configurationFile.Path}'."),
            "permissions.json");
        var layer = PermissionProfileLoader.Load(profilePath, discoveredDependencies: discoveredDependencies);
        return layer is { Kinds.Count: 0, Fragments.Count: 0, EnvironmentDefaults.Count: 0, Dependencies.Count: 0 } ? null : layer;
    }

    private static PermissionLayer? CreatePermissionsDefaultsLayer(MaieuticsPermissionsOptions options)
    {
        var layer = PermissionProfileLoader.ToLayer(new PermissionProfileSet
        {
            Read = Rules(options.Read),
            Write = Rules(options.Write),
            Net = Rules(options.Net),
            Env = Rules(options.Env),
            Run = Rules(options.Run),
            Ffi = Rules(options.Ffi),
            Sys = Rules(options.Sys),
            Import = Rules(options.Import),
            Instructions = Rules(options.Instructions),
            UnixSocket = Rules(options.UnixSocket),
            MachLookup = Rules(options.MachLookup),
            Environment = options.Environment,
            Scopes = options.Scopes,
            Platforms = options.Platforms
        }, null, false);
        return layer is { Kinds.Count: 0, EnvironmentDefaults.Count: 0 } ? null : layer;

        static PermissionProfileKindRules? Rules(MaieuticsPermissionKindOptions? kind) =>
            kind is null ? null : new PermissionProfileKindRules
            {
                Allow = kind.AllowAll ? ["*"] : [.. kind.Allow],
                Deny = kind.DenyAll ? ["*"] : [.. kind.Deny]
            };
    }

    /// <summary>A canonical fingerprint of the two configuration-owned permission layers. It
    /// rides the runtime key so a reload whose permissions changed rebuilds the snapshot, while
    /// an unchanged pair short-circuits.</summary>
    private static string ComputePermissionsFingerprint(
        PermissionLayer? appDefaults,
        PermissionLayer? workspaceProfile,
        Dictionary<string, string>? variables)
    {
        var builder = new StringBuilder();
        AppendLayerFingerprint(builder, "app", appDefaults);
        AppendLayerFingerprint(builder, "workspace", workspaceProfile);
        builder.Append("vars:");
        if (variables is { Count: > 0 })
        {
            foreach (var (name, value) in variables.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                builder.Append(name).Append('=').Append(value).Append(';');
        }
        return builder.ToString();
    }

    private static void AppendLayerFingerprint(StringBuilder builder, string name, PermissionLayer? layer)
    {
        builder.Append(name).Append(':');
        if (layer is null)
        {
            builder.Append("none;");
            return;
        }

        builder.Append(layer.Scopes).Append('/').Append(layer.Applies).Append(';');
        foreach (var path in layer.Dependencies) builder.Append(path.Length).Append(':').Append(path);
        foreach (var (key, value) in layer.EnvironmentDefaults.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            builder.Append(key).Append('=').Append(value.Length).Append(':').Append(value);
        foreach (var fragment in layer.Fragments) AppendLayerFingerprint(builder, "fragment", fragment);
        foreach (var (kind, rules) in layer.Kinds.OrderBy(static pair => (int)pair.Key))
        {
            builder.Append((int)kind).Append("|a:");
            if (rules.AllowAll) builder.Append('*');
            foreach (var entry in rules.Allow.OrderBy(static value => value, StringComparer.Ordinal))
                builder.Append(entry).Append(',');
            builder.Append("|d:");
            if (rules.DenyAll) builder.Append('*');
            foreach (var entry in rules.Deny.OrderBy(static value => value, StringComparer.Ordinal))
                builder.Append(entry).Append(',');
            builder.Append("|f:").Append(rules.AllowAll ? '1' : '0').Append(rules.DenyAll ? '1' : '0').Append(';');
        }
    }

    internal sealed record ConfigurationCandidate(
        MaieuticsOptions Options,
        CapabilityRegistry CapabilityRegistry,
        PermissionLayer? AppPermissionsDefaults,
        PermissionLayer? WorkspacePermissionsProfile,
        AgentToolApprovalPolicy ToolApprovalPolicy,
        TimeSpan ToolApprovalWaitTimeout,
        ConfigurationKey Key)
    {
        internal ConfigurationSnapshot ToSnapshot(long version) => new(
            version,
            Options,
            CapabilityRegistry,
            AppPermissionsDefaults,
            WorkspacePermissionsProfile,
            ToolApprovalPolicy,
            ToolApprovalWaitTimeout,
            Key);
    }

    internal sealed record ConfigurationKey(
        string? SystemPrompt,
        int MaxRetainedTurns,
        int MaxHistoryBytes,
        double AutoCompactionThreshold,
        int CompactionRetainTurns,
        int CompactionMaxSummaryCharacters,
        int CompactionInputCharacters,
        int MaxInputCharacters,
        int MaxResponseCharacters,
        int MaxModelIterationsPerTurn,
        int MaxTurnStopContinuations,
        TimeSpan MaxTurnDuration,
        int MaxToolCallsPerTurn,
        int MaxToolArgumentsBytes,
        int MaxInstructionCharacters,
        int MaxToolResultBytes,
        int MaxToolProgressEventsPerCall,
        int EventBufferCapacity,
        string PermissionsFingerprint,
        PermissionPreset Preset,
        string ToolApprovalFingerprint,
        string SandboxFingerprint,
        string PromptsFingerprint,
        string CompanionFingerprint);

    internal sealed record ConfigurationSnapshot(
        long Version,
        MaieuticsOptions Options,
        CapabilityRegistry CapabilityRegistry,
        PermissionLayer? AppPermissionsDefaults,
        PermissionLayer? WorkspacePermissionsProfile,
        AgentToolApprovalPolicy ToolApprovalPolicy,
        TimeSpan ToolApprovalWaitTimeout,
        ConfigurationKey Key);
}
