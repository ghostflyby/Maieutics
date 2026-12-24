using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend interactive terminal payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendTerminalList))]
[JsonSerializable(typeof(FrontendTerminalFrame))]
[JsonSerializable(typeof(FrontendTerminalScrollback))]
[JsonSerializable(typeof(FrontendTerminalInputRequest))]
[JsonSerializable(typeof(FrontendTerminalResizeRequest))]
internal sealed partial class FrontendTerminalJsonContext : JsonSerializerContext;
