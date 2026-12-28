using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend event frames, interactive inputs, IDE replies, and uploads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendEventFrame))]
[JsonSerializable(typeof(FrontendViewToolPresentation))]
[JsonSerializable(typeof(FrontendViewBadge))]
[JsonSerializable(typeof(FrontendViewComponentRef))]
[JsonSerializable(typeof(FrontendInputRequest))]
[JsonSerializable(typeof(FrontendInputAnswer))]
[JsonSerializable(typeof(FrontendIdeAnswer))]
[JsonSerializable(typeof(FrontendCommHello))]
[JsonSerializable(typeof(FrontendObjectUploaded))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, JsonElement>))]
internal sealed partial class FrontendEventJsonContext : JsonSerializerContext;
