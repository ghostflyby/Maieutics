using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Plugins;

namespace Maieutics.Frontend;

/// <summary>Source-generated JSON metadata for frontend conversation view frames and offline rendering payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendViewPage))]
[JsonSerializable(typeof(FrontendViewContent))]
[JsonSerializable(typeof(FrontendViewFrame))]
[JsonSerializable(typeof(FrontendViewTool))]
[JsonSerializable(typeof(FrontendViewToolPresentation))]
[JsonSerializable(typeof(FrontendToolPresentationInput))]
[JsonSerializable(typeof(PluginToolPresentationBlock))]
[JsonSerializable(typeof(PluginToolPresentationKeyValue))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(FrontendViewBadge))]
[JsonSerializable(typeof(FrontendViewComponentRef))]
[JsonSerializable(typeof(FrontendContinuationPresentation))]
[JsonSerializable(typeof(FrontendRenderMarkdown))]
[JsonSerializable(typeof(FrontendArtifactPlaceholder))]
[JsonSerializable(typeof(FrontendArtifactPlaceholder[]))]
[JsonSerializable(typeof(FrontendRenderedMarkdown))]
[JsonSerializable(typeof(FrontendRenderStyles))]
[JsonSerializable(typeof(FrontendRendererReady))]
[JsonSerializable(typeof(FrontendRenderFailure))]
[JsonSerializable(typeof(FrontendMarkdownProjectionRequest))]
[JsonSerializable(typeof(FrontendMarkdownProjectionResponse))]
internal sealed partial class FrontendViewJsonContext : JsonSerializerContext;
