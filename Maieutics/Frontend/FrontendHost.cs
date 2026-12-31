using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Providers.ChatGpt;
using Maieutics.Skills;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>
///     Maps the frontend web API onto the shared application host: a bearer-token gate that
///     follows the route table (every endpoint the frontend route group mounts carries route
///     metadata the middleware authenticates; the child-process control bus keeps its own
///     peer-identity middleware), REST endpoints for sessions/turns/commands, and the
///     per-session events WebSocket. The events endpoint is half-duplex (executable to
///     frontend only); the frontend reconnects with <c>sinceSequence</c> after any
///     disconnect, including the backpressure disconnect the run stream performs instead of
///     dropping frames.
/// </summary>
internal sealed partial class FrontendHost : IAsyncDisposable
{
    /// <summary>The native view-family capability version advertised in capabilities (ADR 0038).</summary>
    internal const int FrontendUiCapabilityVersion = 2;

    private readonly FrontendSessionService _service;
    private readonly FrontendElicitationPresenter _elicitationPresenter;
    private readonly FrontendToolApprovalPresenter? _toolApprovalPresenter;
    private readonly FrontendTurnQueue _turnQueue;
    private readonly ObjectStore? _objectStore;
    private readonly FrontendCommRouter? _commRouter;

    /// <summary>The live comm router, so tests can observe a session plane's live-set
    /// transitions through its completion signal instead of probing with hello reads.</summary>
    internal FrontendCommRouter? CommRouter => _commRouter;

    private readonly IFrontendPluginSurface? _pluginSurface;
    private readonly SessionWorkspaceRouter? _workspaces;
    private readonly Func<string?, SkillCatalogSnapshot> _skillSnapshotResolver;
    private readonly Func<string?, IReadOnlyList<McpPromptServerAccess>>? _promptServersAccessor;
    private readonly PluginHostManager? _pluginHosts;
    private readonly IdeRequestRegistry? _ideRequests;
    private readonly FrontendIdeSockets? _ideSockets;
    private readonly FrontendOutputRenderer? _outputRenderer;
    private readonly FrontendPluginActionDispatcher? _pluginActions;
    private readonly FrontendPluginActorRelay? _pluginActorRelay;
    private FrontendPresenterComponentCache? _componentCache;
    private readonly AgentRequestRegistry? _inputRequests;
    private readonly FrontendManagement? _management;
    private readonly TaskResourceProvider? _taskResources;
    private readonly TerminalRegistry? _terminals;
    private readonly ChatGptAuthService? _chatGptAuth;
    private readonly ProviderConfigurationService? _providerConfig;
    private readonly ILogger<FrontendHost> _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly byte[] _expectedToken;
    private int _disposeState;

    public FrontendHost(
        FrontendOptions options,
        FrontendSessionService service,
        FrontendTurnQueue turnQueue,
        ILogger<FrontendHost> logger,
        FrontendElicitationPresenter elicitationPresenter,
        FrontendCommRouter commRouter,
        IFrontendPluginSurface pluginSurface,
        SessionWorkspaceRouter workspaces,
        IMcpPromptServerSource promptServers,
        IdeRequestRegistry ideRequests,
        FrontendIdeSockets ideSockets,
        FrontendToolApprovalPresenter toolApprovalPresenter,
        FrontendOutputRenderer outputRenderer,
        AgentRequestRegistry inputRequests,
        FrontendManagement management,
        TaskResourceProvider taskResources,
        TerminalRegistry terminals,
        PluginHostManager pluginHosts,
        ChatGptAuthService chatGptAuth,
        ProviderConfigurationService providerConfig,
        AgentObjectStoreSlot objectStore,
        FrontendPluginActionDispatcher pluginActions,
        FrontendPresenterComponentCache componentCache,
        FrontendPluginActorRelay pluginActorRelay)
        : this(
            options,
            service,
            turnQueue,
            logger,
            elicitationPresenter,
            objectStore.Store,
            commRouter,
            pluginSurface,
            workspaceRoot => workspaceRoot is not null
                ? workspaces.SkillCatalogs.GetCatalog(workspaceRoot).Current
                : workspaces.SkillCatalogs.GetSharedCatalog().Current,
            promptServers,
            ideRequests,
            ideSockets,
            toolApprovalPresenter,
            outputRenderer,
            inputRequests,
            management,
            taskResources,
            terminals,
            pluginHosts,
            chatGptAuth,
            providerConfig,
            testing: false,
            pluginActions: pluginActions,
            componentCache: componentCache,
            pluginActorRelay: pluginActorRelay)
    {
        _workspaces = workspaces;
    }

    internal static FrontendHost CreateForTesting(
        FrontendOptions options,
        FrontendSessionService service,
        FrontendTurnQueue turnQueue,
        ILogger<FrontendHost> logger,
        FrontendElicitationPresenter? elicitationPresenter = null,
        ObjectStore? objectStore = null,
        FrontendCommRouter? commRouter = null,
        IFrontendPluginSurface? pluginSurface = null,
        SkillCatalog? skillCatalog = null,
        IMcpPromptServerSource? promptServers = null,
        IdeRequestRegistry? ideRequests = null,
        FrontendIdeSockets? ideSockets = null,
        FrontendToolApprovalPresenter? toolApprovalPresenter = null,
        FrontendOutputRenderer? outputRenderer = null,
        AgentRequestRegistry? inputRequests = null,
        FrontendManagement? management = null,
        TaskResourceProvider? taskResources = null,
        TerminalRegistry? terminals = null,
        PluginHostManager? pluginHosts = null,
        ChatGptAuthService? chatGptAuth = null,
        ProviderConfigurationService? providerConfig = null,
        FrontendPluginActionDispatcher? pluginActions = null,
        FrontendPresenterComponentCache? componentCache = null,
        FrontendPluginActorRelay? pluginActorRelay = null) =>
        new(
            options,
            service,
            turnQueue,
            logger,
            elicitationPresenter,
            objectStore,
            commRouter,
            pluginSurface,
            _ => skillCatalog?.Current ?? SkillCatalogSnapshot.Empty,
            promptServers,
            ideRequests,
            ideSockets,
            toolApprovalPresenter,
            outputRenderer,
            inputRequests,
            management,
            taskResources,
            terminals,
            pluginHosts,
            chatGptAuth,
            providerConfig,
            testing: true,
            pluginActions: pluginActions,
            componentCache: componentCache,
            pluginActorRelay: pluginActorRelay);

    private FrontendHost(
        FrontendOptions options,
        FrontendSessionService service,
        FrontendTurnQueue turnQueue,
        ILogger<FrontendHost> logger,
        FrontendElicitationPresenter? elicitationPresenter,
        ObjectStore? objectStore,
        FrontendCommRouter? commRouter,
        IFrontendPluginSurface? pluginSurface,
        Func<string?, SkillCatalogSnapshot> skillSnapshotResolver,
        IMcpPromptServerSource? promptServers,
        IdeRequestRegistry? ideRequests,
        FrontendIdeSockets? ideSockets,
        FrontendToolApprovalPresenter? toolApprovalPresenter,
        FrontendOutputRenderer? outputRenderer,
        AgentRequestRegistry? inputRequests,
        FrontendManagement? management,
        TaskResourceProvider? taskResources,
        TerminalRegistry? terminals,
        PluginHostManager? pluginHosts,
        ChatGptAuthService? chatGptAuth,
        ProviderConfigurationService? providerConfig,
        bool testing,
        FrontendPluginActionDispatcher? pluginActions = null,
        FrontendPresenterComponentCache? componentCache = null,
        FrontendPluginActorRelay? pluginActorRelay = null)
    {
        _ = testing;
        _service = service;
        _turnQueue = turnQueue;
        _logger = logger;
        _ideRequests = ideRequests;
        _ideSockets = ideSockets;
        _outputRenderer = outputRenderer;
        _inputRequests = inputRequests;
        _management = management;
        _pluginHosts = pluginHosts;
        _pluginActions = pluginActions;
        _pluginActorRelay = pluginActorRelay;
        _componentCache = componentCache;
        _taskResources = taskResources;
        _terminals = terminals;
        _chatGptAuth = chatGptAuth;
        _providerConfig = providerConfig;
        _elicitationPresenter = elicitationPresenter
                                     ?? new FrontendElicitationPresenter(
                                         NoFramesPublisher.Instance,
                                         new FrontendFormModelHost(
                                             commRouter ?? new FrontendCommRouter((_, _, _) => ValueTask.CompletedTask),
                                             NoFramesPublisher.Instance),
                                         inputRequests ?? new AgentRequestRegistry(TimeProvider.System));
        _toolApprovalPresenter = toolApprovalPresenter;
        _objectStore = objectStore;
        _commRouter = commRouter;
        _pluginSurface = pluginSurface;
        _skillSnapshotResolver = skillSnapshotResolver;
        _promptServersAccessor = promptServers is null ? null : promptServers.GetPromptServers;
        _expectedToken = Encoding.UTF8.GetBytes(options.Token);
    }

    /// <summary>Requests cancellation of every retained run (so shutdown does not wait on a
    /// provider stream) and terminates every WebSocket so Kestrel shutdown does not wait on
    /// upgrades. The host-lifetime callback is synchronous, so the cancellation requests are
    /// observed by their owners instead of awaited by the caller.</summary>
    internal void BeginShutdown()
    {
        _service.BeginShutdown();
        _outputRenderer?.BeginShutdown();
        _pluginActorRelay?.BeginShutdown();
        _ = ObserveShutdownCancelAsync();
    }

