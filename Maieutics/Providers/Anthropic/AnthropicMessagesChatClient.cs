using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.Anthropic;

internal sealed class AnthropicMessagesChatClient : IChatClient
{
    internal const string AnthropicVersion = "2023-06-01";

    /// <summary>Anthropic's server-executed web search tool. The version selects behavior; no
    /// beta header is involved.</summary>
    private const string WebSearchToolType = "web_search_20250305";

    private const string WebSearchToolName = "web_search";

    /// <summary>Additional-property key carrying a server tool block exactly as Anthropic sent
    /// it. It is replayed verbatim, which is what keeps <c>encrypted_content</c> and citation
    /// indices valid across turns (an altered or dropped value is a 400).</summary>
    internal const string RawBlockProperty = "anthropicRawBlock";

    /// <summary>The process-wide connection pool. One handler per client would exhaust sockets
    /// under repeated profile generations while pooling here keeps keep-alive reuse.</summary>
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly AnthropicChatSettings _settings;
    private readonly string _model;

    /// <summary>Uses a source-owned client so every profile generation of one source shares the
    /// same pooled connection state; the caller keeps it alive for the source's lifetime.</summary>
    internal AnthropicMessagesChatClient(
        string model,
        HttpClient httpClient,
        AnthropicChatSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = model;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ownsHttpClient = false;
    }

    /// <summary>Creates the source-owned client used by every profile generation of one source.
    /// The connection pool is the process-wide handler, so the per-source client carries only
    /// credentials and the base address.</summary>
    internal static HttpClient CreatePooledHttpClient(string apiKey, Uri? endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var client = new HttpClient(SharedHandler, disposeHandler: false)
        {
            BaseAddress = NormalizeEndpoint(endpoint ?? new Uri("https://api.anthropic.com/"))
        };
        client.DefaultRequestHeaders.Add("anthropic-version", AnthropicVersion);
        client.DefaultRequestHeaders.Add("x-api-key", apiKey);
        return client;
    }

    internal AnthropicMessagesChatClient(
        string model,
        string apiKey,
        Uri? endpoint,
        HttpMessageHandler? handler = null)
        : this(
            model,
            apiKey,
            endpoint,
            new AnthropicSourceOptions(apiKey, endpoint).ResolveSettings(null, null),
            handler)
    {
    }

    internal AnthropicMessagesChatClient(
        string model,
        AnthropicChatSettings settings,
        HttpMessageHandler? handler = null)
        : this(model, apiKey: null, endpoint: null, settings, handler)
    {
    }

    /// <summary>Binds the client to one configured source and model. The API key travels in the
    /// client's default headers, so the pooled handler stays shared while credentials remain
    /// per source generation.</summary>
    internal AnthropicMessagesChatClient(
        string model,
        string apiKey,
        Uri? endpoint,
        AnthropicChatSettings settings)
        : this(model, apiKey, endpoint, settings, handler: null)
    {
    }

    private AnthropicMessagesChatClient(
        string model,
        string? apiKey,
        Uri? endpoint,
        AnthropicChatSettings settings,
        HttpMessageHandler? handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = model;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _httpClient = handler is null
            ? new HttpClient(SharedHandler, disposeHandler: false)
            : new HttpClient(handler, true);
        _httpClient.BaseAddress = NormalizeEndpoint(endpoint ?? new Uri("https://api.anthropic.com/"));
        _httpClient.DefaultRequestHeaders.Add("anthropic-version", AnthropicVersion);
        _ownsHttpClient = true;
        if (apiKey is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
            _httpClient.DefaultRequestHeaders.Add("x-api-key", apiKey);
        }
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
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/messages");
        request.Content = new ByteArrayContent(requestBody);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Bound diagnostic parsing even when an upstream proxy returns an oversized body.
            await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[ProviderErrors.MaximumErrorBodyBytes + 1];
            var length = await errorStream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            var code = length <= ProviderErrors.MaximumErrorBodyBytes
                ? ProviderErrors.ReadCode(buffer.AsMemory(0, length)) : null;
            throw ProviderErrors.FromResponse((int)response.StatusCode, code,
                new HttpRequestException("The provider rejected the request.", null, response.StatusCode));
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var blocks = new Dictionary<int, StreamingBlock>();
        var messageUsage = new MessageUsage();
        var budget = new AgentBuiltinToolBudget(ReadMaxBuiltinToolCalls(options));
        // The BCL parser owns SSE framing (multi-line data, CRLF, comments, and an EOF that
        // closes the final event without a trailing blank line), so the adapter only maps each
        // event payload.
        await foreach (var item in SseStreams.Create(stream)
                           .EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(item.Data)) continue;

            foreach (var update in ProcessEvent(item.Data, blocks, messageUsage))
            {
                budget.Observe(update.Contents);
                yield return update;
            }
        }

