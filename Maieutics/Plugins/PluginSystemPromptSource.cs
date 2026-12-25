using System.Text.Json;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;

namespace Maieutics.Plugins;

/// <summary>Exposes plugin system-prompt contributions from <see cref="PluginHostManager" />.</summary>
internal sealed class PluginSystemPromptSource(PluginHostManager pluginHosts) : ISystemPromptSource
{
    public Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(CancellationToken cancellationToken) =>
        pluginHosts.GetSystemPromptsAsync(cancellationToken);

    public Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
        PromptComposeContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken) =>
        pluginHosts.GetSystemPromptsAsync(context, optionsAccessor, cancellationToken);

    public IReadOnlyCollection<string> ActiveExtensionPoints() =>
        pluginHosts.ActiveExtensionPoints();

    public IReadOnlyCollection<string> ActiveExtensionPoints(string? workspaceRoot) =>
        pluginHosts.ActiveExtensionPoints(workspaceRoot);

    public IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders() =>
        pluginHosts.DescribeProviders();

    public IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders(string? workspaceRoot) =>
        pluginHosts.DescribeProviders(workspaceRoot);

    public bool IsBuiltInPluginAvailable(string pluginId) =>
        pluginHosts.IsBuiltInPluginAvailable(pluginId);

    public bool IsBuiltInPluginAvailable(string pluginId, string? workspaceRoot) =>
        pluginHosts.IsBuiltInPluginAvailable(pluginId, workspaceRoot);
}
