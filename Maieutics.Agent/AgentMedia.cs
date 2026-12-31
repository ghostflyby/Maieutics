using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

[Flags]
internal enum AgentOutputMedia
{
    Text = 1,
    Structured = 2,
    Image = 4,
    Document = 8
}

internal static class AgentMedia
{
    internal const int MaximumImages = 4;
    internal const int MaximumImageBytes = 4 * 1024 * 1024;
    internal const int MaximumDocuments = 4;
    internal const int MaximumDocumentBytes = 4 * 1024 * 1024;
    private const int MaximumRequestBytes = 12 * 1024 * 1024;

    internal static string? DetectImage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }

    internal static string? DetectDocument(ReadOnlySpan<byte> bytes)
    {
        return bytes.StartsWith("%PDF-"u8) ? "application/pdf" : null;
    }

    internal static JsonElement AddReferences(JsonElement result, IReadOnlyList<AgentObjectDescriptor> references)
    {
        if (references.Count == 0) return result;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in result.EnumerateObject())
                if (!property.NameEquals("images")) property.WriteTo(writer);
            writer.WriteStartArray("images");
            foreach (var reference in references)
            {
                writer.WriteStartObject();
                writer.WriteString("sha256", reference.Sha256);
                writer.WriteNumber("size", reference.Size);
                writer.WriteString("mediaType", reference.MediaType);
                writer.WriteString("uri", reference.Name ?? $"objects://{reference.Sha256}");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        stream.Position = 0;
        using var json = JsonDocument.Parse(stream);
        return json.RootElement.Clone();
    }

    internal static IEnumerable<AgentObjectDescriptor> References(ChatMessage message)
    {
        foreach (var content in message.Contents)
        {
            if (content is not FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.Object } envelope } ||
                !envelope.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in images.EnumerateArray().Take(MaximumImages))
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                    hash.GetString() is not { Length: 64 } sha || sha.Any(character => !char.IsAsciiHexDigitLower(character)) ||
                    !item.TryGetProperty("size", out var size) || !size.TryGetInt64(out var length) ||
                    length is <= 0 or > MaximumImageBytes ||
                    !item.TryGetProperty("mediaType", out var mime) || mime.ValueKind != JsonValueKind.String ||
                    mime.GetString() is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp"))
                    continue;

                var uri = item.TryGetProperty("uri", out var location) && location.ValueKind == JsonValueKind.String
                    ? location.GetString() : null;
                yield return new AgentObjectDescriptor(sha, length, mime.GetString(), uri);
            }
        }
    }

    internal sealed class MediaCache
    {
        private readonly Dictionary<string, byte[]> _bytes = new(StringComparer.Ordinal);
        private int _remaining = MaximumRequestBytes;

        internal byte[]? Get(string hash) => _bytes.GetValueOrDefault(hash);

        internal void Remember(string hash, byte[] bytes)
        {
            if (bytes.Length <= _remaining && _bytes.TryAdd(hash, bytes)) _remaining -= bytes.Length;
        }
    }

    private static bool ContainsMedia(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            var contents = messages[i].Contents;
            for (var j = 0; j < contents.Count; j++)
                if (contents[j] is DataContent data &&
                    string.Equals(data.MediaType, AgentBlobContent.MediaType, StringComparison.OrdinalIgnoreCase) ||
                    contents[j] is FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.Object } value } &&
                    value.TryGetProperty("images", out _)) return true;
        }
        return false;
    }

    internal static async ValueTask<IReadOnlyList<ChatMessage>> ProjectAsync(
        IReadOnlyList<ChatMessage> messages, IAgentObjectStore? store, bool supportsImages,
        bool supportsDocuments, CancellationToken cancellationToken, MediaCache? cache = null)
    {
        if (!ContainsMedia(messages)) return messages;
        var projected = new ChatMessage[messages.Count];
        var imagesByMessage = new Dictionary<int, List<AIContent>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var remaining = MaximumRequestBytes;
        var images = 0;
        var documents = 0;
        // Prioritize the current turn over history when the shared image budget is scarce.
        for (var position = messages.Count - 1; position >= 0; position--)
        {
            var message = messages[position];
            ChatMessage? copy = null;
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (!AgentBlobContent.TryParse(message.Contents[index], out var blob)) continue;
                if (copy is null)
                {
                    copy = message.Clone();
                    copy.Contents = [.. message.Contents];
                }
                var native = message.Role == ChatRole.User
                    ? await OpenAsync(blob, supportsImages, supportsDocuments).ConfigureAwait(false)
                    : null;
                copy.Contents[index] = native ?? (AIContent)new TextContent($"Attachment: objects://{blob.Sha256}");
            }
            projected[position] = copy ?? message;
            if (message.Role != ChatRole.Tool) continue;

            foreach (var reference in References(message))
            {
                if (await OpenAsync(reference, supportsImages, supportsDocuments).ConfigureAwait(false)
                    is not { } native) continue;
                if (!imagesByMessage.TryGetValue(position, out var attachments))
                    imagesByMessage.Add(position, attachments = []);
                attachments.Add(new TextContent($"Tool image {reference.Name ?? $"objects://{reference.Sha256}"}:"));
                attachments.Add(native);
            }
        }

        if (imagesByMessage.Count == 0) return projected;
        var withAttachments = new List<ChatMessage>(projected.Length + imagesByMessage.Count);
        var batch = new List<AIContent>();
        for (var position = 0; position < projected.Length; position++)
        {
            withAttachments.Add(projected[position]);
            if (imagesByMessage.TryGetValue(position, out var attachments))
                batch.AddRange(attachments);
            // Emit only after an entire tool batch so provider tool-call correlations stay adjacent.
            if (batch.Count == 0 || (position + 1 < projected.Length && projected[position + 1].Role == ChatRole.Tool))
                continue;
            withAttachments.Add(new ChatMessage(ChatRole.User, batch.ToArray()));
            batch.Clear();
        }
        return withAttachments;

        async ValueTask<DataContent?> OpenAsync(
            AgentObjectDescriptor reference,
            bool allowImages,
            bool allowDocuments)
        {
            if (reference.MediaType is not { } mediaType) return null;
            var isImage = mediaType is "image/png" or "image/jpeg" or "image/gif" or "image/webp";
            var isDocument = string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);
            if ((isImage && !allowImages) || (isDocument && !allowDocuments) || (!isImage && !isDocument) ||
                store is null || reference.Size is <= 0 || reference.Size > remaining ||
                (isImage && (images >= MaximumImages || reference.Size > MaximumImageBytes)) ||
                (isDocument && (documents >= MaximumDocuments || reference.Size > MaximumDocumentBytes)) ||
                seen.Contains(reference.Sha256))
                return null;

            try
            {
                remaining -= checked((int)reference.Size);
                var bytes = cache?.Get(reference.Sha256);
                if (bytes is null)
                {
                    await using var stream = store.Open(reference.Sha256);
                    bytes = new byte[checked((int)reference.Size)];
                    await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                    if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
                        return null;
                }
                if (bytes.Length != reference.Size ||
                    (isImage ? DetectImage(bytes) != mediaType : DetectDocument(bytes) is null)) return null;
                cache?.Remember(reference.Sha256, bytes);
                seen.Add(reference.Sha256);
                if (isImage) images++;
                else documents++;
                return new DataContent(bytes, mediaType) { Name = isDocument ? "document.pdf" : null };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The structured reference remains usable for callers with separate access.
                return null;
            }
        }
    }
}
