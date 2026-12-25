using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Processes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Maieutics.Mcp;

internal delegate ValueTask<IClientTransport> McpClientTransportFactory(
    McpServerDefinition definition,
    ILoggerFactory loggerFactory,
    CancellationToken cancellationToken);

internal enum McpServerTransportKind
{
    Stdio,
    Http
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(StdioMcpTransportDefinition), "stdio")]
[JsonDerivedType(typeof(HttpMcpTransportDefinition), "http")]
internal abstract record McpTransportDefinition
{
    internal abstract McpServerTransportKind Kind { get; }
}

internal sealed record StdioMcpTransportDefinition(
    [property: JsonPropertyName("command")]
    string Command,
    [property: JsonPropertyName("args")] IReadOnlyList<string>? Arguments = null,
    [property: JsonPropertyName("workingDirectory")]
    string? WorkingDirectory = null,
    [property: JsonPropertyName("env")] IReadOnlyDictionary<string, string?>? EnvironmentVariables = null)
    : McpTransportDefinition
{
    internal override McpServerTransportKind Kind => McpServerTransportKind.Stdio;
}

internal sealed record HttpMcpTransportDefinition(
    [property: JsonPropertyName("url")] Uri Endpoint,
    [property: JsonPropertyName("headers")]
    IReadOnlyDictionary<string, string>? Headers = null)
    : McpTransportDefinition
{
    internal override McpServerTransportKind Kind => McpServerTransportKind.Http;
}

