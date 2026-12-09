using System.ClientModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace Maieutics.Providers.OpenAI;

internal sealed class OpenAiChatClientFactory : IConfiguredChatClientFactory
{
    private readonly EndpointProbeStore? _probes;
    private readonly ILogger? _logger;

    public OpenAiChatClientFactory(EndpointProbeStore? probes = null, ILoggerFactory? loggerFactory = null)
    {
        _probes = probes;
        _logger = loggerFactory?.CreateLogger("Maieutics.Providers.OpenAI");
    }

    public string ProviderName => "OpenAI";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new OpenAiSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        options.Validate();
        return new OpenAiSource(
            options,
            _probes,
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message));
    }

    private sealed class OpenAiSource(
        OpenAiSourceOptions options,
        EndpointProbeStore? probes,
        Action<string>? diagnostic)
        : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource
    {
        private static readonly HttpClient DiscoveryHttpClient = new();

        public string ProviderName => "OpenAI";

        public object ClientGenerationKey { get; } = new SourceGenerationKey(
            options.ApiFlavor,
            options.RequestReasoningSummary,
            options.ApiKey,
            options.Endpoint?.AbsoluteUri,
            options.Vendor,
            options.MaxOutputTokens,
            options.ReasoningEffort);

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri? EndpointUri => options.Endpoint;

        public string? Vendor => options.Vendor;

        public IReadOnlyList<string> FormatCapabilities => options.ApiFlavor switch
        {
            OpenAiApiFlavor.Responses =>
            [
                "WebSearch",
                "FileSearch",
                "CodeInterpreter",
                "ComputerUse",
                "ImageGeneration",
                "ImageInput",
                "Shell",
                "ApplyPatch",
                "Mcp"
            ],
            OpenAiApiFlavor.ChatCompletions => ["ImageInput", "Shell"],
            _ => throw new UnreachableException()
        };

        public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities)
        {
            return Create(model, ChatClientProfileSettings.Default, resolvedCapabilities);
        }

        public IChatClient Create(
            string model,
            ChatClientProfileSettings settings,
            IReadOnlyList<string> resolvedCapabilities)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            ArgumentNullException.ThrowIfNull(resolvedCapabilities);
            ArgumentNullException.ThrowIfNull(settings);
            settings.Validate();
            var maxOutputTokens = settings.MaxOutputTokens ?? options.MaxOutputTokens;
            var reasoningEffort = NormalizeReasoningEffort(settings.ReasoningEffort ?? options.ReasoningEffort);
            var endpointKey = options.Endpoint?.AbsoluteUri ?? "https://api.openai.com/v1/";
            var flavor = options.ApiFlavor;
            if (flavor == OpenAiApiFlavor.Responses &&
                probes?.IsNegative(endpointKey, model, "Responses") == true)
                flavor = OpenAiApiFlavor.ChatCompletions;
            if (probes?.IsNegative(endpointKey, model, "Reasoning") == true) reasoningEffort = null;

            var applyPatch = flavor == OpenAiApiFlavor.Responses &&
                             resolvedCapabilities.Contains("ApplyPatch", StringComparer.Ordinal) &&
                             probes?.IsNegative(endpointKey, model, "ApplyPatch") != true;
            var credential = new ApiKeyCredential(options.ApiKey);
            var clientOptions = new OpenAIClientOptions();
            if (options.Endpoint is not null) clientOptions.Endpoint = options.Endpoint;
            var openAiClient = new OpenAIClient(credential, clientOptions);

#pragma warning disable OPENAI001 // The OpenAI .NET Responses surface is currently marked experimental.
            var client = CreateCore(openAiClient, model, flavor, applyPatch);
            if (flavor == OpenAiApiFlavor.ChatCompletions)
                client = new FunctionToolOnlyChatClient(client);
            IChatClient? flavorFallback = null;
            if (flavor == OpenAiApiFlavor.Responses)
            {
                var chatFallback = CreateCore(
                    openAiClient, model, OpenAiApiFlavor.ChatCompletions, useApplyPatch: false);
                flavorFallback = new ToolVisibilityChatClient(
                    new FunctionToolOnlyChatClient(new ProviderErrorChatClient(chatFallback)),
                    ApplyPatchFunctions.NonResponsesHiddenToolNames);
            }

            var hidden = applyPatch
                ? ApplyPatchFunctions.ResponsesHiddenToolNames
                : ApplyPatchFunctions.NonResponsesHiddenToolNames;
            var fallbackHidden = applyPatch
                ? ApplyPatchFunctions.NonResponsesHiddenToolNames
                : hidden;
