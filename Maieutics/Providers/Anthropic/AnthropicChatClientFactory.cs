using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Providers.Anthropic;

internal sealed class AnthropicChatClientFactory : IConfiguredChatClientFactory
{
    public string ProviderName => "Anthropic";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new AnthropicSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        options.Validate();
        return new AnthropicSource(options);
    }

    public static IChatClient Create(string model, AnthropicSourceOptions source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        // apply_patch is an OpenAI Responses wire concept; the Anthropic
        // Messages adapter only sees the general edit functions.
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new AnthropicMessagesChatClient(model, source.ApiKey, source.Endpoint)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    private sealed class AnthropicSource(AnthropicSourceOptions options)
        : IConfiguredChatClientSource, IModelDiscoverySource
    {
        private static readonly HttpClient DiscoveryHttpClient = new();

        public string ProviderName => "Anthropic";

        public object ClientGenerationKey { get; } =
            new SourceGenerationKey(options.ApiKey, options.Endpoint?.AbsoluteUri);

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri? EndpointUri => options.Endpoint;

        public string? Vendor => options.Vendor;

        /// <summary>The Messages API can express Anthropic's server-executed web search tool;
        /// it has no native equivalent for the other hosted capability names. The local terminal
        /// tools travel as ordinary function definitions.</summary>
        public IReadOnlyList<string> FormatCapabilities => ["WebSearch", "ImageInput", "Shell"];

        public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities)
        {
            ArgumentNullException.ThrowIfNull(resolvedCapabilities);
            return AnthropicChatClientFactory.Create(model, options);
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

                DateTime? createdAt = null;
                if (model.TryGetProperty("created_at", out var createdElement) &&
                    createdElement.TryGetDateTime(out var createdDt))
                    createdAt = createdDt;

                models.Add(new AgentModelDescriptor(id, "Anthropic", "Anthropic", createdAt));
            }

            return models;
        }
    }

    private sealed class SourceGenerationKey(string apiKey, string? endpoint) : IEquatable<SourceGenerationKey>
    {
        private readonly string _apiKey = apiKey;
        private readonly string? _endpoint = endpoint;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as SourceGenerationKey);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(_apiKey),
                _endpoint is null ? 0 : StringComparer.Ordinal.GetHashCode(_endpoint));
        }

        public override string ToString()
        {
            return $"SourceGenerationKey {{ ApiKey = <redacted>, Endpoint = {_endpoint ?? "<default>"} }}";
        }
    }
}
