using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for core frontend discovery, capabilities, commands, and catalogs.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendCapabilities))]
[JsonSerializable(typeof(FrontendDiscoveryFile))]
[JsonSerializable(typeof(FrontendError))]
[JsonSerializable(typeof(FrontendCommandRequest))]
[JsonSerializable(typeof(FrontendCommandResponse))]
[JsonSerializable(typeof(FrontendCompleteRequest))]
[JsonSerializable(typeof(FrontendCompleteResponse))]
[JsonSerializable(typeof(FrontendStatusResponse))]
[JsonSerializable(typeof(FrontendSkillList))]
[JsonSerializable(typeof(FrontendPromptList))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
internal sealed partial class FrontendCoreJsonContext : JsonSerializerContext;
