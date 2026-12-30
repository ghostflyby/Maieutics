using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Maieutics.Processes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Maieutics.Control;

/// <summary>Startup-fixed process sandbox mode for script-tool composition.</summary>
internal sealed record ScriptToolSandboxOptions(ProcessSandboxMode Mode);

/// <summary>Composes the script-accessible tool catalog from kernel tool families.</summary>
internal sealed class ScriptToolCatalog(
    WorkspaceFunctions workspaceFunctions,
    WorkspaceEditFunctions workspaceEditFunctions,
    ResourceFunctions resourceFunctions,
    TerminalFunctions terminalFunctions,
    IdeFunctions ideFunctions,
    IdeDebugTools ideDebugTools,
    WorkspaceBridgeFunctions workspaceBridgeFunctions,
    ProcessSpawnFunctions processSpawnFunctions,
    ScriptToolSandboxOptions sandboxOptions)
{
    internal IReadOnlyList<AIFunction> Tools { get; } =
    [
        .. workspaceFunctions.Functions,
        .. workspaceEditFunctions.Functions,
        .. resourceFunctions.Functions,
        .. terminalFunctions.Functions,
        .. ideFunctions.Functions,
        .. ideDebugTools.Functions,
        .. workspaceBridgeFunctions.Functions,
        .. (sandboxOptions.Mode == ProcessSandboxMode.Off
            ? []
            : processSpawnFunctions.Functions)
    ];
}

/// <summary>
///     Invokes script tools on behalf of REPL control calls, plugin capability callbacks, and
///     plugin form submissions, applying plugin pre/post hooks and correlation-id cancellation.
/// </summary>
internal sealed class ReplScriptToolExecutor : IPluginToolExecutor
{
    private readonly IReadOnlyList<AIFunction> _scriptTools;
    private readonly ILogger _logger;
    private readonly PluginHostManager? _pluginHosts;
    private readonly ReplOperationRegistry _operations = new();

    public ReplScriptToolExecutor(
        ScriptToolCatalog catalog,
        ILogger<ReplScriptToolExecutor> logger,
        PluginHostManager pluginHosts)
        : this(catalog.Tools, logger, pluginHosts)
    {
    }

    internal ReplScriptToolExecutor(
        IReadOnlyList<AIFunction> scriptTools,
        ILogger logger,
        PluginHostManager? pluginHosts = null)
    {
        _scriptTools = scriptTools ?? throw new ArgumentNullException(nameof(scriptTools));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pluginHosts = pluginHosts;
    }

    internal bool TryCancel(string correlationId) => _operations.TryCancel(correlationId);

    internal IReadOnlyList<ScriptToolSchemaPayload> ListTools() =>
        _scriptTools
            .Select(static function => new ScriptToolSchemaPayload(
                function.Name,
                function.Description,
                function.JsonSchema.Clone()))
            .ToArray();

    /// <summary>Nested capability callbacks skip hooks to prevent recursion.</summary>
    public Task<JsonElement> InvokeCapabilityToolAsync(
        string tool,
        JsonElement arguments,
        CancellationToken cancellationToken) =>
        InvokeToolAsync(tool, arguments, null, null, cancellationToken, capabilityCallback: true);

    /// <summary>User submissions run the script tool policy and audit chain in the owning session.</summary>
    public Task<JsonElement> InvokeFormToolAsync(
        string tool,
        JsonElement arguments,
        string sessionId,
        CancellationToken cancellationToken) =>
        InvokeToolAsync(
            tool,
            arguments,
            Guid.NewGuid().ToString("N"),
            null,
            cancellationToken,
            sessionId,
            AgentSessionId.TryParse(sessionId, out var owner) ? owner : null);

