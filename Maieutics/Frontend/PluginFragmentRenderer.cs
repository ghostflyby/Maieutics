namespace Maieutics.Frontend;

/// <summary>Owns the kernel-issued permit for one approved SSR fragment render.</summary>
internal sealed class PluginFragmentRenderer(
    IFrontendPluginSurface surface,
    FrontendOutputRenderer outputRenderer)
{
    internal const string ActorGrantHeader = "X-Maieutics-Actor-Grant";

    internal async Task<FrontendRenderedMarkdown> RenderAsync(
        string pluginId,
        string fragmentName,
        string? replyId,
        CancellationToken cancellationToken,
        string? workspaceRoot = null)
    {
        var grant = await surface.AcquireSsrFragmentGrantAsync(
            pluginId,
            fragmentName,
            cancellationToken,
            workspaceRoot).ConfigureAwait(false);
        if (grant is null)
            throw new FrontendFailureException(FrontendErrors.NotFound, "SSR fragment unavailable.");
        try
        {
            return await outputRenderer.RenderPluginFragmentAsync(
                pluginId,
                grant.Source,
                replyId,
                grant.Token,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await surface.RevokeSsrFragmentGrantAsync(grant.Token).ConfigureAwait(false);
        }
    }
}
