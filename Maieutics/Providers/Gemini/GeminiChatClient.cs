using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.Gemini;

/// <summary>
///     The NativeAOT-safe Gemini generateContent adapter. It translates the provider-neutral
///     message and tool surface to the REST wire, streams SSE events through the BCL parser, and
///     maps text, thinking, function calls, grounding citations, and token usage back to
///     Microsoft.Extensions.AI content.
/// </summary>
internal sealed class GeminiChatClient : IChatClient
{
    internal const string RawPartProperty = "geminiRawPart";

    internal const string RawPartsProperty = "geminiRawParts";

    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    private readonly Uri _baseEndpoint;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly GeminiChatSettings _settings;
    private readonly string _model;

    /// <summary>Uses a source-owned client so every profile generation of one source shares the
    /// same pooled connection state; the caller keeps it alive for the source's lifetime.</summary>
    internal GeminiChatClient(string model, HttpClient httpClient, GeminiChatSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = StripModelPrefix(model);
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _baseEndpoint = httpClient.BaseAddress ?? DefaultEndpoint;
        _ownsHttpClient = false;
    }

    internal GeminiChatClient(
        string model,
        string apiKey,
        Uri? endpoint,
        GeminiChatSettings settings,
        HttpMessageHandler? handler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _model = StripModelPrefix(model);
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _baseEndpoint = NormalizeEndpoint(endpoint ?? DefaultEndpoint);
        _httpClient = handler is null
            ? new HttpClient(SharedHandler, disposeHandler: false)
            : new HttpClient(handler, true);
        _httpClient.BaseAddress = _baseEndpoint;
        _httpClient.DefaultRequestHeaders.Add("x-goog-api-key", apiKey);
        _ownsHttpClient = true;
    }

    internal static Uri DefaultEndpoint { get; } = new("https://generativelanguage.googleapis.com/");

