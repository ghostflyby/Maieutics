using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Plugins;

/// <summary>Metadata header of one binary Actor call or result frame.</summary>
internal sealed record ActorWireHeader(
    int Version,
    string? Type = null,
    string? CorrelationId = null,
    string? PluginId = null,
    string? ExportName = null,
    string? Specifier = null,
    string? Actor = null,
    string? Method = null,
    string? CallId = null,
    int? ArgumentCount = null,
    string? Kind = null,
    string? RelayId = null,
    string? Code = null,
    string? Message = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ActorWireHeader))]
internal sealed partial class ActorWireJsonContext : JsonSerializerContext;

/// <summary>Frames one JSON metadata header followed by native binary Actor value bytes.</summary>
internal static class ActorWireProtocol
{
    internal const string CallContentType = "application/vnd.maieutics.actor-call-v1";
    internal const string ResultContentType = "application/vnd.maieutics.actor-result-v1";
    internal const string CallType = "actor.call";
    internal const string ResultType = "actor.result";
    internal const string InvokeType = "host.actorInvoke";
    internal const string InvokeResultType = "host.actorResult";
    internal const string RelayOpenType = "host.actorRelayOpen";
    internal const string RelayFrameType = "host.actorRelayFrame";
    internal const string RelayCloseType = "host.actorRelayClose";
    internal const int Version = 1;
    internal const int MaximumFrameBytes = 2 * 1024 * 1024;
    internal const int MaximumValueGraphBytes = 1024 * 1024;
    internal const int MaximumRelayFrameBytes = 512 * 1024;
    private const int MaximumHeaderBytes = 64 * 1024;

    internal static byte[] Encode(ActorWireHeader header, ReadOnlySpan<byte> payload = default)
    {
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(
            header,
            ActorWireJsonContext.Default.ActorWireHeader);
        if (headerBytes.Length == 0 || headerBytes.Length > MaximumHeaderBytes)
            throw new InvalidOperationException("The Actor wire header has an invalid size.");
        var total = 4 + headerBytes.Length + payload.Length;
        if (total > MaximumFrameBytes)
            throw new InvalidOperationException("The Actor wire frame is too large.");
        var frame = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), checked((uint)headerBytes.Length));
        headerBytes.CopyTo(frame.AsSpan(4));
        payload.CopyTo(frame.AsSpan(4 + headerBytes.Length));
        return frame;
    }

    internal static bool TryDecode(
        byte[] bytes,
        out ActorWireHeader? header,
        out byte[] payload)
    {
        var valid = TryDecodeView(bytes, out header, out var view);
        payload = view.ToArray();
        return valid;
    }

    internal static bool TryDecodeView(
        byte[] bytes,
        out ActorWireHeader? header,
        out ReadOnlyMemory<byte> payload)
    {
        header = null;
        payload = default;
        if (bytes.Length < 4 || bytes.Length > MaximumFrameBytes) return false;
        var headerLength = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (headerLength == 0 || headerLength > MaximumHeaderBytes ||
            headerLength > bytes.Length - 4)
            return false;
        try
        {
            header = JsonSerializer.Deserialize(
                bytes.AsSpan(4, (int)headerLength),
                ActorWireJsonContext.Default.ActorWireHeader);
        }
        catch (JsonException)
        {
            return false;
        }
        if (header is null || header.Version != Version) return false;
        payload = bytes.AsMemory(4 + (int)headerLength);
        return true;
    }
}
