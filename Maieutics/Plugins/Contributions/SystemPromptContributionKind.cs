using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Prompts;

namespace Maieutics.Plugins.Contributions;

/// <summary>One named system instruction supplied by a built-in or approved plugin.</summary>
internal sealed record SystemPromptContribution(
    string Source,
    string Name,
    string Content,
    PromptApplicability? AppliesTo = null,
    PromptPhase? Phase = null,
    int? Priority = null,
    bool Truncated = false,
    IReadOnlyList<string>? PathGlobs = null)
{
    internal bool MatchesPaths(IReadOnlyCollection<string>? paths)
    {
        if (PathGlobs is not { Count: > 0 } globs) return true;
        if (paths is null || paths.Count == 0) return false;
        return globs.Any(glob => paths.Any(path => PathGlobMatcher.Matches(glob, path)));
    }
}

/// <summary>Captures instructions for one run; acquired profiles retain their immutable copy.</summary>
internal interface ISystemPromptSource
{
    Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
        PromptComposeContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken) => GetSystemPromptsAsync(cancellationToken);

    IReadOnlyCollection<string> ActiveExtensionPoints(string? workspaceRoot = null) => [];

    IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders(string? workspaceRoot = null) => [];

    bool IsBuiltInPluginAvailable(string pluginId, string? workspaceRoot = null) => false;
}

/// <summary>One plugin that can contribute system instructions, for the contributor catalog.</summary>
internal sealed record SystemPromptProviderDescriptor(
    string Source,
    PromptPhase Phase,
    int Priority,
    bool IsBuiltIn);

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
        PromptPhase defaultPhase = PromptPhase.Session, int defaultPriority = 0,
        PromptApplicability? defaultApplicability = null, bool declaration = false)
    {
        entries = [];
        error = "Expected a bounded array of unique named system instructions with supported fields.";
        if (!declaration && (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaximumEntries)) return false;
        var result = new List<SystemPromptContribution>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        var count = declaration ? 1 : value.GetArrayLength();
        var collection = declaration ? default : value.EnumerateArray();
        for (var index = 0; index < count; index++)
        {
            if (!declaration && !collection.MoveNext()) return false;
            var entry = declaration ? value : collection.Current;
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                nameValue.GetString() is not { Length: > 0 and <= 64 } name ||
                name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')) ||
                !names.Add(name) ||
                !entry.TryGetProperty("content", out var contentValue) || contentValue.ValueKind != JsonValueKind.String ||
                contentValue.GetString() is not { Length: > 0 and <= MaximumEntryCharacters } content ||
                string.IsNullOrWhiteSpace(content)) return false;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            PromptApplicability? appliesTo = null;
            PromptPhase? phase = null;
            int? priority = null;
            var truncated = false;
            IReadOnlyList<string>? globs = null;
            foreach (var property in entry.EnumerateObject())
            {
                if (!fields.Add(property.Name)) return false;
                if (property.Name is "name" or "content") continue;
                switch (property.Name)
                {
                    case "appliesTo":
                        if (!TryReadApplicability(property.Value, out appliesTo)) return false;
                        break;
                    case "phase":
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !PromptPhases.TryParse(property.Value.GetString(), out var parsedPhase) ||
                            parsedPhase == PromptPhase.Base) return false;
                        phase = parsedPhase;
                        break;
                    case "priority":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var parsedPriority) ||
                            parsedPriority is < -1000 or > 1000) return false;
                        priority = parsedPriority;
                        break;
                    case "truncated":
                        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                        truncated = property.Value.GetBoolean();
                        break;
                    case "globs":
                        if (property.Value.ValueKind != JsonValueKind.Array ||
                            property.Value.GetArrayLength() is 0 or > 32) return false;
                        var parsedGlobs = new List<string>();
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String ||
                                item.GetString() is not { Length: > 0 and <= 256 } glob ||
                                string.IsNullOrWhiteSpace(glob)) return false;
                            parsedGlobs.Add(glob);
                        }

                        globs = parsedGlobs;
                        break;
                    default:
                        return false;
                }
            }

            characters += content.Length;
            if (characters > MaximumSourceCharacters) return false;
            result.Add(new(source, name, content, PromptApplicability.Combine(appliesTo, defaultApplicability),
                phase ?? defaultPhase, priority ?? defaultPriority,
                truncated, globs));
        }
        entries = result.ToArray();
        error = null;
        return true;
    }

    internal static bool TryReadApplicability(JsonElement value, out PromptApplicability? applicability)
    {
        applicability = null;
        if (value.ValueKind != JsonValueKind.Object) return false;

        var categories = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var category in value.EnumerateObject())
        {
            if (category.Name is not ("tools" or "mcp" or "extensions" or "runKinds" or "outputTargets" or "capabilities") ||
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

        if (!TryParseRunKinds(categories.GetValueOrDefault("runKinds"), out var runKinds) ||
            !TryParseOutputTargets(categories.GetValueOrDefault("outputTargets"), out var outputTargets) ||
            !TryParseCapabilities(categories.GetValueOrDefault("capabilities"), out var capabilities))
            return false;

        applicability = new PromptApplicability(
            categories.GetValueOrDefault("tools"),
            categories.GetValueOrDefault("mcp"),
            categories.GetValueOrDefault("extensions"),
            runKinds,
            outputTargets,
            capabilities);
        return true;
    }

    private static bool TryParseRunKinds(string[]? values, out IReadOnlyCollection<AgentRunKind>? runKinds)
    {
        runKinds = null;
        if (values is null) return true;
        var parsed = new HashSet<AgentRunKind>();
        foreach (var value in values)
        {
            if (value switch
            {
                "root" => parsed.Add(AgentRunKind.Root),
                "child" => parsed.Add(AgentRunKind.Child),
                "detached" => parsed.Add(AgentRunKind.Detached),
                _ => false
            } is false) return false;
        }

        runKinds = parsed;
        return true;
    }

    private static bool TryParseOutputTargets(string[]? values,
        out IReadOnlyCollection<AgentOutputTargetKind>? outputTargets)
    {
        outputTargets = null;
        if (values is null) return true;
        var parsed = new HashSet<AgentOutputTargetKind>();
        foreach (var value in values)
        {
            if (value switch
            {
                "human" => parsed.Add(AgentOutputTargetKind.Human),
                "parentAgent" => parsed.Add(AgentOutputTargetKind.ParentAgent),
                "unattended" => parsed.Add(AgentOutputTargetKind.Unattended),
                _ => false
            } is false) return false;
        }

        outputTargets = parsed;
        return true;
    }

    private static bool TryParseCapabilities(string[]? values, out IReadOnlyCollection<string>? capabilities)
    {
        capabilities = null;
        if (values is null) return true;
        if (values.Any(value => !PromptCapabilityNames.All.Contains(value))) return false;
        capabilities = values;
        return true;
    }
}
