using System.Text.Json;
using System.Text.RegularExpressions;
using Maieutics.Control;

namespace Maieutics.Plugins.Contributions;

/// <summary>One action a presenter declares for interactive gestures.</summary>
internal sealed record PluginPresenterActionDescriptor(string Name, string? Tool);

/// <summary>One validated manifest ToolPresenter declaration.</summary>
internal sealed record PluginToolPresenterDescriptor(
    string PluginId,
    string Name,
    IReadOnlyList<string> Tools,
    string? Provider,
    string? Component,
    int? MaxHeightPx,
    IReadOnlyList<PluginPresenterActionDescriptor> Actions);

/// <summary>Declarative and sandboxed component visibility transforms for tool rows.</summary>
internal sealed partial class ToolPresenterContributionKind : ContributionKindContract
{
    public const string ExtensionKind = ReplExtensionPointName.ToolPresenter;
    internal const int MaximumPresenters = 64;
    internal const int MaximumToolPatterns = 64;

    public static readonly ToolPresenterContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => ReplExtensionPointName.ToolPresenter;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumPresenters, MaximumPresenters, false, false, null, false);

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ActionPattern();

    internal static PluginToolPresenterDescriptor Parse(string pluginId, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("ToolPresenter entries must be objects.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!seen.Add(property.Name) ||
                property.Name is not ("name" or "tools" or "provider" or "component" or "maxHeightPx" or "actions"))
                throw new JsonException("ToolPresenter contains an unknown or repeated field.");

        if (!entry.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            nameElement.GetString() is not { } name || !NamePattern().IsMatch(name))
            throw new JsonException("ToolPresenter requires a 1-64 character lowercase presenter name.");
        if (!entry.TryGetProperty("tools", out var toolsElement) ||
            toolsElement.ValueKind != JsonValueKind.Array ||
            toolsElement.GetArrayLength() is 0 or > MaximumToolPatterns)
            throw new JsonException(
                $"ToolPresenter requires between 1 and {MaximumToolPatterns} tool patterns.");
        var tools = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in toolsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: >= 1 and <= 64 } pattern ||
                !unique.Add(pattern))
                throw new JsonException("ToolPresenter tool patterns must be unique 1-64 character strings.");
            tools.Add(pattern);
        }

        string? provider = null;
        if (entry.TryGetProperty("provider", out var providerElement))
        {
            if (providerElement.ValueKind != JsonValueKind.String ||
                providerElement.GetString() is not { Length: >= 1 and <= 256 } declaredProvider)
                throw new JsonException("ToolPresenter provider must be a worker export name.");
            provider = declaredProvider;
        }

        string? component = null;
        if (entry.TryGetProperty("component", out var componentElement))
        {
            if (componentElement.ValueKind != JsonValueKind.String ||
                componentElement.GetString() is not { } declaredComponent ||
                !NamePattern().IsMatch(declaredComponent))
                throw new JsonException("ToolPresenter component must be a declared component name.");
            component = declaredComponent;
        }

        if (provider is null && component is null)
            throw new JsonException("ToolPresenter requires a worker provider or a component.");

        int? maxHeight = null;
        if (entry.TryGetProperty("maxHeightPx", out var heightElement))
        {
            if (heightElement.ValueKind != JsonValueKind.Number ||
                !heightElement.TryGetInt32(out var height) || height is < 80 or > 2400)
                throw new JsonException("ToolPresenter maxHeightPx must be between 80 and 2400.");
            maxHeight = height;
        }

        var actions = new List<PluginPresenterActionDescriptor>();
        if (entry.TryGetProperty("actions", out var actionsElement))
        {
            if (actionsElement.ValueKind != JsonValueKind.Array || actionsElement.GetArrayLength() > 32)
                throw new JsonException("ToolPresenter actions must be an array of at most 32 entries.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in actionsElement.EnumerateArray())
            {
                string? actionName = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                string? tool = null;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    if (!item.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String)
                        throw new JsonException("ToolPresenter action objects require a string name.");
                    actionName = nameValue.GetString();
                    if (item.TryGetProperty("tool", out var toolValue) && toolValue.ValueKind != JsonValueKind.Null)
                    {
                        if (toolValue.ValueKind != JsonValueKind.String || toolValue.GetString() is not { Length: >= 1 and <= 64 } toolName)
                            throw new JsonException("ToolPresenter action tool must be a tool name.");
                        tool = toolName;
                    }
                }
                if (actionName is null || !ActionPattern().IsMatch(actionName) || !names.Add(actionName))
                    throw new JsonException("ToolPresenter action names must be unique valid identifiers.");
                actions.Add(new PluginPresenterActionDescriptor(actionName, tool));
            }
        }
        return new PluginToolPresenterDescriptor(pluginId, name, tools, provider, component, maxHeight, actions);
    }
}
