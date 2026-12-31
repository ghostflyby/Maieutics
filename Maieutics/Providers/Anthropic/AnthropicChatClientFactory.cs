using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Probing;
using Maieutics.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.Anthropic;

internal sealed class AnthropicChatClientFactory : IConfiguredChatClientFactory
{
    private readonly EndpointProbeStore? _probes;
    private readonly ILogger? _logger;
    private readonly ApiKeySecretStore? _apiKeySecrets;

    public AnthropicChatClientFactory(
        EndpointProbeStore probes,
        ILoggerFactory loggerFactory,
        ApiKeySecretStore apiKeySecrets)
    {
        _probes = probes;
        _logger = loggerFactory.CreateLogger("Maieutics.Providers.Anthropic");
        _apiKeySecrets = apiKeySecrets;
    }

    internal AnthropicChatClientFactory()
    {
    }

    public string ProviderName => "Anthropic";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new AnthropicSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        if (string.IsNullOrWhiteSpace(options.ApiKey) && !string.IsNullOrWhiteSpace(options.ApiKeySecret))
        {
            if (_apiKeySecrets is null)
                throw new InvalidOperationException("API key secret storage is not available in this host.");
            var secret = _apiKeySecrets.TryGet(options.ApiKeySecret);
            if (string.IsNullOrWhiteSpace(secret))
                throw new InvalidOperationException(
                    $"API key secret '{options.ApiKeySecret}' for source '{sourceId}' was not found in secret storage.");
            options.ApiKey = secret;
        }
        options.Validate();
        return new AnthropicSource(
            options,
            _probes,
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message));
    }

    public static IChatClient Create(string model, AnthropicSourceOptions source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        return Create(model, source, ChatClientProfileSettings.Default);
    }

    public static IChatClient Create(
        string model,
        AnthropicSourceOptions source,
        ChatClientProfileSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);
        source.Validate();
        settings.Validate();
        return Create(model, source, source.ResolveSettings(settings.MaxOutputTokens, settings.ReasoningEffort));
    }

    internal static IChatClient Create(
        string model,
        HttpClient httpClient,
        AnthropicChatSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(settings);
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new AnthropicMessagesChatClient(model, httpClient, settings)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    internal static IChatClient Create(
        string model,
        AnthropicSourceOptions source,
        AnthropicChatSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);
        // apply_patch is an OpenAI Responses wire concept; the Anthropic
        // Messages adapter only sees the general edit functions.
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new AnthropicMessagesChatClient(
                model,
                source.ApiKey,
                source.Endpoint,
                settings)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    private sealed class AnthropicSource(
        AnthropicSourceOptions options,
        EndpointProbeStore? probes,
        Action<string>? diagnostic)
        : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource
    {
        private readonly ProviderHttp.SourceClient _transport = new();

        public void Dispose() => _transport.Dispose();

        public string ProviderName => "Anthropic";

        public object ClientGenerationKey { get; } =
            new SourceGenerationKey(
                options.ApiKey,
                options.Endpoint?.AbsoluteUri,
                options.MaxOutputTokens,
                options.ThinkingBudgetTokens,
                options.ThinkingEffort,
                options.PromptCaching);

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri? EndpointUri => options.Endpoint;

        public string? Vendor => options.Vendor;

        public IReadOnlyList<string> FormatCapabilities =>
            ["WebSearch", "WebFetch", "CodeInterpreter", "ImageInput", "DocumentInput", "Shell"];

        public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities)
        {
            return Create(model, ChatClientProfileSettings.Default, resolvedCapabilities);
        }

        public IChatClient Create(
            string model,
            ChatClientProfileSettings settings,
            IReadOnlyList<string> resolvedCapabilities)
        {
            ArgumentNullException.ThrowIfNull(resolvedCapabilities);
            ArgumentNullException.ThrowIfNull(settings);
            var endpointKey = options.Endpoint?.AbsoluteUri ?? "https://api.anthropic.com/";
            var effective = probes?.IsNegative(endpointKey, model, "Reasoning") == true
                ? settings with { ReasoningEffort = null }
                : settings;
            var chatSettings = options.ResolveSettings(effective.MaxOutputTokens, effective.ReasoningEffort);
            if (probes?.IsNegative(endpointKey, model, "Reasoning") == true)
                chatSettings = chatSettings with { ThinkingBudgetTokens = null, ThinkingEffort = null };
            if (probes?.IsNegative(endpointKey, model, "PromptCaching") == true)
                chatSettings = chatSettings with { PromptCaching = false };

            var lease = _transport.Acquire(() => AnthropicMessagesChatClient.CreatePooledHttpClient(options.ApiKey, options.Endpoint));
            try
            {
                var client = new Plugins.OwnedHttpClientChatClient(
                    AnthropicChatClientFactory.Create(model, lease.Client, chatSettings), lease);
                return new CapabilityDegradationChatClient(
                    client,
                    probes,
                    endpointKey,
                    model,
                    wireFlavor: null,
                    applyPatchEnabled: false,
                    reasoningEnabled: chatSettings.ThinkingBudgetTokens is not null || chatSettings.ThinkingEffort is not null,
                    promptCachingEnabled: chatSettings.PromptCaching,
                    fallbackOptions: null,
                    flavorFallback: null,
                    diagnostic);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        public Uri ProbeEndpointUri => options.Endpoint ?? new Uri("https://api.anthropic.com/");

        /// <summary>Probes the Messages wire for tool use, image input, extended thinking, and
        /// prompt-cache breakpoints. Anthropic has no strict-schema flag, so that capability
        /// stays false even when function calling works.</summary>
        public async ValueTask<EndpointProbeReport> ProbeAsync(
            string model,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            var endpoint = new Uri(EnsureTrailingSlash(ProbeEndpointUri), "v1/messages");
            try
            {
                var baseProbe = await ProbeWireAsync(MessagesBody(model), cancellationToken).ConfigureAwait(false);
                if (baseProbe == EndpointProbeOutcome.AuthenticationFailed)
                    return Failed("The endpoint rejected the probe credentials.");
                if (baseProbe != EndpointProbeOutcome.Accepted)
                    return Failed("The endpoint did not accept the Messages wire.");

                var functionCalling = await ProbeWireAsync(FunctionBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var image = await ProbeWireAsync(ImageBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var reasoning = await ProbeWireAsync(ReasoningBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var caching = await ProbeWireAsync(CachingBody(model), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                return new EndpointProbeReport(
                    new EndpointProbeCapabilities(
                        Responses: false,
                        ChatCompletions: false,
                        FunctionCalling: functionCalling,
                        StrictSchema: false,
                        ApplyPatch: false,
                        ImageInput: image,
                        Reasoning: reasoning,
                        PromptCaching: caching));
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                               !cancellationToken.IsCancellationRequested)
            {
                return Failed(EndpointProbeHttp.Describe(exception));
            }

            EndpointProbeReport Failed(string detail) => new(EndpointProbeCapabilities.None, detail);

            async Task<EndpointProbeOutcome> ProbeWireAsync(string body, CancellationToken token)
            {
                return await EndpointProbeHttp.PostAsync(
                        endpoint,
                        body,
                        request =>
                        {
                            request.Headers.Add("x-api-key", options.ApiKey);
                            request.Headers.Add("anthropic-version", "2023-06-01");
                        },
                        token)
                    .ConfigureAwait(false);
            }
        }

        private static Uri EnsureTrailingSlash(Uri endpoint)
        {
            return endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + '/');
        }

        private static string MessagesBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]}";
        }

        private static string FunctionBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                   "\"tools\":[{\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                   "\"input_schema\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                   "\"required\":[\"text\"],\"additionalProperties\":false}}]}";
        }

        private static string ImageBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":[" +
                   "{\"type\":\"text\",\"text\":\"ping\"},{\"type\":\"image\",\"source\":{\"type\":\"base64\"," +
                   "\"media_type\":\"image/png\",\"data\":\"" +
                   "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=" +
                   "\"}}]}]}";
        }

        private static string ReasoningBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"max_tokens\":1024,\"thinking\":{\"type\":\"adaptive\"}," +
                   "\"output_config\":{\"effort\":\"low\"}," +
                   "\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]}";
        }

        private static string CachingBody(string model)
        {
            return "{\"model\":" + JsonSerializer.Serialize(model, EndpointProbeJsonContext.Default.String) +
                   ",\"max_tokens\":1,\"system\":[{\"type\":\"text\",\"text\":\"probe\"," +
                   "\"cache_control\":{\"type\":\"ephemeral\"}}]," +
                   "\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]}";
        }

        public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            var endpoint = options.Endpoint is null
                ? new Uri("https://api.anthropic.com/v1/models")
                : new Uri(options.Endpoint, "models");

            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add("x-api-key", options.ApiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");

            using var response = await ProviderHttp.Discovery.SendAsync(request, cancellationToken)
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

                DateTime? createdAt = null;
                if (model.TryGetProperty("created_at", out var createdElement) &&
                    createdElement.TryGetDateTime(out var createdDt))
                    createdAt = createdDt;

                models.Add(new AgentModelDescriptor(
                    id,
                    "Anthropic",
                    "Anthropic",
                    createdAt,
                    ModelDiscoveryMetadata.ReadContextWindow(model),
                    maxOutputTokens: ModelDiscoveryMetadata.ReadMaxOutputTokens(model),
                    inputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: true),
                    outputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: false),
                    generationMethods: ModelDiscoveryMetadata.ReadGenerationMethods(model)));
            }

            return models;
        }
    }

    private sealed class SourceGenerationKey(
        string apiKey,
        string? endpoint,
        int? maxOutputTokens,
        int? thinkingBudgetTokens,
        string? thinkingEffort,
        bool promptCaching) : IEquatable<SourceGenerationKey>
    {
        private readonly string _apiKey = apiKey;
        private readonly string? _endpoint = endpoint;
        private readonly int? _maxOutputTokens = maxOutputTokens;
        private readonly int? _thinkingBudgetTokens = thinkingBudgetTokens;
        private readonly string? _thinkingEffort = thinkingEffort;
        private readonly bool _promptCaching = promptCaching;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
                   _maxOutputTokens == other._maxOutputTokens &&
                   _thinkingBudgetTokens == other._thinkingBudgetTokens &&
                   string.Equals(_thinkingEffort, other._thinkingEffort, StringComparison.Ordinal) &&
                   _promptCaching == other._promptCaching;
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as SourceGenerationKey);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(_apiKey),
                _endpoint is null ? 0 : StringComparer.Ordinal.GetHashCode(_endpoint),
                _maxOutputTokens,
                _thinkingBudgetTokens,
                _thinkingEffort is null ? 0 : StringComparer.Ordinal.GetHashCode(_thinkingEffort),
                _promptCaching);
        }

        public override string ToString()
        {
            return $"SourceGenerationKey {{ ApiKey = <redacted>, Endpoint = {_endpoint ?? "<default>"} }}";
        }
    }
}
