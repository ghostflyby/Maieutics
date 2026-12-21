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
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message),
            _innerHandlerFactory);
    }

    private sealed class ChatGptSource(
        ChatGptSourceOptions options,
        ChatGptAuthService auth,
        EndpointProbeStore? probes,
        Action<string>? diagnostic,
        Func<HttpMessageHandler>? innerHandlerFactory)
        : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource, IChatGptModelSource
    {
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
            ["WebSearch", "ImageInput", "Shell", "ApplyPatch"];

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

            var applyPatch = resolvedCapabilities.Contains("ApplyPatch", StringComparer.Ordinal) &&
                             probes?.IsNegative(endpointKey, model, "ApplyPatch") != true;

            var httpClient = CreateTransportHttpClient(Timeout.InfiniteTimeSpan);
            var clientOptions = new OpenAIClientOptions
            {
                Endpoint = endpoint,
                Transport = new HttpClientPipelineTransport(httpClient)
            };
            var sdk = new OpenAIClient(new ApiKeyCredential("chatgpt-oauth"), clientOptions);

#pragma warning disable OPENAI001
            IChatClient core = sdk.GetResponsesClient().AsIChatClient(model);
            core = new ResponsesReasoningSummaryChatClient(core);
            if (applyPatch)
                core = new ResponsesApplyPatchChatClient(core, ApplyPatchFunctions.ToolName);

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
                                ResponseReasoningSummaryVerbosity.Concise;
                        responses.ReasoningOptions = reasoningOptions;
                    }

                    return responses;
                };
            });
#pragma warning restore OPENAI001

            core = new ChatGptResponsesAdapterChatClient(core);
            var hidden = applyPatch
                ? ApplyPatchFunctions.ResponsesHiddenToolNames
                : ApplyPatchFunctions.NonResponsesHiddenToolNames;
            var fallbackHidden = applyPatch
                ? ApplyPatchFunctions.NonResponsesHiddenToolNames
                : hidden;

            var client = new CapabilityDegradationChatClient(
                new ToolVisibilityChatClient(
                    new ProviderErrorChatClient(core),
                    hidden,
                    fallbackHidden),
                probes,
                endpointKey,
                model,
                wireFlavor: "Responses",
                applyPatchEnabled: applyPatch,
                reasoningEnabled: reasoningEffort is not null || requestSummary,
                promptCachingEnabled: false,
                fallbackOptions: null,
                flavorFallback: null,
                diagnostic);

            return new OwnedHttpClientChatClient(client, httpClient);
        }

        public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            using var client = CreateTransportHttpClient(TimeSpan.FromSeconds(20));
            var uri = new Uri(
                ProbeEndpointUri,
                $"models?client_version={Uri.EscapeDataString(ChatGptProtocol.DefaultClientVersion)}");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (AgentProviderException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                diagnostic?.Invoke(
                    $"ChatGPT model discovery failed ({exception.GetType().Name}); using fallback model catalog.");
                return BuildFallbackCatalog();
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
                    diagnostic?.Invoke(
                        $"ChatGPT model discovery returned HTTP {(int)response.StatusCode}; using fallback model catalog.");
                    return BuildFallbackCatalog();
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var parsed = TryParseModels(body);
                if (parsed.Count > 0) return parsed;

                diagnostic?.Invoke("ChatGPT model discovery returned no recognized models; using fallback model catalog.");
                return BuildFallbackCatalog();
            }
        }

        public async ValueTask<EndpointProbeReport> ProbeAsync(
            string model,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            using var client = CreateTransportHttpClient(TimeSpan.FromSeconds(30));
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
                var applyPatch = await PostProbeAsync(client, uri, ResponsesApplyPatchBody(model), cancellationToken)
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
                        ApplyPatch: applyPatch,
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

        private HttpClient CreateTransportHttpClient(TimeSpan timeout)
        {
            var handler = new ChatGptAuthTransportHandler(
                auth,
                options.NormalizedAccount,
                options.WorkspaceId,
                options.NormalizedOriginator,
                innerHandlerFactory?.Invoke());
            return new HttpClient(handler, disposeHandler: true)
            {
                Timeout = timeout
            };
        }

        private static async Task<EndpointProbeOutcome> PostProbeAsync(
            HttpClient client,
            Uri uri,
            string body,
            CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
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

        private static IReadOnlyList<AgentModelDescriptor> TryParseModels(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                JsonElement listElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("models", out var modelsProp) &&
                    modelsProp.ValueKind == JsonValueKind.Array)
                {
                    listElement = modelsProp;
                }
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("data", out var dataProp) &&
                         dataProp.ValueKind == JsonValueKind.Array)
                {
                    listElement = dataProp;
                }
                else
                {
                    return [];
                }

                var result = new List<AgentModelDescriptor>(listElement.GetArrayLength());
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in listElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = TryReadString(item, "slug") ?? TryReadString(item, "id");
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;

                    result.Add(new AgentModelDescriptor(
                        id,
                        ChatGptProtocol.ProviderName,
                        "ChatGPT Subscription",
                        createdAt: null,
                        contextWindow: ModelDiscoveryMetadata.ReadContextWindow(item),
                        family: TryReadString(item, "family"),
                        maxOutputTokens: ModelDiscoveryMetadata.ReadMaxOutputTokens(item),
                        inputModalities: ModelDiscoveryMetadata.ReadModalities(item, input: true),
                        outputModalities: ModelDiscoveryMetadata.ReadModalities(item, input: false),
                        generationMethods: ModelDiscoveryMetadata.ReadGenerationMethods(item)));
                }

                return result;
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private static IReadOnlyList<AgentModelDescriptor> BuildFallbackCatalog() =>
            ChatGptProtocol.FallbackModels
                .Select(static model => new AgentModelDescriptor(
                    model.Id,
                    ChatGptProtocol.ProviderName,
                    "ChatGPT Subscription",
                    createdAt: null,
                    contextWindow: model.ContextWindow))
                .ToArray();

        private static string? TryReadString(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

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

        private static string ResponsesApplyPatchBody(string model) =>
            "{\"model\":" + JsonSerializer.Serialize(model, ChatGptJsonContext.Default.String) +
            ",\"instructions\":\"You are a helpful assistant.\"" +
            ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]" +
            ",\"store\":false,\"stream\":true,\"tools\":[{\"type\":\"apply_patch\"}]}";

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
