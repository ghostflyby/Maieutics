using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Plugins;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Responses;

namespace Maieutics.Providers.ChatGpt;

/// <summary>Identifies a configured or synthetic ChatGPT subscription model source.</summary>
internal interface IChatGptModelSource
{
    string Account { get; }
}

internal sealed class ChatGptChatClientFactory : IConfiguredChatClientFactory
{
    private readonly ChatGptAuthService _auth;
    private readonly EndpointProbeStore? _probes;
    private readonly ILogger? _logger;
    private readonly Func<HttpMessageHandler>? _innerHandlerFactory;

    public ChatGptChatClientFactory(
        ChatGptAuthService auth,
        EndpointProbeStore probes,
        ILoggerFactory loggerFactory)
        : this(auth, probes, loggerFactory, null)
    {
    }

    internal ChatGptChatClientFactory(
        ChatGptAuthService auth,
        EndpointProbeStore? probes = null,
        ILoggerFactory? loggerFactory = null,
        Func<HttpMessageHandler>? innerHandlerFactory = null)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _probes = probes;
        _logger = loggerFactory?.CreateLogger("Maieutics.Providers.ChatGpt");
        _innerHandlerFactory = innerHandlerFactory;
    }

    public string ProviderName => ChatGptProtocol.ProviderName;

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new ChatGptSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        options.Validate();
        return new ChatGptSource(
            options,
            _auth,
            _probes,
            _logger,
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message),
            _innerHandlerFactory);
    }

    /// <summary>Creates a zero-config synthetic source for a signed-in ChatGPT account slot.</summary>
    internal IConfiguredChatClientSource CreateSynthetic(string account)
    {
        var options = new ChatGptSourceOptions
        {
            Provider = ChatGptProtocol.ProviderName,
            Account = ChatGptAuthService.NormalizeAccount(account),
            RequestReasoningSummary = true
        };
        options.Validate();
        return new ChatGptSource(
            options,
            _auth,
            _probes,
            _logger,
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message),
            _innerHandlerFactory);
    }

    private sealed class ChatGptSource(
        ChatGptSourceOptions options,
        ChatGptAuthService auth,
        EndpointProbeStore? probes,
        ILogger? logger,
        Action<string>? diagnostic,
        Func<HttpMessageHandler>? innerHandlerFactory)
        : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource, IChatGptModelSource
    {
        private readonly ProviderHttp.SourceClient _transport = new();
        private HttpClient CreateRequestClient() => CreateTransportHttpClient(TimeSpan.FromSeconds(30));
        public void Dispose() => _transport.Dispose();

        public string ProviderName => ChatGptProtocol.ProviderName;

        public string Account => options.NormalizedAccount;

        public object ClientGenerationKey { get; } = new SourceGenerationKey(
            options.NormalizedAccount,
            options.WorkspaceId,
            options.Endpoint?.AbsoluteUri,
            options.Vendor,
            options.ReasoningEffort,
            options.RequestReasoningSummary,
            options.NormalizedOriginator);

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri? EndpointUri => options.Endpoint;

        public string? Vendor => options.Vendor;

        public IReadOnlyList<string> FormatCapabilities =>
            ["WebSearch", "ImageInput", "Shell"];

        public Uri ProbeEndpointUri => EnsureTrailingSlash(options.Endpoint ?? ChatGptProtocol.DefaultEndpoint);

        public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities) =>
            Create(model, ChatClientProfileSettings.Default, resolvedCapabilities);

        public IChatClient Create(
            string model,
            ChatClientProfileSettings settings,
            IReadOnlyList<string> resolvedCapabilities)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(resolvedCapabilities);
            settings.Validate();

            var reasoningEffort = NormalizeReasoningEffort(settings.ReasoningEffort ?? options.ReasoningEffort);
            var endpoint = ProbeEndpointUri;
            var endpointKey = endpoint.AbsoluteUri;
            var reasoningRejected = probes?.IsNegative(endpointKey, model, "Reasoning") == true;
            if (reasoningRejected) reasoningEffort = null;
            var requestSummary = options.RequestReasoningSummary && !reasoningRejected;

            var httpClient = CreateTransportHttpClient(Timeout.InfiniteTimeSpan);
            try
            {
                var clientOptions = new OpenAIClientOptions
                {
                    Endpoint = endpoint,
                    Transport = new HttpClientPipelineTransport(httpClient)
                };
                var sdk = new OpenAIClient(new ApiKeyCredential("chatgpt-oauth"), clientOptions);

#pragma warning disable OPENAI001
                IChatClient core = sdk.GetResponsesClient().AsIChatClient(model);
                core = new ResponsesReasoningSummaryChatClient(core);

                core = new ConfigureOptionsChatClient(core, chatOptions =>
                {
                    var factory = chatOptions.RawRepresentationFactory;
                    chatOptions.RawRepresentationFactory = chatClient =>
                    {
                        var disableReasoning = chatOptions.AdditionalProperties?
                            .ContainsKey(AgentChatOptionKeys.DisableReasoning) == true;
                        var effectiveReasoning = disableReasoning ? null : reasoningEffort;
                        var raw = factory?.Invoke(chatClient);
                        var responses = raw as CreateResponseOptions ??
                                        new CreateResponseOptions { StoredOutputEnabled = false };
                        responses.StoredOutputEnabled = false;
                        responses.MaxOutputTokenCount = null;
                        responses.MaxToolCallCount = null;
                        if (!disableReasoning && (effectiveReasoning is not null || requestSummary))
                        {
                            var reasoningOptions = new ResponseReasoningOptions();
                            if (effectiveReasoning is not null)
                                reasoningOptions.ReasoningEffortLevel =
                                    new ResponseReasoningEffortLevel(effectiveReasoning);
                            if (requestSummary)
                                reasoningOptions.ReasoningSummaryVerbosity =
                                    ResponseReasoningSummaryVerbosity.Auto;
                            responses.ReasoningOptions = reasoningOptions;
                        }

                        return responses;
                    };
                });
#pragma warning restore OPENAI001

                core = new ChatGptResponsesAdapterChatClient(core);
                // The Codex subscription backend does not accept the OpenAI platform apply_patch
                // hosted tool type, so always keep standard file-editing function tools visible.
                var client = new CapabilityDegradationChatClient(
                    new ToolVisibilityChatClient(
                        new ProviderErrorChatClient(core),
                        ApplyPatchFunctions.NonResponsesHiddenToolNames,
                        ApplyPatchFunctions.NonResponsesHiddenToolNames),
                    probes,
                    endpointKey,
                    model,
                    wireFlavor: "Responses",
                    applyPatchEnabled: false,
                    reasoningEnabled: reasoningEffort is not null || requestSummary,
                    promptCachingEnabled: false,
                    fallbackOptions: null,
                    flavorFallback: null,
                    diagnostic);

                return new OwnedHttpClientChatClient(client, httpClient);
            }
            catch
            {
                httpClient.Dispose();
                throw;
            }
        }

        public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            using var lease = _transport.Acquire(CreateRequestClient);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            var uri = new Uri(
                ProbeEndpointUri,
                $"models?client_version={Uri.EscapeDataString(ChatGptProtocol.DefaultClientVersion)}");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            HttpResponseMessage response;
            try
            {
                response = await lease.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (AgentProviderException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                              !cancellationToken.IsCancellationRequested)
            {
                if (TryBuildCachedCatalog() is { Count: > 0 } cached)
                {
                    diagnostic?.Invoke(
                        $"ChatGPT model discovery failed ({exception.GetType().Name}); returning previously discovered models.");
                    return cached;
                }

                throw ProviderErrors.Normalize(exception);
            }

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new AgentProviderException(
                        AgentProviderFailureKind.Authentication,
                        new InvalidOperationException("ChatGPT rejected the subscription credentials during model discovery."),
                        statusCode: (int)response.StatusCode);
                }

                if (!response.IsSuccessStatusCode)
                {
                    if (TryBuildCachedCatalog() is { Count: > 0 } cached)
                    {
                        diagnostic?.Invoke(
                            $"ChatGPT model discovery returned HTTP {(int)response.StatusCode}; returning previously discovered models.");
                        return cached;
                    }

                    throw ProviderErrors.FromResponse(
                        (int)response.StatusCode,
                        null,
                        new HttpRequestException(
                            $"ChatGPT model discovery returned HTTP {(int)response.StatusCode}.",
                            null,
                            response.StatusCode));
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var parsed = ChatGptModelsParser.ParseDescriptors(body);
                if (parsed.Count > 0)
                {
                    request.Options.TryGetValue(ChatGptAuthTransportHandler.DiscoveryRevision, out var revision);
                    var recorded = await auth.RecordDiscoveredModelsAsync(
                            options.NormalizedAccount,
                            ChatGptModelsParser.ToCachedModels(parsed),
                            revision.Revision,
                            revision.UpdatedAt,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (recorded)
                        return parsed;

                    if (auth.GetCredentialRevision(options.NormalizedAccount) is null)
                    {
                        throw new AgentProviderException(
                            AgentProviderFailureKind.Authentication,
                            new InvalidOperationException("ChatGPT account signed out during model discovery."),
                            statusCode: (int)HttpStatusCode.Unauthorized,
                            providerCode: "not_signed_in");
                    }

                    if (TryBuildCachedCatalog() is { Count: > 0 } currentCached)
                        return currentCached;

                    throw new AgentProviderException(
                        AgentProviderFailureKind.Authentication,
                        new InvalidOperationException("ChatGPT credentials changed during model discovery."),
                        statusCode: (int)HttpStatusCode.Conflict,
                        providerCode: "credential_revision_changed");
                }

                if (TryBuildCachedCatalog() is { Count: > 0 } fallbackCached)
                {
                    diagnostic?.Invoke(
                        "ChatGPT model discovery returned no recognized models; returning previously discovered models.");
                    return fallbackCached;
                }

                diagnostic?.Invoke("ChatGPT model discovery returned no recognized models.");
                return [];
            }
        }

        public async ValueTask<EndpointProbeReport> ProbeAsync(
            string model,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            using var lease = _transport.Acquire(CreateRequestClient);
            var client = lease.Client;
            var uri = new Uri(ProbeEndpointUri, "responses");

            try
            {
                var baseOutcome = await PostProbeAsync(client, uri, ResponsesBody(model), cancellationToken)
                    .ConfigureAwait(false);
                if (baseOutcome == EndpointProbeOutcome.AuthenticationFailed)
                    return Failed("The ChatGPT subscription backend rejected the credentials.");
                if (baseOutcome != EndpointProbeOutcome.Accepted)
                    return Failed("The ChatGPT subscription backend did not accept the Responses wire probe.");

                var functionCalling = await PostProbeAsync(
                        client, uri, ResponsesFunctionBody(model, strict: false), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var strictSchema = functionCalling &&
                                   await PostProbeAsync(
                                           client, uri, ResponsesFunctionBody(model, strict: true), cancellationToken)
                                       .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var image = await PostProbeAsync(client, uri, ResponsesImageBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var reasoning = await PostProbeAsync(client, uri, ResponsesReasoningBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;

                return new EndpointProbeReport(
                    new EndpointProbeCapabilities(
                        Responses: true,
                        ChatCompletions: false,
                        FunctionCalling: functionCalling,
                        StrictSchema: strictSchema,
                        ApplyPatch: false,
                        ImageInput: image,
                        Reasoning: reasoning,
                        PromptCaching: false));
            }
            catch (AgentProviderException exception) when (exception.Kind == AgentProviderFailureKind.Authentication)
            {
                return Failed("ChatGPT account is not signed in or credentials expired.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                               !cancellationToken.IsCancellationRequested)
            {
                return Failed(EndpointProbeHttp.Describe(exception));
            }

            static EndpointProbeReport Failed(string detail) => new(EndpointProbeCapabilities.None, detail);
        }

        private ChatGptAuthTransportHandler CreateTransportHandler() =>
            new(
                auth,
                options.NormalizedAccount,
                options.WorkspaceId,
                options.NormalizedOriginator,
                innerHandlerFactory?.Invoke(),
                logger);

        private HttpClient CreateTransportHttpClient(TimeSpan timeout) =>
            new(CreateTransportHandler(), disposeHandler: true)
            {
                Timeout = timeout
            };

        private static async Task<EndpointProbeOutcome> PostProbeAsync(
            HttpClient client,
            Uri uri,
            string body,
            CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode switch
            {
                >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => EndpointProbeOutcome.Accepted,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EndpointProbeOutcome.AuthenticationFailed,
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.UnprocessableEntity => EndpointProbeOutcome.Rejected,
                _ => EndpointProbeOutcome.Unavailable
            };
        }

        private IReadOnlyList<AgentModelDescriptor> TryBuildCachedCatalog()
        {
            var cached = auth.GetCachedModels(options.NormalizedAccount);
            if (cached.Count == 0) return [];
            return cached
                .Select(static model => new AgentModelDescriptor(
                    model.Id,
                    ChatGptProtocol.ProviderName,
                    "ChatGPT Subscription",
                    createdAt: null,
                    contextWindow: model.ContextWindow,
                    family: model.Family,
                    maxOutputTokens: model.MaxOutputTokens))
                .ToArray();
        }

        private static string? NormalizeReasoningEffort(string? effort)
        {
            if (effort is null) return null;
            var normalized = effort.Trim().ToLowerInvariant();
            return normalized switch
            {
                "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" => normalized,
                _ => throw new ArgumentException(
                    "The ChatGPT reasoning effort must be 'none', 'minimal', 'low', 'medium', 'high', 'xhigh', or 'max'.",
                    nameof(effort))
            };
        }

        private static Uri EnsureTrailingSlash(Uri endpoint) =>
            endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + '/');

        private static string ResponsesBody(string model) =>
            "{\"model\":" + JsonSerializer.Serialize(model, ChatGptJsonContext.Default.String) +
            ",\"instructions\":\"You are a helpful assistant.\"" +
            ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]" +
            ",\"store\":false,\"stream\":true}";

        private static string ResponsesFunctionBody(string model, bool strict)
        {
            var tool = "{\"type\":\"function\",\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                       "\"parameters\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                       "\"required\":[\"text\"],\"additionalProperties\":false},\"strict\":" +
                       (strict ? "true" : "false") + "}";
            return "{\"model\":" + JsonSerializer.Serialize(model, ChatGptJsonContext.Default.String) +
                   ",\"instructions\":\"You are a helpful assistant.\"" +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]" +
                   ",\"store\":false,\"stream\":true,\"tools\":[" + tool + "],\"tool_choice\":\"auto\"}";
        }

        private const string OnePixelPng =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

        private static string ResponsesImageBody(string model) =>
            "{\"model\":" + JsonSerializer.Serialize(model, ChatGptJsonContext.Default.String) +
            ",\"instructions\":\"You are a helpful assistant.\"" +
            ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}," +
            "{\"type\":\"input_image\",\"image_url\":\"data:image/png;base64," + OnePixelPng + "\"}]}]" +
            ",\"store\":false,\"stream\":true}";

        private static string ResponsesReasoningBody(string model) =>
            "{\"model\":" + JsonSerializer.Serialize(model, ChatGptJsonContext.Default.String) +
            ",\"instructions\":\"You are a helpful assistant.\"" +
            ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]" +
            ",\"store\":false,\"stream\":true,\"reasoning\":{\"effort\":\"low\"}}";
    }

    private sealed class SourceGenerationKey(
        string account,
        string? workspaceId,
        string? endpoint,
        string? vendor,
        string? reasoningEffort,
        bool requestReasoningSummary,
        string originator) : IEquatable<SourceGenerationKey>
    {
        private readonly string _account = account;
        private readonly string? _workspaceId = workspaceId;
        private readonly string? _endpoint = endpoint;
        private readonly string? _vendor = vendor;
        private readonly string? _reasoningEffort = reasoningEffort;
        private readonly bool _requestReasoningSummary = requestReasoningSummary;
        private readonly string _originator = originator;

        public bool Equals(SourceGenerationKey? other) =>
            other is not null &&
            string.Equals(_account, other._account, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_workspaceId, other._workspaceId, StringComparison.Ordinal) &&
            string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
            string.Equals(_vendor, other._vendor, StringComparison.Ordinal) &&
            string.Equals(_reasoningEffort, other._reasoningEffort, StringComparison.Ordinal) &&
            _requestReasoningSummary == other._requestReasoningSummary &&
            string.Equals(_originator, other._originator, StringComparison.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as SourceGenerationKey);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_account, StringComparer.OrdinalIgnoreCase);
            hash.Add(_workspaceId, StringComparer.Ordinal);
            hash.Add(_endpoint, StringComparer.Ordinal);
            hash.Add(_vendor, StringComparer.Ordinal);
            hash.Add(_reasoningEffort, StringComparer.Ordinal);
            hash.Add(_requestReasoningSummary);
            hash.Add(_originator, StringComparer.Ordinal);
            return hash.ToHashCode();
        }

        public override string ToString() =>
            $"ChatGptSourceGenerationKey {{ Account = {_account}, Endpoint = {_endpoint ?? "<default>"}, RequestReasoningSummary = {_requestReasoningSummary} }}";
    }
}

