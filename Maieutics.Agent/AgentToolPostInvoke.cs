using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Maieutics.Agent;

internal enum AgentToolPostInvokeTransformAction
{
    Keep,
    Replace
}

internal sealed record AgentToolPostInvokeTransformRequest(
    AgentSessionId SessionId,
    AgentRunId RunId,
    AgentToolCallId CallId,
    string ProviderCallId,
    string Tool,
    JsonElement Arguments,
    string Status,
    JsonElement Envelope);

internal sealed record AgentToolPostInvokeTransformDecision(
    AgentToolPostInvokeTransformAction Action,
    JsonElement? Result = null,
    string? Note = null)
{
    internal static AgentToolPostInvokeTransformDecision Keep { get; } =
        new(AgentToolPostInvokeTransformAction.Keep);

    internal static AgentToolPostInvokeTransformDecision Replace(JsonElement result, string? note = null) =>
        new(AgentToolPostInvokeTransformAction.Replace, result.Clone(), note);
}

/// <summary>A null decision keeps the current tool result.</summary>
internal delegate Task<AgentToolPostInvokeTransformDecision?> AgentToolPostInvokeTransformHook(
    AgentToolPostInvokeTransformRequest request,
    CancellationToken cancellationToken);

internal static class AgentToolPostInvokeValidation
{
    private static readonly Regex EmbeddedReferencePattern = new(
        @"(?i)(?:object|objects)://[^\s""'<>]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool IsValidReplacement(JsonElement original, JsonElement replacement, out string reason)
    {
        reason = string.Empty;
        if (replacement.ValueKind != JsonValueKind.Object)
        {
            reason = "the replacement must be a JSON object envelope";
            return false;
        }

        var originalStatus = StatusOf(original);
        var replacementStatus = StatusOf(replacement);
        if (replacementStatus is not ("ok" or "error" or "cancelled"))
        {
            reason = "the replacement must carry a valid status";
            return false;
        }

        if (!string.Equals(originalStatus, "ok", StringComparison.Ordinal) && replacementStatus == "ok")
        {
            reason = "a non-success tool envelope cannot become a success envelope";
            return false;
        }

        var originalReferences = new HashSet<string>(StringComparer.Ordinal);
        var replacementReferences = new HashSet<string>(StringComparer.Ordinal);
        CollectObjectReferences(original, originalReferences);
        CollectObjectReferences(replacement, replacementReferences);
        if (!replacementReferences.IsSubsetOf(originalReferences))
        {
            reason = "the replacement cannot introduce object references";
            return false;
        }

        if (!replacement.TryGetProperty("images", out var replacementImages) ||
            replacementImages.ValueKind == JsonValueKind.Null)
            return true;
        if (replacementImages.ValueKind != JsonValueKind.Array)
        {
            reason = "the replacement images field must be an array";
            return false;
        }

        var originalImages = new Dictionary<string, (long Size, string? MediaType, string? Uri)>(StringComparer.Ordinal);
        if (original.TryGetProperty("images", out var originalImagesElement) &&
            originalImagesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in originalImagesElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("sha256", out var hash) && hash.ValueKind == JsonValueKind.String &&
                    hash.GetString() is { } sha &&
                    item.TryGetProperty("size", out var size) && size.TryGetInt64(out var length))
                    originalImages[sha] = (length, StringProperty(item, "mediaType"), StringProperty(item, "uri"));
        }

        foreach (var item in replacementImages.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                hash.GetString() is not { } sha ||
                !originalImages.TryGetValue(sha, out var identity) ||
                !item.TryGetProperty("size", out var size) || !size.TryGetInt64(out var length) ||
                length != identity.Size ||
                !string.Equals(StringProperty(item, "mediaType"), identity.MediaType, StringComparison.Ordinal) ||
                !string.Equals(StringProperty(item, "uri"), identity.Uri, StringComparison.Ordinal))
            {
                reason = "the replacement cannot fabricate or alter media references";
                return false;
            }
        }

        return true;
    }

    internal static string? StatusOf(JsonElement envelope) =>
        envelope.ValueKind == JsonValueKind.Object &&
        envelope.TryGetProperty("status", out var status) &&
        status.ValueKind == JsonValueKind.String
            ? status.GetString()
            : null;

    internal static JsonElement WithheldEnvelope(JsonElement original)
    {
        const string message = "Tool output withheld because a required redaction hook failed or timed out.";
        var builder = new JsonObject
        {
            ["status"] = StatusOf(original) is { } status ? status : "error"
        };
        if (string.Equals(StatusOf(original), "ok", StringComparison.Ordinal))
        {
            builder["value"] = message;
        }
        else
        {
            builder["code"] = "tool_output_withheld";
            builder["message"] = message;
        }

        using var document = JsonDocument.Parse(builder.ToJsonString());
        return document.RootElement.Clone();
    }

    private static string? StringProperty(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static void CollectObjectReferences(JsonElement element, HashSet<string> references)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("object", out var objectValue) &&
                    objectValue.ValueKind == JsonValueKind.Object &&
                    objectValue.TryGetProperty("sha256", out var shaValue) &&
                    shaValue.ValueKind == JsonValueKind.String &&
                    shaValue.GetString() is { Length: 64 } sha &&
                    sha.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                    references.Add("object:" + sha);
                foreach (var property in element.EnumerateObject())
                    CollectObjectReferences(property.Value, references);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectObjectReferences(item, references);
                break;
            case JsonValueKind.String:
                var value = element.GetString();
                if (value is not null)
                    foreach (Match match in EmbeddedReferencePattern.Matches(value))
                        references.Add("string:" + match.Value);
                break;
        }
    }
}
