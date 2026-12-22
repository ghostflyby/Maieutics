using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Permissions;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Maieutics.Providers;
using Maieutics.Providers.Anthropic;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Gemini;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Plugins;
using Maieutics.Providers.Probing;
using Maieutics.Secrets;
using Maieutics.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics;

public static class MaieuticsHost
{
    public static WebApplicationBuilder CreateApplicationBuilder(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        args = args.Select(argument => argument switch
        {
            "--web" => "--Maieutics:Frontend:Browser=true",
            "--ephemeral" => "--Maieutics:Agent:Persistence:Enabled=false",
            _ => argument
        }).ToArray();
        var environmentName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environments.Production;
        var startupCurrentDirectory = Directory.GetCurrentDirectory();
        var configurationFile = MaieuticsConfigurationFile.Resolve(
            args,
            Environment.GetEnvironmentVariable,
            AppContext.BaseDirectory,
            startupCurrentDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        ValidateInitialConfigurationFile(configurationFile);

        // The application installs its own configuration sources below. Disable reload for the
        // temporary ASP.NET Core defaults so they never start filesystem watchers.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(MaieuticsHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = environmentName,
            Args = [.. args, "--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        var fileErrors = new MaieuticsConfigurationFileErrors();
        var fileProvider = MaieuticsConfigurationFileProvider.Create(configurationFile.Path);
        builder.Configuration.AddJsonFile(source =>
        {
            source.FileProvider = fileProvider.Provider;
            source.Path = fileProvider.RelativePath;
            source.Optional = !configurationFile.Required;
            source.ReloadOnChange = true;
            source.OnLoadException = context =>
            {
                fileErrors.Record(context.Exception);
                context.Ignore = true;
            };
        });
        // permissions.json is a change trigger only: its Deno-shaped content is parsed by
        // PermissionProfileLoader in the reload pipeline, where an invalid file rejects the
        // reload and keeps the last-known-good snapshot (ADR 0018 Phase 5).
        builder.Configuration.AddJsonFile(source =>
        {
            source.FileProvider = fileProvider.Provider;
            source.Path = "permissions.json";
            source.Optional = true;
            source.ReloadOnChange = true;
            source.OnLoadException = context =>
            {
                fileErrors.Record(context.Exception);
                context.Ignore = true;
            };
        });
        builder.Configuration
            .AddInMemoryCollection(GetEnvironmentAliases())
            .AddEnvironmentVariables()
            .AddCommandLine(args, new Dictionary<string, string>
            {
                ["--config"] = "Maieutics:ConfigurationFile",
                ["--frontend-discovery"] = "Maieutics:Frontend:DiscoveryFile",
                ["--workspace"] = "Maieutics:Workspace:Root",
                ["--profile"] = "Maieutics:DefaultProfile",
                ["--provider"] = "Maieutics:Model:Provider",
                ["--model"] = "Maieutics:Model:Name",
                ["--openai-api"] = "Maieutics:Sources:openai:ApiFlavor"
            });

        // Safe defaults ahead of configuration so unconfigured hosts are not flooded by
        // framework diagnostics; rules added by AddConfiguration (file, environment, or
        // command line) are evaluated later and override these.
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);

        builder.Logging
            .AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Maieutics:Frontend:DiscoveryFile"]) &&
            !IsConsoleLogRequested(builder.Configuration))
        {
            // A supervised frontend child inherits its parent's stdout, and a parent
            // that never drains it would block the host's logging — and with it
            // request handling and shutdown — once the pipe buffer fills. The child's
            // protocol surface is the discovery file plus the web API, so no console
            // provider is registered at all: a provider filter could be re-enabled by
            // the child's own Logging config rules, while dropping the provider is
            // deterministic. MAIEUTICS_CONSOLE_LOG=1 opts a supervised child back in.
        }
        else
        {
            builder.Logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
                options.UseUtcTimestamp = false;
            });
        }
        // Opt-in file sink (CI/diagnostic channel; see docs/logging.md): production stays
        // console-only unless MAIEUTICS_LOG_DIR points at a writable directory. No logger
        // exists yet at this point, so an unusable directory is reported on stderr and the
        // host starts without the file sink instead of failing startup.
        var logDirectory = Environment.GetEnvironmentVariable("MAIEUTICS_LOG_DIR");
        if (!string.IsNullOrWhiteSpace(logDirectory))
        {
            try
            {
                builder.Logging.AddProvider(new FileLoggerProvider(logDirectory));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(
                    $"Maieutics: cannot open the log directory '{logDirectory}' ({exception.Message}); file logging is disabled.");
            }
        }
        var denoReplOptions = new DenoReplOptions();
        builder.Configuration.GetSection(DenoReplOptions.SectionName).Bind(denoReplOptions);
        denoReplOptions.Validate();
        var terminalOptions = new TerminalOptions();
        builder.Configuration.GetSection(TerminalOptions.SectionName).Bind(terminalOptions);
        terminalOptions.Validate();
        var resourceProviderOptions = new ResourceProviderOptions();
        builder.Configuration
            .GetSection(ResourceProviderOptions.SectionName)
            .Bind(resourceProviderOptions);
        resourceProviderOptions.Validate();
        // Skill discovery roots are startup-fixed (ADR 0039): the catalog refreshes through
        // its own watchers, so the roots never join configuration-reload identity.
        var skillsOptions = new Skills.SkillsOptions();
        builder.Configuration.GetSection(Skills.SkillsOptions.SectionName).Bind(skillsOptions);
        skillsOptions.Validate();
        // The process-sandbox mode (ADR 0045) is startup-fixed: the registered seam and the
        // spawn tool's presence both follow it, and the REPL polyfill treats the tool's
        // absence as its per-call fallback signal.
        var processSandboxOptions = new MaieuticsProcessSandboxOptions();
        builder.Configuration
            .GetSection($"{MaieuticsOptions.SectionName}:ProcessSandbox")
            .Bind(processSandboxOptions);
        processSandboxOptions.Validate();
        // Transcript persistence is startup only: the stores either exist for the process's
        // lifetime or the process is ephemeral, and a reload cannot add them.
        var applicationPaths = ApplicationPaths.Resolve();
        var isCustomDataRoot = false;
        if (builder.Configuration["Maieutics:DataRoot"] is { } dataRoot &&
            !string.IsNullOrWhiteSpace(dataRoot))
        {
            applicationPaths = applicationPaths with { DataRoot = Path.GetFullPath(dataRoot, startupCurrentDirectory) };
            isCustomDataRoot = true;
        }
        var secretsOptions = new MaieuticsSecretsOptions();
        builder.Configuration
            .GetSection($"{MaieuticsOptions.SectionName}:Secrets")
            .Bind(secretsOptions);
        secretsOptions.Validate();
        // The workspace root is the fixed home; external projects open as managed links
        // under projects/ inside it (ADR 0027).
        var workspaceHome = WorkspaceHome.Ensure(
            builder.Configuration["Maieutics:Workspace:Root"],
            applicationPaths.DataRoot);
        var agentPersistenceOptions = new MaieuticsAgentPersistenceOptions();
        builder.Configuration
            .GetSection($"{MaieuticsOptions.SectionName}:Agent:Persistence")
            .Bind(agentPersistenceOptions);
        builder.Services.AddSingleton(agentPersistenceOptions);
        if (agentPersistenceOptions.Enabled)
        {
            applicationPaths.EnsureAgentRoot();
            builder.Services.AddSingleton(static services => new ObjectStore(
                services.GetRequiredService<ApplicationPaths>().AgentObjectsRoot));
            builder.Services.AddSingleton<IAgentObjectStore>(static services =>
                services.GetRequiredService<ObjectStore>());
            builder.Services.AddSingleton<IObjectReclaimer>(static services =>
                services.GetRequiredService<ObjectStore>());
            // Large binary REPL display payloads are stored content-addressed and referenced
            // by a stable relative URL the frontend fetches natively (frontend-migration-gaps.md
            // #2); the /v1/objects route shares the persistence object store's root, so the
            // display object store exists only alongside it.
            builder.Services.AddSingleton<IReplDisplayObjectStore>(static services =>
                new ReplDisplayObjectStore(services.GetRequiredService<ObjectStore>()));
            builder.Services.AddSingleton<AgentObjectFunctions>();
        }

        builder.Services.AddSingleton(static services => new WorkspaceCheckpointStore(
            services.GetRequiredService<MaieuticsAgentPersistenceOptions>().Enabled
                ? services.GetRequiredService<ApplicationPaths>().AgentCheckpointsPath
                : null,
            services.GetService<ObjectStore>()));
        builder.Services.AddSingleton(configurationFile);
        builder.Services.AddSingleton(_ => fileProvider);
        builder.Services.AddSingleton(fileErrors);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(applicationPaths);
        builder.Services.AddSingleton(workspaceHome);
        builder.Services.AddSingleton(static services => new EndpointProbeStore(
            services.GetRequiredService<ApplicationPaths>().EndpointProbesPath,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => SecretStoreFactory.Create(
            services.GetRequiredService<ApplicationPaths>(),
            isCustomDataRoot,
            secretsOptions,
            services.GetService<ILoggerFactory>()?.CreateLogger("Maieutics.Secrets")));
        builder.Services.AddSingleton(static services => new ApiKeySecretStore(
            services.GetRequiredService<ISecretStore>()));
        builder.Services.AddSingleton(static services => new ChatGptAccountMetadataStore(
            services.GetRequiredService<ApplicationPaths>().ChatGptAccountsPath,
            services.GetService<ILoggerFactory>()?.CreateLogger<ChatGptAccountMetadataStore>()));
        builder.Services.AddSingleton(static services => new ChatGptAuthService(
            services.GetRequiredService<ISecretStore>(),
            services.GetRequiredService<ChatGptAccountMetadataStore>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetService<ILoggerFactory>()?.CreateLogger<ChatGptAuthService>()));
        builder.Services.AddSingleton<IConfiguredChatClientFactory, OpenAiChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, ChatGptChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, AnthropicChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, GeminiChatClientFactory>();
        builder.Services.AddSingleton<IConfiguredChatClientFactory, PluginModelProviderFactory>();
        builder.Services.AddSingleton<PermissionOverrideRegistry>();
        builder.Services.AddSingleton<MaieuticsRuntimeConfiguration>();
        builder.Services.AddSingleton(static services => new ProviderConfigurationService(
            services.GetRequiredService<MaieuticsConfigurationFile>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<MaieuticsRuntimeConfiguration>(),
            services.GetRequiredService<ApiKeySecretStore>(),
            services.GetService<ILoggerFactory>()?.CreateLogger<ProviderConfigurationService>()));
        // The configuration object owns the two configuration-derived layers of the overlay, so
        // it is the layer source the acquirer resolves. Without this registration the acquirer's
        // lazy lookup fails at the first acquisition — every terminal, REPL, and directive-plane
        // write path (AGENTS.md invariant 20).
        builder.Services.AddSingleton<IPermissionLayerSource>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        // The accepted preset comes from the same runtime snapshot as the permission layers, so
        // an invalid reload is rejected by the last-known-good pipeline before any acquirer reads
        // it, and the next acquisition after a valid reload observes the new tier.
        builder.Services.AddSingleton<PermissionPresetSource>(static services =>
            new PermissionPresetSource(services.GetRequiredService<IPermissionLayerSource>()));
        builder.Services.AddSingleton<IPermissionVariableSource>(static services =>
            services.GetRequiredService<Workspace>());
        builder.Services.AddSingleton(static services =>
            new PermissionPolicyAcquirer(
                services.GetRequiredService<IPermissionLayerSource>,
                services.GetRequiredService<IPermissionVariableSource>(),
                () => services.GetRequiredService<PermissionPresetSource>().Current));
        builder.Services.AddSingleton<IMaieuticsRuntimeConfiguration>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        builder.Services.AddSingleton<IAgentRunProfileProvider>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        builder.Services.AddSingleton<IMaieuticsMcpController>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        // The prompt face's seam (ADR 0041): without this registration the composed host
        // resolves null and /v1/prompts answers empty while every prompt reference fails
        // with agent_configuration_error — the resource face avoids the trap by resolving
        // the concrete type; the seam gets the explicit registration.
        builder.Services.AddSingleton<IMcpPromptServerSource>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        builder.Services.AddSingleton(Workspace.Create(workspaceHome));
        builder.Services.AddSingleton<IMcpWorkspaceRootsSource>(static services =>
            new WorkspaceRootsSource(services.GetRequiredService<Workspace>()));
        builder.Services.AddSingleton(denoReplOptions);
        builder.Services.AddSingleton(terminalOptions);
        builder.Services.AddSingleton(skillsOptions);
        builder.Services.AddSingleton<ITerminalProcessFactory, LocalTerminalProcessFactory>();
        // ADR 0018 Phase 5: every consumer acquires its effective policy per owning scope from
        // the full four-layer path (built-in baseline, Maieutics:Permissions defaults, the
        // workspace permissions.json profile, and the in-memory session override registry);
        // denials win and the variable table expands configuration patterns at acquisition.
        builder.Services.AddSingleton<TerminalRegistry>();
        builder.Services.AddSingleton<TerminalFunctions>();
        builder.Services.AddSingleton(static _ => new WebFetchClient());
        builder.Services.AddSingleton(static services => new WebFetchFunctions(
            services.GetRequiredService<WebFetchClient>(),
            services.GetRequiredService<PermissionPolicyAcquirer>()));
        // One shared HTTP client for every custom resource bridge; per-provider request
        // timeouts live in the provider, so the client itself never cuts a stream short.
        builder.Services.AddSingleton<HttpClient>(static _ => new HttpClient(
            new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
        {
            Timeout = Timeout.InfiniteTimeSpan
        });
        builder.Services.AddSingleton<ResourceRegistry>(static services => new ResourceRegistry(
            BuildResourceProviders(services)));
        // The skill catalog owns one watcher per declared root and disposes with the host
        // (IAsyncDisposable singleton); the resource plane and the profile decorator share
        // this one instance.
        builder.Services.AddSingleton(static services => Skills.SkillCatalog.Create(
            ComposeSkillRoots(services),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<Skills.SkillCatalog>>(), includeBuiltIns: true));
        builder.Services.AddSingleton(resourceProviderOptions);
        builder.Services.AddSingleton(static services => new ResourceFunctions(
            services.GetRequiredService<ResourceRegistry>()));
        builder.Services.AddSingleton<FrontendDenoReplPresentationRouter>();
        builder.Services.AddSingleton<IDenoReplPresentationRouter>(static services =>
            services.GetRequiredService<FrontendDenoReplPresentationRouter>());
        // The process-sandbox seam (ADR 0045): one policy implementation answers every spawn a
        // Deno child requests through the polyfill — the run gate, the policy environment, and
        // the platform sandbox derived from the same effective policy.
        var processSandboxMode = processSandboxOptions.Mode switch
        {
            MaieuticsProcessSandboxMode.Off => Processes.ProcessSandboxMode.Off,
            MaieuticsProcessSandboxMode.Require => Processes.ProcessSandboxMode.Require,
            _ => Processes.ProcessSandboxMode.Prefer
        };
        builder.Services.AddSingleton<Processes.ProcessExecution>();
        builder.Services.AddSingleton<Processes.ProcessSpawnFunctions>(static services =>
            new Processes.ProcessSpawnFunctions(
                services.GetRequiredService<Processes.ProcessExecution>(),
                services.GetRequiredService<PermissionPolicyAcquirer>(),
                services.GetRequiredService<Workspace>()));
        builder.Services.AddSingleton<MaieuticsCommandExecutor>(static services => new MaieuticsCommandExecutor(
            services.GetRequiredService<MaieuticsAgentSessionManager>(),
            services.GetService<IMaieuticsRuntimeConfiguration>(),
            services.GetRequiredService<Workspace>(),
            services.GetRequiredService<MaieuticsStatusProvider>(),
            services.GetService<IMaieuticsMcpController>(),
            services.GetService<PluginHostManager>(),
            // The %permissions family sets and renders the session override layer (ADR 0018
            // Phase 5) — the reachable setter this surface was always meant to be.
            services.GetRequiredService<PermissionOverrideRegistry>(),
            services.GetRequiredService<PermissionPolicyAcquirer>(),
            services.GetService<ChatGptAuthService>()));
        builder.Services.AddSingleton<ReplControlSessionRegistry>();
        var controlSocketPath = ReplControlHost.CreateSocketPath();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            if (OperatingSystem.IsWindows())
                // .NET 10 rejects dynamic-port binding on `localhost` (both loopback addresses);
                // bind IPv4 loopback explicitly so Kestrel can choose an ephemeral port.
                options.Listen(IPAddress.Loopback, 0, listenOptions => { listenOptions.Protocols = HttpProtocols.Http1; });
            else
                options.ListenUnixSocket(controlSocketPath,
                    listenOptions => { listenOptions.Protocols = HttpProtocols.Http1; });
        });
        builder.Services.AddSingleton<ReplControlCredentialRegistry>();
        builder.Services.AddSingleton<ReplEvalWebSocketHost>();
        builder.Services.AddSingleton<ReplOutputWebSocketHost>();
        var discoveryFile = builder.Configuration["Maieutics:Frontend:DiscoveryFile"];
        var frontendOptions = builder.Configuration.GetValue<bool>("Maieutics:Frontend:Browser")
            ? FrontendOptions.CreateBrowser(discoveryFile)
            : FrontendOptions.Create(discoveryFile);
        var protectedProcessPaths = new[]
        {
            configurationFile.Required ? configurationFile.Path : null,
            frontendOptions.DiscoveryFile,
            OperatingSystem.IsWindows() ? null : controlSocketPath
        }.OfType<string>().Select(Path.GetFullPath).ToArray();
        builder.Services.AddSingleton<Processes.IProcessSandboxPolicy>(services =>
            new Processes.PolicyProcessSandboxPolicy(processSandboxMode,
                bubblewrapPath: processSandboxOptions.BubblewrapPath,
                readMode: processSandboxOptions.ReadMode,
                protectedPaths: protectedProcessPaths,
                optionalProtectedPaths: Processes.ProcessReadProtection.CaptureOptional(
                    [applicationPaths.AgentRoot, applicationPaths.PluginDataRoot, applicationPaths.PluginApprovalsPath,
                        applicationPaths.CredentialsRoot, applicationPaths.SecretsRoot,
                        applicationPaths.OutputRendererStagingRoot, applicationPaths.RuntimeRoot,
                        configurationFile.Required ? null : configurationFile.Path],
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
                    Environment.GetEnvironmentVariable("SSH_AUTH_SOCK")),
                // The registered project roots are kernel-owned mount targets; the sandbox
                // trusts their spelling so a symlinked ancestor cannot drop their grant.
                trustedProjectRoots: () => WorkspacePermissionSurface.MountedProjectRoots(
                    services.GetRequiredService<Workspace>().Capture()),
                buildCachePaths: processSandboxOptions.BuildCachePaths,
                workspaceRoot: () => services.GetRequiredService<Workspace>().Capture().RootPath));
        builder.Services.AddSingleton(frontendOptions);
        builder.Services.AddSingleton<BrowserFrontend>();
        if (frontendOptions.Enabled)
            // Registered after the control listener so the Windows control-address probe keeps
            // observing the control listener first when two TCP addresses exist.
            builder.WebHost.ConfigureKestrel(options => options.Listen(
                IPAddress.Loopback,
                frontendOptions.Port,
                listenOptions => { listenOptions.Protocols = HttpProtocols.Http1; }));
        builder.Services.AddSingleton(static services => new FrontendCommRouter(async (sessionId, message, cancellationToken) =>
            await services.GetRequiredService<ReplControlHost>()
                .PushCommMessageAsync(sessionId, message, cancellationToken)
                .ConfigureAwait(false)));
        builder.Services.AddSingleton(CreateFrontendSessionService);
        builder.Services.AddSingleton<IFrontendSessionFramePublisher>(static services =>
            services.GetRequiredService<FrontendSessionService>());
        builder.Services.AddSingleton<FrontendFormModelHost>(static services => new FrontendFormModelHost(
            services.GetRequiredService<FrontendCommRouter>(),
            services.GetRequiredService<IFrontendSessionFramePublisher>()));
        builder.Services.AddSingleton<FrontendElicitationPresenter>(static services =>
            new FrontendElicitationPresenter(
                services.GetRequiredService<IFrontendSessionFramePublisher>(),
                services.GetRequiredService<FrontendFormModelHost>(),
                services.GetRequiredService<AgentRequestRegistry>()));
        // Tool approval (the gate the Agent runtime consults before a tool call executes).
        // Registered unconditionally: without a frontend the gate's publish finds no live
        // stream and denies, so a headless host never silently executes an unapproved call.
        // The wait budget is a live holder so an accepted configuration reload applies to the
        // next approval request without restarting the process.
        builder.Services.AddSingleton(static services =>
            new ToolApprovalWaitTimeout(
                ToolApprovalWaitTimeout.Read(services.GetRequiredService<IConfiguration>())));
        builder.Services.AddSingleton<FrontendToolApprovalPresenter>(static services =>
            new FrontendToolApprovalPresenter(
                services.GetRequiredService<IFrontendSessionFramePublisher>(),
                services.GetRequiredService<ILogger<FrontendToolApprovalPresenter>>(),
                waitTimeoutSource: services.GetRequiredService<ToolApprovalWaitTimeout>(),
                requests: services.GetRequiredService<AgentRequestRegistry>(),
                memory: services.GetRequiredService<AgentToolApprovalMemory>()));
        // The session-scoped "always allow" memory outlives individual runs.
        builder.Services.AddSingleton<AgentToolApprovalMemory>();
        // The same presenter is the child-scope registry the spawn paths register into, so an
        // approval raised inside a subagent presents on the owning session's stream.
        builder.Services.AddSingleton<IAgentChildScopeRegistry>(static services =>
            services.GetRequiredService<FrontendToolApprovalPresenter>());
        // The IDE capability bridge (ADR 0042 stage A): per-socket announcements back the
        // profile gate, and the registry correlates ide.request payloads with their
        // /v1/agent/ide answers. Registered unconditionally so a host without a frontend
        // simply never sees an announcing socket (the family stays out of every profile).
        builder.Services.AddSingleton<FrontendIdeSockets>();
        builder.Services.AddSingleton<IIdeFrontendGate>(static services =>
            services.GetRequiredService<FrontendIdeSockets>());
        builder.Services.AddSingleton<IdeRequestRegistry>();
        builder.Services.AddSingleton<IdeDebugTools>();
        builder.Services.AddSingleton<IdeFunctions>(static services => new IdeFunctions(
            services.GetRequiredService<Workspace>(),
            services.GetRequiredService<IdeRequestRegistry>(),
            services.GetRequiredService<IIdeFrontendGate>(),
            services.GetRequiredService<WorkspaceEditFunctions>(),
            services.GetRequiredService<FrontendIdeSockets>()));
        builder.Services.AddSingleton<IWorkspaceSavePreparation>(static services =>
            services.GetRequiredService<IdeFunctions>());
        builder.Services.AddSingleton(static services => new IdeToolFamily(
            [
                .. services.GetRequiredService<IdeFunctions>().Functions,
                .. services.GetRequiredService<IdeDebugTools>().Functions,
            ],
            services.GetRequiredService<IIdeFrontendGate>()));
        // The workspace file-system bridge (ADR 0042 stage F, decision 12): when an
        // announcing frontend is live, the workspace tools' I/O forwards to the elected
        // authority through this seam; with no frontend the acquire is null and the
        // tools keep their local pinned-walk behavior.
        builder.Services.AddSingleton<FrontendWorkspaceBridge>();
        builder.Services.AddSingleton<IWorkspaceIoBridge>(static services =>
            services.GetRequiredService<FrontendWorkspaceBridge>());
        builder.Services.AddSingleton<WorkspaceBridgeFunctions>(static services =>
            new WorkspaceBridgeFunctions(
                services.GetRequiredService<Workspace>(),
                services.GetRequiredService<IWorkspaceIoBridge>(),
                services.GetRequiredService<PermissionPolicyAcquirer>(),
                // Broker parity for the script surface: judge against the session's cached
                // REPL policy when one exists (the same snapshot its child resolves through).
                services.GetRequiredService<ReplOwnerPolicyCache>().TryGet,
                services.GetRequiredService<InstructionSurfaceRegistry>()));
        // Deferred: resolving the real presenter here would close a construction cycle
        // back into MaieuticsRuntimeConfiguration (it consumes IMcpElicitationPresenter).
        builder.Services.AddSingleton<IMcpElicitationPresenter>(static services =>
            new DeferredElicitationPresenter(services));
        // Same cycle for the approval gate: the runtime configuration builds it into every run
        // profile, and the presenter depends on the session service that depends back on the
        // configuration. Registered as the gate the Agent runtime sees.
        builder.Services.AddSingleton<DeferredToolApprovalGate>();
        builder.Services.AddSingleton<IAgentToolApprovalGate>(static services =>
            services.GetRequiredService<DeferredToolApprovalGate>());
        builder.Services.AddSingleton<Processes.IProcessExecutionApproval>(static services =>
            services.GetRequiredService<DeferredToolApprovalGate>());
        builder.Services.AddSingleton<FrontendTurnQueue>();
        builder.Services.AddSingleton<FrontendPluginSurfaceAdapter>();
        builder.Services.AddSingleton<IFrontendPluginSurface>(static services =>
            services.GetRequiredService<FrontendPluginSurfaceAdapter>());
        builder.Services.AddSingleton<FrontendManagement>();
        builder.Services.AddSingleton<IFrontendPluginManagement>(static services =>
            services.GetRequiredService<FrontendPluginSurfaceAdapter>());
        builder.Services.AddSingleton<FrontendHost>();
        builder.Services.AddSingleton<FrontendOutputRenderer>();
        builder.Services.AddSingleton<ISearchTextProjector, SearchTextProjector>();
        builder.Services.AddHostedService<FrontendHostedService>();
        if (OperatingSystem.IsWindows())
            builder.Services.AddSingleton<IWindowsPipeBootstrap>(static services =>
                OperatingSystem.IsWindows() ? CreateWindowsBootstrap(services) : throw new UnreachableException()
            );

        builder.Services.AddSingleton<DenoModuleCache>();
        builder.Services.AddSingleton<PluginHostModule>();
        // MAIEUTICS_PLUGINS_ROOT relocates the plugin workspace and MAIEUTICS_PLUGIN_APPROVALS
        // the approval registry (portable setups and test isolation); the defaults stay under
        // the roaming application-data Maieutics directory.
        var pluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT") is
        { } configuredPluginsRoot and not { Length: 0 }
            ? Path.GetFullPath(configuredPluginsRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Maieutics",
                "plugins");
        var pluginApprovalsPath = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS") is
        { } configuredApprovals and not { Length: 0 }
            ? Path.GetFullPath(configuredApprovals)
            : applicationPaths.PluginApprovalsPath;
        builder.Services.AddSingleton(services => new PluginHostManager(
            pluginsRoot,
            services.GetRequiredService<ApplicationPaths>().PluginDataRoot,
            controlSocketPath,
            services.GetRequiredService<DenoReplOptions>(),
            services.GetRequiredService<PluginHostModule>(),
            services.GetRequiredService<ReplControlSessionRegistry>(),
            services.GetRequiredService<ILogger<PluginHostManager>>(),
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetService<IMcpWorkspaceRootsSource>(),
            services.GetService<IMcpElicitationPresenter>(),
            services.GetService<DenoPermissionBroker>(),
            pluginApprovalsPath,
            services.GetService<Skills.SkillCatalog>(),
            BuildPluginManifestVariables(services, pluginsRoot),
            () => services.GetRequiredService<Workspace>().RootPath,
            new PluginWorkspaceCapabilities(
                services.GetRequiredService<Workspace>(),
                services.GetRequiredService<PermissionPolicyAcquirer>()),
            includeBuiltInPlugins: true,
            windowsPipeBootstrap: OperatingSystem.IsWindows()
                ? services.GetRequiredService<IWindowsPipeBootstrap>()
                : null,
            modelCapabilities: new PluginModelCapabilities(
                () => services.GetService<IMaieuticsRuntimeConfiguration>()),
            sessionCapabilities: new PluginSessionCapabilities(
                () => services.GetService<MaieuticsAgentSessionManager>(),
                () => services.GetService<IMaieuticsRuntimeConfiguration>()),
            memoryCapabilities: new PluginMemoryCapabilities(
                services.GetService<MemoryStore>())));
        // The host manager is the kernel-facing REPL policy registrar (ADR 0020 decision 1): the
        // session factory pre-caches a REPL's policy through it before the host derives the REPL.
        builder.Services.AddSingleton<IReplPolicyRegistrar>(static services =>
            services.GetRequiredService<PluginHostManager>());
        builder.Services.AddSingleton<ISystemPromptSource>(static services =>
            services.GetRequiredService<PluginHostManager>());
        builder.Services.AddSingleton(services => new InstructionSurfaceRegistry(
            () => services.GetRequiredService<PluginHostManager>().GetInstructionSurfacePatterns()));
        builder.Services.AddHostedService(static services => services.GetRequiredService<PluginHostManager>());
        builder.Services.AddSingleton(services =>
        {
            var controlHost = new ReplControlHost(
                controlSocketPath,
                services.GetRequiredService<ReplControlSessionRegistry>(),
                services.GetRequiredService<ILogger<ReplControlHost>>(),
                scriptTools:
                [
                    .. services.GetRequiredService<WorkspaceFunctions>().Functions,
                    .. services.GetRequiredService<WorkspaceEditFunctions>().Functions,
                    .. services.GetRequiredService<ResourceFunctions>().Functions,
                    .. services.GetRequiredService<TerminalFunctions>().Functions,
                    .. services.GetRequiredService<IdeFunctions>().Functions,
                    .. services.GetRequiredService<IdeDebugTools>().Functions,
                    .. services.GetRequiredService<WorkspaceBridgeFunctions>().Functions,
                    // Off mode leaves Deno.Command on the native permission path. Once
                    // armed, the REPL requires the kernel tool for every process start.
                    .. (processSandboxMode == Processes.ProcessSandboxMode.Off
                        ? []
                        : services.GetRequiredService<Processes.ProcessSpawnFunctions>().Functions)
                ],
                pluginHosts: services.GetRequiredService<PluginHostManager>(),
                credentials: services.GetRequiredService<ReplControlCredentialRegistry>(),
                windowsPipeBootstrap: OperatingSystem.IsWindows()
                    ? services.GetRequiredService<IWindowsPipeBootstrap>()
                    : null,
                commFrontendSink: frontendOptions.Enabled
                    ? (sessionId, message, cancellationToken) =>
                        services.GetRequiredService<FrontendCommRouter>()
                            .AcceptFromReplAsync(sessionId, message, cancellationToken)
                    : null,
                resources: services.GetRequiredService<ResourceRegistry>(),
                orchestration: CreateModelOrchestrationSurface(services));

            // Plugin capability calls execute kernel script tools through the same
            // invocation path the control bus uses; the manager is resolved lazily so
            // wiring stays side-effect free at registration time.
            services.GetRequiredService<PluginHostManager>().CapabilityExecutor =
                (tool, arguments, cancellationToken) =>
                    controlHost.InvokeScriptToolAsync(tool, arguments, cancellationToken);

            // Plugin UI frames (ADR 0038 stage 3) cross the Plugins→Frontend boundary
            // here: publish into the foreground session's comm plane with the plugin as
            // the uplink owner (routed back to its UiEvent export). The router resolves
            // lazily per frame: resolving it here would recurse back into this
            // ReplControlHost factory (its own factory resolves the control host).
            var pluginUiManager = services.GetRequiredService<PluginHostManager>();
            pluginUiManager.FormToolExecutor = (tool, arguments, session, token) =>
                controlHost.InvokeFormToolAsync(tool, arguments, session, token);
            pluginUiManager.UiFrameSink = (pluginId, frame, cancellationToken) =>
            {
                // Frontend comm and sessions are unconditionally registered when the
                // frontend is enabled; the sink exists only in that composition.
                var pluginUiCommRouter = services.GetRequiredService<FrontendCommRouter>();
                var pluginUiSessions = services.GetRequiredService<FrontendSessionService>();
                return PublishPluginUiFrameAsync(
                    pluginUiManager,
                    pluginUiCommRouter,
                    pluginUiSessions.DescribeSession().Id,
                    pluginUiSessions,
                    pluginId,
                    frame,
                    cancellationToken);
            };

            return controlHost;
        });
        builder.Services.AddSingleton<DenoReplModule>();
        builder.Services.AddSingleton<DenoPermissionBroker>(static services =>
            DenoPermissionBroker.Create(services.GetRequiredService<ILogger<DenoPermissionBroker>>()));
        // Owner-keyed REPL policy snapshot: the IDE workspace bridge judges script calls
        // against exactly the policy the broker holds for the session's REPL child.
        builder.Services.AddSingleton<ReplOwnerPolicyCache>();
        // The polyfill's arming signal (ADR 0045): the mode string rides the child env.
        var processSandboxSignal = processSandboxMode switch
        {
            Processes.ProcessSandboxMode.Prefer => "prefer",
            Processes.ProcessSandboxMode.Require => "require",
            _ => null
        };
        builder.Services.AddSingleton<IDenoReplSessionFactory>(services =>
            new LocalDenoReplSessionFactory(
                services.GetRequiredService<DenoReplOptions>(),
                services.GetRequiredService<ReplControlHost>(),
                services.GetRequiredService<DenoReplModule>(),
                services.GetRequiredService<ReplEvalWebSocketHost>(),
                services.GetRequiredService<ReplOutputWebSocketHost>(),
                services.GetRequiredService<ReplControlSessionRegistry>(),
                services.GetRequiredService<ReplControlCredentialRegistry>(),
                services.GetRequiredService<ILogger<DenoReplProcess>>(),
                services.GetRequiredService<DenoPermissionBroker>(),
                services.GetRequiredService<PermissionPolicyAcquirer>(),
                services.GetRequiredService<Workspace>(),
                services.GetService<PluginHostManager>(),
                services.GetService<IReplPolicyRegistrar>(),
                services.GetRequiredService<ReplOwnerPolicyCache>(),
                restrictNativeRun: processSandboxMode != Processes.ProcessSandboxMode.Off,
                processSandboxMode: processSandboxSignal));
        builder.Services.AddSingleton(static services =>
            new DenoReplRegistry(
                services.GetRequiredService<Workspace>(),
                services.GetRequiredService<DenoReplOptions>(),
                services.GetRequiredService<IDenoReplSessionFactory>(),
                services.GetRequiredService<IDenoReplPresentationRouter>(),
                services.GetRequiredService<ILogger<DenoReplSession>>(),
                // The display object store exists only when Agent persistence does (the
                // /v1/objects route shares its root); without it the collector keeps the
                // drop-binary-mime fallback instead of violating invariant 26.
                services.GetService<IReplDisplayObjectStore>(),
                services.GetRequiredService<ReplOwnerPolicyCache>()));
        builder.Services.AddSingleton<DenoReplFunctions>();
        builder.Services.AddHostedService<DenoReplShutdownHostedService>();
        builder.Services.AddHostedService<DenoModuleGraphWarmer>();
        builder.Services.AddSingleton(static services =>
            new WorkspaceFunctions(
                services.GetRequiredService<Workspace>(),
                resources: services.GetRequiredService<ResourceRegistry>(),
                bridge: services.GetRequiredService<IWorkspaceIoBridge>(),
                // The model read surface enforces the session's read policy (workspace-root
                // baseline minus configuration denials); without the acquirer the tools keep
                // the legacy containment-only posture.
                acquirer: services.GetRequiredService<PermissionPolicyAcquirer>(),
                imageStore: services.GetService<IAgentObjectStore>()));
        builder.Services.AddSingleton(static services => new MemoryStore(
            services.GetRequiredService<ApplicationPaths>().AgentMemoryPath,
            () => services.GetService<Workspace>()?.RootPath));
        builder.Services.AddSingleton(static services =>
            new MemoryFunctions(services.GetRequiredService<MemoryStore>()));
        builder.Services.AddSingleton(static services =>
            new WorkspaceEditFunctions(
                services.GetRequiredService<Workspace>(),
                // The instruction-surface write gate (ADR 0032) reads the session's effective
                // write policy; without the acquirer the gate stays dormant and model-initiated
                // writes to AGENTS.md/.agents would inherit the legacy containment-only posture.
                acquirer: services.GetRequiredService<PermissionPolicyAcquirer>(),
                bridge: services.GetRequiredService<IWorkspaceIoBridge>(),
                checkpoints: services.GetRequiredService<WorkspaceCheckpointStore>(),
                instructionSurfaces: services.GetRequiredService<InstructionSurfaceRegistry>()));
        builder.Services.AddSingleton<SubagentEventBuffer>();
        builder.Services.AddSingleton<AgentRequestRegistry>();
        // The task-plane tools share the built-in task:// provider instance that the resource
        // registry composes; the concrete type is not otherwise registered.
        builder.Services.AddSingleton<TaskResourceProvider>(static services =>
            (TaskResourceProvider)services.GetRequiredService<ResourceRegistry>()
                .Providers.Single(provider => provider.Id == TaskResourceProvider.Scheme));
        builder.Services.AddSingleton<PromptCompositionReportStore>();
        builder.Services.AddSingleton(static services =>
            new SubagentProfileRegistry(
                () => services.GetService<PluginHostManager>(),
                () => services.GetService<IMaieuticsRuntimeConfiguration>(),
                services.GetService<ILogger<SubagentProfileRegistry>>()));
        builder.Services.AddSingleton(static services =>
            new AgentSubagentFunctions(
                services.GetRequiredService<TaskResourceProvider>(),
                services.GetRequiredService<PermissionOverrideRegistry>(),
                // Deferred: the registry is the frontend presenter, which reaches back into
                // this tool list through the run-profile provider. Resolving per spawn breaks
                // the construction cycle without changing the registration.
                services.GetService<IAgentChildScopeRegistry>,
                services.GetRequiredService<AgentRequestRegistry>(),
                services.GetRequiredService<SubagentProfileRegistry>()));
        builder.Services.AddSingleton<AgentPlanStore>();
        builder.Services.AddSingleton(static services =>
            new PlanFunctions(services.GetRequiredService<AgentPlanStore>()));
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
        builder.Services.AddSingleton(CreateAgentSessionManager);
        builder.Services.AddSingleton<IAgentSession>(static services =>
            services.GetRequiredService<MaieuticsAgentSessionManager>());
        builder.Services.AddSingleton<MaieuticsStatusProvider>();
        builder.Services.AddHostedService<MaieuticsRuntimeReadinessHostedService>();
        return builder;
    }

    public static WebApplication CreateApplication(
        string[] args,
        Action<WebApplicationBuilder>? configure = null)
    {
        var builder = CreateApplicationBuilder(args);
        configure?.Invoke(builder);
        var application = builder.Build();
        var controlHost = application.Services.GetRequiredService<ReplControlHost>();
        var evalHost = application.Services.GetRequiredService<ReplEvalWebSocketHost>();
        var outputHost = application.Services.GetRequiredService<ReplOutputWebSocketHost>();
        // Terminate eval and output connections before Kestrel begins its shutdown window so
        // upgraded WebSocket requests finish immediately instead of blocking the shutdown timeout.
        application.Lifetime.ApplicationStopping.Register(evalHost.BeginShutdown);
        application.Lifetime.ApplicationStopping.Register(outputHost.BeginShutdown);
        var frontendOptions = application.Services.GetRequiredService<FrontendOptions>();
        if (frontendOptions.Enabled)
        {
            // Map the frontend first: its bearer middleware then runs ahead of the control
            // bus's peer-identity middleware, which only guards its own paths.
            application.Services.GetRequiredService<FrontendHost>().MapEndpoints(application);
            if (frontendOptions.BrowserEnabled)
                application.Services.GetRequiredService<BrowserFrontend>().MapEndpoints(application);
        }

        if (OperatingSystem.IsWindows())
            application.Lifetime.ApplicationStarted.Register(() =>
            {
                var addresses = application.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>();
                var address = addresses?.Addresses.FirstOrDefault();
                if (address is not null && Uri.TryCreate(address, UriKind.Absolute, out var uri))
                {
                    var boundAddress = $"{uri.Host}:{uri.Port}";
                    controlHost.SetControlAddress(boundAddress);
                    application.Services.GetRequiredService<IWindowsPipeBootstrap>().SetControlAddress(boundAddress);
                }
            });

        application.Services.GetRequiredService<ReplEvalWebSocketHost>().MapEndpoint(application);
        application.Services.GetRequiredService<ReplOutputWebSocketHost>().MapEndpoint(application);
        controlHost.MapEndpoints(application);
        return application;
    }

    /// <summary>Composes the manifest variable table (ADR 0018 §4) the plugin system
    /// expands trigger and skill-root patterns against: env from the process, var.* from
    /// the fixed data/plugins roots plus the live workspace source. Built once for the
    /// plugin host manager; plugins never build their own table.</summary>
    private static VariableTable BuildPluginManifestVariables(
        IServiceProvider services,
        string pluginsRoot)
    {
        var paths = services.GetRequiredService<ApplicationPaths>();
        return new VariableTable(
            services.GetRequiredService<IPermissionVariableSource>(),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["var.dataDir"] = paths.DataRoot,
                ["var.pluginsDir"] = pluginsRoot
            });
    }

    /// <summary>Composes the resource plane in resolution order: the built-in workspace
    /// provider, the built-in task:// provider over terminal one-shots (ADR 0028), custom
    /// config-declared bridges, then the MCP resource provider whose catalog source resolves
    /// lazily (the runtime configuration is still being built when this registration runs;
    /// ADR 0026).</summary>
    private static IReadOnlyList<IResourceProvider> BuildResourceProviders(IServiceProvider services)
    {
        var options = services.GetRequiredService<ResourceProviderOptions>();
        var client = services.GetRequiredService<HttpClient>();
        var providers = new List<IResourceProvider>
        {
            new WorkspaceResourceProvider(services.GetRequiredService<Workspace>()),
            new TaskResourceProvider(
            [
                new TerminalTaskResourceSource(services.GetRequiredService<TerminalRegistry>()),
                CreateAgentTaskResourceSource(services)
            ]),
            new McpResourceProvider(services.GetRequiredService<MaieuticsRuntimeConfiguration>),
            new Skills.SkillResourceProvider(services.GetRequiredService<Skills.SkillCatalog>()),
            new MemoryResourceProvider(services.GetRequiredService<MemoryStore>())
        };
        if (services.GetService<IAgentObjectStore>() is { } objectStore)
            providers.Add(new AgentObjectResourceProvider(objectStore));
        foreach (var custom in options.CustomProviders)
            providers.Add(new HttpBridgeResourceProvider(client, custom));

        providers.Add(new PluginResourceProvider(() => services.GetRequiredService<PluginHostManager>(),
            () => services.GetRequiredService<ResourceRegistry>()));
        return providers;
    }

    /// <summary>Resolves the declared skill roots (ADR 0039): the workspace root's
    /// <c>.agents/skills</c> and the user profile's <c>~/.agents/skills</c>, each overridable
    /// and both disabled when discovery is off. The user source is skipped when the platform
    /// profile path is unresolvable rather than failing startup.</summary>
    private static IEnumerable<(Skills.SkillSource Source, string RootDirectory)> ComposeSkillRoots(
        IServiceProvider services)
    {
        var options = services.GetRequiredService<Skills.SkillsOptions>();
        if (!options.Enabled) yield break;

        var workspaceRoot = options.WorkspaceRoot is { Length: > 0 } workspaceConfigured
            ? workspaceConfigured
            : Path.Combine(services.GetRequiredService<Workspace>().RootPath, ".agents", "skills");
        yield return (Skills.SkillSource.Workspace, workspaceRoot);

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (options.UserRoot is { Length: > 0 } userConfigured)
        {
            yield return (Skills.SkillSource.User, userConfigured);
        }
        else if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return (Skills.SkillSource.User, Path.Combine(userProfile, ".agents", "skills"));
        }
    }

    /// <summary>Composes the task plane's subagent source over the live session registry:
    /// snapshots, waits, and cancels resolve onto concrete sessions' subagent hosts. The
    /// session manager resolves lazily inside the delegates — resolving it eagerly here would
    /// re-enter the container while the resource registry is still being constructed (the
    /// manager's own registration resolves the same manager), deadlocking startup. A session
    /// evicted between listing and resolution reads as absent.</summary>
    private static AgentTaskResourceSource CreateAgentTaskResourceSource(IServiceProvider services)
    {
        return new AgentTaskResourceSource(
            sessionId =>
            {
                var sessionManager = services.GetRequiredService<MaieuticsAgentSessionManager>();
                try
                {
                    return sessionManager.RuntimeSession(sessionId);
                }
                catch (AgentSessionNotFoundException)
                {
                    return null;
                }
            },
            () => services.GetRequiredService<MaieuticsAgentSessionManager>().ListLiveSessionIds(),
            (sessionId, childRunId, maximumCount) => services.GetRequiredService<MaieuticsAgentSessionManager>()
                .ReadChildReports(sessionId, childRunId, maximumCount));
    }

    private static FrontendSessionService CreateFrontendSessionService(IServiceProvider services)
    {
        var runtimeConfiguration = services.GetService<IMaieuticsRuntimeConfiguration>();
        var workspace = services.GetService<Workspace>();
        return new FrontendSessionService(
            services.GetRequiredService<MaieuticsAgentSessionManager>(),
            services.GetRequiredService<MaieuticsCommandExecutor>(),
            services.GetRequiredService<FrontendDenoReplPresentationRouter>(),
            services.GetRequiredService<ILogger<FrontendSessionService>>(),
            services.GetRequiredService<ISearchTextProjector>(),
            runtimeConfiguration,
            services.GetRequiredService<MaieuticsStatusProvider>(),
            workspace is null ? null : () => workspace.RootPath,
            services.GetRequiredService<SubagentEventBuffer>(),
            services.GetService<Skills.SkillCatalog>(),
            () => services.GetService<IMcpPromptServerSource>()?.GetPromptServers() ?? [],
            services.GetService<MemoryStore>(),
            services.GetService<AgentPlanStore>());
    }

    private static MaieuticsAgentSessionManager CreateAgentSessionManager(IServiceProvider services)
    {
        var profileProvider = services.GetRequiredService<IAgentRunProfileProvider>();
        var logger = services.GetRequiredService<ILogger<MaieuticsAgentSessionManager>>();
        var paths = services.GetService<ApplicationPaths>();
        var persistence = services.GetRequiredService<MaieuticsAgentPersistenceOptions>();
        var subagents = CreateSubagentOptions(services);
        var configuration = services.GetRequiredService<IConfiguration>();
        var interactionTools = new AgentRequestFunctions(services.GetRequiredService<AgentRequestRegistry>(),
            configuration.GetValue<bool?>("Maieutics:Agent:Interaction:HumanRequests") ?? true).Tools;
        var titleMode = SessionTitleService.ValidateMode(configuration["Maieutics:Agent:Title:Mode"] ??
            (configuration.GetValue<bool?>("Maieutics:Agent:AutoTitle") == false ? "manual" : "auto"));
        // Only the stores follow the persistence decision: the profile, prompt, and tool
        // wiring is identical for an ephemeral process, and dropping any of it breaks the
        // frontend session surface and silently removes skill injection.
        string? familiesRoot = null;
        string? viewSessionsRoot = null;
        string? objectsRoot = null;
        Func<AgentSessionId, SqliteTranscriptStore>? storeFactory = null;
        IAgentObjectStore? objectStore = null;
        IObjectReclaimer? reclaimer = null;
        // Session rows stamp the workspace root current at row creation; a %workspace switch
        // stamps later sessions with the then-current root.
        var workspace = services.GetService<Workspace>();
        if (paths is not null && persistence.Enabled)
        {
            familiesRoot = paths.AgentFamiliesRoot;
            viewSessionsRoot = paths.AgentViewSessionsRoot;
            objectsRoot = paths.AgentObjectsRoot;
            storeFactory = familyId => new SqliteTranscriptStore(
                SqliteTranscriptStore.FamilyDatabasePath(paths.AgentFamiliesRoot, familyId),
                workspace is null ? null : () => workspace.RootPath);
            objectStore = services.GetService<IAgentObjectStore>();
            reclaimer = services.GetService<IObjectReclaimer>();
        }

        return new MaieuticsAgentSessionManager(
            profileProvider,
            familiesRoot,
            storeFactory,
            logger,
            objectStore,
            reclaimer,
            viewSessionsRoot,
            objectsRoot,
            services.GetService<IMaieuticsRuntimeConfiguration>(),
            subagents,
            services.GetService<Skills.SkillCatalog>(), titleMode,
            services.GetRequiredService<ISystemPromptSource>(), interactionTools,
            services.GetRequiredService<WorkspaceFunctions>().Functions.Single(static tool => tool.Name == "read_text"),
            services.GetRequiredService<MemoryStore>(),
            services.GetRequiredService<WorkspaceCheckpointStore>(),
            plans: services.GetService<AgentPlanStore>(),
            workspaceRootAccessor: () => services.GetService<Workspace>()?.RootPath,
            promptReports: services.GetService<PromptCompositionReportStore>(),
            subagentProfiles: services.GetService<SubagentProfileRegistry>());
    }

    /// <summary>Reads the composition-root subagent configuration (ADR 0030). Enabled by
    /// default at one level: a session's runs may spawn child runs, whose frames the frontend
    /// renders. An explicit <c>MaxDepth</c> wins, including zero, which disables spawning and
    /// removes the spawn context from tool calls. The display-plane event sink is the bounded
    /// buffer the frontend renders from; spawning cannot be enabled without a sink because
    /// every child run's event stream must stay consumed.</summary>
    internal static AgentSubagentOptions? CreateSubagentOptions(IServiceProvider services)
    {
        var configuration = services.GetService<IConfiguration>();
        var rawDepth = configuration?["Maieutics:Agent:Subagents:MaxDepth"];
        // A malformed depth disables spawning instead of falling back to the enabled default:
        // an operator who tried to constrain depth must not get the opposite posture.
        var maxDepth = 1;
        if (rawDepth is not null && (!int.TryParse(rawDepth, out maxDepth) || maxDepth < 0))
            return null;
        if (maxDepth <= 0)
            return null;

        return new AgentSubagentOptions
        {
            MaxDepth = maxDepth,
            MaxChildrenPerTurn = Math.Max(
                1,
                ReadIntSetting(configuration, "Maieutics:Agent:Subagents:MaxChildrenPerTurn") ?? 4),
            EventSink = services.GetRequiredService<SubagentEventBuffer>()
        };
    }

    /// <summary>Composes the Deno model-orchestration surface (ADR 0031): spawns resolve the
    /// calling Deno process to its owning Agent session and run either as a child of that
    /// session's live run or as a detached, session-scoped child bounded by the composition
    /// root's subagent configuration.</summary>
    private static ModelOrchestrationSurface CreateModelOrchestrationSurface(IServiceProvider services)
    {
        var subagents = CreateSubagentOptions(services)
                        ?? new AgentSubagentOptions
                        {
                            MaxDepth = 1,
                            EventSink = services.GetRequiredService<SubagentEventBuffer>()
                        };
        // Everything resolves lazily at request time: eager resolution here re-enters the
        // container mid-composition (the startup-deadlock class this file has seen).
        return new ModelOrchestrationSurface(
            services.GetRequiredService<MaieuticsAgentSessionManager>,
            replSessionId => services.GetRequiredService<DenoReplRegistry>()
                .TryGetOwnerSessionId(replSessionId),
            () => new AgentSessionOptions { Subagents = subagents },
            services.GetRequiredService<IReadOnlyList<AIFunction>>,
            services.GetService<PermissionOverrideRegistry>,
            () => services.GetService<SubagentProfileRegistry>())
        {
            TaskResources = services.GetRequiredService<TaskResourceProvider>
        };
    }

    /// <summary>Reads one integer setting through the string indexer: the reflection-based
    /// configuration binder is not AOT-safe on the executable's publish path.</summary>
    private static int? ReadIntSetting(IConfiguration? configuration, string key)
    {
        var raw = configuration?[key];
        return int.TryParse(raw, out var value) ? value : null;
    }

    [SupportedOSPlatform("windows")]
    private static WindowsPipeBootstrap CreateWindowsBootstrap(IServiceProvider services)
    {
        return new WindowsPipeBootstrap(
            $"maieutics-{Guid.NewGuid():N}",
            services.GetRequiredService<ReplControlSessionRegistry>(),
            services.GetRequiredService<ReplControlCredentialRegistry>(),
            services.GetRequiredService<ILogger<WindowsPipeBootstrap>>());
    }

    private static bool IsConsoleLogRequested(IConfiguration configuration)
    {
        return configuration["MAIEUTICS_CONSOLE_LOG"] is { } value &&
               (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyDictionary<string, string?> GetEnvironmentAliases()
    {
        var aliases = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        AddAlias(aliases, "MAIEUTICS_PROFILE", "Maieutics:DefaultProfile");
        AddAlias(aliases, "MAIEUTICS_PROVIDER", "Maieutics:Model:Provider");
        AddAlias(aliases, "MAIEUTICS_MODEL", "Maieutics:Model:Name");
        AddAlias(aliases, "MAIEUTICS_WORKSPACE", "Maieutics:Workspace:Root");
        AddAlias(aliases, "MAIEUTICS_OPENAI_API", "Maieutics:Sources:openai:ApiFlavor");
        AddAlias(aliases, "OPENAI_API_KEY", "Maieutics:Sources:openai:ApiKey");
        AddAlias(aliases, "OPENAI_BASE_URL", "Maieutics:Sources:openai:Endpoint");
        AddAlias(aliases, "ANTHROPIC_API_KEY", "Maieutics:Sources:anthropic:ApiKey");
        AddAlias(aliases, "ANTHROPIC_BASE_URL", "Maieutics:Sources:anthropic:Endpoint");
        return aliases;
    }

    private static void AddAlias(IDictionary<string, string?> aliases, string environmentVariable, string key)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value)) aliases.Add(key, value);
    }

    private static void ValidateInitialConfigurationFile(
        MaieuticsConfigurationFile configurationFile)
    {
        if (configurationFile.Path is not null)
        {
            if (!File.Exists(configurationFile.Path))
            {
                if (configurationFile.Required)
                    throw new FileNotFoundException("The selected Maieutics configuration file does not exist.",
                        configurationFile.Path);
            }
            else
            {
                using var stream = File.OpenRead(configurationFile.Path);
                using var _ = JsonDocument.Parse(stream);
            }
        }
    }

    /// <summary>Publishes one plugin UI frame (ADR 0038 stage 3) into the foreground
    /// session's comm plane. Open frames additionally announce the model as a display-mime
    /// presentation on the session's run stream — the same pair kernel and REPL producers
    /// ride — and a missing live stream rejects the frame (the opened comm is closed
    /// again, the worker receives a typed ui_frame_rejected).</summary>
    internal static ValueTask PublishPluginUiFrameAsync(
        PluginHostManager manager,
        FrontendCommRouter commRouter,
        string sessionIdText,
        IFrontendSessionFramePublisher framePublisher,
        string pluginId,
        PluginUiFramePayload frame,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(commRouter);
        ArgumentNullException.ThrowIfNull(frame);
        if (string.IsNullOrWhiteSpace(sessionIdText))
            throw new InvalidOperationException("No active session to publish plugin UI into.");

        var sessionId = new AgentSessionId(Guid.ParseExact(sessionIdText, "N"));
        var kind = frame.Kind switch
        {
            "open" => ReplCommKind.Open,
            "close" => ReplCommKind.Close,
            _ => ReplCommKind.Message,
        };
        var owner = kind == ReplCommKind.Open
            ? new PluginUiOwner(manager, pluginId)
            : null;
        return kind == ReplCommKind.Open
            ? PublishPluginOpenAsync(commRouter, framePublisher, sessionId, frame, owner, cancellationToken)
            : commRouter.PublishFromKernelAsync(
                sessionId.ToString(),
                new ReplCommMessage(kind, frame.CommId, frame.TargetName, frame.Data, null, []),
                owner: null,
                cancellationToken);
    }

    private static async ValueTask PublishPluginOpenAsync(
        FrontendCommRouter commRouter,
        IFrontendSessionFramePublisher framePublisher,
        AgentSessionId sessionId,
        PluginUiFramePayload frame,
        PluginUiOwner? owner,
        CancellationToken cancellationToken)
    {
        await commRouter.PublishFromKernelAsync(
            sessionId.ToString(),
            new ReplCommMessage(ReplCommKind.Open, frame.CommId, frame.TargetName, frame.Data, null, []),
            owner,
            cancellationToken).ConfigureAwait(false);

        // Announce bounded form data; no component code or registry crosses this boundary.
        JsonElement state = frame.Data is { ValueKind: JsonValueKind.Object } data &&
                            data.TryGetProperty("state", out var stateElement) &&
                            stateElement.ValueKind == JsonValueKind.Object
            ? stateElement.Clone()
            : JsonDocument.Parse("{}").RootElement.Clone();
        var announcement = new Dictionary<string, object?>
        {
            ["application/vnd.maieutics.form+json"] = new Dictionary<string, object?>
            {
                ["modelId"] = frame.CommId,
                ["version"] = 1,
                ["state"] = state,
            },
            ["text/plain"] = "Plugin form",
        };
        if (!framePublisher.TryPublishPresentation(
                sessionId,
                "repl.display",
                JsonSerializer.SerializeToElement(
                    announcement,
                    FrontendJsonContext.Default.DictionaryStringObject)))
        {
            await commRouter.PublishFromKernelAsync(
                sessionId.ToString(),
                new ReplCommMessage(ReplCommKind.Close, frame.CommId, null, null, null, []),
                owner: null,
                cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                "The session has no live run stream to announce plugin UI on.");
        }
    }

    /// <summary>Uplink owner for a plugin's UI comms (ADR 0038 stage 3): frontend events
    /// route to the plugin's registered UiEvent export through the generic host.invoke
    /// path; close frames arrive as {commId, closed: true}. A plugin without a UiEvent
    /// export (or a stopped worker) degrades silently — the worker answers typed errors
    /// through the invoke result the owner ignores.</summary>
    private sealed class PluginUiOwner(PluginHostManager manager, string pluginId) : IFrontendKernelCommOwner
    {
        public async ValueTask OnUplinkAsync(ReplCommMessage message, CancellationToken cancellationToken)
        {
            var exportName = manager.FindUiEventExport(pluginId);
            if (exportName is null) return;
            var request = new Dictionary<string, JsonElement>
            {
                ["commId"] = JsonDocument.Parse($"\"{message.CommId}\"").RootElement.Clone(),
            };
            if (message.Kind == ReplCommKind.Close)
            {
                request["closed"] = JsonDocument.Parse("true").RootElement.Clone();
            }
            else if (message.Data is { } data)
            {
                request["data"] = data.Clone();
            }

            try
            {
                await manager.InvokeExtensionPointAsync(
                    pluginId,
                    exportName,
                    ReplExtensionPointName.UiEvent,
                    JsonSerializer.SerializeToElement(
                        request,
                        ReplControlJsonContext.Default.DictionaryStringJsonElement),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A stopped or failing worker must not break the comm plane; the invoke
                // already answered typed errors on its own channel.
            }
        }
    }
}

