using System.Buffers;
using System.Text.Json;

namespace Maieutics.Providers.Plugins;

/// <summary>One content item in the canonical request a scriptable provider receives.</summary>
internal sealed record PluginChatContent(
    string Type,
    string? Text = null,
    string? MediaType = null,
    string? Data = null,
    string? ProtectedData = null,
    string? CallId = null,
    string? Name = null,
    JsonElement? Arguments = null,
    JsonElement? Result = null);

internal sealed record PluginChatMessage(string Role, IReadOnlyList<PluginChatContent> Contents);

internal sealed record PluginChatTool(string Name, string? Description, JsonElement Parameters);

internal sealed record PluginChatOptions(
    int? MaxOutputTokens,
    double? Temperature,
    string? Instructions);

internal sealed record PluginChatRequest(
    string Model,
    IReadOnlyList<PluginChatMessage> Messages,
    IReadOnlyList<PluginChatTool>? Tools,
    PluginChatOptions? Options);

/// <summary>One pull request of the scriptable provider protocol: open a stream, pull the next
/// chunk, or close it. The pull shape reuses the existing extension-call transport and keeps
/// chunks incremental without adding a second streaming control plane.</summary>
internal sealed record PluginChatStreamRequest(
    string Phase,
    string? StreamId = null,
    PluginChatRequest? Request = null);

internal sealed record PluginChatUsage(
    long? InputTokens = null,
    long? OutputTokens = null,
    long? TotalTokens = null,
    long? CachedInputTokens = null,
    long? ReasoningTokens = null);

/// <summary>One canonical streamed chunk: text, reasoning, tool call, usage, or finish.</summary>
internal sealed record PluginChatChunk(
    string Type,
    string? Text = null,
    string? Signature = null,
    string? CallId = null,
    string? Name = null,
    JsonElement? Arguments = null,
    PluginChatUsage? Usage = null,
    string? FinishReason = null);

internal sealed record PluginChatStreamResponse(
    string? StreamId = null,
    PluginChatChunk? Chunk = null,
    bool Done = false,
    string? Error = null);

/// <summary>Projects Microsoft.Extensions.AI request values onto the canonical worker payload.</summary>
internal static class PluginChatRequestProjection
{
    internal static PluginChatRequest Create(
        string model,
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
        Microsoft.Extensions.AI.ChatOptions? options)
    {
        var projected = new List<PluginChatMessage>();
        foreach (var message in messages)
        {
            var contents = new List<PluginChatContent>();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case Microsoft.Extensions.AI.TextContent text:
                        contents.Add(new PluginChatContent("text", Text: text.Text));
                        break;
                    case Microsoft.Extensions.AI.TextReasoningContent reasoning:
                        contents.Add(new PluginChatContent(
                            "reasoning",
                            Text: reasoning.Text,
                            ProtectedData: reasoning.ProtectedData));
                        break;
                    case Microsoft.Extensions.AI.DataContent { MediaType: "application/pdf" } document:
                        contents.Add(new PluginChatContent(
                            "document",
                            MediaType: document.MediaType,
                            Data: Convert.ToBase64String(document.Data.Span)));
                        break;
                    case Microsoft.Extensions.AI.DataContent media:
                        contents.Add(new PluginChatContent(
                            "image",
                            MediaType: media.MediaType,
                            Data: Convert.ToBase64String(media.Data.Span)));
                        break;
                    case Microsoft.Extensions.AI.FunctionCallContent call:
                        contents.Add(new PluginChatContent(
                            "function_call",
                            CallId: call.CallId,
                            Name: call.Name,
                            Arguments: ToJsonElement(call.Arguments)));
                        break;
                    case Microsoft.Extensions.AI.FunctionResultContent result:
                        contents.Add(new PluginChatContent(
                            "function_result",
                            CallId: result.CallId,
                            Result: ToJsonElement(result.Result)));
                        break;
                    case Microsoft.Extensions.AI.UsageContent:
                        break;
                }
            }

            projected.Add(new PluginChatMessage(RoleName(message.Role), contents));
        }

        var tools = options?.Tools?
            .OfType<Microsoft.Extensions.AI.AIFunctionDeclaration>()
            .Select(tool => new PluginChatTool(tool.Name, tool.Description, tool.JsonSchema))
            .ToArray();
        return new PluginChatRequest(
            model,
            projected,
            tools is { Length: > 0 } ? tools : null,
            new PluginChatOptions(options?.MaxOutputTokens, options?.Temperature, options?.Instructions));
    }

    private static string RoleName(Microsoft.Extensions.AI.ChatRole role)
    {
        if (role == Microsoft.Extensions.AI.ChatRole.Assistant) return "assistant";
        if (role == Microsoft.Extensions.AI.ChatRole.System) return "system";
        if (role == Microsoft.Extensions.AI.ChatRole.Tool) return "tool";
        return "user";
    }

    private static JsonElement ToJsonElement(IDictionary<string, object?>? arguments)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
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

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement ToJsonElement(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) WriteValue(writer, value);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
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
                    $"The scriptable provider cannot serialize value type '{value.GetType().Name}'.");
        }
    }
}
