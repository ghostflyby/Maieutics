using Maieutics.Compatibility;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics;

public static partial class MaieuticsHost
{
    private static void AddPluginPlane(
        WebApplicationBuilder builder,
        IPluginsRootPath pluginsRoot,
        IPluginApprovalsPath pluginApprovalsPath,
        string controlSocketPath)
    {
        builder.Services.AddSingleton<DenoModuleCache>();
        builder.Services.AddSingleton<PluginHostModule>();
        builder.Services.AddSingleton(new PluginHostOptions(
            pluginsRoot.PluginsRoot,
            pluginApprovalsPath.PluginApprovalsPath,
            controlSocketPath,
            IncludeBuiltInPlugins: true));
        builder.Services.AddSingleton<PluginLockStore>();
        builder.Services.AddSingleton<PluginManifestVariables>();
        builder.Services.AddSingleton<PluginHostManager>();
        builder.Services.AddSingleton<IReplPolicyRegistrar, PluginReplPolicyRegistrar>();
        builder.Services.AddSingleton<ISystemPromptSource, PluginSystemPromptSource>();
        builder.Services.AddSingleton<ICompactionPromptSource, PluginCompactionPromptSource>();
        builder.Services.AddSingleton<ISessionTitleSource, PluginSessionTitleSource>();
        builder.Services.AddSingleton<IMaieuticsMcpController, McpController>();
        builder.Services.AddSingleton<IMcpResourceCatalogSource, McpResourceCatalogSource>();
        builder.Services.AddSingleton<IMcpPromptServerSource, McpPromptServerSource>();
        builder.Services.AddSingleton<InstructionSurfaceRegistry>();

        builder.Services.AddSingleton<PluginWorkspaceCapabilities>();
        builder.Services.AddSingleton<PluginMemoryCapabilities>();
        builder.Services.AddSingleton<PluginModelCapabilities>();
        builder.Services.AddSingleton<PluginSessionCapabilities>();
        builder.Services.AddSingleton<PluginViewService>();
        builder.Services.AddHostedService<PluginHostHostedService>();
    }
}
