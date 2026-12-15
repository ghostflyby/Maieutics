using System.Collections.Immutable;
using System.Collections.Concurrent;
using Maieutics.Agent;

namespace Maieutics.Prompts;

internal enum PromptEntryStatus
{
    Included,
    Disabled,
    Filtered,
    Empty,
    Failed,
    BudgetExceeded
}

internal sealed record PromptCompositionEntryReport(
    string Id,
    string Source,
    string Name,
    PromptSourceKind SourceKind,
    PromptPhase Phase,
    int EffectivePriority,
    PromptEntryStatus Status,
    string? Reason,
    int Characters,
    bool Truncated);

internal sealed record PromptCompositionReport(
    DateTimeOffset ComposedAt,
    string RunKind,
    int BaseCharacters,
    int TotalCharacters,
    int MaxInstructionCharacters,
    ImmutableArray<PromptCompositionEntryReport> Entries);

internal sealed record PromptCompositionResult(
    ImmutableArray<string> Sections,
    PromptCompositionReport Report);

/// <summary>Holds the latest composition report per live session for management surfaces.</summary>
internal sealed class PromptCompositionReportStore
{
    private readonly ConcurrentDictionary<AgentSessionId, PromptCompositionReport> _reports = new();

    internal void Set(AgentSessionId sessionId, PromptCompositionReport report)
    {
        _reports[sessionId] = report;
    }

    internal PromptCompositionReport? Get(AgentSessionId sessionId)
    {
        return _reports.GetValueOrDefault(sessionId);
    }

    internal void Remove(AgentSessionId sessionId)
    {
        _reports.TryRemove(sessionId, out _);
    }
}
