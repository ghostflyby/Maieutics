using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Permissions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Control;

/// <summary>Startup-fixed subagent limits bound from configuration.</summary>
internal sealed class AgentSubagentSettings(
    IConfiguration configuration,
    SubagentEventBuffer eventBuffer)
{
    internal AgentSubagentOptions? Options { get; } = Create(configuration, eventBuffer);

    internal static AgentSubagentOptions? Create(
        IConfiguration? configuration,
        SubagentEventBuffer eventBuffer)
    {
        var rawDepth = configuration?["Maieutics:Agent:Subagents:MaxDepth"];
        var maxDepth = 1;
        if (rawDepth is not null && (!int.TryParse(rawDepth, out maxDepth) || maxDepth < 0))
            return null;
        if (maxDepth <= 0)
            return null;

        var rawMaxChildren = configuration?["Maieutics:Agent:Subagents:MaxChildrenPerTurn"];
        var maxChildren = int.TryParse(rawMaxChildren, out var parsed) ? parsed : 4;
        return new AgentSubagentOptions
        {
            MaxDepth = maxDepth,
            MaxChildrenPerTurn = Math.Max(1, maxChildren),
            EventSink = eventBuffer
        };
    }
}

/// <summary>The model-orchestration surface's kernel-side dependencies (ADR 0031): the live
/// session registry, the Deno-process-to-owner-session resolver, the session-level subagent
/// configuration and tool set for detached spawns, and the permission registry that scopes
/// spawned children under their owning session.</summary>
internal sealed class ModelOrchestrationSurface
{
    public ModelOrchestrationSurface(
        MaieuticsAgentSessionManager agentSessions,
        DenoReplRegistry replRegistry,
        AgentSubagentSettings subagentSettings,
        SubagentEventBuffer eventBuffer,
        IReadOnlyList<AIFunction> tools,
        TaskResourceProvider taskResources,
        PermissionOverrideRegistry permissions,
        SubagentProfileRegistry profiles)
        : this(
            agentSessions,
            replRegistry.TryGetOwnerSessionId,
            new AgentSessionOptions
            {
                Subagents = subagentSettings.Options ??
                            new AgentSubagentOptions
                            {
                                MaxDepth = 1,
                                EventSink = eventBuffer
                            }
            },
            tools,
            taskResources,
            permissions,
            profiles)
    {
    }

    internal ModelOrchestrationSurface(
        MaieuticsAgentSessionManager agentSessions,
        Func<string, AgentSessionId?> resolveOwnerSession,
        AgentSessionOptions? baseSessionOptions,
        IReadOnlyList<AIFunction> tools,
        TaskResourceProvider taskResources,
        PermissionOverrideRegistry? permissions = null,
        SubagentProfileRegistry? profiles = null)
    {
        AgentSessions = agentSessions;
        ResolveOwnerSession = resolveOwnerSession;
        BaseSessionOptions = baseSessionOptions;
        Tools = tools;
        TaskResources = taskResources;
        Permissions = permissions;
        Profiles = profiles;
    }

    internal MaieuticsAgentSessionManager AgentSessions { get; }

    internal Func<string, AgentSessionId?> ResolveOwnerSession { get; }

    internal AgentSessionOptions? BaseSessionOptions { get; }

    internal IReadOnlyList<AIFunction> Tools { get; }

    internal TaskResourceProvider TaskResources { get; }

    internal PermissionOverrideRegistry? Permissions { get; }

    internal SubagentProfileRegistry? Profiles { get; }
}

