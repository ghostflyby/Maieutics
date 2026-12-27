using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Permissions;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Processes;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Probing;
using Maieutics.Secrets;
using Maieutics.Skills;
using Maieutics.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics;

public static partial class MaieuticsHost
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
        var skillsOptions = new SkillsOptions();
        builder.Configuration.GetSection(SkillsOptions.SectionName).Bind(skillsOptions);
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
        var agentPersistenceOptions = new MaieuticsAgentPersistenceOptions();
        builder.Configuration
            .GetSection($"{MaieuticsOptions.SectionName}:Agent:Persistence")
            .Bind(agentPersistenceOptions);
        builder.Services.AddSingleton(agentPersistenceOptions);
        if (agentPersistenceOptions.Enabled)
        {
            applicationPaths.EnsureAgentRoot();
            builder.Services.AddSingleton<ObjectStore>();
            builder.Services.AddSingleton<IAgentObjectStore>(static services =>
                services.GetRequiredService<ObjectStore>());
            builder.Services.AddSingleton<IObjectReclaimer>(static services =>
                services.GetRequiredService<ObjectStore>());
            builder.Services.AddSingleton<IReplDisplayObjectStore, ReplDisplayObjectStore>();
            builder.Services.AddSingleton<AgentObjectFunctions>();
            builder.Services.AddSingleton(static services =>
                new AgentObjectStoreSlot(services.GetRequiredService<ObjectStore>()));
        }
        else
        {
            builder.Services.AddSingleton(new AgentObjectStoreSlot(null));
        }

        builder.Services.AddSingleton<WorkspaceCheckpointStore>();
        builder.Services.AddSingleton(configurationFile);
        builder.Services.AddSingleton(_ => fileProvider);
        builder.Services.AddSingleton(fileErrors);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(applicationPaths);
        builder.Services.AddSingleton(static services =>
        {
            var registry = new WorkspaceRegistry(services.GetRequiredService<ApplicationPaths>());
            registry.Initialize();
            return registry;
        });
        builder.Services.AddSingleton<WorkspaceSkillCatalogRegistry>();
        builder.Services.AddSingleton<WorkspacePermissionProfileStore>();
        builder.Services.AddSingleton<AgentSessionRegistry>();
        builder.Services.AddSingleton<SessionWorkspaceRouter>();
        builder.Services.AddSingleton<IPermissionVariableSource, WorkspacePermissionVariableSource>();
        builder.Services.AddSingleton<IMcpWorkspaceRootsSource, WorkspaceRootsSource>();
        builder.Services.AddSingleton<EndpointProbeStore>();
        builder.Services.AddSingleton(services => SecretStoreFactory.Create(
            services.GetRequiredService<ApplicationPaths>(),
            isCustomDataRoot,
            secretsOptions,
            services.GetService<ILoggerFactory>()?.CreateLogger("Maieutics.Secrets")));
        builder.Services.AddSingleton<ApiKeySecretStore>();
        builder.Services.AddSingleton<ChatGptAccountMetadataStore>();
        builder.Services.AddSingleton<ChatGptAuthService>();

        // Pure configuration & layered permission plane (no runtime/plugin/provider cycles).
        builder.Services.AddSingleton<MaieuticsRuntimeConfiguration>();
        builder.Services.AddSingleton<IMaieuticsRuntimeConfiguration>(static services =>
            services.GetRequiredService<MaieuticsRuntimeConfiguration>());
        builder.Services.AddSingleton<PermissionOverrideRegistry>();
        builder.Services.AddSingleton<RuntimePermissionLayers>();
        builder.Services.AddSingleton<IPermissionLayerSource>(static services =>
            services.GetRequiredService<RuntimePermissionLayers>());
        builder.Services.AddSingleton<PermissionPresetSource>();
        builder.Services.AddSingleton<PermissionPolicyAcquirer>();

        builder.Services.AddSingleton(denoReplOptions);
        builder.Services.AddSingleton(terminalOptions);
        builder.Services.AddSingleton(skillsOptions);
        builder.Services.AddSingleton(resourceProviderOptions);
        builder.Services.AddSingleton<ITerminalProcessFactory, LocalTerminalProcessFactory>();
        builder.Services.AddSingleton<TerminalRegistry>();
        builder.Services.AddSingleton<TerminalFunctions>();
        builder.Services.AddSingleton<WebFetchClient>();
        builder.Services.AddSingleton<WebFetchFunctions>();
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
        builder.Services.AddSingleton<MemoryStore>();
        builder.Services.AddSingleton<FrontendDenoReplPresentationRouter>();
        builder.Services.AddSingleton<IDenoReplPresentationRouter>(static services =>
            services.GetRequiredService<FrontendDenoReplPresentationRouter>());

        var processSandboxMode = processSandboxOptions.Mode switch
        {
            MaieuticsProcessSandboxMode.Off => ProcessSandboxMode.Off,
            MaieuticsProcessSandboxMode.Require => ProcessSandboxMode.Require,
            _ => ProcessSandboxMode.Prefer
        };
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
        builder.Services.AddSingleton(new ControlChannelOptions(controlSocketPath));
        builder.Services.AddSingleton<ControlChannelEndpoint>();
        builder.Services.AddSingleton<ReplControlSessionRegistry>();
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
        var optionalProtectedProcessPaths = ProcessReadProtection.CaptureOptional(
            [
                applicationPaths.AgentRoot, applicationPaths.PluginDataRoot, applicationPaths.PluginApprovalsPath,
                applicationPaths.CredentialsRoot, applicationPaths.SecretsRoot,
                applicationPaths.OutputRendererStagingRoot, applicationPaths.RuntimeRoot,
                configurationFile.Required ? null : configurationFile.Path
            ],
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"));
        builder.Services.AddSingleton(new ProcessSandboxHostOptions(
            protectedProcessPaths,
            optionalProtectedProcessPaths));
        builder.Services.AddSingleton<IProcessSandboxPolicy, PolicyProcessSandboxPolicy>();
        builder.Services.AddSingleton<ProcessExecution>();
        builder.Services.AddSingleton<ProcessSpawnFunctions>();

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

        AddFrontendPlane(builder, frontendOptions);
        AddPluginPlane(builder, pluginsRoot, pluginApprovalsPath, controlSocketPath);
        AddResourcePlane(builder, resourceProviderOptions, agentPersistenceOptions.Enabled);
        AddControlAndDenoPlanes(builder, processSandboxMode);
        AddExecutionAndAgentPlane(builder);
        return builder;
    }

    public static WebApplication CreateApplication(
        string[] args,
        Action<WebApplicationBuilder>? configure = null)
    {
        var builder = CreateApplicationBuilder(args);
        configure?.Invoke(builder);
        var application = builder.Build();
        _ = application.Services.GetRequiredService<WorkspaceRegistry>();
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
                    application.Services.GetRequiredService<ControlChannelEndpoint>().SetControlAddress(boundAddress);
                    application.Services.GetRequiredService<IWindowsPipeBootstrap>().SetControlAddress(boundAddress);
                }
            });

        application.Services.GetRequiredService<ReplEvalWebSocketHost>().MapEndpoint(application);
        application.Services.GetRequiredService<ReplOutputWebSocketHost>().MapEndpoint(application);
        controlHost.MapEndpoints(application);
        return application;
    }

    private static void AddResourcePlane(
        WebApplicationBuilder builder,
        ResourceProviderOptions options,
        bool persistenceEnabled)
    {
        builder.Services.AddSingleton<ITaskResourceSource, TerminalTaskResourceSource>();
        builder.Services.AddSingleton<ITaskResourceSource, AgentTaskResourceSource>();
        builder.Services.AddSingleton<TaskResourceProvider>();

        builder.Services.AddSingleton<IResourceProvider, WorkspaceResourceProvider>();
        builder.Services.AddSingleton<IResourceProvider>(static services =>
            services.GetRequiredService<TaskResourceProvider>());
        builder.Services.AddSingleton<IResourceProvider, McpResourceProvider>();
        builder.Services.AddSingleton<IResourceProvider, SkillResourceProvider>();
        builder.Services.AddSingleton<IResourceProvider, MemoryResourceProvider>();
        if (persistenceEnabled)
            builder.Services.AddSingleton<IResourceProvider, AgentObjectResourceProvider>();
        foreach (var custom in options.CustomProviders)
            builder.Services.AddSingleton<IResourceProvider>(services =>
                new HttpBridgeResourceProvider(services.GetRequiredService<HttpClient>(), custom));
        builder.Services.AddSingleton<IResourceProvider, PluginResourceProvider>();

        builder.Services.AddSingleton<ResourceRegistry>();
        builder.Services.AddSingleton<ResourceFunctions>();
    }

    /// <summary>Composes the task plane's subagent source over the live session registry.</summary>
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

    internal static ValueTask PublishPluginUiFrameAsync(
        PluginHostManager manager,
        FrontendCommRouter commRouter,
        string sessionIdText,
        IFrontendSessionFramePublisher framePublisher,
        string pluginId,
        PluginUiFramePayload frame,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        PluginUiFramePublisher.PublishAsync(
            manager,
            commRouter,
            sessionIdText,
            framePublisher,
            pluginId,
            frame,
            workspaceRoot,
            cancellationToken);
}