internal sealed record McpServerDefinition(
    string Id,
    McpTransportDefinition Transport,
    TimeSpan InitializationTimeout,
    TimeSpan RequestTimeout,
    TimeSpan ShutdownTimeout,
    TimeSpan ConnectionTimeout,
    bool RootsEnabled,
    bool ElicitationEnabled,
    string GenerationKey)
{
    internal static string CreateGenerationKey(
        McpTransportDefinition transport,
        TimeSpan initializationTimeout,
        TimeSpan requestTimeout,
        TimeSpan shutdownTimeout,
        TimeSpan connectionTimeout,
        bool rootsEnabled,
        bool elicitationEnabled)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void Add(string? value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BitConverter.TryWriteBytes(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Add(transport.Kind.ToString());
        switch (transport)
        {
            case StdioMcpTransportDefinition stdio:
                Add(stdio.Command);
                foreach (var argument in stdio.Arguments ?? []) Add(argument);

                Add(stdio.WorkingDirectory);
                foreach (var pair in (stdio.EnvironmentVariables ?? new Dictionary<string, string?>())
                         .OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                {
                    Add(pair.Key);
                    Add(pair.Value);
                }

                break;

            case HttpMcpTransportDefinition http:
                Add(http.Endpoint.AbsoluteUri);
                foreach (var pair in (http.Headers ?? new Dictionary<string, string>())
                         .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    Add(pair.Key);
                    Add(pair.Value);
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(transport),
                    transport,
                    "Unknown transport definition.");
        }

        Add(initializationTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        Add(requestTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        Add(shutdownTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        Add(connectionTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        Add(rootsEnabled ? "roots" : string.Empty);
        Add(elicitationEnabled ? "elicitation" : string.Empty);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

internal sealed class McpServerGeneration
{
    /// <summary>First reconnect wait after the live connection drops; each failed attempt
    /// doubles it up to <see cref="MaximumReconnectDelay"/>. Internal so tests advancing a
    /// fake time provider step past exactly this wait.</summary>
    internal static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly McpServerDefinition _definition;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IReadOnlySet<string>? _reservedToolNames;
    private readonly List<Task> _retiredConnections = [];
    private readonly TimeProvider _timeProvider;
    private readonly McpClientTransportFactory _transportFactory;
    private readonly IMcpWorkspaceRootsSource? _rootsSource;
    private readonly McpElicitationCoordinator? _elicitationCoordinator;
    private readonly IMcpToolSurfaceAdjuster? _toolSurfaceAdjuster;
    private McpConnectionGeneration? _current;
    private TimeSpan? _nextReconnectDelay;
    private Task? _retirement;
    private Task _supervisor = Task.CompletedTask;

    // Internal test observability: one refresh attempt of the live connection has finished
    // (applied, failed closed, or rejected). The counter is the waited fact; the source is
    // swapped per finished attempt so waiters wake without polling (same shape as
    // MaieuticsRuntimeConfiguration's reload signals).
    private long _refreshApplications;
    private TaskCompletionSource _refreshApplication = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Internal test observability for virtual time: the reconnect wait is registered with the
    // injected time provider before ReconnectDelayRegistered completes, so advancing a fake
    // clock past the pending delay once the signal completed is guaranteed to fire the wait,
    // and a reconnection is reported only in the same locked section that installs the
    // replacement. Both completions and the properties' per-read swaps run under the gate,
    // so a reader either observes the completed task or hands the completer the fresh source;
    // a completed task is replaced on the next read (one await observes one occurrence).
    private TaskCompletionSource _reconnectDelayRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Internal test observability: completes when the supervisor's reconnect wait
    /// has been registered with the time provider. Capture a read before disconnecting the
    /// live connection to await exactly that cycle's registration.</summary>
    internal Task ReconnectDelayRegistered
    {
        get
        {
            lock (_gate)
            {
                if (_reconnectDelayRegistered.Task.IsCompleted)
                    _reconnectDelayRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _reconnectDelayRegistered.Task;
            }
        }
    }

    /// <summary>Internal test observability: completes when a reconnected replacement
    /// connection has been installed — the same locked transition that clears the pending
    /// reconnect delay — so a test awaits reconnection deterministically instead of polling
    /// <see cref="GetInfo"/>. Capture a read before the disconnect that starts the cycle.</summary>
    internal Task Reconnected
    {
        get
        {
            lock (_gate)
            {
                if (_reconnected.Task.IsCompleted)
                    _reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _reconnected.Task;
            }
        }
    }

    private McpServerGeneration(
        McpServerDefinition definition,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        McpClientTransportFactory transportFactory,
        IReadOnlySet<string>? reservedToolNames,
        IMcpWorkspaceRootsSource? rootsSource,
        McpElicitationCoordinator? elicitationCoordinator,
        McpConnectionGeneration connection,
        IMcpToolSurfaceAdjuster? toolSurfaceAdjuster = null)
    {
        _definition = definition;
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider;
        _transportFactory = transportFactory;
        _reservedToolNames = reservedToolNames;
        _rootsSource = rootsSource;
        _elicitationCoordinator = elicitationCoordinator;
        _logger = loggerFactory.CreateLogger($"Maieutics.Mcp.{definition.Id}");
        _toolSurfaceAdjuster = toolSurfaceAdjuster;
        _current = connection;
    }

    internal string Id => _definition.Id;

    internal string GenerationKey => _definition.GenerationKey;

    internal static async Task<McpServerGeneration> CreateAsync(
        McpServerDefinition definition,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        McpClientTransportFactory? transportFactory = null,
        IReadOnlySet<string>? reservedToolNames = null,
        IMcpWorkspaceRootsSource? rootsSource = null,
        IMcpElicitationPresenter? elicitationPresenter = null,
        IMcpToolSurfaceAdjuster? toolSurfaceAdjuster = null,
        EffectivePolicy? policy = null)
    {
        // The default transport factory spawns the server child itself, so it renders the
        // owning scope's policy for every launch — the run gate judges the command and the
        // child environment comes from the policy's env grants — instead of silently
        // authorizing with an empty default (AGENTS.md invariant 19, ADR 0018 §7). An injected
        // factory owns that decision; when no scope policy was supplied, the default policy
        // (unrestricted run, ADR 0018 §7 decision 2) applies.
        var effectivePolicy = policy ?? EffectivePolicy.Default;
        transportFactory ??= (serverDefinition, factoryLogger, factoryToken) =>
            CreateTransportAsync(serverDefinition, factoryLogger, factoryToken, effectivePolicy);
        var coordinator = elicitationPresenter is not null || (definition.RootsEnabled && rootsSource is not null)
            ? new McpElicitationCoordinator(
                elicitationPresenter,
                loggerFactory.CreateLogger($"Maieutics.Mcp.{definition.Id}"))
            : null;
        var connection = await CreateConnectionAsync(
            definition,
            loggerFactory,
            transportFactory,
            cancellationToken,
            reservedToolNames,
            rootsSource,
            coordinator,
            toolSurfaceAdjuster).ConfigureAwait(false);
        var generation = new McpServerGeneration(
            definition,
            loggerFactory,
            timeProvider,
            transportFactory,
            reservedToolNames,
            rootsSource,
            coordinator,
            connection,
            toolSurfaceAdjuster);
        generation._supervisor = generation.SuperviseAsync();
        return generation;
    }

    internal McpServerLease? TryAcquire()
    {
        lock (_gate)
        {
            if (_retirement is not null || _current is null || _current.Client.Completion.IsCompleted) return null;

            return _current.Acquire();
        }
    }

    internal MaieuticsMcpServerInfo GetInfo()
    {
        lock (_gate)
        {
            if (_current is not { Client.Completion.IsCompleted: false } connection)
                return new MaieuticsMcpServerInfo(
                    _definition.Id,
                    _definition.Transport.Kind.ToString(),
                    MaieuticsMcpServerState.Reconnecting,
                    _nextReconnectDelay,
                    []);
            var tools = connection.GetToolInfo();
            return new MaieuticsMcpServerInfo(
                _definition.Id,
                _definition.Transport.Kind.ToString(),
                tools.Any(static tool => !tool.Available)
                    ? MaieuticsMcpServerState.Degraded
                    : MaieuticsMcpServerState.Connected,
                null,
                tools);
        }
    }

    /// <summary>The server's resource catalog snapshot; empty while reconnecting or
    /// when the server does not implement the resources capability.</summary>
    internal McpResourceCatalog GetResourceCatalog()
    {
        lock (_gate)
        {
            return _current is { Client.Completion.IsCompleted: false } connection
                ? connection.GetResourceCatalog()
                : McpResourceCatalog.Empty;
        }
    }

    /// <summary>The server's prompt catalog snapshot; empty while reconnecting or when
    /// the server does not implement the prompts capability (ADR 0041) — the
    /// tools/resources precedent: no last-known-good is retained across a connection
    /// loss.</summary>
    internal McpPromptCatalog GetPromptCatalog()
    {
        lock (_gate)
        {
            return _current is { Client.Completion.IsCompleted: false } connection
                ? connection.GetPromptCatalog()
                : McpPromptCatalog.Empty;
        }
    }

    /// <summary>Gets one prompt from the live connection under the request timeout
    /// (ADR 0041 decision 3), the ReadResourceAsync shape on the third consumer face.
    /// Throws <see cref="ResourceException"/> (<c>resource_provider_unavailable</c>-style,
    /// code <c>mcp_prompt_unavailable</c>) while no connection is active; transport and
    /// server-side failures surface as <see cref="McpException"/> for the caller's typed
    /// mapping.</summary>
    internal async Task<GetPromptResult> GetPromptAsync(
        string name,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken)
    {
        McpConnectionGeneration connection;
        lock (_gate)
        {
            if (_current is not { Client.Completion.IsCompleted: false } live)
                throw new ResourceException(
                    "mcp_prompt_unavailable",
                    $"MCP server '{_definition.Id}' is reconnecting; its prompts are temporarily unavailable.");

            connection = live;
        }

        return await connection.GetPromptAsync(name, arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one resource through the live connection under the request
    /// timeout. Throws <see cref="ResourceException"/> with
    /// <c>resource_provider_unavailable</c> while no connection is active; transport
    /// failures surface as <see cref="McpException"/>.</summary>
    internal Task<ImmutableArray<ResourceContents>> ReadResourceAsync(
        string uri,
        CancellationToken cancellationToken) =>
        ReadResourceAsync(uri, sessionId: null, cancellationToken);

    internal async Task<ImmutableArray<ResourceContents>> ReadResourceAsync(
        string uri,
        AgentSessionId? sessionId,
        CancellationToken cancellationToken)
    {
        McpConnectionGeneration connection;
        lock (_gate)
        {
            if (_current is not { Client.Completion.IsCompleted: false } live)
                throw new ResourceException(
                    "resource_provider_unavailable",
                    $"MCP server '{_definition.Id}' is reconnecting; its resources are temporarily unavailable.");

            connection = live;
        }

        string? workspaceRoot = null;
        if (sessionId is { } addressedSession && _rootsSource is not null)
        {
            try
            {
                workspaceRoot = _rootsSource.ResolveRequiredRootPath(addressedSession);
            }
            catch (InvalidOperationException exception)
            {
                throw new ResourceException("workspace_unavailable", exception.Message);
            }
        }

        AgentToolCallId? attributionCallId = null;
        if (sessionId is { } callerSession && _elicitationCoordinator is not null)
        {
            attributionCallId = AgentToolCallId.Create();
            _elicitationCoordinator.RegisterCall(attributionCallId.Value, callerSession, context: null, workspaceRoot);
        }

        try
        {
            await connection.NotifyRootsChangedIfNeededAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_definition.RequestTimeout);
            var result = await connection.Client.ReadResourceAsync(
                new ReadResourceRequestParams { Uri = uri },
                timeout.Token).ConfigureAwait(false);
            return [.. result.Contents];
        }
        finally
        {
            if (attributionCallId is { } callId)
                _elicitationCoordinator?.UnregisterCall(callId);
        }
    }

    /// <summary>Re-projects the tool surface over the live connection without
    /// reconnecting: the adjustment chain changed (ADR 0034), so the next refresh
    /// re-lists tools and applies the new projection.</summary>
    internal void RequestToolRefresh()
    {
        lock (_gate)
        {
            _current?.RequestToolRefresh();
        }
    }

    /// <summary>How many refresh attempts of the live connection have finished — applied,
    /// failed closed, or rejected. Internal test observability: capture it before triggering a
    /// refresh and pass it to <see cref="WaitForToolRefreshApplicationAsync"/>.</summary>
    internal long ToolRefreshApplications => Interlocked.Read(ref _refreshApplications);

    /// <summary>Internal test observability: waits until at least one more live-connection
    /// refresh attempt has finished since <paramref name="afterApplications"/> — the same
    /// transition that replaced (or deliberately kept) the exposed tool surface — so a test can
    /// await the refresh's effect instead of polling the adjuster invocation count. The wait
    /// wakes per finished attempt and re-checks the counter; a rejected attempt counts too, so
    /// the wait cannot hang on a refresh the server refused.</summary>
    internal async Task WaitForToolRefreshApplicationAsync(
        long afterApplications,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task signal;
            lock (_gate)
            {
                if (Interlocked.Read(ref _refreshApplications) > afterApplications) return;

                signal = _refreshApplication.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Records one finished refresh attempt and wakes its waiters. Called by the
    /// supervisor after a refresh attempt returned (its catch paths included), outside the
    /// gate.</summary>
    private void RecordRefreshApplication()
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            Interlocked.Increment(ref _refreshApplications);
            signal = _refreshApplication;
            _refreshApplication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.TrySetResult();
    }

    internal Task Retire()
    {
        TaskCompletionSource? completion = null;
        Task result;
        lock (_gate)
        {
            if (_retirement is null)
            {
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _retirement = completion.Task;
            }

            result = _retirement;
        }

        if (completion is not null) _ = CompleteRetirementAsync(completion);

        return result;
    }

    private async Task CompleteRetirementAsync(TaskCompletionSource completion)
    {
        try
        {
            await RetireCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task RetireCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _supervisor.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }

        McpConnectionGeneration? connection;
        Task[] retired;
        lock (_gate)
        {
            connection = _current;
            _current = null;
            retired = _retiredConnections.ToArray();
        }

        var currentRetirement = connection?.Retire() ?? Task.CompletedTask;
        await Task.WhenAll(retired.Append(currentRetirement)).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task SuperviseAsync()
    {
        var reconnectDelay = InitialReconnectDelay;
        while (!_lifetime.IsCancellationRequested)
        {
            McpConnectionGeneration? connection;
            lock (_gate)
            {
                connection = _current;
            }

            if (connection is not null)
            {
                using var refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                var refreshWait = connection.WaitForRefreshAsync(refreshCancellation.Token).AsTask();
                var completed = await Task.WhenAny(connection.Client.Completion, refreshWait).ConfigureAwait(false);
                if (completed == refreshWait)
                {
                    if (!await refreshWait.ConfigureAwait(false)) break;

                    connection.DrainRefreshSignals();
                    try
                    {
                        await connection.RefreshToolsAsync(_lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(
                            "MCP server {ServerId} rejected a tool-list refresh ({FailureType}); the previous tool list remains active.",
                            _definition.Id,
                            exception.GetType().Name);
                    }

                    // The attempt finished: its surface change (or deliberate keep) is visible
                    // to later acquisitions, so waiters on the refresh signal may proceed.
                    RecordRefreshApplication();
                    continue;
                }

                await refreshCancellation.CancelAsync().ConfigureAwait(false);
                try
                {
                    await refreshWait.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (refreshCancellation.IsCancellationRequested)
                {
                }

                var details = await connection.Client.Completion.ConfigureAwait(false);
                lock (_gate)
                {
                    if (ReferenceEquals(_current, connection))
                    {
                        _current = null;
                        _retiredConnections.Add(connection.Retire());
                    }
                }

                _logger.LogWarning(
                    "MCP server {ServerId} disconnected ({FailureType}); its tools are unavailable until reconnection.",
                    _definition.Id,
                    details.Exception?.GetType().Name ?? "Closed");
            }

            lock (_gate)
            {
                _nextReconnectDelay = reconnectDelay;
            }

            // The wait rides the injected time provider (a fake clock in tests advances past
            // it) with unchanged lifetime-token cancellation. The wait is registered before
            // ReconnectDelayRegistered fires — Task.Delay creates the provider timer before
            // returning — so advancing a fake clock past the delay after the signal is
            // guaranteed to fire this wait rather than race its registration.
            Task reconnectWait = Task.Delay(reconnectDelay, _timeProvider, _lifetime.Token);
            lock (_gate)
            {
                _reconnectDelayRegistered.TrySetResult();
            }

            try
            {
                await reconnectWait.ConfigureAwait(false);
                var replacement = await CreateConnectionAsync(
                    _definition,
                    _loggerFactory,
                    _transportFactory,
                    _lifetime.Token,
                    _reservedToolNames,
                    _rootsSource,
                    _elicitationCoordinator,
                    _toolSurfaceAdjuster).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_retirement is null)
                    {
                        _current = replacement;
                        _nextReconnectDelay = null;
                    }
                    else
                    {
                        _retiredConnections.Add(replacement.Retire());
                    }

                    _reconnected.TrySetResult();
                }

                reconnectDelay = InitialReconnectDelay;
                _logger.LogInformation("Reconnected MCP server {ServerId}.", _definition.Id);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "Could not reconnect MCP server {ServerId} ({FailureType}); another attempt will be made.",
                    _definition.Id,
                    exception.GetType().Name);
                reconnectDelay = TimeSpan.FromTicks(Math.Min(
                    checked(reconnectDelay.Ticks * 2),
                    MaximumReconnectDelay.Ticks));
            }
        }
    }

    private static async Task<McpConnectionGeneration> CreateConnectionAsync(
        McpServerDefinition definition,
        ILoggerFactory loggerFactory,
        McpClientTransportFactory transportFactory,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? reservedToolNames,
        IMcpWorkspaceRootsSource? rootsSource = null,
        McpElicitationCoordinator? elicitationCoordinator = null,
        IMcpToolSurfaceAdjuster? toolSurfaceAdjuster = null)
    {
        var refreshSignals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        var handlers = new McpClientHandlers
        {
            NotificationHandlers =
            [
                new KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>(
                    NotificationMethods.ToolListChangedNotification,
                    (_, _) =>
                    {
                        refreshSignals.Writer.TryWrite(0);
                        return ValueTask.CompletedTask;
                    }),
                new KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>(
                    NotificationMethods.ResourceListChangedNotification,
                    (_, _) =>
                    {
                        refreshSignals.Writer.TryWrite(0);
                        return ValueTask.CompletedTask;
                    }),
                new KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>(
                    NotificationMethods.PromptListChangedNotification,
                    (_, _) =>
                    {
                        refreshSignals.Writer.TryWrite(0);
                        return ValueTask.CompletedTask;
                    })
            ]
        };
        // Roots are deprecated by SEP-2577 as of the 2026-07-28 revision (12-month window) but
        // remain how today's installed filesystem-style servers learn their operating boundary;
        // we adopt the surface for the transition and revisit when the replacement stabilizes
        // (ADR 0029 decision 2).
#pragma warning disable MCP9005
        if (definition.RootsEnabled && rootsSource is not null)
        {
            // Capability follows handler presence (ADR 0029 decision 1): a server that never
            // opted into roots sees no roots capability and must not ask.
            handlers.RootsHandler = (_, token) => BuildRootsAsync(rootsSource, elicitationCoordinator, token);
        }
#pragma warning restore MCP9005
        if (definition.ElicitationEnabled && elicitationCoordinator is { IsEnabled: true })
        {
            handlers.ElicitationHandler = (request, token) =>
                elicitationCoordinator.HandleElicitationAsync(
                    definition.Id,
                    request ?? new ElicitRequestParams { Message = string.Empty },
                    token);
        }

        var clientOptions = new McpClientOptions
        {
            InitializationTimeout = definition.InitializationTimeout,
            Handlers = handlers
        };

        var transport = await transportFactory(definition, loggerFactory, cancellationToken).ConfigureAwait(false);
        var client = await McpClient.CreateAsync(
            transport,
            clientOptions,
            loggerFactory,
            cancellationToken).ConfigureAwait(false);
        var connection = new McpConnectionGeneration(
            client,
            definition,
            refreshSignals,
            reservedToolNames,
            loggerFactory.CreateLogger($"Maieutics.Mcp.{definition.Id}"),
            elicitationCoordinator,
            toolSurfaceAdjuster,
            rootsSource);
        try
        {
            connection.StartSubscriptionListener();
            await connection.RefreshToolsAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.Retire().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Answers a roots query with the active attributed caller's workspace root
    /// (ADR 0029 decision 2); ambiguous cross-workspace concurrency or an unbound call yields
    /// an empty result, never leaking another workspace's root.</summary>
#pragma warning disable MCP9005
    private static ValueTask<ListRootsResult> BuildRootsAsync(
        IMcpWorkspaceRootsSource rootsSource,
        McpElicitationCoordinator? attribution,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? rootPath = null;
        if (attribution is not null)
        {
            if (attribution.TryAttributeWorkspaceRoot(out var attributedRoot, out var ambiguous))
                rootPath = attributedRoot;
            else if (ambiguous)
                return ValueTask.FromResult(new ListRootsResult { Roots = [] });
        }

        rootPath ??= rootsSource.GetRootPath();

        if (string.IsNullOrWhiteSpace(rootPath))
            return ValueTask.FromResult(new ListRootsResult { Roots = [] });

        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            if (!Directory.Exists(fullPath))
                return ValueTask.FromResult(new ListRootsResult { Roots = [] });

            var name = Path.GetFileName(fullPath);
            var root = new Root
            {
                Uri = new Uri(fullPath).AbsoluteUri,
                Name = string.IsNullOrEmpty(name) ? fullPath : name
            };
            return ValueTask.FromResult(new ListRootsResult { Roots = [root] });
        }
        catch (Exception exception) when (exception is ArgumentException or UriFormatException or IOException)
        {
            return ValueTask.FromResult(new ListRootsResult { Roots = [] });
        }
    }
#pragma warning restore MCP9005

    private static ValueTask<IClientTransport> CreateTransportAsync(
        McpServerDefinition definition,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken,
        EffectivePolicy policy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IClientTransport transport = definition.Transport switch
        {
            StdioMcpTransportDefinition stdio => CreateStdioTransport(
                definition.Id,
                stdio,
                definition.ShutdownTimeout,
                loggerFactory,
                policy),
            HttpMcpTransportDefinition http => CreateHttpTransport(
                definition.Id,
                http,
                definition.ConnectionTimeout,
                loggerFactory),
            _ => throw new ArgumentOutOfRangeException(
                nameof(definition),
                definition.Transport,
                "Unknown transport definition.")
        };
        return ValueTask.FromResult(transport);
    }

    /// <summary>The MCP child's declared increment over the shared general-start allowlist
    /// (<see cref="ProcessEnvironment"/>): the names the MCP SDK's curated list forwarded on
    /// top of it, kept so servers relying on them keep working. It never widens the policy —
    /// <see cref="ProcessEnvironment.Capture(EffectivePolicy, IReadOnlyList{string})"/> still
    /// defers to an explicit env allowlist and always applies env denials.</summary>
    private static readonly IReadOnlyList<string> EnvironmentAllowlistDelta =
        OperatingSystem.IsWindows()
            ? ["PROCESSOR_ARCHITECTURE", "PROGRAMFILES", "SYSTEMDRIVE", "USERNAME"]
            : ["LOGNAME", "SHELL", "USER"];

    private static StdioClientTransport CreateStdioTransport(
        string id,
        StdioMcpTransportDefinition transport,
        TimeSpan shutdownTimeout,
        ILoggerFactory loggerFactory,
        EffectivePolicy policy)
    {
        // The MCP server child is a general process start (AGENTS.md invariant 19, ADR 0018
        // §7): the owning scope's policy is rendered before the child is spawned — the command
        // is judged by the shared run gate (Maieutics.Processes) and the environment comes from
        // the policy's env grants through the shared allowlist with the MCP increment declared
        // above, not from the MCP SDK's curated list. The server's own declared env entries are
        // applied on top, exactly as before.
        EnsureCommandAllowed(transport.Command, policy);
        var environment = new Dictionary<string, string?>(
            ProcessEnvironment.Capture(policy, EnvironmentAllowlistDelta),
            StringComparer.Ordinal);
        foreach (var pair in transport.EnvironmentVariables ?? new Dictionary<string, string?>(StringComparer.Ordinal))
            environment[pair.Key] = pair.Value;

        return new StdioClientTransport(
            new StdioClientTransportOptions
            {
                Name = id,
                Command = transport.Command,
                Arguments = [.. transport.Arguments ?? []],
                WorkingDirectory = transport.WorkingDirectory,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = environment,
                ShutdownTimeout = shutdownTimeout
            },
            loggerFactory);
    }

    /// <summary>Rejects an MCP server command when the policy restricts <c>run</c>; the default
    /// policy leaves it unrestricted (ADR 0018 §7, Phase 6). The verdict comes from the shared
    /// general-start gate (Maieutics.Processes), so terminal and MCP server children judge
    /// alike. Internal so tests can exercise the check directly.</summary>
    internal static void EnsureCommandAllowed(string command, EffectivePolicy policy)
    {
        if (RunGrant.Allows(policy, command))
            return;

        throw new ArgumentException(
            $"The MCP server command '{command}' is not permitted by the effective policy.",
            nameof(command));
    }

    private static HttpClientTransport CreateHttpTransport(
        string id,
        HttpMcpTransportDefinition transport,
        TimeSpan connectionTimeout,
        ILoggerFactory loggerFactory)
    {
        return new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Name = id,
                Endpoint = transport.Endpoint,
                TransportMode = HttpTransportMode.AutoDetect,
                ConnectionTimeout = connectionTimeout,
                AdditionalHeaders = transport.Headers is { } headers
                    ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            },
            loggerFactory);
    }

    internal sealed class McpConnectionGeneration(
        McpClient client,
        McpServerDefinition definition,
        Channel<byte> refreshSignals,
        IReadOnlySet<string>? reservedToolNames,
        ILogger logger,
        McpElicitationCoordinator? elicitationCoordinator = null,
        IMcpToolSurfaceAdjuster? toolSurfaceAdjuster = null,
        IMcpWorkspaceRootsSource? rootsSource = null)
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private readonly ILogger _logger = logger;
        private CancellationTokenSource? _subscriptionLifetime;
        private int _references = 1;
        private bool _retired;
        private ImmutableArray<MaieuticsMcpToolInfo> _toolInfo = [];
        private ImmutableArray<AIFunction> _tools = [];
        private McpResourceCatalog _resourceCatalog = McpResourceCatalog.Empty;
        private McpPromptCatalog _promptCatalog = McpPromptCatalog.Empty;
        private string? _lastAnnouncedWorkspaceRoot;

        internal McpClient Client { get; } = client;

        /// <summary>Notifies a roots-enabled MCP server when an attributed call targets a
        /// different workspace root than the last announced root, so servers that cache
        /// <c>roots/list</c> on handshake refresh before handling the call.</summary>
        internal async ValueTask NotifyRootsChangedIfNeededAsync(
            string? workspaceRoot,
            CancellationToken cancellationToken)
        {
            if (!definition.RootsEnabled || string.IsNullOrWhiteSpace(workspaceRoot)) return;
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            lock (_gate)
            {
                if (_retired || string.Equals(_lastAnnouncedWorkspaceRoot, workspaceRoot, comparison)) return;
                _lastAnnouncedWorkspaceRoot = workspaceRoot;
            }

            try
            {
#pragma warning disable MCP9005
                await Client.SendNotificationAsync(
                    NotificationMethods.RootsListChangedNotification,
                    cancellationToken).ConfigureAwait(false);
#pragma warning restore MCP9005
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "MCP server {ServerId} did not accept roots/list_changed notification ({FailureType}).",
                    definition.Id,
                    exception.GetType().Name);
            }
        }

        /// <summary>Opens the SEP-2575 subscriptions/listen stream for this connection: a
        /// server may deliver list-changed notifications only for types opted in here (the
        /// unsolicited path of older revisions no longer covers them). The request stays
        /// pending until the connection is disposed, which is the unsubscribe. Failure is
        /// tolerated — older servers answer MethodNotFound and the capability-driven
        /// notification path keeps working (ADR 0029 decision 4).</summary>
        internal void StartSubscriptionListener()
        {
            var lifetime = new CancellationTokenSource();
            Volatile.Write(ref _subscriptionLifetime, lifetime);
            _ = ListenSubscriptionsAsync(lifetime.Token);
        }

        private async Task ListenSubscriptionsAsync(CancellationToken cancellationToken)
        {
            try
            {
                var request = new JsonRpcRequest
                {
                    Method = RequestMethods.SubscriptionsListen,
                    Params = JsonSerializer.SerializeToNode(
                        new SubscriptionsListenRequestParams
                        {
                            Notifications = new SubscriptionsListenNotifications
                            {
                                ToolsListChanged = true,
                                ResourcesListChanged = true,
                                PromptsListChanged = true
                            }
                        },
                        McpJsonUtilities.DefaultOptions.GetTypeInfo<SubscriptionsListenRequestParams>())
                };
                // The response arrives only when the server closes the stream; cancelling the
                // token cancels the pending request and ends the subscription.
                await Client.SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Connection retirement: the unsubscribe itself.
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "MCP server {ServerId} subscription stream unavailable ({FailureType}); relying on capability-driven notifications.",
                    definition.Id,
                    exception.GetType().Name);
            }
        }

        internal McpServerLease Acquire()
        {
            lock (_gate)
            {
                if (_retired) throw new ObjectDisposedException(nameof(McpConnectionGeneration));

                _references = checked(_references + 1);
                return new McpServerLease(this, definition.Id, _tools);
            }
        }

        internal ImmutableArray<MaieuticsMcpToolInfo> GetToolInfo()
        {
            lock (_gate)
            {
                return _toolInfo;
            }
        }

        internal McpResourceCatalog GetResourceCatalog()
        {
            lock (_gate)
            {
                return _resourceCatalog;
            }
        }

        internal McpPromptCatalog GetPromptCatalog()
        {
            lock (_gate)
            {
                return _promptCatalog;
            }
        }

        /// <summary>Gets one prompt from the live connection under the request timeout
        /// (ADR 0041 decision 3). Throws <see cref="McpException"/> for transport and
        /// server-side failures (including argument rejection), which the caller maps
        /// to typed frontend failures.</summary>
        internal async Task<GetPromptResult> GetPromptAsync(
            string name,
            IReadOnlyDictionary<string, string> arguments,
            CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(definition.RequestTimeout);
            return await Client.GetPromptAsync(
                name,
                arguments.ToDictionary(
                    static pair => pair.Key,
                    static pair => (object?)pair.Value,
                    StringComparer.Ordinal),
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }

        internal ValueTask<bool> WaitForRefreshAsync(CancellationToken cancellationToken)
        {
            return refreshSignals.Reader.WaitToReadAsync(cancellationToken);
        }

        internal void DrainRefreshSignals()
        {
            while (refreshSignals.Reader.TryRead(out _))
            {
            }
        }

        internal void RequestToolRefresh()
        {
            refreshSignals.Writer.TryWrite(0);
        }

        internal async Task RefreshToolsAsync(CancellationToken cancellationToken)
        {
            var discovered = (await Client.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                .OrderBy(static value => value.ProtocolTool.Name, StringComparer.Ordinal)
                .ToList();
            var exposed = ImmutableArray.CreateBuilder<AIFunction>();
            var info = ImmutableArray.CreateBuilder<MaieuticsMcpToolInfo>();
            if (toolSurfaceAdjuster is null)
            {
                foreach (var tool in discovered)
                {
                    var name = tool.ProtocolTool.Name;
                    if (reservedToolNames is not null && reservedToolNames.Contains(name))
                    {
                        info.Add(new MaieuticsMcpToolInfo(name, name, false));
                        continue;
                    }

                    exposed.Add(new TimeoutAIFunction(
                        new ClassifiedAIFunction(
                            new ProgressReportingAIFunction(
                                tool,
                                definition.Id,
                                _logger,
                                elicitationCoordinator,
                                rootsSource,
                                NotifyRootsChangedIfNeededAsync),
                            Classify(tool), definition.Id),
                        definition.RequestTimeout, definition.Id));
                    info.Add(new MaieuticsMcpToolInfo(name, name, true));
                }
            }
            else
            {
                await AdjustSurfaceAsync(discovered, exposed, info, cancellationToken).ConfigureAwait(false);
            }

            var catalog = await RefreshResourceCatalogAsync(cancellationToken).ConfigureAwait(false);
            var prompts = await RefreshPromptCatalogAsync(cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                if (_retired) throw new ObjectDisposedException(nameof(McpConnectionGeneration));

                _tools = exposed.ToImmutable();
                _toolInfo = info.ToImmutable();
                _resourceCatalog = catalog;
                _promptCatalog = prompts;
            }
        }

        /// <summary>Fetches the prompt catalog. A server without the prompts capability,
        /// refusing the listing, or answering a malformed payload contributes an empty
        /// catalog instead of failing the refresh or the connection — the
        /// resource-catalog tolerance on the third consumer face (ADR 0041 decision 1);
        /// a cancellation still propagates.</summary>
        private async Task<McpPromptCatalog> RefreshPromptCatalogAsync(CancellationToken cancellationToken)
        {
            var prompts = ImmutableArray.CreateBuilder<McpPromptDescriptor>();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(definition.RequestTimeout);
                var listed = await Client.ListPromptsAsync(cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                foreach (var prompt in listed.OrderBy(static value => value.Name, StringComparer.Ordinal))
                {
                    var arguments = ImmutableArray.CreateBuilder<McpPromptArgumentDescriptor>();
                    foreach (var argument in prompt.ProtocolPrompt.Arguments ?? [])
                        arguments.Add(new McpPromptArgumentDescriptor(
                            argument.Name,
                            argument.Description,
                            argument.Required == true));

                    prompts.Add(new McpPromptDescriptor(
                        prompt.Name,
                        prompt.Title,
                        prompt.Description,
                        arguments.ToImmutable()));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // McpException = unsupported/refused; anything else (a malformed payload
                // surfacing as JsonException, a listing timeout) is the same tolerance:
                // the catalog stays empty, the connection lives.
                _logger.LogDebug(
                    "MCP server {ServerId} does not expose usable prompts ({FailureType}); its prompt catalog stays empty.",
                    definition.Id,
                    exception.GetType().Name);
            }

            return new McpPromptCatalog(prompts.ToImmutable());
        }

        /// <summary>Fetches the resource catalog. A server without the resources
        /// capability (or refusing the listing) contributes an empty catalog instead of
        /// failing the refresh; a cancellation still propagates.</summary>
        private async Task<McpResourceCatalog> RefreshResourceCatalogAsync(CancellationToken cancellationToken)
        {
            var resources = ImmutableArray.CreateBuilder<McpResourceDescriptor>();
            var templates = ImmutableArray.CreateBuilder<McpResourceTemplateDescriptor>();
            try
            {
                var listed = await Client.ListResourcesAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                foreach (var resource in listed.OrderBy(static value => value.ProtocolResource.Uri, StringComparer.Ordinal))
                    resources.Add(new McpResourceDescriptor(
                        resource.ProtocolResource.Uri,
                        resource.ProtocolResource.Name,
                        resource.ProtocolResource.Description,
                        resource.ProtocolResource.MimeType));
            }
            catch (McpException exception)
            {
                _logger.LogDebug(
                    "MCP server {ServerId} does not expose resources ({FailureType}); its resource catalog stays empty.",
                    definition.Id,
                    exception.GetType().Name);
            }

            try
            {
                var listedTemplates = await Client.ListResourceTemplatesAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                foreach (var template in listedTemplates.OrderBy(
                             static value => value.ProtocolResourceTemplate.UriTemplate,
                             StringComparer.Ordinal))
                    templates.Add(new McpResourceTemplateDescriptor(
                        template.ProtocolResourceTemplate.UriTemplate,
                        template.ProtocolResourceTemplate.Name,
                        template.ProtocolResourceTemplate.Description,
                        template.ProtocolResourceTemplate.MimeType));
            }
            catch (McpException exception)
            {
                _logger.LogDebug(
                    "MCP server {ServerId} does not expose resource templates ({FailureType}).",
                    definition.Id,
                    exception.GetType().Name);
            }

            return new McpResourceCatalog(resources.ToImmutable(), templates.ToImmutable());
        }

        /// <summary>Projects the discovered tools through the adjustment chain
        /// (ADR 0034): the chain sees the listing only, and the projection maps each
        /// output entry back to its declared remote tool. A failed invocation with
        /// no previous adjusted listing exposes nothing (fail-closed) — removed
        /// tools never resurrect because the adjuster hiccups.</summary>
        private async Task AdjustSurfaceAsync(
            List<McpClientTool> discovered,
            ImmutableArray<AIFunction>.Builder exposed,
            ImmutableArray<MaieuticsMcpToolInfo>.Builder info,
            CancellationToken cancellationToken)
        {
            if (toolSurfaceAdjuster is not { } adjuster) return;
            var adjusted = await adjuster.AdjustToolsAsync(
                definition.Id,
                BuildListing(discovered),
                cancellationToken).ConfigureAwait(false);
            if (adjusted is null)
            {
                _logger.LogWarning(
                    "The MCP adjustment chain for server '{ServerId}' produced no listing; its tools are not exposed.",
                    definition.Id);
                return;
            }

            var byName = discovered.ToDictionary(
                static tool => tool.ProtocolTool.Name,
                StringComparer.Ordinal);
            var exposedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in adjusted.Value.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("aliasOf", out var aliasOfValue) ||
                    aliasOfValue.ValueKind != JsonValueKind.String ||
                    aliasOfValue.GetString() is not { Length: > 0 } remoteName ||
                    !byName.TryGetValue(remoteName, out var source))
                {
                    _logger.LogWarning(
                        "The MCP adjustment chain for server '{ServerId}' returned an entry with no input identity; it is dropped.",
                        definition.Id);
                    continue;
                }
                var exposedName = remoteName;
                string? description = null;
                JsonElement? schema = null;
                if (entry.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String)
                    exposedName = nameValue.GetString()!;
                if (entry.TryGetProperty("description", out var descriptionValue) &&
                    descriptionValue.ValueKind == JsonValueKind.String)
                    description = descriptionValue.GetString();
                if (entry.TryGetProperty("inputSchema", out var schemaValue) &&
                    schemaValue.ValueKind == JsonValueKind.Object)
                    schema = schemaValue.Clone();

                if (!exposedNames.Add(exposedName))
                {
                    _logger.LogWarning(
                        "The MCP adjustment chain for server '{ServerId}' produced duplicate exposed name '{Name}'; it is dropped.",
                        definition.Id,
                        exposedName);
                    continue;
                }

                AIFunction surface = new TimeoutAIFunction(
                    new ClassifiedAIFunction(
                        new ProgressReportingAIFunction(
                            source,
                            definition.Id,
                            _logger,
                            elicitationCoordinator,
                            rootsSource,
                            NotifyRootsChangedIfNeededAsync),
                        Classify(source), definition.Id),
                    definition.RequestTimeout, definition.Id);
                if (exposedName != remoteName || description is not null || schema is not null)
                    surface = new RenamingAIFunction(surface, exposedName, description, schema, definition.Id);
                exposed.Add(surface);
                info.Add(new MaieuticsMcpToolInfo(remoteName, exposedName, true));
            }
        }

        private static JsonElement BuildListing(List<McpClientTool> discovered)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                foreach (var tool in discovered)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", tool.ProtocolTool.Name);
                    if (!string.IsNullOrEmpty(tool.ProtocolTool.Description))
                        writer.WriteString("description", tool.ProtocolTool.Description);
                    if (tool.ProtocolTool.InputSchema.ValueKind == JsonValueKind.Object)
                    {
                        writer.WritePropertyName("inputSchema");
                        tool.ProtocolTool.InputSchema.WriteTo(writer);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            stream.Position = 0;
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.Clone();
        }

        private static AgentToolClassification Classify(McpClientTool tool) =>
            Classify(tool.ProtocolTool.Annotations);

        /// <summary>Maps one server's tool annotations onto the approval classification. The
        /// MCP contract treats both hints as advisory and says an unannotated tool should be
        /// assumed destructive, so absence defaults to destructive while an explicit read-only
        /// hint exempts the tool from the destructive rule.</summary>
        internal static AgentToolClassification Classify(ToolAnnotations? annotations)
        {
            var readOnly = annotations?.ReadOnlyHint == true;
            return new AgentToolClassification(
                ReadOnly: readOnly,
                Destructive: annotations?.DestructiveHint ?? !readOnly);
        }

        /// <summary>Carries the approval classification on a discovered MCP tool. The wrapper
        /// sits inside the timeout/progress surfaces so every delegating wrapper forwards the
        /// same hints to the Agent runtime's approval gate.</summary>
        // ReSharper disable once InconsistentNaming
        private sealed class ClassifiedAIFunction(AIFunction innerFunction, AgentToolClassification classification,
            string serverId) : DelegatingAIFunction(innerFunction), IMcpServerTool
        {
            private readonly AdditionalPropertiesDictionary _properties = new()
            {
                [AgentToolClassification.PropertiesKey] = classification
            };

            public string ServerId { get; } = serverId;

            public override IReadOnlyDictionary<string, object?> AdditionalProperties => _properties;
        }

        /// <summary>Renames / re-describes / re-schemas a tool surface without
        /// changing invocation: the call still routes to the inner remote tool.</summary>
        // ReSharper disable once InconsistentNaming
        private sealed class RenamingAIFunction(AIFunction innerFunction, string name, string? description,
            JsonElement? schema, string serverId) : DelegatingAIFunction(innerFunction), IMcpServerTool
        {
            public string ServerId { get; } = serverId;

            public override string Name { get; } = name;

            public override string Description
            {
                get => field ?? base.Description;
            } = description;

            public override JsonElement JsonSchema =>
                schema is { ValueKind: JsonValueKind.Object } provided ? provided.Clone() : base.JsonSchema;
        }

        internal Task Retire()
        {
            var dispose = false;
            lock (_gate)
            {
                if (!_retired)
                {
                    _retired = true;
                    dispose = --_references == 0;
                }
            }

            if (dispose) StartDisposeClient();

            return _disposed.Task;
        }

        internal ValueTask ReleaseAsync()
        {
            var dispose = false;
            lock (_gate)
            {
                if (_references > 0) dispose = --_references == 0 && _retired;
            }

            if (dispose)
            {
                StartDisposeClient();
                return new ValueTask(_disposed.Task);
            }

            return ValueTask.CompletedTask;
        }

        private void StartDisposeClient()
        {
            _ = DisposeClientAndSignalAsync();
        }

        private async Task DisposeClientAndSignalAsync()
        {
            try
            {
                refreshSignals.Writer.TryComplete();
                if (Volatile.Read(ref _subscriptionLifetime) is { } subscriptions)
                    await subscriptions.CancelAsync().ConfigureAwait(false);
                await Client.DisposeAsync().ConfigureAwait(false);
                _disposed.TrySetResult();
            }
            catch (Exception exception)
            {
                _disposed.TrySetException(exception);
            }
        }
    }

    // ReSharper disable once InconsistentNaming
    private sealed class TimeoutAIFunction(AIFunction innerFunction, TimeSpan timeout, string serverId)
        : DelegatingAIFunction(innerFunction), IMcpServerTool
    {
        public string ServerId { get; } = serverId;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellation.CancelAfter(timeout);
            return await InnerFunction.InvokeAsync(arguments, timeoutCancellation.Token).ConfigureAwait(false);
        }
    }

    internal sealed class McpServerLease(
        McpConnectionGeneration generation,
        string serverId,
        ImmutableArray<AIFunction> tools) : IAsyncDisposable
    {
        private int _disposed;

        internal string ServerId { get; } = serverId;

        internal IReadOnlyList<AIFunction> Tools { get; } = tools;

        public ValueTask DisposeAsync()
        {
            return Interlocked.Exchange(ref _disposed, 1) == 0
                ? generation.ReleaseAsync()
                : ValueTask.CompletedTask;
        }
    }
}

/// <summary>Identifies the MCP server behind an exposed local function.</summary>
internal interface IMcpServerTool
{
    string ServerId { get; }
}
