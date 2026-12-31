using System.Net;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Plugins;
using Maieutics.Providers.Anthropic;
using Maieutics.Providers.Gemini;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.Plugins;

/// <summary>A configured source that selects one plugin-declared model provider.</summary>
internal sealed class PluginSourceOptions
{
    public string? Provider { get; set; }

    /// <summary>The provider identity in <c>&lt;pluginId&gt;/&lt;providerId&gt;</c> form.</summary>
    public string ProviderId { get; set; } = string.Empty;

    /// <summary>Overrides the endpoint the declaration supplies.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>Overrides the credential the declaration's environment variable supplies.</summary>
    public string? ApiKey { get; set; }

    internal (string PluginId, string ProviderId) ResolveProviderId()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ProviderId);
        var separator = ProviderId.IndexOf('/');
        if (separator <= 0 || separator == ProviderId.Length - 1)
            throw new ArgumentException(
                "The plugin provider id must use the '<pluginId>/<providerId>' form.",
                nameof(ProviderId));
        return (ProviderId[..separator], ProviderId[(separator + 1)..]);
    }

    internal void Validate()
    {
        if (Provider is not null && !string.Equals(Provider, "Plugin", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The plugin source Provider must be 'Plugin'.", nameof(Provider));
        _ = ResolveProviderId();
        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException(
                "The plugin provider endpoint must be an absolute HTTP or HTTPS URI.",
                nameof(Endpoint));
        if (ApiKey is not null && string.IsNullOrWhiteSpace(ApiKey))
            throw new ArgumentException("The plugin provider ApiKey must not be empty.", nameof(ApiKey));
    }
}

/// <summary>Identifies the declarative provider a configured source selected.</summary>
internal interface IPluginModelProviderSource
{
    string PluginId { get; }

    string ProviderId { get; }
}

internal sealed class PluginModelProviderFactory(
    PluginHostManager hosts,
    EndpointProbeStore probes,
    ILoggerFactory loggerFactory) : IConfiguredChatClientFactory
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Maieutics.Providers.Plugins");

    public string ProviderName => "Plugin";

    public IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new PluginSourceOptions();
        configuration.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
        options.Validate();
        var (pluginId, providerId) = options.ResolveProviderId();
        return new PluginModelProviderSource(
            options,
            pluginId,
            providerId,
            definition: null,
            hosts,
            probes,
            message => _logger.LogWarning("{ProviderDiagnostic}", message));
    }

    /// <summary>Creates the source a plugin declaration contributes without a configured source.
    /// Its model is reachable through discovery and automatic profile selectors.</summary>
    internal static PluginModelProviderSource CreateSynthetic(
        PluginModelProviderDefinition definition,
        PluginHostManager hosts,
        EndpointProbeStore? probes,
        Action<string>? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new PluginModelProviderSource(
            options: null,
            definition.PluginId,
            definition.Id,
            definition,
            hosts,
            probes,
            diagnostic);
    }
}

