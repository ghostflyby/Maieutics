using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Permissions;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>The model-facing subagent and task-control tools (ADR 0030). <c>agent_spawn</c>
/// starts a tool-style child run — blocking by default, or returning its task:// handle
/// immediately for in-turn fan-out — while <c>task_wait</c> and <c>task_cancel</c> address any
/// live task of the calling session through the task plane's uniform control contract. Spawn
/// permission parameters are requests, not authority: this adapter narrows the child to the
/// parent-registered tools it names, and the permission layer clamps further (ADR 0030
/// decision 3).</summary>
internal sealed class AgentSubagentFunctions
{
    private static readonly JsonSerializerOptions SerializerOptions =
        SubagentFunctionJsonContext.Default.Options;

    private readonly TaskResourceProvider _taskResources;
    private readonly PermissionOverrideRegistry? _permissionOverrides;
    private readonly AgentTaskWaitCoordinator _waitCoordinator;
    private readonly SubagentProfileRegistry? _profiles;

    /// <summary>The approval gate's parent link, resolved lazily. The registry is the frontend
    /// presenter, which depends (through the session service) on the run-profile provider that
    /// consumes this very tool list — resolving it in the constructor would close a DI cycle.
    /// Per-spawn resolution is long after composition has settled.</summary>
    private readonly Func<IAgentChildScopeRegistry?>? _childScopes;

