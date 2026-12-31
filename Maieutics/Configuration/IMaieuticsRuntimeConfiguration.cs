using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Processes;
using Maieutics.Prompts;
using Maieutics.Providers;
using Maieutics.Providers.Probing;

namespace Maieutics.Configuration;

/// <summary>Pure configuration snapshot surface: validated options, permissions, prompts,
/// subagent overrides, plugin settings, tool approval policy, and sandbox options.</summary>
internal interface IMaieuticsRuntimeConfiguration : IPromptConfigurationSource
{
    long Version { get; }

    MaieuticsConfigurationReloadInfo LastReload { get; }

    MaieuticsOptions CurrentOptions { get; }

    CapabilityRegistry CapabilityRegistry { get; }

    PermissionLayer? AppPermissionsDefaults { get; }

    PermissionLayer? WorkspacePermissionsProfile { get; }

    /// <summary>The preset bound from the active configuration generation.</summary>
    PermissionPreset ConfiguredPermissionPreset { get; }

    /// <summary>Global custom permission variables from <c>Maieutics:Permissions:Variables</c>.</summary>
    IReadOnlyDictionary<string, string> PermissionVariables { get; }

    AgentToolApprovalPolicy GetToolApprovalPolicy();

    TimeSpan ToolApprovalWaitTimeout { get; }

    MaieuticsProcessSandboxOptions ProcessSandboxOptions { get; }

    /// <summary>The active compatibility-adapter configuration.</summary>
    MaieuticsCompatibilityOptions CompatibilityOptions { get; }

    /// <summary>Resolves one contributor's live prompt configuration from the active snapshot.</summary>
    PromptContributorConfig? ResolvePromptContributor(string contributorId);

    /// <summary>The active configuration's subagent profile overrides, in ordinal name order.</summary>
    IReadOnlyList<SubagentProfileOverride> SnapshotSubagentProfileOverrides();

    /// <summary>The active limits for plugin auxiliary model completions.</summary>
    PluginModelCompleteSettings GetPluginModelCompleteSettings();

    /// <summary>The active maximum UTF-16 character length of one user turn.</summary>
    int MaxInputCharacters { get; }

    /// <summary>Resolves one plugin's merged, schema-validated settings object, including
    /// writeOnly values for delivery to the plugin worker.</summary>
    JsonElement? ResolvePluginSettings(string pluginId, PluginSettingsSchema? schema = null);

    /// <summary>Whether the named compaction-prompt contributor is enabled.</summary>
    bool IsCompactionContributorEnabled(string contributorId);

    /// <summary>Whether the named built-in plugin is enabled across prompt and compaction surfaces.</summary>
    bool IsPluginEnabled(string pluginId);

    /// <summary>The active SessionTitle provider plugin id.</summary>
    string GetSessionTitleProviderId();
}

/// <summary>An agent run profile provider that scopes plugin tools, dynamic MCP leases, and
/// lifecycle hooks to one workspace root.</summary>
internal interface IWorkspaceScopedRunProfileProvider : IAgentRunProfileProvider
{
    /// <summary>Acquires a run profile lease scoped to <paramref name="workspaceRoot" /> so
    /// plugin tools, dynamic MCP leases, and lifecycle hooks reflect that workspace's active
    /// plugin visibility.</summary>
    Task<IAgentRunProfileLease> AcquireAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken = default) =>
        AcquireAsync(cancellationToken);
}

/// <summary>Assembles immutable agent run profiles for the default selection or an explicit
/// session profile override.</summary>
internal interface IMaieuticsRunProfileProvider : IWorkspaceScopedRunProfileProvider
{
    /// <summary>Acquires a run profile lease for one explicit configured profile id,
    /// bypassing the process selection (the per-session override path). Returns
    /// <see langword="null" /> when the id no longer resolves.</summary>
    Task<IAgentRunProfileLease?> AcquireProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default);

    /// <summary>Acquires a run profile lease for one explicit configured profile id scoped to
    /// <paramref name="workspaceRoot" />.</summary>
    Task<IAgentRunProfileLease?> AcquireProfileAsync(
        string profileId,
        string? workspaceRoot,
        CancellationToken cancellationToken = default) =>
        AcquireProfileAsync(profileId, cancellationToken);
}

/// <summary>The active, validated <c>model.complete</c> limits.</summary>
internal sealed record PluginModelCompleteSettings(
    int MaxConcurrentPerPlugin,
    int MaxOutputTokens,
    TimeSpan Timeout);

internal interface IMaieuticsModelProfileController
{
    MaieuticsModelProfileSelection GetModelProfileSelection();

    IReadOnlyList<MaieuticsModelProfileInfo> GetCachedAutomaticModelProfiles();

    IReadOnlyList<string> GetModelSourceIds();

    /// <summary>Gets the configured context-window capacity of one effective profile id, or
    /// <see langword="null" /> when the profile is unknown or declares none.</summary>
    long? GetContextWindow(string? profileId);

    string ResolveEffectiveProfileId(string? overrideProfileId);