        if (blocks.Values.Any(static block => block.Kind is StreamingBlockKind.ToolCall or StreamingBlockKind.ServerToolUse))
            throw new InvalidDataException("Anthropic ended the response before a tool call was complete.");
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private static IReadOnlyList<ChatResponseUpdate> ProcessEvent(
        string eventData,
        IDictionary<int, StreamingBlock> blocks,
        MessageUsage messageUsage)
    {
        using var document = JsonDocument.Parse(eventData);
        var root = document.RootElement;
        var eventType = root.GetProperty("type").GetString();
        switch (eventType)
        {
            case "error":
            {
                throw ProviderErrors.FromResponse(null, ProviderErrors.ReadCode(root),
                    new InvalidDataException("The provider reported a streaming error."));
            }
            case "message_start":
                RecordMessageStartUsage(root, messageUsage);
                return [];
            case "message_delta":
                return FinishMessage(root, messageUsage);
            case "content_block_start":
                return StartContentBlock(root, blocks);
            case "content_block_delta":
                return ApplyContentBlockDelta(root, blocks);
            case "content_block_stop":
                return FinishContentBlock(root, blocks);
            default:
                return [];
        }
    }

    /// <summary>Records the usage Anthropic reports when the message opens. Its
    /// <c>output_tokens</c> is a running count that the message's final
    /// <c>message_delta</c> supersedes, so nothing is emitted yet.</summary>
    private static void RecordMessageStartUsage(JsonElement root, MessageUsage usage)
    {
        if (!root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("usage", out var reported))
            return;

        usage.InputTokens = ReadTokenCount(reported, "input_tokens");
        usage.OutputTokens = ReadTokenCount(reported, "output_tokens");
        usage.CacheCreationInputTokens = ReadTokenCount(reported, "cache_creation_input_tokens");
        usage.CacheReadInputTokens = ReadTokenCount(reported, "cache_read_input_tokens");
    }