/// <summary>
///     Binds the Frontend plugin-surface seam (ADR 0038 stage 4) to the plugin host
///     manager, translating the Plugins-side snapshot into Frontend-owned records —
///     the dependency direction stays Plugins ⅲ Frontend.
/// </summary>
internal sealed class FrontendPluginSurfaceAdapter(PluginHostManager manager) : IFrontendPluginSurface, IFrontendPluginManagement
{
    public FrontendPluginStatus[] GetStatus() => manager.ContributionsEnabled
        ? manager.ListPluginApprovals().Take(256)
            .Select(plugin =>
            {
                var (schema, settings) = manager.DescribePluginSettings(plugin.PluginId);
                return new FrontendPluginStatus(
                    plugin.PluginId, plugin.Name, plugin.State.ToString(), plugin.WorkerCount, schema, settings);
            })
            .ToArray()
        : [];

    public FrontendPluginDeclaration? Review(string pluginId)
    {
        static FrontendDeclarationItem Convert(PluginDeclarationReviewItem item) => new(item.Kind, item.Name, item.Value);
        return manager.ContributionsEnabled && manager.ReviewDeclaration(pluginId) is { } review
            ? new(review.Id, review.Name, review.State.ToString(), review.Fingerprint, review.ApprovedFingerprint,
                review.Proposed.Select(Convert).ToArray(), review.Approved?.Select(Convert).ToArray())
            : null;
    }

