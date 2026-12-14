using System.Collections.Immutable;

namespace Maieutics.Agent;

/// <summary>Identifies the canonical prefix replaced by one compaction and the tail kept
/// immediately after it. A replaced run can itself be a summary of earlier runs.</summary>
/// <param name="ReplacedRunIds">The run IDs of the replaced canonical turns in replay order.</param>
/// <param name="RetainedRunIds">The run IDs of the retained turns in replay order.</param>
public sealed record AgentSummaryCoverage(
    ImmutableArray<Guid> ReplacedRunIds,
    ImmutableArray<Guid> RetainedRunIds);