    private async Task ObserveShutdownCancelAsync()
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The frontend host shutdown cancellation faulted.");
        }
    }

    /// <summary>Maps the frontend middleware and endpoints. Call before the control bus maps
    /// its own middleware so frontend requests never reach the peer-identity gate.</summary>
    internal void MapEndpoints(WebApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var endpoints = (IEndpointRouteBuilder)application;
        // Unhandled endpoint exceptions must be loud: without this the request fails
        // with a bare 500 and no server-side trace (Kestrel does not log these for
        // in-process minimal APIs), which makes integration failures undiagnosable.
        application.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<PluginUiRoute>() is not null)
                {
                    _logger.LogError("Plugin UI request failed ({FailureType}).", exception.GetType().Name);
                    context.Abort();
                    return;
                }
                _logger.LogError(
                    exception,
                    "Unhandled exception on {Method} {Path}.",
                    LogText.Escape(context.Request.Method),
                    LogText.Escape(context.Request.Path.ToUriComponent()));
                throw;
            }
        });
        application.Use(AuthorizeThenNextAsync);
        // The frontend's routes are mounted through one group and the group marks every
        // endpoint it registers with FrontendRouteMetadata; the bearer middleware
        // authenticates exactly the marked endpoints, so coverage follows the route
        // table — a route added to this group is gated by construction, with no second
        // prefix list to keep in sync (the previous list had drifted from these routes
        // and left /v1/skills, /v1/prompts, and /v1/plugins unauthenticated). The empty
        // group prefix keeps the mapped patterns identical to the documented wire paths.
        var frontend = endpoints.MapGroup(string.Empty);
        frontend.WithMetadata(FrontendRouteMetadata.Instance);
        MapRenderingEndpoints(frontend);
        MapSessionEndpoints(frontend, endpoints);
        MapProviderEndpoints(frontend);
        MapManagementEndpoints(frontend);
        MapPluginEndpoints(frontend, endpoints);
    }

    private void MapRenderingEndpoints(RouteGroupBuilder frontend)
    {
        frontend.MapGet("/v1/agent/capabilities", HandleCapabilities);
        frontend.MapGet("/v1/render/styles/{version}", (string version) =>
            _outputRenderer is not null && _outputRenderer.GetStyles(version) is { } styles
                ? Results.Json(styles, FrontendViewJsonContext.Default.FrontendRenderStyles)
                : Results.NotFound());
        frontend.MapPost("/v1/render/markdown", HandleRenderMarkdown);
        frontend.MapPost("/v1/render/template", HandleRenderTemplate);
        frontend.MapPost("/v1/render/vue", HandleRenderVue);
        frontend.MapPost("/v1/render/assistant", HandleRenderAssistant);
        frontend.MapPost("/v1/render/ready", HandleRendererReady);
        frontend.MapGet("/v1/skills", HandleSkills);
        frontend.MapGet("/v1/prompts", HandlePrompts);
    }

    private void MapSessionEndpoints(RouteGroupBuilder frontend, IEndpointRouteBuilder endpoints)
    {
        frontend.MapGet("/v1/agent/session", HandleSession);
        frontend.MapPost("/v1/agent/sessions", HandleNewSession);
        frontend.MapGet("/v1/agent/sessions", HandleListSessions);
        frontend.MapGet("/v1/agent/sessions/{sessionId}", (HttpContext context, string sessionId) =>
            GuardAsync(context, () => Task.FromResult(Results.Json(
                _service.DescribeSession(sessionId), FrontendSessionJsonContext.Default.FrontendSessionInfo))));
        frontend.MapPost("/v1/agent/sessions/{sessionId}/resume", HandleResumeSession);
        frontend.MapPut("/v1/agent/sessions/{sessionId}/profile", async (HttpContext context, string sessionId) =>
        {
            var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendSessionProfileRequest);
            if (request is null) return;
            await GuardAsync(context, () => Task.FromResult(Results.Json(
                _service.ChangeProfile(sessionId, request.ProfileId), FrontendSessionJsonContext.Default.FrontendSessionProfile)));
        });
        frontend.MapPost("/v1/agent/sessions/{sessionId}/rename", HandleRenameSession);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}", HandleDeleteSession);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/archive", HandleArchiveSession);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/pin", HandlePinSession);
        frontend.MapPost(
            "/v1/agent/sessions/{sessionId}/workspace",
            HandleAssignSessionWorkspace);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/title-policy", async (HttpContext context, string sessionId) =>
        {
            var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendTitlePolicyRequest);
            if (request is null) return;
            await GuardAsync(context, async () => Results.Json(
                await _service.ChangeTitlePolicyAsync(sessionId, request, context.RequestAborted),
                FrontendSessionJsonContext.Default.FrontendSessionInfo));
        });
        frontend.MapGet("/v1/agent/sessions/{sessionId}/interaction", (HttpContext context, string sessionId) =>
            GuardAsync(context, () => Task.FromResult(Results.Json(
                _service.InteractionSettings(sessionId), FrontendSessionJsonContext.Default.FrontendInteractionSettings))));
        frontend.MapPost("/v1/agent/sessions/{sessionId}/interaction", async (HttpContext context, string sessionId) =>
        {
            var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendInteractionRequest);
            if (request is null) return;
            await GuardAsync(context, () => Task.FromResult(Results.Json(
                _service.ChangeInteractionSettings(sessionId, request),
                FrontendSessionJsonContext.Default.FrontendInteractionSettings)));
        });
        frontend.MapPost("/v1/agent/sessions/{sessionId}/fork", HandleForkSession);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/turns/{runId}/input",
            (HttpContext context, string sessionId, string runId) => GuardAsync(context, () =>
                Task.FromResult(Results.Json(_service.GetCommittedInput(sessionId, runId),
                    FrontendHistoryJsonContext.Default.FrontendCommittedInput))));
        frontend.MapGet("/v1/agent/sessions/{sessionId}/history",
            (HttpContext context, string sessionId, string? cursor, int? limit, long? start) => GuardAsync(context, () =>
                Task.FromResult(Results.Bytes(_service.History.Read(sessionId, cursor, limit ?? 8, start ?? 0),
                    "application/json; charset=utf-8"))));
        frontend.MapGet("/v1/agent/sessions/{sessionId}/search",
            (HttpContext context, string sessionId, string? q, string? cursor, int? limit) => GuardAsync(context,
                async () => Results.Json(
                    await _service.History.SearchAsync(sessionId, q ?? "", cursor, limit ?? 16,
                        context.RequestAborted),
                    FrontendHistoryJsonContext.Default.FrontendHistorySearchPage)));
        frontend.MapGet("/v1/agent/sessions/{sessionId}/view/locate",
            (HttpContext context, string sessionId, string runId, int messageIndex, string? q, int? occurrence,
                int? occurrences) => GuardAsync(context, () =>
                Task.FromResult(Results.Json(_service.LocateHistory(sessionId, runId, messageIndex, q,
                        occurrence ?? 0, occurrences),
                    FrontendHistoryJsonContext.Default.FrontendHistoryLocation))));
        frontend.MapPost("/v1/agent/sessions/{sessionId}/gc", HandleGcSession);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/repair", HandleRepairSession);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/turns", HandleTurn);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/turns/{runId}/continue", HandleContinueTurn);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/objects", HandleIngestObject);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/uploads/{viewId:guid}", IssueUpload);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}/uploads/{viewId:guid}", RevokeUploads);
        endpoints.MapMethods("/attachment-upload", ["POST", "OPTIONS"], ReceiveUploadAsync);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/queue", HandleGetQueue);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/queue", HandleEnqueueTurns);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}/queue/{itemId}", HandleDeleteQueuedItem);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}/queue", HandleClearQueue);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/transcript", HandleTranscript);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/memory", HandleListMemory);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/memory", HandleWriteMemory);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}/memory/{noteId}", HandleDeleteMemory);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/tasks", HandleListTasks);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/tasks/{taskId}", HandleReadSessionTask);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/tasks/{taskId}", HandleCancelSessionTask);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/tasks/{kind}/{id}", HandleReadTask);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/tasks/cancel", HandleCancelTask);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/terminals", HandleListTerminals);
        frontend.MapDelete("/v1/agent/sessions/{sessionId}/terminals/{terminalId}", HandleTerminalClose);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/terminals/{terminalId}/scrollback", HandleTerminalScrollback);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/terminals/{terminalId}/stream", HandleTerminalStream)
            .WithMetadata(FrontendQueryTokenMetadata.Instance);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/terminals/{terminalId}/input", HandleTerminalInput);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/terminals/{terminalId}/interrupt", HandleTerminalInterrupt);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/terminals/{terminalId}/resize", HandleTerminalResize);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/view/entries",
            (HttpContext context, string sessionId, int? offset, int? limit, string? epoch) => GuardAsync(context, () =>
            {
                using var reservation = _service.OpenConversation(sessionId);
                return Task.FromResult(Results.Json(reservation.View.Page(offset, limit ?? 80, epoch), FrontendViewJsonContext.Default.FrontendViewPage));
            }));
        frontend.MapGet("/v1/agent/sessions/{sessionId}/view/blocks/{blockId}",
            (HttpContext context, string sessionId, string blockId, string revision, string epoch) => GuardAsync(context, () =>
            {
                using var reservation = _service.OpenConversation(sessionId);
                return Task.FromResult(Results.Json(reservation.View.Content(blockId, revision, epoch), FrontendViewJsonContext.Default.FrontendViewContent));
            }));
        frontend.MapGet("/v1/agent/sessions/{sessionId}/view/events", HandleConversationEvents)
            .WithMetadata(FrontendQueryTokenMetadata.Instance);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/events", HandleEvents)
            .WithMetadata(FrontendQueryTokenMetadata.Instance);
        frontend.MapGet("/v1/agent/sessions/{sessionId}/comms", HandleComms)
            .WithMetadata(FrontendQueryTokenMetadata.Instance);
        frontend.MapPost("/v1/agent/runs/{runId}/cancel", HandleCancel);
        frontend.MapPost("/v1/agent/inputs/{requestId}", HandleInput);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/inputs/{requestId}", HandleScopedInput);
        frontend.MapPost("/v1/agent/ide/{requestId}", HandleIdeAnswer);
    }

    private void MapProviderEndpoints(RouteGroupBuilder frontend)
    {
        frontend.MapGet("/v1/model/profiles", HandleModelProfiles);
        frontend.MapGet("/v1/model/sources", HandleModelSources);
        frontend.MapPost("/v1/model/sources/{sourceId}/discover", HandleDiscoverModels);
        frontend.MapPost("/v1/model/sources/{sourceId}/probe", HandleProbeEndpoint);
        frontend.MapGet("/v1/model/probes", HandleEndpointProbes);
        frontend.MapDelete("/v1/model/probes", HandleClearEndpointProbes);
        frontend.MapGet("/v1/auth/chatgpt/accounts", HandleChatGptAccounts);
        frontend.MapPost("/v1/auth/chatgpt/login", HandleChatGptStartLogin);
        frontend.MapGet("/v1/auth/chatgpt/login/{flowId}", HandleChatGptLoginStatus);
        frontend.MapPost("/v1/auth/chatgpt/login/{flowId}/callback", HandleChatGptManualCallback);
        frontend.MapDelete("/v1/auth/chatgpt/login/{flowId}", HandleChatGptCancelLogin);
        frontend.MapDelete("/v1/auth/chatgpt/accounts/{account}", HandleChatGptLogout);
        frontend.MapGet("/v1/providers/config", HandleGetProviderConfig);
        frontend.MapPut("/v1/providers/sources/{sourceId}", HandleUpsertProviderSource);
        frontend.MapDelete("/v1/providers/sources/{sourceId}", HandleDeleteProviderSource);
        frontend.MapPost("/v1/providers/profiles/batch", HandleBatchUpdateProviderProfiles);
        frontend.MapPut("/v1/providers/profiles/{profileId}", HandleUpsertProviderProfile);
        frontend.MapDelete("/v1/providers/profiles/{profileId}", HandleDeleteProviderProfile);
        frontend.MapPut("/v1/providers/default-profile", HandleSetDefaultProfile);
        frontend.MapPost("/v1/agent/commands", HandleCommand);
        frontend.MapPost("/v1/agent/complete", HandleComplete);
        frontend.MapGet("/v1/status", HandleStatus);
    }

    private void MapManagementEndpoints(RouteGroupBuilder frontend)
    {
        if (_management is { } management)
        {
            frontend.MapGet("/v1/workspaces",
                (Func<HttpContext, Task>)(context => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.ListWorkspaces(), FrontendWorkspaceJsonContext.Default.FrontendWorkspaceList)))));
            frontend.MapPost("/v1/workspaces", (Func<HttpContext, Task>)(async context =>
            {
                var request = await ReadJsonAsync(context,
                    FrontendWorkspaceJsonContext.Default.FrontendWorkspaceCreateRequest);
                if (request is null) return;
                await GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.CreateOrOpenWorkspace(request),
                        FrontendWorkspaceJsonContext.Default.FrontendWorkspaceInfo)));
            }));
            frontend.MapPost("/v1/workspaces/projects/mount", (Func<HttpContext, Task>)(async context =>
            {
                var request = await ReadJsonAsync(context,
                    FrontendWorkspaceJsonContext.Default.FrontendWorkspaceProjectMountRequest);
                if (request is null) return;
                await GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.MountWorkspaceProject(request.WorkspaceRoot, request.Path, request.Alias),
                        FrontendWorkspaceJsonContext.Default.FrontendWorkspaceInfo)));
            }));
            frontend.MapPost("/v1/workspaces/projects/unmount", (Func<HttpContext, Task>)(async context =>
            {
                var request = await ReadJsonAsync(context,
                    FrontendWorkspaceJsonContext.Default.FrontendWorkspaceProjectUnmountRequest);
                if (request is null) return;
                await GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.UnmountWorkspaceProject(request.WorkspaceRoot, request.Name),
                        FrontendWorkspaceJsonContext.Default.FrontendWorkspaceInfo)));
            }));
            frontend.MapGet("/v1/agent/sessions/{sessionId}/management",
                (HttpContext context, string sessionId) => GuardAsync(context, async () =>
                    Results.Json(
                        await management.CaptureAsync(sessionId, context.RequestAborted).ConfigureAwait(false),
                        FrontendWorkspaceJsonContext.Default.FrontendManagementSnapshot)));
            frontend.MapGet("/v1/agent/sessions/{sessionId}/permissions",
                (HttpContext context, string sessionId) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.Permissions(sessionId),
                        FrontendWorkspaceJsonContext.Default.FrontendPermissionReport))));
            frontend.MapPut("/v1/agent/sessions/{sessionId}/permissions", async (HttpContext context, string sessionId) =>
            {
                var request = await ReadJsonAsync(context, FrontendWorkspaceJsonContext.Default.FrontendPermissionUpdateRequest);
                if (request is null) return;
                await GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.UpdatePermissions(sessionId, request),
                        FrontendWorkspaceJsonContext.Default.FrontendPermissionReport)));
            });
            frontend.MapPost("/v1/agent/sessions/{sessionId}/mcp/reload",
                (HttpContext context, string sessionId) => GuardAsync(context, async () =>
                    Results.Json(await management.ReloadMcpAsync(sessionId, context.RequestAborted),
                        FrontendWorkspaceJsonContext.Default.FrontendManagementSnapshot)));
            frontend.MapGet("/v1/agent/sessions/{sessionId}/approvals",
                (HttpContext context, string sessionId) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.Approvals(sessionId),
                        FrontendWorkspaceJsonContext.Default.FrontendApprovalList))));
            frontend.MapDelete("/v1/agent/sessions/{sessionId}/approvals/{approvalId}",
                (HttpContext context, string sessionId, string approvalId) => GuardAsync(context, () =>
                {
                    if (!management.RevokeApproval(sessionId, approvalId))
                        throw new FrontendFailureException(FrontendErrors.NotFound, "No remembered approval matches this id.");
                    return Task.FromResult(Results.NoContent());
                }));
            frontend.MapGet("/v1/sandbox/status",
                (Delegate)((HttpContext context) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.SandboxStatus(
                            context.Request.Query["sessionId"].ToString(),
                            context.Request.Query["workspaceRoot"].ToString()),
                        FrontendWorkspaceJsonContext.Default.FrontendSandboxStatus)))));
            frontend.MapPut("/v1/plugins/enabled", (Func<HttpContext, Task>)(async context =>
            {
                var request = await ReadJsonAsync(context, FrontendPluginJsonContext.Default.FrontendPluginEnabledRequest);
                if (request is null) return;
                await GuardAsync(context, async () =>
                    Results.Json(
                        await management.SetPluginsEnabledAsync(request.Enabled, request.WorkspaceRoot, context.RequestAborted)
                            .ConfigureAwait(false),
                        FrontendPluginJsonContext.Default.FrontendPluginStatusArray));
            }));
            frontend.MapDelete("/v1/plugins/{pluginId}/approval", async (HttpContext context, string pluginId) =>
            {
                await GuardAsync(context, async () =>
                {
                    var workspaceRoot = ResolveQueryWorkspaceRoot(context);
                    return Results.Json(
                        await management.RevokePluginAsync(pluginId, workspaceRoot, context.RequestAborted)
                            .ConfigureAwait(false),
                        FrontendPluginJsonContext.Default.FrontendPluginDeclaration);
                });
            });
            frontend.MapGet("/v1/plugins/{pluginId}/declaration",
                (HttpContext context, string pluginId) => GuardAsync(context, async () =>
                {
                    var workspaceRoot = ResolveQueryWorkspaceRoot(context);
                    return Results.Json(
                        await management.ReviewAsync(pluginId, workspaceRoot, context.RequestAborted)
                            .ConfigureAwait(false),
                        FrontendPluginJsonContext.Default.FrontendPluginDeclaration);
                }));
            frontend.MapPost("/v1/plugins/{pluginId}/approval",
                async (HttpContext context, string pluginId) =>
                {
                    var request = await ReadJsonAsync(context, FrontendPluginJsonContext.Default.FrontendPluginApprovalRequest);
                    if (request is null) return;
                    await GuardAsync(context, async () =>
                    {
                        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
                        return Results.Json(
                            await management.ApproveAsync(pluginId, request.Fingerprint, workspaceRoot, context.RequestAborted)
                                .ConfigureAwait(false),
                            FrontendPluginJsonContext.Default.FrontendPluginDeclaration);
                    });
                });
            frontend.MapGet("/v1/agent/sessions/{sessionId}/changes",
                (HttpContext context, string sessionId, string? runId) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.ReadChanges(sessionId, runId), FrontendWorkspaceJsonContext.Default.FrontendFileChangeArray))));
            frontend.MapGet("/v1/agent/sessions/{sessionId}/changes/{fileId:guid}",
                (HttpContext context, string sessionId, Guid fileId) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.ReviewChange(sessionId, fileId), FrontendWorkspaceJsonContext.Default.FrontendFileReview))));
            frontend.MapPost("/v1/agent/sessions/{sessionId}/changes/{fileId:guid}/revert",
                async (HttpContext context, string sessionId, Guid fileId) =>
                {
                    var request = await ReadJsonAsync(context, FrontendWorkspaceJsonContext.Default.FrontendFileRevertRequest);
                    if (request is null) return;
                    await GuardAsync(context, async () =>
                        Results.Json(await management.RevertChangeAsync(sessionId, fileId, request.ExpectedRevision,
                            context.RequestAborted), FrontendWorkspaceJsonContext.Default.FrontendFileChange));
                });
            frontend.MapGet("/v1/agent/sessions/{sessionId}/checkpoints",
                (HttpContext context, string sessionId, string? runId) => GuardAsync(context, () => Task.FromResult(
                    Results.Json(management.ReadCheckpoints(sessionId, runId),
                        FrontendWorkspaceJsonContext.Default.FrontendCheckpointSummaryArray))));
            frontend.MapGet("/v1/agent/sessions/{sessionId}/checkpoints/{checkpointId:guid}",
                (HttpContext context, string sessionId, Guid checkpointId) => GuardAsync(context, async () =>
                    Results.Json(
                        await management.ReviewCheckpointAsync(sessionId, checkpointId, context.RequestAborted),
                        FrontendWorkspaceJsonContext.Default.FrontendCheckpointReview)));
            frontend.MapPost("/v1/agent/sessions/{sessionId}/checkpoints/{checkpointId:guid}/restore",
                async (HttpContext context, string sessionId, Guid checkpointId) =>
                {
                    var request = await ReadJsonAsync(context,
                        FrontendWorkspaceJsonContext.Default.FrontendCheckpointRestoreRequest);
                    if (request is null) return;
                    await GuardAsync(context, async () => Results.Json(
                        await management.RestoreCheckpointAsync(sessionId, checkpointId, request.ExpectedRevision,
                            context.RequestAborted),
                        FrontendWorkspaceJsonContext.Default.FrontendCheckpointRestoreResponse));
                });
            frontend.MapGet("/v1/agent/sessions/{sessionId}/workspace/git",
                (HttpContext context, string sessionId) => GuardAsync(context, async () =>
                    Results.Json(await management.WorkspaceGitStatusAsync(sessionId, context.RequestAborted),
                        FrontendWorkspaceJsonContext.Default.FrontendGitStatus)));
        }
    }

    private void MapPluginEndpoints(RouteGroupBuilder frontend, IEndpointRouteBuilder endpoints)
    {
        frontend.MapGet("/v1/plugins", HandlePlugins);
        frontend.MapPut("/v1/plugins/{pluginId}/settings", HandleUpdatePluginSettings);
        frontend.MapGet("/v1/plugins/{pluginId}/ssr-fragments/{fragmentName}", HandlePluginSsrFragment);
        frontend.MapPost(
            "/v1/plugins/{pluginId}/ssr-fragments/{fragmentName}/render",
            HandlePluginSsrFragmentRender);
        frontend.MapPost("/v1/plugins/{pluginId}/actor-calls", HandlePluginActorCall);
        frontend.MapGet("/v1/plugins/{pluginId}/actors/{endpointName}/ws", HandlePluginActorRelay)
            .WithMetadata(FrontendQueryTokenMetadata.Instance);
        frontend.MapGet("/v1/plugins/{pluginId}/page-lease", HandlePluginPageLease);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/plugins/{pluginId}/views", HandlePluginView);
        frontend.MapPost("/v1/agent/sessions/{sessionId}/plugin-actions", HandlePluginAction);
        frontend.MapPost("/v1/sessions/{sessionId}/plugin-actions", HandlePluginAction);
        frontend.MapGet("/v1/plugins/{pluginId}/presenters/{presenterName}/component", HandlePresenterComponent);
        endpoints.MapMethods("/plugin-ui/{pluginId}/{**path}", ["GET", "HEAD"], HandlePluginUi)
            .WithMetadata(new PluginUiRoute());
        frontend.MapMethods("/v1/plugins/{pluginId}/ui/{**path}",
            ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE"], HandlePluginUi);
        frontend.MapPost("/v1/plugins/{pluginId}/form", HandlePublishPluginForm);
        frontend.MapGet("/v1/objects/{objectId}", HandleObject);
    }

    internal sealed record PluginUiRoute;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        try { await _lifetime.CancelAsync().ConfigureAwait(false); }
        finally { _pluginPages.Dispose(); }
    }

    /// <summary>Endpoint metadata marking an endpoint as part of the frontend web API plane:
    /// the bearer middleware authenticates exactly the endpoints carrying this marker, so
    /// coverage follows the route table instead of a hand-maintained prefix list (which had
    /// drifted from the mapped routes and left some of them unauthenticated).</summary>
    private sealed record FrontendRouteMetadata
    {
        public static readonly FrontendRouteMetadata Instance = new();

        private FrontendRouteMetadata()
        {
        }
    }

    /// <summary>Endpoint metadata marking the frontend endpoints whose token may also arrive
    /// as a query parameter (the browser-standard WebSocket client API cannot set headers).</summary>
    private sealed record FrontendQueryTokenMetadata
    {
        public static readonly FrontendQueryTokenMetadata Instance = new();

        private FrontendQueryTokenMetadata()
        {
        }
    }

    private async Task AuthorizeThenNextAsync(HttpContext context, Func<Task> next)
    {
        // The gate is route-table driven: only the endpoints the frontend group mounted
        // carry FrontendRouteMetadata. Endpoint routing matches paths case-insensitively,
        // so a variant spelling such as /V1/agent/session resolves to the same marked
        // endpoint and is authenticated exactly like its canonical form — there is no
        // path comparison left to mis-case.
        if (context.GetEndpoint() is not { } endpoint ||
            endpoint.Metadata.GetMetadata<FrontendRouteMetadata>() is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // The browser-standard WebSocket client API cannot carry headers, so the token may
        // arrive as a query parameter on the endpoints that opted in via metadata.
        var acceptsQueryToken = endpoint.Metadata.GetMetadata<FrontendQueryTokenMetadata>() is not null;
        if (!TryGetBearerToken(context, out var provided) && !(acceptsQueryToken &&
                                                               TryGetQueryToken(context, out provided)) ||
            !CryptographicOperations.FixedTimeEquals(_expectedToken, provided))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(
                new FrontendError("unauthorized", "A valid frontend bearer token is required."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        await next().ConfigureAwait(false);
    }

    private bool TryGetBearerToken(HttpContext context, out byte[] token)
    {
        token = [];
        if (!context.Request.Headers.TryGetValue("Authorization", out var authorization)) return false;

        var value = authorization.ToString();
        const string prefix = "Bearer ";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        token = Encoding.UTF8.GetBytes(value[prefix.Length..].Trim());
        return token.Length > 0;
    }

    private bool TryGetQueryToken(HttpContext context, out byte[] token)
    {
        token = [];
        var value = context.Request.Query["token"].ToString();
        if (string.IsNullOrWhiteSpace(value)) return false;

        token = Encoding.UTF8.GetBytes(value.Trim());
        return token.Length > 0;
    }

    private async Task HandlePluginActorRelay(HttpContext context, string pluginId, string endpointName)
    {
        if (_pluginActorRelay is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.NotFound, "Plugin actor relay is unavailable."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        string? workspaceRoot;
        try
        {
            workspaceRoot = ResolveQueryWorkspaceRoot(context);
        }
        catch (FrontendFailureException failure)
        {
            context.Response.StatusCode = failure.Code == FrontendErrors.NotFound
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(failure.Code, failure.Message),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        await _pluginActorRelay.HandleWebSocketAsync(context, pluginId, endpointName, workspaceRoot)
            .ConfigureAwait(false);
    }

    /// <summary>Streams approval/lifecycle revocation notices for an active sandboxed plugin page
    /// iframe so external revocations (`%plugin revoke`, another client, or manifest changes) tear
    /// down the page bridge immediately.</summary>
    private async Task HandlePluginPageLease(HttpContext context, string pluginId)
    {
        if (_pluginHosts is null || _pluginSurface is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string? workspaceRoot;
        try
        {
            workspaceRoot = ResolveQueryWorkspaceRoot(context);
        }
        catch (FrontendFailureException failure)
        {
            context.Response.StatusCode = failure.Code == FrontendErrors.NotFound
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(failure.Code, failure.Message),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        var surface = await _pluginSurface.TryGetPluginSurfaceAsync(pluginId, workspaceRoot, context.RequestAborted)
            .ConfigureAwait(false);
        if (surface is null || PluginMount(surface) is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var lease = await _pluginHosts.ForWorkspace(workspaceRoot)
            .AcquirePluginPageLeaseAsync(pluginId, context.RequestAborted)
            .ConfigureAwait(false);
        if (lease is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var activePageUrl = PluginPagePath(
            surface,
            _pluginReadKey,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            lease.WorkspaceRoot ?? workspaceRoot);
        if (activePageUrl is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Response.ContentType = "text/event-stream; charset=utf-8";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            _lifetime.Token);
        try
        {
            var activePayload = JsonSerializer.Serialize(
                new FrontendPluginPageLeaseActiveEvent(
                    lease.PluginId,
                    lease.WorkspaceRoot,
                    lease.Fingerprint,
                    activePageUrl),
                FrontendPluginJsonContext.Default.FrontendPluginPageLeaseActiveEvent);
            await context.Response.WriteAsync($"event: active\ndata: {activePayload}\n\n", linked.Token)
                .ConfigureAwait(false);
            await context.Response.Body.FlushAsync(linked.Token).ConfigureAwait(false);

            var reason = await lease.Revoked.WaitAsync(linked.Token).ConfigureAwait(false);
            var revokedPayload = JsonSerializer.Serialize(
                new FrontendPluginPageLeaseRevokedEvent(reason),
                FrontendPluginJsonContext.Default.FrontendPluginPageLeaseRevokedEvent);
            await context.Response.WriteAsync($"event: revoked\ndata: {revokedPayload}\n\n", linked.Token)
                .ConfigureAwait(false);
            await context.Response.Body.FlushAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandlePluginView(HttpContext context, string sessionId, string pluginId)
    {
        var request = await ReadJsonAsync(context, FrontendPluginJsonContext.Default.FrontendPluginViewRequest);
        if (request is null) return;
        await GuardAsync(context, async () =>
        {
            if (_pluginSurface is null) throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            var session = _service.ResolveSessionId(sessionId).Value.ToString("N");
            var workspaceRoot = _service.GetSessionWorkspaceRoot(sessionId);
            if (!await _pluginSurface.IsPluginEndpointAccessibleAsync(pluginId, workspaceRoot, context.RequestAborted)
                    .ConfigureAwait(false))
                throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            var result = await _pluginSurface.ChangeViewAsync(pluginId, session, workspaceRoot,
                request, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, FrontendPluginJsonContext.Default.FrontendPluginViewResponse);
        }).ConfigureAwait(false);
    }

    /// <summary>Approved page links carry only a short-lived grant for their own mount.</summary>
    private Task HandlePlugins(HttpContext context) => GuardAsync(context, async () =>
    {
        if (_pluginSurface is null)
        {
            return Results.Json(
                new FrontendPluginsResponse([]),
                FrontendPluginJsonContext.Default.FrontendPluginsResponse);
        }

        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
        var surfaces = await _pluginSurface.GetPluginSurfacesAsync(workspaceRoot, context.RequestAborted)
            .ConfigureAwait(false);
        var plugins = new FrontendPluginInfo[surfaces.Count];
        for (var i = 0; i < surfaces.Count; i++)
        {
            var surface = surfaces[i];
            var fingerprint = _pluginHosts is { } pluginHosts
                ? await pluginHosts.ForWorkspace(workspaceRoot)
                    .GetApprovedFingerprintAsync(surface.Id, context.RequestAborted)
                    .ConfigureAwait(false)
                : null;
            plugins[i] = new FrontendPluginInfo(
                surface.Id,
                surface.Name,
                surface.ApprovalState,
                surface.Form is null
                    ? null
                    : new FrontendUiFormState(
                        surface.Form.Title,
                        surface.Form.Fields,
                        surface.Form.SubmitLabel,
                        surface.Form.CancelLabel),
                surface.FormError,
                PluginPagePath(surface, _pluginReadKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), workspaceRoot),
                surface.Scope,
                surface.Slots,
                surface.HasSubmitTool,
                fingerprint);
        }
        return Results.Json(
            new FrontendPluginsResponse(plugins),
            FrontendPluginJsonContext.Default.FrontendPluginsResponse);
    });

    private async Task HandleUpdatePluginSettings(HttpContext context, string pluginId)
    {
        var request = await ReadJsonAsync(context, FrontendPluginJsonContext.Default.FrontendPluginSettingsUpdate)
            .ConfigureAwait(false);
        if (request is null) return;
        await GuardAsync(context, async () =>
        {
            if (_pluginHosts is null)
                throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            if (_providerConfig is null)
                throw new FrontendFailureException(
                    "configuration_unavailable", "Plugin settings management is not configured in this host.");
            var workspaceRoot = ResolveQueryWorkspaceRoot(context);
            var scoped = _pluginHosts.ForWorkspace(workspaceRoot);
            await scoped.EnsureReadyAsync(context.RequestAborted).ConfigureAwait(false);
            if (!scoped.IsContributionsEnabled)
                throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            var (schemaElement, _) = scoped.DescribePluginSettings(pluginId);
            if (schemaElement is null)
                throw new FrontendFailureException(
                    FrontendErrors.NotFound, "No active plugin with a settingsSchema matches this id.");
            PluginSettingsSchema schema;
            try
            {
                schema = PluginSettingsSchema.Parse(schemaElement.Value);
            }
            catch (JsonException exception)
            {
                throw new FrontendFailureException("invalid_plugin_settings", exception.Message);
            }

            try
            {
                await _providerConfig.UpdatePluginSettingsAsync(
                        pluginId, request.Settings, schema, context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }

            var (updatedSchema, updatedSettings) = scoped.DescribePluginSettings(pluginId);
            return Results.Json(
                new FrontendPluginSettingsResponse(updatedSchema, updatedSettings),
                FrontendPluginJsonContext.Default.FrontendPluginSettingsResponse);
        }).ConfigureAwait(false);
    }

    private Task HandlePluginAction(HttpContext context, string sessionId) => GuardAsync(context, async () =>
    {
        var request = await ReadJsonAsync(context,
            FrontendPluginActionJsonContext.Default.FrontendPluginActionRequest);
        if (request is null) return Results.Empty;
        if (_pluginActions is null)
            throw new FrontendFailureException("plugin_actions_unavailable", "Plugin presenter actions are unavailable.");
        var result = await _pluginActions.DispatchAsync(sessionId, request, context.RequestAborted)
            .ConfigureAwait(false);
        return Results.Json(result, FrontendPluginActionJsonContext.Default.FrontendPluginActionResult);
    });

    private Task HandlePresenterComponent(HttpContext context, string pluginId, string presenterName) =>
        GuardAsync(context, async () =>
        {
            if (_pluginHosts is null || _outputRenderer is null ||
                string.IsNullOrWhiteSpace(pluginId) || pluginId.Length > 128 ||
                string.IsNullOrWhiteSpace(presenterName) || presenterName.Length > 64)
                return Results.NotFound();
            var workspaceRoot = ResolveQueryWorkspaceRoot(context);
            string? componentName = _pluginHosts.ForWorkspace(workspaceRoot).SnapshotToolPresenters()
                .FirstOrDefault(item => item.PluginId == pluginId && item.Presenter.Name == presenterName)
                is { Presenter.Component: { } declared } ? declared : null;
            if (componentName is null)
            {
                var artifact = _pluginHosts.ForWorkspace(workspaceRoot).SnapshotArtifactPresenters()
                    .FirstOrDefault(item => item.PluginId == pluginId && item.Presenter.Name == presenterName);
                if (artifact is { Presenter.Mode: "component" }) componentName = artifact.Presenter.Name;
            }
            if (componentName is null) return Results.NotFound();
            var source = await _pluginHosts.ForWorkspace(workspaceRoot)
                .GetComponentSourceAsync(pluginId, componentName, context.RequestAborted).ConfigureAwait(false);
            if (source is null) return Results.NotFound();
            if (_componentCache is not { } componentCache) return Results.NotFound();
            var compiled = await componentCache.CompileAsync(source, context.RequestAborted).ConfigureAwait(false);
            if (compiled is null) return Results.NotFound();
            return Results.Json(compiled, FrontendPresentationJsonContext.Default.FrontendCompiledPresenterComponent);
        });

    private Task HandlePluginSsrFragment(
        HttpContext context,
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken) => GuardAsync(context, async () =>
    {
        if (_pluginSurface is null || fragmentName.Length is 0 or > 64 ||
            !char.IsAsciiLetterLower(fragmentName[0]) ||
            fragmentName.Any(character =>
                !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-'))
            return Results.NotFound();
        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
        if (!await _pluginSurface.IsPluginEndpointAccessibleAsync(pluginId, workspaceRoot, cancellationToken)
                .ConfigureAwait(false))
            return Results.NotFound();
        var fragment = await _pluginSurface.GetSsrFragmentAsync(pluginId, fragmentName, workspaceRoot, cancellationToken)
            .ConfigureAwait(false);
        if (fragment is null) return Results.NotFound();
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(fragment.Source, "text/plain; charset=utf-8");
    });

    private async Task HandlePluginActorCall(HttpContext context, string pluginId)
    {
        var frame = await ReadActorCallFrameAsync(context);
        if (frame is null) return;
        if (!ActorWireProtocol.TryDecode(frame, out var header, out var argumentsGraph) ||
            header is null || header.Type != ActorWireProtocol.CallType ||
            header.Specifier is not { } specifier || header.Actor is not { } actor ||
            header.Method is not { } method || header.ArgumentCount is not { } argumentCount ||
            argumentCount is < 0 or > 64)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteErrorAsync(
                context,
                FrontendErrors.InvalidRequest,
                "A binary Actor call frame is required.").ConfigureAwait(false);
            return;
        }
        await GuardAsync(context, async () =>
        {
            if (_pluginSurface is null)
                throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            var workspaceRoot = ResolveQueryWorkspaceRoot(context);
            if (!await _pluginSurface.IsPluginEndpointAccessibleAsync(pluginId, workspaceRoot, context.RequestAborted)
                    .ConfigureAwait(false))
                throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin unavailable.");
            var grant = context.Request.Headers[PluginFragmentRenderer.ActorGrantHeader].ToString();
            if (grant.Length is 0 or > 256)
                throw new FrontendFailureException(
                    "actor_grant_required",
                    "Actor access requires an active fragment grant.");
            var renderId = context.Request.Headers[PluginFragmentRenderer.ActorRenderHeader].ToString();
            if (renderId.Length is 0 or > 128 ||
                renderId.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
                throw new FrontendFailureException(
                    "actor_grant_invalid",
                    "Actor access requires an active fragment render.");
            var value = await _pluginSurface.InvokePluginActorAsync(
                grant,
                renderId,
                pluginId,
                specifier,
                actor,
                method,
                argumentCount,
                argumentsGraph,
                workspaceRoot,
                context.RequestAborted).ConfigureAwait(false);
            if (value.Kind is not ("void" or "value") ||
                value is { Kind: "void", ValueGraph: not null } ||
                value is { Kind: "value", ValueGraph: not { Length: > 0 } } ||
                value is { Kind: "value", ValueGraph.Length: > ActorWireProtocol.MaximumValueGraphBytes })
                throw new FrontendFailureException(
                    "actor_result_encoding",
                    "The Actor result could not be decoded.");
            return Results.Bytes(
                ActorWireProtocol.Encode(
                    new ActorWireHeader(
                        ActorWireProtocol.Version,
                        Type: ActorWireProtocol.ResultType,
                        Kind: value.Kind),
                    value.ValueGraph ?? []),
                ActorWireProtocol.ResultContentType);
        }).ConfigureAwait(false);
    }

    private async Task HandlePluginSsrFragmentRender(
        HttpContext context,
        string pluginId,
        string fragmentName)
    {
        FrontendPluginFragmentRenderRequest? options = null;
        if (context.Request.ContentLength is > 0 ||
            context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            options = await ReadJsonAsync(
                context,
                FrontendPluginJsonContext.Default.FrontendPluginFragmentRenderRequest);
            if (options is null) return;
        }
        await GuardAsync(context, async () =>
        {
            if (_pluginSurface is null || fragmentName.Length is 0 or > 64 ||
                !char.IsAsciiLetterLower(fragmentName[0]) ||
                fragmentName.Any(character =>
                    !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-'))
                throw new FrontendFailureException(FrontendErrors.NotFound, "SSR fragment unavailable.");
            var workspaceRoot = ResolveQueryWorkspaceRoot(context);
            if (!await _pluginSurface.IsPluginEndpointAccessibleAsync(pluginId, workspaceRoot, context.RequestAborted)
                    .ConfigureAwait(false))
                throw new FrontendFailureException(FrontendErrors.NotFound, "SSR fragment unavailable.");
            var renderer = _outputRenderer ?? throw new FrontendFailureException(
                "render_unavailable", "This server does not expose component rendering.");
            var output = await new PluginFragmentRenderer(_pluginSurface, renderer).RenderAsync(
                pluginId,
                fragmentName,
                options?.ReplyId,
                context.RequestAborted,
                workspaceRoot).ConfigureAwait(false);
            return Results.Json(output, FrontendViewJsonContext.Default.FrontendRenderedMarkdown);
        }).ConfigureAwait(false);
    }

    /// <summary>Publishes one plugin's declarative form into the live session's comm
    /// plane (ADR 0038 stage 4): the on-demand trigger for the data-form lane.
    /// Approval is enforced inside the manager's sink path; failures are typed.</summary>
    private Task HandlePublishPluginForm(
        HttpContext context,
        string pluginId,
        CancellationToken cancellationToken) => GuardAsync(context, async () =>
    {
        if (_pluginSurface is null)
        {
            return Results.Json(
                new FrontendError("plugins_unavailable", "The plugin host is not available."),
                FrontendCoreJsonContext.Default.FrontendError,
                statusCode: 404);
        }

        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
        if (!await _pluginSurface.IsPluginEndpointAccessibleAsync(pluginId, workspaceRoot, cancellationToken)
                .ConfigureAwait(false))
        {
            return Results.Json(
                new FrontendError("plugin_form_unavailable", "The plugin is not enabled for this workspace."),
                FrontendCoreJsonContext.Default.FrontendError,
                statusCode: 404);
        }

        try
        {
            await _pluginSurface.PublishUiFormAsync(pluginId, workspaceRoot, cancellationToken).ConfigureAwait(false);
            return Results.Json(
                new FrontendPluginFormPublished(pluginId, "*"),
                FrontendPluginJsonContext.Default.FrontendPluginFormPublished);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Json(
                new FrontendError("plugin_form_unavailable", exception.Message),
                FrontendCoreJsonContext.Default.FrontendError,
                statusCode: 409);
        }
    });

    /// <summary>Serves the live skill catalog for frontend completion and pickers: active
    /// skills only (name, description, source), mirroring what the prompt section carries.
    /// A null catalog (no skills host) answers an empty list rather than an error, so a
    /// frontend built for skills degrades to "no skills offered" on hosts without them.</summary>
    private Task HandleSkills(HttpContext context) => GuardAsync(context, async () =>
    {
        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
        if (_pluginHosts is not null)
            await _pluginHosts.ForWorkspace(workspaceRoot)
                .EnsureSkillsReadyAsync(context.RequestAborted)
                .ConfigureAwait(false);
        var snapshot = _skillSnapshotResolver(workspaceRoot);

        var skills = snapshot.Skills
            .Select(static skill => new FrontendSkillInfo(
                skill.Name,
                skill.Description,
                skill.Source.ToString()))
            .ToArray();
        return Results.Json(
            new FrontendSkillList(skills, snapshot.Diagnostics.Length),
            FrontendCoreJsonContext.Default.FrontendSkillList);
    });

    /// <summary>Serves the live MCP prompt catalog for frontend completion and pickers
    /// (ADR 0041): every prompt of every live server generation, with the server's
    /// connection state and the referencability marking (both segments' charset). A
    /// host without MCP servers answers an empty list.</summary>
    private Task HandlePrompts(HttpContext context) => GuardAsync(context, async () =>
    {
        var workspaceRoot = ResolveQueryWorkspaceRoot(context);
        var scopedPlugins = _pluginHosts?.ForWorkspace(workspaceRoot);
        if (scopedPlugins is { } activePlugins)
        {
            if (workspaceRoot is not null)
                await activePlugins.EnsureDynamicMcpWorkspaceAsync(context.RequestAborted)
                    .ConfigureAwait(false);
            else
                await activePlugins.EnsureReadyAsync(context.RequestAborted).ConfigureAwait(false);
        }
        var prompts = (_promptServersAccessor?.Invoke(workspaceRoot) ?? [])
            .SelectMany(static server => server.Catalog.Prompts.Select(prompt => (server, prompt)))
            .Select(static entry =>
            {
                var (server, prompt) = entry;
                return new FrontendPromptInfo(
                    server.Id,
                    server.Generation.GetInfo().State.ToString(),
                    prompt.Name,
                    prompt.Title,
                    prompt.Description,
                    prompt.Arguments
                        .Select(static argument => new FrontendPromptArgument(
                            argument.Name,
                            argument.Description,
                            argument.Required))
                        .ToArray(),
                    McpPromptReferenceGrammar.IsValidServerIdSegment(server.Id) &&
                    McpPromptReferenceGrammar.IsValidPromptName(prompt.Name));
            })
            .ToArray();
        var templates = (scopedPlugins?.SnapshotPromptTemplates() ?? [])
            .Select(static template => new FrontendPromptTemplateInfo(
                template.Name,
                template.Description,
                template.Arguments
                    .Select(static argument => new FrontendPromptArgument(
                        argument.Name, argument.Description, argument.Required, argument.Default))
                    .ToArray()))
            .ToArray();
        return Results.Json(
            new FrontendPromptList(prompts, templates.Length == 0 ? null : templates),
            FrontendCoreJsonContext.Default.FrontendPromptList);
    });

    private string? ResolveQueryWorkspaceRoot(HttpContext context)
    {
        if (_workspaces is null) return _service.WorkspaceRoot;
        var workspaceParam = context.Request.Query["workspaceRoot"].ToString();
        if (!string.IsNullOrWhiteSpace(workspaceParam))
        {
            var explicitWorkspace = _workspaces.Registry.TryGetByPath(workspaceParam)
                                    ?? throw new FrontendFailureException(
                                        FrontendErrors.NotFound,
                                        $"No registered workspace matches '{workspaceParam}'.");
            return explicitWorkspace.RootPath;
        }

        var sessionParam = context.Request.Query["sessionId"].ToString();
        if (!string.IsNullOrWhiteSpace(sessionParam))
        {
            if (!AgentSessionId.TryParse(sessionParam, out var sessionId))
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid session id.");
            try
            {
                return _workspaces.TryResolveValidatedWorkspaceRoot(sessionId);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException("workspace_unavailable", exception.Message);
            }
        }

        return null;
    }

    private IResult HandleCapabilities()
    {
        var session = _service.DescribeSession();
        return Results.Json(new FrontendCapabilities(
            FrontendProtocol.Version,
            typeof(FrontendHost).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            session,
            _service.WorkspaceRoot,
            _commRouter is null
                ? null
                : new FrontendCommCapability(
                    FrontendCommRouter.Version,
                    ReplCommLimits.MaximumMessageBytes),
            Ui: _commRouter is null
                ? null
                : new FrontendUiCapability(
                    FrontendUiCapabilityVersion,
                    FrontendUiWire.FormVersion),
            MultiSession: true,
            Rendering: _outputRenderer is null ? null : new FrontendRenderingCapability(1, TemplateVersion: 1, VueVersion: 1, AssistantVersion: 1, ProgressiveVersion: 1),
            ConversationView: new FrontendConversationCapability(1),
            InputRequests: _inputRequests is null ? null : new FrontendInputRequestsCapability(1),
            OutputMedia: new FrontendOutputMediaCapability(1, _objectStore is null ? ["text"] : ["text", "image"]),
            InputMedia: new FrontendInputMediaCapability(1,
                _objectStore is null ? ["text"] : ["text", "image", "document"]),
            StructuredInput: new FrontendStructuredInputCapability(1, FrontendTurnSubmission.MaxContextItems),
            SessionProfile: _service.HasProfileSelection ? new FrontendSessionProfileCapability(1) : null,
            History: new FrontendHistoryCapability(1),
            Management: _management is null ? null : new FrontendManagementCapability(1),
            Context: new FrontendContextCapability(1),
            Memory: _service.HasMemory ? new FrontendMemoryCapability(1) : null,
            Terminal: _terminals is null ? null : new FrontendTerminalCapability(1),
            Providers: _providerConfig is null ? null : new FrontendProvidersCapability(1),
            WorkspaceOwnership: new FrontendWorkspaceOwnershipCapability(1),
            Workspaces: _management is null ? null : new FrontendWorkspacesCapability(1),
            WorkspacesRoot: _service.WorkspacesRoot),
            FrontendCoreJsonContext.Default.FrontendCapabilities);
    }

    private Task HandleRenderMarkdown(HttpContext context) => HandleRender(context, FrontendRenderKind.Markdown);

    private Task HandleRenderTemplate(HttpContext context) => HandleRender(context, FrontendRenderKind.Template);

    private Task HandleRenderVue(HttpContext context) => HandleRender(context, FrontendRenderKind.Vue);

    private Task HandleRenderAssistant(HttpContext context) => HandleRender(context, FrontendRenderKind.Assistant);

    private async Task HandleRender(HttpContext context, FrontendRenderKind kind)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 2 * 1024 * 1024;
        var request = await ReadJsonAsync(context, FrontendViewJsonContext.Default.FrontendRenderMarkdown);
        if (request is null) return;
        await GuardAsync(context, async () => Results.Json(
            await (_outputRenderer ?? throw new FrontendFailureException(
                "render_unavailable", "This server does not expose Markdown rendering."))
                .RenderAsync(request, context.RequestAborted, kind).ConfigureAwait(false),
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown));
    }

    private async Task HandleRendererReady(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 4096;
        var request = await ReadJsonAsync(context, FrontendViewJsonContext.Default.FrontendRendererReady);
        if (request is null) return;
        context.Response.StatusCode = _outputRenderer?.RegisterReady(request) == true
            ? StatusCodes.Status204NoContent
            : StatusCodes.Status409Conflict;
    }

    private IResult HandleSession()
    {
        return Results.Json(_service.DescribeSession(), FrontendSessionJsonContext.Default.FrontendSessionInfo);
    }

    private async Task HandleNewSession(HttpContext context)
    {
        FrontendSessionWorkspaceRequest? request = null;
        if (context.Request.ContentLength is > 0 ||
            context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            request = await ReadJsonAsync(
                context,
                FrontendSessionJsonContext.Default.FrontendSessionWorkspaceRequest).ConfigureAwait(false);
            if (request is null) return;
        }
        await GuardAsync(context, async () =>
        {
            var session = _service.StartNew(request);
            if (_pluginHosts is not null && session.WorkspaceRoot is { Length: > 0 } root)
                await _pluginHosts.ForWorkspace(root).EnsureReadyAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(session, FrontendSessionJsonContext.Default.FrontendSessionInfo);
        }).ConfigureAwait(false);
    }

    private async Task HandleAssignSessionWorkspace(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(
            context,
            FrontendSessionJsonContext.Default.FrontendSessionWorkspaceRequest).ConfigureAwait(false);
        if (request is null) return;
        await GuardAsync(context, async () =>
        {
            var session = _service.AssignWorkspace(sessionId, request);
            if (_pluginHosts is not null && session.WorkspaceRoot is { Length: > 0 } root)
                await _pluginHosts.ForWorkspace(root).EnsureReadyAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(session, FrontendSessionJsonContext.Default.FrontendSessionInfo);
        }).ConfigureAwait(false);
    }

    private IResult HandleListSessions(HttpContext context)
    {
        var includeArchived = context.Request.Query.TryGetValue("includeArchived", out var raw) &&
                              (raw == "1" || string.Equals(raw.ToString(), "true", StringComparison.OrdinalIgnoreCase));
        return Results.Json(_service.ListStoredSessions(includeArchived),
            FrontendSessionJsonContext.Default.FrontendStoredSessionArray);
    }

    private async Task HandleResumeSession(HttpContext context, string sessionId)
    {
        await GuardAsync(context, async () =>
        {
            var session = _service.Resume(sessionId);
            if (_pluginHosts is not null && session.WorkspaceRoot is { Length: > 0 } root)
                await _pluginHosts.ForWorkspace(root).EnsureReadyAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(session, FrontendSessionJsonContext.Default.FrontendSessionInfo);
        }).ConfigureAwait(false);
    }

    private async Task HandleRenameSession(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendRenameRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, () => Task.FromResult(
            Results.Json(_service.Rename(sessionId, request.Title), FrontendSessionJsonContext.Default.FrontendRenameResponse)));
    }

    private async Task HandleDeleteSession(HttpContext context, string sessionId)
    {
        FrontendSessionWorkspaceRequest? request = null;
        if (context.Request.ContentLength is > 0 ||
            context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            request = await ReadJsonAsync(
                context,
                FrontendSessionJsonContext.Default.FrontendSessionWorkspaceRequest).ConfigureAwait(false);
            if (request is null) return;
        }
        await GuardAsync(context, () => Task.FromResult(Results.Json(
            _service.Delete(sessionId, request),
            FrontendSessionJsonContext.Default.FrontendSessionDeleteResponse))).ConfigureAwait(false);
    }

    private async Task HandleArchiveSession(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendSessionArchiveRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, () => Task.FromResult(Results.Json(
            _service.SetArchived(sessionId, request.Archived),
            FrontendSessionJsonContext.Default.FrontendSessionInfo)));
    }

    private async Task HandlePinSession(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendSessionPinRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, () => Task.FromResult(Results.Json(
            _service.SetPinned(sessionId, request.Pinned),
            FrontendSessionJsonContext.Default.FrontendSessionInfo)));
    }

    private async Task HandleForkSession(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendForkRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () => Results.Json(
            request.Checkpoint is { } checkpoint
                ? await (_management ?? throw new FrontendFailureException(FrontendErrors.InvalidRequest,
                        "Checkpoint restoration is unavailable."))
                    .ForkWithCheckpointAsync(sessionId, request, checkpoint, context.RequestAborted)
                    .ConfigureAwait(false)
                : await _service.ForkAsync(sessionId, request, context.RequestAborted).ConfigureAwait(false),
            FrontendSessionJsonContext.Default.FrontendForkResponse));
    }

    private async Task HandleModelProfiles(HttpContext context)
    {
        var discoverParam = context.Request.Query["discover"].ToString();
        var discover = string.Equals(discoverParam, "1", StringComparison.Ordinal) ||
                       string.Equals(discoverParam, "true", StringComparison.OrdinalIgnoreCase);
        await GuardAsync(context, async () =>
        {
            var profiles = discover
                ? await _service.ListModelProfilesAsync(discover: true, context.RequestAborted).ConfigureAwait(false)
                : _service.ListModelProfiles();
            return Results.Json(profiles, FrontendProviderJsonContext.Default.FrontendModelProfileArray);
        });
    }

    private async Task HandleModelSources(HttpContext context)
    {
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(_service.ListModelSources(), FrontendCoreJsonContext.Default.StringArray)));
    }

    private async Task HandleDiscoverModels(HttpContext context, string sourceId)
    {
        await GuardAsync(context, async () =>
        {
            var groups = await _service.DiscoverModelsAsync(sourceId, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(groups, FrontendProviderJsonContext.Default.FrontendModelDiscoveryResponseArray);
        });
    }

    private async Task HandleProbeEndpoint(HttpContext context, string sourceId)
    {
        string? model = null;
        if (context.Request.ContentLength is > 0)
        {
            var request = await ReadJsonAsync(
                    context, FrontendProviderJsonContext.Default.FrontendEndpointProbeRequest)
                .ConfigureAwait(false);
            if (request is null) return;

            model = request.Model;
        }

        await GuardAsync(context, async () =>
            Results.Json(
                await _service.ProbeEndpointAsync(sourceId, model, context.RequestAborted)
                    .ConfigureAwait(false),
                FrontendProviderJsonContext.Default.FrontendEndpointProbe));
    }

    private async Task HandleEndpointProbes(HttpContext context)
    {
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(_service.ListEndpointProbes(), FrontendProviderJsonContext.Default.FrontendEndpointProbeArray)));
    }

    private async Task HandleClearEndpointProbes(HttpContext context)
    {
        await GuardAsync(context, () =>
        {
            _service.ClearEndpointProbes();
            return Task.FromResult(Results.NoContent());
        });
    }

    private ChatGptAuthService RequireChatGptAuth() =>
        _chatGptAuth ?? throw new FrontendFailureException(
            "chatgpt_auth_unavailable",
            "ChatGPT subscription authentication is not configured in this host.");

    private async Task HandleChatGptAccounts(HttpContext context)
    {
        await GuardAsync(context, () =>
        {
            var auth = RequireChatGptAuth();
            var accounts = auth.ListAccounts().Select(ToFrontendAccount).ToArray();
            return Task.FromResult(Results.Json(
                new FrontendChatGptAccountsResponse(
                    auth.StorageBackendWireName,
                    auth.IsNativeProtected,
                    accounts),
                FrontendProviderJsonContext.Default.FrontendChatGptAccountsResponse));
        });
    }

    private async Task HandleChatGptStartLogin(HttpContext context)
    {
        FrontendChatGptLoginRequest? request = null;
        if (context.Request.ContentLength is > 0)
        {
            request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendChatGptLoginRequest)
                .ConfigureAwait(false);
            if (request is null) return;
        }

        await GuardAsync(context, async () =>
        {
            var auth = RequireChatGptAuth();
            var mode = ParseChatGptLoginMode(request?.Mode);
            try
            {
                var started = await auth.StartLoginAsync(request?.Account, mode, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    new FrontendChatGptLoginStartResponse(
                        started.FlowId,
                        started.Account,
                        started.Mode,
                        started.AuthorizeUrl,
                        started.VerificationUrl,
                        started.UserCode,
                        started.ExpiresAt),
                    FrontendProviderJsonContext.Default.FrontendChatGptLoginStartResponse);
            }
            catch (ChatGptAuthException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        });
    }

    private async Task HandleChatGptLoginStatus(HttpContext context, string flowId)
    {
        await GuardAsync(context, () =>
        {
            var auth = RequireChatGptAuth();
            var status = auth.GetLoginFlowStatus(flowId)
                         ?? throw new FrontendFailureException(
                             FrontendErrors.NotFound,
                             "No active or recent ChatGPT login flow matches this id.");
            return Task.FromResult(Results.Json(
                ToFrontendLoginStatus(status),
                FrontendProviderJsonContext.Default.FrontendChatGptLoginFlowStatus));
        });
    }

    private async Task HandleChatGptManualCallback(HttpContext context, string flowId)
    {
        var request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendChatGptManualCallbackRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            var auth = RequireChatGptAuth();
            try
            {
                var status = await auth.CompleteManualCallbackAsync(flowId, request.CallbackUrl, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendLoginStatus(status),
                    FrontendProviderJsonContext.Default.FrontendChatGptLoginFlowStatus);
            }
            catch (ChatGptAuthException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
        });
    }

    private async Task HandleChatGptCancelLogin(HttpContext context, string flowId)
    {
        await GuardAsync(context, async () =>
        {
            var auth = RequireChatGptAuth();
            if (!await auth.CancelLoginFlowAsync(flowId).ConfigureAwait(false))
                throw new FrontendFailureException(FrontendErrors.NotFound, "No active ChatGPT login flow matches this id.");
            return Results.NoContent();
        });
    }

    private async Task HandleChatGptLogout(HttpContext context, string account)
    {
        await GuardAsync(context, async () =>
        {
            var auth = RequireChatGptAuth();
            try
            {
                await auth.LogoutAsync(account, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (ChatGptAuthException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        });
    }

    private ProviderConfigurationService RequireProviderConfig() =>
        _providerConfig ?? throw new FrontendFailureException(
            "providers_unavailable",
            "Provider configuration management is not configured in this host.");

    private Task HandleGetProviderConfig(HttpContext context) =>
        GuardAsync(context, async () =>
        {
            var snapshot = await RequireProviderConfig().GetSnapshotAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToFrontendProviderConfig(snapshot), FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
        });

    private async Task HandleUpsertProviderSource(HttpContext context, string sourceId)
    {
        var request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendProviderSourceUpsertRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            try
            {
                var snapshot = await RequireProviderConfig().UpsertSourceAsync(
                        sourceId,
                        new ProviderSourceUpsertRequest(
                            request.Provider,
                            request.ApiKey,
                            request.ClearApiKey,
                            request.Endpoint,
                            request.Vendor,
                            request.ApiFlavor,
                            request.Authentication,
                            request.Deployment,
                            request.ApiVersion,
                            request.RequestReasoningSummary,
                            request.MaxOutputTokens,
                            request.ReasoningEffort,
                            request.ThinkingBudgetTokens,
                            request.ThinkingEffort,
                            request.ThinkingLevel,
                            request.PromptCaching,
                            request.IncludeThoughts,
                            request.GoogleSearch,
                            request.CachedContent),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        }).ConfigureAwait(false);
    }

    private Task HandleDeleteProviderSource(HttpContext context, string sourceId, bool? deleteProfiles) =>
        GuardAsync(context, async () =>
        {
            try
            {
                var snapshot = await RequireProviderConfig().DeleteSourceAsync(
                        sourceId,
                        deleteProfiles ?? false,
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (KeyNotFoundException exception)
            {
                throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        });

    private async Task HandleBatchUpdateProviderProfiles(HttpContext context)
    {
        var request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendProviderProfileBatchRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            try
            {
                var upserts = (request.Upserts ?? [])
                    .Select(static item =>
                    {
                        if (item is null || item.Request is null)
                            throw new ArgumentException("Each batch upsert entry must include a request body.");
                        return new ProviderProfileBatchUpsert(
                            item.ProfileId,
                            new ProviderProfileUpsertRequest(
                                item.Request.SourceId,
                                item.Request.Model,
                                item.Request.MaxOutputTokens,
                                item.Request.ReasoningEffort,
                                item.Request.ContextWindow,
                                item.Request.EnableWebFetch,
                                item.Request.EnableCodeInterpreter,
                                item.Request.FileSearchVectorStoreId,
                                item.Request.SetAsDefault),
                            item.CreateOnly);
                    })
                    .ToArray();
                var deletes = request.Deletes ?? [];
                var snapshot = await RequireProviderConfig().BatchUpdateProfilesAsync(
                        new ProviderProfileBatchRequest(
                            upserts,
                            deletes,
                            request.ExpectedSourceId,
                            request.ExpectedConfigFingerprint),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (ProviderConfigurationConflictException exception)
            {
                throw new FrontendFailureException("configuration_conflict", exception.Message);
            }
            catch (KeyNotFoundException exception)
            {
                throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        }).ConfigureAwait(false);
    }

    private async Task HandleUpsertProviderProfile(HttpContext context, string profileId)
    {
        var request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendProviderProfileUpsertRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            try
            {
                var snapshot = await RequireProviderConfig().UpsertProfileAsync(
                        profileId,
                        new ProviderProfileUpsertRequest(
                            request.SourceId,
                            request.Model,
                            request.MaxOutputTokens,
                            request.ReasoningEffort,
                            request.ContextWindow,
                            request.EnableWebFetch,
                            request.EnableCodeInterpreter,
                            request.FileSearchVectorStoreId,
                            request.SetAsDefault),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        }).ConfigureAwait(false);
    }

    private Task HandleDeleteProviderProfile(HttpContext context, string profileId) =>
        GuardAsync(context, async () =>
        {
            try
            {
                var snapshot = await RequireProviderConfig().DeleteProfileAsync(
                        profileId,
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (KeyNotFoundException exception)
            {
                throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        });

    private async Task HandleSetDefaultProfile(HttpContext context)
    {
        var request = await ReadJsonAsync(context, FrontendProviderJsonContext.Default.FrontendDefaultProfileRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            try
            {
                var snapshot = await RequireProviderConfig().SetDefaultProfileAsync(
                        request.ProfileId,
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(
                    ToFrontendProviderConfig(snapshot),
                    FrontendProviderJsonContext.Default.FrontendProviderConfigResponse);
            }
            catch (KeyNotFoundException exception)
            {
                throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
            }
            catch (ArgumentException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
            }
        }).ConfigureAwait(false);
    }

    private static FrontendProviderConfigResponse ToFrontendProviderConfig(ProviderConfigSnapshot snapshot) =>
        new(
            snapshot.ConfigPath,
            snapshot.Writable,
            snapshot.UsesLegacySchema,
            snapshot.StorageBackend,
            snapshot.IsNativeProtected,
            snapshot.DefaultProfile,
            snapshot.SelectedProfile,
            snapshot.ConfigurationVersion,
            snapshot.ConfigFingerprint,
            snapshot.ReloadOutcome,
            snapshot.Sources.Select(static s => new FrontendProviderSource(
                s.Id,
                s.Provider,
                s.Origin,
                s.Editable,
                s.CredentialSource,
                s.HasApiKey,
                s.SupportsDiscovery,
                s.SupportsProbe,
                s.Endpoint,
                s.Vendor,
                s.ApiFlavor,
                s.Authentication,
                s.Deployment,
                s.ApiVersion,
                s.RequestReasoningSummary,
                s.MaxOutputTokens,
                s.ReasoningEffort,
                s.ThinkingBudgetTokens,
                s.ThinkingEffort,
                s.ThinkingLevel,
                s.PromptCaching,
                s.IncludeThoughts,
                s.GoogleSearch,
                s.CachedContent,
                s.CachedModels.ToArray())).ToArray(),
            snapshot.Profiles.Select(static p => new FrontendProviderProfile(
                p.Id,
                p.SourceId,
                p.Model,
                p.Provider,
                p.IsDefault,
                p.Editable,
                p.Synthetic,
                p.MaxOutputTokens,
                p.ReasoningEffort,
                p.ContextWindow,
                p.EnableWebFetch,
                p.EnableCodeInterpreter,
                p.FileSearchVectorStoreId)).ToArray());

    private static ChatGptLoginMode ParseChatGptLoginMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "pkce" => ChatGptLoginMode.Pkce,
            "device" => ChatGptLoginMode.Device,
            _ => throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "The ChatGPT login mode must be 'pkce' or 'device'.")
        };

    private static FrontendChatGptAccount ToFrontendAccount(ChatGptAccountSummary summary) =>
        new(
            summary.Account,
            summary.SignedIn,
            summary.NeedsReauth,
            summary.AccountId,
            summary.Email,
            summary.PlanType,
            summary.ExpiresAt,
            summary.UpdatedAt);

    private static FrontendChatGptLoginFlowStatus ToFrontendLoginStatus(ChatGptLoginFlowStatus status) =>
        new(
            status.FlowId,
            status.Account,
            status.Mode,
            status.Status,
            status.ErrorCode,
            status.ErrorDetail,
            status.AccountSummary is { } summary ? ToFrontendAccount(summary) : null,
            status.ExpiresAt);

    private async Task HandleGcSession(HttpContext context, string sessionId)
    {
        var graceHours = 24;
        if (context.Request.Query.TryGetValue("graceHours", out var raw) &&
            (!int.TryParse(raw, out graceHours) || graceHours < 0))
        {
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest,
                "The grace period must be a non-negative number of hours.");
            return;
        }

        await GuardAsync(context, () => Task.FromResult(
            Results.Json(new FrontendCommandResponse(
                    $"**GC** removed {_service.PruneObjects(sessionId, graceHours)} unreferenced object(s) (grace {graceHours} h)."),
                FrontendCoreJsonContext.Default.FrontendCommandResponse)));
    }

    private async Task HandleRepairSession(HttpContext context, string sessionId)
    {
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(new FrontendCommandResponse(
                    $"**View** ensured {_service.RepairObjectView(sessionId)} object link(s) under view/sessions."),
                FrontendCoreJsonContext.Default.FrontendCommandResponse)));
    }

    private async Task HandleListMemory(HttpContext context, string sessionId)
    {
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(_service.ListMemory(sessionId), FrontendHistoryJsonContext.Default.FrontendMemoryList)));
    }

    private async Task HandleWriteMemory(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendHistoryJsonContext.Default.FrontendMemoryWriteRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, () => Task.FromResult(
            Results.Json(
                _service.WriteMemory(sessionId, request),
                FrontendHistoryJsonContext.Default.FrontendMemoryWriteResponse)));
    }

    private async Task HandleDeleteMemory(HttpContext context, string sessionId, string noteId)
    {
        var scope = context.Request.Query["scope"].ToString();
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(
                _service.DeleteMemory(sessionId, noteId, scope),
                FrontendHistoryJsonContext.Default.FrontendMemoryDeleteResponse)));
    }

    private async Task HandleTurn(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendTurnRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        try
        {
            var submission = FrontendTurnSubmission.Create(request.Text, request.Input, _service.MaxInputCharacters);
            // A command cell executes inline and answers with markdown, so the same cell text keeps its historical
            // semantics. The addressing session scopes session-aware commands; the answer's
            // sessionId lets the frontend re-pin when a command switched the foreground.
            var addressed = ParseOptionalSessionId(sessionId);
            if (_service.IsCommand(submission.Text, addressed))
            {
                if (submission.Input?.Context is { Count: > 0 })
                    throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Commands cannot carry attachments.");
                var resolvedSession = addressed
                                      ?? throw new FrontendFailureException(
                                          FrontendErrors.InvalidRequest, "The session id is not valid.");
                var (markdown, movedForeground) = await _service
                    .ExecuteCommandAsync(submission.Text, resolvedSession, context.RequestAborted)
                    .ConfigureAwait(false);
                // The addressed session unless THIS command moved the foreground.
                var answerSession = movedForeground
                    ? _service.DescribeSession().Id
                    : resolvedSession.Value.ToString("N");
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(
                    new FrontendCommandResponse(markdown, answerSession),
                    FrontendCoreJsonContext.Default.FrontendCommandResponse).ConfigureAwait(false);
                return;
            }

            var accepted = await _service
                .StartSubmissionAsync(sessionId, submission, context.RequestAborted)
                .ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.WriteAsJsonAsync(
                accepted,
                FrontendSessionJsonContext.Default.FrontendTurnAccepted).ConfigureAwait(false);
        }
        catch (MaieuticsCommandException exception)
        {
            await WriteErrorAsync(context, FrontendErrors.CommandError, exception.Message);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message);
        }
    }

    private async Task HandleContinueTurn(HttpContext context, string sessionId, string runId)
    {
        await GuardAsync(context, async () =>
        {
            var accepted = await _service
                .ContinueTurnAsync(sessionId, runId, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(accepted, FrontendSessionJsonContext.Default.FrontendTurnAccepted,
                statusCode: StatusCodes.Status202Accepted);
        });
    }

    /// <summary>Ingests attachment bytes (raw body, never base64) into the session's object
    /// library and answers the content address the marker grammar references. The session
    /// must exist; the ingest bound is enforced server-side with a typed 400 rather than a
    /// transport-level abort.</summary>
    private Task HandleIngestObject(HttpContext context, string sessionId) =>
        IngestAsync(context, sessionId, _service.MaxIngestBytes, context.RequestAborted);

    private async Task IngestAsync(HttpContext context, string sessionId, long limit, CancellationToken cancellationToken)
    {
        try
        {
            if (context.Request.ContentLength is { } declared && declared > limit)
                throw Oversized();

            // Kestrel's own body cap would end the request as a bare 413 before the typed
            // failure can be written; the bounded stream below enforces the bound instead.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>()
                is { } bodySize)
                bodySize.MaxRequestBodySize = null;

            await using var bounded = new BoundedBodyStream(context.Request.Body, limit, Oversized());
            var uploaded = await _service.IngestObjectAsync(sessionId, bounded, cancellationToken)
                .ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(
                uploaded,
                FrontendEventJsonContext.Default.FrontendObjectUploaded).ConfigureAwait(false);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message);
        }
    }

    private static FrontendFailureException Oversized()
    {
        return new FrontendFailureException(
            FrontendErrors.InvalidRequest,
            "The object payload exceeds the ingest bound; store large payloads out of band and reference them by path.");
    }

    /// <summary>Caps a request body at the ingest bound: the first read past the bound throws
    /// the typed oversized-payload failure instead of letting a chunked body grow unchecked.</summary>
    private sealed class BoundedBodyStream(Stream inner, long bound, FrontendFailureException over) : Stream
    {
        private long _remaining = bound;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _remaining -= read;
                if (_remaining < 0) throw over;
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                _remaining -= read;
                if (_remaining < 0) throw over;
            }

            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task HandleTranscript(HttpContext context, string sessionId)
    {
        await GuardAsync(context, () => Task.FromResult(
            Results.Json(_service.GetTranscript(sessionId), FrontendHistoryJsonContext.Default.FrontendTranscript)));
    }

    /// <summary>Lists live tasks and retained reports for the addressed session. The
    /// session is resolved first, so an unknown id is the usual typed 404.</summary>
    private Task HandleListTasks(HttpContext context, string sessionId) => GuardAsync(context, async () =>
    {
        var ownerSessionId = _service.ResolveSessionId(sessionId);
        var snapshots = await RequireTaskResources()
            .ListSnapshotsAsync(ownerSessionId, context.RequestAborted)
            .ConfigureAwait(false);
        return Results.Json(
            snapshots.ToArray(),
            TaskResourceJsonContext.Default.TaskResourceSnapshotArray);
    });

    /// <summary>Reads one live task of the addressed session from its path identifier alone.
    /// The identifier is resolved inside the addressed session's namespace, so a task of
    /// another session is the typed 404, and an identifier shared by two live authorities is
    /// the typed <c>task_ambiguous</c> conflict.</summary>
    private Task HandleReadSessionTask(HttpContext context, string sessionId, string taskId) =>
        GuardAsync(context, async () =>
        {
            var ownerSessionId = _service.ResolveSessionId(sessionId);
            var snapshot = await RequireTaskResources()
                .ReadSessionTaskByIdAsync(ownerSessionId, taskId, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(snapshot, TaskResourceJsonContext.Default.TaskResourceSnapshot);
        });

    /// <summary>Cancels one live task of the addressed session by its path identifier and
    /// answers the task's terminal snapshot. Resolution and ownership are both anchored to the
    /// addressed session, so a task of another session is the typed 404 rather than a
    /// distinguishable denial.</summary>
    private Task HandleCancelSessionTask(HttpContext context, string sessionId, string taskId) =>
        GuardAsync(context, async () =>
        {
            var ownerSessionId = _service.ResolveSessionId(sessionId);
            var snapshot = await RequireTaskResources()
                .CancelSessionTaskByIdAsync(ownerSessionId, taskId, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(snapshot, TaskResourceJsonContext.Default.TaskResourceSnapshot);
        });

    /// <summary>Reads one task by its authority and path id inside the addressed session's
    /// namespace; the composed URI embeds that session, so the read stays scoped to it.</summary>
    private Task HandleReadTask(HttpContext context, string sessionId, string kind, string id) =>
        GuardAsync(context, async () =>
        {
            var ownerSessionId = _service.ResolveSessionId(sessionId);
            var snapshot = await RequireTaskResources()
                .ReadSessionTaskAsync(ownerSessionId, kind, id, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(snapshot, TaskResourceJsonContext.Default.TaskResourceSnapshot);
        });

    /// <summary>Cancels one task by URI. The addressed session is the ownership anchor the
    /// provider checks, so another session's task is <c>task_forbidden</c>.</summary>
    private async Task HandleCancelTask(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendTaskCancelRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            var ownerSessionId = _service.ResolveSessionId(sessionId);
            var uri = request.Uri;
            if (uri is null || !TaskResourceProvider.IsTaskUri(uri))
                throw new FrontendFailureException(
                    "resource_invalid_uri", "The request requires an absolute task URI.");

            var snapshot = await RequireTaskResources()
                .CancelTaskAsync(uri, ownerSessionId, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(snapshot, TaskResourceJsonContext.Default.TaskResourceSnapshot);
        });
    }

    private TaskResourceProvider RequireTaskResources() =>
        _taskResources ?? throw new FrontendFailureException(
            "task_plane_unavailable", "The task plane is not available in this host.");

    private TerminalRegistry RequireTerminals() =>
        _terminals ?? throw new FrontendFailureException(
            "terminal_plane_unavailable", "The terminal plane is not available in this host.");

    /// <summary>Lists the addressed session's live terminal sessions. One-shot terminals stay
    /// listed while their child runs; a settled one-shot leaves the registry and the list.</summary>
    private Task HandleListTerminals(HttpContext context, string sessionId) => GuardAsync(context, () =>
    {
        var owner = _service.ResolveSessionId(sessionId);
        var terminals = RequireTerminals().List(owner)
            .Select(static terminal => new FrontendTerminalInfo(
                terminal.SessionId, terminal.State, terminal.Kind, terminal.ExitCode))
            .ToArray();
        return Task.FromResult(Results.Json(
            new FrontendTerminalList(terminals),
            FrontendTerminalJsonContext.Default.FrontendTerminalList));
    });

    /// <summary>Serves one session-owned terminal as a half-duplex view socket: the server
    /// publishes bounded full-screen frames and never reads application input. Input and
    /// interrupt travel the REST routes, so the run-event half-duplex contract is unchanged.
    /// A reconnect receives a fresh bounded snapshot; there is no unbounded frame log.</summary>
    private async Task HandleTerminalStream(HttpContext context, string sessionId, string terminalId)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest,
                "A WebSocket upgrade is required.").ConfigureAwait(false);
            return;
        }

        TerminalSession terminal;
        try
        {
            var owner = _service.ResolveSessionId(sessionId);
            terminal = RequireTerminals().Find(owner, terminalId) ?? throw TerminalMissing(terminalId);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message).ConfigureAwait(false);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var peer = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            _lifetime.Token);
        var drain = DrainReceiveAsync(socket, peer.Token);
        var first = true;
        try
        {
            while (!peer.IsCancellationRequested && !drain.IsCompleted)
            {
                var stateVersion = terminal.StateVersion;
                var info = terminal.GetSnapshot();
                var ended = info.State == "closed" ||
                            (terminal.HasExited && info.State is ("completed" or "faulted"));
                if (ended && info.State != "closed")
                {
                    await terminal.WaitForOutputDrainAsync(peer.Token).ConfigureAwait(false);
                    info = terminal.GetSnapshot();
                }

                var frame = terminal.CaptureViewFrame();
                if (first || !ended)
                {
                    await SendTerminalFrameAsync(
                        socket,
                        ProjectTerminalFrame(first ? "terminal.snapshot" : "terminal.frame", info, frame),
                        peer.Token).ConfigureAwait(false);
                    first = false;
                }

                if (ended)
                {
                    await SendTerminalFrameAsync(
                        socket,
                        ProjectTerminalFrame("terminal.closed", info with { State = "closed" }, frame),
                        peer.Token).ConfigureAwait(false);
                    break;
                }

                var change = terminal.WaitForViewChangeAsync(frame.Version, stateVersion, peer.Token);
                var settled = await Task.WhenAny(change, drain).ConfigureAwait(false);
                if (ReferenceEquals(settled, drain)) break;
                await change.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (peer.IsCancellationRequested)
        {
            // The host shut down or the viewer went away; the terminal session stays live.
        }
        catch (WebSocketException)
        {
            // The viewer disconnected; the terminal session is untouched.
        }
        catch (InvalidOperationException)
        {
            // A concurrent close won the race for the socket's single outstanding operation.
        }
        finally
        {
            // Send the close frame before tearing the transport down: disposing an open
            // socket aborts it, and a peer that has not yet read the last terminal frame
            // then observes a reset instead of a completed close handshake.
            await CloseSocketOutputAsync(
                socket, WebSocketCloseStatus.NormalClosure, "terminal closed").ConfigureAwait(false);
            try
            {
                // Let the peer consume the final frame and answer the close before the
                // transport is disposed; an immediate abort can reset unread frames.
                await drain.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            await peer.CancelAsync().ConfigureAwait(false);
            try
            {
                await drain.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (peer.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>Writes viewer text into one terminal and answers the resulting bounded
    /// snapshot. Input is authorization-checked by the addressed session and the session's
    /// own terminal policy.</summary>
    private async Task HandleTerminalInput(HttpContext context, string sessionId, string terminalId)
    {
        var request = await ReadJsonAsync(
            context, FrontendTerminalJsonContext.Default.FrontendTerminalInputRequest).ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, async () =>
        {
            if (string.IsNullOrEmpty(request.Text))
                throw new FrontendFailureException(
                    FrontendErrors.InvalidRequest, "Terminal input requires non-empty text.");
            if (request.Text.Length > FrontendTerminalInputRequest.MaximumTextCharacters)
                throw new FrontendFailureException(
                    FrontendErrors.InvalidRequest, "Terminal input exceeds the bounded text budget.");

            var owner = _service.ResolveSessionId(sessionId);
            var terminals = RequireTerminals();
            try
            {
                var result = await terminals.WriteAsync(
                    owner,
                    terminalId,
                    request.Text,
                    TerminalSnapshotRequest.Viewer,
                    context.RequestAborted).ConfigureAwait(false);
                var info = terminals.Find(owner, terminalId)?.GetSnapshot() ?? throw TerminalMissing(terminalId);
                return Results.Json(
                    ProjectTerminalFrame("terminal.frame", info, result.Frame),
                    FrontendTerminalJsonContext.Default.FrontendTerminalFrame);
            }
            catch (AgentToolException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException)
            {
                throw TerminalMissing(terminalId);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>Interrupts the addressed terminal through the same key path the model's
    /// terminal tools use and answers the resulting bounded snapshot.</summary>
    private Task HandleTerminalInterrupt(HttpContext context, string sessionId, string terminalId) =>
        GuardAsync(context, async () =>
        {
            var owner = _service.ResolveSessionId(sessionId);
            var terminals = RequireTerminals();
            try
            {
                var terminal = terminals.Find(owner, terminalId) ?? throw TerminalMissing(terminalId);
                var result = await terminals.InterruptAsync(
                    owner,
                    TerminalSnapshotRequest.Viewer,
                    terminalId,
                    context.RequestAborted).ConfigureAwait(false);
                var info = terminal.GetSnapshot();
                return Results.Json(
                    ProjectTerminalFrame("terminal.frame", info, result.Frame),
                    FrontendTerminalJsonContext.Default.FrontendTerminalFrame);
            }
            catch (AgentToolException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException)
            {
                throw TerminalMissing(terminalId);
            }
        });

    /// <summary>Resizes the addressed terminal through the registry, applying the size to the
    /// child's pseudo-terminal and to the emulator, and answers the resulting bounded full
    /// redraw. The viewer owns only its view: the terminal session's launch and input policy
    /// are unchanged by a resize.</summary>
    private async Task HandleTerminalResize(HttpContext context, string sessionId, string terminalId)
    {
        var request = await ReadJsonAsync(
            context, FrontendTerminalJsonContext.Default.FrontendTerminalResizeRequest).ConfigureAwait(false);
        if (request is null) return;

        await GuardAsync(context, () =>
        {
            if (request.Columns is < 1 or > FrontendTerminalResizeRequest.MaximumColumns ||
                request.Rows is < 1 or > FrontendTerminalResizeRequest.MaximumRows)
                throw new FrontendFailureException(
                    FrontendErrors.InvalidRequest,
                    "A terminal resize must be within the bounded character-cell range.");

            var owner = _service.ResolveSessionId(sessionId);
            var terminals = RequireTerminals();
            try
            {
                if (!terminals.Resize(owner, terminalId, request.Columns, request.Rows))
                    throw new FrontendFailureException(
                        "terminal_resize_denied",
                        "The terminal's pseudo-terminal rejected the resize.");
                var session = terminals.Find(owner, terminalId) ?? throw TerminalMissing(terminalId);
                var info = session.GetSnapshot();
                return Task.FromResult(Results.Json(
                    ProjectTerminalFrame("terminal.frame", info, session.CaptureViewFrame()),
                    FrontendTerminalJsonContext.Default.FrontendTerminalFrame));
            }
            catch (AgentToolException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException)
            {
                throw TerminalMissing(terminalId);
            }
        });
    }

    private Task HandleTerminalScrollback(HttpContext context, string sessionId, string terminalId) =>
        GuardAsync(context, () =>
        {
            var owner = _service.ResolveSessionId(sessionId);
            var session = RequireTerminals().Find(owner, terminalId) ?? throw TerminalMissing(terminalId);
            return Task.FromResult(Results.Json(new FrontendTerminalScrollback(session.CaptureScrollback()),
                FrontendTerminalJsonContext.Default.FrontendTerminalScrollback));
        });

    private Task HandleTerminalClose(HttpContext context, string sessionId, string terminalId) =>
        GuardAsync(context, async () =>
        {
            var owner = _service.ResolveSessionId(sessionId);
            try
            {
                await RequireTerminals().CloseAsync(owner, terminalId, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (AgentToolException exception)
            {
                throw new FrontendFailureException(exception.Code, exception.Message);
            }
            catch (ArgumentException)
            {
                throw TerminalMissing(terminalId);
            }
        });

    private static FrontendFailureException TerminalMissing(string terminalId) =>
        new("terminal_session_not_found",
            $"The terminal session '{terminalId}' does not exist in the addressed Agent session.");

    private static FrontendTerminalFrame ProjectTerminalFrame(
        string type,
        TerminalInfo info,
        TerminalFrame frame)
    {
        return new FrontendTerminalFrame(
            type,
            info.SessionId,
            info.State,
            info.ExitCode,
            frame.Version,
            frame.Columns,
            frame.Rows,
            new FrontendTerminalCursor(
                frame.Cursor.Row,
                frame.Cursor.Column,
                frame.Cursor.Visible,
                frame.Cursor.Style,
                frame.Cursor.Blink,
                frame.Cursor.Left,
                frame.Cursor.Right,
                frame.Cursor.Unambiguous),
            frame.AlternateBuffer,
            frame.Lines.Select(static row => new FrontendTerminalRow(row.Row, row.Text)).ToArray(),
            frame.Full,
            frame.Truncated,
            frame.OmittedCharacters);
    }

    private static async Task SendTerminalFrameAsync(
        WebSocket socket,
        FrontendTerminalFrame frame,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            frame, FrontendTerminalJsonContext.Default.FrontendTerminalFrame);
        await socket
            .SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task HandleConversationEvents(HttpContext context, string sessionId) => GuardAsync(context, async () =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
            throw new FrontendFailureException("invalid_request", "A WebSocket upgrade is required.");
        using var reservation = _service.OpenConversation(sessionId);
        var view = reservation.View;
        var (snapshot, channel) = view.Subscribe();
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var owner = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.Token);
            static async Task ReceiveAsync(WebSocket peer, CancellationTokenSource lifetime)
            {
                await DrainReceiveAsync(peer, lifetime.Token).ConfigureAwait(false);
                await lifetime.CancelAsync().ConfigureAwait(false);
            }
            var receive = ReceiveAsync(socket, owner);
            try
            {
                await SendAsync(socket, snapshot, owner.Token).ConfigureAwait(false);
                await foreach (var frame in channel.Reader.ReadAllAsync(owner.Token).ConfigureAwait(false))
                    await SendAsync(socket, frame, owner.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (WebSocketException) { }
            catch (FrontendFailureException exception)
            {
                _logger.LogDebug("Conversation view disconnected with {Code}.", exception.Code);
                await CloseSocketOutputAsync(socket, (WebSocketCloseStatus)1011, exception.Code).ConfigureAwait(false);
            }
            finally
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await CloseSocketOutputAsync(socket, WebSocketCloseStatus.NormalClosure, "view closed").ConfigureAwait(false);
                await owner.CancelAsync().ConfigureAwait(false);
                socket.Abort();
                await receive.ConfigureAwait(false);
            }
            static async Task SendAsync(WebSocket peer, FrontendViewFrame frame, CancellationToken cancellationToken)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, FrontendViewJsonContext.Default.FrontendViewFrame);
                await peer.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { view.Unsubscribe(channel); }
        return Results.Empty;
    });

    /// <summary>Serves the session's server-side turn queue snapshot (ADR 0025): the
    /// running item with its run id plus the pending items in run order, with texts.</summary>
    private Task HandleGetQueue(HttpContext context, string sessionId)
    {
        return GuardAsync(context, () => Task.FromResult(
            Results.Json(QueueSnapshot(sessionId), FrontendSessionJsonContext.Default.FrontendQueueSnapshot)));
    }

    /// <summary>Enqueues turn texts (1..64, all or nothing) behind the session's current
    /// work. Command cells stay client-orchestrated on the turn endpoint and are rejected
    /// here with a typed 400. The acceptance is a 202 with the assigned ids and positions,
    /// mirroring the turn endpoint's status shape.</summary>
    private async Task HandleEnqueueTurns(HttpContext context, string sessionId)
    {
        var request = await ReadJsonAsync(context, FrontendSessionJsonContext.Default.FrontendQueueEnqueueRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        FrontendQueueEnqueueResponse response;
        try
        {
            var submissions = request.Items is null ? [] : request.Items.Select(item =>
                item is null
                    ? throw new FrontendFailureException(FrontendErrors.InvalidRequest, "A queue item must be an object.")
                    : FrontendTurnSubmission.Create(item.Text, item.Input, _service.MaxInputCharacters)).ToArray();
            response = _turnQueue.EnqueueSubmissions(sessionId, submissions);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status202Accepted;
        await context.Response
            .WriteAsJsonAsync(response, FrontendSessionJsonContext.Default.FrontendQueueEnqueueResponse)
            .ConfigureAwait(false);
    }

    /// <summary>Removes one queued item; the running item is a typed 409 because clients
    /// cancel the run itself instead.</summary>
    private Task HandleDeleteQueuedItem(HttpContext context, string sessionId, string itemId)
    {
        return GuardAsync(context, () =>
        {
            _turnQueue.Remove(sessionId, itemId);
            return Task.FromResult(Results.NoContent());
        });
    }

    /// <summary>Clears every queued item; the running item is untouched and completes.</summary>
    private Task HandleClearQueue(HttpContext context, string sessionId)
    {
        return GuardAsync(context, () =>
        {
            _turnQueue.Clear(sessionId);
            return Task.FromResult(Results.NoContent());
        });
    }

    /// <summary>Resolves the session for a queue route (typed 404 / invalid id) and builds
    /// the full-state snapshot with texts.</summary>
    private FrontendQueueSnapshot QueueSnapshot(string sessionId)
    {
        _service.EnsureSessionResolved(sessionId);
        return _turnQueue.Snapshot(sessionId);
    }

    private async Task HandleCancel(HttpContext context, string runId)
    {
        await GuardAsync(context, async () =>
        {
            await _service.CancelRunAsync(runId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new FrontendCommandResponse("cancel requested"),
                FrontendCoreJsonContext.Default.FrontendCommandResponse);
        });
    }

    /// <summary>Delivers a REPL stdin answer announced by an <c>input.request</c> frame.
    /// A request that is no longer pending (already answered, run ended, or unknown id)
    /// is a typed 404, matching docs/contracts/web-frontend-protocol.md.</summary>
    private async Task HandleScopedInput(HttpContext context, string sessionId, string requestId)
    {
        if (!AgentSessionId.TryParse(sessionId, out var recipient))
        {
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest, "The session id is not valid.").ConfigureAwait(false);
            return;
        }

        var answer = await ReadJsonAsync(context, FrontendEventJsonContext.Default.FrontendInputAnswer).ConfigureAwait(false);
        if (answer is null) return;
        var failure = _inputRequests is { } requests
            ? requests.AnswerSession(recipient, requestId, answer.Action, answer.Value)
            : "request_not_pending";
        if (failure is not null)
        {
            await WriteErrorAsync(context, failure, "The request could not be answered.").ConfigureAwait(false);
            return;
        }

        await context.Response.WriteAsJsonAsync(
            new Dictionary<string, object?>(),
            FrontendCoreJsonContext.Default.DictionaryStringObject).ConfigureAwait(false);
    }

    private async Task HandleInput(HttpContext context, string requestId)
    {
        var request = await ReadJsonAsync(context, FrontendEventJsonContext.Default.FrontendInputAnswer)
            .ConfigureAwait(false);
        if (request is null) return;

        // The source-generated binder accepts JSON null even for the non-nullable
        // property; an empty string is the documented dismiss answer, null is not.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (request.Value is null)
        {
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest, "The input answer must carry a value.");
            return;
        }

        // Three consumers share one endpoint. The request-id prefix picks the owner before any
        // lookup, so an id can never cross-wire to the wrong registry; an unmatched id is the
        // documented 404.
        var completed = FrontendToolApprovalPresenter.OwnsRequestId(requestId)
            ? _toolApprovalPresenter?.TryCompleteInput(requestId, request.Action, request.Value) == true
            : requestId.StartsWith(FrontendElicitationPresenter.RequestIdPrefix, StringComparison.Ordinal)
                ? _elicitationPresenter.TryCompleteInput(requestId, request.Action, request.Value)
                : _service.TryCompleteInput(requestId, request.Value);
        if (!completed)
        {
            await WriteErrorAsync(
                context,
                FrontendErrors.NotFound,
                $"No pending input request matches '{requestId}'.");
            return;
        }

        await context.Response.WriteAsJsonAsync(
            new Dictionary<string, object?>(),
            FrontendCoreJsonContext.Default.DictionaryStringObject).ConfigureAwait(false);
    }

    /// <summary>Delivers an IDE request answer announced by an <c>ide.request</c> payload
    /// (ADR 0042 decision 1): the body carries exactly one of the request's value or its
    /// typed error. A request that is no longer pending — already answered, abandoned by a
    /// timed-out or cancelled tool call, replayed by a reconnecting frontend, or unknown —
    /// is a typed 404 that the answering frontend absorbs silently.</summary>
    private async Task HandleIdeAnswer(HttpContext context, string requestId)
    {
        var request = await ReadJsonAsync(context, FrontendEventJsonContext.Default.FrontendIdeAnswer)
            .ConfigureAwait(false);
        if (request is null) return;

        if (_ideRequests is null)
        {
            await WriteErrorAsync(
                context,
                FrontendErrors.NotFound,
                "The IDE request surface is not available in this host.");
            return;
        }

        if (request.Value is not null && request.Error is not null)
        {
            await WriteErrorAsync(
                context,
                FrontendErrors.InvalidRequest,
                "The IDE answer must carry exactly one of 'value' or 'error'.");
            return;
        }

        IdeRequestAnswer answer;
        if (request.Error is { } error)
        {
            if (string.IsNullOrWhiteSpace(error.Code) || string.IsNullOrWhiteSpace(error.Message))
            {
                await WriteErrorAsync(
                    context,
                    FrontendErrors.InvalidRequest,
                    "The IDE answer error must carry a code and a message.");
                return;
            }

            answer = IdeRequestAnswer.FromError(error.Code, error.Message);
        }
        else if (request.Value is { } value)
        {
            answer = IdeRequestAnswer.FromValue(value);
        }
        else
        {
            await WriteErrorAsync(
                context,
                FrontendErrors.InvalidRequest,
                "The IDE answer must carry exactly one of 'value' or 'error'.");
            return;
        }

        if (!_ideRequests.TryComplete(requestId, answer))
        {
            await WriteErrorAsync(
                context,
                FrontendErrors.NotFound,
                $"No pending ide request matches '{requestId}'.");
            return;
        }

        await context.Response.WriteAsJsonAsync(
            new Dictionary<string, object?>(),
            FrontendCoreJsonContext.Default.DictionaryStringObject).ConfigureAwait(false);
    }

    private async Task HandleCommand(HttpContext context)
    {
        var request = await ReadJsonAsync(context, FrontendCoreJsonContext.Default.FrontendCommandRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        try
        {
            var (markdown, _) = await _service.ExecuteCommandAsync(request.Text, null, context.RequestAborted)
                .ConfigureAwait(false);
            await context.Response.WriteAsJsonAsync(
                new FrontendCommandResponse(markdown, _service.DescribeSession().Id),
                FrontendCoreJsonContext.Default.FrontendCommandResponse).ConfigureAwait(false);
        }
        catch (MaieuticsCommandException exception)
        {
            await WriteErrorAsync(context, FrontendErrors.CommandError, exception.Message);
        }
    }

    /// <summary>Parses a route session id, or returns <see langword="null" /> when it is not
    /// a well-formed id (the caller decides whether that is fatal).</summary>
    private static AgentSessionId? ParseOptionalSessionId(string sessionId)
    {
        return Guid.TryParseExact(sessionId, "N", out var parsed) && parsed != Guid.Empty
            ? new AgentSessionId(parsed)
            : null;
    }

    private async Task HandleComplete(HttpContext context)
    {
        var request = await ReadJsonAsync(context, FrontendCoreJsonContext.Default.FrontendCompleteRequest)
            .ConfigureAwait(false);
        if (request is null) return;

        try
        {
            var completion = await _service.CompleteAsync(request, context.RequestAborted).ConfigureAwait(false);
            await context.Response.WriteAsJsonAsync(
                completion,
                FrontendCoreJsonContext.Default.FrontendCompleteResponse).ConfigureAwait(false);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message);
        }
    }

    private async Task HandleStatus(HttpContext context)
    {
        var sessionId = context.Request.Query["sessionId"].ToString();
        await GuardAsync(context, async () =>
            Results.Json(
                new FrontendStatusResponse(
                    await _service.CaptureStatusMarkdownAsync(
                            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                            context.RequestAborted)
                        .ConfigureAwait(false)),
                FrontendCoreJsonContext.Default.FrontendStatusResponse));
    }

    private async Task HandleObject(HttpContext context, string objectId)
    {
        // Object ids are content addresses in canonical lowercase hex; the store's paths are
        // case-sensitive, so normalize here instead of failing with an untyped 500 on the
        // uppercase form the route happily accepts.
        objectId = objectId.ToLowerInvariant();
        if (objectId.Length != 64 || objectId.Any(character => !Uri.IsHexDigit(character)))
        {
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest, "The object id is not valid.");
            return;
        }

        if (_objectStore is null || !_objectStore.Exists(objectId))
        {
            await WriteErrorAsync(context, FrontendErrors.NotFound, $"No object matches '{objectId}'.");
            return;
        }

        // Content-addressed objects are immutable: unconditional client caching is the
        // contract (same URL = same bytes forever).
        context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        await Results.Stream(_objectStore.Open(objectId), "application/octet-stream")
            .ExecuteAsync(context).ConfigureAwait(false);
    }

    private async Task HandleEvents(HttpContext context, string sessionId)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        long since = 0;
        if (context.Request.Query.TryGetValue("sinceSequence", out var rawSince) &&
            (!long.TryParse(rawSince, out since) || since < 0))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // The IDE capability announcement rides the upgrade request (ADR 0042 decision 2):
        // the events stream is half-duplex, so a query parameter beside `token` is the only
        // per-socket channel; it is per socket and cleared on disconnect.
        var ideAnnounced =
            context.Request.Query.TryGetValue("ide", out var rawIde) &&
            int.TryParse(rawIde, out var ideVersion) &&
            ideVersion == FrontendIdeSockets.Version;

        var images = _objectStore is not null && context.Request.Query["media"].ToString()
            .Split(',', StringSplitOptions.TrimEntries).Contains("image", StringComparer.Ordinal);
        var singleRunId = context.Request.Query.TryGetValue("runId", out var rawRun)
            ? rawRun.ToString()
            : null;
        Guid? resumeRunId = null;
        if (context.Request.Query.TryGetValue("resumeRunId", out var rawResume))
        {
            if (singleRunId is not null || !Guid.TryParseExact(rawResume.ToString(), "N", out var resume) ||
                resume == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            resumeRunId = resume;
        }
        // Events are per session: the addressed session need not be the foreground.
        if (!Guid.TryParseExact(sessionId, "N", out var addressedSession) || addressedSession == Guid.Empty)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!_service.SessionExists(sessionId))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.NotFound, $"No stored session matches '{sessionId}'."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        var profileChanges = _service.ObserveProfileChanges();
        FrontendSessionInfo helloSession = _service.DescribeSession(sessionId);

        // The socket, peer source, and send gate below are disposed when this handler returns.
        // Every closure that touches them — the announcer send, the hello and run.missing
        // writes, the queue flush, the frame loop, and the close write — is awaited inside the
        // handler, the announcer is withdrawn in the finally before the drain completes, and
        // only then does the using scope end. The analyzer cannot see that sequencing, so the
        // disposed-closure findings are suppressed for this handler's scope.
        // ReSharper disable AccessToDisposedClosure
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var peer = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            _lifetime.Token);
        // A WebSocket permits a single outstanding send, and this socket has three writers
        // that run on different flows: the run frame stream served below, its interleaved
        // queue flush, and the ide.push delegate the announce registration hands to
        // FrontendIdeSockets (a context-less tool invocation writes through it from
        // another request). Writes are serialized through this gate — the same discipline
        // the comm socket applies — because an unserialized second send faults the run
        // stream (the exception escapes ServeStreamAsync and this handler's catches) and
        // makes FrontendIdeSockets withdraw the announcer as if the socket had died.
        using var sendGate = new SemaphoreSlim(1, 1);
        async Task SendAsync(Func<Task> write, CancellationToken token)
        {
            await sendGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await write().ConfigureAwait(false);
            }
            finally
            {
                sendGate.Release();
            }
        }

        Guid? ideRegistration = ideAnnounced && _ideSockets is not null
            ? _ideSockets.Announce(sessionId, (frame, token) => SendAsync(() => SendFrameAsync(socket, frame, token), token))
            : null;
        _logger.LogDebug(
            "Events socket opened for session {SessionId} at {Path} (since {SinceSequence}, ide {IdeAnnounced}).",
            sessionId,
            LogText.Escape(context.Request.Path.ToUriComponent()),
            since,
            ideAnnounced);
        // Copied before the closure: the loop below rewrites `since` for later runs, and the
        // hello frame must pin the replay status of the socket as opened.
        var replayed = since > 0;
        await SendAsync(
            () => SendFrameAsync(
                socket,
                new FrontendEventFrame("hello", Session: helloSession, Replayed: replayed),
                peer.Token),
            peer.Token).ConfigureAwait(false);
        using var inputs = singleRunId is null && context.Request.Query["inputRequests"] == "1"
            ? _inputRequests?.Subscribe(new AgentSessionId(addressedSession))
            : null;
        var drain = DrainReceiveAsync(socket, peer.Token);
        // Producer waits stop independently of the receive transport, so acknowledging
        // a client close never requires aborting its WebSocket first.
        using var serving = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        using var metadataLifetime = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        async Task PumpTitleMetadataAsync()
        {
            var revision = helloSession.TitleRevision;
            try
            {
                while (!metadataLifetime.IsCancellationRequested)
                {
                    await _service.WaitForTitleChangeAsync(sessionId, revision, metadataLifetime.Token).ConfigureAwait(false);
                    var metadata = _service.DescribeSession(sessionId);
                    revision = metadata.TitleRevision;
                    await SendAsync(() => SendFrameAsync(socket,
                        new FrontendEventFrame("session.updated", Session: metadata), metadataLifetime.Token), metadataLifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (metadataLifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _logger.LogWarning("Session metadata socket failed for {SessionId} ({FailureType}).", sessionId, exception.GetType().Name);
                await peer.CancelAsync().ConfigureAwait(false);
            }
        }
        async Task PumpProfileMetadataAsync()
        {
            var last = new FrontendSessionProfile(helloSession.OverrideProfileId, helloSession.EffectiveProfileId);
            try
            {
                while (!metadataLifetime.IsCancellationRequested)
                {
                    using (var observe = CancellationTokenSource.CreateLinkedTokenSource(metadataLifetime.Token))
                    {
                        var sessionChange = profileChanges.Session.WaitAsync(observe.Token);
                        var configurationChange = profileChanges.Runtime.WaitAsync(observe.Token);
                        await (await Task.WhenAny(sessionChange, configurationChange).ConfigureAwait(false)).ConfigureAwait(false);
                        await observe.CancelAsync().ConfigureAwait(false);
                    }

                    profileChanges = _service.ObserveProfileChanges();
                    var current = _service.DescribeProfile(new AgentSessionId(addressedSession));
                    if (current == last) continue;
                    last = current;
                    await SendAsync(() => SendFrameAsync(socket, new FrontendEventFrame("session.profile_changed"),
                        metadataLifetime.Token), metadataLifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (metadataLifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _logger.LogWarning("Session profile socket failed for {SessionId} ({FailureType}).", sessionId, exception.GetType().Name);
                await peer.CancelAsync().ConfigureAwait(false);
            }
        }
        async Task PumpPlanMetadataAsync()
        {
            var revision = helloSession.Plan?.Revision ?? 0;
            try
            {
                while (!metadataLifetime.IsCancellationRequested)
                {
                    await _service.WaitForPlanChangeAsync(sessionId, revision, metadataLifetime.Token).ConfigureAwait(false);
                    var metadata = _service.DescribeSession(sessionId);
                    revision = metadata.Plan?.Revision ?? revision;
                    await SendAsync(() => SendFrameAsync(socket,
                        new FrontendEventFrame("session.updated", Session: metadata), metadataLifetime.Token), metadataLifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (metadataLifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _logger.LogWarning("Session plan socket failed for {SessionId} ({FailureType}).", sessionId, exception.GetType().Name);
                await peer.CancelAsync().ConfigureAwait(false);
            }
        }
        // History notifications are session-level and independent of the run a socket may be
        // serving: compaction and retention can happen between runs, so they ride this socket's
        // metadata path rather than any run's sequence.
        var historyFrames = singleRunId is null
            ? Channel.CreateBounded<FrontendEventFrame>(new BoundedChannelOptions(64)
            {
                SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest
            })
            : null;
        using var historySubscription = historyFrames is null
            ? null
            : _service.SubscribeHistory(
                sessionId,
                new FrontendHistoryObserver(
                    historyFrames.Writer,
                    new AgentSessionId(addressedSession),
                    () => _service.DescribeSession(sessionId).Context));
        async Task PumpHistoryAsync(Channel<FrontendEventFrame> frames)
        {
            try
            {
                await foreach (var frame in frames.Reader.ReadAllAsync(serving.Token).ConfigureAwait(false))
                    await SendAsync(() => SendFrameAsync(socket, frame, serving.Token), serving.Token)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (serving.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    "History socket ended for {SessionId} ({FailureType}).",
                    sessionId,
                    exception.GetType().Name);
            }
        }

        async Task PumpInputsAsync(AgentRequestRegistry.Subscription subscription)
        {
            try
            {
                await SendAsync(() => SendFrameAsync(socket,
                    new FrontendEventFrame("input.pending", Requests: subscription.Snapshot.Select(FrontendInputProjection.Request).ToArray()), serving.Token), serving.Token).ConfigureAwait(false);
                await foreach (var change in subscription.Changes.Reader.ReadAllAsync(serving.Token).ConfigureAwait(false))
                {
                    var frame = change.Request is { } request
                        ? FrontendInputProjection.Event(request)
                        : new FrontendEventFrame("input.resolved", RequestId: change.RequestId);
                    await SendAsync(() => SendFrameAsync(socket, frame, serving.Token), serving.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (serving.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _logger.LogDebug("Input request socket ended for {SessionId} ({FailureType}).", sessionId, exception.GetType().Name);
                await peer.CancelAsync().ConfigureAwait(false);
            }
        }

        var metadataPump = singleRunId is null ? PumpTitleMetadataAsync() : Task.CompletedTask;
        var planPump = singleRunId is null && _service.HasPlan ? PumpPlanMetadataAsync() : Task.CompletedTask;
        var profilePump = singleRunId is null && _service.HasProfileSelection ? PumpProfileMetadataAsync() : Task.CompletedTask;
        var inputPump = inputs is null ? Task.CompletedTask : PumpInputsAsync(inputs);
        var historyPump = historyFrames is null ? Task.CompletedTask : PumpHistoryAsync(historyFrames);
        try
        {
            if (singleRunId is not null)
            {
                if (!_service.TryGetRun(singleRunId, out var runStream) || runStream is null)
                {
                    await SendAsync(
                        () => SendFrameAsync(
                            socket,
                            new FrontendEventFrame("run.missing", RunId: singleRunId),
                            peer.Token),
                        peer.Token).ConfigureAwait(false);
                }
                else
                {
                    // A run-scoped socket has no queue wake. Keep that branch pending
                    // until cancellation rather than spinning on a completed no-op task.
                    await ServeStreamAsync(
                        socket,
                        SendAsync,
                        runStream,
                        since,
                        static token => Task.Delay(Timeout.InfiniteTimeSpan, token),
                        drain,
                        serving.Token, images).ConfigureAwait(false);
                }
            }
            else
            {
                var agentSession = new AgentSessionId(addressedSession);
                async Task LoseResumeCursorAsync(Guid runId)
                {
                    await SendAsync(
                        () => SendFrameAsync(socket,
                            new FrontendEventFrame("run.missing", RunId: runId.ToString("N")),
                            serving.Token),
                        serving.Token).ConfigureAwait(false);
                    since = 0;
                }

                if (resumeRunId is { } missing && !_service.TryGetLatestRun(agentSession, out _))
                {
                    await LoseResumeCursorAsync(missing).ConfigureAwait(false);
                    resumeRunId = null;
                }

                FrontendRunStream? previous = null;
                var queueVersion = 0L;

                // One full-state queue.updated when the version moved past the caller's
                // view; shared by the pre-serve flush and the run-frame interleaving.
                async Task FlushQueueAsync(CancellationToken token)
                {
                    var (frameSnapshot, latestQueueVersion) = _turnQueue.FrameSnapshot(sessionId);
                    if (latestQueueVersion == queueVersion) return;

                    queueVersion = latestQueueVersion;
                    _logger.LogTrace(
                        "Flushing queue.updated for session {SessionId} at version {QueueVersion}.",
                        sessionId,
                        queueVersion);
                    if (socket.State == WebSocketState.Open)
                        await SendAsync(
                            () => SendFrameAsync(
                                socket,
                                new FrontendEventFrame("queue.updated", Queue: frameSnapshot),
                                token),
                            token).ConfigureAwait(false);
                }

                // The pending run wait is carried across loop iterations instead of being
                // recreated each time. The announcements channel hands each item to exactly
                // one waiter, so an abandoned-but-still-pending wait stays queued ahead of a
                // freshly created one and takes the next announcement with it: the run would
                // never be served (a direct POST /turns run has no queue mutation to wake the
                // loop and recover it). One wait exists at a time; it is replaced only after
                // it completes.
                Task<FrontendRunStream>? pendingRunWait = null;
                while (!peer.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    // One wait race per loop iteration: a run wake serves that run exactly
                    // once (queue wakes never touch the `previous` tracking, so a run can
                    // neither be missed nor double-served); a queue wake writes one
                    // full-state queue.updated frame straight on the socket.
                    var runWait = pendingRunWait ??=
                        _service.WaitForRunAsync(agentSession, previous, serving.Token);
                    var queueWait = _turnQueue.WaitForChangeAsync(sessionId, queueVersion, serving.Token);
                    var settled = await Task.WhenAny(drain, queueWait, runWait).ConfigureAwait(false);
                    if (ReferenceEquals(settled, drain)) break;

                    // Flush queue state BEFORE serving a run: one worker transition fires
                    // both wakes (dequeue and announce), and clients need the queue frame
                    // to precede the run's own frames so they can map the new run id to
                    // its queued cell before text arrives. Comparing versions — not the
                    // wake winner — makes the order deterministic; a scheduling race here
                    // parked the frame behind a gated run on slow runners.
                    await FlushQueueAsync(peer.Token).ConfigureAwait(false);

                    if (ReferenceEquals(settled, runWait))
                    {
                        // The wait is consumed: the next iteration starts a fresh one against
                        // the run just served.
                        pendingRunWait = null;
                        var stream = await runWait.ConfigureAwait(false);
                        if (resumeRunId is { } resumed && resumed != stream.RunId.Value)
                            await LoseResumeCursorAsync(resumed).ConfigureAwait(false);

                        resumeRunId = null;
                        await ServeStreamAsync(
                            socket,
                            SendAsync,
                            stream,
                            since,
                            async token =>
                            {
                                await _turnQueue.WaitForChangeAsync(sessionId, queueVersion, token).ConfigureAwait(false);
                                await FlushQueueAsync(peer.Token).ConfigureAwait(false);
                            },
                            drain,
                            serving.Token, images).ConfigureAwait(false);
                        previous = stream;
                        // Replay offsets are per run; later runs stream live from their start.
                        since = 0;
                    }
                }

                // The loop ends with a wait possibly still outstanding (client disconnect or
                // host shutdown cancelled it). Observe it so a late fault cannot surface as an
                // unobserved task exception; its stream is not served — the socket is gone.
                DiscardPendingRunWait(pendingRunWait);
            }
        }
        catch (OperationCanceledException) when (peer.IsCancellationRequested)
        {
            // Host shutdown or client disconnect; the finally block closes the socket.
        }
        catch (WebSocketException)
        {
            // The peer vanished; nothing to deliver.
        }
        finally
        {
            await serving.CancelAsync().ConfigureAwait(false);
            await metadataLifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(metadataPump, planPump, profilePump, inputPump, historyPump).ConfigureAwait(false);
            if (ideRegistration is { } registration) _ideSockets?.Withdraw(sessionId, registration);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    // Cancelling the pending receive aborts the WebSocket transport.
                    // Send the close frame and let the peer acknowledge it first, under
                    // one budget for the send gate, close write, and receive drain.
                    using var closeBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await SendAsync(
                            () => socket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "stream ended",
                                closeBudget.Token),
                            closeBudget.Token).ConfigureAwait(false);
                        await drain.WaitAsync(closeBudget.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when
                        (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
                    {
                    }
                }
            }
            finally
            {
                await peer.CancelAsync().ConfigureAwait(false);
                await drain.ConfigureAwait(false);
                _logger.LogDebug("Events socket for session {SessionId} closed.", sessionId);
            }
        }
        // ReSharper restore AccessToDisposedClosure
    }

    /// <summary>Observes a run wait that was still pending when the events loop ended.
    /// Its run cannot be served (the socket is gone or the host is shutting down), and the
    /// wait is deliberately not awaited: at loop exit the peer token may not be cancelled
    /// yet, and blocking on an announcement that may never arrive would stall the socket's
    /// own teardown. The announcements channel it reads is never completed, so the wait
    /// cannot fault in practice — the continuation only ensures a late fault or cancellation
    /// is observed rather than left as an unobserved task exception.</summary>
    private static void DiscardPendingRunWait(Task<FrontendRunStream>? pendingRunWait)
    {
        if (pendingRunWait is null) return;

        _ = pendingRunWait.ContinueWith(
            static abandoned => _ = abandoned.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Sends the close frame with a bounded write: the events endpoint closes
    /// send-only (it never waits for the peer's handshake), but a dead socket must not
    /// hold the request's teardown open either.</summary>
    private static async Task CloseSocketOutputAsync(
        WebSocket socket,
        WebSocketCloseStatus closeStatus,
        string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.CloseOutputAsync(closeStatus, description, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when
            (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
        }
    }

    /// <summary>Closes a frontend WebSocket with a bounded handshake: a vanished or
    /// suspended peer can stall the close for a TCP-retransmit scale of time, and the
    /// wait must never consume the host's shutdown budget.</summary>
    private static async Task CloseSocketAsync(
        WebSocket socket,
        WebSocketCloseStatus closeStatus,
        string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.CloseAsync(closeStatus, description, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when
            (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
            // The peer vanished, the close lost the race with a concurrent close, or
            // the handshake overran its budget; the request ends either way.
        }
    }

    private async Task ServeStreamAsync(
        WebSocket socket,
        Func<Func<Task>, CancellationToken, Task> send,
        FrontendRunStream stream,
        long since,
        Func<CancellationToken, Task> flushQueueAsync,
        Task clientClosed,
        CancellationToken cancellationToken,
        bool images = false)
    {
        if (clientClosed.IsCompleted) return;
        var (initial, channel) = stream.Subscribe(since);
        // The run owns its pending waits independently of the socket receive: ending
        // replay must stop and join these waits without aborting the WebSocket.
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queueWake = Task.CompletedTask;
        var nextFrame = Task.FromResult(false);
        try
        {
            foreach (var frame in initial)
            {
                if (clientClosed.IsCompleted) return;
                // A tool may have answered or expired while its run is still active.
                if (frame is { Type: "input.request", RequestId: { } requestId } &&
                    FrontendToolApprovalPresenter.OwnsRequestId(requestId) &&
                    _toolApprovalPresenter?.IsPending(requestId) != true)
                    continue;
                await send(() => SendFrameAsync(socket, FrontendMediaProjection.Project(frame, images), cancellationToken), cancellationToken).ConfigureAwait(false);
            }

            // Queue frames must interleave with run frames, not defer behind the whole
            // run: a run parked at a gated provider once pinned a worker transition
            // (running) behind the park for the run's entire lifetime, and a client
            // gating on that frame starved with it. One WaitToReadAsync in flight,
            // raced against the queue wake, flushes every mutation's frame between
            // run frames instead of within one whole run. Exactly one queue wake is
            // armed at a time; when the run frame wins the race, the wake stays armed
            // for the next race (WaitForChangeAsync wakes are broadcasts, so the
            // armed task neither steals nor loses anything).
            queueWake = flushQueueAsync(waits.Token);
            nextFrame = channel.Reader.WaitToReadAsync(waits.Token).AsTask();
            while (true)
            {
                var settled = await Task.WhenAny(clientClosed, nextFrame, queueWake).ConfigureAwait(false);
                if (ReferenceEquals(settled, clientClosed)) break;
                if (ReferenceEquals(settled, queueWake))
                {
                    await queueWake.ConfigureAwait(false);
                    queueWake = flushQueueAsync(waits.Token);
                    continue;
                }

                if (!await nextFrame.ConfigureAwait(false)) break;

                nextFrame = channel.Reader.WaitToReadAsync(waits.Token).AsTask();
                while (channel.Reader.TryRead(out var frame))
                {
                    // Copied per iteration: `frame` is one variable across the loop, and the
                    // awaited send must pin the frame it was handed.
                    var currentFrame = frame;
                    await send(() => SendFrameAsync(socket, FrontendMediaProjection.Project(currentFrame, images), cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (queueWake.IsCompleted)
                    {
                        await queueWake.ConfigureAwait(false);
                        queueWake = flushQueueAsync(waits.Token);
                    }
                }
            }
        }
        catch (ChannelClosedException exception) when
            (exception.InnerException is FrontendRunStream.FrontendBackpressureException)
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await send(
                    () => CloseSocketAsync(
                        socket,
                        (WebSocketCloseStatus)1011,
                        "backpressure"),
                    cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await waits.CancelAsync().ConfigureAwait(false);
            stream.Unsubscribe(channel);
            try
            {
                await Task.WhenAll(queueWake, nextFrame).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (waits.IsCancellationRequested)
            {
            }
            catch (ChannelClosedException exception) when
                (exception.InnerException is FrontendRunStream.FrontendBackpressureException)
            {
            }
        }
    }

    /// <summary>
    ///     Serves the session-scoped full-duplex comm WebSocket (ADR 0024). The hello frame
    ///     carries the live-comm snapshot plus replay status; application frames are binary
    ///     codec frames wrapped in the 8-byte envelope sequence. All writes are serialized
    ///     through one gate because a WebSocket allows a single outstanding send: the
    ///     downlink loop and the uplink's error replies would otherwise race.
    /// </summary>
    private async Task HandleComms(HttpContext context, string sessionId)
    {
        if (_commRouter is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.NotFound, "The comm plane is not available."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        long since = 0;
        if (context.Request.Query.TryGetValue("sinceSeq", out var rawSince) &&
            (!long.TryParse(rawSince, out since) || since < 0))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Comms are per session (ADR 0024); the addressed session need not be the
        // foreground, but it must exist — planes are created on demand.
        if (!Guid.TryParseExact(sessionId, "N", out var commsSession) || commsSession == Guid.Empty)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!_service.SessionExists(sessionId))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.NotFound, $"No stored session matches '{sessionId}'."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        var plane = _commRouter.PlaneFor(sessionId);

        // Same lifecycle shape as the events socket: the socket, peer source, and send gate
        // are disposed after the finally has withdrawn the subscription, cancelled the peer,
        // awaited the uplink, and written the close frame — every closure below completes
        // inside that sequence. The disposed-closure findings are suppressed for this
        // handler's scope.
        // ReSharper disable AccessToDisposedClosure
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var peer = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            _lifetime.Token);
        using var sendGate = new SemaphoreSlim(1, 1);
        async Task SendAsync(Func<Task> write)
        {
            await sendGate.WaitAsync(peer.Token).ConfigureAwait(false);
            try
            {
                await write().ConfigureAwait(false);
            }
            finally
            {
                sendGate.Release();
            }
        }

        async Task CloseAsyncOutput(WebSocketCloseStatus status, string description)
        {
            // The close frame write is bounded like the events socket close: a dead
            // peer must not hold the connection's teardown open.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await SendAsync(() => socket.CloseOutputAsync(status, description, timeout.Token))
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when
                (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
            {
            }
        }

        // Subscribe before the hello so the snapshot and the replay are one coherent view:
        // an open published in between lands in both initial replay and live, folded by
        // comm id.
        var (initial, channel, truncated) = plane.Subscribe(since);
        var uplink = ServeCommUplinkAsync(socket, _commRouter, sessionId, SendAsync, peer.Token);
        try
        {
            await SendAsync(() => SendTextFrameAsync(
                socket,
                JsonSerializer.Serialize(
                    new FrontendCommHello(plane.SnapshotLive(), since > 0, truncated),
                    FrontendEventJsonContext.Default.FrontendCommHello),
                peer.Token)).ConfigureAwait(false);
            foreach (var record in initial)
            {
                var payload = record.Payload;
                await SendAsync(() => SendBinaryFrameAsync(socket, payload, peer.Token)).ConfigureAwait(false);
            }

            await foreach (var record in channel.Reader.ReadAllAsync(peer.Token).ConfigureAwait(false))
            {
                var framePayload = record.Payload;
                await SendAsync(() => SendBinaryFrameAsync(socket, framePayload, peer.Token)).ConfigureAwait(false);
            }
        }
        catch (ChannelClosedException exception) when
            (exception.InnerException is FrontendCommStream.FrontendCommBackpressureException)
        {
            // Send-only close: CloseAsync would wait on the close handshake while the
            // uplink task may still hold the socket's single outstanding receive.
            await CloseAsyncOutput((WebSocketCloseStatus)1011, "backpressure").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (peer.IsCancellationRequested)
        {
            // Host shutdown or client disconnect; the finally block closes the socket.
        }
        catch (WebSocketException)
        {
            // The peer vanished; nothing to deliver.
        }
        finally
        {
            plane.Unsubscribe(channel);
            await peer.CancelAsync().ConfigureAwait(false);
            await uplink.ConfigureAwait(false);
            await CloseAsyncOutput(WebSocketCloseStatus.NormalClosure, "stream ended").ConfigureAwait(false);
        }
        // ReSharper restore AccessToDisposedClosure
    }

    /// <summary>Reads uplink comm frames until the socket closes; the loop owns its own
    /// transport failures so a dead socket never faults into the handler's finally.
    /// Rejections are typed comm.error text frames, and a frontend-originated open is a
    /// policy close.</summary>
    private async Task ServeCommUplinkAsync(
        WebSocket socket,
        FrontendCommRouter router,
        string sessionId,
        Func<Func<Task>, Task> send,
        CancellationToken cancellationToken)
    {
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var payload = await ReplCommFrameReader
                    .ReadAsync(socket, cancellationToken)
                    .ConfigureAwait(false);
                if (payload is null) return;

                ReplCommMessage message;
                try
                {
                    // The client does not assign ordering; the server does.
                    message = FrontendCommEnvelope.Decode(payload).Message;
                }
                catch (Exception exception) when (exception is InvalidDataException or
                                                      JsonException or ArgumentOutOfRangeException or IndexOutOfRangeException)
                {
                    // Invariant 17: a malformed frame ends this connection with a typed
                    // close instead of crashing the receive loop.
                    await send(() => CloseSocketOutputAsync(
                        socket,
                        WebSocketCloseStatus.InvalidMessageType,
                        "comm frame is malformed")).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await router
                        .PushToReplAsync(sessionId, message, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (FrontendCommRejectException reject) when
                    (reject.Code == FrontendErrors.InvalidRequest)
                {
                    await send(() => CloseSocketOutputAsync(
                        socket,
                        WebSocketCloseStatus.PolicyViolation,
                        reject.Message)).ConfigureAwait(false);
                    return;
                }
                catch (FrontendCommRejectException reject)
                {
                    await send(() => SendTextFrameAsync(
                        socket,
                        JsonSerializer.Serialize(
                            new FrontendEventFrame("comm.error", Code: reject.Code, CommId: reject.CommId),
                            FrontendEventJsonContext.Default.FrontendEventFrame),
                        cancellationToken)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
            // The peer vanished; nothing to deliver.
        }
        catch (InvalidOperationException)
        {
            // A concurrent close won the race for the socket's single outstanding
            // operation; the connection is ending either way.
        }
    }

    private static async Task SendTextFrameAsync(
        WebSocket socket,
        string text,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        await socket
            .SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task SendBinaryFrameAsync(
        WebSocket socket,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        await socket
            .SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task DrainReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket
                    .ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrontendEventFrame, Lazy<byte[]>> _encodedFrames = new();

    private async Task SendFrameAsync(
        WebSocket socket,
        FrontendEventFrame frame,
        CancellationToken cancellationToken)
    {
        var payload = _encodedFrames.GetValue(frame, static item => new Lazy<byte[]>(() =>
        {
            var wire = item.TranscriptCallId is null || item.Type is "tool.finished" or "tool.presentation"
                ? item : item with { TranscriptCallId = null };
            return JsonSerializer.SerializeToUtf8Bytes(wire, FrontendEventJsonContext.Default.FrontendEventFrame);
        })).Value;
        await socket
            .SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Runs a handler, executes its result, and renders typed frontend and resource
    /// failures as protocol error bodies.</summary>
    private async Task GuardAsync(HttpContext context, Func<Task<IResult>> handler)
    {
        IResult result;
        try
        {
            result = await handler().ConfigureAwait(false);
        }
        catch (FrontendFailureException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message, exception.Diagnostics).ConfigureAwait(false);
            return;
        }
        catch (ResourceException exception)
        {
            await WriteErrorAsync(context, exception.Code, exception.Message).ConfigureAwait(false);
            return;
        }

        await result.ExecuteAsync(context).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadActorCallFrameAsync(HttpContext context)
    {
        if (context.Request.ContentType?.StartsWith(
                ActorWireProtocol.CallContentType,
                StringComparison.OrdinalIgnoreCase) != true)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteErrorAsync(
                context,
                FrontendErrors.InvalidRequest,
                "A binary Actor call frame is required.").ConfigureAwait(false);
            return null;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = ActorWireProtocol.MaximumFrameBytes;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            while (true)
            {
                var read = await context.Request.Body
                    .ReadAsync(chunk, context.RequestAborted)
                    .ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > ActorWireProtocol.MaximumFrameBytes)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (BadHttpRequestException exception) when
            (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }
    }

    private async Task<T?> ReadJsonAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            var request = await JsonSerializer
                .DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted)
                .ConfigureAwait(false);
            if (request is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteErrorAsync(context, FrontendErrors.InvalidRequest, "A JSON body is required.");
                return null;
            }

            return request;
        }
        catch (BadHttpRequestException exception) when
            (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteErrorAsync(context, FrontendErrors.InvalidRequest, "The request body is not valid JSON.");
            return null;
        }
    }

    /// <summary>
    ///     Renders one typed frontend failure as its JSON error response. Every rejected
    ///     request funnels through here, so this is also the single place a rejection is
    ///     recorded: without it a 4xx leaves no trace at all when the originating decision
    ///     point does not log. Kept at Debug — a client-caused rejection is diagnostic
    ///     detail, not an operator-visible anomaly; CI raises the Maieutics category to
    ///     Debug, where an unexplained 4xx would otherwise be undiagnosable. Rejections that
    ///     are anomalies worth seeing in production log at their own decision point.
    /// </summary>
    private async Task WriteErrorAsync(HttpContext context, string code, string message, FrontendRenderDiagnostic[]? diagnostics = null)
    {
        if (context.Response.HasStarted)
        {
            // The handler already began a response, so this error cannot reach the client:
            // the request ends with whatever was partially written.
            _logger.LogWarning(
                "Frontend route {Method} {Path} failed with {Code} after the response had started; the client received a partial response.",
                LogText.Escape(context.Request.Method),
                LogText.Escape(context.Request.Path.ToUriComponent()),
                code);
            return;
        }

        _logger.LogDebug(
            "Frontend route {Method} {Path} rejected with {Code}.",
            LogText.Escape(context.Request.Method),
            LogText.Escape(context.Request.Path.ToUriComponent()),
            code);

        context.Response.StatusCode = code switch
        {
            FrontendErrors.Busy or FrontendErrors.SessionNotActive or FrontendErrors.ConfigurationError
                or FrontendErrors.QueueFull or FrontendErrors.ItemRunning or
                "session_busy" or "session_has_children" or "turn_not_latest"
                => StatusCodes.Status409Conflict,
            FrontendErrors.NotFound or "request_not_pending" or "resource_not_found" or
                "workspace_checkpoint_not_found" => StatusCodes.Status404NotFound,
            "not_recipient" or "task_forbidden" or FrontendErrors.SubmissionDenied
                => StatusCodes.Status403Forbidden,
            "actor_grant_required" or "actor_grant_invalid" or "actor_forbidden"
                => StatusCodes.Status403Forbidden,
            "resource_invalid_uri" => StatusCodes.Status400BadRequest,
            "task_cancel_failed" => StatusCodes.Status502BadGateway,
            "task_plane_unavailable" => StatusCodes.Status503ServiceUnavailable,
            "task_ambiguous" => StatusCodes.Status409Conflict,
            "terminal_session_not_found" => StatusCodes.Status404NotFound,
            "terminal_plane_unavailable" => StatusCodes.Status503ServiceUnavailable,
            "terminal_input_denied" => StatusCodes.Status403Forbidden,
            "terminal_resize_denied" => StatusCodes.Status409Conflict,
            FrontendErrors.SkillUnknown => StatusCodes.Status404NotFound,
            FrontendErrors.McpPromptUnknown => StatusCodes.Status404NotFound,
            FrontendErrors.McpPromptUnavailable => StatusCodes.Status409Conflict,
            FrontendErrors.SkillBudgetExceeded => StatusCodes.Status413PayloadTooLarge,
            "render_unavailable" => StatusCodes.Status503ServiceUnavailable,
            "view_unavailable" => StatusCodes.Status503ServiceUnavailable,
            "mcp_reload_unavailable" => StatusCodes.Status503ServiceUnavailable,
            "render_busy" => StatusCodes.Status429TooManyRequests,
            "view_capacity" => StatusCodes.Status429TooManyRequests,
            "epoch_changed" or "content_revision_gap" or "history_snapshot_expired" or
                "plugin_declaration_changed" or "plugin_approval_unavailable" or
                "configuration_conflict" or
                "workspace_write_conflict" or "workspace_review_unavailable" or
                "workspace_checkpoint_conflict" or "workspace_checkpoint_incomplete" => StatusCodes.Status409Conflict,
            "workspace_already_assigned" => StatusCodes.Status409Conflict,
            "workspace_checkpoint_restore_failed" => StatusCodes.Status500InternalServerError,
            "workspace_read_forbidden" or "workspace_write_forbidden" or "instructions_write_forbidden" => StatusCodes.Status403Forbidden,
            "history_turn_too_large" or "plugin_declaration_too_large" or FrontendErrors.SubmissionTooLarge
                => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest
        };
        context.Response.ContentType = "application/json";
        await context.Response
            .WriteAsync(JsonSerializer.Serialize(
                    new FrontendError(code, message, diagnostics),
                    FrontendCoreJsonContext.Default.FrontendError),
                context.RequestAborted)
            .ConfigureAwait(false);
    }
}

/// <summary>
///     Publishes the discovery file once Kestrel has bound the frontend listener
///     (<see cref="IHostApplicationLifetime.ApplicationStarted" />) and tears the frontend
///     down ahead of the Kestrel shutdown window.
/// </summary>
internal sealed class FrontendHostedService(
    FrontendOptions options,
    BrowserFrontend browser,
    FrontendHost host,
    IHostApplicationLifetime lifetime,
    MaieuticsAgentSessionManager sessions,
    FrontendSessionService service,
    FrontendTurnQueue queue,
    FrontendCommRouter comms,
    ILogger<FrontendHostedService> logger) : IHostedService
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.SessionReleased += Release;
        lifetime.ApplicationStarted.Register(() => _started.TrySetResult());
        _ = PublishDiscoveryAsync();
        lifetime.ApplicationStopping.Register(() =>
        {
            host.BeginShutdown();
            options.DeleteDiscoveryFile();
        });
        return Task.CompletedTask;
    }

    private void Release(AgentSessionId id, bool deleted)
    {
        service.ForgetSessionState(id.ToString(), deleted);
        queue.Forget(id);
        if (deleted) comms.Forget(id.ToString());
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.SessionReleased -= Release;
        return Task.CompletedTask;
    }

    private async Task PublishDiscoveryAsync()
    {
        try
        {
            await _started.Task.ConfigureAwait(false);
            var browserLink = options.BrowserEnabled ? browser.IssueLaunchLink() : null;
            options.WriteDiscoveryFile();
            if (browserLink is not null)
            {
                // Deliberate credential delivery to the launching user, never a diagnostic log.
                await Console.Out.WriteLineAsync($"Maieutics browser: {browserLink}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"Browser discovery (private): {options.DiscoveryFile}").ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Could not publish the frontend discovery file; stopping the host.");
            lifetime.StopApplication();
        }
    }
}

/// <summary>Fallback presenter sink used when the host is composed without an elicitation
/// presenter (tests, tools-only frontends): nothing is ever pending, so every elicitation
/// answer 404s at the input endpoint and the MCP side answers cancel.</summary>
file sealed class NoFramesPublisher : IFrontendSessionFramePublisher
{
    internal static readonly NoFramesPublisher Instance = new();

    public bool TryPublishPresentation(AgentSessionId sessionId, string type, JsonElement data)
    {
        return false;
    }
}
