using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend plugins, UI views, fragments, and form payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendPluginDeclaration))]
[JsonSerializable(typeof(FrontendPluginApprovalRequest))]
[JsonSerializable(typeof(FrontendPluginEnabledRequest))]
[JsonSerializable(typeof(FrontendPluginSettingsUpdate))]
[JsonSerializable(typeof(FrontendPluginSettingsResponse))]
[JsonSerializable(typeof(FrontendPluginStatus))]
[JsonSerializable(typeof(FrontendPluginStatus[]))]
[JsonSerializable(typeof(FrontendPluginViewRequest))]
[JsonSerializable(typeof(FrontendPluginViewResponse))]
[JsonSerializable(typeof(FrontendPluginFragmentRenderRequest))]
[JsonSerializable(typeof(FrontendPluginsResponse))]
[JsonSerializable(typeof(FrontendPluginPageLeaseActiveEvent))]
[JsonSerializable(typeof(FrontendPluginPageLeaseRevokedEvent))]
[JsonSerializable(typeof(FrontendPluginFormPublished))]
[JsonSerializable(typeof(FrontendUiFormState))]
[JsonSerializable(typeof(FrontendUiFormAnnouncement))]
[JsonSerializable(typeof(FrontendUiUplinkPayload))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class FrontendPluginJsonContext : JsonSerializerContext;