    public AgentSubagentFunctions(
        TaskResourceProvider taskResources,
        PermissionOverrideRegistry? permissionOverrides = null,
        Func<IAgentChildScopeRegistry?>? childScopes = null,
        AgentRequestRegistry? requests = null,
        SubagentProfileRegistry? profiles = null)
    {
        _taskResources = taskResources ?? throw new ArgumentNullException(nameof(taskResources));
        _permissionOverrides = permissionOverrides;
        _childScopes = childScopes;
        _profiles = profiles;
        _waitCoordinator = new AgentTaskWaitCoordinator(requests ?? new AgentRequestRegistry());
        Functions =
        [
            CreateFunction(
                (Func<string, AIFunctionArguments, string?, string[]?, string?, bool?, int?, CancellationToken, ValueTask<JsonElement>>)SpawnAsync,
                "agent_spawn",
                "Spawns a subagent: a separate Agent run with its own context window that works on one " +
                "composed task and returns one report. The child inherits this session's model and may use " +
                "only the parent-registered tools named in 'tools' (omit for all parent tools). Optionally " +
                "select a declared 'profile' to apply its role instructions and narrower tool/budget rules. By default " +
                "the call waits for a report or a pending request. When requestsPending is true, call list_requests and answer_request. " +
                "Pass its continuation to task_wait. Set wait=false to return only the task handle."),
            CreateFunction(
                (Func<string, AIFunctionArguments, int?, string?, CancellationToken, ValueTask<JsonElement>>)WaitAsync,
                "task_wait",
                "Wait for a task report or a request addressed to this run. If woken, answer pending requests and resume with the returned continuation. " +
                "A timeout ends the wait while the task keeps running."),
            CreateFunction(
                (Func<string, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)CancelAsync,
                "task_cancel",
                "Cancels a task:// resource of the current session — a running subagent run or a timed-out " +
                "terminal one-shot — waits for it to settle, and returns its final snapshot. Idempotent on " +
                "already-terminal tasks. Only tasks of the current session can be cancelled.")
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    [Description("Spawns a subagent child run for one composed task.")]
    private async ValueTask<JsonElement> SpawnAsync(
        [Description("The composed task for the subagent. Include the available facts and file references. The child can request missing input.")]
        string input,
        AIFunctionArguments arguments,
        [Description("Task-specific system instructions added after the configured base prompt.")]
        string? instructions = null,
        [Description("Parent-registered tool names the subagent may use. Omit to allow all parent tools; an empty list means no tools.")]
        string[]? tools = null,
        [Description("Optional declared subagent profile name selecting role instructions and narrower limits.")]
        string? profile = null,
        [Description("Wait for the subagent to finish and return its report (default true). With false, return the task:// handle immediately.")]
        bool? wait = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default)
    {
        var context = AgentToolContext.GetRequired(arguments);
        var spawner = AgentSubagentContext.GetRequired(arguments);
        var resolvedProfile = ResolveProfile(profile);
        var deadline = _waitCoordinator.Deadline(context, "", timeoutMs, null);
        IAgentSubagentHandle handle;
        try
        {
            handle = await spawner.StartChildAsync(
                    new AgentSubagentSpec
                    {
                        Profile = string.IsNullOrWhiteSpace(profile) ? null : profile.Trim(),
                        Instructions = CombineInstructions(resolvedProfile?.Instructions, instructions),
                        Input = input,
                        Tools = tools,
                        AllowedTools = resolvedProfile?.Tools,
                        ExcludeTools = resolvedProfile?.ExcludeTools,
                        MaxTurnDuration = resolvedProfile?.MaxTurnDuration,
                        MaxDepth = resolvedProfile?.MaxDepth
                    },
                    cancellationToken,
                    onChildSessionCreated: childSessionId =>
                    {
                        _permissionOverrides?.RegisterChildScope(childSessionId, context.SessionId);
                        _childScopes?.Invoke()?.RegisterChildScope(childSessionId, context.SessionId);
                    })
                .ConfigureAwait(false);
        }
        catch (AgentSubagentBudgetExceededException exception)
        {
            throw new AgentToolException("agent_subagent_budget_exhausted", exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            throw new AgentToolException("agent_subagent_disabled", exception.Message);
        }
        catch (ArgumentException exception)
        {
            throw new AgentToolException("agent_spawn_invalid_arguments", exception.Message);
        }
        if (wait is false)
        {
            return Serialize(new SpawnedValue(
                handle.RunId.Value.ToString("N"),
                AgentTaskResourceSource.ComposeUri(context.SessionId, handle.RunId)));
        }

        var uri = AgentTaskResourceSource.ComposeUri(context.SessionId, handle.RunId);
        var waited = await _waitCoordinator.WaitAsync(context, uri, deadline,
            async token => ToValue(AgentTaskResourceSource.ToSnapshot(
                context.SessionId, handle.RunId, await handle.Completion.WaitAsync(token).ConfigureAwait(false))),
            cancellationToken).ConfigureAwait(false);
        AttachImages(context, waited.Terminal);
        return Serialize(waited);
    }

    private SubagentProfileDefinition? ResolveProfile(string? profile)
    {
        if (profile is null) return null;
        var name = profile.Trim();
        if (name.Length == 0)
            throw new AgentToolException(
                "agent_spawn_invalid_arguments", "A subagent profile name must not be blank.");
        return _profiles?.Resolve(name) ??
               throw new AgentToolException(
                   "agent_spawn_invalid_arguments",
                   $"No enabled subagent profile named '{name}' is available.");
    }

    private static string? CombineInstructions(string? profileInstructions, string? callerInstructions)
    {
        if (string.IsNullOrWhiteSpace(profileInstructions)) return callerInstructions;
        if (string.IsNullOrWhiteSpace(callerInstructions)) return profileInstructions;
        return profileInstructions.TrimEnd() + "\n\n" + callerInstructions.TrimStart();
    }

    [Description("Waits for a terminal task status or a pending schema request.")]
    private async ValueTask<JsonElement> WaitAsync(
        [Description("A task:// URI returned by agent_spawn or terminal_run.")] string uri,
        AIFunctionArguments arguments,
        [Description("Maximum wait in milliseconds for a new wait.")] int? timeoutMs = null,
        [Description("The continuation returned when the previous wait woke.")] string? continuation = null,
        CancellationToken cancellationToken = default)
    {
        var context = AgentToolContext.GetRequired(arguments);
        var deadline = _waitCoordinator.Deadline(context, uri, timeoutMs, continuation);
        try
        {
            var waited = await _waitCoordinator.WaitAsync(context, uri, deadline, WaitSourceAsync, cancellationToken)
                .ConfigureAwait(false);
            if (TryGetOwnedChild(uri, context, arguments) is not null) AttachImages(context, waited.Terminal);
            return Serialize(waited);
        }
        catch (ResourceException exception)
        {
            throw new AgentToolException(exception.Code, exception.Message);
        }
        catch (AgentSubagentNotFoundException)
        {
            throw new AgentToolException("resource_not_found", "The child task is no longer live.");
        }

        async Task<TaskValue> WaitSourceAsync(CancellationToken token)
        {
            if (TryGetOwnedChild(uri, context, arguments) is { } child)
            {
                var result = await child.Spawner.WaitChildAsync(child.RunId, Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return ToValue(AgentTaskResourceSource.ToSnapshot(context.SessionId, child.RunId, result));
            }

            return ToValue(await _taskResources.WaitTaskAsync(uri, Timeout.InfiniteTimeSpan, token).ConfigureAwait(false));
        }
    }

    private static (IAgentSubagentSpawner Spawner, AgentRunId RunId)? TryGetOwnedChild(
        string uri, AgentToolContext context, AIFunctionArguments arguments)
    {
        if (arguments.Context?.TryGetValue(typeof(IAgentSubagentSpawner), out var value) == true &&
            value is AgentSubagentHost.Spawner spawner && ResourceRegistry.TryParseUri(uri, out var address) &&
            address.Scheme == TaskResourceProvider.Scheme && address.Authority == AgentTaskResourceSource.AgentAuthority &&
            AgentTaskResourceSource.ParseTaskUri(address) is { } child && child.sessionId == context.SessionId &&
            spawner.OwnsChild(child.runId))
            return (spawner, child.runId);
        return null;
    }

    [Description("Cancels a task:// resource of the current session and returns its final snapshot.")]
    private async ValueTask<JsonElement> CancelAsync(
        [Description("A task://agent/... or task://terminal/... URI owned by the current session.")]
        string uri,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var context = AgentToolContext.GetRequired(arguments);
        try
        {
            if (TryGetOwnedChild(uri, context, arguments) is { } child)
            {
                var childResult = await child.Spawner.CancelChildAsync(child.RunId, cancellationToken).ConfigureAwait(false);
                return Serialize(ToValue(AgentTaskResourceSource.ToSnapshot(context.SessionId, child.RunId, childResult)));
            }

            var snapshot = await _taskResources
                .CancelTaskAsync(uri, context.SessionId, cancellationToken)
                .ConfigureAwait(false);
            return Serialize(ToValue(snapshot));
        }
        catch (ResourceException exception)
        {
            throw new AgentToolException(exception.Code, exception.Message);
        }
        catch (AgentSubagentNotFoundException)
        {
            throw new AgentToolException("resource_not_found", "The child task is no longer live.");
        }
    }

    private static TaskValue ToValue(TaskResourceSnapshot snapshot)
    {
        return new TaskValue(
            snapshot.Uri,
            snapshot.Kind,
            snapshot.Status,
            snapshot.Agent?.Report,
            snapshot.Agent?.ReportTruncated,
            snapshot.Agent?.Usage is { } usage
                ? new SubagentUsageValue(usage.InputTokens, usage.OutputTokens, usage.TotalTokens)
                : null,
            snapshot.Terminal is { } terminal
                ? new TerminalTaskValue(terminal.SessionId, terminal.State, terminal.ExitCode)
                : null,
            snapshot.Agent?.Images);
    }

    private static void AttachImages(AgentToolContext caller, TaskValue? terminal)
    {
        if (terminal?.Images is not { } images) return;
        foreach (var image in images) caller.AttachImage(image);
    }

    private static JsonElement Serialize(TaskWaitValue result) =>
        JsonSerializer.SerializeToElement(result, SubagentFunctionJsonContext.Default.TaskWaitValue);

    private static JsonElement Serialize(SpawnedValue value)
    {
        return JsonSerializer.SerializeToElement(value, SubagentFunctionJsonContext.Default.SpawnedValue);
    }

    private static JsonElement Serialize(TaskValue value)
    {
        return JsonSerializer.SerializeToElement(value, SubagentFunctionJsonContext.Default.TaskValue);
    }

    private static AIFunction CreateFunction(Delegate method, string name, string description)
    {
        return AIFunctionFactory.Create(
            method,
            BuiltInToolClassifications.Options(name, description, SerializerOptions));
    }
}

/// <summary>The handle returned by a non-waiting spawn: the child run identifier and its
/// task-plane address.</summary>
internal sealed record SpawnedValue(string RunId, string TaskUri);

/// <summary>The terminal snapshot returned by task_cancel or enclosed in a settled wait.</summary>
internal sealed record TaskValue(
    string Task,
    string Kind,
    string Status,
    string? Report,
    bool? ReportTruncated,
    SubagentUsageValue? Usage,
    TerminalTaskValue? Terminal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AgentObjectDescriptor>? Images = null);

/// <summary>Provider-reported token usage of one settled subagent run.</summary>
internal sealed record SubagentUsageValue(int? Input, int? Output, int? Total);

/// <summary>Terminal one-shot state in a task snapshot.</summary>
internal sealed record TerminalTaskValue(string SessionId, string State, int? ExitCode);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SpawnedValue))]
[JsonSerializable(typeof(TaskValue))]
[JsonSerializable(typeof(TaskWaitValue))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonElement?))]
internal sealed partial class SubagentFunctionJsonContext : JsonSerializerContext;