#pragma warning restore OPENAI001

            return new CapabilityDegradationChatClient(
                new ToolVisibilityChatClient(
                    new ProviderErrorChatClient(client),
                    hidden,
                    fallbackHidden),
                probes,
                endpointKey,
                model,
                flavor == OpenAiApiFlavor.Responses ? "Responses" : "ChatCompletions",
                applyPatch,
                reasoningEffort is not null,
                promptCachingEnabled: false,
                fallbackOptions: null,
                flavorFallback,
                diagnostic);

#pragma warning disable OPENAI001
            IChatClient CreateCore(
                OpenAIClient sdk,
                string requestedModel,
                OpenAiApiFlavor requestedFlavor,
                bool useApplyPatch)
            {
                var core = requestedFlavor switch
                {
                    OpenAiApiFlavor.Responses => sdk.GetResponsesClient().AsIChatClient(requestedModel),
                    OpenAiApiFlavor.ChatCompletions => sdk.GetChatClient(requestedModel).AsIChatClient(),
                    _ => throw new UnreachableException()
                };

                // The Responses API executes built-in tools server-side and has no wire cap for
                // them, so a configured endpoint limit is enforced by counting the built-in calls
                // the response surfaces. It wraps the raw mapping so no projection can hide a call.
                core = new BuiltinToolCallLimitChatClient(core);
                if (requestedFlavor == OpenAiApiFlavor.Responses)
                    core = new ResponsesReasoningSummaryChatClient(core);

                // The Responses flavor declares OpenAI's built-in apply_patch tool and keeps the
                // same-named local function off the wire; the adapter projects the built-in call
                // onto the function contract so the runtime's apply_patch function executes it.
                core = useApplyPatch
                    ? new ResponsesApplyPatchChatClient(core, ApplyPatchFunctions.ToolName)
                    : core;

                return new ConfigureOptionsChatClient(core, chatOptions =>
                {
                    var factory = chatOptions.RawRepresentationFactory;
                    chatOptions.RawRepresentationFactory = chatClient =>
                    {
                        var disableReasoning = chatOptions.AdditionalProperties?
                            .ContainsKey(AgentChatOptionKeys.DisableReasoning) == true;
                        var effectiveReasoning = disableReasoning ? null : reasoningEffort;
                        var raw = factory?.Invoke(chatClient);
                        switch (requestedFlavor)
                        {
                            case OpenAiApiFlavor.Responses:
                                var responses = raw as CreateResponseOptions ??
                                                new CreateResponseOptions { StoredOutputEnabled = false };
                                if (maxOutputTokens is { } responseMax)
                                    responses.MaxOutputTokenCount = responseMax;
                                if (effectiveReasoning is not null || options.RequestReasoningSummary)
                                {
                                    var reasoningOptions = new ResponseReasoningOptions();
                                    if (effectiveReasoning is not null)
                                        reasoningOptions.ReasoningEffortLevel =
                                            new ResponseReasoningEffortLevel(effectiveReasoning);
                                    if (options.RequestReasoningSummary)
                                        reasoningOptions.ReasoningSummaryVerbosity =
                                            ResponseReasoningSummaryVerbosity.Concise;
                                    responses.ReasoningOptions = reasoningOptions;
                                }
                                return responses;
                            case OpenAiApiFlavor.ChatCompletions:
                                var completions = raw as ChatCompletionOptions ??
                                                  new ChatCompletionOptions { StoredOutputEnabled = false };
                                if (maxOutputTokens is { } completionMax)
                                    completions.MaxOutputTokenCount = completionMax;
                                if (effectiveReasoning is not null)
                                    completions.ReasoningEffortLevel = new ChatReasoningEffortLevel(effectiveReasoning);
                                return completions;
                            default:
                                throw new UnreachableException();
                        }
                    };
                });
            }
