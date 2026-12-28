using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
        try
        {
            var source = value;
            if (!value.TryGetProperty("displayBundle", out _) &&
                value.TryGetProperty("display", out var display))
            {
                var node = JsonNode.Parse(value.GetRawText())!.AsObject();
                node.Remove("display");
                node["displayBundle"] = JsonNode.Parse(display.GetRawText());
                using var mapped = JsonDocument.Parse(node.ToJsonString());
                source = mapped.RootElement.Clone();
            }
            var parsed = JsonSerializer.Deserialize(
                source, FrontendViewJsonContext.Default.FrontendViewToolPresentation);
            return parsed is null ? null : Normalize(parsed);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static FrontendViewToolPresentation? Normalize(FrontendViewToolPresentation? presentation)
    {
        if (presentation is null || presentation.Version != 1) return null;
        if (JsonSerializer.SerializeToUtf8Bytes(
                presentation, FrontendViewJsonContext.Default.FrontendViewToolPresentation).Length > MaximumBytes)
            return null;
        var summary = presentation.Summary;
        if (summary is not null)
        {
            if (summary.Length > MaximumSummaryCharacters)
                summary = summary[..(MaximumSummaryCharacters - 1)] + "…";
        }
        var badge = presentation.Badge;
        if (badge is not null &&
            (string.IsNullOrEmpty(badge.Label) || badge.Label.Length > 64 ||
             badge.Tone is not ("neutral" or "info" or "success" or "warning" or "error")))
            badge = null;
        JsonElement? blocks = null;
        if (presentation.Blocks is { ValueKind: JsonValueKind.Array } blockArray &&
            blockArray.GetArrayLength() <= MaximumBlocks)
        {
            var copy = new JsonArray();
            foreach (var block in blockArray.EnumerateArray())
            {
                if (!IsValidBlock(block)) continue;
                copy.Add(JsonNode.Parse(block.GetRawText()));
            }
            using var document = JsonDocument.Parse(copy.ToJsonString());
            blocks = document.RootElement.Clone();
        }
        JsonElement? display = null;
        if (presentation.DisplayBundle is { ValueKind: JsonValueKind.Object } bundle)
            display = bundle.Clone();
        var component = presentation.Component;
        if (component is not null &&
            (string.IsNullOrWhiteSpace(component.Presenter) || component.Presenter.Length > 64 ||
             component.Props.ValueKind != JsonValueKind.Object ||
             component.CommId is { Length: 0 or > 128 }))
            component = null;
        var maxHeight = presentation.MaxHeightPx;
        if (maxHeight is not null) maxHeight = Math.Clamp(maxHeight.Value, 80, 2400);
        var normalized = new FrontendViewToolPresentation(
            1, summary, badge, blocks, display, component, presentation.PluginId, maxHeight);
        return JsonSerializer.SerializeToUtf8Bytes(
            normalized, FrontendViewJsonContext.Default.FrontendViewToolPresentation).Length <= MaximumBytes
            ? normalized
            : null;
    }

    internal static bool IsValidBlock(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
            return false;
        switch (kind.GetString())
        {
            case "markdown":
                return block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String;
            case "keyValue":
                return block.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array &&
                    items.GetArrayLength() <= 256 &&
                    items.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String &&
                        item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String);
            case "table":
                return block.TryGetProperty("columns", out var columns) &&
                    columns.ValueKind == JsonValueKind.Array && columns.GetArrayLength() <= 64 &&
                    columns.EnumerateArray().All(column => column.ValueKind == JsonValueKind.String) &&
                    block.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array &&
                    rows.GetArrayLength() <= 1000 &&
                    rows.EnumerateArray().All(row => row.ValueKind == JsonValueKind.Array &&
                        row.EnumerateArray().All(cell => cell.ValueKind == JsonValueKind.String));
            case "diff":
                return block.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
                    block.TryGetProperty("unified", out var unified) && unified.ValueKind == JsonValueKind.String;
            case "code":
                return block.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                    (!block.TryGetProperty("language", out var language) ||
                     language.ValueKind is JsonValueKind.String or JsonValueKind.Null);
            default:
                return false;
        }
    }
}
