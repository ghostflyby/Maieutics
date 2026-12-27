namespace Maieutics.Frontend;

/// <summary>Owns the kernel-issued permit for one approved SSR fragment render.</summary>
internal sealed class PluginFragmentRenderer(
    IFrontendPluginSurface surface,
    FrontendOutputRenderer outputRenderer)
{
    internal const string ActorGrantHeader = "X-Maieutics-Actor-Grant";
    internal const string ActorRenderHeader = "X-Maieutics-Actor-Render";

    /// <summary>Kernel-issued Actor authority for one approved fragment render. The fragment
    /// renderer constructs it after resolving the declaration and receiving a live grant.</summary>
    internal sealed class TrustedPluginContext
    {
        internal required string PluginId { get; init; }
        internal required string RenderId { get; init; }
        internal required string GrantToken { get; init; }
        internal string? WorkspaceRoot { get; init; }
    }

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
            workspaceRoot,
            cancellationToken).ConfigureAwait(false);
        if (grant is null)
            throw new FrontendFailureException(FrontendErrors.NotFound, "SSR fragment unavailable.");
        try
        {
            return await outputRenderer.RenderAsync(
                new FrontendRenderMarkdown(
                    1,
                    "plugin-ssr-fragment",
                    grant.Source,
                    Vue: new FrontendVueRequest(1, "sfc"),
                    ReplyId: replyId),
                cancellationToken,
                FrontendRenderKind.PluginFragment,
                new TrustedPluginContext
                {
                    PluginId = pluginId,
                    RenderId = grant.RenderId,
                    GrantToken = grant.Token,
                    WorkspaceRoot = workspaceRoot
                }).ConfigureAwait(false);
        }
        finally
        {
            await surface.RevokeSsrFragmentGrantAsync(grant.Token).ConfigureAwait(false);
        }
    }
}