internal sealed partial class ReplControlHost
{
    private async Task HandleSubagentSpawnAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        if (context.Request.ContentLength is > ReplControlLimits.MaximumInboundMessageBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        SubagentSpawnRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                ReplControlJsonContext.Default.SubagentSpawnRequest,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (request is null ||
            request.Version != EnvelopeVersion ||
            string.IsNullOrWhiteSpace(request.Input))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (_orchestration is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var ownerSessionId = ResolveOwnerSessionOrRespond(context, request.SessionId);
        if (ownerSessionId is null) return;
        if (ResolveAgentSession(context, ownerSessionId.Value) is not { } session) return;

        var baseSessionOptions = _orchestration.BaseSessionOptions;
        if (baseSessionOptions?.Subagents is null)
        {
            // The composition root disabled subagent spawning: the orchestration surface
            // honors the same deny-by-default knob as the model's own agent_spawn tool.
            await WriteSubagentErrorAsync(
                    context, StatusCodes.Status409Conflict, "agent_subagent_disabled",
                    "Subagent spawning is not enabled for this host.", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        SubagentProfileDefinition? profile = null;
        string? selectedProfileName = null;
        if (request.Profile is { } requestedProfile)
        {
            var profileName = requestedProfile.Trim();
            selectedProfileName = profileName;
            profile = profileName.Length == 0
                ? null
                : _orchestration.Profiles?.Resolve(profileName);
            if (profileName.Length == 0 || profile is null)
            {
                await WriteSubagentErrorAsync(
                        context,
                        StatusCodes.Status400BadRequest,
                        "agent_spawn_invalid_arguments",
                        $"No enabled subagent profile named '{requestedProfile}' is available.",
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        var spec = new AgentSubagentSpec
        {
            Profile = selectedProfileName,
            Instructions = CombineProfileInstructions(profile?.Instructions, request.Instructions),
            Input = request.Input,
            Tools = request.Tools,
            AllowedTools = profile?.Tools,
            ExcludeTools = profile?.ExcludeTools,
            MaxTurnDuration = profile?.MaxTurnDuration,
            MaxDepth = profile?.MaxDepth
        };
        IAgentSubagentHandle handle;
        try
        {
            // Run-first: while the owning session's run is executing (the model orchestrating
            // from a REPL cell), the child is a run-owned child with the full ADR 0030
            // semantics; otherwise it falls back to a detached, session-scoped child. The
            // child's permission scope registers between session creation and StartTurnAsync
            // (the onChildSessionCreated callback), so a session-scoped deny applies from the
            // child's first instruction — not after the run already started.
            var onChildSessionCreated = (AgentSessionId childSessionId) =>
                _orchestration.Permissions?.RegisterChildScope(childSessionId, ownerSessionId.Value);
            var spawner = session.TryCreateActiveRunSpawner();
            handle = spawner is not null
                ? await spawner.StartChildAsync(
                    spec, cancellationToken, onChildSessionCreated).ConfigureAwait(false)
                : await session.SubagentHost.StartDetachedChildAsync(
                        spec,
                        baseSessionOptions,
                        _orchestration.Tools,
                        cancellationToken,
                        onChildSessionCreated)
                    .ConfigureAwait(false);
        }
        catch (AgentSubagentBudgetExceededException exception)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status409Conflict, "agent_subagent_budget_exhausted",
                exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (ArgumentException exception)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status400BadRequest, "agent_spawn_invalid_arguments",
                exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (InvalidOperationException exception)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status409Conflict, "agent_subagent_disabled",
                exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(context, new SubagentSpawnedPayload(
            handle.SessionId.Value.ToString("N"),
            handle.RunId.Value.ToString("N"),
            AgentTaskResourceSource.ComposeUri(ownerSessionId.Value, handle.RunId),
            "working"), cancellationToken).ConfigureAwait(false);
    }

    private static string? CombineProfileInstructions(string? profileInstructions, string? callerInstructions)
    {
        if (string.IsNullOrWhiteSpace(profileInstructions)) return callerInstructions;
        if (string.IsNullOrWhiteSpace(callerInstructions)) return profileInstructions;
        return profileInstructions.TrimEnd() + "\n\n" + callerInstructions.TrimStart();
    }

    private async Task HandleSubagentWaitAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        if (_orchestration is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var runIdText = context.Request.RouteValues["runId"]?.ToString();
        if (!Guid.TryParseExact(runIdText, "N", out var runIdValue))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var ownerSessionId = ResolveOwnerSessionOrRespond(context, context.Request.Query["session"].ToString());
        if (ownerSessionId is null) return;
        if (ResolveAgentSession(context, ownerSessionId.Value) is not { } session) return;

        var timeout = ReadBoundedTimeout(context) ?? TimeSpan.FromSeconds(60);
        try
        {
            var result = await session.SubagentHost
                .WaitChildByIdAsync(new AgentRunId(runIdValue), timeout, cancellationToken)
                .ConfigureAwait(false);
            await WriteSubagentResultAsync(context, result, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AgentSubagentNotFoundException exception)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status404NotFound, "resource_not_found",
                exception.Message, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentSubagentWaitTimeoutException)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status408RequestTimeout, "task_wait_timeout",
                $"The subagent run '{runIdText}' did not reach a terminal state within {timeout}.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleSubagentCancelAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        if (_orchestration is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var runIdText = context.Request.RouteValues["runId"]?.ToString();
        if (!Guid.TryParseExact(runIdText, "N", out var runIdValue))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var ownerSessionId = ResolveOwnerSessionOrRespond(context, context.Request.Query["session"].ToString());
        if (ownerSessionId is null) return;
        if (ResolveAgentSession(context, ownerSessionId.Value) is not { } session) return;

        try
        {
            var result = await session.SubagentHost
                .CancelChildByIdAsync(new AgentRunId(runIdValue), cancellationToken)
                .ConfigureAwait(false);
            await WriteSubagentResultAsync(context, result, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AgentSubagentNotFoundException exception)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status404NotFound, "resource_not_found",
                exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits on any task:// URI (bounded): the general task-plane addressing form
    /// (ADR 0031). Waiting keeps read-plane visibility — no session attribution, no
    /// ownership check; attribution is the transport-level peer identity.</summary>
    private async Task HandleTaskWaitAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        if (_orchestration is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var uri = context.Request.Query["uri"].ToString();
        // task://{authority}/...: the authority varies per kind, so validate the scheme.
        if (!ResourceRegistry.TryParseUri(uri, out var parsed) ||
            !string.Equals(parsed.Scheme, "task", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var timeout = ReadBoundedTimeout(context) ?? TimeSpan.FromSeconds(60);
        try
        {
            var snapshot = await _orchestration.TaskResources
                .WaitTaskAsync(uri, timeout, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(context, snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteSubagentErrorAsync(
                context, StatusCodes.Status408RequestTimeout, "task_wait_timeout",
                $"The task '{uri}' did not reach a terminal state within {timeout}.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceException exception)
        {
            await WriteSubagentErrorAsync(
                context, exception.Code switch
                {
                    "resource_not_found" => StatusCodes.Status404NotFound,
                    "resource_invalid_uri" => StatusCodes.Status400BadRequest,
                    "task_wait_timeout" => StatusCodes.Status408RequestTimeout,
                    _ => StatusCodes.Status502BadGateway
                }, exception.Code, exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Cancels any task:// URI owned by the calling session: the request's presented
    /// session resolves to the owning Agent session, which the task plane requires for
    /// cancellation (denials win; other sessions' tasks are not cancellable).</summary>
    private async Task HandleTaskCancelAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        if (_orchestration is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        TaskCancelRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                ReplControlJsonContext.Default.TaskCancelRequest,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (body is not { } cancelRequest || string.IsNullOrWhiteSpace(cancelRequest.Uri) ||
            !ResourceRegistry.TryParseUri(cancelRequest.Uri, out var parsed) ||
            !string.Equals(parsed.Scheme, "task", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var ownerSessionId = ResolveOwnerSessionOrRespond(context, cancelRequest.SessionId);
        if (ownerSessionId is null) return;

        try
        {
            var snapshot = await _orchestration.TaskResources
                .CancelTaskAsync(cancelRequest.Uri, ownerSessionId.Value, cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceException exception)
        {
            await WriteSubagentErrorAsync(
                context, exception.Code switch
                {
                    "resource_not_found" => StatusCodes.Status404NotFound,
                    "task_forbidden" => StatusCodes.Status403Forbidden,
                    _ => StatusCodes.Status502BadGateway
                }, exception.Code, exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    private AgentSessionId? ResolveOwnerSessionOrRespond(HttpContext context, string? presentedSessionId)
    {
        var replSessionId = ResolveRequestSessionId(context, presentedSessionId);
        if (replSessionId is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return null;
        }

        var owner = _orchestration!.ResolveOwnerSession(replSessionId);
        if (owner is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }

        return owner;
    }

    private AgentSession? ResolveAgentSession(HttpContext context, AgentSessionId ownerSessionId)
    {
        AgentSession? session;
        try
        {
            session = _orchestration!.AgentSessions.RuntimeSession(ownerSessionId);
        }
        catch (AgentSessionNotFoundException)
        {
            session = null;
        }

        if (session is null)
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        return session;
    }

    private static TimeSpan? ReadBoundedTimeout(HttpContext context)
    {
        var raw = context.Request.Query["timeoutMs"].ToString();
        if (!int.TryParse(raw, out var milliseconds) || milliseconds <= 0) return null;
        if (milliseconds > ReplControlLimits.MaximumTaskWaitMs) return null;
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private async Task WriteSubagentResultAsync(
        HttpContext context,
        AgentSubagentResult result,
        CancellationToken cancellationToken)
    {
        var status = result.Status switch
        {
            AgentSubagentStatus.Completed => "complete",
            AgentSubagentStatus.Failed => "fail",
            _ => "cancel"
        };
        await WriteJsonAsync(context, new SubagentResultPayload(
            result.SessionId.Value.ToString("N"),
            result.RunId.Value.ToString("N"),
            status,
            result.Report,
            result.Truncated,
            result.Usage is null
                ? null
                : new SubagentUsagePayload(
                    (int?)result.Usage.InputTokenCount,
                    (int?)result.Usage.OutputTokenCount,
                    (int?)result.Usage.TotalTokenCount)), cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteJsonAsync(HttpContext context, TaskResourceSnapshot value, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            value,
            TaskResourceJsonContext.Default.TaskResourceSnapshot,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteSubagentErrorAsync(
        HttpContext context,
        int statusCode,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        await WriteResourceErrorAsync(context, statusCode, code, message, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task WriteJsonAsync(HttpContext context, SubagentSpawnedPayload value, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            value,
            ReplControlJsonContext.Default.SubagentSpawnedPayload,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteJsonAsync(HttpContext context, SubagentResultPayload value, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            value,
            ReplControlJsonContext.Default.SubagentResultPayload,
            cancellationToken).ConfigureAwait(false);
    }
}
