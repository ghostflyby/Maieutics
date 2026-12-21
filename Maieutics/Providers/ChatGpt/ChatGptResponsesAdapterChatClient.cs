using System.Runtime.CompilerServices;
using System.Text;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers.ChatGpt;

/// <summary>
///     Adapts the provider-neutral <see cref="IChatClient" /> contract to the ChatGPT backend
///     Responses surface: non-streaming calls aggregate the streaming path, system messages are
///     folded into a non-empty top-level <c>instructions</c> field, and unsupported platform
///     controls are cleared before SDK serialization.
/// </summary>
internal sealed class ChatGptResponsesAdapterChatClient(IChatClient innerClient)
    : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToChatResponseAsync(cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var (preparedMessages, preparedOptions) = Prepare(messages, options);
        await foreach (var update in base
                           .GetStreamingResponseAsync(preparedMessages, preparedOptions, cancellationToken)
                           .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    internal static (IReadOnlyList<ChatMessage> Messages, ChatOptions Options) Prepare(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options)
    {
        var instructions = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
            instructions.Append(options.Instructions.Trim());

        var filtered = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var text = message.Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (instructions.Length > 0) instructions.Append("\n\n");
                    instructions.Append(text.Trim());
                }

                continue;
            }

            filtered.Add(message);
        }

        if (instructions.Length == 0)
            instructions.Append(ChatGptProtocol.DefaultFallbackInstructions);

        var prepared = options?.Clone() ?? new ChatOptions();
        prepared.Instructions = instructions.ToString();
        prepared.MaxOutputTokens = null;
        if (prepared.AdditionalProperties is not null)
        {
            var copy = new AdditionalPropertiesDictionary();
            foreach (var pair in prepared.AdditionalProperties)
            {
                if (string.Equals(pair.Key, AgentChatOptionKeys.MaxBuiltinToolCalls, StringComparison.Ordinal))
                    continue;
                copy[pair.Key] = pair.Value;
            }

            prepared.AdditionalProperties = copy;
        }

        return (filtered, prepared);
    }
}
