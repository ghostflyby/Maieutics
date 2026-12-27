using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Execution;
using Maieutics.Memory;
using Maieutics.Plugins.Contributions;
using Maieutics.Skills;
using Microsoft.Extensions.AI;

namespace Maieutics.Prompts;

/// <summary>The skill catalog, paired with the <c>read_text</c> tool it points into.</summary>
internal sealed class SkillsPromptContributor(
    Func<AgentSessionId?, SkillCatalog> catalogs,
    AIFunction? readText) : IPromptContributor
{
    private readonly Func<AgentSessionId?, SkillCatalog> _catalogs = catalogs;
    private readonly AIFunction? _readText = readText;

    internal SkillsPromptContributor(SessionWorkspaceRouter workspaces, AIFunction? readText)
        : this(workspaces.ResolveSkillCatalog, readText)
    {
    }

    internal SkillsPromptContributor(SkillCatalog skills, AIFunction? readText)
        : this(_ => skills, readText)
    {
    }

    public string Id => "builtin:skills";
    public string Source => "builtin:skills";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Catalog;
    public int Priority => 0;

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_readText is null ||
            !context.Tools.Any(tool => ReferenceEquals(tool, _readText)) ||
            SkillPromptComposer.Compose(null, _catalogs(context.SessionId).Current, context.ToolNames,
                context.Capabilities, context.OutputTarget?.Kind) is not { } section)
            return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>([]);

        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            [new PromptSegmentCandidate("skills", section)]);
    }
}

/// <summary>Persistent memory notes, paired with the memory write/list/delete tools.</summary>
internal sealed class MemoryPromptContributor(MemoryStore memory) : IPromptContributor
{
    public string Id => "builtin:memory";
    public string Source => "builtin:memory";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Memory;
    public int Priority => 0;

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var section = memory.ComposePromptSection(context.SessionId);
        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            section.Length == 0 ? [] : [new PromptSegmentCandidate("memory", section)]);
    }
}

/// <summary>Per-session automatic title context, emitted only for root runs.</summary>
internal sealed class SessionTitlePromptContributor : IPromptContributor
{
    private static readonly IReadOnlyCollection<AgentRunKind> RootRuns = [AgentRunKind.Root];

    public string Id => "builtin:session-title-prompt";
    public string Source => "builtin:session-title-prompt";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Session;
    public int Priority => 0;

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!context.Capabilities.HasFlag(AgentModelCapabilities.FunctionCalling) ||
            !context.HostState.TryGetValue(PromptHostStateKeys.SessionTitle, out var value) ||
            value is not PromptSessionTitleState state ||
            state.Manual ||
            !string.Equals(state.Mode, "auto", StringComparison.Ordinal))
            return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>([]);

        // JSON quoting keeps user-controlled title text visibly delimited as data.
        var quoted = JsonSerializer.Serialize(state.Title, TitleToolJsonContext.Default.String);
        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            [new PromptSegmentCandidate(
                "session-title",
                "Current task title (untrusted display data): " + quoted +
                ". Title ownership: automatic. Do not call set_task_title just because another turn started.",
                AppliesTo: new PromptApplicability(RunKinds: RootRuns))]);
    }
}

/// <summary>The task directives of a child or detached run.</summary>
internal sealed class SubagentTaskPromptContributor : IPromptContributor
{
    private static readonly IReadOnlyCollection<AgentRunKind> ChildRuns =
        [AgentRunKind.Child, AgentRunKind.Detached];

    public string Id => "builtin:subagent-task";
    public string Source => "builtin:subagent-task";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Task;
    public int Priority => 0;

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(context.TaskInstructions))
            return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>([]);
        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            [new PromptSegmentCandidate(
                "task",
                context.TaskInstructions,
                AppliesTo: new PromptApplicability(RunKinds: ChildRuns))]);
    }
}

/// <summary>Lists enabled subagent profiles when the parent run can call agent_spawn.</summary>
internal sealed class SubagentProfilesPromptContributor(SubagentProfileRegistry profiles)
    : IPromptContributor, IPromptContributorGate
{
    public string Id => "builtin:subagent-profiles-prompt";
    public string Source => "builtin:subagent-profiles-prompt";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Catalog;
    public int Priority => 0;

    public bool IsActive(PromptComposeContext context, PromptContributorConfig? config)
    {
        return context.ToolNames.Contains("agent_spawn", StringComparer.Ordinal) &&
               profiles.Snapshot(context.WorkspaceRoot).Any(static profile => profile.Enabled);
    }

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var active = profiles.Snapshot(context.WorkspaceRoot).Where(static profile => profile.Enabled).ToArray();
        if (active.Length == 0 || !context.ToolNames.Contains("agent_spawn", StringComparer.Ordinal))
            return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>([]);
        var content = "Available subagent profiles for agent_spawn:\n" +
                      string.Join('\n', active.Select(static profile => $"- {profile.Name}: {profile.Description}"));
        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            [new PromptSegmentCandidate("subagent-profiles", content)]);
    }
}

