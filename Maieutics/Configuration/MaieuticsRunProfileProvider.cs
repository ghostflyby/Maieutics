using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Plugins;
using Maieutics.Providers;
using Maieutics.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Maieutics.Configuration;

/// <summary>
///     Assembles immutable <see cref="AgentRunProfile" /> leases from the model catalog,
///     built-in and capability-gated tool families, dynamic MCP leases, plugin tools,
///     plugin lifecycle hooks, and the configured tool approval gate.
/// </summary>
internal sealed class MaieuticsRunProfileProvider(
    MaieuticsModelCatalog modelCatalog,
    PluginHostManager pluginHosts,
    IReadOnlyList<AIFunction> builtInTools,
    TerminalFunctions terminalFunctions,
    IEnumerable<IAgentRuntimeStateSource> runtimeStateSources,
    WebFetchFunctions webFetchFunctions,
    ILogger<MaieuticsRunProfileProvider> logger,
    IdeToolFamily ideTools,
    IAgentToolApprovalGate toolApprovalGate,
    AgentToolApprovalMemory toolApprovalMemory) : IMaieuticsRunProfileProvider
{
    internal async Task<IAgentRunProfileLease> AcquireTitleAsync(string? profileId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var model = (profileId is null ? null : modelCatalog.AcquireModelProfile(profileId)) ?? modelCatalog.AcquireModel();
        try
        {
            return new TitleLease(model, new AgentRunProfile(model.ChatClient,
                new AgentSessionOptions { SystemPrompt = model.Options.SystemPrompt },
                model.Identity, model.Capabilities, contextWindow: model.ContextWindow));
        }
        catch
        {
            await model.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class TitleLease(MaieuticsModelCatalog.ModelClientLease model, AgentRunProfile profile)
        : IAgentRunProfileLease
    {
        public AgentRunProfile Profile => profile;
        public ValueTask DisposeAsync() => model.DisposeAsync();
    }

    private const string TerminalShellCapability = "Shell";

    public Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default) =>
        AcquireAsync(workspaceRoot: null, cancellationToken);

    public async Task<IAgentRunProfileLease> AcquireAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MaieuticsModelCatalog.ModelClientLease? modelLease = null;
        try
        {
            modelLease = modelCatalog.AcquireModel();
            return await FinishAcquisitionAsync(modelLease, workspaceRoot, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackAsync(modelLease).ConfigureAwait(false);
            throw;
        }
    }

    public Task<IAgentRunProfileLease?> AcquireProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default) =>
        AcquireProfileAsync(profileId, workspaceRoot: null, cancellationToken);

    public async Task<IAgentRunProfileLease?> AcquireProfileAsync(
        string profileId,
        string? workspaceRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        MaieuticsModelCatalog.ModelClientLease? modelLease = null;
        try
        {
            modelLease = modelCatalog.AcquireModelProfile(profileId);
            if (modelLease is null) return null;
            return await FinishAcquisitionAsync(modelLease, workspaceRoot, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackAsync(modelLease).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IAgentRunProfileLease> FinishAcquisitionAsync(
        MaieuticsModelCatalog.ModelClientLease modelLease,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scopedPlugins = pluginHosts.ForWorkspace(workspaceRoot);
        var mcpLeases = new List<McpServerGeneration.McpServerLease>();
        try
        {
            await scopedPlugins.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            var dynamicLeases = await scopedPlugins
                .AcquireDynamicMcpLeasesAsync(cancellationToken)
                .ConfigureAwait(false);
            mcpLeases.AddRange(dynamicLeases);
        }
        catch
        {
            await RollbackAsync(modelLease, mcpLeases).ConfigureAwait(false);
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var tools = new List<AIFunction>(builtInTools.Count);
        tools.AddRange(builtInTools);
        if (modelLease.HostedCapabilities.Contains(TerminalShellCapability, StringComparer.OrdinalIgnoreCase))
            tools.AddRange(terminalFunctions.Functions);
        if (ideTools is { Gate.HasIdeFrontend: true } family)
            tools.AddRange(family.Tools);
        var hostedTools = HostedToolCatalog.Create(modelLease.HostedCapabilities, modelLease.Settings);
        var hostedSearch = hostedTools.Any(static tool => tool is HostedWebSearchTool);
        var hostedFetch = hostedTools.Any(static tool => tool is HostedWebFetchTool);
        if (!hostedSearch && !hostedFetch) tools.AddRange(webFetchFunctions.Functions);

        var exposedToolNames = tools.Select(static function => function.Name).ToHashSet(StringComparer.Ordinal);
        exposedToolNames.Add("set_task_title");
        foreach (var lease in mcpLeases.OrderBy(static lease => lease.ServerId, StringComparer.Ordinal))
        {
            var duplicates = false;
            foreach (var function in lease.Tools)
            {
                if (!exposedToolNames.Add(function.Name))
                {
                    duplicates = true;
                    continue;
                }

                tools.Add(function);
            }

            if (duplicates)
                logger.LogWarning(
                    "MCP server '{ServerId}' exposed tools whose names duplicate other exposed tools; the duplicates are hidden.",
                    lease.ServerId);
        }

        foreach (var function in scopedPlugins.SnapshotPluginTools())
        {
            if (!exposedToolNames.Add(function.Name))
            {
                logger.LogWarning(
                    "Plugin tool '{Tool}' duplicates another exposed tool name; the plugin tool is hidden.",
                    function.Name);
                continue;
            }

            tools.Add(function);
        }

        var selectedTools = WebToolSelection.Compose(
            tools,
            hostedSearch,
            webFetchFunctions.Functions,
            hostedFetch);
        var approvalOptions = new AgentToolApprovalOptions
        {
            Gate = toolApprovalGate,
            Policy = modelLease.ToolApprovalPolicy,
            Memory = toolApprovalMemory
        };

        return new RuntimeProfileLease(
            modelLease,
            mcpLeases,
            new AgentRunProfile(
                modelLease.ChatClient,
                CreateAgentOptions(modelLease.Options, modelLease.MaxBuiltinToolCalls, approvalOptions, scopedPlugins),
                modelLease.Identity,
                modelLease.Capabilities,
                modelLease.HostedCapabilities,
                selectedTools,
                hostedTools,
                modelLease.ContextWindow));
    }

    private AgentSessionOptions CreateAgentOptions(
        MaieuticsOptions options,
        int? maxBuiltinToolCalls,
        AgentToolApprovalOptions? toolApproval,
        PluginHostManager.WorkspaceView scopedPlugins)
    {
        return new AgentSessionOptions
        {
            RuntimeStateSources = [.. runtimeStateSources],
            Lifecycle = scopedPlugins.CaptureAgentHooks(),
            ToolPreInvoke = scopedPlugins.CaptureToolPreInvokeHook(),
            TurnStop = scopedPlugins.CaptureTurnStopHook(),
            ToolPostInvokeTransform = scopedPlugins.CaptureToolPostInvokeTransformHook(),
            ToolPresentation = scopedPlugins.CaptureToolPresentationHook(),
            ToolPresentationsEnabled = options.Plugins.Rendering.Enabled,
            MaxToolPresentationBytes = options.Plugins.Rendering.MaxPayloadBytes,
            SystemPrompt = options.SystemPrompt,
            MaxRetainedTurns = options.Agent.MaxRetainedTurns,
            MaxHistoryBytes = options.Agent.MaxHistoryBytes,
            AutoCompactionThreshold = options.Agent.AutoCompactionThreshold,
            CompactionRetainTurns = options.Agent.CompactionRetainTurns,
            CompactionMaxSummaryCharacters = options.Agent.CompactionMaxSummaryCharacters,
            CompactionInputCharacters = options.Agent.CompactionInputCharacters,
            MaxInputCharacters = options.Agent.MaxInputCharacters,
            MaxResponseCharacters = options.Agent.MaxResponseCharacters,
            MaxModelIterationsPerTurn = options.Agent.MaxModelIterationsPerTurn,
            MaxTurnStopContinuations = options.Agent.MaxTurnStopContinuations,
            MaxTurnDuration = options.Agent.MaxTurnDuration,
            MaxToolCallsPerTurn = options.Agent.MaxToolCallsPerTurn,
            MaxToolArgumentsBytes = options.Agent.MaxToolArgumentsBytes,
            MaxInstructionCharacters = options.Agent.MaxInstructionCharacters,
            MaxToolResultBytes = options.Agent.MaxToolResultBytes,
            MaxToolProgressEventsPerCall = options.Agent.MaxToolProgressEventsPerCall,
            MaxBuiltinToolCalls = maxBuiltinToolCalls,
            EventBufferCapacity = options.Agent.EventBufferCapacity,
            ToolApproval = toolApproval
        };
    }

    private async Task RollbackAsync(
        MaieuticsModelCatalog.ModelClientLease? modelLease,
        IReadOnlyList<McpServerGeneration.McpServerLease>? mcpLeases = null)
    {
        foreach (var lease in mcpLeases ?? [])
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogError(exception,
                    "An MCP connection lease failed during run-profile acquisition rollback.");
            }

        if (modelLease is null) return;
        try
        {
            await modelLease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception,
                "The model provider lease failed during run-profile acquisition rollback.");
        }
    }

    private sealed class RuntimeProfileLease(
        MaieuticsModelCatalog.ModelClientLease modelLease,
        IReadOnlyList<McpServerGeneration.McpServerLease> mcpLeases,
        AgentRunProfile profile) : IAgentRunProfileLease
    {
        private readonly TaskCompletionSource _disposal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _disposed;

        public AgentRunProfile Profile { get; } = profile;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _ = DisposeCoreAsync();
            return new ValueTask(_disposal.Task);
        }

        private async Task DisposeCoreAsync()
        {
            try
            {
                var releases = mcpLeases
                    .Select(static lease => lease.DisposeAsync().AsTask())
                    .Append(modelLease.DisposeAsync().AsTask());
                await Task.WhenAll(releases).ConfigureAwait(false);
                _disposal.TrySetResult();
            }
            catch (Exception exception)
            {
                _disposal.TrySetException(exception);
            }
        }
    }
}
