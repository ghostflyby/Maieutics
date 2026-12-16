using System.Security.Cryptography;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Processes;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>
///     Presents tool-approval requests to the frontend and completes them through the shared
///     input endpoint (the same suspend/resume channel REPL stdin and MCP elicitation use).
///     The presenter is a second consumer of that channel, not a new protocol.
/// </summary>
/// <remarks>
///     Every path returns a terminal decision. There is no "hang forever": a run that ends, a
///     session with no live stream, a timeout, and a malformed answer all resolve to a denial
///     with a typed reason. Denying is the only safe default for an action the user did not
///     affirmatively approve.
/// </remarks>
internal sealed class FrontendToolApprovalPresenter : IAgentToolApprovalGate, IAgentChildScopeRegistry, IProcessExecutionApproval
{
    /// <summary>How long a pending approval waits before denying itself. The composition root
    /// supplies the configured value; this is the fallback for a host that supplies none.</summary>
    internal static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(120);

    private readonly IFrontendSessionFramePublisher _publisher;
    private readonly ILogger<FrontendToolApprovalPresenter> _logger;
    private readonly TimeSpan _waitTimeout;
    private readonly ToolApprovalWaitTimeout? _waitTimeoutSource;
    private readonly AgentToolApprovalMemory? _memory;
    private readonly Lock _gate = new();

    private readonly AgentRequestRegistry _requests;

    /// <summary>Child session → owning session, so a request raised inside a subagent run is
    /// presented on the parent's stream. A child session is created by the subagent host and
    /// never announces a stream of its own (only frontend-submitted turns do), so presenting
    /// on the child id would find nothing and deny with a false "no frontend" reason. Bounded
    /// by the same discipline as the permission registry's child scopes.</summary>
    private readonly Dictionary<AgentSessionId, AgentSessionId> _parents = [];

    private readonly Queue<AgentSessionId> _parentOrder = new();
    private const int MaximumParentScopes = 256;

    internal FrontendToolApprovalPresenter(
        IFrontendSessionFramePublisher publisher,
        ILogger<FrontendToolApprovalPresenter> logger,
        TimeSpan? waitTimeout = null, AgentRequestRegistry? requests = null,
        AgentToolApprovalMemory? memory = null, ToolApprovalWaitTimeout? waitTimeoutSource = null)
    {
        _publisher = publisher;
        _logger = logger;
        _waitTimeout = waitTimeout ?? DefaultWaitTimeout;
        _waitTimeoutSource = waitTimeoutSource;
        _requests = requests ?? new AgentRequestRegistry();
        _memory = memory;
    }

    /// <summary>The wait budget the next request uses: the hot-reloadable source when the host
    /// supplied one, otherwise the value fixed at construction.</summary>
    private TimeSpan WaitTimeout => _waitTimeoutSource?.Value ?? _waitTimeout;

    /// <summary>Registers a spawned child run's session under its owning session, so an
    /// approval the child raises is presented to the user watching the parent. Mirrors
    /// <c>PermissionOverrideRegistry.RegisterChildScope</c>: unknown parents are harmless
    /// (the request then denies, which is the safe direction).</summary>
    public void RegisterChildScope(AgentSessionId childSessionId, AgentSessionId parentSessionId)
    {
        lock (_gate)
        {
            if (!_parents.TryAdd(childSessionId, parentSessionId)) return;
            _parentOrder.Enqueue(childSessionId);
            while (_parentOrder.Count > MaximumParentScopes) _parents.Remove(_parentOrder.Dequeue());
        }
    }

    /// <summary>Releases one child registration when its run settles.</summary>
    public void ReleaseChildScope(AgentSessionId childSessionId)
    {
        lock (_gate)
        {
            _parents.Remove(childSessionId);
        }
    }

