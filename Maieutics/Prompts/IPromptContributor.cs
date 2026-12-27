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
    PromptSourceKind? SourceKind = null,
    PromptEntryStatus? Status = null,
    string? Reason = null,
    IReadOnlyList<string>? PathGlobs = null)
{
    internal bool MatchesPaths(IReadOnlyCollection<string>? paths)
    {
        if (PathGlobs is not { Count: > 0 } globs) return true;
        if (paths is null || paths.Count == 0) return false;
        return globs.Any(glob => paths.Any(path => PathGlobMatcher.Matches(glob, path)));
    }
}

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

/// <summary>Exactly one contributor can represent a dynamically present source set; its
/// detailed descriptors replace the aggregate bridge entry in the catalog.</summary>
internal interface IPromptContributorCatalog
{
    IReadOnlyList<PromptContributorDescriptor> DescribeContributors();
}

/// <summary>A contributor that should be omitted without a report entry when its condition
/// does not apply (for example a fallback whose primary provider is available).</summary>
internal interface IPromptContributorGate
{
    bool IsActive(PromptComposeContext context, PromptContributorConfig? config);
}
