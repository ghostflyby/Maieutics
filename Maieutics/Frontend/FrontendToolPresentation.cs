using System.Text;
using System.Text.Json;
using Maieutics.Plugins;

namespace Maieutics.Frontend;

/// <summary>Validates and bounds inline tool presentation snapshots at the frontend boundary.</summary>
internal static class FrontendToolPresentation
{
    internal const int MaximumBytes = 131_072;
    internal const int MaximumSummaryCharacters = 200;
    internal const int MaximumBlocks = 32;

    internal static FrontendViewToolPresentation? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes) return null;
        FrontendToolPresentationInput? input;
        try
        {
            input = value.Deserialize(FrontendViewJsonContext.Default.FrontendToolPresentationInput);
        }
        catch (JsonException)
        {
            return null;
        }
        if (input is null) return null;
        JsonElement? blocks = input.Blocks is { } parsedBlocks
            ? PluginToolProtocol.SerializeBlocks(parsedBlocks)
            : null;
        var component = MapComponent(PluginToolProtocol.NormalizeComponent(input.Component));
        return Normalize(new FrontendViewToolPresentation(
            input.Version ?? 0, input.Summary, input.Badge, blocks,
            input.DisplayBundle ?? input.Display, component, input.PluginId, input.MaxHeightPx));
    }

    internal static FrontendViewToolPresentation? Normalize(FrontendViewToolPresentation? presentation)
    {
        if (presentation is null || presentation.Version != 1) return null;
        if (JsonSerializer.SerializeToUtf8Bytes(
                presentation, FrontendViewJsonContext.Default.FrontendViewToolPresentation).Length > MaximumBytes)
            return null;
        var summary = presentation.Summary;
        if (summary is not null && summary.Length > MaximumSummaryCharacters)
            summary = summary[..(MaximumSummaryCharacters - 1)] + "…";
        var badge = presentation.Badge;
        if (badge is not null &&
            (string.IsNullOrEmpty(badge.Label) || badge.Label.Length > 64 ||
             badge.Tone is not ("neutral" or "info" or "success" or "warning" or "error")))
            badge = null;
        JsonElement? blocks = null;
        if (presentation.Blocks is { } encodedBlocks &&
            PluginToolProtocol.TryParseBlocks(encodedBlocks, out var parsedBlocks) &&
            parsedBlocks is not null && parsedBlocks.Length <= MaximumBlocks)
        {
            var valid = parsedBlocks.Where(PluginToolProtocol.IsValidBlock).ToArray();
            blocks = PluginToolProtocol.SerializeBlocks(valid);
        }
        JsonElement? display = null;
        if (presentation.DisplayBundle is { ValueKind: JsonValueKind.Object } bundle)
        {
            Dictionary<string, JsonElement>? decoded;
            try
            {
                decoded = bundle.Deserialize(FrontendViewJsonContext.Default.DictionaryStringJsonElement);
            }
            catch (JsonException)
            {
                decoded = null;
            }
            if (decoded is not null)
            {
                var sanitized = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (mime, content) in decoded)
                {
                    if (content.ValueKind == JsonValueKind.String &&
                        mime is "image/svg+xml" or "text/html")
                    {
                        sanitized[mime] = JsonSerializer.SerializeToElement(
                            FrontendHtmlSanitizer.Sanitize(content.GetString() ?? string.Empty),
                            FrontendViewJsonContext.Default.String);
                    }
                    else if (content.ValueKind == JsonValueKind.String &&
                             mime is "text/markdown" or "text/plain")
                        sanitized[mime] = content.Clone();
                    else if (content.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                        sanitized[mime] = content.Clone();
                }
                display = JsonSerializer.SerializeToElement(
                    sanitized, FrontendViewJsonContext.Default.DictionaryStringJsonElement);
            }
            else
            {
                display = null;
            }
        }
        var component = presentation.Component;
        if (component is not null)
        {
            if (string.IsNullOrWhiteSpace(component.Presenter) || component.Presenter.Length > 64 ||
                component.Props.ValueKind != JsonValueKind.Object ||
                component.CommId is { Length: 0 or > 128 })
                component = null;
        }
        var maxHeight = presentation.MaxHeightPx;
        if (maxHeight is not null) maxHeight = Math.Clamp(maxHeight.Value, 80, 2400);
        var normalized = new FrontendViewToolPresentation(
            1, summary, badge, blocks, display, component, presentation.PluginId, maxHeight);
        return JsonSerializer.SerializeToUtf8Bytes(
            normalized, FrontendViewJsonContext.Default.FrontendViewToolPresentation).Length <= MaximumBytes
            ? normalized
            : null;
    }

    private static FrontendViewComponentRef? MapComponent(PluginToolPresentationComponent? component)
    {
        if (component is not { Presenter: { } presenter, Props: { } props }) return null;
        return new FrontendViewComponentRef(presenter, props.Clone(), component.CommId);
    }
}
