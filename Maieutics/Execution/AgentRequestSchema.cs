using System.Text;
using System.Text.Json;

namespace Maieutics.Execution;

internal static class AgentRequestSchema
{
    internal const int MaxValueBytes = 8_192;
    private const int MaximumFields = 16;

    internal static bool IsSupported(JsonElement schema)
    {
        if (!HasKeys(schema, "type", "properties", "required", "title", "description") ||
            !schema.TryGetProperty("type", out var rootType) || !IsString(rootType, "object") ||
            !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object || !HasLabels(schema) ||
            Encoding.UTF8.GetByteCount(schema.GetRawText()) > MaxValueBytes)
            return false;

        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > 64 ||
                !fields.Add(property.Name) || fields.Count > MaximumFields || !IsField(property.Value))
                return false;
        }

        if (!schema.TryGetProperty("required", out var required)) return true;
        return required.ValueKind == JsonValueKind.Array &&
               required.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String &&
                   item.GetString() is { } name && fields.Remove(name));
    }

    internal static bool Accepts(JsonElement schema, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(answer.GetRawText()) > MaxValueBytes)
            return false;

        var properties = schema.GetProperty("properties");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in answer.EnumerateObject())
        {
            if (!seen.Add(property.Name) || !properties.TryGetProperty(property.Name, out var field) ||
                !AcceptsField(field, property.Value))
                return false;
        }

        return !schema.TryGetProperty("required", out var required) ||
               required.EnumerateArray().All(item => item.GetString() is { } name && seen.Contains(name));
    }

    private static bool IsField(JsonElement field)
    {
        if (!HasKeys(field, "type", "title", "description", "enum") || !HasLabels(field) ||
            !field.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not ("string" or "number" or "integer" or "boolean"))
            return false;

        if (!field.TryGetProperty("enum", out var choices)) return true;
        return IsString(type, "string") && choices.ValueKind == JsonValueKind.Array &&
               choices.GetArrayLength() is > 0 and <= 32 &&
               choices.EnumerateArray().All(choice => choice.ValueKind == JsonValueKind.String);
    }

    private static bool AcceptsField(JsonElement field, JsonElement value)
    {
        return field.GetProperty("type").GetString() switch
        {
            "string" => value.ValueKind == JsonValueKind.String &&
                        (!field.TryGetProperty("enum", out var choices) ||
                         choices.EnumerateArray().Any(choice => value.ValueEquals(choice.GetString()))),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" => value.ValueKind == JsonValueKind.Number &&
                        value.TryGetDouble(out var number) && double.IsFinite(number),
            "integer" => value.ValueKind == JsonValueKind.Number &&
                         value.TryGetDecimal(out var integer) && decimal.Truncate(integer) == integer,
            _ => false
        };
    }

    private static bool IsString(JsonElement value, string text) =>
        value.ValueKind == JsonValueKind.String && value.ValueEquals(text);

    private static bool HasLabels(JsonElement value) =>
        HasStringIfPresent(value, "title") && HasStringIfPresent(value, "description");

    private static bool HasStringIfPresent(JsonElement value, string key) =>
        !value.TryGetProperty(key, out var property) || property.ValueKind == JsonValueKind.String;

    private static bool HasKeys(JsonElement value, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => allowed.Contains(property.Name) && seen.Add(property.Name));
    }
}
