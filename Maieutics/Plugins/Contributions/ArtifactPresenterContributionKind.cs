using System.Text.Json;
using System.Text.RegularExpressions;
using Maieutics.Control;

namespace Maieutics.Plugins.Contributions;

/// <summary>One validated manifest ArtifactPresenter declaration.</summary>
internal sealed record PluginArtifactPresenterDescriptor(
    string PluginId,
    string Name,
    IReadOnlyList<string> Fences,
    IReadOnlyList<string> MimeTypes,
    string? Provider,
    string Mode,
    IReadOnlyList<PluginPresenterActionDescriptor> Actions);

/// <summary>Offline renderers for custom fenced code languages and MIME outputs.</summary>
internal sealed partial class ArtifactPresenterContributionKind : ContributionKindContract
{
    public const string ExtensionKind = ReplExtensionPointName.ArtifactPresenter;
    internal const int MaximumPresenters = 8;
    internal const int MaximumTargets = 32;

    public static readonly ArtifactPresenterContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => ReplExtensionPointName.ArtifactPresenter;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumPresenters, MaximumPresenters, false, false, null, false);

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_+-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FencePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,31}/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MimePattern();

    internal static PluginArtifactPresenterDescriptor Parse(string pluginId, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("ArtifactPresenter entries must be objects.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!seen.Add(property.Name) ||
                property.Name is not ("name" or "fences" or "mimeTypes" or "provider" or "mode" or "actions"))
                throw new JsonException("ArtifactPresenter contains an unknown or repeated field.");

        if (!entry.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            nameElement.GetString() is not { } name || !NamePattern().IsMatch(name))
            throw new JsonException("ArtifactPresenter requires a 1-64 character lowercase presenter name.");

        var fences = ReadTargets(entry, "fences", FencePattern(), "fence language");
        var mimeTypes = ReadTargets(entry, "mimeTypes", MimePattern(), "MIME type");
        if (fences.Count == 0 && mimeTypes.Count == 0)
            throw new JsonException("ArtifactPresenter must declare at least one fence or MIME type.");

        string? provider = null;
        if (entry.TryGetProperty("provider", out var providerElement))
        {
            if (providerElement.ValueKind != JsonValueKind.String ||
                providerElement.GetString() is not { Length: >= 1 and <= 256 } declaredProvider)
                throw new JsonException("ArtifactPresenter provider must be a worker export name.");
            provider = declaredProvider;
        }

        var mode = "ssr";
        if (entry.TryGetProperty("mode", out var modeElement))
        {
            if (modeElement.ValueKind != JsonValueKind.String ||
                modeElement.GetString() is not { } declaredMode ||
                declaredMode is not ("ssr" or "component"))
                throw new JsonException("ArtifactPresenter mode must be 'ssr' or 'component'.");
            mode = declaredMode;
        }

        var actions = new List<PluginPresenterActionDescriptor>();
        if (entry.TryGetProperty("actions", out var actionsElement))
        {
            if (actionsElement.ValueKind != JsonValueKind.Array || actionsElement.GetArrayLength() > 32)
                throw new JsonException("ArtifactPresenter actions must be an array of at most 32 entries.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in actionsElement.EnumerateArray())
            {
                string? actionName = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                string? tool = null;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    if (!item.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String)
                        throw new JsonException("ArtifactPresenter action objects require a string name.");
                    actionName = nameValue.GetString();
                    if (item.TryGetProperty("tool", out var toolValue) && toolValue.ValueKind != JsonValueKind.Null)
                    {
                        if (toolValue.ValueKind != JsonValueKind.String || toolValue.GetString() is not { Length: >= 1 and <= 64 } toolName)
                            throw new JsonException("ArtifactPresenter action tool must be a tool name.");
                        tool = toolName;
                    }
                }
                if (actionName is null ||
                    actionName.Length is 0 or > 64 ||
                    actionName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')) ||
                    !names.Add(actionName))
                    throw new JsonException("ArtifactPresenter action names must be unique valid identifiers.");
                actions.Add(new PluginPresenterActionDescriptor(actionName, tool));
            }
        }
        return new PluginArtifactPresenterDescriptor(pluginId, name, fences, mimeTypes, provider, mode, actions);
    }

    private static IReadOnlyList<string> ReadTargets(
        JsonElement entry, string property, Regex pattern, string description)
    {
        if (!entry.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaximumTargets)
            throw new JsonException(
                $"ArtifactPresenter {property} must be an array of at most {MaximumTargets} {description}s.");
        var result = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { } text || !pattern.IsMatch(text) || !unique.Add(text))
                throw new JsonException(
                    $"ArtifactPresenter {property} must contain unique valid {description} values.");
            result.Add(text);
        }
        return result;
    }
}
