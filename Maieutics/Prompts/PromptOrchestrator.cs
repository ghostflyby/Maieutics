using System.Collections.Immutable;
using System.Text.Json;
using Maieutics.Agent;

namespace Maieutics.Prompts;

/// <summary>Single composition entrypoint: collects contributor segments, applies live
/// configuration and declarative applicability, orders them canonically, and reports what
/// happened. The aggregate instruction budget stays fail-closed in the Agent session.</summary>
internal sealed class PromptOrchestrator
{
    private const int MinimumPriority = -1_000;
    private const int MaximumPriority = 1_000;

    private readonly ImmutableArray<IPromptContributor> _contributors;
    private readonly IPromptConfigurationSource? _configuration;
    private readonly PromptCompositionReportStore? _reports;
    private readonly TimeProvider _clock;

    internal PromptOrchestrator(
        IEnumerable<IPromptContributor> contributors,
        IPromptConfigurationSource? configuration = null,
        PromptCompositionReportStore? reports = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        _contributors = [.. contributors];
        _configuration = configuration;
        _reports = reports;
        _clock = clock ?? TimeProvider.System;
        var duplicate = _contributors.GroupBy(static contributor => contributor.Id, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"The prompt contributor id '{duplicate.Key}' is registered more than once.",
                nameof(contributors));
    }

    internal async Task<PromptCompositionResult> ComposeAsync(
        PromptComposeContext context,
        string? basePrompt,
        int maxInstructionCharacters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInstructionCharacters, 1);
        cancellationToken.ThrowIfCancellationRequested();

        var baseCharacters = basePrompt?.Length ?? 0;
        var composed = new List<ComposedSegment>();
        if (!string.IsNullOrEmpty(basePrompt))
        {
            composed.Add(new ComposedSegment(
                new PromptCompositionEntryReport(
                    "base", "config", "system-prompt", PromptSourceKind.Base, PromptPhase.Base, 0,
                    PromptEntryStatus.Included, null, baseCharacters, false),
                null));
        }

        var groups = await Task.WhenAll(_contributors.Select(CollectAsync)).ConfigureAwait(false);
        foreach (var group in groups) composed.AddRange(group);

        async Task<List<ComposedSegment>> CollectAsync(IPromptContributor contributor)
        {
            var segments = new List<ComposedSegment>();
            cancellationToken.ThrowIfCancellationRequested();
            var config = Resolve(contributor.Id);
            var phase = config?.Phase ?? contributor.Phase;
            var priority = ClampPriority(config?.Priority ?? contributor.Priority);
            if (config is { Enabled: false })
            {
                segments.Add(Skipped(contributor, phase, priority, PromptEntryStatus.Disabled,
                    "disabled by configuration"));
                return segments;
            }
            if (contributor is IPromptContributorGate gate && !gate.IsActive(context, config))
                return segments;

            IReadOnlyList<PromptSegmentCandidate> candidates;
            try
            {
                candidates = await contributor.CollectAsync(context, config, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                segments.Add(Skipped(contributor, phase, priority, PromptEntryStatus.Failed,
                    $"contributor failed ({exception.GetType().Name})"));
                return segments;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (candidates.Count == 0)
            {
                segments.Add(Skipped(contributor, phase, priority, PromptEntryStatus.Empty, null));
                return segments;
            }

            var contributedCharacters = 0;
            foreach (var candidate in candidates)
            {
                var candidatePhase = config?.Phase ?? candidate.Phase ?? contributor.Phase;
                var candidatePriority = ClampPriority(
                    config?.Priority ?? candidate.Priority ?? contributor.Priority);
                var candidateSource = candidate.Source ?? contributor.Source;
                var candidateSourceKind = candidate.SourceKind ?? contributor.SourceKind;
                if (candidate.Status is { } overridden && overridden != PromptEntryStatus.Included)
                {
                    segments.Add(new ComposedSegment(
                        Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                            overridden, candidate.Reason, 0, false, candidateSource, candidateSourceKind),
                        null));
                    continue;
                }
                if (candidate.AppliesTo is { } applicability && !applicability.Matches(context))
                {
                    segments.Add(new ComposedSegment(
                        Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                            PromptEntryStatus.Filtered, "not applicable to this run", 0, false,
                            candidateSource, candidateSourceKind),
                        null));
                    continue;
                }

                if (!candidate.MatchesPaths(context.WorkspaceFilePaths))
                {
                    segments.Add(new ComposedSegment(
                        Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                            PromptEntryStatus.Filtered, "no workspace path matches the rule globs", 0, false,
                            candidateSource, candidateSourceKind),
                        null));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(candidate.Content))
                {
                    segments.Add(new ComposedSegment(
                        Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                            PromptEntryStatus.Empty, null, 0, false, candidateSource, candidateSourceKind),
                        null));
                    continue;
                }

