using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maieutics.Providers.ChatGpt;

/// <summary>
///     Applies ChatGPT subscription OAuth credentials, workspace headers, Responses backend
///     payload normalization, and single-retry 401 token refresh on top of the OpenAI SDK's
///     HTTP pipeline.
/// </summary>
internal sealed class ChatGptAuthTransportHandler : DelegatingHandler
{
    private static readonly string[] UnsupportedResponsesFields =
    [
        "max_output_tokens",
        "max_tool_calls",
        "temperature",
        "top_p",
        "previous_response_id"
    ];

    private readonly ChatGptAuthService _auth;
    private readonly string _account;
    private readonly string? _workspaceId;
    private readonly string _originator;

    internal ChatGptAuthTransportHandler(
        ChatGptAuthService auth,
        string account,
        string? workspaceId,
        string originator,
        HttpMessageHandler? innerHandler = null)
        : base(innerHandler ?? new HttpClientHandler())
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _account = ChatGptAuthService.NormalizeAccount(account);
        _workspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        _originator = string.IsNullOrWhiteSpace(originator) ? ChatGptProtocol.DefaultOriginator : originator.Trim();
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        byte[]? bufferedBody = null;
        string? contentType = null;
        var isResponsesPost = request.Method == HttpMethod.Post &&
                              request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) == true;
        if (request.Content is not null)
        {
            contentType = request.Content.Headers.ContentType?.ToString();
            bufferedBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (isResponsesPost && bufferedBody.Length > 0)
            {
                bufferedBody = NormalizeResponsesPayload(bufferedBody);
                contentType = "application/json";
            }
        }

        var token = await _auth.AcquireAccessTokenAsync(_account, failedGeneration: null, cancellationToken)
            .ConfigureAwait(false);
        using var firstAttempt = CloneRequest(request, bufferedBody, contentType, isResponsesPost, token);
        var response = await base.SendAsync(firstAttempt, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        var refreshed = await _auth.AcquireAccessTokenAsync(
                _account,
                failedGeneration: token.Generation,
                cancellationToken)
            .ConfigureAwait(false);
        using var retryAttempt = CloneRequest(request, bufferedBody, contentType, isResponsesPost, refreshed);
        return await base.SendAsync(retryAttempt, cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage CloneRequest(
        HttpRequestMessage template,
        byte[]? body,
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
        if (isResponsesPost)
        {
            clone.Headers.Accept.Clear();
            clone.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        if (body is not null)
        {
            var content = new ByteArrayContent(body);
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

    internal static byte[] NormalizeResponsesPayload(byte[] payload)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            return payload;
        }

        if (parsed is not JsonObject root) return payload;

        root["store"] = false;
        root["stream"] = true;

        foreach (var field in UnsupportedResponsesFields)
            root.Remove(field);

        if (root["instructions"] is not JsonValue instructionsValue ||
            !instructionsValue.TryGetValue<string>(out var instructionsText) ||
            string.IsNullOrWhiteSpace(instructionsText))
        {
            root["instructions"] = ChatGptProtocol.DefaultFallbackInstructions;
        }

        EnsureIncludeEncryptedReasoning(root);
        return Encoding.UTF8.GetBytes(root.ToJsonString());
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

        root["include"] = new JsonArray((JsonNode?)JsonValue.Create(encrypted));
    }
}
