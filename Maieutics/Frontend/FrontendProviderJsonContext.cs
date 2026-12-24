using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend model profiles, discovery, probes, ChatGPT auth, and providers.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendModelProfile[]))]
[JsonSerializable(typeof(FrontendModelDiscoveryResponse[]))]
[JsonSerializable(typeof(FrontendEndpointProbeRequest))]
[JsonSerializable(typeof(FrontendEndpointProbe))]
[JsonSerializable(typeof(FrontendEndpointProbe[]))]
[JsonSerializable(typeof(FrontendChatGptAccountsResponse))]
[JsonSerializable(typeof(FrontendChatGptLoginRequest))]
[JsonSerializable(typeof(FrontendChatGptLoginStartResponse))]
[JsonSerializable(typeof(FrontendChatGptLoginFlowStatus))]
[JsonSerializable(typeof(FrontendChatGptManualCallbackRequest))]
[JsonSerializable(typeof(FrontendProviderConfigResponse))]
[JsonSerializable(typeof(FrontendProviderSourceUpsertRequest))]
[JsonSerializable(typeof(FrontendProviderProfileUpsertRequest))]
[JsonSerializable(typeof(FrontendProviderProfileBatchRequest))]
[JsonSerializable(typeof(FrontendDefaultProfileRequest))]
internal sealed partial class FrontendProviderJsonContext : JsonSerializerContext;
