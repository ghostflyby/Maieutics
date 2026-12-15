using System.Text.Json;

namespace Maieutics.Prompts;

/// <summary>One named segment a contributor may emit for a run.</summary>
internal sealed record PromptSegmentCandidate(
    string Name,
    string Content,
    PromptPhase? Phase = null,
    int? Priority = null,
    PromptApplicability? AppliesTo = null,
    bool Truncated = false,
    string? Source = null,
    PromptSourceKind? SourceKind = null);

/// <summary>Resolved per-contributor configuration from the active configuration snapshot.</summary>
internal sealed record PromptContributorConfig
{
    public bool Enabled { get; init; } = true;

    public PromptPhase? Phase { get; init; }

    public int? Priority { get; init; }

    public int? MaxCharacters { get; init; }

    public JsonElement? Options { get; init; }
}

internal interface IPromptConfigurationSource
{
    PromptContributorConfig? Resolve(string contributorId);
}

/// <summary>A C#-native or bridged source of system-instruction segments.</summary>
internal interface IPromptContributor
{
    string Id { get; }

    string Source { get; }

    PromptSourceKind SourceKind { get; }

    PromptPhase Phase { get; }

    int Priority { get; }

    Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
        PromptComposeContext context,
        PromptContributorConfig? config,
        CancellationToken cancellationToken);
}
