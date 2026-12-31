using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Probing;
using Maieutics.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.Gemini;

internal sealed class GeminiChatClientFactory : IConfiguredChatClientFactory
{
    private readonly EndpointProbeStore? _probes;
    private readonly ILogger? _logger;
    private readonly ApiKeySecretStore? _apiKeySecrets;

    public GeminiChatClientFactory(
        EndpointProbeStore probes,
        ILoggerFactory loggerFactory,
        ApiKeySecretStore apiKeySecrets)
    {
        _probes = probes;
        _logger = loggerFactory.CreateLogger("Maieutics.Providers.Gemini");
        _apiKeySecrets = apiKeySecrets;
    }

    internal GeminiChatClientFactory()
    {
    }

    public string ProviderName => "Google";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new GeminiSourceOptions();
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
        return new GeminiSource(
            options,
            _probes,
            _logger is null ? null : message => _logger.LogWarning("{ProviderDiagnostic}", message));
    }

    /// <summary>Creates a client over an already authenticated HTTP client, for sources whose
    /// credentials are resolved outside the configuration binder.</summary>
    internal static IChatClient Create(
        string model,
        HttpClient httpClient,
        GeminiChatSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(settings);
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new GeminiChatClient(model, httpClient, settings)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    internal static IChatClient Create(string model, GeminiSourceOptions source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        return Create(model, source, ChatClientProfileSettings.Default);
    }

    internal static IChatClient Create(
        string model,
        GeminiSourceOptions source,
        ChatClientProfileSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);
        source.Validate();
        settings.Validate();
        var chatSettings = source.ResolveSettings(settings.MaxOutputTokens, settings.ReasoningEffort);
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new GeminiChatClient(
                model,
                source.ApiKey,
                source.Endpoint,
                chatSettings)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    private sealed class GeminiSource(
        GeminiSourceOptions options,
        EndpointProbeStore? probes,
        Action<string>? diagnostic)
        : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource
    {
        private readonly ProviderHttp.SourceClient _transport = new();

        public void Dispose() => _transport.Dispose();

        public string ProviderName => "Google";

        public object ClientGenerationKey { get; } = new SourceGenerationKey(
            options.ApiKey,
            options.Endpoint?.AbsoluteUri,
            options.MaxOutputTokens,
            options.ThinkingBudgetTokens,
            options.ThinkingLevel,
            options.IncludeThoughts,
            options.GoogleSearch,
            options.CachedContent);

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri? EndpointUri => options.Endpoint;

        public string? Vendor => options.Vendor;

        /// <summary>Gemini serves server-executed Google Search grounding, inline images, and
        /// inline PDF documents; local terminal tools travel as ordinary function declarations.</summary>
        public IReadOnlyList<string> FormatCapabilities =>
            ["WebSearch", "ImageInput", "DocumentInput", "Shell"];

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
            var endpointKey = options.Endpoint?.AbsoluteUri ?? GeminiChatClient.DefaultEndpoint.AbsoluteUri;
            var effective = settings;
            if (probes?.IsNegative(endpointKey, model, "Reasoning") == true)
                effective = effective with { ReasoningEffort = "none" };
            var chatSettings = options.ResolveSettings(effective.MaxOutputTokens, effective.ReasoningEffort);
            var lease = _transport.Acquire(() => GeminiChatClient.CreatePooledHttpClient(options.ApiKey, options.Endpoint));
            try
            {
                var client = new Plugins.OwnedHttpClientChatClient(
                    GeminiChatClientFactory.Create(model, lease.Client, chatSettings), lease);
                return new CapabilityDegradationChatClient(
                    client,
                    probes,
                    endpointKey,
                    model,
                    wireFlavor: null,
                    applyPatchEnabled: false,
                    reasoningEnabled: chatSettings.ThinkingEnabled,
                    promptCachingEnabled: false,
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

        public Uri ProbeEndpointUri => options.Endpoint ?? GeminiChatClient.DefaultEndpoint;

        /// <summary>Probes generateContent for function calling, image input, thinking, and the
        /// Google Search tool. Gemini has no strict-schema flag, so that capability stays false
        /// even when function calling works.</summary>
        public async ValueTask<EndpointProbeReport> ProbeAsync(
            string model,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            var endpoint = GeminiChatClient.BuildVersionedUri(
                GeminiChatClient.NormalizeEndpoint(ProbeEndpointUri),
                $"models/{Uri.EscapeDataString(model)}:generateContent");
            try
            {
                var baseProbe = await PostProbeAsync(GenerateBody(), cancellationToken).ConfigureAwait(false);
                if (baseProbe == EndpointProbeOutcome.AuthenticationFailed)
                    return Failed("The endpoint rejected the probe credentials.");
                if (baseProbe != EndpointProbeOutcome.Accepted)
                    return Failed("The endpoint did not accept the Gemini generateContent wire.");

                var functionCalling = await PostProbeAsync(FunctionBody(), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var image = await PostProbeAsync(ImageBody(), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var reasoning = await PostProbeAsync(ReasoningBody(), cancellationToken)
                    .ConfigureAwait(false) == EndpointProbeOutcome.Accepted;
                var grounding = await PostProbeAsync(GroundingBody(), cancellationToken)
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
                        PromptCaching: false),
                    grounding ? null : "The endpoint rejected the Google Search grounding tool.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                               !cancellationToken.IsCancellationRequested)
            {
                return Failed(EndpointProbeHttp.Describe(exception));
            }

            EndpointProbeReport Failed(string detail) => new(EndpointProbeCapabilities.None, detail);

            async Task<EndpointProbeOutcome> PostProbeAsync(string body, CancellationToken token)
            {
                return await EndpointProbeHttp.PostAsync(
                        endpoint,
                        body,
                        request => request.Headers.Add("x-goog-api-key", options.ApiKey),
                        token)
                    .ConfigureAwait(false);
            }
        }

        private static string GenerateBody()
        {
            return "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                   "\"generationConfig\":{\"maxOutputTokens\":1}}";
        }

        private static string FunctionBody()
        {
            return "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                   "\"generationConfig\":{\"maxOutputTokens\":1}," +
                   "\"tools\":[{\"functionDeclarations\":[{\"name\":\"probe_echo\"," +
                   "\"description\":\"Echo the probe value.\",\"parameters\":{\"type\":\"object\"," +
                   "\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}}]}]}";
        }

        private static string ImageBody()
        {
            return "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}," +
                   "{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"" +
                   "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=" +
                   "\"}}]}],\"generationConfig\":{\"maxOutputTokens\":1}}";
        }

        private static string ReasoningBody()
        {
            return "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                   "\"generationConfig\":{\"maxOutputTokens\":1024," +
                   "\"thinkingConfig\":{\"thinkingBudget\":1024,\"includeThoughts\":true}}}";
        }

        private static string GroundingBody()
        {
            return "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                   "\"generationConfig\":{\"maxOutputTokens\":1}," +
                   "\"tools\":[{\"googleSearch\":{}}]}";
        }

        public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            var baseEndpoint = GeminiChatClient.NormalizeEndpoint(
                options.Endpoint ?? GeminiChatClient.DefaultEndpoint);
            var models = new List<AgentModelDescriptor>();
            string? pageToken = null;
            for (var page = 0; page < 20; page++)
            {
                var relative = "models?pageSize=1000" +
                               (pageToken is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    GeminiChatClient.BuildVersionedUri(baseEndpoint, relative));
                request.Headers.Add("x-goog-api-key", options.ApiKey);
                using var response = await ProviderHttp.Discovery.SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(body);
                if (!document.RootElement.TryGetProperty("models", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                    break;

                foreach (var model in items.EnumerateArray())
                {
                    var name = model.TryGetProperty("name", out var nameElement) &&
                               nameElement.ValueKind == JsonValueKind.String
                        ? nameElement.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    var id = name.StartsWith("models/", StringComparison.Ordinal)
                        ? name["models/".Length..]
                        : name;
                    models.Add(new AgentModelDescriptor(
                        id,
                        "Google",
                        "Google",
                        createdAt: null,
                        contextWindow: ModelDiscoveryMetadata.ReadContextWindow(model) ??
                                       ReadLong(model, "inputTokenLimit"),
                        family: model.TryGetProperty("displayName", out var displayName) &&
                                displayName.ValueKind == JsonValueKind.String
                            ? displayName.GetString()
                            : null,
                        maxOutputTokens: ModelDiscoveryMetadata.ReadMaxOutputTokens(model) ??
                                         ReadLong(model, "outputTokenLimit"),
                        inputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: true),
                        outputModalities: ModelDiscoveryMetadata.ReadModalities(model, input: false),
                        generationMethods: ModelDiscoveryMetadata.ReadGenerationMethods(model)));
                }

                if (!document.RootElement.TryGetProperty("nextPageToken", out var next) ||
                    next.ValueKind != JsonValueKind.String ||
                    next.GetString() is not { Length: > 0 } token)
                    break;

                pageToken = token;
            }

            return models;
        }

        private static long? ReadLong(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number &&
                   value.TryGetInt64(out var number)
                ? number
                : null;
        }
    }

    private sealed class SourceGenerationKey(
        string apiKey,
        string? endpoint,
        int? maxOutputTokens,
        int? thinkingBudgetTokens,
        string? thinkingLevel,
        bool includeThoughts,
        bool googleSearch,
        string? cachedContent) : IEquatable<SourceGenerationKey>
    {
        private readonly string _apiKey = apiKey;
        private readonly string? _cachedContent = cachedContent;
        private readonly string? _endpoint = endpoint;
        private readonly bool _googleSearch = googleSearch;
        private readonly bool _includeThoughts = includeThoughts;
        private readonly int? _maxOutputTokens = maxOutputTokens;
        private readonly int? _thinkingBudgetTokens = thinkingBudgetTokens;
        private readonly string? _thinkingLevel = thinkingLevel;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
                   _maxOutputTokens == other._maxOutputTokens &&
                   _thinkingBudgetTokens == other._thinkingBudgetTokens &&
                   string.Equals(_thinkingLevel, other._thinkingLevel, StringComparison.Ordinal) &&
                   _includeThoughts == other._includeThoughts &&
                   _googleSearch == other._googleSearch &&
                   string.Equals(_cachedContent, other._cachedContent, StringComparison.Ordinal);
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
                _thinkingLevel is null ? 0 : StringComparer.Ordinal.GetHashCode(_thinkingLevel),
                _includeThoughts,
                _googleSearch,
                _cachedContent is null ? 0 : StringComparer.Ordinal.GetHashCode(_cachedContent));
        }

        public override string ToString()
        {
            return $"SourceGenerationKey {{ ApiKey = <redacted>, Endpoint = {_endpoint ?? "<default>"} }}";
        }
    }
}