/// <summary>
///     Exposes plugin management operations to the frontend through <see cref="PluginHostManager" />,
///     translating Plugins-side snapshots into Frontend-owned records.
/// </summary>
internal sealed class FrontendPluginManagement(
    PluginHostManager manager) : IFrontendPluginManagement
{
    public async Task<FrontendPluginStatus[]> GetStatusAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        await manager.ForWorkspace(workspaceRoot).EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return GetStatusCore(workspaceRoot);
    }

    private FrontendPluginStatus[] GetStatusCore(string? workspaceRoot)
    {
        var scoped = manager.ForWorkspace(workspaceRoot);
        if (!scoped.IsContributionsEnabled) return [];
        return scoped.ListPluginApprovals()
            .Take(256)
            .Select(plugin =>
            {
                var (schema, settings) = scoped.DescribePluginSettings(plugin.PluginId);
                return new FrontendPluginStatus(
                    plugin.PluginId,
                    plugin.Name,
                    plugin.State.ToString(),
                    plugin.WorkerCount,
                    schema,
                    settings,
                    plugin.Scope switch
                    {
                        PluginScope.BuiltIn => "builtin",
                        PluginScope.Workspace => "workspace",
                        _ => "user"
                    },
                    plugin.WorkspaceRoot);
            })
            .ToArray();
    }

    public async Task<FrontendPluginRecommendation[]> GetRecommendationsAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        await manager.ForWorkspace(workspaceRoot).EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return manager.ForWorkspace(workspaceRoot).GetPluginRecommendations()
            .Select(static recommendation => new FrontendPluginRecommendation(
                recommendation.Name,
                recommendation.Source,
                recommendation.Ref,
                recommendation.Rationale,
                recommendation.PluginId,
                recommendation.Installed,
                recommendation.Approved))
            .ToArray();
    }

    public async Task<FrontendPluginDeclaration?> ReviewAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        static FrontendDeclarationItem Convert(PluginDeclarationReviewItem item) => new(item.Kind, item.Name, item.Value);
        var scoped = manager.ForWorkspace(workspaceRoot);
        if (!scoped.IsContributionsEnabled) return null;
        return await scoped.ReviewDeclarationAsync(pluginId, cancellationToken).ConfigureAwait(false) is { } review
            ? new(review.Id, review.Name, review.State.ToString(), review.Fingerprint, review.ApprovedFingerprint,
                review.Proposed.Select(Convert).ToArray(), review.Approved?.Select(Convert).ToArray())
            : null;
    }

    public async Task ApproveAsync(
        string pluginId,
        string fingerprint,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.ForWorkspace(workspaceRoot)
                .ApproveAsync(pluginId, cancellationToken, fingerprint)
                .ConfigureAwait(false);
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

    public void SetEnabled(bool enabled, string? workspaceRoot) =>
        manager.ForWorkspace(workspaceRoot).SetContributionsEnabled(enabled);

    public async Task RevokeAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.ForWorkspace(workspaceRoot)
                .RevokeAsync(pluginId, cancellationToken)
                .ConfigureAwait(false);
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
}

