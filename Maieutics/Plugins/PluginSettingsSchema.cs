using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maieutics.Plugins;

/// <summary>A bounded JSON Schema subset describing a plugin's settings object.</summary>
internal sealed record PluginSettingsSchemaNode(
    string Type,
    IReadOnlyList<string>? Enum = null,
    double? Minimum = null,
    double? Maximum = null,
    int? MaxLength = null,
    string? Description = null,
    string? Title = null,
    bool WriteOnly = false,
    JsonElement? Default = null,
    IReadOnlyDictionary<string, PluginSettingsSchemaNode>? Properties = null,
    IReadOnlyList<string>? Required = null,
    PluginSettingsSchemaNode? Items = null,
    bool AdditionalProperties = true);

/// <summary>Parses, validates, and resolves declarative plugin settings.</summary>
internal sealed class PluginSettingsSchema
{
    internal const int MaximumBytes = 32 * 1024;
    internal const int MaximumProperties = 64;
    private const int MaximumDepth = 16;

    private static readonly HashSet<string> AllowedNodeKeywords = new(StringComparer.Ordinal)
    {
        "type", "properties", "additionalProperties", "items", "default", "enum", "minimum",
        "maximum", "maxLength", "description", "title", "writeOnly", "required"
    };

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "object", "array", "string", "number", "integer", "boolean", "null"
    };

    private PluginSettingsSchema(PluginSettingsSchemaNode root, JsonElement source)
    {
        Root = root;
        Source = source;
    }

    internal PluginSettingsSchemaNode Root { get; }

    internal JsonElement Source { get; }

    internal static PluginSettingsSchema Parse(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            throw new JsonException("settingsSchema must be a JSON object.");
        if (Encoding.UTF8.GetByteCount(schema.GetRawText()) > MaximumBytes)
            throw new JsonException($"settingsSchema exceeds {MaximumBytes} bytes.");
        var properties = 0;
        var node = ParseNode(schema, depth: 0, ref properties, isRoot: true);
        return new PluginSettingsSchema(node, schema.Clone());
    }

    // Depth is passed by value so each recursive branch carries its own nesting level.
    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private static PluginSettingsSchemaNode ParseNode(JsonElement element, int depth, ref int properties,
        bool isRoot = false)
    {
        if (depth > MaximumDepth)
            throw new JsonException("settingsSchema exceeds the maximum nesting depth.");
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("settingsSchema nodes must be JSON objects.");

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == "$ref")
                throw new JsonException("settingsSchema does not support $ref.");
            if (!AllowedNodeKeywords.Contains(property.Name))
                throw new JsonException($"settingsSchema contains the unsupported keyword '{property.Name}'.");
        }

        if (!element.TryGetProperty("type", out var typeValue) ||
            typeValue.ValueKind != JsonValueKind.String ||
            typeValue.GetString() is not { } type || !AllowedTypes.Contains(type))
            throw new JsonException("settingsSchema nodes must declare a supported 'type'.");
        if (isRoot && type != "object")
            throw new JsonException("settingsSchema root must be an object schema.");

        IReadOnlyList<string>? enumValues = null;
        if (element.TryGetProperty("enum", out var enumElement))
        {
            if (enumElement.ValueKind != JsonValueKind.Array || enumElement.GetArrayLength() is 0 or > 128)
                throw new JsonException("settingsSchema 'enum' must be a non-empty bounded array.");
            var values = new List<string>();
            foreach (var item in enumElement.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    throw new JsonException("settingsSchema 'enum' supports primitive values only.");
                values.Add(item.GetRawText());
            }

            if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                throw new JsonException("settingsSchema 'enum' values must be unique.");
            enumValues = values;
        }

        double? minimum = null;
        double? maximum = null;
        if (element.TryGetProperty("minimum", out var minimumElement))
        {
            if (!TryNumber(minimumElement, out var parsedMinimum))
                throw new JsonException("settingsSchema 'minimum' must be a number.");
            minimum = parsedMinimum;
        }

        if (element.TryGetProperty("maximum", out var maximumElement))
        {
            if (!TryNumber(maximumElement, out var parsedMaximum))
                throw new JsonException("settingsSchema 'maximum' must be a number.");
            maximum = parsedMaximum;
        }

        if (minimum is { } lower && maximum is { } upper && lower > upper)
            throw new JsonException("settingsSchema 'minimum' cannot exceed 'maximum'.");

        int? maxLength = null;
        if (element.TryGetProperty("maxLength", out var maxLengthElement))
        {
            if (maxLengthElement.ValueKind != JsonValueKind.Number ||
                !maxLengthElement.TryGetInt32(out var parsedLength) || parsedLength < 0)
                throw new JsonException("settingsSchema 'maxLength' must be a non-negative integer.");
            maxLength = parsedLength;
        }

        string? description = null;
        if (element.TryGetProperty("description", out var descriptionElement))
        {
            if (descriptionElement.ValueKind != JsonValueKind.String || descriptionElement.GetString()?.Length > 1024)
                throw new JsonException("settingsSchema 'description' must be a bounded string.");
            description = descriptionElement.GetString();
        }

        string? title = null;
        if (element.TryGetProperty("title", out var titleElement))
        {
            if (titleElement.ValueKind != JsonValueKind.String || titleElement.GetString()?.Length > 256)
                throw new JsonException("settingsSchema 'title' must be a bounded string.");
            title = titleElement.GetString();
        }

        var writeOnly = false;
        if (element.TryGetProperty("writeOnly", out var writeOnlyElement))
        {
            if (writeOnlyElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("settingsSchema 'writeOnly' must be a boolean.");
            writeOnly = writeOnlyElement.GetBoolean();
            if (isRoot && writeOnly)
                throw new JsonException("settingsSchema root cannot be writeOnly.");
        }

        var additionalProperties = true;
        if (element.TryGetProperty("additionalProperties", out var additionalElement))
        {
            if (additionalElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("settingsSchema 'additionalProperties' must be a boolean.");
            additionalProperties = additionalElement.GetBoolean();
        }

        IReadOnlyDictionary<string, PluginSettingsSchemaNode>? childProperties = null;
        IReadOnlyList<string>? required = null;
        if (element.TryGetProperty("properties", out var propertiesElement))
        {
            if (type != "object" || propertiesElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("settingsSchema 'properties' must be an object on object nodes.");
            var parsedProperties = new Dictionary<string, PluginSettingsSchemaNode>(StringComparer.Ordinal);
            foreach (var property in propertiesElement.EnumerateObject())
            {
                if (property.Name.Length is 0 or > 128)
                    throw new JsonException("settingsSchema property names must be 1-128 characters.");
                properties++;
                if (properties > MaximumProperties)
                    throw new JsonException($"settingsSchema exceeds {MaximumProperties} properties.");
                parsedProperties.Add(property.Name,
                    ParseNode(property.Value, depth + 1, ref properties));
            }

            if (element.TryGetProperty("required", out var requiredElement))
            {
                if (requiredElement.ValueKind != JsonValueKind.Array)
                    throw new JsonException("settingsSchema 'required' must be an array.");
                var names = new List<string>();
                foreach (var item in requiredElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name ||
                        !parsedProperties.ContainsKey(name) || names.Contains(name))
                        throw new JsonException("settingsSchema 'required' must name unique declared properties.");
                    names.Add(name);
                }

                required = names;
            }

            childProperties = parsedProperties;
        }

        PluginSettingsSchemaNode? items = null;
        if (element.TryGetProperty("items", out var itemsElement))
        {
            if (type != "array")
                throw new JsonException("settingsSchema 'items' is valid only on array nodes.");
            items = ParseNode(itemsElement, depth + 1, ref properties);
        }

        var node = new PluginSettingsSchemaNode(type, enumValues, minimum, maximum, maxLength, description, title,
            writeOnly, null, childProperties, required, items, additionalProperties);

        if (element.TryGetProperty("default", out var defaultElement))
        {
            if (!TryResolveValue(node, defaultElement, out var normalized, out var error))
                throw new JsonException($"settingsSchema default is invalid: {error}");
            node = node with { Default = normalized };
        }

        return node;
    }

    private static bool TryNumber(JsonElement element, out double value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number ||
            !element.TryGetDouble(out value) || !double.IsFinite(value)) return false;
        return true;
    }

    internal JsonElement Resolve(JsonElement? baseSettings, JsonElement? legacySettings,
        ICollection<string> diagnostics)
    {
        var merged = new JsonObject();
        CopyObject(baseSettings, merged, "Plugins.Settings", diagnostics, replace: true);
        CopyObject(legacySettings, merged, "Prompts.Contributors.Options", diagnostics, replace: true);
        return ValidateObject(ToElement(merged), "settings", diagnostics);
    }

    private static void CopyObject(JsonElement? source, JsonObject target, string label,
        ICollection<string> diagnostics, bool replace)
    {
        if (source is not { } element || element.ValueKind == JsonValueKind.Null) return;
        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add($"{label} must be a JSON object; ignoring it.");
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!replace && target.ContainsKey(property.Name)) continue;
            target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
    }

    internal JsonElement Validate(JsonElement? candidate, ICollection<string> diagnostics)
    {
        var root = candidate is { ValueKind: JsonValueKind.Object } ? candidate.Value : default;
        if (candidate is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Object })
            diagnostics.Add("Plugin settings must be a JSON object; using schema defaults.");
        return ValidateObject(root, "settings", diagnostics);
    }

    private JsonElement ValidateObject(JsonElement candidate, string path, ICollection<string> diagnostics)
    {
        var output = new JsonObject();
        if (candidate.ValueKind == JsonValueKind.Object)
        {
            if (Root.Properties is { } declared)
            {
                foreach (var property in candidate.EnumerateObject())
                {
                    if (declared.ContainsKey(property.Name)) continue;
                    if (Root.AdditionalProperties)
                    {
                        output[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    }
                    else
                    {
                        diagnostics.Add($"{path}.{property.Name} is not declared by settingsSchema; ignoring it.");
                    }
                }
            }
            else if (Root.AdditionalProperties)
            {
                foreach (var property in candidate.EnumerateObject())
                    output[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            else
            {
                foreach (var property in candidate.EnumerateObject())
                    diagnostics.Add($"{path}.{property.Name} is not declared by settingsSchema; ignoring it.");
            }
        }

        if (Root.Properties is not { } properties) return ToElement(output);
        foreach (var (name, node) in properties.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var propertyPath = $"{path}.{name}";
            if (candidate.ValueKind == JsonValueKind.Object &&
                candidate.TryGetProperty(name, out var raw))
            {
                if (TryResolveValue(node, raw, out var resolved, out var error))
                {
                    output[name] = JsonNode.Parse(resolved.GetRawText());
                    continue;
                }

                diagnostics.Add($"{propertyPath}: {error}; using schema default.");
            }

            if (node.Default is { } fallback)
                output[name] = JsonNode.Parse(fallback.GetRawText());
            else if (Root.Required?.Contains(name) == true)
                diagnostics.Add($"{propertyPath} is missing and has no default.");
        }

        return ToElement(output);
    }

    private static bool TryResolveValue(PluginSettingsSchemaNode node, JsonElement value,
        out JsonElement normalized, out string error)
    {
        normalized = default;
        error = string.Empty;
        if (!MatchesType(node.Type, value, out error)) return false;

        if (node.Enum is { } allowed && !MatchesEnum(allowed, value))
        {
            error = "value is not one of the allowed enum values";
            return false;
        }

        if (node.Type is "number" or "integer" && value.TryGetDouble(out var number))
        {
            if (node.Minimum is { } minimum && number < minimum)
            {
                error = $"value is below the minimum {minimum.ToString(CultureInfo.InvariantCulture)}";
                return false;
            }

            if (node.Maximum is { } maximum && number > maximum)
            {
                error = $"value is above the maximum {maximum.ToString(CultureInfo.InvariantCulture)}";
                return false;
            }
        }

        if (node.Type == "string" && node.MaxLength is { } maxLength &&
            value.GetString() is { } textValue && textValue.Length > maxLength)
        {
            error = $"value exceeds maxLength {maxLength}";
            return false;
        }

        if (node.Type == "array")
        {
            var array = new JsonArray();
            foreach (var item in value.EnumerateArray())
            {
                if (node.Items is { } itemSchema)
                {
                    if (!TryResolveValue(itemSchema, item, out var resolvedItem, out error)) return false;
                    array.Add(JsonNode.Parse(resolvedItem.GetRawText()));
                }
                else
                {
                    array.Add(JsonNode.Parse(item.GetRawText()));
                }
            }

            normalized = ToElement(array);
            return true;
        }

        if (node.Type == "object")
        {
            if (node.Properties is not { } properties)
            {
                if (!node.AdditionalProperties && value.EnumerateObject().Any())
                {
                    error = "additional properties are not allowed";
                    return false;
                }

                normalized = value.Clone();
                return true;
            }

            var output = new JsonObject();
            foreach (var property in value.EnumerateObject())
            {
                if (properties.TryGetValue(property.Name, out var childSchema))
                {
                    if (!TryResolveValue(childSchema, property.Value, out var resolvedChild, out error))
                    {
                        error = $"{property.Name}: {error}";
                        return false;
                    }

                    output[property.Name] = JsonNode.Parse(resolvedChild.GetRawText());
                }
                else if (node.AdditionalProperties)
                {
                    output[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                }
                else
                {
                    error = $"property '{property.Name}' is not allowed";
                    return false;
                }
            }

            foreach (var (name, childSchema) in properties)
                if (!output.ContainsKey(name) && childSchema.Default is { } childDefault)
                    output[name] = JsonNode.Parse(childDefault.GetRawText());
            if (node.Required is { } required)
                foreach (var name in required)
                    if (!output.ContainsKey(name))
                    {
                        error = $"required property '{name}' is missing";
                        return false;
                    }

            normalized = ToElement(output);
            return true;
        }

        normalized = value.Clone();
        return true;
    }

    private static bool MatchesEnum(IReadOnlyList<string> allowed, JsonElement value)
    {
        foreach (var raw in allowed)
        {
            using var document = JsonDocument.Parse(raw);
            var candidate = document.RootElement;
            switch (candidate.ValueKind)
            {
                case JsonValueKind.String:
                    if (value.ValueKind == JsonValueKind.String &&
                        string.Equals(candidate.GetString(), value.GetString(), StringComparison.Ordinal))
                        return true;
                    break;
                case JsonValueKind.True:
                    if (value.ValueKind == JsonValueKind.True) return true;
                    break;
                case JsonValueKind.False:
                    if (value.ValueKind == JsonValueKind.False) return true;
                    break;
                case JsonValueKind.Null:
                    if (value.ValueKind == JsonValueKind.Null) return true;
                    break;
                case JsonValueKind.Number:
                    if (value.ValueKind == JsonValueKind.Number && NumbersEqual(candidate, value)) return true;
                    break;
            }
        }

        return false;
    }

    private static bool NumbersEqual(JsonElement left, JsonElement right)
    {
        if (left.TryGetDecimal(out var leftDecimal) && right.TryGetDecimal(out var rightDecimal))
            return leftDecimal == rightDecimal;
        return left.TryGetDouble(out var leftDouble) && right.TryGetDouble(out var rightDouble) &&
               leftDouble.Equals(rightDouble);
    }

    private static bool MatchesType(string type, JsonElement value, out string error)
    {
        error = string.Empty;
        var matches = type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            "number" => value.ValueKind == JsonValueKind.Number &&
                        value.TryGetDouble(out var number) && double.IsFinite(number),
            _ => false
        };
        if (matches) return true;
        error = $"value must be of type {type}";
        return false;
    }

    private static bool IsInteger(JsonElement value)
    {
        if (value.TryGetInt64(out _) || value.TryGetUInt64(out _)) return true;
        if (value.TryGetDecimal(out var decimalValue)) return decimalValue == decimal.Truncate(decimalValue);
        return value.TryGetDouble(out var doubleValue) && double.IsFinite(doubleValue) &&
               double.IsInteger(doubleValue);
    }

    internal bool TryCoerceConfigurationPath(
        string[] path,
        string raw,
        out JsonElement value,
        out string[] canonicalPath)
    {
        value = default;
        canonicalPath = [];
        var node = Root;
        var canonical = new List<string>(path.Length);
        foreach (var segment in path)
        {
            if (node.Type == "array" && node.Items is { } items &&
                int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                index is >= 0 and <= 1_024)
            {
                canonical.Add(index.ToString(CultureInfo.InvariantCulture));
                node = items;
                continue;
            }

            if (node.Type != "object" || node.Properties is null ||
                !TryGetProperty(node.Properties, segment, out var name, out var child) || child is null)
                return false;
            canonical.Add(name);
            node = child;
        }

        canonicalPath = canonical.ToArray();
        return TryCoerceScalar(node, raw, out value);
    }

    private static bool TryGetProperty(
        IReadOnlyDictionary<string, PluginSettingsSchemaNode> properties,
        string name,
        out string canonical,
        out PluginSettingsSchemaNode? node)
    {
        if (properties.TryGetValue(name, out var exact))
        {
            canonical = name;
            node = exact;
            return true;
        }

        foreach (var (key, value) in properties)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            canonical = key;
            node = value;
            return true;
        }

        canonical = string.Empty;
        node = null;
        return false;
    }

    private static bool TryCoerceScalar(PluginSettingsSchemaNode node, string raw, out JsonElement value)
    {
        value = default;
        var trimmed = raw.Trim();
        switch (node.Type)
        {
            case "string":
                value = FromWriter(writer => writer.WriteStringValue(raw));
                break;
            case "boolean":
                if (!bool.TryParse(trimmed, out var flag)) return false;
                value = FromWriter(writer => writer.WriteBooleanValue(flag));
                break;
            case "integer":
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                    return false;
                value = FromWriter(writer => writer.WriteNumberValue(integer));
                break;
            case "number":
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    !double.IsFinite(number)) return false;
                value = FromWriter(writer => writer.WriteNumberValue(number));
                break;
            case "null":
                if (!string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase)) return false;
                value = FromWriter(writer => writer.WriteNullValue());
                break;
            case "array":
            case "object":
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    if (document.RootElement.ValueKind !=
                        (node.Type == "array" ? JsonValueKind.Array : JsonValueKind.Object)) return false;
                    value = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return false;
                }

                break;
            default:
                return false;
        }

        if (!TryResolveValue(node, value, out var normalized, out _)) return false;
        value = normalized;
        return true;
    }

    internal JsonElement Mask(JsonElement effective) => MaskObject(Root, effective);

    private static JsonElement MaskObject(PluginSettingsSchemaNode node, JsonElement value)
    {
        if (node.Type == "object" && node.Properties is { } properties &&
            value.ValueKind == JsonValueKind.Object)
        {
            var output = new JsonObject();
            foreach (var property in value.EnumerateObject())
            {
                if (properties.TryGetValue(property.Name, out var child))
                {
                    if (!IsEffectivelyWriteOnly(child))
                        output[property.Name] = JsonNode.Parse(MaskObject(child, property.Value).GetRawText());
                }
                else
                {
                    output[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                }
            }

            return ToElement(output);
        }

        if (node.Type == "array" && node.Items is { } items && value.ValueKind == JsonValueKind.Array)
        {
            var output = new JsonArray();
            foreach (var item in value.EnumerateArray())
                output.Add(JsonNode.Parse(MaskObject(items, item).GetRawText()));
            return ToElement(output);
        }

        if (value.ValueKind != JsonValueKind.Undefined) return value.Clone();
        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private static bool IsEffectivelyWriteOnly(PluginSettingsSchemaNode node) =>
        node.WriteOnly ||
        (node.Type == "array" && node.Items is { } items && IsEffectivelyWriteOnly(items));

    private static JsonElement FromWriter(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            write(writer);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    internal static JsonElement StringElement(string value) =>
        FromWriter(writer => writer.WriteStringValue(value));

    internal static JsonElement ToElement(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