internal sealed class PluginModelProviderSource(
    PluginSourceOptions? options,
    string pluginId,
    string providerId,
    PluginModelProviderDefinition? definition,
    PluginHostManager hosts,
    EndpointProbeStore? probes,
    Action<string>? diagnostic)
    : IConfiguredChatClientSource, IModelDiscoverySource, IEndpointProbeSource,
        IDeclaredCapabilitySource, IPluginModelProviderSource
{
    public string PluginId { get; } = pluginId;

    public string ProviderId { get; } = providerId;

    public string ProviderName => $"Plugin:{PluginId}/{ProviderId}";

    private PluginModelProviderDefinition? _definition = definition;
    private readonly ProviderHttp.SourceClient _transport = new();

    public void Dispose() => _transport.Dispose();

    private HttpClient CreateRequestClient()
    {
        var resolved = ResolveDefinition();
        var endpoint = NormalizeEndpoint(
            options?.Endpoint ?? resolved.Endpoint ?? DefaultEndpoint(resolved.Protocol),
            resolved.Protocol);
        return new HttpClient(
            new PluginModelProviderAuthHandler(resolved, hosts, options?.ApiKey),
            disposeHandler: true)
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public object ClientGenerationKey => new SourceGenerationKey(
        PluginId,
        ProviderId,
        options?.Endpoint?.AbsoluteUri,
        options?.ApiKey,
        TryResolveDefinition()?.GenerationKey ?? "unresolved");

    public AgentModelCapabilities Capabilities =>
        AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

    public Uri EndpointUri => options?.Endpoint ?? TryResolveDefinition()?.Endpoint ?? DefaultEndpoint(ResolvedProtocol);

    public string? Vendor => null;

    public bool SupportsHostedTools => TryResolveDefinition() is { Protocol: not PluginModelProviderProtocol.Worker };

    public IReadOnlyList<string> DeclaredCapabilities => TryResolveDefinition()?.Capabilities ?? [];

    public IReadOnlyList<string> FormatCapabilities
    {
        get
        {
            var declared = DeclaredCapabilities;
            return Union(ProtocolCapabilities(ResolvedProtocol), declared);
        }
    }

    private PluginModelProviderProtocol ResolvedProtocol =>
        _definition?.Protocol ?? PluginModelProviderProtocol.Worker;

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
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resolvedCapabilities);
        settings.Validate();
        var resolved = ResolveDefinition();
        if (resolved.Protocol == PluginModelProviderProtocol.Worker)
            return CreateWorkerClient(model, resolved);

        var endpoint = NormalizeEndpoint(
            options?.Endpoint ?? resolved.Endpoint ?? DefaultEndpoint(resolved.Protocol),
            resolved.Protocol);
        var httpClient = new HttpClient(
            new PluginModelProviderAuthHandler(resolved, hosts, options?.ApiKey),
            disposeHandler: true)
        {
            BaseAddress = endpoint,
            Timeout = Timeout.InfiniteTimeSpan
        };
        try
        {
            IChatClient client = resolved.Protocol switch
            {
                PluginModelProviderProtocol.OpenAiChat or PluginModelProviderProtocol.OpenAiResponses =>
                    CreateOpenAiClient(model, resolved, settings, resolvedCapabilities, endpoint, httpClient),
                PluginModelProviderProtocol.AnthropicMessages =>
                    CreateAnthropicClient(model, settings, httpClient),
                PluginModelProviderProtocol.Gemini =>
                    CreateGeminiClient(model, settings, httpClient),
                _ => throw new InvalidOperationException(
                    $"Unsupported plugin model provider protocol '{resolved.Protocol}'.")
            };
            return new OwnedHttpClientChatClient(
                new ProviderErrorChatClient(client),
                httpClient);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    public Uri ProbeEndpointUri => EndpointUri;

    public async ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
        CancellationToken cancellationToken = default)
    {
        var resolved = ResolveDefinition();
        if (resolved.Protocol == PluginModelProviderProtocol.Worker)
            return resolved.Models
                .Select(id => new AgentModelDescriptor(id, ProviderName, resolved.DisplayName))
                .ToArray();

        var discovery = resolved.Discovery ?? PluginModelProviderDiscovery.Default(resolved.Protocol);
        var endpoint = NormalizeEndpoint(
            options?.Endpoint ?? resolved.Endpoint ?? DefaultEndpoint(resolved.Protocol),
            resolved.Protocol);
        var path = DiscoveryPath(resolved.Protocol, discovery.Path);
        var uri = resolved.Protocol == PluginModelProviderProtocol.Gemini
            ? GeminiChatClient.BuildVersionedUri(endpoint, path)
            : new Uri(endpoint, path);
        using var lease = _transport.Acquire(CreateRequestClient);
        var client = lease.Client;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        if (!JsonPath.TrySelect(document.RootElement, discovery.ItemsPath, out var items) ||
            items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The provider's model listing did not contain the configured items path.");

        var models = new List<AgentModelDescriptor>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (!JsonPath.TrySelect(item, discovery.IdPath, out var idElement) ||
                idElement.ValueKind != JsonValueKind.String ||
                idElement.GetString() is not { Length: > 0 } id)
                continue;
            if (discovery.IdPrefix is { Length: > 0 } prefix &&
                id.StartsWith(prefix, StringComparison.Ordinal))
                id = id[prefix.Length..];

            models.Add(new AgentModelDescriptor(
                id,
                ProviderName,
                resolved.DisplayName,
                contextWindow: ReadLong(item, discovery.ContextWindowPath),
                maxOutputTokens: ReadLong(item, discovery.MaxOutputTokensPath),
                inputModalities: ReadStrings(item, discovery.InputModalitiesPath),
                outputModalities: ReadStrings(item, discovery.OutputModalitiesPath),
                generationMethods: ReadStrings(item, discovery.GenerationMethodsPath)));
        }

        return models;
    }

    public async ValueTask<EndpointProbeReport> ProbeAsync(
        string model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var resolved = ResolveDefinition();
        if (resolved.Protocol == PluginModelProviderProtocol.Worker)
            return new EndpointProbeReport(
                EndpointProbeCapabilities.None,
                "Scriptable providers do not expose an HTTP endpoint probe.");

        var endpoint = NormalizeEndpoint(
            options?.Endpoint ?? resolved.Endpoint ?? DefaultEndpoint(resolved.Protocol),
            resolved.Protocol);
        try
        {
            using var lease = _transport.Acquire(CreateRequestClient);
            var client = lease.Client;
            var (basePath, baseBody) = ProbeRequest(resolved.Protocol, model);
            var baseOutcome = await PostProbeAsync(client, basePath, baseBody, cancellationToken)
                .ConfigureAwait(false);
            if (baseOutcome == EndpointProbeOutcome.AuthenticationFailed)
                return new EndpointProbeReport(
                    EndpointProbeCapabilities.None,
                    "The endpoint rejected the probe credentials.");
            if (baseOutcome != EndpointProbeOutcome.Accepted)
                return new EndpointProbeReport(
                    EndpointProbeCapabilities.None,
                    "The endpoint did not accept the provider's wire protocol.");

            var functionOutcome = await PostProbeAsync(
                    client,
                    FunctionPath(resolved.Protocol, model),
                    FunctionBody(resolved.Protocol, model),
                    cancellationToken)
                .ConfigureAwait(false);
            return new EndpointProbeReport(
                new EndpointProbeCapabilities(
                    Responses: resolved.Protocol == PluginModelProviderProtocol.OpenAiResponses,
                    ChatCompletions: resolved.Protocol == PluginModelProviderProtocol.OpenAiChat,
                    FunctionCalling: functionOutcome == EndpointProbeOutcome.Accepted,
                    StrictSchema: false,
                    ApplyPatch: false,
                    ImageInput: false,
                    Reasoning: false,
                    PromptCaching: false));
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                           !cancellationToken.IsCancellationRequested)
        {
            return new EndpointProbeReport(
                EndpointProbeCapabilities.None,
                EndpointProbeHttp.Describe(exception));
        }

        async Task<EndpointProbeOutcome> PostProbeAsync(
            HttpClient httpClient,
            string path,
            string body,
            CancellationToken token)
        {
            var requestUri = resolved.Protocol == PluginModelProviderProtocol.Gemini
                ? GeminiChatClient.BuildVersionedUri(endpoint, path)
                : new Uri(path, UriKind.Relative);
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await httpClient.SendAsync(request, token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => EndpointProbeOutcome.Accepted,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EndpointProbeOutcome.AuthenticationFailed,
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.UnprocessableEntity => EndpointProbeOutcome.Rejected,
                _ => EndpointProbeOutcome.Unavailable
            };
        }
    }

    private PluginModelProviderDefinition ResolveDefinition()
    {
        return TryResolveDefinition() ?? throw new InvalidOperationException(
            $"The plugin model provider '{PluginId}/{ProviderId}' is not declared by an approved plugin.");
    }

    private PluginModelProviderDefinition? TryResolveDefinition()
    {
        if (_definition is not null) return _definition;
        var catalog = hosts.SnapshotModelProviders();
        _definition = catalog.Providers.FirstOrDefault(provider =>
            string.Equals(provider.PluginId, PluginId, StringComparison.Ordinal) &&
            string.Equals(provider.Id, ProviderId, StringComparison.Ordinal));
        return _definition;
    }

    private IChatClient CreateOpenAiClient(
        string model,
        PluginModelProviderDefinition resolved,
        ChatClientProfileSettings settings,
        IReadOnlyList<string> resolvedCapabilities,
        Uri endpoint,
        HttpClient httpClient)
    {
        var sourceOptions = new OpenAiSourceOptions
        {
            ApiFlavor = resolved.Protocol == PluginModelProviderProtocol.OpenAiResponses
                ? OpenAiApiFlavor.Responses
                : OpenAiApiFlavor.ChatCompletions,
            ApiKey = options?.ApiKey ?? "plugin-provider",
            Endpoint = endpoint,
            Vendor = null,
            MaxOutputTokens = settings.MaxOutputTokens,
            ReasoningEffort = settings.ReasoningEffort
        };
        return OpenAiChatClientFactory.CreateWithTransport(
            model,
            sourceOptions,
            ChatClientProfileSettings.Default,
            resolvedCapabilities,
            httpClient,
            probes,
            diagnostic);
    }

    private static IChatClient CreateAnthropicClient(
        string model,
        ChatClientProfileSettings settings,
        HttpClient httpClient)
    {
        var effort = settings.ReasoningEffort?.Trim().ToLowerInvariant();
        var normalized = effort is "low" or "medium" or "high" ? effort : null;
        var chatSettings = new AnthropicChatSettings(
            settings.MaxOutputTokens ?? AnthropicSourceOptions.DefaultMaxOutputTokens,
            ThinkingBudgetTokens: null,
            normalized,
            PromptCaching: false);
        httpClient.DefaultRequestHeaders.Add(
            "anthropic-version", AnthropicMessagesChatClient.AnthropicVersion);
        return AnthropicChatClientFactory.Create(model, httpClient, chatSettings);
    }

    private static IChatClient CreateGeminiClient(
        string model,
        ChatClientProfileSettings settings,
        HttpClient httpClient)
    {
        var effort = settings.ReasoningEffort?.Trim().ToLowerInvariant();
        var level = effort is "low" or "medium" or "high" ? effort : null;
        var chatSettings = new GeminiChatSettings(
            settings.MaxOutputTokens ?? GeminiSourceOptions.DefaultMaxOutputTokens,
            ThinkingBudgetTokens: null,
            level,
            IncludeThoughts: true,
            GoogleSearch: true,
            CachedContent: null);
        return GeminiChatClientFactory.Create(model, httpClient, chatSettings);
    }

    private IChatClient CreateWorkerClient(
        string model,
        PluginModelProviderDefinition resolved)
    {
        if (!hosts.PluginHasNetworkAccess(PluginId))
            throw new InvalidOperationException(
                $"The scriptable provider '{PluginId}/{ProviderId}' requires an approved network grant.");
        var registration = hosts.GetRegistrations(Control.ReplExtensionPointName.ChatProvider)
            .Where(entry => string.Equals(entry.PluginId, PluginId, StringComparison.Ordinal))
            .OrderBy(entry => entry.ExportName, StringComparer.Ordinal)
            .FirstOrDefault();
        if (registration is null)
            throw new InvalidOperationException(
                $"The plugin '{PluginId}' does not export a ChatProvider.");
        return new ToolVisibilityChatClient(
            new ProviderErrorChatClient(new PluginChatProviderChatClient(
                model,
                resolved,
                registration.ExportName,
                hosts)),
            ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    private static string DiscoveryPath(PluginModelProviderProtocol protocol, string configured)
    {
        if (protocol == PluginModelProviderProtocol.Gemini)
            return configured.StartsWith("v1beta/", StringComparison.Ordinal) ? configured[6..] : configured;
        return configured;
    }

    private static (string Path, string Body) ProbeRequest(PluginModelProviderProtocol protocol, string model)
    {
        return protocol switch
        {
            PluginModelProviderProtocol.OpenAiResponses => (
                "responses",
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                "\"max_output_tokens\":1,\"store\":false}"),
            PluginModelProviderProtocol.OpenAiChat => (
                "chat/completions",
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                "\"max_completion_tokens\":1,\"store\":false}"),
            PluginModelProviderProtocol.AnthropicMessages => (
                "v1/messages",
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]}"),
            PluginModelProviderProtocol.Gemini => (
                $"models/{Uri.EscapeDataString(model)}:generateContent",
                "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                "\"generationConfig\":{\"maxOutputTokens\":1}}"),
            _ => throw new InvalidOperationException("The protocol has no HTTP probe.")
        };
    }

    private static string FunctionPath(PluginModelProviderProtocol protocol, string model)
    {
        return ProbeRequest(protocol, model).Path;
    }

    private static string FunctionBody(PluginModelProviderProtocol protocol, string model)
    {
        var tool = protocol switch
        {
            PluginModelProviderProtocol.OpenAiResponses =>
                "{\"type\":\"function\",\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                "\"parameters\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                "\"required\":[\"text\"],\"additionalProperties\":false},\"strict\":false}",
            PluginModelProviderProtocol.OpenAiChat =>
                "{\"type\":\"function\",\"function\":{\"name\":\"probe_echo\"," +
                "\"description\":\"Echo the probe value.\",\"parameters\":{\"type\":\"object\"," +
                "\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]," +
                "\"additionalProperties\":false},\"strict\":false}}",
            PluginModelProviderProtocol.AnthropicMessages =>
                "{\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                "\"input_schema\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                "\"required\":[\"text\"],\"additionalProperties\":false}}",
            PluginModelProviderProtocol.Gemini =>
                "{\"name\":\"probe_echo\",\"description\":\"Echo the probe value.\"," +
                "\"parameters\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}," +
                "\"required\":[\"text\"]}}",
            _ => throw new InvalidOperationException("The protocol has no function probe.")
        };
        return protocol switch
        {
            PluginModelProviderProtocol.OpenAiResponses =>
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"ping\"}]}]," +
                "\"max_output_tokens\":1,\"store\":false,\"tools\":[" + tool + "],\"tool_choice\":\"auto\"}",
            PluginModelProviderProtocol.OpenAiChat =>
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                "\"max_completion_tokens\":1,\"store\":false,\"tools\":[" + tool + "]}",
            PluginModelProviderProtocol.AnthropicMessages =>
                "{\"model\":" + JsonSerializer.Serialize(model, PluginProviderJsonContext.Default.String) +
                ",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}]," +
                "\"tools\":[" + tool + "]}",
            PluginModelProviderProtocol.Gemini =>
                "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"ping\"}]}]," +
                "\"generationConfig\":{\"maxOutputTokens\":1},\"tools\":[{\"functionDeclarations\":[" +
                tool + "]}]}",
            _ => throw new InvalidOperationException("The protocol has no function probe.")
        };
    }

    private static Uri DefaultEndpoint(PluginModelProviderProtocol protocol)
    {
        return protocol switch
        {
            PluginModelProviderProtocol.OpenAiChat or PluginModelProviderProtocol.OpenAiResponses =>
                new Uri("https://api.openai.com/v1/"),
            PluginModelProviderProtocol.AnthropicMessages => new Uri("https://api.anthropic.com/"),
            PluginModelProviderProtocol.Gemini => GeminiChatClient.DefaultEndpoint,
            _ => new Uri("https://localhost/")
        };
    }

    private static Uri NormalizeEndpoint(Uri endpoint, PluginModelProviderProtocol protocol)
    {
        if (protocol == PluginModelProviderProtocol.AnthropicMessages)
        {
            var path = endpoint.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/v1", StringComparison.Ordinal))
                endpoint = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + path[..^3] + "/");
        }
        else if (protocol is PluginModelProviderProtocol.OpenAiChat or PluginModelProviderProtocol.OpenAiResponses)
        {
            var path = endpoint.AbsolutePath.TrimEnd('/');
            if (path.Length == 0) return new Uri(endpoint, "v1/");
        }

        return endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + '/');
    }

    private static IReadOnlyList<string> ProtocolCapabilities(PluginModelProviderProtocol protocol)
    {
        return protocol switch
        {
            PluginModelProviderProtocol.OpenAiResponses =>
            [
                "WebSearch", "FileSearch", "CodeInterpreter", "ComputerUse", "ImageGeneration",
                "ImageInput", "Shell", "ApplyPatch", "Mcp"
            ],
            PluginModelProviderProtocol.OpenAiChat => ["ImageInput", "Shell"],
            PluginModelProviderProtocol.AnthropicMessages =>
                ["WebSearch", "WebFetch", "CodeInterpreter", "ImageInput", "DocumentInput", "Shell"],
            PluginModelProviderProtocol.Gemini =>
                ["WebSearch", "ImageInput", "DocumentInput", "Shell"],
            _ => []
        };
    }

    private static IReadOnlyList<string> Union(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in left) names.Add(name);
        foreach (var name in right) names.Add(name);
        return [.. names];
    }

    private static long? ReadLong(JsonElement element, string? path)
    {
        if (path is not { Length: > 0 } || !JsonPath.TrySelect(element, path, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number)) return number;
        return null;
    }

    private static IReadOnlyList<string>? ReadStrings(JsonElement element, string? path)
    {
        if (path is not { Length: > 0 } || !JsonPath.TrySelect(element, path, out var value) ||
            value.ValueKind != JsonValueKind.Array)
            return null;
        var values = new List<string>();
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                values.Add(text);
        return values.Count > 0 ? values : null;
    }

    private sealed class SourceGenerationKey(
        string pluginId,
        string providerId,
        string? endpoint,
        string? apiKey,
        string declaration) : IEquatable<SourceGenerationKey>
    {
        private readonly string? _apiKey = apiKey;
        private readonly string _declaration = declaration;
        private readonly string? _endpoint = endpoint;
        private readonly string _pluginId = pluginId;
        private readonly string _providerId = providerId;

        public bool Equals(SourceGenerationKey? other)
        {
            return other is not null &&
                   string.Equals(_pluginId, other._pluginId, StringComparison.Ordinal) &&
                   string.Equals(_providerId, other._providerId, StringComparison.Ordinal) &&
                   string.Equals(_endpoint, other._endpoint, StringComparison.Ordinal) &&
                   string.Equals(_apiKey, other._apiKey, StringComparison.Ordinal) &&
                   string.Equals(_declaration, other._declaration, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as SourceGenerationKey);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_pluginId, StringComparer.Ordinal);
            hash.Add(_providerId, StringComparer.Ordinal);
            hash.Add(_endpoint, StringComparer.Ordinal);
            hash.Add(_apiKey, StringComparer.Ordinal);
            hash.Add(_declaration, StringComparer.Ordinal);
            return hash.ToHashCode();
        }

        public override string ToString()
        {
            return $"SourceGenerationKey {{ Plugin = {_pluginId}, Provider = {_providerId}, ApiKey = <redacted> }}";
        }
    }
}

/// <summary>Owns an HTTP client together with the provider adapter that reads from it.</summary>
internal sealed class OwnedHttpClientChatClient(IChatClient inner, IDisposable transport) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return inner.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return inner.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        try { inner.Dispose(); }
        finally { transport.Dispose(); }
    }
}

/// <summary>Dotted-path selection over a JSON model listing. A missing member returns false;
/// numeric array indices are accepted so a mapping can point into a fixed array.</summary>
internal static class JsonPath
{
    internal static bool TrySelect(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        if (string.IsNullOrWhiteSpace(path)) return true;

        foreach (var segment in path.Split('.'))
        {
            if (segment.Length == 0) return false;
            if (value.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index))
            {
                if (index < 0 || index >= value.GetArrayLength()) return false;
                value = value[index];
                continue;
            }

            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty(segment, out var child))
                return false;
            value = child;
        }

        return true;
    }
}