    public async Task ApproveAsync(string pluginId, string fingerprint, CancellationToken cancellationToken)
    {
        try
        {
            await manager.ApproveAsync(pluginId, cancellationToken, fingerprint).ConfigureAwait(false);
        }
        catch (PluginDeclarationChangedException exception)
        {
            throw new FrontendFailureException("plugin_declaration_changed", exception.Message);
        }
        catch (InvalidOperationException)
        {
            throw new FrontendFailureException("plugin_approval_unavailable", "The plugin approval could not be applied.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("plugin_approval_unavailable", "The plugin approval could not be saved.");
        }
    }

    public void SetEnabled(bool enabled) => manager.SetContributionsEnabled(enabled);

    public async Task RevokeAsync(string pluginId, CancellationToken cancellationToken)
    {
        try
        {
            await manager.RevokeAsync(pluginId, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.NotFound, "No discovered plugin matches this id.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("plugin_approval_unavailable", "The plugin approval could not be saved.");
        }
    }

    public FrontendPluginGateway? GetHttpGateway()
    {
        var gateway = manager.GetHttpGateway();
        return gateway is null
            ? null
            : new FrontendPluginGateway(gateway.Hostname, gateway.Port, gateway.Token);
    }

    public IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces()
    {
        var gateway = manager.GetHttpGateway();
        var surfaces = manager.GetPluginSurfaces(gateway);
        return
        [
            .. surfaces.Select(surface => new FrontendPluginSurfaceEntry(
                surface.Id,
                surface.Name,
                surface.ApprovalState.ToString(),
                surface.Form is null
                    ? null
                    : new FrontendUiFormState(
                        surface.Form.Title,
                        [
                            .. surface.Form.Fields
                                .Select(field => new FrontendUiFormField(
                                    field.Name,
                                    field.Label,
                                    field.Type,
                                    field.Choices
                                        ?.Select(choice => new FrontendUiFormChoice(choice.Value, choice.Label))
                                        .ToArray(),
                                    field.Required,
                                    field.Placeholder)),
                        ],
                        surface.Form.SubmitLabel,
                        surface.Form.CancelLabel),
                surface.Form?.Error,
                surface.PageUrl,
                surface.Form?.Scope,
                surface.Form?.Slots,
                surface.Form?.SubmitTool is { Length: > 0 })),
        ];
    }

    public async Task<FrontendPluginSsrFragment?> GetSsrFragmentAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken)
    {
        var fragment = await manager.GetSsrFragmentAsync(pluginId, fragmentName, cancellationToken)
            .ConfigureAwait(false);
        return fragment is null ? null : new FrontendPluginSsrFragment(fragment.Name, fragment.Source);
    }

    public async Task<FrontendPluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken)
    {
        var grant = await manager.AcquireSsrFragmentGrantAsync(pluginId, fragmentName, cancellationToken)
            .ConfigureAwait(false);
        return grant is null
            ? null
            : new FrontendPluginSsrFragmentGrant(grant.Token, grant.Source);
    }