#pragma warning restore OPENAI001
        }

        /// <summary>Validates the provider-neutral effort name and returns the wire spelling.
        /// Both OpenAI wire flavors accept the same vocabulary.</summary>
        private static string? NormalizeReasoningEffort(string? effort)
        {
            if (effort is null) return null;
            var normalized = effort.Trim().ToLowerInvariant();
            return normalized switch
            {
                "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" => normalized,
                _ => throw new ArgumentException(
                    "The OpenAI reasoning effort must be 'none', 'minimal', 'low', 'medium', 'high', 'xhigh', or 'max'.",
                    nameof(effort))
            };
        }

        public Uri ProbeEndpointUri => options.Endpoint ?? new Uri("https://api.openai.com/v1/");

        /// <summary>Runs the explicitly triggered probe sequence. Every request is a one-token
        /// generation unless the flavor requires otherwise; rejections are reported as
        /// unsupported capabilities instead of failing the whole probe.</summary>
        public async ValueTask<EndpointProbeReport> ProbeAsync(
            string model,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            var baseUri = EnsureTrailingSlash(ProbeEndpointUri);
            try
            {
                var responses = await ProbeWireAsync("responses", ResponsesBody(model, maxOutputTokens: 1), cancellationToken)
                    .ConfigureAwait(false);
                if (responses == EndpointProbeOutcome.AuthenticationFailed)
                    return Failed("The endpoint rejected the probe credentials.");
                if (responses == EndpointProbeOutcome.Unavailable)
                    return Failed("The Responses probe did not complete.");

                var chat = await ProbeWireAsync("chat/completions", ChatBody(model), cancellationToken)
                    .ConfigureAwait(false);
                if (chat == EndpointProbeOutcome.AuthenticationFailed)
                    return Failed("The endpoint rejected the probe credentials.");

                var responsesAccepted = responses == EndpointProbeOutcome.Accepted;
                var chatAccepted = chat == EndpointProbeOutcome.Accepted;
                var functionCalling = false;
                var strictSchema = false;
                if (responsesAccepted)
                {
                    functionCalling = await ProbeWireAsync(
                            "responses", ResponsesFunctionBody(model, strict: false), cancellationToken)
                        .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                    if (functionCalling)
                        strictSchema = await ProbeWireAsync(
                                "responses", ResponsesFunctionBody(model, strict: true), cancellationToken)
                            .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                }

                if (chatAccepted && !functionCalling)
                {
                    functionCalling = await ProbeWireAsync(
                            "chat/completions", ChatFunctionBody(model, strict: false), cancellationToken)
                        .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                    if (functionCalling)
                        strictSchema = await ProbeWireAsync(
                                "chat/completions", ChatFunctionBody(model, strict: true), cancellationToken)
                            .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                }

                var applyPatch = responsesAccepted &&
                                 await ProbeWireAsync("responses", ResponsesApplyPatchBody(model), cancellationToken)
                                     .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var image = responsesAccepted
                    ? await ProbeWireAsync("responses", ResponsesImageBody(model), cancellationToken)
                        .ConfigureAwait(false) == EndpointProbeOutcome.Accepted
                    : chatAccepted &&
                      await ProbeWireAsync("chat/completions", ChatImageBody(model), cancellationToken)
                          .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var reasoning = responsesAccepted
                    ? await ProbeWireAsync("responses", ResponsesReasoningBody(model), cancellationToken)
                        .ConfigureAwait(false) == EndpointProbeOutcome.Accepted
                    : chatAccepted &&
                      await ProbeWireAsync("chat/completions", ChatReasoningBody(model), cancellationToken)
                          .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;

                return new EndpointProbeReport(
                    new EndpointProbeCapabilities(
                        responsesAccepted,
                        chatAccepted,
                        functionCalling,
                        strictSchema,
                        applyPatch,
                        image,
                        reasoning,
                        PromptCaching: false),
                    responsesAccepted || chatAccepted
                        ? null
                        : "The endpoint did not accept either wire flavor.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                               !cancellationToken.IsCancellationRequested)
            {
                return Failed(EndpointProbeHttp.Describe(exception));
            }

            EndpointProbeReport Failed(string detail) =>
                new(EndpointProbeCapabilities.None, detail);

            async Task<EndpointProbeOutcome> ProbeWireAsync(string path, string body, CancellationToken token)
            {
                return await EndpointProbeHttp.PostAsync(
                        new Uri(baseUri, path),
                        body,
                        request => request.Headers.Authorization =
                            new AuthenticationHeaderValue("Bearer", options.ApiKey),
                        token)
                    .ConfigureAwait(false);
            }
        }

        private static Uri EnsureTrailingSlash(Uri endpoint)
        {
            return endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + '/');
        }

        private static string ResponsesBody(string model, int maxOutputTokens)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                   "\"max_output_tokens\":" + maxOutputTokens.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                   ",\"store\":false}";
        }

        private static string ChatBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                   "\"max_completion_tokens\":1,\"store\":false}";
        }

        private static string ResponsesFunctionBody(string model, bool strict)
        {
            var tool = "{\"type\":\"function\",\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                       "\"parameters\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                       "\"required\":[\"text\"],\"additionalProperties\":false},\"strict\":" +
                       (strict ? "true" : "false") + "}";
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                   "\"max_output_tokens\":1,\"store\":false,\"tools\":[" + tool + "],\"tool_choice\":\"auto\"}";
        }

        private static string ChatFunctionBody(string model, bool strict)
        {
            var tool = "{\"type\":\"function\",\"function\":{\"name\":\"probe_echo\"," +
                       "\"description\":\"Echo the probe value.\",\"parameters\":{\"type\":\"object\"," +
                       "\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]," +
                       "\"additionalProperties\":false},\"strict\":" + (strict ? "true" : "false") + "}}";
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                   "\"max_completion_tokens\":1,\"store\":false,\"tools\":[" + tool + "]}";
        }

        private static string ResponsesApplyPatchBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                   "\"max_output_tokens\":1,\"store\":false,\"tools\":[{\"type\":\"apply_patch\"}]}";
        }

        private const string OnePixelPng =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

        private static string ResponsesImageBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}," +
                   "{\"type\":\"input_image\",\"image_url\":\"data:image/png;base64," + OnePixelPng + "\"}]}]," +
                   "\"max_output_tokens\":1,\"store\":false}";
        }

        private static string ChatImageBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"ping\"}," +
                   "{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:image/png;base64," + OnePixelPng +
                   "\"}}]}],\"max_completion_tokens\":1,\"store\":false}";
        }

        private static string ResponsesReasoningBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                   "\"max_output_tokens\":1,\"store\":false,\"reasoning\":{\"effort\":\"low\"}}";
        }

        private static string ChatReasoningBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                   "\"max_completion_tokens\":1,\"store\":false,\"reasoning_effort\":\"low\"}";
        }

        public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            var endpoint = options.Endpoint is null
                ? new Uri("https://api.openai.com/v1/models")
                : new Uri(options.Endpoint, "models");

            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", options.ApiKey);

            using var response = await DiscoveryHttpClient.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            var modelsElement = document.RootElement.GetProperty("data");

            var models = new List<AgentModelDescriptor>(modelsElement.GetArrayLength());
            foreach (var model in modelsElement.EnumerateArray())
            {
                var id = model.GetProperty("id").GetString();
                if (string.IsNullOrWhiteSpace(id)) continue;

                var ownedBy = model.TryGetProperty("owned_by", out var ownedByElement)
                    ? ownedByElement.GetString()
                    : null;

                DateTime? createdAt = null;
                if (model.TryGetProperty("created", out var createdElement) &&
                    createdElement.TryGetInt64(out var createdUnix))
                    createdAt = DateTimeOffset.FromUnixTimeSeconds(createdUnix).UtcDateTime;

                models.Add(new AgentModelDescriptor(
                    id,
                    "OpenAI",
                    ownedBy,
                    createdAt,
                    ModelDiscoveryMetadata.ReadContextWindow(model),
                    family: null,
                    maxOutputTokens: ModelDiscoveryMetadata.ReadMaxOutputTokens(model),
                    inputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: true),
                    outputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: false),
                    generationMethods: ModelDiscoveryMetadata.ReadGenerationMethods(model)));
            }

            return models;
        }
    }

    private sealed class SourceGenerationKey(
        OpenAiApiFlavor apiFlavor,
        bool requestReasoningSummary,
        string apiKey,
        string? endpoint,
        string? vendor,
        int? maxOutputTokens,
        string? reasoningEffort) : IEquatable<SourceGenerationKey>
    {
        private readonly OpenAiApiFlavor _apiFlavor = apiFlavor;
        private readonly bool _requestReasoningSummary = requestReasoningSummary;
        private readonly string _apiKey = apiKey;
        private readonly string? _endpoint = endpoint;
        private readonly string? _vendor = vendor;
        private readonly int? _maxOutputTokens = maxOutputTokens;
        private readonly string? _reasoningEffort = reasoningEffort;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   _apiFlavor == other._apiFlavor &&
                   _requestReasoningSummary == other._requestReasoningSummary &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
                   string.Equals(_vendor, other._vendor, StringComparison.Ordinal) &&
                   _maxOutputTokens == other._maxOutputTokens &&
                   string.Equals(_reasoningEffort, other._reasoningEffort, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as SourceGenerationKey);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(
                _apiFlavor,
                _requestReasoningSummary,
                StringComparer.Ordinal.GetHashCode(_apiKey),
                _endpoint is null ? 0 : StringComparer.Ordinal.GetHashCode(_endpoint),
                _vendor is null ? 0 : StringComparer.Ordinal.GetHashCode(_vendor),
                _maxOutputTokens,
                _reasoningEffort is null ? 0 : StringComparer.Ordinal.GetHashCode(_reasoningEffort));
        }

        public override string ToString()
        {
            return
                $"SourceGenerationKey {{ ApiFlavor = {_apiFlavor}, RequestReasoningSummary = {_requestReasoningSummary}, ApiKey = <redacted>, Endpoint = {_endpoint ?? "<default>"}, Vendor = {_vendor ?? "<none>"} }}";
        }
    }
}

