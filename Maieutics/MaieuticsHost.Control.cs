using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Plugins;
using Maieutics.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maieutics;

public static partial class MaieuticsHost
{
    private static void AddControlAndDenoPlanes(
        WebApplicationBuilder builder,
        ProcessSandboxMode processSandboxMode)
    {
        builder.Services.AddSingleton<DenoReplModule>();
        builder.Services.AddSingleton<DenoPermissionBroker>(static services =>
            DenoPermissionBroker.Create(
                services.GetRequiredService<IRuntimeRootPath>(),
                services.GetRequiredService<ILogger<DenoPermissionBroker>>()));
        builder.Services.AddSingleton<ReplOwnerPolicyCache>();
        var processSandboxSignal = processSandboxMode switch
        {
            ProcessSandboxMode.Prefer => "prefer",
            ProcessSandboxMode.Require => "require",
            _ => null
        };
        builder.Services.AddSingleton(new DenoReplSandboxOptions(
            processSandboxMode != ProcessSandboxMode.Off,
            processSandboxSignal));
        builder.Services.AddSingleton<IDenoReplSessionFactory, LocalDenoReplSessionFactory>();
        builder.Services.AddSingleton<DenoReplRegistry>();
        builder.Services.AddSingleton<DenoReplFunctions>();

        builder.Services.AddSingleton(new ScriptToolSandboxOptions(processSandboxMode));
        builder.Services.AddSingleton<ScriptToolCatalog>();
        builder.Services.AddSingleton<ReplScriptToolExecutor>();
        builder.Services.AddSingleton<IPluginToolExecutor>(static services =>
            services.GetRequiredService<ReplScriptToolExecutor>());
        builder.Services.AddSingleton<ModelOrchestrationSurface>();
        builder.Services.AddSingleton<ReplControlHost>();

        builder.Services.AddHostedService<DenoReplShutdownHostedService>();
        builder.Services.AddHostedService<DenoModuleGraphWarmer>();
    }
}