                var content = candidate.Content;
                var truncated = candidate.Truncated;
                if (config?.MaxCharacters is { } limit)
                {
                    var remaining = limit - contributedCharacters;
                    if (remaining <= 0)
                    {
                        segments.Add(new ComposedSegment(
                            Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                                PromptEntryStatus.BudgetExceeded, "contributor character budget exhausted", 0, false,
                                candidateSource, candidateSourceKind),
                            null));
                        continue;
                    }

                    if (content.Length > remaining)
                    {
                        content = remaining > 1
                            ? string.Concat(content.AsSpan(0, remaining - 1), "…")
                            : content[..remaining];
                        truncated = true;
                    }
                }

                contributedCharacters += content.Length;
                var section = candidateSourceKind == PromptSourceKind.Plugin
                    ? $"SystemPrompt {JsonEncodedText.Encode(candidateSource)}/{candidate.Name}\n\n{content}"
                    : content;
                segments.Add(new ComposedSegment(
                    Entry(contributor, candidate.Name, candidatePhase, candidatePriority,
                        PromptEntryStatus.Included,
                        truncated ? "truncated by the contributor character budget" : null,
                        section.Length, truncated, candidateSource, candidateSourceKind),
                    section));
            }
            return segments;
        }

        var ordered = composed
            .OrderBy(static segment => (int)segment.Report.Phase)
            .ThenBy(static segment => segment.Report.EffectivePriority)
            .ThenBy(static segment => (int)segment.Report.SourceKind)
            .ThenBy(static segment => segment.Report.Source, StringComparer.Ordinal)
            .ThenBy(static segment => segment.Report.Name, StringComparer.Ordinal)
            .ToImmutableArray();
        var sections = ordered
            .Where(static segment => segment.Report.Status == PromptEntryStatus.Included &&
                                     segment.Content is not null)
            .Select(static segment => segment.Content ?? string.Empty)
            .ToImmutableArray();
        var total = baseCharacters + sections.Sum(static section => section.Length);
        var report = new PromptCompositionReport(
            _clock.GetUtcNow(),
            PromptRunKindNames.ToWireName(context.RunKind),
            baseCharacters,
            total,
            maxInstructionCharacters,
            [.. ordered.Select(static segment => segment.Report)]);
        if (_reports is not null && context is { RunKind: AgentRunKind.Root, SessionId: { } sessionId })
            _reports.Set(sessionId, report);
        return new PromptCompositionResult(sections, report);
    }

    internal IReadOnlyList<PromptContributorDescriptor> DescribeContributors()
    {
        var descriptors = new List<PromptContributorDescriptor>();
        foreach (var contributor in _contributors)
        {
            if (contributor is IPromptContributorCatalog catalog)
            {
                descriptors.AddRange(catalog.DescribeContributors());
                continue;
            }

            var config = Resolve(contributor.Id);
            descriptors.Add(new PromptContributorDescriptor(
                contributor.Id,
                contributor.Source,
                contributor.SourceKind,
                config?.Phase ?? contributor.Phase,
                ClampPriority(config?.Priority ?? contributor.Priority),
                config?.Enabled ?? true,
                config?.MaxCharacters));
        }

        return
        [
            .. descriptors
                .OrderBy(static descriptor => (int)descriptor.Phase)
                .ThenBy(static descriptor => descriptor.Priority)
                .ThenBy(static descriptor => (int)descriptor.SourceKind)
                .ThenBy(static descriptor => descriptor.Source, StringComparer.Ordinal)
                .ThenBy(static descriptor => descriptor.Id, StringComparer.Ordinal)
        ];
    }

    private PromptContributorConfig? Resolve(string id)
    {
        return _configuration?.Resolve(id) is { } config
            ? config with
            {
                Phase = config.Phase is { } phase && phase != PromptPhase.Base ? phase : null,
                MaxCharacters = config.MaxCharacters is >= 1 ? config.MaxCharacters : null,
                Priority = config.Priority is { } priority ? ClampPriority(priority) : null
            }
            : null;
    }

    private static int ClampPriority(int priority)
    {
        return Math.Clamp(priority, MinimumPriority, MaximumPriority);
    }

    private static ComposedSegment Skipped(
        IPromptContributor contributor,
        PromptPhase phase,
        int priority,
        PromptEntryStatus status,
        string? reason)
    {
        return new ComposedSegment(
            Entry(contributor, "*", phase, priority, status, reason, 0, false),
            null);
    }

    private static PromptCompositionEntryReport Entry(
        IPromptContributor contributor,
        string name,
        PromptPhase phase,
        int priority,
        PromptEntryStatus status,
        string? reason,
        int characters,
        bool truncated,
        string? source = null,
        PromptSourceKind? sourceKind = null)
    {
        var effectiveSource = source ?? contributor.Source;
        return new PromptCompositionEntryReport(
            !string.Equals(effectiveSource, contributor.Source, StringComparison.Ordinal)
                ? $"{effectiveSource}/{name}"
                : contributor.Id,
            effectiveSource,
            name,
            sourceKind ?? contributor.SourceKind,
            phase,
            priority,
            status,
            reason,
            characters,
            truncated);
    }

    private sealed record ComposedSegment(PromptCompositionEntryReport Report, string? Content);
}
