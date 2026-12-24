using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend workspace, management, permissions, checkpoints, and git payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendManagementSnapshot))]
[JsonSerializable(typeof(FrontendWorkspaceInfo))]
[JsonSerializable(typeof(FrontendWorkspaceList))]
[JsonSerializable(typeof(FrontendWorkspaceCreateRequest))]
[JsonSerializable(typeof(FrontendWorkspaceProjectMountRequest))]
[JsonSerializable(typeof(FrontendWorkspaceProjectUnmountRequest))]
[JsonSerializable(typeof(FrontendProjectMountRequest))]
[JsonSerializable(typeof(FrontendPermissionReport))]
[JsonSerializable(typeof(FrontendPermissionUpdateRequest))]
[JsonSerializable(typeof(FrontendApprovalList))]
[JsonSerializable(typeof(FrontendSandboxStatus))]
[JsonSerializable(typeof(FrontendFileChange))]
[JsonSerializable(typeof(FrontendFileChange[]))]
[JsonSerializable(typeof(FrontendFileReview))]
[JsonSerializable(typeof(FrontendFileRevertRequest))]
[JsonSerializable(typeof(FrontendCheckpointSummary[]))]
[JsonSerializable(typeof(FrontendCheckpointReview))]
[JsonSerializable(typeof(FrontendCheckpointRestoreRequest))]
[JsonSerializable(typeof(FrontendCheckpointRestoreResponse))]
[JsonSerializable(typeof(FrontendGitStatus))]
internal sealed partial class FrontendWorkspaceJsonContext : JsonSerializerContext;
