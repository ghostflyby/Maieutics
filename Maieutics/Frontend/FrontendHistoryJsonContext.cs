using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend committed history, transcripts, search, and memory payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendCommittedInput))]
[JsonSerializable(typeof(FrontendTranscript))]
[JsonSerializable(typeof(FrontendTranscriptTurn))]
[JsonSerializable(typeof(FrontendHistoryCursor))]
[JsonSerializable(typeof(FrontendHistoryPage))]
[JsonSerializable(typeof(FrontendHistorySearchPage))]
[JsonSerializable(typeof(FrontendHistoryLocation))]
[JsonSerializable(typeof(FrontendMemoryList))]
[JsonSerializable(typeof(FrontendMemoryWriteRequest))]
[JsonSerializable(typeof(FrontendMemoryWriteResponse))]
[JsonSerializable(typeof(FrontendMemoryDeleteResponse))]
internal sealed partial class FrontendHistoryJsonContext : JsonSerializerContext;