internal sealed class OpenAiSourceOptions
{
    public string? Provider { get; set; }

    public OpenAiApiFlavor ApiFlavor { get; set; } = OpenAiApiFlavor.Responses;

    public bool RequestReasoningSummary { get; set; }

    public string ApiKey { get; set; } = string.Empty;

    public Uri? Endpoint { get; set; }

    public string? Vendor { get; set; }

    /// <summary>Gets or sets the source-wide output ceiling, or null for the provider default.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Gets or sets the source-wide reasoning effort
    /// (<c>none</c>, <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, or
    /// <c>max</c>), or null to leave the provider default.</summary>
    public string? ReasoningEffort { get; set; }

    internal void Validate()
    {
        if (Provider is not null && !string.Equals(Provider, "OpenAI", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The OpenAI source Provider must be 'OpenAI'.", nameof(Provider));

        ArgumentException.ThrowIfNullOrWhiteSpace(ApiKey);
        if (!Enum.IsDefined(ApiFlavor))
            throw new ArgumentOutOfRangeException(nameof(ApiFlavor), ApiFlavor, "Unsupported OpenAI API flavor.");

        if (RequestReasoningSummary && ApiFlavor != OpenAiApiFlavor.Responses)
            throw new ArgumentException("Reasoning summaries require the Responses API.", nameof(RequestReasoningSummary));

        if (MaxOutputTokens is { } maxOutputTokens and < 1)
            throw new ArgumentOutOfRangeException(
                nameof(MaxOutputTokens),
                maxOutputTokens,
                "The OpenAI MaxOutputTokens must be at least 1.");

        if (ReasoningEffort is not null)
        {
            var normalized = ReasoningEffort.Trim().ToLowerInvariant();
            if (normalized is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new ArgumentException(
                    "The OpenAI ReasoningEffort must be 'none', 'minimal', 'low', 'medium', 'high', 'xhigh', or 'max'.",
                    nameof(ReasoningEffort));
        }

        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException("The OpenAI endpoint must be an absolute HTTP or HTTPS URI.",
                nameof(Endpoint));

        if (Vendor is not null && string.IsNullOrWhiteSpace(Vendor))
            throw new ArgumentException("The OpenAI source Vendor must not be empty.", nameof(Vendor));
    }
}
