using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.OpenAI;

/// <summary>
///     Enforces the configured per-request ceiling on provider-side built-in tool calls
///     (<see cref="AgentChatOptionKeys.MaxBuiltinToolCalls" />) for providers whose wire has no
///     native cap parameter. The provider executes built-in tools like web search server-side,
///     so the ceiling cannot be pushed onto the request; instead the client counts every
///     provider-hosted tool call the response surfaces — not just web search — and fails the
///     request with a typed error once the ceiling is exceeded. Local function calls are not
///     built-in calls and are excluded. With no configured limit this wrapper is pass-through.
/// </summary>
internal sealed class BuiltinToolCallLimitChatClient(IChatClient innerClient) : IChatClient
{
    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await innerClient
            .GetResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false);
        AssertWithinLimit(response.Messages.SelectMany(static message => message.Contents), options);
        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        var seen = 0;
        var limit = ReadMaxBuiltinToolCalls(options);
        await foreach (var update in innerClient.GetStreamingResponseAsync(messages, options, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (limit is { } ceiling)
            {
                seen += CountBuiltinCalls(update.Contents);
                if (seen > ceiling)
                    throw new AgentToolLimitExceededException("MaxBuiltinToolCalls", ceiling);
            }

            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        innerClient.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    void IDisposable.Dispose() => innerClient.Dispose();

    private static int? ReadMaxBuiltinToolCalls(ChatOptions? options)
    {
        return options?.AdditionalProperties?.TryGetValue(AgentChatOptionKeys.MaxBuiltinToolCalls, out var value) == true &&
               value is int limit
            ? limit
            : null;
    }

    private static void AssertWithinLimit(IEnumerable<AIContent> contents, ChatOptions? options)
    {
        if (ReadMaxBuiltinToolCalls(options) is not { } ceiling) return;

        if (CountBuiltinCalls(contents) > ceiling)
            throw new AgentToolLimitExceededException("MaxBuiltinToolCalls", ceiling);
    }

    /// <summary>Counts provider-executed tool calls. Every hosted tool content derives from
    /// <see cref="ToolCallContent" />; the local function contract is excluded because the
    /// runtime bounds those separately.</summary>
    private static int CountBuiltinCalls(IEnumerable<AIContent> contents)
    {
        var count = 0;
        foreach (var content in contents)
            if (content is ToolCallContent and not FunctionCallContent)
                count++;

        return count;
    }
}
