using System.Text.Json;

namespace Maieutics.Providers.Gemini;

/// <summary>
///     Projects a JSON Schema function declaration onto the OpenAPI subset Gemini accepts.
///     Unsupported keywords are dropped instead of rejected, because the same provider-neutral
///     schema serves every provider and may carry strict-mode annotations only OpenAI understands.
/// </summary>
internal static class GeminiSchema
{
    private static readonly HashSet<string> PassThroughScalars =
        new(StringComparer.Ordinal) { "description", "title", "format" };

    internal static void Write(Utf8JsonWriter writer, JsonElement schema)
    {
        writer.WriteStartObject();
        if (schema.ValueKind == JsonValueKind.Object)
        {
            var hasType = false;
            foreach (var property in schema.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "type" when property.Value.ValueKind == JsonValueKind.String:
                        hasType = true;
                        writer.WriteString("type", property.Value.GetString());
                        break;
                    case "properties" when property.Value.ValueKind == JsonValueKind.Object:
                        writer.WriteStartObject("properties");
                        foreach (var member in property.Value.EnumerateObject())
                        {
                            writer.WritePropertyName(member.Name);
                            Write(writer, member.Value);
                        }

                        writer.WriteEndObject();
                        break;
                    case "items" when property.Value.ValueKind == JsonValueKind.Object:
                        writer.WritePropertyName("items");
                        Write(writer, property.Value);
                        break;
                    case "items" when property.Value.ValueKind == JsonValueKind.Array &&
                                      property.Value.GetArrayLength() > 0:
                        writer.WritePropertyName("items");
                        Write(writer, property.Value[0]);
                        break;
                    case "required" when property.Value.ValueKind == JsonValueKind.Array:
                        writer.WriteStartArray("required");
                        foreach (var item in property.Value.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String)
                                writer.WriteStringValue(item.GetString());
                        writer.WriteEndArray();
                        break;
                    case "enum" when property.Value.ValueKind == JsonValueKind.Array:
                        writer.WritePropertyName("enum");
                        property.Value.WriteTo(writer);
                        break;
                    case "anyOf" or "oneOf" when property.Value.ValueKind == JsonValueKind.Array:
                        writer.WriteStartArray(property.Name);
                        foreach (var item in property.Value.EnumerateArray()) Write(writer, item);
                        writer.WriteEndArray();
                        break;
                    case "nullable" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        writer.WriteBoolean("nullable", property.Value.GetBoolean());
                        break;
                    case "minimum" or "maximum" or "minItems" or "maxItems"
                        when property.Value.ValueKind == JsonValueKind.Number:
                        writer.WritePropertyName(property.Name);
                        property.Value.WriteTo(writer);
                        break;
                    case "default" when property.Value.ValueKind != JsonValueKind.Undefined:
                        writer.WritePropertyName("default");
                        property.Value.WriteTo(writer);
                        break;
                    default:
                        if (PassThroughScalars.Contains(property.Name) &&
                            property.Value.ValueKind == JsonValueKind.String)
                            writer.WriteString(property.Name, property.Value.GetString());
                        break;
                }
            }

            if (!hasType) writer.WriteString("type", "object");
        }
        else
        {
            writer.WriteString("type", "object");
        }

        writer.WriteEndObject();
    }
}
