using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>The request shape selected by the frontend route or the trusted fragment adapter.</summary>
internal enum FrontendRenderKind
{
    Markdown,
    Template,
    Vue,
    Assistant,
    PluginFragment
}

/// <summary>Owns the lazy, offline Deno rendering child independently of Agent runs and frontend connections.</summary>
internal sealed class FrontendOutputRenderer(
    FrontendOptions frontend,
    DenoReplOptions deno,
    ITempRootPath tempRoot,
    IOutputRendererStagingRootPath stagingRoot,
    IOutputRendererDenoCachePath denoCacheRoot,
    IBundledAssets assets,
    PermissionPolicyAcquirer policies,
    ILogger<FrontendOutputRenderer> logger,
    FrontendArtifactRenderer? artifactRenderer = null,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private readonly Lock _disposeGate = new();
    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _requests = new(4, 4);
    private readonly SemaphoreSlim _startup = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _directory = Path.Combine(stagingRoot.OutputRendererStagingRoot, Guid.NewGuid().ToString("N"));
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 32 * 1024 * 1024 };
    private Generation? _generation;
    private Task? _disposing;
    private Task? _shutdown;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private Task? _idleMonitor;
    private long _idleSince;
    private int _queued;
    private bool _closed;
    private readonly ReplyOnceLedger _replyOnceLedger = new();
    private const int MaximumReplyOnceExecuted = 64;
    private const int MaximumProjectionSources = 64;
    private const int MaximumProjectionSourceCharacters = 200_000;
    private const int MaximumProjectionBatchCharacters = 500_000;
    private const int MaximumProjectionRequestBytes = 2 * 1024 * 1024 - 4096;
    private static readonly int ProjectionRequestOverhead = JsonSerializer.SerializeToUtf8Bytes(
        new FrontendMarkdownProjectionRequest(1, Array.Empty<string>()),
        FrontendViewJsonContext.Default.FrontendMarkdownProjectionRequest).Length;
    private readonly Lazy<(string Version, string Css)> _styles = new(() =>
    {
        using var stream = OpenResource(assets, "styles.css");
        using var reader = new StreamReader(stream);
        var css = reader.ReadToEnd();
        return (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(css))), css);
    });

    internal FrontendRenderStyles? GetStyles(string version) =>
        version == _styles.Value.Version ? new FrontendRenderStyles(_styles.Value.Css) : null;

    private GZipStream OpenResource(string name) => OpenResource(assets, name);

    private static GZipStream OpenResource(IBundledAssets assets, string name) => new(
        assets.OpenRead($"Deno/maieutics-output-renderer/{name}.gz")
        ?? throw Unavailable(), CompressionMode.Decompress);

    internal int? ProcessId
    {
        get
        {
            lock (_stateGate)
                return _generation is { Exited: false, Stopping: false, Process: { } process }
                    ? process.ProcessId : null;
        }
    }

    /// <summary>Observation barrier for the current child's exit or retirement, including invalidation.</summary>
    internal Task? ProcessCompletion
    {
        get { lock (_stateGate) return _generation?.Observation; }
    }

    internal string ModuleDirectory => _directory;

    internal bool RegisterReady(FrontendRendererReady value)
    {
        var supplied = Encoding.UTF8.GetBytes(value.Nonce ?? string.Empty);
        lock (_stateGate)
        {
            return value is { Version: 1, Port: > 0 and <= 65535 } && !_closed &&
                   _generation is { Stopping: false, Exited: false } generation &&
                   CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(generation.Nonce)) &&
                   generation.Ready.TrySetResult(value.Port);
        }
    }

    private CancellationToken Admit()
    {
        lock (_stateGate)
        {
            if (_closed) throw Unavailable();
            if (_queued >= 8) throw new FrontendFailureException("render_busy", "The renderer request queue is full.");
            _queued++;
            return _lifetime.Token;
        }
    }

    private void ReleaseRequest()
    {
        lock (_stateGate)
        {
            if (--_queued != 0) return;
            if (_closed) _drained.TrySetResult();
            else if (_generation is not null)
            {
                _idleSince = _clock.GetTimestamp();
                _idleMonitor ??= MonitorIdleAsync(_lifetime.Token);
            }
        }
    }

    private async Task MonitorIdleAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                Generation? idleGeneration = null;
                lock (_stateGate)
                {
                    if (_closed) return;
                    if (_generation is null)
                    {
                        _idleMonitor = null;
                        return;
                    }
                    if (_queued != 0 || _generation.Stopping ||
                        _clock.GetElapsedTime(_idleSince) < TimeSpan.FromMinutes(5)) continue;
                    idleGeneration = _generation;
                }
                try { await RetireAsync(idleGeneration).ConfigureAwait(false); }
                catch (Exception exception)
                {
                    logger.LogWarning("Idle renderer retirement failed with {FailureType}.", exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task<FrontendRenderedMarkdown> RenderAsync(
        FrontendRenderMarkdown request,
        CancellationToken cancellationToken,
        FrontendRenderKind kind = FrontendRenderKind.Markdown,
        PluginFragmentRenderer.TrustedPluginContext? pluginContext = null)
    {
        if (!Enum.IsDefined(kind))
            throw new FrontendFailureException("invalid_request", "Invalid Markdown render request.");
        if (request.Artifacts is not null)
            throw new FrontendFailureException("invalid_request", "Untrusted artifact substitutions are rejected.");
        if (request.SessionId is { Length: > 128 } || request.InteractionId is { Length: > 128 } ||
            request.MessageId is { Length: > 128 } ||
            (request.SessionId is { } attributedSessionId &&
             !AgentSessionId.TryParse(attributedSessionId, out _)) ||
            request.Theme is { Length: > 32 } ||
            request.Theme is not null && request.Theme is not ("light" or "dark" or "high-contrast"))
            throw new FrontendFailureException("invalid_request", "Invalid presentation attribution metadata.");
        if ((kind == FrontendRenderKind.PluginFragment) != (pluginContext is not null))
            throw new FrontendFailureException("invalid_request", "Invalid render context.");
        if (pluginContext is { } trusted &&
            (trusted.PluginId is not { Length: > 0 and <= 128 } ||
             !char.IsAsciiLetterOrDigit(trusted.PluginId[0]) ||
             trusted.PluginId.Any(character =>
                 !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-') ||
             trusted.RenderId is not { Length: > 0 and <= 128 } ||
             trusted.RenderId.Any(character =>
                 !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_') ||
             trusted.GrantToken is not { Length: > 0 and <= 256 } ||
             trusted.GrantToken.Any(character =>
                 !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_') ||
             trusted.WorkspaceRoot is { } workspaceRoot &&
             (workspaceRoot.Length is 0 or > 4096 || workspaceRoot.Contains('\0') ||
              string.IsNullOrWhiteSpace(workspaceRoot))))
            throw new FrontendFailureException("invalid_request", "Invalid actor access grant.");
        if (request.ActorPluginId is not null || request.ActorGrant is not null ||
            request.ActorRenderId is not null || request.ActorWorkspaceRoot is not null)
            throw new FrontendFailureException("invalid_request", "Invalid actor access scope.");
        var template = kind == FrontendRenderKind.Template;
        var vue = kind is FrontendRenderKind.Vue or FrontendRenderKind.PluginFragment;
        var assistant = kind == FrontendRenderKind.Assistant;
        if (request.Version != 1 || request.DocumentId is not { Length: > 0 and <= 64 } ||
            !char.IsAsciiLetter(request.DocumentId[0]) ||
            request.DocumentId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_') ||
            request.Source is null || request.Source.Length > 200_000)
            throw new FrontendFailureException("invalid_request", "Invalid Markdown render request.");
        if (template && (request.Template is not { Version: 1, Bindings: { Length: <= 128 } }))
            throw new FrontendFailureException("invalid_request", "Invalid template render request.");
        if (vue && request.Vue is not { Version: 1, Format: "markdown" or "sfc" })
            throw new FrontendFailureException("invalid_request", "Invalid Vue component request.");
        if ((request.Progressive is true && !assistant) || request is { CompileOnly: true, Progressive: not true })
            throw new FrontendFailureException("invalid_request", "Invalid progressive rendering request.");
        if (request.ReplyId is not null &&
            (!(assistant || kind == FrontendRenderKind.PluginFragment) ||
             request.ReplyId is not { Length: > 0 and <= 64 } ||
             !char.IsAsciiLetterOrDigit(request.ReplyId[0]) ||
             request.ReplyId.Any(character =>
                 !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')))
            throw new FrontendFailureException("invalid_request", "Invalid reply identity.");
        if (request.ReplyId is null && request.ReplyOnce is not null)
            throw new FrontendFailureException("invalid_request", "Reply hooks require a reply identity.");
        if (artifactRenderer is not null && kind is FrontendRenderKind.Markdown or FrontendRenderKind.Assistant &&
            request.Progressive is not true)
            request = await artifactRenderer.PrepareAsync(request, cancellationToken).ConfigureAwait(false);
        var effectiveSource = request.Source ?? throw new FrontendFailureException(
            "invalid_request", "Invalid Markdown render request.");
        var lifetime = Admit();
        ReplyOnceLease? replyLease = null;
        var entered = false;
        Generation? generation = null;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, lifetime, budget.Token);
            if (request.ReplyId is { } replyId)
            {
                var scope = pluginContext is { } context
                    ? $"plugin:{context.PluginId}"
                    : "assistant";
                replyLease = await _replyOnceLedger.AcquireAsync(
                    new ReplyOnceKey(replyId, scope), operation.Token).ConfigureAwait(false);
            }
            await _requests.WaitAsync(operation.Token).ConfigureAwait(false);
            entered = true;
            await _startup.WaitAsync(operation.Token).ConfigureAwait(false);
            try
            {
                generation = await AcquireGenerationAsync(operation.Token).ConfigureAwait(false);
            }
            finally
            {
                _startup.Release();
            }
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                operation.Token, generation.Token);
            int port;
            lock (_stateGate)
            {
                if (generation is not { Exited: false, Stopping: false, Port: { } readyPort }) throw Unavailable();
                port = readyPort;
            }
            var endpoint = kind switch
            {
                FrontendRenderKind.Assistant => "assistant",
                FrontendRenderKind.Vue or FrontendRenderKind.PluginFragment => "vue",
                FrontendRenderKind.Template => "template",
                _ => "markdown"
            };
            var serviceRequest = pluginContext is { } trustedContext
                ? request with
                {
                    ActorPluginId = trustedContext.PluginId,
                    ActorGrant = trustedContext.GrantToken,
                    ActorRenderId = trustedContext.RenderId,
                    ActorWorkspaceRoot = trustedContext.WorkspaceRoot
                }
                : request;
            using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/{endpoint}");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", generation.Nonce);
            message.Content = JsonContent.Create(
                replyLease is null ? serviceRequest : serviceRequest with { ReplyOnce = replyLease.Completed() },
                FrontendViewJsonContext.Default.FrontendRenderMarkdown);
            using var response = await _http.SendAsync(message, requestLifetime.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                FrontendRenderFailure? failure = null;
                try
                {
                    failure = await response.Content.ReadFromJsonAsync(
                        FrontendViewJsonContext.Default.FrontendRenderFailure,
                        requestLifetime.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException)
                {
                    // A non-JSON failure body still fails the render without a completion record.
                }
                RecordReplyOnce(replyLease, failure?.ReplyOnce);
                if (response.StatusCode == HttpStatusCode.BadRequest)
                    throw new FrontendFailureException("invalid_request", "Invalid render input.",
                        ValidateDiagnostics(failure?.Diagnostics, effectiveSource));
                throw Unavailable();
            }
            var result = await response.Content.ReadFromJsonAsync(
                FrontendViewJsonContext.Default.FrontendRenderedMarkdown, requestLifetime.Token).ConfigureAwait(false);
            if (result is not null) RecordReplyOnce(replyLease, result.ReplyOnce);
            if (result is null || result.Version != 1 || result.DocumentId != request.DocumentId ||
                result.Html is null || result.Html.Length > 4_000_000 ||
                (template && result.Expressions is not { Length: <= 256 }))
                throw Unavailable();
            var component = vue || (assistant && result.Vue is not null);
            if (component && (result.Vue is not { Version: 1, Code: { Length: <= 400_000 } } ||
                        result.Vue.ScopeId != $"data-v-{request.DocumentId}" || result.Css is not { Length: <= 48_000 }))
                throw Unavailable();
            if (request.Progressive is true && result.Vue is { } progressiveComponent &&
                (progressiveComponent.SetupKey is not { Length: 64 } ||
                 progressiveComponent.SetupKey.Any(character => !char.IsAsciiHexDigit(character)) ||
                 progressiveComponent.RenderCode is not { Length: <= 400_000 } ||
                 result.RenderedSource is null || !effectiveSource.StartsWith(result.RenderedSource, StringComparison.Ordinal)))
                throw Unavailable();
            var styles = _styles.Value;
            var scoped = component ? result.Css : string.Empty;
            return result with
            {
                Css = request.ExternalStyles == true ? scoped : styles.Css + scoped,
                StyleVersion = request.ExternalStyles == true ? styles.Version : null,
                Diagnostics = ValidateDiagnostics(result.Diagnostics, effectiveSource)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (generation is not null) await RetireAsync(generation).ConfigureAwait(false);
            throw Unavailable();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or PermissionException)
        {
            logger.LogWarning("Output rendering failed with {FailureType}.", exception.GetType().Name);
            if (generation is not null) await RetireAsync(generation).ConfigureAwait(false);
            throw Unavailable();
        }
        finally
        {
            if (entered) _requests.Release();
            replyLease?.Dispose();
            ReleaseRequest();
        }
    }

    private static void RecordReplyOnce(ReplyOnceLease? lease, string[]? executed)
    {
        if (lease is null || executed is not { Length: > 0 }) return;
        if (executed.Length > MaximumReplyOnceExecuted ||
            executed.Any(static key =>
                key.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(key[0]) ||
                key.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) &&
                    character is not '.' and not '_' and not ':' and not '-')))
            throw Unavailable();
        lease.Record(executed);
    }

    internal async Task<SearchTextProjection[]> ProjectSearchTextAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken)
    {
        if (sources.Count is 0) return [];
        var results = new SearchTextProjection[sources.Count];
        var index = 0;
        while (index < sources.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = sources[index];
            if (source.Length > MaximumProjectionSourceCharacters)
            {
                results[index] = new SearchTextProjection(source,
                    SearchTextProjectionQuality.SourceFallback);
                index++;
                continue;
            }
            var batch = new List<string>();
            var characters = 0;
            var batchBytes = ProjectionRequestOverhead;
            while (index < sources.Count && batch.Count < MaximumProjectionSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                source = sources[index];
                if (source.Length > MaximumProjectionSourceCharacters) break;
                if (batch.Count > 0 &&
                    characters + source.Length > MaximumProjectionBatchCharacters) break;
                var additionalBytes = ProjectionSourceBytes(source) + (batch.Count > 0 ? 1 : 0);
                if (batchBytes + additionalBytes > MaximumProjectionRequestBytes) break;
                batch.Add(source);
                batchBytes += additionalBytes;
                characters += source.Length;
                index++;
            }
            if (batch.Count == 0)
            {
                results[index] = new SearchTextProjection(sources[index],
                    SearchTextProjectionQuality.SourceFallback);
                index++;
                continue;
            }
            var batchResults = await ProjectSearchTextBatchesAsync(batch, cancellationToken)
                .ConfigureAwait(false);
            Array.Copy(batchResults, 0, results, index - batch.Count, batch.Count);
        }
        return results;
    }

    private static int ProjectionSourceBytes(string source) =>
        JsonEncodedText.Encode(source, FrontendViewJsonContext.Default.Options.Encoder).EncodedUtf8Bytes.Length + 2;

    private async Task<SearchTextProjection[]> ProjectSearchTextBatchesAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken)
    {
        SearchTextProjection[]? result;
        try
        {
            result = await SendProjectionBatchAsync(sources, cancellationToken).ConfigureAwait(false);
        }
        catch (FrontendFailureException)
        {
            return UnavailableProjection(sources);
        }
        if (result is not null) return result;
        if (sources.Count == 1)
            return [new SearchTextProjection(sources[0], SearchTextProjectionQuality.SourceFallback)];
        var middle = sources.Count / 2;
        var left = await ProjectSearchTextBatchesAsync(sources.Take(middle).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        var right = await ProjectSearchTextBatchesAsync(sources.Skip(middle).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        return [.. left, .. right];
    }

    private static SearchTextProjection[] UnavailableProjection(IReadOnlyList<string> sources) =>
        sources.Select(source => new SearchTextProjection(source,
            SearchTextProjectionQuality.Unavailable)).ToArray();

    private async Task<SearchTextProjection[]?> SendProjectionBatchAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken)
    {
        if (sources.Count is 0) return [];
        if (sources.Count > MaximumProjectionSources ||
            sources.Any(source => source.Length > MaximumProjectionSourceCharacters) ||
            sources.Sum(source => source.Length) > MaximumProjectionBatchCharacters)
            throw new FrontendFailureException("invalid_request", "Invalid Markdown projection request.");
        var lifetime = Admit();
        var entered = false;
        Generation? generation = null;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, lifetime, budget.Token);
            await _requests.WaitAsync(operation.Token).ConfigureAwait(false);
            entered = true;
            await _startup.WaitAsync(operation.Token).ConfigureAwait(false);
            try
            {
                generation = await AcquireGenerationAsync(operation.Token).ConfigureAwait(false);
            }
            finally
            {
                _startup.Release();
            }
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                operation.Token, generation.Token);
            int port;
            lock (_stateGate)
            {
                if (generation is not { Exited: false, Stopping: false, Port: { } readyPort })
                    throw Unavailable();
                port = readyPort;
            }
            using var message = new HttpRequestMessage(
                HttpMethod.Post, $"http://127.0.0.1:{port}/v1/search-text");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", generation.Nonce);
            message.Content = JsonContent.Create(
                new FrontendMarkdownProjectionRequest(1, sources.ToArray()),
                FrontendViewJsonContext.Default.FrontendMarkdownProjectionRequest);
            using var response = await _http.SendAsync(message, requestLifetime.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge) return null;
                if (response.StatusCode == HttpStatusCode.BadRequest)
                    throw new FrontendFailureException("invalid_request",
                        "Invalid Markdown projection request.");
                throw Unavailable();
            }
            var result = await response.Content.ReadFromJsonAsync(
                FrontendViewJsonContext.Default.FrontendMarkdownProjectionResponse,
                requestLifetime.Token).ConfigureAwait(false);
            if (result is null || result.Version != 1 || result.Results is null ||
                result.Results.Length != sources.Count)
                throw Unavailable();
            var projections = new SearchTextProjection[sources.Count];
            for (var index = 0; index < sources.Count; index++)
            {
                var item = result.Results[index];
                if (item is null || item.Text is null || item.Text.Length > 4_000_000)
                    throw Unavailable();
                projections[index] = item.Kind switch
                {
                    "projected" => new SearchTextProjection(item.Text, SearchTextProjectionQuality.Exact),
                    "fallback" => new SearchTextProjection(item.Text,
                        SearchTextProjectionQuality.SourceFallback),
                    _ => throw Unavailable()
                };
            }
            return projections;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (generation is not null) await RetireAsync(generation).ConfigureAwait(false);
            throw Unavailable();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or
            JsonException or PermissionException)
        {
            logger.LogWarning("Markdown projection failed with {FailureType}.",
                exception.GetType().Name);
            if (generation is not null) await RetireAsync(generation).ConfigureAwait(false);
            throw Unavailable();
        }
        finally
        {
            if (entered) _requests.Release();
            ReleaseRequest();
        }
    }

    private async Task<Generation> AcquireGenerationAsync(CancellationToken cancellationToken)
    {
        Generation? previous;
        lock (_stateGate)
        {
            previous = _generation;
            if (previous is { Exited: false, Stopping: false, Port: not null, Process: { Completion.IsCompleted: false } }) return previous;
        }
        if (previous is not null) await RetireAsync(previous).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Generation> StartAsync(CancellationToken cancellationToken)
    {
        var generation = new Generation();
        try
        {
            ApplicationPaths.EnsureTempRoot(tempRoot);
            ApplicationPaths.EnsureOwnerOnlyDirectory(stagingRoot.OutputRendererStagingRoot, "--temp-dir or MAIEUTICS_TEMP_DIR");
            ApplicationPaths.EnsureOwnerOnlyDirectory(_directory, "--temp-dir or MAIEUTICS_TEMP_DIR");
            var entry = Path.Combine(_directory, "service.js");
            const string prefix = "Deno/maieutics-output-renderer/";
            var stagedEntry = false;
            foreach (var resource in assets.List(prefix))
            {
                if (!resource.EndsWith(".js.gz", StringComparison.Ordinal)) continue;
                var name = resource[prefix.Length..^3];
                if (name.Length <= 3 || name[..^3].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                    throw Unavailable();
                await using var source = OpenResource(name);
                await using var target = File.Create(Path.Combine(_directory, name));
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                stagedEntry |= name == "service.js";
            }
            if (!stagedEntry) throw Unavailable();
            var policy = policies.Acquire(PermissionBaseline.ForOutputRendererLayer(frontend.Port));
            var environment = new Dictionary<string, string>
            {
                ["MAIEUTICS_RENDERER_CALLBACK"] = $"http://127.0.0.1:{frontend.Port}/v1/render/ready",
                ["MAIEUTICS_RENDERER_TOKEN"] = frontend.Token,
                ["MAIEUTICS_RENDERER_NONCE"] = generation.Nonce,
                ["DENO_DIR"] = denoCacheRoot.OutputRendererDenoCacheRoot
            };
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SYSTEMROOT") is { } systemRoot)
                environment["SYSTEMROOT"] = systemRoot;
            var start = new ProcessStartInfo(deno.Executable)
            {
                WorkingDirectory = _directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "run", "--no-prompt", "--no-config", "--no-lock", "--no-npm", "--no-remote", "--cached-only", "--unstable-worker-options" })
                start.ArgumentList.Add(argument);
            foreach (var argument in DenoPermissionRenderer.Render(policy)) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(entry);
            start.Environment.Clear();
            foreach (var (name, value) in environment)
            {
                if (!DenoPermissionResolver.Resolve(policy, "env", name).IsAllowed) throw Unavailable();
                start.Environment[name] = value;
            }
            var slot = await InternalDenoProcessGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
            DenoRunProcess process;
            try
            {
                lock (_stateGate)
                {
                    if (_closed) throw Unavailable();
                    _generation = generation;
                }
                process = DenoRunProcess.Start(start, InternalDenoProcessKind.OutputRenderer, logger, slot: slot);
            }
            catch
            {
                slot.Dispose();
                throw;
            }
            lock (_stateGate)
            {
                generation.Process = process;
                generation.Observation = ObserveAsync(generation, process);
            }
            var first = await Task.WhenAny(generation.Ready.Task, process.Completion)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (first != generation.Ready.Task || process.Completion.IsCompleted) throw Unavailable();
            var port = await generation.Ready.Task.ConfigureAwait(false);
            lock (_stateGate)
            {
                if (generation.Exited || generation.Stopping || _closed) throw Unavailable();
                generation.Port = port;
            }
            return generation;
        }
        catch (OperationCanceledException)
        {
            await RetireAsync(generation).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            bool closed;
            lock (_stateGate) closed = _closed;
            if (!closed)
                logger.LogWarning("Output renderer startup failed with {FailureType}; a later request may retry.",
                    exception.GetType().Name);
            await RetireAsync(generation).ConfigureAwait(false);
            throw Unavailable();
        }
    }

    private async Task ObserveAsync(Generation generation, DenoRunProcess process)
    {
        await Task.Yield();
        var completed = false;
        string? failureType = null;
        try
        {
            await process.Completion.WaitAsync(generation.Lifetime.Token).ConfigureAwait(false);
            completed = true;
        }
        catch (OperationCanceledException) when (generation.Lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            completed = true;
            failureType = exception.GetType().Name;
        }
        bool unexpected;
        lock (_stateGate)
        {
            unexpected = completed && generation is { Stopping: false, ExitReported: false } && !_closed;
            generation.ExitReported |= unexpected;
            generation.Exited = true;
            generation.Port = null;
        }
        generation.Ready.TrySetCanceled();
        await generation.Lifetime.CancelAsync().ConfigureAwait(false);
        if (unexpected) LogUnexpectedExit(process, failureType);
    }

    private Task RetireCurrentAsync()
    {
        Generation? generation;
        lock (_stateGate) generation = _generation;
        return generation is null ? Task.CompletedTask : RetireAsync(generation);
    }

    private void LogUnexpectedExit(DenoRunProcess process, string? failureType) =>
        logger.LogWarning("Output renderer {ProcessId} exited unexpectedly (exit {ExitCode}, failure {FailureType}); a later request may restart it.",
            process.ProcessId, process.ExitCode, failureType);

    private Task RetireAsync(Generation generation)
    {
        Task retirement;
        DenoRunProcess? exited = null;
        lock (_stateGate)
        {
            // A request can notice Completion before the observer's continuation gets scheduled.
            if (!_closed && generation is { Stopping: false, ExitReported: false, Process: { Completion.IsCompleted: true } process })
            {
                generation.ExitReported = true;
                exited = process;
            }
            generation.Stopping = true;
            generation.Port = null;
            retirement = generation.Retirement ??= RetireCoreAsync(generation);
        }
        if (exited is not null) LogUnexpectedExit(exited, null);
        return retirement;
    }

    private async Task RetireCoreAsync(Generation generation)
    {
        await Task.Yield();
        generation.Ready.TrySetCanceled();
        try
        {
            await generation.Lifetime.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (generation.Process is { } process) await process.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try { await generation.Observation.ConfigureAwait(false); }
                finally
                {
                    lock (_stateGate)
                    {
                        if (ReferenceEquals(_generation, generation)) _generation = null;
                    }
                    generation.Lifetime.Dispose();
                }
            }
        }
    }

    internal void BeginShutdown() => RequestShutdown();

    private Task RequestShutdown()
    {
        lock (_stateGate)
        {
            if (_shutdown is { } shutdown) return shutdown;
            _closed = true;
            if (_queued == 0) _drained.TrySetResult();
            return _shutdown = CancelLifetimeAsync();
        }
    }

    private async Task CancelLifetimeAsync()
    {
        await Task.Yield();
        await _lifetime.CancelAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_disposing ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        await RequestShutdown().ConfigureAwait(false);
        await _drained.Task.ConfigureAwait(false);
        try
        {
            if (_idleMonitor is { } monitor) await monitor.ConfigureAwait(false);
            await RetireCurrentAsync().ConfigureAwait(false);
        }
        finally
        {
            _http.Dispose();
            try
            {
                if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
            }
            finally
            {
                _startup.Dispose();
                _requests.Dispose();
                _lifetime.Dispose();
            }
        }
    }

    private sealed class Generation
    {
        internal string Nonce { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        internal TaskCompletionSource<int> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenSource Lifetime { get; } = new();
        internal CancellationToken Token { get; }

        internal Generation()
        {
            Token = Lifetime.Token;
        }
        internal DenoRunProcess? Process { get; set; }
        internal Task Observation { get; set; } = Task.CompletedTask;
        internal Task? Retirement { get; set; }
        internal int? Port { get; set; }
        internal bool Stopping { get; set; }
        internal bool Exited { get; set; }
        internal bool ExitReported { get; set; }
    }

    private static FrontendRenderDiagnostic[]? ValidateDiagnostics(FrontendRenderDiagnostic[]? diagnostics, string source)
    {
        if (diagnostics is null) return null;
        if (diagnostics.Length > 32) throw Unavailable();
        var lines = source.Split('\n');
        foreach (var item in diagnostics)
            if (item is null || item.Code is not ("unclosed_code_fence" or "component_compile_failed" or "math_invalid" or "math_limit") ||
                item.Line < 1 || item.Line > lines.Length || item.Column < 1 || item.Column > lines[item.Line - 1].Length + 1)
                throw Unavailable();
        return diagnostics;
    }

    private static FrontendFailureException Unavailable() =>
        new("render_unavailable", "The output renderer is unavailable; display the original Markdown.");
}