    /// <summary>The session whose stream presents this request: the parent for a child run,
    /// the session itself otherwise.</summary>
    private AgentSessionId PresentationSession(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            var resolved = sessionId;
            for (var hops = 0; hops < MaximumParentScopes && _parents.TryGetValue(resolved, out var parent); hops++)
                resolved = parent;
            return resolved;
        }
    }

    /// <summary>The request-id prefix that routes answers here. Distinct from the elicitation
    /// and REPL prefixes, so the input endpoint dispatches by identity rather than by guessing.</summary>
    internal const string RequestIdPrefix = "approve-";

    public ValueTask<AgentToolApprovalDecision> RequestApprovalAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.HumanApprovalAllowed
            ? RequestAsync(request.SessionId, request.RunId, request.ToolName, request.Reason, BuildPrompt(request),
                request.Arguments, allowAlways: request.Scope is not null && !request.Escalated, cancellationToken)
            : ValueTask.FromResult(AgentToolApprovalDecision.Deny("This run has no human approval route."));
    }

    public ValueTask<AgentToolApprovalDecision> RequestAsync(
        ProcessExecutionApprovalRequest request, CancellationToken cancellationToken)
    {
        if (!request.HumanApprovalAllowed)
            return ValueTask.FromResult(AgentToolApprovalDecision.Deny("This run has no human approval route."));

        var scope = request.Rememberable ? CommandScope(request) : null;
        if (scope is not null && _memory is { } memory &&
            memory.IsAllowed(request.SessionId, request.Tool, classification: null, scope))
        {
            return ValueTask.FromResult(AgentToolApprovalDecision.Allow(
                "This session approved this command in this directory."));
        }

        return RequestAsync(request.SessionId, request.RunId, request.Tool, request.Reason,
            request.Interactive
                ? "Allow this interactive terminal to run outside the sandbox and accept further input?"
                : "Allow this command to run outside the process sandbox?",
            request.Command, allowAlways: scope is not null && _memory is not null, cancellationToken, scope, process: true);
    }

    private async ValueTask<AgentToolApprovalDecision> RequestAsync(
        AgentSessionId sessionId,
        AgentRunId? requester,
        string tool,
        string reason,
        string prompt,
        JsonElement arguments,
        bool allowAlways,
        CancellationToken cancellationToken,
        AgentToolApprovalScope? scope = null, bool process = false)
    {
        var recipient = PresentationSession(sessionId);
        var input = new AgentSchemaRequest(RequestIdPrefix + Guid.NewGuid().ToString("N"), prompt,
            BuildApprovalSchema(arguments, process), null, Kind: process ? "processApproval" : "toolApproval",
            Tool: tool, Reason: reason, AllowAlways: allowAlways ? null : false);
        try
        {
            var presented = false;
            var answer = await _requests.RequestHumanAsync(recipient, requester, input, WaitTimeout, cancellationToken,
                _ =>
                {
                    presented = _publisher.TryPublishPresentation(recipient, "input.request", JsonSerializer.SerializeToElement(
                        FrontendInputProjection.Request(input with { Scoped = false }),
                        FrontendJsonContext.Default.FrontendInputRequest));
                    return ValueTask.FromResult(new HumanPresentation(presented));
                }).ConfigureAwait(false);
            if (answer.Outcome == "cancel" && answer.RawValue is null)
                return AgentToolApprovalDecision.Deny(presented
                    ? "The approval request timed out or was cancelled."
                    : "No frontend answered the approval request.");
            var decision = MapDecision(answer.Outcome, answer.RawValue ?? "", allowAlways);
            if (decision is { Approved: true, AlwaysAllow: true } && allowAlways && scope is not null)
            {
                if (_memory is not { } memory)
                    return AgentToolApprovalDecision.Deny(ProcessExecution.SingleUseApprovalReason);
                memory.AllowAlways(sessionId, tool, classification: null, scope);
            }

            return decision;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return AgentToolApprovalDecision.Deny("The run ended before the call was approved.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Approval presentation failed ({FailureType}).", exception.GetType().Name);
            return AgentToolApprovalDecision.Deny("The approval request could not be presented to the frontend.");
        }
    }

    internal bool TryCompleteInput(string requestId, string? action, string value) =>
        OwnsRequestId(requestId) && _requests.AnswerLegacy(requestId, action, value);

    internal static bool OwnsRequestId(string requestId) =>
        requestId.StartsWith(RequestIdPrefix, StringComparison.Ordinal);

    internal bool IsPending(string requestId) => _requests.IsPendingLegacy(requestId);

    private static AgentToolApprovalDecision MapDecision(string? action, string value, bool allowAlways)
    {
        var normalized = action?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "accept" or "allow" or "approve" => new AgentToolApprovalDecision(
                true,
                "Approved by the user.",
                AlwaysAllow: false),
            "always" or "always-allow" when allowAlways => new AgentToolApprovalDecision(
                true,
                "Approved by the user for the rest of this session.",
                AlwaysAllow: true),
            "always" or "always-allow" => AgentToolApprovalDecision.Deny(ProcessExecution.SingleUseApprovalReason),
            "decline" or "deny" or "reject" => AgentToolApprovalDecision.Deny(
                string.IsNullOrWhiteSpace(value) ? "Denied by the user." : value),
            "cancel" => AgentToolApprovalDecision.Deny("The approval request was cancelled."),
            // An unknown or empty action is a client bug; denying is the safe reading.
            _ => AgentToolApprovalDecision.Deny("The approval answer carried no decision."),
        };
    }

    private static AgentToolApprovalScope? CommandScope(ProcessExecutionApprovalRequest request)
    {
        var command = request.Command;
        if (command.ValueKind != JsonValueKind.Object || command.GetRawText().Length > 2048 ||
            !command.TryGetProperty("workingDirectory", out var cwd) || cwd.ValueKind != JsonValueKind.String ||
            cwd.GetString() is not { Length: > 0 } directory || !Path.IsPathFullyQualified(directory) ||
            !command.TryGetProperty("argv", out var argv) || argv.ValueKind != JsonValueKind.Array ||
            argv.GetArrayLength() == 0 || argv.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
            argv[0].GetString() is not { Length: > 0 } executable || !Path.IsPathFullyQualified(executable))
            return null;

        // Keep raw arguments out of the session management surface while preserving argument boundaries.
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(directory);
            writer.WriteBooleanValue(request.Interactive);
            argv.WriteTo(writer);
            writer.WriteEndArray();
        }
        return new AgentToolApprovalScope("exactCommand",
            $"{Path.GetFileName(executable)} {Convert.ToHexString(SHA256.HashData(bytes.ToArray()))}");
    }

    private static string BuildPrompt(AgentToolApprovalRequest request)
    {
        var title = request.Classification is { Destructive: true }
            ? $"Allow '{request.ToolName}' to run? It may destroy data."
            : $"Allow '{request.ToolName}' to run?";
        var target = request.Scope is { } scope ? $"\n\nApproved target: {scope.Value}" : string.Empty;
        return $"{title}\n\n{request.Reason}{target}";
    }

    /// <summary>A minimal form the existing frontend can render: the tool's arguments as
    /// read-only context. The decision itself rides the answer's action, not a field.</summary>
    private static JsonElement BuildApprovalSchema(JsonElement context, bool process)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteString("x-maieutics-approval", process ? "process" : "tool");
            writer.WriteStartObject("properties");
            writer.WriteEndObject();

            // Arguments ride the schema's description rather than as editable fields: the user
            // approves the call the model made, and editing it here would create a second,
            // unreviewed argument source.
            var arguments = context.ValueKind == JsonValueKind.Object
                ? context.GetRawText()
                : "{}";
            if (arguments.Length <= 2048) writer.WriteString("description", arguments);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

}
