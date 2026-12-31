using System.Buffers;
using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Persistence;

/// <summary>
///     The model-visible read path for stored objects: <c>object_fetch</c> returns a stored
///     JSON object as the structured tool result, so an oversized tool output can still be
///     consulted after its truncated preview entered the transcript. Enormous objects flow back
///     through the regular envelope path, which re-truncates to the same content address.
/// </summary>
internal sealed class AgentObjectFunctions(IAgentObjectStore store)
{
    public IReadOnlyList<AIFunction> Functions { get; } = [CreateFetchFunction(store)];

    private static AIFunction CreateFetchFunction(IAgentObjectStore store)
    {
        return AIFunctionFactory.Create(
            async (string sha256, CancellationToken cancellationToken) =>
                await FetchAsync(store, sha256, cancellationToken).ConfigureAwait(false),
            new AIFunctionFactoryOptions
            {
                Name = "object_fetch",
                Description =
                    "Returns a stored JSON object as structured data. Use this to read the full " +
                    "content of a tool result that was truncated (see its object.sha256 reference).",
                AdditionalProperties = BuiltInToolClassifications.Properties(
                    BuiltInToolClassifications.ReadOnly)
            });
    }

    internal static async Task<JsonElement?> FetchAsync(
        IAgentObjectStore store,
        string sha256,
        CancellationToken cancellationToken)
    {
        static AgentToolException TooLarge() => new("object_too_large", "JSON objects cannot exceed 16 MiB.");
        ObjectStore.ValidateId(sha256);
        const int maximumBytes = 16 * 1024 * 1024;
        ReadOnlyMemory<byte> bytes;
        try
        {
            await using var stream = store.Open(sha256);
            if (stream.CanSeek)
            {
                var size = stream.Length;
                if (size > maximumBytes) throw TooLarge();
                var buffer = new byte[checked((int)size + 1)];
                var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken)
                    .ConfigureAwait(false);
                if (read > size) throw TooLarge();
                bytes = buffer.AsMemory(0, read);
            }
            else
            {
                bytes = await ReadBoundedAsync(stream, maximumBytes, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileNotFoundException exception)
        {
            throw new AgentToolException("object_not_found", exception.Message);
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new AgentToolException(
                "object_not_json",
                $"Object '{sha256}' is not valid JSON text and cannot be returned as a tool result.");
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maximumBytes)
                    throw new AgentToolException("object_too_large", "JSON objects cannot exceed 16 MiB.");
                output.Write(chunk, 0, read);
            }

            return output.TryGetBuffer(out var segment)
                ? segment.AsMemory()
                : output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }
}
