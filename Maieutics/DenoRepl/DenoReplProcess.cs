using System.Diagnostics;
using System.Globalization;
using Maieutics.Agent;
using Maieutics.DenoExecution;
using Maieutics.Execution;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.DenoRepl;

internal sealed record DenoReplProcessOptions(
    string Executable,
    string MainUrl,
    string ConfigFile,
    string LockFile,
    string ModuleDirectory,
    string WorkingDirectory,
    string IpcAddress,
    string SessionId,
    int Generation,
    string ClientUrl,
    string? WindowsPipeName,
    DenoPermissionBroker Broker,
    bool AutoInstallModuleGraph = true,
    bool RestrictNativeRun = false,
    string? ProcessSandboxMode = null,
    WorkspaceSnapshot? WorkspaceSnapshot = null,
    PermissionPreset? Preset = null,
    EffectivePolicy? PreparedPolicy = null);

/// <summary>Thin adapter over <see cref="DenoRunProcess"/> for the Deno REPL child. Owns the
/// REPL-specific concerns — esbuild-wasm resolution, module-graph install, and the launch-time
/// control-channel environment — and delegates launch, drain, exit observation, and stop to the
/// shared internal Deno process module (ADR 0018 §8). The broker is the single permission
/// authority: the child launches with <c>DENO_PERMISSION_BROKER_PATH</c> and no <c>--allow-*</c>
/// flags, and the policy registered at spawn carries the control-channel and module-graph grants.</summary>
internal sealed class DenoReplProcess : IAsyncDisposable
{
    private readonly DenoRunProcess _inner;

    private DenoReplProcess(DenoRunProcess inner)
    {
        _inner = inner;
    }

    internal int ProcessId => _inner.ProcessId;

    internal Task Completion => _inner.Completion;

    internal int? ExitCode => _inner.ExitCode;

    internal Task<string> StandardError => _inner.StandardError ?? Task.FromResult(string.Empty);

    public ValueTask DisposeAsync()
    {
        return _inner.DisposeAsync();
    }

    internal static async Task<DenoReplProcess> StartAsync(
        DenoReplProcessOptions options,
        ILogger logger,
        PermissionPolicyAcquirer acquirer,
        AgentSessionId? ownerSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        var policy = options.PreparedPolicy ?? await DenoReplPolicyBuilder.BuildAsync(
                options.Executable,
                options.ModuleDirectory,
                options.WorkingDirectory,
                options.ConfigFile,
                options.LockFile,
                options.IpcAddress,
                options.WindowsPipeName,
                acquirer,
                ownerSessionId,
                logger,
                cancellationToken,
                restrictNativeRun: options.RestrictNativeRun,
                workspaceSnapshot: options.WorkspaceSnapshot,
                preset: options.Preset)
            .ConfigureAwait(false);
        if (policy is null)
        {
            if (!options.AutoInstallModuleGraph)
                throw DenoReplPolicyBuilder.CreateMissingModuleGraphException();
            await InstallModuleGraphAsync(options, cancellationToken).ConfigureAwait(false);
            policy = await DenoReplPolicyBuilder.BuildAsync(
                             options.Executable,
                             options.ModuleDirectory,
                             options.WorkingDirectory,
                             options.ConfigFile,
                             options.LockFile,
                             options.IpcAddress,
                             options.WindowsPipeName,
                             acquirer,
                             ownerSessionId,
                             logger,
                             cancellationToken,
                             restrictNativeRun: options.RestrictNativeRun,
                             workspaceSnapshot: options.WorkspaceSnapshot,
                             preset: options.Preset)
                         .ConfigureAwait(false)
                     ?? throw DenoReplPolicyBuilder.CreateMissingModuleGraphException();
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = options.Executable,
            WorkingDirectory = options.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--no-prompt");
        startInfo.ArgumentList.Add("--unstable-worker-options");
        startInfo.ArgumentList.Add($"--config={options.ConfigFile}");
        startInfo.ArgumentList.Add($"--lock={options.LockFile}");
        startInfo.ArgumentList.Add(options.MainUrl);

        startInfo.Environment.Clear();
        var environment = DenoReplEnvironment.Build(
            options.IpcAddress,
            options.SessionId,
            options.Generation,
            options.ClientUrl,
            options.WindowsPipeName,
            workspaceRoot: options.WorkingDirectory,
            processSandboxMode: options.ProcessSandboxMode);
        environment[DenoReplEnvironment.BrokerAddress] = options.Broker.Address;
        foreach (var pair in environment) startInfo.Environment[pair.Key] = pair.Value;

        // The session's live-child slot for the test process gate: acquired
        // asynchronously right before the spawn; DenoRunProcess releases it when
        // the session process's completion settles.
        var slot = await InternalDenoProcessGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        DenoRunProcess inner;
        try
        {
            inner = DenoRunProcess.Start(
                startInfo,
                InternalDenoProcessKind.DenoRepl,
                logger,
                options.Broker,
                policy,
                captureStandardError: true,
                slot: slot);
        }
        catch
        {
            slot.Dispose();
            throw;
        }
        logger.LogInformation(
            "Deno REPL session {SessionId} generation {Generation} started with pid {ProcessId}.",
            options.SessionId,
            options.Generation,
            inner.ProcessId);
        return new DenoReplProcess(inner);
    }

    internal Task StopAsync()
    {
        return _inner.StopAsync();
    }

    private static async Task InstallModuleGraphAsync(
        DenoReplProcessOptions options,
        CancellationToken cancellationToken)
    {
        // No --allow-* flags are needed: Deno loads and downloads the initial module graph
        // without consulting the permission system. The child inherits the environment and
        // Deno decides its own cache location, matching where Aves reads esbuild-wasm.
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Executable,
            WorkingDirectory = options.ModuleDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("cache");
        startInfo.ArgumentList.Add($"--config={options.ConfigFile}");
        startInfo.ArgumentList.Add($"--lock={options.LockFile}");
        startInfo.ArgumentList.Add(options.MainUrl);

        // Kill-on-cancellation: a cancelled session start must not orphan the cache child.
        var run = await DenoHelperProcess.RunAsync(
                startInfo,
                "to install the Deno REPL module graph.",
                cancellationToken)
            .ConfigureAwait(false);
        if (run.ExitCode != 0)
            throw new InvalidOperationException(
                $"Installing the Deno REPL module graph failed with exit code {run.ExitCode}. " +
                $"stderr: {run.StandardError.Trim()}");
    }
}

internal static class DenoReplEnvironment
{
    internal const string IpcAddress = "MAIEUTICS_REPL_IPC";
    internal const string SessionId = "MAIEUTICS_REPL_SESSION";
    internal const string Generation = "MAIEUTICS_REPL_GENERATION";
    internal const string ClientModule = "MAIEUTICS_REPL_CLIENT";
    internal const string PipeName = "MAIEUTICS_REPL_PIPE";
    internal const string Credential = "MAIEUTICS_REPL_CREDENTIAL";
    internal const string BrokerAddress = "DENO_PERMISSION_BROKER_PATH";
    internal const string WorkspaceRoot = "MAIEUTICS_WORKSPACE_ROOT";
    internal const string ProcessSandbox = "MAIEUTICS_PROCESS_SANDBOX";

