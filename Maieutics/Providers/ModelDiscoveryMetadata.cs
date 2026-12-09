using System.Text.Json;

namespace Maieutics.Providers;

/// <summary>
///     Reads the extended model metadata gateways commonly return from their model listing.
///     Providers publish it under different names (OpenRouter, LiteLLM, vLLM, Ollama, and
///     Anthropic each use a slightly different shape), so one reader normalizes the well-known
///     spellings and ignores everything it does not recognize instead of failing discovery.
/// </summary>
internal static class ModelDiscoveryMetadata
{
    private static readonly string[] ContextWindowNames =
        [
            "context_length", "context_window", "max_context_length", "max_model_len",
            "max_input_tokens", "input_token_limit"
        ];

    private static readonly string[] MaxOutputNames =
        [
            "max_output_tokens", "max_completion_tokens", "max_tokens", "output_token_limit"
        ];

    private static readonly string[] InputModalityNames =
        [
            "input_modalities", "supported_input_modalities"
        ];

    private static readonly string[] OutputModalityNames =
        [
            "output_modalities", "supported_output_modalities"
        ];

    private static readonly string[] GenerationMethodNames =
        [
            "supported_generation_methods", "supportedGenerationMethods", "supported_methods",
            "generation_methods"
        ];

    internal static long? ReadContextWindow(JsonElement model)
    {
        return ReadNumber(model, ContextWindowNames);
    }

    internal static long? ReadMaxOutputTokens(JsonElement model)
    {
        var direct = ReadNumber(model, MaxOutputNames);
        if (direct is not null) return direct;

        if (model.TryGetProperty("top_provider", out var topProvider) &&
            topProvider.ValueKind == JsonValueKind.Object)
            return ReadNumber(topProvider, ["max_completion_tokens", "max_output_tokens"]);

        return null;
    }

    internal static IReadOnlyList<string>? ReadModalities(JsonElement model, bool input)
    {
        var names = input ? InputModalityNames : OutputModalityNames;
        var modalities = ReadStringArray(model, names);
        if (modalities is { Count: > 0 }) return modalities;

        if (model.TryGetProperty("architecture", out var architecture) &&
            architecture.ValueKind == JsonValueKind.Object)
        {
            modalities = ReadStringArray(architecture, names);
            if (modalities is { Count: > 0 }) return modalities;
        }

        if (model.TryGetProperty("modalities", out var modalityObject) &&
            modalityObject.ValueKind == JsonValueKind.Object)
            return ReadStringArray(modalityObject, [input ? "input" : "output"]);

        // Anthropic describes input support through capability flags. Only recognized flags
        // contribute; the model always produces text.
        if (input && model.TryGetProperty("capabilities", out var capabilities) &&
            capabilities.ValueKind == JsonValueKind.Object)
        {
            var supported = new List<string> { "text" };
            if (IsTrue(capabilities, "image_input")) supported.Add("image");
            if (IsTrue(capabilities, "pdf_input")) supported.Add("pdf");
            return supported;
        }

        return null;
    }

    internal static IReadOnlyList<string>? ReadGenerationMethods(JsonElement model)
    {
        return ReadStringArray(model, GenerationMethodNames);
    }

    private static long? ReadNumber(JsonElement element, string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number))
                return number;
        }

        return null;
    }

    private static IReadOnlyList<string>? ReadStringArray(JsonElement element, string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
                continue;

            var values = new List<string>(value.GetArrayLength());
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                    values.Add(text);
            if (values.Count > 0) return values;
        }

        return null;
    }

    private static bool IsTrue(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
