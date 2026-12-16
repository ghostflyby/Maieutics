using System.Text.Json;
using Maieutics.Control;
using Maieutics.Prompts;

namespace Maieutics.Plugins.Contributions;

/// <summary>One validated compaction instruction contributed by a plugin.</summary>
internal sealed record CompactionPromptContribution(
    string Source,
    string Name,
    string Content,
    int Priority,
    bool Truncated = false);

/// <summary>A worker provider declaration for the CompactionPrompt extension point.</summary>
internal sealed record CompactionPromptProviderDeclaration(string Export, int Priority);

/// <summary>Bridge source for active plugin compaction-prompt declarations and workers.</summary>
internal interface ICompactionPromptSource
{
    Task<IReadOnlyList<CompactionPromptContribution>> GetCompactionPromptsAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken);
}

/// <summary>Compaction-prompt declarations and worker results share one bounded grammar.</summary>
internal sealed class CompactionPromptContributionKind : ContributionKindContract
{
    public const string ExtensionKind = ReplExtensionPointName.CompactionPrompt;
    internal const int MaximumEntries = 8;
    internal const int MaximumEntryCharacters = 4_096;
    internal const int MaximumSourceCharacters = 8_192;
    internal static readonly TimeSpan CollectionWaitBudget = TimeSpan.FromSeconds(5);

    public static readonly CompactionPromptContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => ReplExtensionPointName.CompactionPrompt;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumEntries, MaximumEntries, false, false, null, false);

    internal static CompactionPromptContribution ParseStatic(JsonElement entry, string source)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("CompactionPrompt entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!fields.Add(property.Name) || property.Name is not ("name" or "content" or "priority"))
                throw new JsonException("CompactionPrompt contains an unknown or repeated field.");
        var name = RequiredString(entry, "name");
        ValidateName(name);
        var content = RequiredString(entry, "content");
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumEntryCharacters)
            throw new JsonException(
                $"CompactionPrompt content must be non-blank and at most {MaximumEntryCharacters} characters.");
        var priority = OptionalPriority(entry);
        return new CompactionPromptContribution(source, name, content, priority);
    }

    internal static CompactionPromptProviderDeclaration ParseProvider(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("CompactionPrompt provider entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!fields.Add(property.Name) || property.Name is not ("provider" or "priority"))
                throw new JsonException("CompactionPrompt provider entries contain an unknown or repeated field.");
        var export = RequiredString(entry, "provider");
        if (export.Length is 0 or > 64)
            throw new JsonException("CompactionPrompt provider must name a worker export.");
        return new CompactionPromptProviderDeclaration(export, OptionalPriority(entry));
    }

    internal static bool TryRead(JsonElement value, string source, int defaultPriority,
        out IReadOnlyList<CompactionPromptContribution> entries, out string? error)
    {
        entries = [];
        error = "Expected a bounded array of unique compaction instructions.";
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaximumEntries) return false;
        var result = new List<CompactionPromptContribution>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) return false;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            string? name = null;
            string? content = null;
            int? priority = null;
            foreach (var property in entry.EnumerateObject())
            {
                if (!fields.Add(property.Name)) return false;
                switch (property.Name)
                {
                    case "name":
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            property.Value.GetString() is not { } parsedName) return false;
                        name = parsedName;
                        break;
                    case "content":
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            property.Value.GetString() is not { } parsedContent) return false;
                        content = parsedContent;
                        break;
                    case "priority":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var parsedPriority) ||
                            parsedPriority is < -1_000 or > 1_000) return false;
                        priority = parsedPriority;
                        break;
                    default:
                        return false;
                }
            }

            if (name is null || content is null)
                return false;
            try { ValidateName(name); }
            catch (JsonException) { return false; }
            if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumEntryCharacters ||
                !names.Add(name))
                return false;
            characters += content.Length;
            if (characters > MaximumSourceCharacters) return false;
            result.Add(new CompactionPromptContribution(
                source, name, content, priority ?? defaultPriority));
        }

        entries = result.ToArray();
        error = null;
        return true;
    }

    private static string RequiredString(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text)
            throw new JsonException($"CompactionPrompt requires a string '{name}'.");
        return text;
    }

    private static int OptionalPriority(JsonElement entry)
    {
        if (!entry.TryGetProperty("priority", out var value) || value.ValueKind == JsonValueKind.Null) return 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var priority) ||
            priority is < -1_000 or > 1_000)
            throw new JsonException("CompactionPrompt priority must be an integer between -1000 and 1000.");
        return priority;
    }

    private static void ValidateName(string name)
    {
        if (name.Length is 0 or > 64 ||
            name.Any(static character => !char.IsAsciiLetterOrDigit(character) &&
                                         character is not ('-' or '_' or '.')))
            throw new JsonException("CompactionPrompt names must contain 1-64 ASCII letters, digits, '-', '_' or '.'.");
    }
}
