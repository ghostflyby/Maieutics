using System.Diagnostics;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>
///     B4 (ADR 0020): the kernel pre-caches the REPL's real <c>EffectivePolicy</c> per session
///     before the host derives the REPL, and the <c>host.repl.spawned</c> report registers that
///     policy instead of the <c>Default</c> placeholder. These tests drive the pre-cache
///     (<see cref="DenoReplPolicyCache"/>, built on the shared <see cref="DenoReplPolicyBuilder"/>)
///     and observe the permission broker's verdict through a real Deno child, exactly like the B2
///     registration tests.
/// </summary>
public sealed class DenoReplPolicyCacheTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    [Fact(Timeout = 60_000)]
    public async Task PreparedPolicyGovernsTheHostDerivedReplProbe()
    {
        // The shared builder produces a real baseline policy (working-directory read grant, no
        // HOME/PATH env grants). Pre-caching it, then reporting the host-derived pid, must make
        // the broker decide per that policy — not per Default.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var registry = new ReplControlSessionRegistry();
        await using var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, NullLogger<DenoPermissionBroker>.Instance);
        var manager = CreateManager(registry, broker);
        var root = CreateProbeRoot();
        try
        {
            var policy = DenoReplPolicyBuilder.Build(
                Path.Combine(root, "modules"),
                root,
                Path.Combine(root, "deno.json"),
                Path.Combine(root, "deno.lock"),
                ControlAddressForTests(),
                Path.Combine(root, "esbuild.wasm"),
                WindowsPipeNameForTests(),
                TestPermissionPolicies.Unconfigured(),
                ownerSessionId: null);
            DenoReplPolicyCache.Cache(new PluginReplPolicyRegistrar(manager), "prepared-session", policy);

            await using var process = await StartProbeAsync(broker, root, deadline.Token);
            var outputTask = ReadProbeAsync(process, deadline.Token);
            manager.HandleHostMessage(Envelope(ReplMessageType.HostReplSpawned, new HostReplSpawnedPayload(
                "prepared-session", 1, process.Id)));

            Assert.True(registry.IsOwnedBy(process.Id, "prepared-session"));
            var output = await outputTask;
            Assert.Contains("read OK", output);
            Assert.Contains("HOME denied", output);
            Assert.Contains("PATH denied", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task PrepareAsyncPreCachesTheBuilderPolicyForTheSession()
    {
        // The session-start pre-cache path: real deno eval resolves esbuild-wasm against the
        // materialized module graph and the baseline overlay produces the policy. The report must
        // then register that policy. Environment-dependent esbuild-wasm resolution is handled
        // honestly: a resolved payload is asserted through the probe's grants, an unresolved one
        // (no network/cache) degrades explicitly — either outcome is observed via the broker.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var registry = new ReplControlSessionRegistry();
        await using var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, NullLogger<DenoPermissionBroker>.Instance);
        var manager = CreateManager(registry, broker);
        var root = CreateProbeRoot();
        using var modules = new DenoReplModule(TestApplicationPaths.DenoModuleCache, TestApplicationPaths.Default);
        try
        {
            var policy = await DenoReplPolicyCache.PrepareAsync(
                new PluginReplPolicyRegistrar(manager),
                "deno",
                modules.ModuleDirectory,
                root,
                modules.ConfigFile,
                modules.LockFile,
                ControlAddressForTests(),
                WindowsPipeNameForTests(),
                "prepared-session",
                AgentSessionId.Create(),
                TestPermissionPolicies.Unconfigured(),
                NullLogger.Instance,
                deadline.Token);

            await using var process = await StartProbeAsync(broker, root, deadline.Token);
            var outputTask = ReadProbeAsync(process, deadline.Token);
            manager.HandleHostMessage(Envelope(ReplMessageType.HostReplSpawned, new HostReplSpawnedPayload(
                "prepared-session", 1, process.Id)));

            var output = await outputTask;
            if (policy is not null)
            {
                Assert.Contains("read OK", output);
                Assert.Contains("HOME denied", output);
            }
            else
            {
                Assert.Contains("read denied", output);
            }
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task EsbuildResolutionFailureLeavesNoPreCacheAndTheReportDegradesExplicitly()
    {
        // A config file deno cannot load fails the esbuild eval fast, so the pre-cache stays empty.
        // The report still binds the pid, but registers Default with an explicit warning — the
        // probe observes deny-by-default, never a stale or fabricated policy.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var registry = new ReplControlSessionRegistry();
        await using var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, NullLogger<DenoPermissionBroker>.Instance);
        var manager = CreateManager(registry, broker);
        var root = CreateProbeRoot();
        using var modules = new DenoReplModule(TestApplicationPaths.DenoModuleCache, TestApplicationPaths.Default);
        try
        {
            var policy = await DenoReplPolicyCache.PrepareAsync(
                new PluginReplPolicyRegistrar(manager),
                "deno",
                modules.ModuleDirectory,
                root,
                Path.Combine(root, "missing-denon.json"),
                modules.LockFile,
                ControlAddressForTests(),
                WindowsPipeNameForTests(),
                "failed-session",
                AgentSessionId.Create(),
                TestPermissionPolicies.Unconfigured(),
                NullLogger.Instance,
                deadline.Token);
            Assert.Null(policy);

            await using var process = await StartProbeAsync(broker, root, deadline.Token);
            var outputTask = ReadProbeAsync(process, deadline.Token);
            manager.HandleHostMessage(Envelope(ReplMessageType.HostReplSpawned, new HostReplSpawnedPayload(
                "failed-session", 1, process.Id)));

            var output = await outputTask;
            Assert.Contains("read denied", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ClearingTheSessionPolicyAfterCloseDegradesTheNextReport()
    {
        // Session lifecycle: a closed session's policy is cleared; a later report for the same
        // session id must register Default explicitly — never the stale pre-cached policy.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var registry = new ReplControlSessionRegistry();
        await using var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, NullLogger<DenoPermissionBroker>.Instance);
        var manager = CreateManager(registry, broker);
        var root = CreateProbeRoot();
        try
        {
            var registrar = new PluginReplPolicyRegistrar(manager);
            DenoReplPolicyCache.Cache(registrar, "closed-session", CreateBaselinePolicy(root));
            DenoReplPolicyCache.Clear(registrar, "closed-session");

            await using var process = await StartProbeAsync(broker, root, deadline.Token);
            var outputTask = ReadProbeAsync(process, deadline.Token);
            manager.HandleHostMessage(Envelope(ReplMessageType.HostReplSpawned, new HostReplSpawnedPayload(
                "closed-session", 1, process.Id)));

            var output = await outputTask;
            Assert.Contains("read denied", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task RestartReCachesTheNewGenerationPolicyBeforeTheNextReport()
    {
        // Generation restart: the new start re-caches the policy for the new working directory,
        // replacing the previous generation's. A report after the restart must observe the new
        // policy (read under the new working directory), not the old one.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var registry = new ReplControlSessionRegistry();
        await using var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, NullLogger<DenoPermissionBroker>.Instance);
        var manager = CreateManager(registry, broker);
        var root = CreateProbeRoot();
        var previousRoot = Path.Combine(root, "previous-workspace");
        var currentRoot = Path.Combine(root, "current-workspace");
        Directory.CreateDirectory(previousRoot);
        Directory.CreateDirectory(currentRoot);
        try
        {
            var registrar = new PluginReplPolicyRegistrar(manager);
            DenoReplPolicyCache.Cache(registrar, "restarted-session", CreateBaselinePolicy(previousRoot));

            // Restart: the old policy is cleared and the new generation pre-caches for the current
            // working directory (the session-start path on restart).
            DenoReplPolicyCache.Clear(registrar, "restarted-session");
            DenoReplPolicyCache.Cache(registrar, "restarted-session", CreateBaselinePolicy(currentRoot));

            await using var process = await StartProbeAsync(broker, currentRoot, deadline.Token);
            var outputTask = ReadProbeAsync(process, deadline.Token);
            manager.HandleHostMessage(Envelope(ReplMessageType.HostReplSpawned, new HostReplSpawnedPayload(
                "restarted-session", 2, process.Id)));

            var output = await outputTask;
            Assert.Contains("read OK", output);
            Assert.Contains("HOME denied", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    private static PluginHostManager CreateManager(
        ReplControlSessionRegistry registry,
        DenoPermissionBroker? broker)
    {
        return new PluginHostManager(
            Path.Combine(Path.GetTempPath(), $"mc-repl-cache-{Guid.NewGuid():N}"),
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            ReplControlHost.CreateSocketPath(TestApplicationPaths.Default),
            new DenoReplOptions(),
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            registry,
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            TimeProvider.System,
            null,
            null,
            broker);
    }

    /// <summary>Builds the same baseline policy the kernel derives for a REPL child, from an
    /// already-resolved esbuild-wasm path (the synchronous builder entry; no deno eval). On
    /// Windows the baseline requires a loopback control address and a named-pipe bootstrap name —
    /// the tests only assert broker verdicts against the policy, never the pipe itself.</summary>
    private static EffectivePolicy CreateBaselinePolicy(string workingDirectory)
    {
        return DenoReplPolicyBuilder.Build(
            Path.Combine(workingDirectory, "modules"),
            workingDirectory,
            Path.Combine(workingDirectory, "deno.json"),
            Path.Combine(workingDirectory, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workingDirectory, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null);
    }

    /// <summary>A control-channel address valid on the current platform: a loopback host:port on
    /// Windows (the baseline validates it), an arbitrary socket path elsewhere.</summary>
    private static string ControlAddressForTests()
    {
        return OperatingSystem.IsWindows()
            ? $"127.0.0.1:{Random.Shared.Next(20000, 60000)}"
            : ReplControlHost.CreateControlAddress(TestApplicationPaths.Default);
    }

    /// <summary>A named-pipe bootstrap name on Windows (required by the baseline), null elsewhere.</summary>
    private static string? WindowsPipeNameForTests()
    {
        return OperatingSystem.IsWindows() ? $"mc-test-{Guid.NewGuid():N}" : null;
    }

    private static string CreateProbeRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-repl-cache-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string Envelope<T>(string type, T payload)
    {
        return JsonSerializer.Serialize(
            new { version = 1, type, payload },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    /// <summary>Starts a real Deno child that connects to the broker and probes read + env
    /// permissions. The child blocks on its first broker request until the policy for its pid is
    /// registered, so a report can register it after spawn (the broker's slot waits, ADR 0018).</summary>
    private static async Task<TestChildProcess> StartProbeAsync(
        DenoPermissionBroker broker,
        string root,
        CancellationToken cancellationToken)
    {
        var scriptPath = Path.Combine(root, $"probe-{Guid.NewGuid():N}.ts");
        var targetPath = Path.Combine(root, "target.txt");
        await File.WriteAllTextAsync(targetPath, "payload", cancellationToken);
        var escapedTarget = targetPath.Replace("\\", "\\\\");
        await File.WriteAllTextAsync(
            scriptPath,
            "try { await Deno.readTextFile(\"" + escapedTarget + "\"); console.log(\"read OK\"); }\n" +
            "catch (e) { console.log(\"read denied:\", String(e).split(\"\\n\")[0]); }\n" +
            "try { console.log(\"HOME visible:\", Deno.env.get(\"HOME\")); }\n" +
            "catch (e) { console.log(\"HOME denied:\", String(e).split(\"\\n\")[0]); }\n" +
            "try { console.log(\"PATH visible:\", Deno.env.get(\"PATH\")); }\n" +
            "catch (e) { console.log(\"PATH denied:\", String(e).split(\"\\n\")[0]); }\n", cancellationToken);
        var startInfo = new ProcessStartInfo
        {
            FileName = "deno",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--no-prompt");
        startInfo.Environment["DENO_PERMISSION_BROKER_PATH"] = broker.Address;
        startInfo.ArgumentList.Add(scriptPath);
        return await TestChildProcess.StartAsync(startInfo, cancellationToken).ConfigureAwait(false);
    }

    private static Task<string> ReadProbeAsync(TestChildProcess child, CancellationToken cancellationToken)
    {
        return child.ReadToEndAsync(cancellationToken);
    }
}