    public ValueTask RevokeSsrFragmentGrantAsync(string token)
    {
        manager.RevokeSsrFragmentGrant(token);
        return ValueTask.CompletedTask;
    }

    public async Task<FrontendPluginActorResult> InvokePluginActorAsync(
        string grantToken,
        string routePluginId,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        CancellationToken cancellationToken)
    {
        var outcome = await manager.InvokeActorAsync(
            grantToken,
            routePluginId,
            specifier,
            actor,
            method,
            argumentCount,
            argumentsGraph,
            cancellationToken).ConfigureAwait(false);
        if (outcome.IsError)
            throw new FrontendFailureException(outcome.Code, outcome.Message);
        return new FrontendPluginActorResult(outcome.Kind, outcome.ValueGraph);
    }

    public async Task<FrontendPluginViewResponse> ChangeViewAsync(string pluginId, string sessionId, string? workspace,
        FrontendPluginViewRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await manager.ChangePluginViewAsync(pluginId, sessionId, workspace,
                request.Action, request.ViewId, request.Values, cancellationToken).ConfigureAwait(false);
            return new(outcome.ViewId, outcome.State, outcome.Result);
        }
        catch (PluginViewException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    public ValueTask PublishUiFormAsync(string pluginId, CancellationToken cancellationToken) =>
        manager.PublishUiFormAsync(pluginId, cancellationToken);
}

/// <summary>Exposes the live workspace root to MCP servers granted the roots capability
/// (ADR 0029 decision 2): every query reads the current capture, so a workspace switch
/// takes effect at the server's next query.</summary>
internal sealed class WorkspaceRootsSource(Workspace workspace) : IMcpWorkspaceRootsSource
{
    public string GetRootPath() => workspace.Capture().RootPath;
}
