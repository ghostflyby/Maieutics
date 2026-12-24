using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend session lifecycle, turns, and turn-queue payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendSessionInfo))]
[JsonSerializable(typeof(FrontendStoredSession[]))]
[JsonSerializable(typeof(FrontendSessionWorkspaceRequest))]
[JsonSerializable(typeof(FrontendSessionArchiveRequest))]
[JsonSerializable(typeof(FrontendSessionPinRequest))]
[JsonSerializable(typeof(FrontendSessionDeleteResponse))]
[JsonSerializable(typeof(FrontendSessionProfileRequest))]
[JsonSerializable(typeof(FrontendSessionProfile))]
[JsonSerializable(typeof(FrontendRenameRequest))]
[JsonSerializable(typeof(FrontendRenameResponse))]
[JsonSerializable(typeof(FrontendTitlePolicyRequest))]
[JsonSerializable(typeof(FrontendInteractionRequest))]
[JsonSerializable(typeof(FrontendInteractionSettings))]
[JsonSerializable(typeof(FrontendForkRequest))]
[JsonSerializable(typeof(FrontendForkResponse))]
[JsonSerializable(typeof(FrontendTurnRequest))]
[JsonSerializable(typeof(FrontendTurnAccepted))]
[JsonSerializable(typeof(FrontendTaskCancelRequest))]
[JsonSerializable(typeof(FrontendQueueSnapshot))]
[JsonSerializable(typeof(FrontendQueueEnqueueRequest))]
[JsonSerializable(typeof(FrontendQueueEnqueueResponse))]
internal sealed partial class FrontendSessionJsonContext : JsonSerializerContext;