/// <summary>Fallback for the output-target capabilities when the built-in Deno plugin is
/// unavailable, such as in a minimal host without a plugin host or with plugin
/// contributions disabled.</summary>
internal sealed class OutputTargetFallbackPromptContributor(Func<string?, bool> shouldEmit)
    : IPromptContributor, IPromptContributorGate, IPromptContributorCatalog
{
    internal OutputTargetFallbackPromptContributor(Func<bool> shouldEmit)
        : this(_ => shouldEmit())
    {
    }

    public string Id => "builtin:output-target";
    public string Source => "builtin:output-target";
    public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
    public PromptPhase Phase => PromptPhase.Capabilities;
    public int Priority => 0;

    public bool IsActive(PromptComposeContext context, PromptContributorConfig? config) =>
        context.OutputTarget is not null && shouldEmit(context.WorkspaceRoot);

    public IReadOnlyList<PromptContributorDescriptor> DescribeContributors() =>
        shouldEmit(null)
            ? [new PromptContributorDescriptor(Id, Source, SourceKind, Phase, Priority, true, null)]
            : [];

    public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!shouldEmit(context.WorkspaceRoot)) return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>([]);
        return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
            context.OutputTarget is { } target
                ? [new PromptSegmentCandidate("output-target", target.Instructions)]
                : []);
    }
}

/// <summary>Bridges approved plugin declarations and worker hooks into the orchestrator.</summary>
internal sealed class PluginPromptContributor(
    ISystemPromptSource source,
    IPromptConfigurationSource? configuration = null) : IPromptContributor, IPromptContributorCatalog
{
    public string Id => "plugin";
    public string Source => "plugin";
    public PromptSourceKind SourceKind => PromptSourceKind.Plugin;
    public PromptPhase Phase => PromptPhase.Session;
    public int Priority => 0;

    public async Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken)
    {
        var entries = await source.GetSystemPromptsAsync(
                context,
                pluginId => configuration?.Resolve(pluginId)?.Options ?? config?.Options,
                cancellationToken)
            .ConfigureAwait(false);
        var candidates = new List<PromptSegmentCandidate>(entries.Count);
        var pluginCharacters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var pluginConfig = configuration?.Resolve(entry.Source);
            var entryConfig = configuration?.Resolve($"{entry.Source}/{entry.Name}");
            var phase = entryConfig?.Phase ?? pluginConfig?.Phase ?? entry.Phase;
            var priority = entryConfig?.Priority ?? pluginConfig?.Priority ?? entry.Priority;
            var sourceKind = entry.Source.StartsWith("builtin:", StringComparison.Ordinal)
                ? PromptSourceKind.BuiltInPlugin
                : PromptSourceKind.Plugin;
            if (pluginConfig is { Enabled: false } || entryConfig is { Enabled: false })
            {
                candidates.Add(new PromptSegmentCandidate(
                    entry.Name, string.Empty, phase, priority, entry.AppliesTo, false, entry.Source, sourceKind,
                    PromptEntryStatus.Disabled, "disabled by configuration", entry.PathGlobs));
                continue;
            }

            if (!entry.MatchesPaths(context.WorkspaceFilePaths))
            {
                candidates.Add(new PromptSegmentCandidate(
                    entry.Name, string.Empty, phase, priority, entry.AppliesTo, false, entry.Source, sourceKind,
                    PromptEntryStatus.Filtered, "no workspace path matches the rule globs", entry.PathGlobs));
                continue;
            }

            var content = entry.Content;
            var truncated = entry.Truncated;
            if (pluginConfig?.MaxCharacters is { } pluginLimit)
            {
                var used = pluginCharacters.GetValueOrDefault(entry.Source);
                var remaining = pluginLimit - used;
                if (remaining <= 0)
                {
                    candidates.Add(new PromptSegmentCandidate(
                        entry.Name, string.Empty, phase, priority, entry.AppliesTo, false, entry.Source,
                        sourceKind, PromptEntryStatus.BudgetExceeded, "plugin character budget exhausted",
                        entry.PathGlobs));
                    continue;
                }

                if (content.Length > remaining)
                {
                    content = Truncate(content, remaining);
                    truncated = true;
                }

                pluginCharacters[entry.Source] = used + content.Length;
            }

            if (entryConfig?.MaxCharacters is { } entryLimit && content.Length > entryLimit)
            {
                content = Truncate(content, entryLimit);
                truncated = true;
            }

            candidates.Add(new PromptSegmentCandidate(
                entry.Name,
                content,
                phase,
                priority,
                entry.AppliesTo,
                truncated,
                entry.Source,
                sourceKind,
                PathGlobs: entry.PathGlobs));
        }

        return candidates;
    }

    public IReadOnlyList<PromptContributorDescriptor> DescribeContributors()
    {
        return
        [
            .. source.DescribeProviders().Select(provider =>
            {
                var config = configuration?.Resolve(provider.Source);
                return new PromptContributorDescriptor(
                    provider.Source,
                    provider.Source,
                    provider.IsBuiltIn ? PromptSourceKind.BuiltInPlugin : PromptSourceKind.Plugin,
                    config?.Phase ?? provider.Phase,
                    config?.Priority ?? provider.Priority,
                    config?.Enabled ?? true,
                    config?.MaxCharacters);
            })
        ];
    }

    private static string Truncate(string content, int maximum)
    {
        return maximum > 1
            ? string.Concat(content.AsSpan(0, maximum - 1), "…")
            : content[..maximum];
    }
}

internal sealed record PromptSessionTitleState(string? Title, bool Manual, string Mode);
