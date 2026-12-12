using System.Runtime.CompilerServices;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.Plugins;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.Plugins;

/// <summary>
///     Tier 2 scriptable provider adapter. It pulls canonical chunks from an approved worker's
///     <c>ChatProvider</c> export through the existing extension-call transport; the worker owns
///     the protocol and holds the network grant that approves its endpoint access.
/// </summary>
internal sealed class PluginChatProviderChatClient(
    string model,
    Func<bool> networkGranted,
    Func<PluginChatStreamRequest, CancellationToken, Task<PluginChatStreamResponse>> invoke) : IChatClient
{
    internal PluginChatProviderChatClient(
        string model, PluginModelProviderDefinition definition, string exportName, PluginHostManager hosts)
        : this(model, () => hosts.PluginHasNetworkAccess(definition.PluginId),
            (request, token) => InvokeWorkerAsync(hosts, definition.PluginId, exportName, request, token))
    {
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
        var request = PluginChatRequestProjection.Create(model, messages, options);
        var opened = await InvokeAsync(
                new PluginChatStreamRequest("open", Request: request),
                cancellationToken)
            .ConfigureAwait(false);
        if (opened.StreamId is not { Length: > 0 } streamId)
            throw new InvalidDataException("The scriptable provider did not return a stream id.");

        var finished = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await InvokeAsync(
                        new PluginChatStreamRequest("next", streamId),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (response.Error is { Length: > 0 } error)
                    throw new InvalidDataException(error);
                if (response.Done) break;

                if (response.Chunk is { } chunk)
                {
                    if (chunk.Type == "finish") finished = true;
                    if (CreateUpdate(chunk) is { } update) yield return update;
                }
            }
        }
        finally
        {
            if (!finished && networkGranted())
                await CloseAsync(streamId).ConfigureAwait(false);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private async Task CloseAsync(string streamId)
    {
        try
        {
            _ = await InvokeAsync(
                    new PluginChatStreamRequest("close", streamId),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Closing is best effort: the worker stream dies with its worker or the next open.
        }
    }

    private Task<PluginChatStreamResponse> InvokeAsync(
        PluginChatStreamRequest request, CancellationToken cancellationToken)
    {
        if (!networkGranted())
            throw new UnauthorizedAccessException("The scriptable provider requires an active network grant.");
        return invoke(request, cancellationToken);
    }

    private static async Task<PluginChatStreamResponse> InvokeWorkerAsync(
        PluginHostManager hosts, string pluginId, string exportName, PluginChatStreamRequest request,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(
            request,
            PluginProviderJsonContext.Default.PluginChatStreamRequest);
        var outcome = await hosts.InvokeExtensionPointAsync(
                pluginId,
                exportName,
                ReplExtensionPointName.ChatProvider,
                payload,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome.IsError)
            throw ProviderErrors.FromResponse(
                null,
                outcome.Code,
                new InvalidDataException(outcome.Message));
        if (outcome.Value is not { } value)
            throw new InvalidDataException("The scriptable provider returned no response.");
        return value.Deserialize(PluginProviderJsonContext.Default.PluginChatStreamResponse)
               ?? throw new InvalidDataException("The scriptable provider returned an empty response.");
    }

    internal static ChatResponseUpdate? CreateUpdate(PluginChatChunk chunk)
    {
        switch (chunk.Type)
        {
            case "text" when chunk.Text is { Length: > 0 } text:
                return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(text)]);
            case "reasoning":
                return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new TextReasoningContent(chunk.Text) { ProtectedData = chunk.Signature }]);
            case "tool_call" when chunk.Name is { Length: > 0 } name:
                return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        chunk.CallId ?? $"call_{name}",
                        name,
                        ReadArguments(chunk.Arguments))]);
            case "usage" when chunk.Usage is { } usage:
                return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new UsageContent(new UsageDetails
                    {
                        InputTokenCount = usage.InputTokens,
                        OutputTokenCount = usage.OutputTokens,
                        TotalTokenCount = usage.TotalTokens ??
                                          (usage.InputTokens ?? 0) + (usage.OutputTokens ?? 0),
                        CachedInputTokenCount = usage.CachedInputTokens,
                        ReasoningTokenCount = usage.ReasoningTokens
                    })]);
            case "finish":
                var update = new ChatResponseUpdate(ChatRole.Assistant, []);
                if (ParseFinishReason(chunk.FinishReason) is { } finishReason)
                    update.FinishReason = finishReason;
                return update;
            default:
                return null;
        }
    }

    private static Dictionary<string, object?> ReadArguments(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } element) return [];
        return element.EnumerateObject()
            .ToDictionary(
                static property => property.Name,
                static property => (object?)property.Value.Clone(),
                StringComparer.Ordinal);
    }

    private static ChatFinishReason? ParseFinishReason(string? reason)
    {
        return reason?.Trim().ToLowerInvariant() switch
        {
            "stop" or "end_turn" => ChatFinishReason.Stop,
            "tool_calls" or "tool_call" => ChatFinishReason.ToolCalls,
            "length" or "max_tokens" => ChatFinishReason.Length,
            "content_filter" or "safety" => ChatFinishReason.ContentFilter,
            _ => null
        };
    }
}
