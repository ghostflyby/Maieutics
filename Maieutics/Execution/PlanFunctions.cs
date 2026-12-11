using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>One user-visible checklist step recorded by the plan tool.</summary>
internal sealed record AgentPlanStep(
    [property: JsonPropertyName("step")] string Step,
    [property: JsonPropertyName("status")] string Status);

/// <summary>One session's latest checklist and the monotonic revision that orders updates.</summary>
internal sealed record AgentPlanState(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("explanation")] string? Explanation,
    [property: JsonPropertyName("steps")] IReadOnlyList<AgentPlanStep> Steps);

/// <summary>
///     Session-scoped checklist state behind the <c>update_plan</c> tool. Plans are
///     presentation state owned by the executable: bounded, process-local, and shared by
///     every frontend that addresses the session. Waiters are signal-driven so the events
///     socket follows checklist updates without polling.
/// </summary>
internal sealed class AgentPlanStore
{
    internal const int MaximumSteps = 64;
    internal const int MaximumStepLength = 200;
    internal const int MaximumExplanationLength = 2000;
    /// <summary>Retained checklists are bounded: the least recently updated plan is dropped
    /// once the process holds this many, so abandoned sessions cannot grow the store forever.</summary>
    internal const int MaximumRetainedPlans = 256;
    private static readonly string[] Statuses = ["pending", "in_progress", "completed"];
    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, AgentPlanState> _plans = [];
    private readonly Dictionary<AgentSessionId, TaskCompletionSource> _signals = [];
    private long _revision;
    // Orders "forgotten" against a waiter's snapshot: a waiter that observed this value before
    // its plan disappeared returns instead of parking forever on a session that no longer plans.
    private long _forgetEpoch;

    /// <summary>Gets one session's current checklist, or null when the model never planned.</summary>
    internal AgentPlanState? Get(AgentSessionId sessionId)
    {
        lock (_gate) return _plans.GetValueOrDefault(sessionId);
    }

    /// <summary>Replaces one session's checklist and wakes every waiters for a newer revision.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The checklist exceeds its bounds or one
    /// status is not <c>pending</c>, <c>in_progress</c>, or <c>completed</c>.</exception>
    internal AgentPlanState Update(
        AgentSessionId sessionId,
        string? explanation,
        IReadOnlyList<AgentPlanStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count is < 1 or > MaximumSteps)
            throw new ArgumentOutOfRangeException(nameof(steps), steps.Count,
                $"The plan must carry between 1 and {MaximumSteps} steps.");
        if (explanation is { Length: > MaximumExplanationLength })
            throw new ArgumentOutOfRangeException(nameof(explanation), explanation.Length,
                $"The explanation must be at most {MaximumExplanationLength} characters.");
        var normalized = new AgentPlanStep[steps.Count];
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index]?.Step?.Trim();
            if (string.IsNullOrEmpty(step) || step.Length > MaximumStepLength)
                throw new ArgumentOutOfRangeException(nameof(steps),
                    $"Every plan step needs between 1 and {MaximumStepLength} characters.");
            var status = steps[index]!.Status;
            if (!Statuses.Contains(status, StringComparer.Ordinal))
                throw new ArgumentOutOfRangeException(nameof(steps),
                    "A plan step status must be pending, in_progress, or completed.");
            normalized[index] = new AgentPlanStep(step, status);
        }

        AgentPlanState plan;
        TaskCompletionSource? signal = null;
        List<TaskCompletionSource> signals = [];
        lock (_gate)
        {
            plan = new AgentPlanState(++_revision, explanation?.Trim() is { Length: > 0 } trimmed
                ? trimmed
                : null, normalized);
            _plans[sessionId] = plan;
            if (_signals.Remove(sessionId, out var pending))
            {
                signal = pending;
                _signals[sessionId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (_plans.Count > MaximumRetainedPlans)
            {
                var oldest = _plans.MinBy(static pair => pair.Value.Revision);
                if (oldest.Key != sessionId)
                {
                    // Capacity eviction is not deletion: keep the session's waiter parked so a
                    // later plan update still reaches it; only an explicit Forget ends the wait.
                    _plans.Remove(oldest.Key);
                    if (_signals.Remove(oldest.Key, out var forgottenSignal))
                        signals.Add(forgottenSignal);
                }
            }
        }

        signal?.TrySetResult();
        foreach (var forgotten in signals) forgotten.TrySetResult();
        return plan;
    }

    /// <summary>Drops one session's checklist and wakes its waiters. Deleting a session calls
    /// this so the store never retains a deleted session's state.</summary>
    internal void Forget(AgentSessionId sessionId)
    {
        TaskCompletionSource? signal = null;
        lock (_gate)
        {
            _plans.Remove(sessionId);
            _forgetEpoch++;
            if (_signals.Remove(sessionId, out var pending)) signal = pending;
        }

        signal?.TrySetResult();
    }

    /// <summary>Completes once the session's plan revision is newer than the caller's, the
    /// session's plan was forgotten after the wait began, or the token is cancelled. A session
    /// without a plan parks until its first update.</summary>
    internal async Task WaitForChangeAsync(
        AgentSessionId sessionId,
        long revision,
        CancellationToken cancellationToken)
    {
        long epoch;
        lock (_gate) epoch = _forgetEpoch;
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_plans.GetValueOrDefault(sessionId) is { } current && current.Revision > revision) return;
                if (!_plans.ContainsKey(sessionId) && _forgetEpoch > epoch) return;
                if (!_signals.TryGetValue(sessionId, out var pending))
                {
                    pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _signals[sessionId] = pending;
                }

                signal = pending.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>One checklist entry as the model submits it.</summary>
internal sealed record PlanStepInput(
    [property: JsonPropertyName("step")] string? Step,
    [property: JsonPropertyName("status")] string? Status);

/// <summary>What <c>update_plan</c> reports back as the structured result.</summary>
internal sealed record PlanUpdateResult(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("completed")] int Completed,
    [property: JsonPropertyName("total")] int Total);