    internal async Task<JsonElement> InvokeToolAsync(
        string tool,
        JsonElement requestArguments,
        string? correlationId,
        Func<ToolProgressPayload, CancellationToken, ValueTask>? progressSink,
        CancellationToken cancellationToken,
        string? sessionId = null,
        AgentSessionId? processOwner = null,
        bool capabilityCallback = false)
    {
        var function = _scriptTools.FirstOrDefault(candidate => candidate.Name == tool);
        if (function is null)
            return ToolJson.CreateFailureEnvelope(
                "tool_not_found",
                $"Tool '{tool}' is not available to scripts.");

        var argumentValues = requestArguments.EnumerateObject().ToDictionary(
            static property => property.Name,
            static property => (object?)property.Value.Clone());

        using var operation = new CancellationTokenSource();
        using var invoke = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.Token);
        var invokeToken = cancellationToken;
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            if (!_operations.TryRegister(correlationId, operation))
                return ToolJson.CreateFailureEnvelope(
                    "duplicate_correlation",
                    "The correlationId is already in use.");

            invokeToken = invoke.Token;
        }

        JsonElement envelope;
        try
        {
            if (!capabilityCallback)
            {
                argumentValues = await RunPreHooksAsync(tool, argumentValues, correlationId, invokeToken)
                    .ConfigureAwait(false);
            }

            var arguments = new AIFunctionArguments(argumentValues);
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                arguments.Context ??= new Dictionary<object, object?>();
                arguments.Context[typeof(ScriptInvocationContext)] = new ScriptInvocationContext(sessionId);
            }

            if (processOwner is { } owner)
            {
                arguments.Context ??= new Dictionary<object, object?>();
                arguments.Context[typeof(AgentSessionId)] = owner;
            }

            if (progressSink is not null && !string.IsNullOrWhiteSpace(correlationId))
            {
                arguments.Context ??= new Dictionary<object, object?>();
                arguments.Context[typeof(ReplToolProgress)] = new ReplToolProgress(progressSink);
            }

            var result = await function.InvokeAsync(arguments, invokeToken).ConfigureAwait(false);
            envelope = result switch
            {
                null => ToolJson.CreateSuccessEnvelope(null),
                JsonElement element => ToolJson.CreateSuccessEnvelope(element),
                _ => ToolJson.CreateFailureEnvelope(
                    "tool_invalid_result",
                    "Script tools must return a structured JSON value.")
            };
        }
        catch (OperationCanceledException) when (!string.IsNullOrWhiteSpace(correlationId) &&
                                                 operation.IsCancellationRequested)
        {
            envelope = ToolJson.CreateCancelledEnvelope();
        }
        catch (AgentToolException exception)
        {
            envelope = ToolJson.CreateFailureEnvelope(exception.Code, exception.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Script tool '{Tool}' failed.", LogText.Escape(tool));
            envelope = ToolJson.CreateFailureEnvelope("tool_failed", exception.Message);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(correlationId)) _operations.Remove(correlationId);
        }

        if (!capabilityCallback)
        {
            await RunPostHooksAsync(
                tool, argumentValues, correlationId, envelope,
                sessionId, cancellationToken).ConfigureAwait(false);
        }

        return envelope;
    }

    private async Task<Dictionary<string, object?>> RunPreHooksAsync(
        string tool,
        Dictionary<string, object?> arguments,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        if (_pluginHosts is not { } hosts) return arguments;

        var registrations = hosts.GetRegistrations(ReplExtensionPointName.ToolPreInvoke);
        var current = arguments;
        foreach (var registration in registrations)
        {
            var context = new ToolHookContextPayload(tool, SerializeArguments(current), correlationId ?? string.Empty);
            var outcome = await hosts
                .InvokeExtensionPointAsync(
                    registration.PluginId,
                    registration.ExportName,
                    ReplExtensionPointName.ToolPreInvoke,
                    JsonSerializer.SerializeToElement(context, ReplControlJsonContext.Default.ToolHookContextPayload),
                    cancellationToken)
                .ConfigureAwait(false);
            if (outcome.IsError)
                throw new AgentToolException(
                    "tool_hook_failed",
                    $"A pre-invoke hook failed: {outcome.Message}");

            var (action, replaced, code, message) = ParseHookDecision(outcome.Value);
            switch (action)
            {
                case "reject":
                    throw new AgentToolException(code, message);
                case "replace":
                    if (replaced is { } replacement) current = DeserializeArguments(replacement);
                    break;
                case "continue":
                    break;
                default:
                    throw new AgentToolException(
                        "tool_hook_invalid",
                        $"A pre-invoke hook returned an unknown decision '{action}'.");
            }
        }

        return current;
    }

    private async Task RunPostHooksAsync(
        string tool,
        Dictionary<string, object?> arguments,
        string? correlationId,
        JsonElement envelope,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        if (_pluginHosts is not { } hosts) return;

        var registrations = hosts.GetRegistrations(ReplExtensionPointName.ToolPostInvoke);
        if (registrations.Count == 0) return;

        var status = ResolvePostStatus(envelope);
        var result = ResolvePostResult(envelope);
        foreach (var registration in registrations)
            try
            {
                var deliversContent = hosts.DeliversContent(registration.PluginId);
                var context = new ToolPostHookContextPayload(
                    tool,
                    SerializeArguments(arguments),
                    correlationId ?? string.Empty,
                    status,
                    deliversContent ? result : null,
                    Origin: "tool",
                    SessionId: sessionId);
                _ = await hosts
                    .InvokeExtensionPointAsync(
                        registration.PluginId,
                        registration.ExportName,
                        ReplExtensionPointName.ToolPostInvoke,
                        JsonSerializer.SerializeToElement(
                            context,
                            ReplControlJsonContext.Default.ToolPostHookContextPayload),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "A post-invoke hook failed for tool '{Tool}'.", LogText.Escape(tool));
            }
    }

    private static (string Action, JsonElement? Arguments, string Code, string Message) ParseHookDecision(
        JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } decision ||
            !decision.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String ||
            action.GetString() is not { } actionValue)
            return ("invalid", null, "tool_hook_invalid", "A hook returned a non-object decision.");

        JsonElement? arguments = null;
        if (decision.TryGetProperty("arguments", out var replaced) && replaced.ValueKind == JsonValueKind.Object)
            arguments = replaced;

        var code = "tool_hook_rejected";
        var message = "A hook rejected the tool call.";
        if (!decision.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            return (actionValue, arguments, code, message);
        if (error.TryGetProperty("code", out var codeValue) &&
            codeValue.ValueKind == JsonValueKind.String &&
            codeValue.GetString() is { } s)
            code = s;

        if (error.TryGetProperty("message", out var messageValue) &&
            messageValue.ValueKind == JsonValueKind.String &&
            messageValue.GetString() is { } mes)
            message = mes;

        return (actionValue, arguments, code, message);
    }

    private static JsonElement SerializeArguments(IReadOnlyDictionary<string, object?> arguments)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in arguments)
            if (pair.Value is JsonElement element)
                copy[pair.Key] = element.Clone();

        return JsonSerializer.SerializeToElement(copy, ReplControlJsonContext.Default.DictionaryStringJsonElement);
    }

    private static Dictionary<string, object?> DeserializeArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return new Dictionary<string, object?>(StringComparer.Ordinal);

        return arguments.EnumerateObject().ToDictionary(
            static property => property.Name,
            static property => (object?)property.Value.Clone());
    }

    private static string ResolvePostStatus(JsonElement envelope)
    {
        if (!envelope.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
            return "error";

        return status.GetString() switch
        {
            "ok" => "ok",
            "cancelled" => "cancelled",
            _ => "error"
        };
    }

    private static JsonElement? ResolvePostResult(JsonElement envelope)
    {
        if (!envelope.TryGetProperty("value", out var value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        return value.Clone();
    }
}
