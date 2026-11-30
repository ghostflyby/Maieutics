using System.Text.Json;
using Maieutics.Control;

namespace Maieutics.Plugins.Contributions;

/// <summary>One named system instruction supplied by a built-in or approved plugin.</summary>
internal sealed record SystemPromptContribution(
    string Source, string Name, string Content, SystemPromptApplicability? AppliesTo = null);

internal sealed record SystemPromptApplicability(
    IReadOnlyCollection<string>? Tools,
    IReadOnlyCollection<string>? Mcp,
    IReadOnlyCollection<string>? Extensions)
{
    internal bool Matches(IReadOnlySet<string> tools, IReadOnlySet<string> mcp, IReadOnlySet<string> extensions) =>
        (Tools is null || Tools.Any(tools.Contains)) &&
        (Mcp is null || Mcp.Any(mcp.Contains)) &&
        (Extensions is null || Extensions.Any(extensions.Contains));
}

/// <summary>Captures instructions for one run; acquired profiles retain their immutable copy.</summary>
internal interface ISystemPromptSource
{
    Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(CancellationToken cancellationToken);

    IReadOnlyCollection<string> ActiveExtensionPoints() => [];
}

/// <summary>Static manifest entries and per-run worker hooks share one bounded payload grammar.</summary>
internal sealed class SystemPromptContributionKind : ContributionKindContract
{
    public static readonly SystemPromptContributionKind Instance = new();
    internal const int MaximumEntries = 32;
    internal const int MaximumEntryCharacters = 16_384;
    internal const int MaximumSourceCharacters = 32_768;
    internal static readonly TimeSpan CollectionWaitBudget = TimeSpan.FromSeconds(5);
    public override string KindName => ReplExtensionPointName.SystemPrompt;
    public override string? DataEntryName => null;
    public override string ExtensionPointName => ReplExtensionPointName.SystemPrompt;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumEntries, MaximumEntries, false, false, null, false);

    internal static bool TryRead(JsonElement value, string source,
        out IReadOnlyList<SystemPromptContribution> entries, out string? error,
        bool allowApplicability = false)
    {
        entries = [];
        error = "Expected a bounded array of unique named system instructions with supported fields.";
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaximumEntries) return false;
        var result = new List<SystemPromptContribution>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                nameValue.GetString() is not { Length: > 0 and <= 64 } name ||
                name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')) ||
                !names.Add(name) ||
                !entry.TryGetProperty("content", out var contentValue) || contentValue.ValueKind != JsonValueKind.String ||
                contentValue.GetString() is not { Length: > 0 and <= MaximumEntryCharacters } content ||
                string.IsNullOrWhiteSpace(content)) return false;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            SystemPromptApplicability? appliesTo = null;
            foreach (var property in entry.EnumerateObject())
            {
                if (!fields.Add(property.Name)) return false;
                if (property.Name is "name" or "content") continue;
                if (!allowApplicability || property.Name != "appliesTo" ||
                    !TryReadApplicability(property.Value, out appliesTo)) return false;
            }

            characters += content.Length;
            if (characters > MaximumSourceCharacters) return false;
            result.Add(new(source, name, content, appliesTo));
        }
        entries = result.ToArray();
        error = null;
        return true;
    }

    private static bool TryReadApplicability(JsonElement value, out SystemPromptApplicability? applicability)
    {
        applicability = null;
        if (value.ValueKind != JsonValueKind.Object) return false;

        var categories = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var category in value.EnumerateObject())
        {
            if (category.Name is not ("tools" or "mcp" or "extensions") ||
                category.Value.ValueKind != JsonValueKind.Array ||
                category.Value.GetArrayLength() is 0 or > MaximumEntries)
                return false;

            var names = new List<string>();
            foreach (var item in category.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } name ||
                    string.IsNullOrWhiteSpace(name)) return false;
                names.Add(name);
            }
            if (!categories.TryAdd(category.Name, names.ToArray())) return false;
        }

        applicability = new SystemPromptApplicability(categories.GetValueOrDefault("tools"),
            categories.GetValueOrDefault("mcp"), categories.GetValueOrDefault("extensions"));
        return true;
    }
}