/// <summary>Provider-neutral checklist tool: the model replaces the session's task plan so
/// both frontends can pin its progress while the run continues.</summary>
internal sealed class PlanFunctions
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(PlanJsonContext.Default.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

    private readonly AgentPlanStore _plans;

    internal PlanFunctions(AgentPlanStore plans)
    {
        _plans = plans ?? throw new ArgumentNullException(nameof(plans));
        Functions =
        [
            AIFunctionFactory.Create(
                (Func<AIFunctionArguments, PlanStepInput[], string?, CancellationToken, ValueTask<PlanUpdateResult>>)UpdateAsync,
                BuiltInToolClassifications.Options(
                    "update_plan",
                    "Records or replaces the session's task checklist. Call it whenever the plan " +
                    "changes: keep exactly one step in_progress while working and mark steps " +
                    "completed as they finish, so the user sees live progress.",
                    SerializerOptions))
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    private ValueTask<PlanUpdateResult> UpdateAsync(
        AIFunctionArguments arguments,
        [Description("The complete ordered checklist; it replaces the previous plan.")]
        PlanStepInput[] plan,
        [Description("Optional one-line reason for the change.")]
        string? explanation = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (arguments.Context?.TryGetValue(typeof(AgentToolContext), out var value) != true ||
            value is not AgentToolContext context)
            throw new AgentToolException(
                "tool_context_missing", "update_plan requires an Agent tool call.");

        var steps = new AgentPlanStep[plan.Length];
        for (var index = 0; index < plan.Length; index++)
            steps[index] = new AgentPlanStep(plan[index]?.Step ?? "", plan[index]?.Status ?? "");
        try
        {
            var updated = _plans.Update(context.SessionId, explanation, steps);
            return ValueTask.FromResult(new PlanUpdateResult(
                updated.Revision,
                updated.Steps.Count(static step => step.Status == "completed"),
                updated.Steps.Count));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new AgentToolException("plan_invalid", exception.Message);
        }
    }
}

/// <summary>Source-generated JSON binding for the plan tool and its wire projection.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PlanStepInput[]))]
[JsonSerializable(typeof(PlanUpdateResult))]
[JsonSerializable(typeof(AgentPlanState))]
[JsonSerializable(typeof(AgentPlanStep))]
internal sealed partial class PlanJsonContext : JsonSerializerContext;