    /// <summary>Emits the message's usage as one usage content. Anthropic reports input tokens
    /// on <c>message_start</c> and the message's final output token count on
    /// <c>message_delta</c>; the runtime sums every usage content it receives, so the message
    /// must contribute exactly one report covering both sides. Anthropic reports no total, so
    /// it is derived as input plus output.</summary>
    private static IReadOnlyList<ChatResponseUpdate> FinishMessage(JsonElement root, MessageUsage usage)
    {
        if (root.TryGetProperty("usage", out var reported))
        {
            usage.OutputTokens = ReadTokenCount(reported, "output_tokens") ?? usage.OutputTokens;
            usage.CacheCreationInputTokens =
                ReadTokenCount(reported, "cache_creation_input_tokens") ?? usage.CacheCreationInputTokens;
            usage.CacheReadInputTokens =
                ReadTokenCount(reported, "cache_read_input_tokens") ?? usage.CacheReadInputTokens;
        }

        var uncachedInputTokens = usage.InputTokens;
        var outputTokens = usage.OutputTokens;
        var cacheCreationTokens = usage.CacheCreationInputTokens;
        var cacheReadTokens = usage.CacheReadInputTokens;
        if (uncachedInputTokens is null && outputTokens is null && cacheCreationTokens is null &&
            cacheReadTokens is null)
            return [];

        // Anthropic's input_tokens counts only the uncached prefix; cache creation and read
        // tokens complete the provider-neutral input total. The read count also stays visible
        // as the cached-input subset the runtime reports.
        var inputTokens = uncachedInputTokens is null && cacheCreationTokens is null && cacheReadTokens is null
            ? (long?)null
            : (uncachedInputTokens ?? 0) + (cacheCreationTokens ?? 0) + (cacheReadTokens ?? 0);
        return
        [
            new ChatResponseUpdate(
                ChatRole.Assistant,
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = inputTokens,
                        OutputTokenCount = outputTokens,
                        TotalTokenCount = (inputTokens ?? 0) + (outputTokens ?? 0),
                        CachedInputTokenCount = cacheReadTokens,
                        AdditionalCounts = cacheCreationTokens is { } creation
                            ? new AdditionalPropertiesDictionary<long>
                            {
                                ["cache_creation_input_tokens"] = creation
                            }
                            : null
                    })
                ])
        ];
    }

    /// <summary>Reads one usage count; an absent or non-numeric field stays unset.</summary>
    private static long? ReadTokenCount(JsonElement usage, string name)
    {
        return usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out var count)
            ? count
            : null;
    }

    /// <summary>Applies one content-block delta. Text and server-tool argument deltas accumulate
    /// into their block; a citation delta attaches a citation to the text block it belongs to.
    /// Nothing is emitted until the block stops, because the accumulated block is what must be
    /// preserved and replayed verbatim.</summary>
    private static IReadOnlyList<ChatResponseUpdate> ApplyContentBlockDelta(
        JsonElement root,
        IDictionary<int, StreamingBlock> blocks)
    {
        var delta = root.GetProperty("delta");
        var index = root.GetProperty("index").GetInt32();
        switch (delta.GetProperty("type").GetString())
        {
            case "text_delta":
            {
                var text = delta.GetProperty("text").GetString();
                if (string.IsNullOrEmpty(text)) return [];
                // Streamed through immediately so partial output survives a cancellation or a
                // truncated stream. A delta for a block that never announced itself still
                // opens one rather than failing the whole stream.
                if (!blocks.TryGetValue(index, out var textBlock))
                {
                    textBlock = StreamingBlock.Text();
                    blocks[index] = textBlock;
                }

                if (textBlock.Kind != StreamingBlockKind.Text)
                    throw new InvalidDataException(
                        $"Anthropic streamed text for non-text content block {index}.");

                textBlock.TextBuilder.Append(text);
                return [new ChatResponseUpdate(ChatRole.Assistant, text)];
            }
            case "input_json_delta":
            {
                // Both a client tool_use block and a server_tool_use block stream their
                // arguments as input_json_delta.
                if (!blocks.TryGetValue(index, out var call) ||
                    call.Kind is not (StreamingBlockKind.ToolCall or StreamingBlockKind.ServerToolUse))
                    throw new InvalidDataException(
                        $"Anthropic streamed tool arguments for unknown content block {index}.");

                call.Arguments.Append(delta.GetProperty("partial_json").GetString());
                return [];
            }
            case "citations_delta":
            {
                if (blocks.TryGetValue(index, out var cited) &&
                    cited.Kind == StreamingBlockKind.Text &&
                    delta.TryGetProperty("citation", out var citation))
                    cited.Citations.Add(citation.Clone());

                return [];
            }
            case "thinking_delta":
            {
                if (!blocks.TryGetValue(index, out var thinking) ||
                    thinking.Kind != StreamingBlockKind.Thinking)
                    throw new InvalidDataException(
                        $"Anthropic streamed thinking text for unknown content block {index}.");

                if (delta.TryGetProperty("thinking", out var text) &&
                    text.ValueKind == JsonValueKind.String)
                    thinking.TextBuilder.Append(text.GetString());
                return [];
            }
            case "signature_delta":
            {
                if (!blocks.TryGetValue(index, out var thinking) ||
                    thinking.Kind != StreamingBlockKind.Thinking)
                    throw new InvalidDataException(
                        $"Anthropic streamed a thinking signature for unknown content block {index}.");

                if (delta.TryGetProperty("signature", out var signature) &&
                    signature.ValueKind == JsonValueKind.String)
                    thinking.Signature = signature.GetString();
                return [];
            }
            default:
                return [];
        }
    }

    private static IReadOnlyList<ChatResponseUpdate> FinishContentBlock(
        JsonElement root,
        IDictionary<int, StreamingBlock> blocks)
    {
        var index = root.GetProperty("index").GetInt32();
        if (!blocks.Remove(index, out var block)) return [];

        switch (block.Kind)
        {
            case StreamingBlockKind.ToolCall:
                return
                [
                    new ChatResponseUpdate(
                        ChatRole.Assistant,
                        [
                            new FunctionCallContent(
                                block.CallId,
                                block.Name,
                                ParseArguments(block.Arguments.ToString()))
                        ])
                ];
            case StreamingBlockKind.ServerToolUse:
                return
                [
                    new ChatResponseUpdate(
                        ChatRole.Assistant,
                        [CreateServerToolUseContent(block)])
                ];
            case StreamingBlockKind.Thinking:
                return CreateThinkingUpdate(block);
            case StreamingBlockKind.RedactedThinking:
                return CreateRedactedThinkingUpdate(block);
            case StreamingBlockKind.Text:
            {
                // The text and its citations both arrive as deltas, so the complete block can
                // only be built here. It is reconstructed rather than replayed from the start
                // event (which is an empty stub) so citations keep their encrypted_index.
                // The text itself already streamed with its deltas. When the block carried
                // citations, emit them as a trailing empty-text item: Microsoft.Extensions.AI
                // aggregates its annotations without repeating any text, and the preserved
                // wire block is what the next turn replays. The write path merges the run of
                // text items back into the single block Anthropic expects.
                if (block.Citations.Count == 0) return [];

                var citations = new TextContent(string.Empty);
                var annotations = new List<AIAnnotation>(block.Citations.Count);
                foreach (var citation in block.Citations)
                    annotations.Add(CreateCitationAnnotation(citation));

                citations.Annotations = annotations;
                ShadeWithRawBlock(citations, BuildTextBlock(block));
                return [new ChatResponseUpdate(ChatRole.Assistant, [citations])];
            }
            default:
                return [];
        }
    }

    /// <summary>Rebuilds a complete text block, citations included. The streaming start event
    /// carries an empty stub, so replay needs the assembled form; the citation objects are
    /// emitted exactly as received, which preserves their opaque <c>encrypted_index</c>.</summary>
    private static JsonElement BuildTextBlock(StreamingBlock block)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", block.TextBuilder.ToString());
        writer.WritePropertyName("citations");
        writer.WriteStartArray();
        foreach (var citation in block.Citations) citation.WriteTo(writer);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>Builds the provider-neutral server tool call content and attaches the exact wire
    /// block, which is what a later turn replays.</summary>
    private static ToolCallContent CreateServerToolUseContent(StreamingBlock block)
    {
        var arguments = ParseArguments(block.Arguments.ToString());
        if (block.Name is "code_execution" or "bash_code_execution" or "text_editor_code_execution")
        {
            var execution = new CodeInterpreterToolCallContent(block.CallId);
            ShadeWithRawBlock(execution, block.RawBlock ?? BuildServerToolUseBlock(block, arguments));
            return execution;
        }

        var content = new WebSearchToolCallContent(block.CallId)
        {
            Queries = new List<string>()
        };
        // ParseArguments preserves values as JsonElement, so read the text through the element.
        if (arguments.TryGetValue(block.Name == "web_fetch" ? "url" : "query", out var query))
        {
            var text = query switch
            {
                string direct => direct,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null
            };
            if (!string.IsNullOrEmpty(text)) content.Queries.Add(text);
        }

        ShadeWithRawBlock(content, block.RawBlock ?? BuildServerToolUseBlock(block, arguments));
        return content;
    }

    /// <summary>Builds the private reasoning content for a completed thinking block. The exact
    /// wire form is preserved so the next turn replays the provider's signature unchanged; the
    /// runtime keeps the content out of the public transcript.</summary>
    private static IReadOnlyList<ChatResponseUpdate> CreateThinkingUpdate(StreamingBlock block)
    {
        var content = new TextReasoningContent(block.TextBuilder.ToString())
        {
            ProtectedData = block.Signature
        };
        var raw = block.RawBlock ?? BuildThinkingBlock(block);
        content.AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [RawBlockProperty] = raw
        };
        return [new ChatResponseUpdate(ChatRole.Assistant, [content])];
    }

    private static IReadOnlyList<ChatResponseUpdate> CreateRedactedThinkingUpdate(StreamingBlock block)
    {
        if (block.RawBlock is not { } raw)
            throw new InvalidDataException("Anthropic redacted a thinking block without its payload.");

        var content = new TextReasoningContent(null)
        {
            ProtectedData = block.Signature,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [RawBlockProperty] = raw
            }
        };
        return [new ChatResponseUpdate(ChatRole.Assistant, [content])];
    }

    private static JsonElement BuildThinkingBlock(StreamingBlock block)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("type", "thinking");
        writer.WriteString("thinking", block.TextBuilder.ToString());
        writer.WriteString("signature", block.Signature ?? string.Empty);
        writer.WriteEndObject();
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }


    private static JsonElement BuildServerToolUseBlock(
        StreamingBlock block,
        Dictionary<string, object?> arguments)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("type", "server_tool_use");
        writer.WriteString("id", block.CallId);
        writer.WriteString("name", block.Name);
        writer.WritePropertyName("input");
        WriteArguments(writer, arguments);
        writer.WriteEndObject();
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static CitationAnnotation CreateCitationAnnotation(JsonElement citation)
    {
        var annotation = new CitationAnnotation();
        if (citation.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            annotation.Title = title.GetString();

        if (citation.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri))
            annotation.Url = uri;

        if (citation.TryGetProperty("cited_text", out var citedText) &&
            citedText.ValueKind == JsonValueKind.String)
            annotation.Snippet = citedText.GetString();

        annotation.AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [RawBlockProperty] = citation
        };
        return annotation;
    }

    private static void ShadeWithRawBlock(AIContent content, JsonElement? rawBlock)
    {
        if (rawBlock is not { } block) return;

        content.AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [RawBlockProperty] = block
        };
    }

    private byte[] CreateRequestBody(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("model", _model);
        writer.WriteNumber("max_tokens", options?.MaxOutputTokens ?? _settings.MaxOutputTokens);
        writer.WriteBoolean("stream", true);
        WriteThinking(writer, options);
        var promptCaching = _settings.PromptCaching &&
                            options?.AdditionalProperties?.ContainsKey(AgentChatOptionKeys.DisablePromptCaching) != true;

        var systemBlocks = materialized
            .Where(static message => message.Role == ChatRole.System)
            .SelectMany(static message => message.Contents.OfType<TextContent>())
            .Select(static content => content.Text).Where(static text => !string.IsNullOrEmpty(text)).ToList();
        if (options?.Instructions is { Length: > 0 } instructions) systemBlocks.Insert(0, instructions);
        if (systemBlocks.Count > 0)
        {
            writer.WriteStartArray("system");
            for (var index = 0; index < systemBlocks.Count; index++)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", systemBlocks[index]);
                if (promptCaching && index == systemBlocks.Count - 1) WriteCacheControl(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        var conversation = materialized.Where(static message => message.Role != ChatRole.System).ToArray();
        var cacheBoundary = promptCaching
            ? Array.FindLastIndex(conversation, static message => message.Role == ChatRole.User)
            : -1;
        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        for (var index = 0; index < conversation.Length; index++)
            WriteMessage(writer, conversation[index], cacheBoundary == index);

        writer.WriteEndArray();
        WriteTools(writer, options?.Tools, ReadMaxBuiltinToolCalls(options), promptCaching);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Writes the configured extended-thinking request. A budget uses the explicit
    /// enabled form; an adaptive effort uses the provider's adaptive mode with its output
    /// configuration. A degradation retry asks for the parameter-free form.</summary>
    private void WriteThinking(Utf8JsonWriter writer, ChatOptions? options)
    {
        if (options?.AdditionalProperties?.ContainsKey(AgentChatOptionKeys.DisableReasoning) == true) return;

        if (_settings.ThinkingBudgetTokens is { } budgetTokens)
        {
            writer.WriteStartObject("thinking");
            writer.WriteString("type", "enabled");
            writer.WriteNumber("budget_tokens", budgetTokens);
            writer.WriteEndObject();
            return;
        }

        if (_settings.ThinkingEffort is not { } effort) return;

        writer.WriteStartObject("thinking");
        writer.WriteString("type", "adaptive");
        writer.WriteEndObject();
        writer.WriteStartObject("output_config");
        writer.WriteString("effort", effort);
        writer.WriteEndObject();
    }

    private static void WriteCacheControl(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("cache_control");
        writer.WriteString("type", "ephemeral");
        writer.WriteEndObject();
    }

    /// <summary>Extracts the runtime's per-request ceiling on built-in tool calls from the
    /// chat options' additional properties, when the runtime configured one.</summary>
    private static int? ReadMaxBuiltinToolCalls(ChatOptions? options)
    {
        return options?.AdditionalProperties?.TryGetValue(AgentChatOptionKeys.MaxBuiltinToolCalls, out var value) == true &&
               value is int limit
            ? limit
            : null;
    }

    private static void WriteMessage(Utf8JsonWriter writer, ChatMessage message, bool cacheBoundary)
    {
        writer.WriteStartObject();
        writer.WriteString("role", message.Role == ChatRole.Assistant ? "assistant" : "user");
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        var contents = MergeAssistantText(message);
        for (var index = 0; index < contents.Count; index++)
        {
            var content = contents[index];
            var cacheLast = cacheBoundary && index == contents.Count - 1;
            switch (content)
            {
                case TextContent text:
                    // The merged block carries a preserved wire form when the provider's text
                    // block had citations, and is rebuilt from the neutral fields otherwise.
                    if (TryWriteRawBlock(writer, text, cacheLast)) break;

                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case TextReasoningContent reasoning:
                    // Signed thinking blocks must replay verbatim; their signature is what
                    // binds the block to the provider's internal reasoning state.
                    if (TryWriteRawBlock(writer, reasoning, cacheLast: false)) break;

                    if (reasoning.ProtectedData is not { Length: > 0 } signature)
                        throw new NotSupportedException(
                            "An Anthropic thinking block cannot be replayed without its signature.");

                    writer.WriteStartObject();
                    writer.WriteString("type", "thinking");
                    writer.WriteString("thinking", reasoning.Text);
                    writer.WriteString("signature", signature);
                    writer.WriteEndObject();
                    break;
                case DataContent { MediaType: "image/png" or "image/jpeg" or "image/gif" or "image/webp" } image:
                    writer.WriteStartObject();
                    writer.WriteString("type", "image");
                    writer.WriteStartObject("source");
                    writer.WriteString("type", "base64");
                    writer.WriteString("media_type", image.MediaType);
                    writer.WriteBase64String("data", image.Data.Span);
                    writer.WriteEndObject();
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case DataContent { MediaType: "application/pdf" } document:
                    writer.WriteStartObject();
                    writer.WriteString("type", "document");
                    writer.WriteStartObject("source");
                    writer.WriteString("type", "base64");
                    writer.WriteString("media_type", document.MediaType);
                    writer.WriteBase64String("data", document.Data.Span);
                    writer.WriteEndObject();
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case FunctionCallContent call:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_use");
                    writer.WriteString("id", call.CallId);
                    writer.WriteString("name", call.Name);
                    writer.WritePropertyName("input");
                    WriteArguments(writer, call.Arguments);
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case FunctionResultContent result:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("tool_use_id", result.CallId);
                    writer.WriteString("content", FormatResult(result.Result));
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case CodeInterpreterToolCallContent or CodeInterpreterToolResultContent:
                    if (TryWriteRawBlock(writer, content, cacheLast)) break;
                    throw new NotSupportedException("Code execution replay requires the original server block.");
                case WebSearchToolCallContent search:
                    // Replay the exact server_tool_use block Anthropic sent. Its input and id
                    // are what the following result block is bound to.
                    if (TryWriteRawBlock(writer, search, cacheLast)) break;

                    throw new NotSupportedException(
                        "An Anthropic web search call cannot be replayed without its original wire block.");
                case WebSearchToolResultContent searchResult:
                    // Replay verbatim so encrypted_content survives; an altered or dropped
                    // value makes Anthropic reject the follow-up request.
                    if (TryWriteRawBlock(writer, searchResult, cacheLast)) break;

                    throw new NotSupportedException(
                        "An Anthropic web search result cannot be replayed without its original wire block.");
                case UsageContent:
                    break;
                default:
                    throw new NotSupportedException(
                        $"Anthropic Messages does not support content type '{content.GetType().Name}'.");
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>Collapses a run of adjacent text items back into the single block Anthropic
    /// renders. Streaming emits the text as deltas and any citations as a trailing empty-text
    /// item, so replay has to rejoin them; the merged item takes the preserved wire block when
    /// one of the run carried it.</summary>
    private static IReadOnlyList<AIContent> MergeAssistantText(ChatMessage message)
    {
        if (!message.Contents.Any(static content => content is TextContent)) return [.. message.Contents];

        var merged = new List<AIContent>(message.Contents.Count);
        TextContent? pending = null;
        foreach (var content in message.Contents)
        {
            if (content is not TextContent text)
            {
                Flush(merged, ref pending);
                merged.Add(content);
                continue;
            }

            if (pending is null)
            {
                pending = text;
                continue;
            }

            pending = new TextContent(pending.Text + text.Text)
            {
                Annotations = [.. pending.Annotations ?? [], .. text.Annotations ?? []],
                AdditionalProperties = pending.AdditionalProperties ?? text.AdditionalProperties
            };
        }

        Flush(merged, ref pending);
        return merged;

        static void Flush(List<AIContent> target, ref TextContent? pending)
        {
            if (pending is null) return;

            // The wire block belongs on the merged item, whichever part of the run carried it.
            target.Add(pending);
            pending = null;
        }
    }

    /// <summary>Writes the content's preserved wire block, when it has one. Returns false when
    /// there is nothing to replay and the caller should use its neutral projection, or when a
    /// cache breakpoint must be injected and the preserved block cannot carry it.</summary>
    private static bool TryWriteRawBlock(Utf8JsonWriter writer, AIContent content, bool cacheLast)
    {
        if (cacheLast) return false;
        if (content.AdditionalProperties is not { } properties ||
            !properties.TryGetValue(RawBlockProperty, out var value) ||
            value is not JsonElement block)
            return false;

        block.WriteTo(writer);
        return true;
    }

    private void WriteTools(
        Utf8JsonWriter writer,
        IList<AITool>? tools,
        int? maxBuiltinToolCalls,
        bool promptCaching)
    {
        if (tools is not { Count: > 0 }) return;

        writer.WritePropertyName("tools");
        writer.WriteStartArray();
        for (var index = 0; index < tools.Count; index++)
        {
            var tool = tools[index];
            var cacheLast = promptCaching && index == tools.Count - 1;
            switch (tool)
            {
                case AIFunctionDeclaration function:
                    writer.WriteStartObject();
                    writer.WriteString("name", function.Name);
                    if (!string.IsNullOrWhiteSpace(function.Description))
                        writer.WriteString("description", function.Description);

                    writer.WritePropertyName("input_schema");
                    function.JsonSchema.WriteTo(writer);
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case HostedWebFetchTool:
                case HostedCodeInterpreterTool:
                    writer.WriteStartObject();
                    var fetch = tool is HostedWebFetchTool;
                    writer.WriteString("type", fetch ? "web_fetch_20250910" : "code_execution_20250825");
                    writer.WriteString("name", fetch ? "web_fetch" : "code_execution");
                    if (fetch && maxBuiltinToolCalls is { } maximum) writer.WriteNumber("max_uses", maximum);
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                case HostedWebSearchTool:
                    // Anthropic's server tool: declared by type and name, with no input schema.
                    // The provider runs the search and returns the results in the response; a
                    // configured endpoint limit maps onto the wire's own per-request cap.
                    writer.WriteStartObject();
                    writer.WriteString("type", WebSearchToolType);
                    writer.WriteString("name", WebSearchToolName);
                    if (maxBuiltinToolCalls is { } maxUses) writer.WriteNumber("max_uses", maxUses);
                    if (cacheLast) WriteCacheControl(writer);
                    writer.WriteEndObject();
                    break;
                default:
                    throw new NotSupportedException(
                        $"Anthropic Messages does not support tool type '{tool.GetType().Name}'.");
            }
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
                    $"Anthropic Messages cannot serialize argument value type '{value.GetType().Name}'.");
        }
    }

    private static string FormatResult(object? result)
    {
        return result switch
        {
            null => "null",
            string text => text,
            JsonElement element => element.GetRawText(),
            _ => result.ToString() ?? string.Empty
        };
    }

    /// <summary>Registers a starting content block. A web search result block arrives complete, so
    /// it is emitted immediately; text and server tool use blocks accumulate deltas and are
    /// emitted when they stop.</summary>
    private static IReadOnlyList<ChatResponseUpdate> StartContentBlock(
        JsonElement root,
        IDictionary<int, StreamingBlock> blocks)
    {
        var block = root.GetProperty("content_block");
        var index = root.GetProperty("index").GetInt32();
        switch (block.GetProperty("type").GetString())
        {
            case "text":
                if (!blocks.TryAdd(index, StreamingBlock.Text(block)))
                    throw new InvalidDataException($"Anthropic repeated content block index {index}.");

                return [];
            case "tool_use":
            {
                var call = StreamingBlock.ToolCall(
                    block.GetProperty("id").GetString()
                    ?? throw new InvalidDataException("Anthropic tool_use omitted its id."),
                    block.GetProperty("name").GetString()
                    ?? throw new InvalidDataException("Anthropic tool_use omitted its name."));
                if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
                    input.EnumerateObject().Any())
                    call.Arguments.Append(input.GetRawText());

                if (!blocks.TryAdd(index, call))
                    throw new InvalidDataException($"Anthropic repeated content block index {index}.");

                return [];
            }
            case "server_tool_use":
            {
                var call = StreamingBlock.ServerToolUse(
                    block.GetProperty("id").GetString()
                    ?? throw new InvalidDataException("Anthropic server_tool_use omitted its id."),
                    block.GetProperty("name").GetString()
                    ?? throw new InvalidDataException("Anthropic server_tool_use omitted its name."));
                if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
                    input.EnumerateObject().Any())
                    call.Arguments.Append(input.GetRawText());

                if (!blocks.TryAdd(index, call))
                    throw new InvalidDataException($"Anthropic repeated content block index {index}.");

                return [];
            }
            case "thinking":
            {
                var thinking = StreamingBlock.Thinking();
                if (block.TryGetProperty("thinking", out var text) && text.ValueKind == JsonValueKind.String)
                    thinking.TextBuilder.Append(text.GetString());
                if (block.TryGetProperty("signature", out var signature) &&
                    signature.ValueKind == JsonValueKind.String)
                    thinking.Signature = signature.GetString();

                if (!blocks.TryAdd(index, thinking))
                    throw new InvalidDataException($"Anthropic repeated content block index {index}.");

                return [];
            }
            case "redacted_thinking":
            {
                // The redacted payload is opaque but load-bearing: it replays verbatim so the
                // provider can restore the reasoning state it withheld from the client.
                var redacted = StreamingBlock.RedactedThinking(block.Clone());
                if (block.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                    redacted.Signature = data.GetString();

                if (!blocks.TryAdd(index, redacted))
                    throw new InvalidDataException($"Anthropic repeated content block index {index}.");

                return [];
            }
            case "code_execution_tool_result":
            case "bash_code_execution_tool_result":
            case "text_editor_code_execution_tool_result":
            {
                var id = block.GetProperty("tool_use_id").GetString()
                         ?? throw new InvalidDataException("Missing server execution id.");
                var result = new CodeInterpreterToolResultContent(id) { Outputs = [] };
                if (block.TryGetProperty("content", out var output) && output.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "stdout", "stderr" })
                        if (output.TryGetProperty(key, out var text) && text.ValueKind == JsonValueKind.String &&
                            text.GetString() is { Length: > 0 } value)
                            result.Outputs.Add(new TextContent(value));
                    if (output.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.String)
                        result.Outputs.Add(new ErrorContent(error.GetString()));
                }
                ShadeWithRawBlock(result, block.Clone());
                blocks.Remove(index);
                return [new ChatResponseUpdate(ChatRole.Assistant, [result])];
            }
            case "web_fetch_tool_result":
            case "web_search_tool_result":
            {
                var toolUseId = block.GetProperty("tool_use_id").GetString()
                                ?? throw new InvalidDataException(
                                    "Anthropic web_search_tool_result omitted its tool_use_id.");
                var content = new WebSearchToolResultContent(toolUseId)
                {
                    Outputs = new List<AIContent>()
                };
                var raw = block.Clone();
                content.AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [RawBlockProperty] = raw
                };
                if (raw.TryGetProperty("content", out var payload) && payload.ValueKind == JsonValueKind.Object)
                {
                    if (payload.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.String)
                        content.Outputs.Add(new ErrorContent(error.GetString()));
                    else if (payload.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
                             Uri.TryCreate(url.GetString(), UriKind.Absolute, out var address) &&
                             address.Scheme is "https" or "http")
                        content.Outputs.Add(new TextContent(address.AbsoluteUri)
                        {
                            Annotations = [new CitationAnnotation { Url = address }]
                        });
                }
                if (raw.TryGetProperty("content", out var results) &&
                    results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var result in results.EnumerateArray())
                    {
                        if (result.TryGetProperty("type", out var resultType) &&
                            resultType.GetString() == "web_search_tool_result_error")
                            content.Outputs.Add(new ErrorContent(
                                result.TryGetProperty("error_code", out var code)
                                    ? code.GetString()
                                    : "web_search_tool_result_error"));
                    }
                }

                blocks.Remove(index);
                return [new ChatResponseUpdate(ChatRole.Assistant, [content])];
            }
            default:
                return [];
        }
    }

    private static Dictionary<string, object?> ParseArguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Anthropic tool arguments must be a JSON object.");

        return document.RootElement.EnumerateObject()
            .ToDictionary(
                static property => property.Name,
                static property => (object?)property.Value.Clone(),
                StringComparer.Ordinal);
    }

    private static Uri NormalizeEndpoint(Uri endpoint)
    {
        var value = endpoint.AbsoluteUri;
        return value.EndsWith('/') ? endpoint : new Uri(value + '/');
    }

    /// <summary>The usage Anthropic has reported for the message currently streaming. Input
    /// tokens arrive with <c>message_start</c> and the final output count with
    /// <c>message_delta</c>; both sides are cumulative for the message, so the latest report
    /// wins.</summary>
    private sealed class MessageUsage
    {
        internal long? InputTokens { get; set; }

        internal long? OutputTokens { get; set; }

        internal long? CacheCreationInputTokens { get; set; }

        internal long? CacheReadInputTokens { get; set; }
    }

    private sealed class StreamingBlock(StreamingBlockKind kind, string callId = "", string name = "")
    {
        internal StreamingBlockKind Kind { get; } = kind;

        internal string CallId { get; } = callId;

        internal string Name { get; } = name;

        /// <summary>Accumulated text of a text block.</summary>
        internal StringBuilder TextBuilder { get; } = new();

        /// <summary>Accumulated argument JSON for tool call and server tool use blocks.</summary>
        internal StringBuilder Arguments { get; } = new();

        /// <summary>Citations attached to a text block, in arrival order.</summary>
        internal List<JsonElement> Citations { get; } = [];

        /// <summary>The provider signature of a thinking block, or the opaque payload of a
        /// redacted thinking block.</summary>
        internal string? Signature { get; set; }

        /// <summary>The exact wire block, when Anthropic supplied one whole.</summary>
        internal JsonElement? RawBlock { get; set; }

        internal static StreamingBlock Text(JsonElement? block = null)
        {
            return new StreamingBlock(StreamingBlockKind.Text)
            {
                RawBlock = block?.Clone()
            };
        }

        internal static StreamingBlock Thinking()
        {
            return new StreamingBlock(StreamingBlockKind.Thinking);
        }

        internal static StreamingBlock RedactedThinking(JsonElement block)
        {
            return new StreamingBlock(StreamingBlockKind.RedactedThinking)
            {
                RawBlock = block
            };
        }

        internal static StreamingBlock ToolCall(string callId, string name)
        {
            return new StreamingBlock(StreamingBlockKind.ToolCall, callId, name);
        }

        internal static StreamingBlock ServerToolUse(string callId, string name)
        {
            return new StreamingBlock(StreamingBlockKind.ServerToolUse, callId, name);
        }
    }

    private enum StreamingBlockKind
    {
        Text,
        Thinking,
        RedactedThinking,
        ToolCall,
        ServerToolUse
    }
}
