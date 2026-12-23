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
        string pluginsRoot,
        string pluginApprovalsPath,
        string controlSocketPath)
    {
        builder.Services.AddSingleton<DenoModuleCache>();
        builder.Services.AddSingleton<PluginHostModule>();
        builder.Services.AddSingleton(new PluginHostOptions(
            pluginsRoot,
            pluginApprovalsPath,
            controlSocketPath,
            IncludeBuiltInPlugins: true));
        builder.Services.AddSingleton<PluginManifestVariables>();
        builder.Services.AddSingleton<PluginHostManager>();
        builder.Services.AddSingleton<IReplPolicyRegistrar>(static services =>
            services.GetRequiredService<PluginHostManager>());
        builder.Services.AddSingleton<ISystemPromptSource>(static services =>
            services.GetRequiredService<PluginHostManager>());
        builder.Services.AddSingleton<McpRuntimeState>();
        builder.Services.AddSingleton<IMaieuticsMcpController>(static services =>
            services.GetRequiredService<McpRuntimeState>());
        builder.Services.AddSingleton<IMcpResourceCatalogSource>(static services =>
            services.GetRequiredService<McpRuntimeState>());
        builder.Services.AddSingleton<IMcpPromptServerSource>(static services =>
            services.GetRequiredService<McpRuntimeState>());
        builder.Services.AddSingleton<InstructionSurfaceRegistry>();

        builder.Services.AddSingleton<PluginWorkspaceCapabilities>();
        builder.Services.AddSingleton<PluginMemoryCapabilities>();
        builder.Services.AddSingleton<PluginModelCapabilities>();
        builder.Services.AddSingleton<PluginSessionCapabilities>();
        builder.Services.AddSingleton<PluginViewService>();
        builder.Services.AddHostedService(static services => services.GetRequiredService<PluginHostManager>());
    }
}