/// <summary>
///     Binds the Frontend plugin-surface seam to the plugin host manager and view service,
///     translating the Plugins-side snapshot into Frontend-owned records.
/// </summary>
internal sealed class FrontendPluginSurface(
    PluginHostManager manager,
    PluginViewService views) : IFrontendPluginSurface
{

    public FrontendPluginGateway? GetHttpGateway()
    {
        var gateway = manager.GetHttpGateway();
        return gateway is null
            ? null
            : new FrontendPluginGateway(gateway.Hostname, gateway.Port, gateway.Token);
    }

    public IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces(string? workspaceRoot)
    {
        var scoped = manager.ForWorkspace(workspaceRoot);
        var surfaces = scoped.GetPluginSurfaces(scoped.GetHttpGateway());
        return [.. surfaces.Select(ToSurfaceEntry)];
    }

    public async Task<IReadOnlyList<FrontendPluginSurfaceEntry>> GetPluginSurfacesAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var surfaces = await manager.ForWorkspace(workspaceRoot)
            .GetPluginSurfacesAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. surfaces.Select(ToSurfaceEntry)];
    }

    public FrontendPluginSurfaceEntry? TryGetPluginSurface(string pluginId, string? workspaceRoot)
    {
        var scoped = manager.ForWorkspace(workspaceRoot);
        return scoped.TryGetPluginSurface(scoped.GetHttpGateway(), pluginId) is { } surface
            ? ToSurfaceEntry(surface)
            : null;
    }

    public async Task<FrontendPluginSurfaceEntry?> TryGetPluginSurfaceAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        return await manager.ForWorkspace(workspaceRoot)
            .TryGetPluginSurfaceAsync(pluginId, cancellationToken)
            .ConfigureAwait(false) is { } surface
            ? ToSurfaceEntry(surface)
            : null;
    }

    public bool IsPluginEndpointAccessible(string pluginId, string? workspaceRoot) =>
        manager.ForWorkspace(workspaceRoot).IsPluginEndpointAccessible(pluginId);

    public Task<bool> IsPluginEndpointAccessibleAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        manager.ForWorkspace(workspaceRoot).IsPluginEndpointAccessibleAsync(pluginId, cancellationToken);

    private static FrontendPluginSurfaceEntry ToSurfaceEntry(PluginHostManager.PluginSurfaceInfo surface) =>
        new(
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
            surface.Form?.SubmitTool is { Length: > 0 });

    public async Task<FrontendPluginSsrFragment?> GetSsrFragmentAsync(
        string pluginId,
        string fragmentName,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var fragment = await manager.ForWorkspace(workspaceRoot)
            .GetSsrFragmentAsync(pluginId, fragmentName, cancellationToken)
            .ConfigureAwait(false);
        return fragment is null ? null : new FrontendPluginSsrFragment(fragment.Name, fragment.Source);
    }

    public async Task<FrontendPluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
        string pluginId,
        string fragmentName,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var grant = await manager.ForWorkspace(workspaceRoot)
            .AcquireSsrFragmentGrantAsync(pluginId, fragmentName, cancellationToken)
            .ConfigureAwait(false);
        return grant is null
            ? null
            : new FrontendPluginSsrFragmentGrant(grant.Token, grant.Source, grant.RenderId);
    }

    public ValueTask RevokeSsrFragmentGrantAsync(string token)
    {
        manager.RevokeSsrFragmentGrant(token);
        return ValueTask.CompletedTask;
    }

    public async Task<FrontendPluginActorResult> InvokePluginActorAsync(
        string grantToken,
        string renderId,
        string routePluginId,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var outcome = await manager.ForWorkspace(workspaceRoot)
            .InvokeActorAsync(
                grantToken,
                renderId,
                routePluginId,
                specifier,
                actor,
                method,
                argumentCount,
                argumentsGraph,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome.IsError)
            throw new FrontendFailureException(outcome.Code, outcome.Message);
        return new FrontendPluginActorResult(outcome.Kind, outcome.ValueGraph);
    }

    public async Task<FrontendPluginViewResponse> ChangeViewAsync(string pluginId, string sessionId, string? workspace,
        FrontendPluginViewRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await views.ChangePluginViewAsync(pluginId, sessionId, workspace,
                request.Action, request.ViewId, request.Values, cancellationToken).ConfigureAwait(false);
            return new(outcome.ViewId, outcome.State, outcome.Result);
        }
        catch (PluginViewException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    public ValueTask PublishUiFormAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        views.PublishUiFormAsync(pluginId, workspaceRoot, cancellationToken);
}

/// <summary>Exposes a host-level workspace root only when the router wraps a single fixed
/// workspace; multi-workspace hosts bind one dedicated <see cref="FixedMcpWorkspaceRootsSource" />
/// per workspace connection instead.</summary>
internal sealed class WorkspaceRootsSource(SessionWorkspaceRouter workspaces) : IMcpWorkspaceRootsSource
{
    public string? GetRootPath() => workspaces.TryResolve(null)?.RootPath;
}
