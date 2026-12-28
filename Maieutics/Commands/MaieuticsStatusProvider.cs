using Maieutics.Agent;
using Maieutics.Compatibility;
using Maieutics.Configuration;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Plugins;
using Maieutics.Processes;
using Maieutics.Prompts;
using Maieutics.Skills;

namespace Maieutics.Commands;

internal sealed class MaieuticsStatusProvider(
    MaieuticsAgentSessionManager session,
    IMaieuticsRuntimeConfiguration runtimeConfiguration,
    MaieuticsModelCatalog modelCatalog,
    IProcessSandboxPolicy processSandbox,
    SessionWorkspaceRouter workspaces,
    PluginHostManager pluginHosts,
    IMaieuticsMcpController mcpController,
    DenoReplRegistry replRegistry,
    SubagentProfileRegistry subagentProfiles)
{
    internal async Task<MaieuticsStatusSnapshot> CaptureAsync(
        AgentSessionId? sessionId,
        CancellationToken cancellationToken)
    {
        var addressed = sessionId ?? session.Id;
        var workspaceRoot = workspaces.TryResolve(addressed)?.RootPath;
        await pluginHosts.ForWorkspace(workspaceRoot).EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return Capture(addressed);
    }

    internal MaieuticsStatusSnapshot Capture(AgentSessionId? sessionId = null)
    {
        var addressed = sessionId ?? session.Id;
        var workspace = workspaces.TryResolve(addressed);
        var workspaceRoot = workspace?.RootPath;
        var skills = workspaces.ResolveSkillCatalog(addressed).Current;
        var contributors = session.PromptOrchestrator.DescribeContributors();
        var prompts = new PromptStatus(
            contributors.Count,
            contributors.Count(static contributor => contributor.Enabled),
            session.PromptReports.Get(addressed));
        var profiles = subagentProfiles.Snapshot(workspaceRoot)
            .Select(static profile => new SubagentProfileStatus(
                profile.Name, profile.Source, profile.IsBuiltIn, profile.Enabled))
            .ToArray();

        var pluginRecommendations = pluginHosts.ForWorkspace(workspaceRoot).GetPluginRecommendations();
        var runtimeStatus = new MaieuticsRuntimeStatus(
            runtimeConfiguration.Version,
            modelCatalog.GetModelProfileSelection(),
            runtimeConfiguration.LastReload,
            modelCatalog.GetCapabilityInfos())
        {
            Sandbox = processSandbox.GetStatus(addressed)
        };

        return new MaieuticsStatusSnapshot(
            runtimeStatus,
            workspace?.Capture(),
            pluginHosts.ForWorkspace(workspaceRoot).GetStatus(),
            mcpController.GetMcpServers(workspaceRoot),
            replRegistry.List(addressed),
            new SkillCatalogStatus(
                skills.Skills.Length,
                skills.Count(SkillSource.Workspace),
                skills.Count(SkillSource.User),
                skills.Diagnostics.Length),
            prompts,
            profiles)
        {
            PluginRecommendations = pluginRecommendations,
            ToolPresenters = pluginHosts.ForWorkspace(workspaceRoot).SnapshotToolPresenters().Count,
            ArtifactPresenters = pluginHosts.ForWorkspace(workspaceRoot).SnapshotArtifactPresenters().Count
        };
    }
}

/// <summary>The skill catalog line of the status snapshot (ADR 0039): active skill counts
/// per source plus the diagnostics count from the latest merged catalog.</summary>
internal sealed record SkillCatalogStatus(
    int TotalSkills,
    int WorkspaceSkills,
    int UserSkills,
    int Diagnostics);

internal sealed record PromptStatus(
    int TotalContributors,
    int EnabledContributors,
    PromptCompositionReport? LatestReport);

/// <summary>One resolved subagent profile exposed by status and management surfaces.</summary>
internal sealed record SubagentProfileStatus(
    string Name,
    string Source,
    bool IsBuiltIn,
    bool Enabled);

internal sealed record MaieuticsStatusSnapshot(
    MaieuticsRuntimeStatus Runtime,
    WorkspaceSnapshot? Workspace,
    PluginHostStatus Plugins,
    IReadOnlyList<MaieuticsMcpServerInfo> McpServers,
    DenoReplListResult Repls,
    SkillCatalogStatus? Skills = null,
    PromptStatus? Prompts = null,
    SubagentProfileStatus[]? SubagentProfiles = null)
{
    internal IReadOnlyList<PluginRecommendation> PluginRecommendations { get; init; } = [];

    internal int ToolPresenters { get; init; }

    internal int ArtifactPresenters { get; init; }
}