    /// <summary>
    ///     Builds the complete REPL child environment both derivation paths use (the kernel-derived
    ///     process launch and the <c>host.repl.derive</c> payload env). The set is authoritative
    ///     (B5a): MAIEUTICS_REPL_IPC / SESSION / GENERATION / CLIENT, the inherited DENO_DIR / TMP*
    ///     cache variables, and on Windows SystemRoot + MAIEUTICS_REPL_PIPE. The kernel-derived path
    ///     adds <see cref="BrokerAddress"/> (DENO_PERMISSION_BROKER_PATH) at launch; the
    ///     host-derived path deliberately omits it — the host appends its own forwarded broker path
    ///     (B5a env contract) and never takes it from the kernel env. The workspace root
    ///     (ADR 0042 decision 12) arms the worker's fs shim for the bridge; the broker baseline
    ///     allowlists the name so Deno.env.get can read it.
    /// </summary>
    internal static Dictionary<string, string> Build(
        string ipcAddress,
        string sessionId,
        int generation,
        string clientModule,
        string? windowsPipeName,
        string? workspaceRoot = null,
        string? processSandboxMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ipcAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientModule);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [IpcAddress] = ipcAddress,
            [SessionId] = sessionId,
            [Generation] = generation.ToString(CultureInfo.InvariantCulture),
            [ClientModule] = clientModule
        };
        if (!string.IsNullOrWhiteSpace(workspaceRoot)) environment[WorkspaceRoot] = workspaceRoot;
        // The process-start polyfill's arming signal (ADR 0045): prefer/require route the
        // worker's Deno.Command spawns through the kernel launch seam; off or absent keeps
        // the native Deno permission path unchanged.
        if (!string.IsNullOrWhiteSpace(processSandboxMode)) environment[ProcessSandbox] = processSandboxMode;
        CopyEnvironment(environment, "DENO_DIR");
        CopyEnvironment(environment, "TMPDIR");
        CopyEnvironment(environment, "TMP");
        CopyEnvironment(environment, "TEMP");
        if (OperatingSystem.IsWindows())
        {
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot")
                             ?? throw new InvalidOperationException("SystemRoot is not configured.");
            environment["SystemRoot"] = systemRoot;
            environment[PipeName] = windowsPipeName
                                    ?? throw new InvalidOperationException(
                                        "The Windows named-pipe bootstrap is required for the REPL child environment.");
        }

        return environment;
    }

    private static void CopyEnvironment(Dictionary<string, string> target, string name)
    {
        if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            target[name] = value;
    }
}
