using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Memory;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Prompts;
using Maieutics.Providers;
using Maieutics.Providers.Anthropic;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Gemini;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics;

public static partial class MaieuticsHost
{
    private static void AddExecutionAndAgentPlane(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IConfiguredChatClientFactory, OpenAiChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, ChatGptChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, AnthropicChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, GeminiChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, PluginModelProviderFactory>();
        builder.Services.AddSingleton<MaieuticsModelCatalog>();
        builder.Services.AddSingleton<IMaieuticsModelProfileController>(static services =>
            services.GetRequiredService<MaieuticsModelCatalog>());
        builder.Services.AddSingleton<MaieuticsConfigurationReloader>();
        builder.Services.AddHostedService(static services =>
            services.GetRequiredService<MaieuticsConfigurationReloader>());
        builder.Services.AddSingleton<ProviderConfigurationService>();

        builder.Services.AddSingleton<WorkspaceFunctions>();
        builder.Services.AddSingleton<MemoryFunctions>();
        builder.Services.AddSingleton<WorkspaceEditFunctions>();
        builder.Services.AddSingleton<SubagentEventBuffer>();
        builder.Services.AddSingleton<AgentSubagentSettings>();
        builder.Services.AddSingleton<AgentRequestRegistry>();
        builder.Services.AddSingleton<PromptCompositionReportStore>();
        builder.Services.AddSingleton<SubagentProfileRegistry>();
        builder.Services.AddSingleton<AgentSubagentFunctions>();
        builder.Services.AddSingleton<AgentPlanStore>();
        builder.Services.AddSingleton<PlanFunctions>();
        builder.Services.AddSingleton<IReadOnlyList<AIFunction>>(static services =>
        [
            .. services.GetRequiredService<WorkspaceFunctions>().Functions,
            .. services.GetRequiredService<MemoryFunctions>().Functions,
            .. services.GetRequiredService<WorkspaceEditFunctions>().Functions,
            .. services.GetRequiredService<ResourceFunctions>().Functions,
            .. services.GetRequiredService<DenoReplFunctions>().Functions,
            .. services.GetRequiredService<AgentSubagentFunctions>().Functions,
            .. services.GetService<AgentObjectFunctions>()?.Functions ?? [],
            .. services.GetRequiredService<PlanFunctions>().Functions
        ]);

        builder.Services.AddSingleton<MaieuticsRunProfileProvider>();
        builder.Services.AddSingleton<IMaieuticsRunProfileProvider>(static services =>
            services.GetRequiredService<MaieuticsRunProfileProvider>());
        builder.Services.AddSingleton<IAgentRunProfileProvider>(static services =>
            services.GetRequiredService<MaieuticsRunProfileProvider>());

        builder.Services.AddSingleton<MaieuticsAgentSessionManager>();
        builder.Services.AddSingleton<IAgentSession>(static services =>
            services.GetRequiredService<MaieuticsAgentSessionManager>());
        builder.Services.AddSingleton<MaieuticsStatusProvider>();
        builder.Services.AddSingleton<MaieuticsCommandExecutor>();

        // Start capability dispatch after plugin host and configuration reloader.
        builder.Services.AddHostedService<PluginCapabilityService>();
    }

    internal static AgentSubagentOptions? CreateSubagentOptions(IServiceProvider services) =>
        AgentSubagentSettings.Create(
            services.GetService<IConfiguration>(),
            services.GetRequiredService<SubagentEventBuffer>());
}
