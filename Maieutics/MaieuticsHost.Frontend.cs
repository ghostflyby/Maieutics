using System.Diagnostics;
using System.Net;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Maieutics.Plugins;
using Maieutics.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics;

public static partial class MaieuticsHost
{
    private static void AddFrontendPlane(WebApplicationBuilder builder, FrontendOptions frontendOptions)
    {
        builder.Services.AddSingleton(frontendOptions);
        builder.Services.AddSingleton<BrowserFrontend>();
        if (frontendOptions.Enabled)
            builder.WebHost.ConfigureKestrel(options => options.Listen(
                IPAddress.Loopback,
                frontendOptions.Port,
                listenOptions => { listenOptions.Protocols = HttpProtocols.Http1; }));

        builder.Services.AddSingleton<ReplCommConnections>();
        builder.Services.AddSingleton<IFrontendCommUplink>(static services =>
            services.GetRequiredService<ReplCommConnections>());
        builder.Services.AddSingleton<FrontendCommRouter>();
        builder.Services.AddSingleton<FrontendRunStreams>();
        builder.Services.AddSingleton<IFrontendSessionFramePublisher>(static services =>
            services.GetRequiredService<FrontendRunStreams>());
        builder.Services.AddSingleton<FrontendFormModelHost>();
        builder.Services.AddSingleton<FrontendElicitationPresenter>();
        builder.Services.AddSingleton<IMcpElicitationPresenter>(static services =>
            services.GetRequiredService<FrontendElicitationPresenter>());

        builder.Services.AddSingleton<ToolApprovalWaitTimeout>();
        builder.Services.AddSingleton<AgentToolApprovalMemory>();
        builder.Services.AddSingleton<AgentChildScopeRegistry>();
        builder.Services.AddSingleton<IAgentChildScopeRegistry>(static services =>
            services.GetRequiredService<AgentChildScopeRegistry>());
        builder.Services.AddSingleton<FrontendToolApprovalPresenter>();
        builder.Services.AddSingleton<IAgentToolApprovalGate>(static services =>
            services.GetRequiredService<FrontendToolApprovalPresenter>());
        builder.Services.AddSingleton<IProcessExecutionApproval>(static services =>
            services.GetRequiredService<FrontendToolApprovalPresenter>());

        builder.Services.AddSingleton<FrontendIdeSockets>();
        builder.Services.AddSingleton<IIdeFrontendGate>(static services =>
            services.GetRequiredService<FrontendIdeSockets>());
        builder.Services.AddSingleton<IdeRequestRegistry>();
        builder.Services.AddSingleton<IdeDebugTools>();
        builder.Services.AddSingleton<IdeFunctions>();
        builder.Services.AddSingleton<IWorkspaceSavePreparation, IdeWorkspaceSavePreparation>();
        builder.Services.AddSingleton<IdeToolFamily>();

        builder.Services.AddSingleton<IWorkspaceIoBridge, FrontendWorkspaceBridge>();
        builder.Services.AddSingleton<WorkspaceBridgeFunctions>();

        builder.Services.AddSingleton<FrontendSessionService>();
        builder.Services.AddSingleton<IPluginUiFramePublisher, PluginUiFramePublisher>();
        builder.Services.AddSingleton<FrontendTurnQueue>();
        builder.Services.AddSingleton<IFrontendPluginSurface, FrontendPluginSurface>();
        builder.Services.AddSingleton<IFrontendPluginManagement, FrontendPluginManagement>();
        builder.Services.AddSingleton<FrontendManagement>();
        builder.Services.AddSingleton<FrontendHost>();
        builder.Services.AddSingleton<FrontendArtifactRenderer>();
        builder.Services.AddSingleton<FrontendPluginActionDispatcher>();
        builder.Services.AddSingleton<FrontendPluginActorRelay>();
        builder.Services.AddSingleton<FrontendPresenterComponentCache>();
        builder.Services.AddSingleton<FrontendOutputRenderer>();
        builder.Services.AddSingleton<ISearchTextProjector, SearchTextProjector>();
        builder.Services.AddHostedService<FrontendHostedService>();
        if (OperatingSystem.IsWindows())
            builder.Services.AddSingleton<IWindowsPipeBootstrap>(static services =>
                OperatingSystem.IsWindows() ? CreateWindowsBootstrap(services) : throw new UnreachableException());
        else
            builder.Services.AddSingleton<IWindowsPipeBootstrap, NullWindowsPipeBootstrap>();
    }
}
