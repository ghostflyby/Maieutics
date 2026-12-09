using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.OpenAI;

/// <summary>
///     Removes provider-hosted tools from a request on a wire flavor that cannot express them.
///     The runtime composes hosted tools from the source's format capabilities; a degradation
///     retry that switches from Responses to Chat Completions must therefore keep only the local
///     function definitions instead of sending unsupported hosted declarations.
/// </summary>
internal sealed class FunctionToolOnlyChatClient(IChatClient inner) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return inner.GetResponseAsync(messages, Filter(options), cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in inner.GetStreamingResponseAsync(messages, Filter(options), cancellationToken)
                           .ConfigureAwait(false))
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        inner.GetService(serviceType, serviceKey);

    public void Dispose() => inner.Dispose();

    private static ChatOptions? Filter(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools) return options;
        if (tools.All(static tool => tool is AIFunction)) return options;

        var clone = options.Clone();
        clone.Tools = tools.OfType<AIFunction>().Cast<AITool>().ToList();
        return clone;
    }
}
