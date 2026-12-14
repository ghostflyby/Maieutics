namespace Maieutics.Plugins.Contributions;

/// <summary>Composes code-shipped declarative contributions with the approved plugin hook source.
/// Built-ins have no disk-loaded plugin identity and never confer an approval exemption on plugins.</summary>
internal sealed class SystemPromptCatalog(
    IReadOnlyList<SystemPromptContribution> builtIns, ISystemPromptSource? plugins = null) : ISystemPromptSource
{
    public async Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contributed = plugins is null ? [] : await plugins.GetSystemPromptsAsync(cancellationToken).ConfigureAwait(false);
        return [.. builtIns, .. contributed];
    }

    public IReadOnlyCollection<string> ActiveExtensionPoints() => plugins?.ActiveExtensionPoints() ?? [];
}
