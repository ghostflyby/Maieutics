using System.Text.Json;

namespace Maieutics.Plugins.Contributions;

/// <summary>One validated declarative subagent role preset.</summary>
internal sealed record SubagentProfileDeclaration(
    string Name,
    string Description,
    string Instructions,
    IReadOnlyList<string>? Tools,
    IReadOnlyList<string>? ExcludeTools,
    int? MaxTurnDurationSeconds,
    int? MaxDepth);

/// <summary>Declarative subagent role presets contributed by a plugin manifest.</summary>
internal sealed class SubagentProfileContributionKind : ContributionKindContract
{
    public const string ExtensionKind = "SubagentProfile";
    internal const int MaximumProfiles = 16;
    internal const int MaximumDescriptionCharacters = 512;
    internal const int MaximumInstructionCharacters = 8_192;
    internal const int MaximumToolNames = 64;

    public static readonly SubagentProfileContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumProfiles, null, false, false, null, false);

    internal static SubagentProfileDeclaration Parse(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("SubagentProfile entries must be objects.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!seen.Add(property.Name) ||
                property.Name is not ("name" or "description" or "instructions" or "tools" or
                    "excludeTools" or "maxTurnDurationSeconds" or "maxDepth"))
                throw new JsonException("SubagentProfile contains an unknown or repeated field.");

        var name = RequiredString(entry, "name");
        if (name.Length is 0 or > 64 ||
            name.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            throw new JsonException("SubagentProfile name must contain 1-64 ASCII letters, digits, '_' or '-'.");

        var description = RequiredString(entry, "description").Trim();
        if (description.Length is 0 or > MaximumDescriptionCharacters)
            throw new JsonException(
                $"SubagentProfile description must be non-blank and at most {MaximumDescriptionCharacters} characters.");

        var instructions = RequiredString(entry, "instructions");
        if (string.IsNullOrWhiteSpace(instructions) || instructions.Length > MaximumInstructionCharacters)
            throw new JsonException(
                $"SubagentProfile instructions must be non-blank and at most {MaximumInstructionCharacters} characters.");

        var tools = OptionalToolNames(entry, "tools");
        var excludeTools = OptionalToolNames(entry, "excludeTools");
        var maxTurnDurationSeconds = OptionalInteger(entry, "maxTurnDurationSeconds", 1, 3_600);
        var maxDepth = OptionalInteger(entry, "maxDepth", 0, 8);
        return new SubagentProfileDeclaration(
            name, description, instructions, tools, excludeTools, maxTurnDurationSeconds, maxDepth);
    }

    private static string RequiredString(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text)
            throw new JsonException($"SubagentProfile requires a string '{name}'.");
        return text;
    }

    private static IReadOnlyList<string>? OptionalToolNames(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaximumToolNames)
            throw new JsonException(
                $"SubagentProfile '{name}' must be an array of at most {MaximumToolNames} tool names.");
        var result = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: >= 1 and <= 64 } tool ||
                tool.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')) ||
                !unique.Add(tool))
                throw new JsonException(
                    $"SubagentProfile '{name}' must contain unique valid tool names.");
            result.Add(tool);
        }

        return result;
    }

    private static int? OptionalInteger(JsonElement entry, string name, int minimum, int maximum)
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) ||
            number < minimum || number > maximum)
            throw new JsonException(
                $"SubagentProfile '{name}' must be an integer between {minimum} and {maximum}.");
        return number;
    }
}
