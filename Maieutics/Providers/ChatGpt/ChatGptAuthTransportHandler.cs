using System.Net;
using System.Net.Http.Headers;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.ChatGpt;

/// <summary>
///     Applies ChatGPT subscription OAuth credentials, workspace headers, Responses backend
///     payload normalization, and single-retry 401 token refresh on top of the OpenAI SDK's
///     HTTP pipeline.
/// </summary>
internal sealed class ChatGptAuthTransportHandler(
    ChatGptAuthService auth,
    string account,
    string? workspaceId,
    string originator,
    HttpMessageHandler? innerHandler = null,
    ILogger? logger = null) : DelegatingHandler(innerHandler ?? new ProviderHttp.PooledTransport())
{
    private static readonly string[] UnsupportedResponsesFields =
    [
        "max_output_tokens",
        "max_tool_calls",
        "temperature",
        "top_p",
        "previous_response_id",
        "user",
        "metadata",
        "truncation",
        "prompt_cache_retention",
        "safety_identifier",
        "service_tier",
        "background",
        "stream_options"
    ];

    private readonly string _account = ChatGptAuthService.NormalizeAccount(account);
    private readonly string? _workspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
    private readonly string _originator = string.IsNullOrWhiteSpace(originator) ? ChatGptProtocol.DefaultOriginator : originator.Trim();
    internal static readonly HttpRequestOptionsKey<(string? Revision, long? UpdatedAt)> DiscoveryRevision =
        new("Maieutics.ChatGpt.DiscoveryRevision");

    private static void SetDiscoveryRevision(HttpRequestMessage request, ChatGptResolvedToken token)
    {
        if (request.Method == HttpMethod.Get)
            request.Options.Set(DiscoveryRevision, (token.CredentialRevision, token.MetadataUpdatedAtUnixSeconds));
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        ReadOnlyMemory<byte>? bufferedBody = null;
        string? contentType = null;
        var isResponsesPost = request.Method == HttpMethod.Post &&
                              request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) == true;
        if (request.Content is not null)
        {
            contentType = request.Content.Headers.ContentType?.ToString();
            bufferedBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (isResponsesPost && bufferedBody.Value.Length > 0)
            {
                bufferedBody = NormalizeResponsesPayload(bufferedBody.Value);
                contentType = "application/json";
            }
        }

        var token = await auth.AcquireAccessTokenAsync(_account, failedGeneration: null, cancellationToken)
            .ConfigureAwait(false);
        SetDiscoveryRevision(request, token);
        using var firstAttempt = CloneRequest(request, bufferedBody, contentType, isResponsesPost, token);
        var response = await base.SendAsync(firstAttempt, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return await FinalizeResponseAsync(response, isResponsesPost, cancellationToken).ConfigureAwait(false);

        response.Dispose();
        var refreshed = await auth.AcquireAccessTokenAsync(
                _account,
                failedGeneration: token.Generation,
                cancellationToken)
            .ConfigureAwait(false);
        SetDiscoveryRevision(request, refreshed);
        using var retryAttempt = CloneRequest(request, bufferedBody, contentType, isResponsesPost, refreshed);
        var retryResponse = await base.SendAsync(retryAttempt, cancellationToken).ConfigureAwait(false);
        return await FinalizeResponseAsync(retryResponse, isResponsesPost, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> FinalizeResponseAsync(
        HttpResponseMessage response,
        bool isResponsesPost,
        CancellationToken cancellationToken)
    {
        try
        {
            await LogResponsesErrorAsync(response, isResponsesPost, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private HttpRequestMessage CloneRequest(
        HttpRequestMessage template,
        ReadOnlyMemory<byte>? body,
        string? contentType,
        bool isResponsesPost,
        ChatGptResolvedToken token)
    {
        var clone = new HttpRequestMessage(template.Method, template.RequestUri)
        {
            Version = template.Version,
            VersionPolicy = template.VersionPolicy
        };

        foreach (var header in template.Headers)
        {
            if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, "ChatGPT-Account-ID", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, "originator", StringComparison.OrdinalIgnoreCase))
                continue;
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        clone.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        var accountId = _workspaceId ?? token.AccountId;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            clone.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", accountId);
        }

        clone.Headers.TryAddWithoutValidation("originator", _originator);
        if (clone.Headers.UserAgent.Count == 0)
            clone.Headers.TryAddWithoutValidation("User-Agent", ChatGptProtocol.BuildUserAgent(_originator));
        if (isResponsesPost)
        {
            clone.Headers.Accept.Clear();
            clone.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        if (body is not null)
        {
            var content = new ReadOnlyMemoryContent(body.Value);
            if (!string.IsNullOrWhiteSpace(contentType) &&
                MediaTypeHeaderValue.TryParse(contentType, out var parsedType))
            {
                content.Headers.ContentType = parsedType;
            }
            else
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            clone.Content = content;
        }

        return clone;
    }

    internal static ReadOnlyMemory<byte> NormalizeResponsesPayload(ReadOnlyMemory<byte> payload)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(payload); }
        catch (JsonException) { return payload; }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) return payload;
            var buffer = new ArrayBufferWriter<byte>(payload.Length);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                var options = new JsonObject { ["store"] = false, ["stream"] = true };
                var instructions = ChatGptProtocol.DefaultFallbackInstructions;
                foreach (var field in document.RootElement.EnumerateObject())
                {
                    if (UnsupportedResponsesFields.Contains(field.Name)) continue;
                    switch (field.Name)
                    {
                        case "store" or "stream": break;
                        case "instructions":
                            if (field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { } text &&
                                !string.IsNullOrWhiteSpace(text)) instructions = text;
                            break;
                        case "reasoning" or "tools" or "tool_choice" or "include":
                            options[field.Name] = field.Value.ValueKind switch
                            {
                                JsonValueKind.Array => JsonArray.Create(field.Value),
                                JsonValueKind.Object => JsonObject.Create(field.Value),
                                _ => JsonValue.Create(field.Value)
                            };
                            break;
                        default:
                            field.WriteTo(writer);
                            break;
                    }
                }
                options["instructions"] = instructions;
                NormalizeReasoning(options);
                NormalizeTools(options);
                EnsureIncludeEncryptedReasoning(options);
                foreach (var (name, node) in options)
                {
                    writer.WritePropertyName(name);
                    if (node is null) writer.WriteNullValue();
                    else node.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return buffer.WrittenMemory;
        }
    }

    private static void NormalizeReasoning(JsonObject root)
    {
        if (root["reasoning"] is not JsonObject reasoning) return;
        if (reasoning["summary"] is JsonValue summaryVal &&
            summaryVal.TryGetValue<string>(out var summary) &&
            string.Equals(summary, "concise", StringComparison.OrdinalIgnoreCase))
        {
            reasoning["summary"] = "auto";
        }
    }

    private static bool IsWebSearchPreviewType(string? toolType) =>
        !string.IsNullOrWhiteSpace(toolType) &&
        (string.Equals(toolType, "web_search_preview", StringComparison.OrdinalIgnoreCase) ||
         toolType.StartsWith("web_search_preview_", StringComparison.OrdinalIgnoreCase));

    private static void NormalizeTools(JsonObject root)
    {
        var removedApplyPatch = false;
        var remainingToolCount = 0;
        if (root["tools"] is JsonArray tools)
        {
            for (var i = tools.Count - 1; i >= 0; i--)
            {
                if (tools[i] is not JsonObject tool) continue;
                if (tool["type"] is not JsonValue typeVal ||
                    !typeVal.TryGetValue<string>(out var toolType) ||
                    string.IsNullOrWhiteSpace(toolType))
                {
                    continue;
                }

                if (IsWebSearchPreviewType(toolType))
                {
                    tool["type"] = "web_search";
                }
                else if (string.Equals(toolType, "apply_patch", StringComparison.OrdinalIgnoreCase))
                {
                    tools.RemoveAt(i);
                    removedApplyPatch = true;
                }
            }

            remainingToolCount = tools.Count;
        }

        NormalizeToolChoice(root, removedApplyPatch, remainingToolCount);
    }

    private static void NormalizeToolChoice(JsonObject root, bool removedApplyPatch, int remainingToolCount)
    {
        var choice = root["tool_choice"];
        if (choice is JsonValue choiceVal && choiceVal.TryGetValue<string>(out var choiceName))
        {
            if (IsWebSearchPreviewType(choiceName))
            {
                root["tool_choice"] = "web_search";
                return;
            }

            if (removedApplyPatch &&
                (string.Equals(choiceName, "apply_patch", StringComparison.OrdinalIgnoreCase) ||
                 (remainingToolCount == 0 &&
                  string.Equals(choiceName, "required", StringComparison.OrdinalIgnoreCase))))
            {
                root["tool_choice"] = "none";
            }

            return;
        }

        if (choice is not JsonObject choiceObj) return;
        if (choiceObj["type"] is not JsonValue choiceTypeVal ||
            !choiceTypeVal.TryGetValue<string>(out var choiceType))
        {
            return;
        }

        if (IsWebSearchPreviewType(choiceType))
        {
            choiceObj["type"] = "web_search";
            return;
        }

        if (removedApplyPatch && string.Equals(choiceType, "apply_patch", StringComparison.OrdinalIgnoreCase))
        {
            // Never delete tool_choice when a single forced tool is stripped, because removing it
            // would implicitly allow other tools the caller did not permit.
            root["tool_choice"] = "none";
            return;
        }

        if (string.Equals(choiceType, "allowed_tools", StringComparison.OrdinalIgnoreCase) &&
            choiceObj["tools"] is JsonArray allowedTools)
        {
            for (var i = allowedTools.Count - 1; i >= 0; i--)
            {
                if (allowedTools[i] is not JsonObject allowed ||
                    allowed["type"] is not JsonValue allowedTypeVal ||
                    !allowedTypeVal.TryGetValue<string>(out var allowedType))
                {
                    continue;
                }

                if (IsWebSearchPreviewType(allowedType))
                {
                    allowed["type"] = "web_search";
                }
                else if (removedApplyPatch &&
                         string.Equals(allowedType, "apply_patch", StringComparison.OrdinalIgnoreCase))
                {
                    allowedTools.RemoveAt(i);
                }
            }

            if (removedApplyPatch && allowedTools.Count == 0)
            {
                // Preserve the caller's tool restriction rather than removing tool_choice and
                // re-exposing tools that were excluded by allowed_tools.
                root["tool_choice"] = "none";
            }
        }
    }

    private async Task LogResponsesErrorAsync(
        HttpResponseMessage response,
        bool isResponsesPost,
        CancellationToken cancellationToken)
    {
        if (!isResponsesPost || logger is null || (int)response.StatusCode < 400)
            return;

        var statusCode = (int)response.StatusCode;
        var originalContent = response.Content;
        Stream? stream = null;
        byte[]? buffer = null;
        var totalRead = 0;
        var contentReplaced = false;
        try
        {
            var contentLength = originalContent.Headers.ContentLength;
            if (contentLength is > ProviderErrors.MaximumErrorBodyBytes)
            {
                logger.LogWarning(
                    "ChatGPT Codex responses request failed with HTTP {StatusCode} (type={ErrorType}, code={ErrorCode}).",
                    statusCode,
                    "none",
                    "none");
                return;
            }

            stream = await originalContent.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            buffer = new byte[ProviderErrors.MaximumErrorBodyBytes + 1];
            while (totalRead < buffer.Length)
            {
                var read = await stream.ReadAsync(
                        buffer.AsMemory(totalRead, buffer.Length - totalRead),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }

            string? errorType = null;
            string? errorCode = null;
            if (totalRead <= ProviderErrors.MaximumErrorBodyBytes)
            {
                var replacement = new ByteArrayContent(buffer, 0, totalRead);
                CopyContentHeaders(originalContent.Headers, replacement.Headers, includeContentLength: false);
                response.Content = replacement;
                contentReplaced = true;
                originalContent.Dispose();
                (errorType, errorCode) = ExtractStructuredErrorInfo(buffer.AsMemory(0, totalRead));
            }
            else
            {
                RestorePrefixedContent(response, originalContent, stream, buffer, totalRead);
                contentReplaced = true;
            }

            logger.LogWarning(
                "ChatGPT Codex responses request failed with HTTP {StatusCode} (type={ErrorType}, code={ErrorCode}).",
                statusCode,
                errorType ?? "none",
                errorCode ?? "none");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!contentReplaced)
                stream?.Dispose();
            throw;
        }
        catch (Exception)
        {
            if (!contentReplaced && stream is not null && buffer is not null && totalRead > 0)
                RestorePrefixedContent(response, originalContent, stream, buffer, totalRead);
            // Diagnostic logging must never mask the upstream HTTP response.
        }
    }

    private static void RestorePrefixedContent(
        HttpResponseMessage response,
        HttpContent originalContent,
        Stream remainder,
        byte[] prefix,
        int prefixLength)
    {
        var prefixed = new PrefixedReadStream(prefix, prefixLength, remainder, originalContent);
        var replacement = new StreamContent(prefixed);
        CopyContentHeaders(originalContent.Headers, replacement.Headers, includeContentLength: true);
        response.Content = replacement;
    }

    private static void CopyContentHeaders(
        HttpContentHeaders source,
        HttpContentHeaders destination,
        bool includeContentLength)
    {
        foreach (var header in source)
        {
            if (!includeContentLength &&
                string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            destination.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    internal static (string? ErrorType, string? ErrorCode) ExtractStructuredErrorInfo(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty) return (null, null);

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            var errorObj = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            var errorType = errorObj.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? SanitizeErrorToken(typeProp.GetString())
                : null;
            var errorCode = SanitizeErrorToken(ProviderErrors.ReadCode(root));
            if (errorCode is null &&
                errorObj.TryGetProperty("code", out var codeProp) &&
                codeProp.ValueKind == JsonValueKind.String)
            {
                errorCode = SanitizeErrorToken(codeProp.GetString());
            }

            return (errorType, errorCode);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? SanitizeErrorToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64) return null;

        foreach (var ch in trimmed)
        {
            var allowed = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' or '.';
            if (!allowed) return null;
        }

        return trimmed;
    }

    private sealed class PrefixedReadStream(
        byte[] prefix,
        int prefixLength,
        Stream remainder,
        HttpContent owner) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - _prefixOffset);
                prefix.AsSpan(_prefixOffset, toCopy).CopyTo(buffer);
                _prefixOffset += toCopy;
                return toCopy;
            }

            return remainder.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - _prefixOffset);
                prefix.AsSpan(_prefixOffset, toCopy).CopyTo(buffer.Span);
                _prefixOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return remainder.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                remainder.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await remainder.DisposeAsync().ConfigureAwait(false);
            owner.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void EnsureIncludeEncryptedReasoning(JsonObject root)
    {
        const string encrypted = "reasoning.encrypted_content";
        if (root["include"] is JsonArray include)
        {
            foreach (var item in include)
            {
                if (item is JsonValue val &&
                    val.TryGetValue<string>(out var text) &&
                    string.Equals(text, encrypted, StringComparison.Ordinal))
                    return;
            }

            include.Add((JsonNode?)JsonValue.Create(encrypted));
            return;
        }

        root["include"] = new JsonArray(JsonValue.Create(encrypted));
    }
}