    internal static HttpClient CreatePooledHttpClient(string apiKey, Uri? endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var client = new HttpClient(SharedHandler, disposeHandler: false)
        {
            BaseAddress = NormalizeEndpoint(endpoint ?? DefaultEndpoint)
        };
        client.DefaultRequestHeaders.Add("x-goog-api-key", apiKey);
        return client;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken)
                           .ConfigureAwait(false))
            updates.Add(update);

        return updates.ToChatResponse();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var requestBody = CreateRequestBody(messages, options);
        var uri = BuildUri(
            $"models/{Uri.EscapeDataString(_model)}:streamGenerateContent?alt=sse");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new ByteArrayContent(requestBody);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await CreateResponseFailureAsync(response, cancellationToken).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var reasoning = new ReasoningAccumulator();
        var citations = new List<AIAnnotation>();
        var queries = new HashSet<string>(StringComparer.Ordinal);
        var searchLimit = options?.AdditionalProperties?.TryGetValue(
            AgentChatOptionKeys.MaxBuiltinToolCalls, out var limit) == true ? limit as int? : null;
        var budget = new AgentBuiltinToolBudget(searchLimit);
        GeminiUsage? usage = null;
        var callSequence = 0;
        await foreach (var item in SseStreams.Create(stream).EnumerateAsync(cancellationToken)
                           .ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(item.Data)) continue;

            using var document = JsonDocument.Parse(item.Data);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                throw ProviderErrors.FromResponse(
                    null,
                    ReadGeminiErrorCode(error),
                    new InvalidDataException("The provider reported a streaming error."));

            if (!root.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                if (root.TryGetProperty("usageMetadata", out var usageElement))
                    usage = GeminiUsage.Read(usageElement);
                continue;
            }

            var candidate = candidates[0];
            if (candidate.TryGetProperty("groundingMetadata", out var grounding) &&
                grounding.ValueKind == JsonValueKind.Object)
            {
                ReadGroundingCitations(grounding, citations);
                if (grounding.TryGetProperty("webSearchQueries", out var searches) &&
                    searches.ValueKind == JsonValueKind.Array)
                    foreach (var search in searches.EnumerateArray())
                    {
                        if (search.ValueKind != JsonValueKind.String || search.GetString() is not { Length: > 0 } query ||
                            !queries.Add(query)) continue;
                        var call = new WebSearchToolCallContent($"grounding_{queries.Count}") { Queries = [query] };
                        budget.Observe([call]);
                        yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
                    }
            }

            if (candidate.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("thought", out var thought) &&
                        thought.ValueKind == JsonValueKind.True)
                    {
                        reasoning.Append(part);
                        continue;
                    }

                    if (part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String &&
                        text.GetString() is { Length: > 0 } value)
                    {
                        var textContent = new TextContent(value);
                        if (part.TryGetProperty("thoughtSignature", out var signature) &&
                            signature.ValueKind == JsonValueKind.String)
                        {
                            textContent.AdditionalProperties = new AdditionalPropertiesDictionary
                            {
                                [RawPartProperty] = part.Clone()
                            };
                        }

                        yield return new ChatResponseUpdate(ChatRole.Assistant, [textContent]);
                        continue;
                    }

                    if (part.TryGetProperty("functionCall", out var call) &&
                        call.ValueKind == JsonValueKind.Object)
                    {
                        var name = call.TryGetProperty("name", out var nameElement) &&
                                   nameElement.ValueKind == JsonValueKind.String
                            ? nameElement.GetString() ?? string.Empty
                            : string.Empty;
                        if (name.Length == 0)
                            throw new InvalidDataException("Gemini returned a function call without a name.");

                        var callId = $"call_{name}_{++callSequence}";
                        var arguments = call.TryGetProperty("args", out var args) &&
                                        args.ValueKind == JsonValueKind.Object
                            ? ParseArguments(args)
                            : [];
                        var functionCall = new FunctionCallContent(callId, name, arguments)
                        {
                            AdditionalProperties = new AdditionalPropertiesDictionary
                            {
                                [RawPartProperty] = part.Clone()
                            }
                        };
                        yield return new ChatResponseUpdate(ChatRole.Assistant, [functionCall]);
                    }
                }
            }

            if (root.TryGetProperty("usageMetadata", out var reportedUsage))
                usage = GeminiUsage.Read(reportedUsage);
        }

        if (reasoning.HasContent)
            foreach (var update in reasoning.CreateUpdates())
                yield return update;

        if (citations.Count > 0)
        {
            var citationContent = new TextContent(string.Empty)
            {
                Annotations = citations
            };
            yield return new ChatResponseUpdate(ChatRole.Assistant, [citationContent]);
        }

        if (usage is { } finalUsage)
            yield return new ChatResponseUpdate(
                ChatRole.Assistant,
                [new UsageContent(finalUsage.ToUsageDetails())]);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    internal static Uri NormalizeEndpoint(Uri endpoint)
    {
        var value = endpoint.AbsoluteUri;
        return value.EndsWith('/') ? endpoint : new Uri(value + '/');
    }

    /// <summary>Resolves one API path against the configured base. A base that already carries
    /// the version segment is used as-is so a proxy endpoint can pin its own version.</summary>
    internal Uri BuildUri(string relative)
    {
        return BuildVersionedUri(_baseEndpoint, relative);
    }

    internal static Uri BuildVersionedUri(Uri baseEndpoint, string relative)
    {
        ArgumentNullException.ThrowIfNull(baseEndpoint);
        var path = baseEndpoint.AbsolutePath.TrimEnd('/');
        var version = path.EndsWith("/v1beta", StringComparison.Ordinal) ||
                      path.EndsWith("/v1", StringComparison.Ordinal)
            ? string.Empty
            : "/v1beta";
        return new Uri(baseEndpoint, $"{version}/{relative}");
    }

    private async Task<AgentProviderException> CreateResponseFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[ProviderErrors.MaximumErrorBodyBytes + 1];
        var length = await errorStream.ReadAtLeastAsync(
            buffer,
            buffer.Length,
            throwOnEndOfStream: false,
            cancellationToken).ConfigureAwait(false);
        var code = length <= ProviderErrors.MaximumErrorBodyBytes
            ? ProviderErrors.ReadCode(buffer.AsMemory(0, length))
            : null;
        return ProviderErrors.FromResponse(
            (int)response.StatusCode,
            code,
            new HttpRequestException("The provider rejected the request.", null, response.StatusCode));
    }

    private byte[] CreateRequestBody(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
        var functionNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var content in materialized.SelectMany(static message => message.Contents))
            if (content is FunctionCallContent call && call.CallId.Length > 0)
                functionNames[call.CallId] = call.Name;

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        WriteSystemInstruction(writer, materialized, options);
        WriteContents(writer, materialized, functionNames);
        WriteGenerationConfig(writer, options);
        WriteTools(writer, options);
        if (_settings.CachedContent is { Length: > 0 } cachedContent)
            writer.WriteString("cachedContent", cachedContent);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteSystemInstruction(
        Utf8JsonWriter writer,
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options)
    {
        var instructions = messages
            .Where(static message => message.Role == ChatRole.System)
            .SelectMany(static message => message.Contents.OfType<TextContent>())
            .Select(static content => content.Text)
            .Where(static text => !string.IsNullOrEmpty(text))
            .ToList();
        if (options?.Instructions is { Length: > 0 } configured) instructions.Insert(0, configured);
        if (instructions.Count == 0) return;

        writer.WriteStartObject("systemInstruction");
        writer.WriteStartArray("parts");
        foreach (var instruction in instructions)
        {
            writer.WriteStartObject();
            writer.WriteString("text", instruction);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteContents(
        Utf8JsonWriter writer,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyDictionary<string, string> functionNames)
    {
        var groups = new List<(string Role, List<AIContent> Contents)>();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System) continue;

            var role = message.Role == ChatRole.Assistant ? "model" : "user";
            if (groups.Count > 0 && groups[^1].Role == role)
            {
                groups[^1].Contents.AddRange(message.Contents);
                continue;
            }

            groups.Add((role, [.. message.Contents]));
        }

        writer.WriteStartArray("contents");
        foreach (var (role, contents) in groups)
        {
            writer.WriteStartObject();
            writer.WriteString("role", role);
            writer.WriteStartArray("parts");
            foreach (var content in contents) WritePart(writer, content, functionNames);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WritePart(
        Utf8JsonWriter writer,
        AIContent content,
        IReadOnlyDictionary<string, string> functionNames)
    {
        switch (content)
        {
            case TextContent text:
                if (TryWriteRawPart(writer, text)) return;

                writer.WriteStartObject();
                writer.WriteString("text", text.Text);
                writer.WriteEndObject();
                break;
            case TextReasoningContent reasoning:
                if (TryWriteRawPart(writer, reasoning)) return;

                writer.WriteStartObject();
                writer.WriteString("text", reasoning.Text);
                writer.WriteBoolean("thought", true);
                writer.WriteEndObject();
                break;
            case DataContent { MediaType: "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "application/pdf" } media:
                writer.WriteStartObject();
                writer.WriteStartObject("inlineData");
                writer.WriteString("mimeType", media.MediaType);
                writer.WriteBase64String("data", media.Data.Span);
                writer.WriteEndObject();
                writer.WriteEndObject();
                break;
            case FunctionCallContent call:
                if (TryWriteRawPart(writer, call)) return;

                writer.WriteStartObject();
                writer.WriteStartObject("functionCall");
                writer.WriteString("name", call.Name);
                writer.WritePropertyName("args");
                WriteArguments(writer, call.Arguments);
                writer.WriteEndObject();
                writer.WriteEndObject();
                break;
            case FunctionResultContent result:
                writer.WriteStartObject();
                writer.WriteStartObject("functionResponse");
                writer.WriteString("name", functionNames.GetValueOrDefault(result.CallId, result.CallId));
                writer.WritePropertyName("response");
                WriteFunctionResult(writer, result.Result);
                writer.WriteEndObject();
                writer.WriteEndObject();
                break;
            case WebSearchToolCallContent:
            case UsageContent:
                break;
            default:
                throw new NotSupportedException(
                    $"Gemini does not support content type '{content.GetType().Name}'.");
        }
    }

    private static bool TryWriteRawPart(Utf8JsonWriter writer, AIContent content)
    {
        if (content.AdditionalProperties is not { } properties) return false;

        if (properties.TryGetValue(RawPartProperty, out var part) && part is JsonElement rawPart)
        {
            rawPart.WriteTo(writer);
            return true;
        }

        if (properties.TryGetValue(RawPartsProperty, out var parts) &&
            parts is JsonElement rawParts &&
            rawParts.ValueKind == JsonValueKind.Array)
        {
            foreach (var rawItem in rawParts.EnumerateArray()) rawItem.WriteTo(writer);
            return true;
        }

        return false;
    }

    private void WriteGenerationConfig(Utf8JsonWriter writer, ChatOptions? options)
    {
        var maxOutputTokens = options?.MaxOutputTokens ?? _settings.MaxOutputTokens;
        var disableThinking = options?.AdditionalProperties?
            .ContainsKey(AgentChatOptionKeys.DisableReasoning) == true;
        var thinking = !disableThinking && _settings.ThinkingEnabled;

        writer.WriteStartObject("generationConfig");
        writer.WriteNumber("maxOutputTokens", maxOutputTokens);
        if (options?.Temperature is { } temperature)
            writer.WriteNumber("temperature", temperature);
        if (thinking)
        {
            writer.WriteStartObject("thinkingConfig");
            if (_settings.ThinkingBudgetTokens is { } budget)
                writer.WriteNumber("thinkingBudget", budget);
            if (_settings.ThinkingLevel is { } level)
                writer.WriteString("thinkingLevel", level);
            if (_settings.IncludeThoughts)
                writer.WriteBoolean("includeThoughts", true);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private void WriteTools(Utf8JsonWriter writer, ChatOptions? options)
    {
        var functions = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
        var googleSearch = _settings.GoogleSearch &&
                           options?.Tools?.OfType<HostedWebSearchTool>().Any() == true;
        if (functions.Length == 0 && !googleSearch) return;

        writer.WriteStartArray("tools");
        if (functions.Length > 0)
        {
            writer.WriteStartObject();
            writer.WriteStartArray("functionDeclarations");
            foreach (var function in functions)
            {
                writer.WriteStartObject();
                writer.WriteString("name", function.Name);
                if (!string.IsNullOrWhiteSpace(function.Description))
                    writer.WriteString("description", function.Description);

                writer.WritePropertyName("parameters");
                GeminiSchema.Write(writer, function.JsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (googleSearch)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("googleSearch");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteArguments(Utf8JsonWriter writer, IDictionary<string, object?>? arguments)
    {
        writer.WriteStartObject();
        if (arguments is not null)
            foreach (var (name, value) in arguments)
            {
                writer.WritePropertyName(name);
                WriteValue(writer, value);
            }

        writer.WriteEndObject();
    }

    private static void WriteFunctionResult(Utf8JsonWriter writer, object? result)
    {
        if (result is JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            element.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        writer.WritePropertyName("result");
        WriteValue(writer, result);
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                break;
            case int integer:
                writer.WriteNumberValue(integer);
                break;
            case long integer:
                writer.WriteNumberValue(integer);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            default:
                throw new NotSupportedException(
                    $"Gemini cannot serialize argument value type '{value.GetType().Name}'.");
        }
    }

    private static Dictionary<string, object?> ParseArguments(JsonElement arguments)
    {
        return arguments.EnumerateObject()
            .ToDictionary(
                static property => property.Name,
                static property => (object?)property.Value.Clone(),
                StringComparer.Ordinal);
    }

    private static void ReadGroundingCitations(JsonElement grounding, List<AIAnnotation> citations)
    {
        if (!grounding.TryGetProperty("groundingChunks", out var chunks) ||
            chunks.ValueKind != JsonValueKind.Array)
            return;

        var snippets = ReadGroundingSnippets(grounding);
        var index = 0;
        foreach (var chunk in chunks.EnumerateArray())
        {
            if (chunk.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
            {
                var annotation = new CitationAnnotation();
                if (web.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                    annotation.Title = title.GetString();
                if (web.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(uri.GetString(), UriKind.Absolute, out var address))
                    annotation.Url = address;
                if (snippets.TryGetValue(index, out var snippet)) annotation.Snippet = snippet;
                if (annotation.Url is not null || annotation.Title is not null) citations.Add(annotation);
            }

            index++;
        }
    }

    /// <summary>Maps grounding support spans to the chunk indices they cite so a citation carries
    /// the provider's supporting text. The first support for a chunk wins.</summary>
    private static Dictionary<int, string> ReadGroundingSnippets(JsonElement grounding)
    {
        var snippets = new Dictionary<int, string>();
        if (!grounding.TryGetProperty("groundingSupports", out var supports) ||
            supports.ValueKind != JsonValueKind.Array)
            return snippets;

        foreach (var support in supports.EnumerateArray())
        {
            if (!support.TryGetProperty("segment", out var segment) ||
                !segment.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String ||
                text.GetString() is not { Length: > 0 } snippet ||
                !support.TryGetProperty("groundingChunkIndices", out var indices) ||
                indices.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var index in indices.EnumerateArray())
                if (index.TryGetInt32(out var chunkIndex))
                    snippets.TryAdd(chunkIndex, snippet);
        }

        return snippets;
    }

    private static string? ReadGeminiErrorCode(JsonElement error)
    {
        if (error.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
        {
            var value = status.GetString();
            return value switch
            {
                "UNAUTHENTICATED" => "authentication_error",
                "PERMISSION_DENIED" => "permission_denied",
                "NOT_FOUND" => "not_found_error",
                "RESOURCE_EXHAUSTED" => "rate_limit_exceeded",
                "UNAVAILABLE" => "unavailable_error",
                _ => ProviderErrors.ReadCode(error)
            };
        }

        return ProviderErrors.ReadCode(error);
    }

    private static string StripModelPrefix(string model)
    {
        return model.StartsWith("models/", StringComparison.Ordinal) ? model["models/".Length..] : model;
    }

    /// <summary>Accumulates thought parts across the response. Each part is kept as the provider
    /// sent it because the thought signature binds the replay to the provider's reasoning state.</summary>
    private sealed class ReasoningAccumulator
    {
        private readonly List<JsonElement> _parts = [];
        private readonly StringBuilder _text = new();
        private string? _signature;

        internal bool HasContent => _parts.Count > 0;

        internal void Append(JsonElement part)
        {
            _parts.Add(part.Clone());
            if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                _text.Append(text.GetString());
            if (part.TryGetProperty("thoughtSignature", out var signature) &&
                signature.ValueKind == JsonValueKind.String)
                _signature = signature.GetString();
        }

        internal IReadOnlyList<ChatResponseUpdate> CreateUpdates()
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var part in _parts) part.WriteTo(writer);
                writer.WriteEndArray();
            }

            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            var content = new TextReasoningContent(_text.ToString())
            {
                ProtectedData = _signature,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [RawPartsProperty] = document.RootElement.Clone()
                }
            };
            return [new ChatResponseUpdate(ChatRole.Assistant, [content])];
        }
    }

    private sealed record GeminiUsage(
        long? InputTokens,
        long? OutputTokens,
        long? TotalTokens,
        long? CachedTokens,
        long? ThoughtTokens)
    {
        internal static GeminiUsage Read(JsonElement element)
        {
            return new GeminiUsage(
                ReadCount(element, "promptTokenCount"),
                ReadCount(element, "candidatesTokenCount"),
                ReadCount(element, "totalTokenCount"),
                ReadCount(element, "cachedContentTokenCount"),
                ReadCount(element, "thoughtsTokenCount"));
        }

        internal UsageDetails ToUsageDetails()
        {
            return new UsageDetails
            {
                InputTokenCount = InputTokens,
                OutputTokenCount = OutputTokens,
                TotalTokenCount = TotalTokens ?? (InputTokens ?? 0) + (OutputTokens ?? 0),
                CachedInputTokenCount = CachedTokens,
                ReasoningTokenCount = ThoughtTokens
            };
        }

        private static long? ReadCount(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number &&
                   value.TryGetInt64(out var count)
                ? count
                : null;
        }
    }
}