internal sealed class ChatGptSourceOptions
{
    public string? Provider { get; set; }

    public string? Account { get; set; }

    public string? WorkspaceId { get; set; }

    public Uri? Endpoint { get; set; }

    public string? Vendor { get; set; }

    public string? ReasoningEffort { get; set; }

    public bool RequestReasoningSummary { get; set; } = true;

    public string? Originator { get; set; }

    internal string NormalizedAccount => ChatGptAuthService.NormalizeAccount(Account);

    internal string NormalizedOriginator => string.IsNullOrWhiteSpace(Originator)
        ? ChatGptProtocol.DefaultOriginator
        : Originator.Trim();

    internal void Validate()
    {
        if (Provider is not null &&
            !string.Equals(Provider, ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The ChatGPT source Provider must be 'ChatGpt'.", nameof(Provider));

        _ = NormalizedAccount;

        if (WorkspaceId is not null && string.IsNullOrWhiteSpace(WorkspaceId))
            throw new ArgumentException("The ChatGPT source WorkspaceId must not be empty when present.", nameof(WorkspaceId));

        if (Originator is not null && string.IsNullOrWhiteSpace(Originator))
            throw new ArgumentException("The ChatGPT source Originator must not be empty when present.", nameof(Originator));

        if (ReasoningEffort is not null)
        {
            var normalized = ReasoningEffort.Trim().ToLowerInvariant();
            if (normalized is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new ArgumentException(
                    "The ChatGPT ReasoningEffort must be 'none', 'minimal', 'low', 'medium', 'high', 'xhigh', or 'max'.",
                    nameof(ReasoningEffort));
        }

        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException("The ChatGPT endpoint must be an absolute HTTP or HTTPS URI.", nameof(Endpoint));

        if (Vendor is not null && string.IsNullOrWhiteSpace(Vendor))
            throw new ArgumentException("The ChatGPT source Vendor must not be empty.", nameof(Vendor));
    }
}
