using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Plugins;

/// <summary>Wire envelope for optional inline tool presentation metadata.</summary>
internal sealed record PluginToolPresentation(
    [property: JsonPropertyName("version")] int Version = 1,
    [property: JsonPropertyName("summary")] string? Summary = null,
    [property: JsonPropertyName("badge")] PluginToolPresentationBadge? Badge = null,
    [property: JsonPropertyName("blocks")] PluginToolPresentationBlock[]? Blocks = null,
    [property: JsonPropertyName("display")] JsonElement? Display = null,
    [property: JsonPropertyName("component")] JsonElement? Component = null,
    [property: JsonPropertyName("pluginId")] string? PluginId = null,
    [property: JsonPropertyName("maxHeightPx")] int? MaxHeightPx = null);

/// <summary>Status badge carried by one tool presentation.</summary>
internal sealed record PluginToolPresentationBadge(
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("tone")] string? Tone = null);

/// <summary>Interactive component reference carried by one tool presentation.</summary>
internal sealed record PluginToolPresentationComponent(
    [property: JsonPropertyName("presenter")] string? Presenter = null,
    [property: JsonPropertyName("props")] JsonElement? Props = null,
    [property: JsonPropertyName("commId")] string? CommId = null);

/// <summary>Closed declarative block shape carried by one tool presentation.</summary>
internal sealed record PluginToolPresentationBlock(
    [property: JsonPropertyName("kind")] string? Kind = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("items")] PluginToolPresentationKeyValue[]? Items = null,
    [property: JsonPropertyName("columns")] string?[]? Columns = null,
    [property: JsonPropertyName("rows")] string?[]?[]? Rows = null,
    [property: JsonPropertyName("truncated")] bool? Truncated = null,
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("unified")] string? Unified = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("language")] string? Language = null);

/// <summary>One key/value entry of a declarative key-value block.</summary>
internal sealed record PluginToolPresentationKeyValue(
    [property: JsonPropertyName("key")] string? Key = null,
    [property: JsonPropertyName("value")] string? Value = null);

/// <summary>Props synthesized for a component presenter declared without a worker provider.</summary>
internal sealed record ToolPresenterComponentProps(
    [property: JsonPropertyName("toolName")] string ToolName,
    [property: JsonPropertyName("arguments")] JsonElement Arguments,
    [property: JsonPropertyName("result")] JsonElement Result);