    Task ObserveProfileChanges();

    /// <summary>
    ///     Resolves one profile-selection value exactly like <see cref="SelectModelProfileAsync" /> — a
    ///     configured profile id, a model name matching exactly one configured profile, or an automatic
    ///     <c>@source/model</c> selector from the discovery cache — without changing the process
    ///     selection. An automatic selector registers a per-selector generation so later explicit
    ///     acquisitions resolve from the registry instead of the expiring discovery cache.
    /// </summary>
    /// <param name="profileId">The selection value a session override stores.</param>
    /// <returns>The resolved profile id or automatic selector to keep as the override.</returns>
    /// <exception cref="ArgumentException">
    ///     The value matches no profile, matches several profiles, or no cached automatic model
    ///     carries it.
    /// </exception>
    string PrepareProfileOverride(string profileId);

    /// <summary>
    ///     Gets the registered automatic profile for one selection value, or <see langword="null" />
    ///     when the value is not a registered (still-valid) automatic selector. Registered entries back
    ///     session overrides, so surfaces that resolve a stored override id — the
    ///     <c>%model current</c> render — can describe it.
    /// </summary>
    MaieuticsModelProfileInfo? GetRegisteredAutomaticProfile(string profileId);

    ValueTask SelectModelProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default);

    void ResetModelProfile();

    /// <summary>Returns models discovered from each model source's API endpoint.</summary>
    /// <param name="sourceId">Optional source identifier to filter by.</param>
    /// <param name="refresh">When true, bypasses the cache and re-fetches from the API.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The list of discovered model groups, one per source.</returns>
    ValueTask<IReadOnlyList<DiscoveredModelGroup>> GetDiscoveredModelsAsync(
        string? sourceId = null,
        bool refresh = false,
        CancellationToken cancellationToken = default);

    /// <summary>Runs the explicitly triggered endpoint probe for one source and model. When
    /// <paramref name="model" /> is null the first configured profile for the source, or the
    /// first discovered model, is probed. The result is persisted in the probe cache.</summary>
    /// <exception cref="ArgumentException">The source or model cannot be resolved.</exception>
    ValueTask<EndpointProbeEntry> ProbeEndpointAsync(
        string sourceId,
        string? model,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the unexpired endpoint probe entries.</summary>
    IReadOnlyList<EndpointProbeEntry> GetEndpointProbes();

    /// <summary>Clears every persisted endpoint probe entry.</summary>
    void ClearEndpointProbes();
}

internal sealed record MaieuticsModelProfileSelection(
    string DefaultProfileId,
    string SelectedProfileId,
    bool HasSessionOverride,
    IReadOnlyList<MaieuticsModelProfileInfo> Profiles);

internal sealed record MaieuticsRuntimeStatus(
    long Version,
    MaieuticsModelProfileSelection ModelSelection,
    MaieuticsConfigurationReloadInfo LastReload,
    IReadOnlyList<MaieuticsCapabilityInfo> CapabilityProfiles)
{
    /// <summary>The active process-sandbox posture, including whether this platform has a
    /// native launcher, or null when the host has no sandbox policy (tests and embeddings).</summary>
    internal ProcessSandboxStatus? Sandbox { get; init; }
}

internal sealed record MaieuticsCapabilityInfo(
    string SourceId,
    string ModelId,
    bool Matched,
    bool KnownVendor,
    AgentModelCapabilities Capabilities,
    IReadOnlyList<string> PotentialCapabilities,
    IReadOnlyList<string> HostedCapabilities);

internal sealed record MaieuticsConfigurationReloadInfo(
    long Attempt,
    MaieuticsConfigurationReloadOutcome Outcome,
    long ActiveVersion);

internal enum MaieuticsConfigurationReloadOutcome
{
    NotAttempted,
    Unchanged,
    Applied,
    Rejected
}

internal sealed record MaieuticsModelProfileInfo(
    string Id,
    string SourceId,
    string Provider,
    string Model,
    bool IsDefault,
    bool IsSelected,
    bool IsAutomatic = false);

internal static class MaieuticsAutomaticProfileSelector
{
    internal static string Format(string sourceId, string model)
    {
        return $"@{sourceId}/{model}";
    }

    internal static bool TryParse(string value, out string sourceId, out string model)
    {
        sourceId = string.Empty;
        model = string.Empty;
        if (value.Length < 4 || value[0] != '@') return false;

        var separator = value.IndexOf('/');
        if (separator <= 1 || separator == value.Length - 1) return false;

        sourceId = value[1..separator];
        model = value[(separator + 1)..];
        return !sourceId.Any(char.IsWhiteSpace) && !model.Any(char.IsWhiteSpace);
    }
}

/// <summary>Groups models discovered from one model source.</summary>
internal sealed record DiscoveredModelGroup(
    string SourceId,
    string Provider,
    ModelDiscoveryFailureKind? Failure,
    IReadOnlyList<AgentModelDescriptor> Models);

internal enum ModelDiscoveryFailureKind
{
    ProviderError
}
