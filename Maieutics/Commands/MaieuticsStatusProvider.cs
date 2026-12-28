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

        var scopedPlugins = pluginHosts.ForWorkspace(workspaceRoot);
        var presenters = scopedPlugins.SnapshotToolPresenters()
            .Select(static presenter => new PresenterStatus(
                presenter.PluginId, "ToolPresenter", presenter.Presenter.Name))
            .Concat(scopedPlugins.SnapshotArtifactPresenters()
                .Select(static presenter => new PresenterStatus(
                    presenter.PluginId, "ArtifactPresenter", presenter.Presenter.Name)))
            .OrderBy(static presenter => presenter.PluginId, StringComparer.Ordinal)
            .ThenBy(static presenter => presenter.Kind, StringComparer.Ordinal)
            .ThenBy(static presenter => presenter.Name, StringComparer.Ordinal)
            .ToArray();
        return new MaieuticsStatusSnapshot(
            runtimeStatus,
            workspace?.Capture(),
            scopedPlugins.GetStatus(),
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
            ToolPresenters = presenters.Count(static item => item.Kind == "ToolPresenter"),
            ArtifactPresenters = presenters.Count(static item => item.Kind == "ArtifactPresenter"),
            Presenters = presenters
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

    internal IReadOnlyList<PresenterStatus> Presenters { get; init; } = [];
}

/// <summary>One active tool or artifact presenter registration.</summary>
internal sealed record PresenterStatus(string PluginId, string Kind, string Name);
