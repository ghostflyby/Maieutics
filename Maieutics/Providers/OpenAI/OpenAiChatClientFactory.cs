using System.ClientModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace Maieutics.Providers.OpenAI;

internal sealed class OpenAiChatClientFactory : IConfiguredChatClientFactory
{
    public string ProviderName => "OpenAI";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new OpenAiSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        options.Validate();
        return new OpenAiSource(options);
    }

    private sealed class OpenAiSource(OpenAiSourceOptions options) : IConfiguredChatClientSource, IModelDiscoverySource
    {
        private static readonly HttpClient DiscoveryHttpClient = new();

        public string ProviderName => "OpenAI";

        public object ClientGenerationKey { get; } = new SourceGenerationKey(
            options.ApiFlavor,
            options.RequestReasoningSummary,
            options.ApiKey,
            options.Endpoint?.AbsoluteUri,
            options.Vendor);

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
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            ArgumentNullException.ThrowIfNull(resolvedCapabilities);
            var applyPatch = options.ApiFlavor == OpenAiApiFlavor.Responses &&
                             resolvedCapabilities.Contains("ApplyPatch", StringComparer.Ordinal);
            var credential = new ApiKeyCredential(options.ApiKey);
            var clientOptions = new OpenAIClientOptions();
            if (options.Endpoint is not null) clientOptions.Endpoint = options.Endpoint;
            var openAiClient = new OpenAIClient(credential, clientOptions);

#pragma warning disable OPENAI001 // The OpenAI .NET Responses surface is currently marked experimental.
            var client = options.ApiFlavor switch
            {
                OpenAiApiFlavor.Responses => openAiClient.GetResponsesClient().AsIChatClient(model),
                OpenAiApiFlavor.ChatCompletions => openAiClient.GetChatClient(model).AsIChatClient(),
                _ => throw new UnreachableException()
            };

            // The Responses API executes built-in tools server-side and has no wire cap for
            // them, so a configured endpoint limit is enforced by counting the built-in calls
            // the response surfaces. It wraps the raw mapping so no projection can hide a call.
            client = new BuiltinToolCallLimitChatClient(client);
            if (options.ApiFlavor == OpenAiApiFlavor.Responses)
                client = new ResponsesReasoningSummaryChatClient(client);

            // The Responses flavor declares OpenAI's built-in apply_patch tool and keeps the
            // same-named local function off the wire; the adapter projects the built-in call onto
            // the function contract so the runtime's apply_patch function executes it. It wraps
            // the options factory below, so it must sit outside it. Compatible Responses gateways
            // that do not resolve ApplyPatch keep the general edit functions instead.
            client = applyPatch
                ? new ResponsesApplyPatchChatClient(client, ApplyPatchFunctions.ToolName)
                : client;

            client = new ConfigureOptionsChatClient(client, chatOptions =>
            {
                if (options.RequestReasoningSummary)
                    chatOptions.Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary };
                var factory = chatOptions.RawRepresentationFactory;
                chatOptions.RawRepresentationFactory = chatClient => factory?.Invoke(chatClient) ?? options.ApiFlavor switch
                {
                    OpenAiApiFlavor.Responses => new CreateResponseOptions { StoredOutputEnabled = false },
                    OpenAiApiFlavor.ChatCompletions => new ChatCompletionOptions { StoredOutputEnabled = false },
                    _ => throw new UnreachableException()
                };
            });
#pragma warning restore OPENAI001

            return new ToolVisibilityChatClient(
                new ProviderErrorChatClient(client),
                applyPatch
                    ? ApplyPatchFunctions.ResponsesHiddenToolNames
                    : ApplyPatchFunctions.NonResponsesHiddenToolNames);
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

                models.Add(new AgentModelDescriptor(id, "OpenAI", ownedBy, createdAt));
            }

            return models;
        }
    }

    private sealed class SourceGenerationKey(
        OpenAiApiFlavor apiFlavor,
        bool requestReasoningSummary,
        string apiKey,
        string? endpoint,
        string? vendor) : IEquatable<SourceGenerationKey>
    {
        private readonly OpenAiApiFlavor _apiFlavor = apiFlavor;
        private readonly bool _requestReasoningSummary = requestReasoningSummary;
        private readonly string _apiKey = apiKey;
        private readonly string? _endpoint = endpoint;
        private readonly string? _vendor = vendor;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   _apiFlavor == other._apiFlavor &&
                   _requestReasoningSummary == other._requestReasoningSummary &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
                   string.Equals(_vendor, other._vendor, StringComparison.Ordinal);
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
                _vendor is null ? 0 : StringComparer.Ordinal.GetHashCode(_vendor));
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

    internal void Validate()
    {
        if (Provider is not null && !string.Equals(Provider, "OpenAI", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The OpenAI source Provider must be 'OpenAI'.", nameof(Provider));

        ArgumentException.ThrowIfNullOrWhiteSpace(ApiKey);
        if (!Enum.IsDefined(ApiFlavor))
            throw new ArgumentOutOfRangeException(nameof(ApiFlavor), ApiFlavor, "Unsupported OpenAI API flavor.");

        if (RequestReasoningSummary && ApiFlavor != OpenAiApiFlavor.Responses)
            throw new ArgumentException("Reasoning summaries require the Responses API.", nameof(RequestReasoningSummary));

        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException("The OpenAI endpoint must be an absolute HTTP or HTTPS URI.",
                nameof(Endpoint));

        if (Vendor is not null && string.IsNullOrWhiteSpace(Vendor))
            throw new ArgumentException("The OpenAI source Vendor must not be empty.", nameof(Vendor));
    }
}
