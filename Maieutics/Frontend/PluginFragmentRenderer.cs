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
        internal TrustedPluginContext(string pluginId, string renderId, string grantToken, string? workspaceRoot)
        {
            PluginId = pluginId;
            RenderId = renderId;
            GrantToken = grantToken;
            WorkspaceRoot = workspaceRoot;
        }

        internal string PluginId { get; }
        internal string RenderId { get; }
        internal string GrantToken { get; }
        internal string? WorkspaceRoot { get; }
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
                new TrustedPluginContext(pluginId, grant.RenderId, grant.Token, workspaceRoot)).ConfigureAwait(false);
        }
        finally
        {
            await surface.RevokeSsrFragmentGrantAsync(grant.Token).ConfigureAwait(false);
        }
    }
}
