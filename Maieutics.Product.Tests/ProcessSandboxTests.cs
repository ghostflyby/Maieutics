using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Processes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>The process-sandbox seam (ADR 0045): the run gate respects explicit policy,
/// the mode decides wrapping or approval, and the platform renderers carry the original
/// argv positionally and render every read/write
/// denial as an explicit deny rule, and the spawn tool owns the child — bounded capture that
/// never kills on the cap, a tree-killing timeout, strict UTF-8, per-spawn temporary
/// directory cleanup, and the policy environment. The realpath/steering behavior is exercised
/// on the real platform launchers this host provides (declared platform variance: macOS
/// sandbox-exec; the shell-based tool tests are unix-shaped).</summary>
public sealed class ProcessSandboxTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    [Fact]
    public void LauncherDiagnosticsDistinguishSystemRestrictionsAndFallbackModes()
    {
        var linux = PolicyProcessSandboxPolicy.DescribeLauncher(ProcessSandboxMode.Prefer, "/usr/bin/bwrap",
            false, true, false, key => key.Contains("apparmor", StringComparison.Ordinal) ? "1" : "0");
        Assert.Contains("AppArmor", linux);
        Assert.Contains("Kernel user namespace", linux);
        Assert.Contains("Windows", PolicyProcessSandboxPolicy.DescribeLauncher(ProcessSandboxMode.Prefer,
            null, false, false, true, _ => null));
        Assert.Contains("blocks", PolicyProcessSandboxPolicy.DescribeLauncher(ProcessSandboxMode.Require,
            null, true, false, false, _ => null));
        Assert.Contains("disabled", PolicyProcessSandboxPolicy.DescribeLauncher(ProcessSandboxMode.Off,
            "/usr/bin/bwrap", false, true, false, _ => throw new InvalidOperationException()));
    }

    [Fact(Timeout = 60_000)]
    public async Task PermissionProfilesRequireApprovalAndRespectRevocationAndReadOnlyMode()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated plugin host uses a Unix script.");
        var token = TestContext.Current.CancellationToken;
        await using var root = TempArea.Create("sandbox-plugin");
        await using var approvals = TempArea.Create("sandbox-approvals");
        var cache = Directory.CreateDirectory(Path.Combine(_workspace.Path, "cache")).FullName;
        var sdk = Directory.CreateDirectory(Path.Combine(_workspace.Path, "sdk")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"), """{"name":"@test/roots","version":"1.0.0"}""", token);
        var manifest = new
        {
            extensions = new
            {
                PermissionProfile = new { sdk = new { write = new { allow = new[] { cache } }, read = new { allow = new[] { sdk } } } }
            }
        };
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"), JsonSerializer.Serialize(manifest), token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, token,
            Path.Combine(approvals.Path, "approvals.json"));
        var id = Path.GetFileName(root.Path);
        var host = harness.Manager;
        var view = host.ForWorkspace(root.Path);
        Assert.Empty(view.SnapshotPermissionProfiles());
        await host.ApproveAsync(id, token);
        EffectivePolicy Acquire(PermissionPreset preset) => PermissionLayerStore.Build(
            view.SnapshotPermissionProfiles(), new VariableTable(new NullVariableSource()), PermissionScope.Process, preset);
        Assert.Equal("sdk", Assert.Single(view.SnapshotPermissionProfiles()).PluginProfile);
        var readOnly = Classify(Acquire(PermissionPreset.ReadOnly));
        Assert.Contains(sdk, readOnly.ReadOnlyPaths);
        Assert.DoesNotContain(cache, readOnly.WritablePaths);
        var writable = PolicyProcessSandboxPolicy.Classify(Acquire(PermissionPreset.WorkspaceWrite), "example", [],
            protectedPaths: [sdk]);
        Assert.Contains(cache, writable.WritablePaths);
        Assert.Contains(sdk, writable.ReadDeniedPaths);
        Assert.DoesNotContain(cache, writable.TrustedPaths);
        Directory.Delete(cache);
        Assert.Throws<PermissionException>(() => Acquire(PermissionPreset.WorkspaceWrite));
        Directory.CreateDirectory(cache);
        Assert.Contains(cache, Acquire(PermissionPreset.WorkspaceWrite).For(PermissionKind.Write).Allow);
        await host.RevokeAsync(id, token);
        Assert.Empty(view.SnapshotPermissionProfiles());
    }

    private PermissionLayer PluginLayer(string name, JsonElement rules)
    {
        var sets = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [name] = rules });
        var entry = Assert.Single(PermissionProfileLoader.ReadSets(sets, _workspace.Path, _workspace.Path, true));
        return entry.Layer with { PluginProfile = name };
    }

    private sealed class ProfileSource : IPermissionLayerSource
    {
        public PermissionLayer? AppDefaults => null;
        public PermissionLayer? WorkspaceProfile => null;
        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
        internal PermissionLayer[] Profiles { get; set; } = [];
        public IReadOnlyList<PermissionLayer> GetPluginProfiles(AgentSessionId? sessionId, string? workspaceRoot) => Profiles;
    }

    [Fact]
    public void ExplicitMachAndUnixSocketDenialsOverrideDefaultsAndNetwork()
    {
        var path = PolicyProcessSandboxPolicy.ResolveRealPath(_workspace.Path) ?? _workspace.Path;
        var blocked = Path.Combine(path, "blocked");
        var rules = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Net] = new() { AllowAll = true },
                [PermissionKind.MachLookup] = new()
                {
                    Allow = ["test.service"],
                    Deny = WorkspacePermissionSurface.DefaultMachLookup.Allow
                },
                [PermissionKind.UnixSocket] = new() { Allow = [path], Deny = [blocked] }
            }
        };
        var baseline = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.MachLookup] = WorkspacePermissionSurface.DefaultMachLookup
            }
        };
        var policy = PermissionLayerStore.Build([baseline, rules], VariableTable.Expanded, PermissionScope.Process);
        var profile = Classify(policy);
        var seatbelt = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile);
        Assert.Contains("(allow mach-lookup (global-name \"test.service\"))", seatbelt);
        foreach (var service in WorkspacePermissionSurface.DefaultMachLookup.Allow)
        {
            Assert.Contains($"(deny mach-lookup (global-name \"{service}\"))", seatbelt);
            Assert.DoesNotContain($"(allow mach-lookup (global-name \"{service}\"))", seatbelt);
        }
        Assert.Contains("(deny network-outbound (remote unix-socket))", seatbelt);
        Assert.Contains($"(deny network-outbound (remote unix-socket (subpath \"{blocked.Replace("\\", "\\\\")}\")))", seatbelt);
        Assert.Throws<NotSupportedException>(() => PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", profile, "sh", []));
        var allDenied = profile with { UnixSocket = new PermissionKindRules { DenyAll = true } };
        Assert.Contains("--seccomp", PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", allDenied, "sh", []));
    }

    [Fact]
    public void SeatbeltScopesPrivateTempUnixSocketsWithoutExposingHostSockets()
    {
        var privateTemp = Path.Combine(_workspace.Path, "spawn-temp");
        var profile = PolicyProcessSandboxPolicy.Classify(
            Policy(null, writeAllow: _workspace.Path),
            "git",
            ["status"],
            sandboxedTemporaryDirectory: privateTemp);
        var sbpl = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile);
        var escaped = privateTemp.Replace("\\", "\\\\").Replace("\"", "\\\"");

        Assert.Contains("(deny network*)", sbpl, StringComparison.Ordinal);
        Assert.Contains($"(allow network-bind (local unix-socket (subpath \"{escaped}\")))", sbpl, StringComparison.Ordinal);
        Assert.Contains($"(allow network-outbound (remote unix-socket (subpath \"{escaped}\")))", sbpl, StringComparison.Ordinal);
    }

    [Fact]
    public void SandboxProfileDenyRulesAreOrderIndependentAndDenyWinsAcrossRenderers()
    {
        var rawCargoHome = Directory.CreateDirectory(Path.Combine(_workspace.Path, "cargo-home")).FullName;
        var cargoHome = PolicyProcessSandboxPolicy.ResolveRealPath(rawCargoHome) ?? rawCargoHome;
        var existingSecret = Path.Combine(cargoHome, "credentials.toml");
        var missingSecret = Path.Combine(cargoHome, "credentials");
        var readOnlyConfig = Path.Combine(cargoHome, "config.toml");
        File.WriteAllText(existingSecret, "token = 'secret'\n");
        File.WriteAllText(readOnlyConfig, "[build]\n");

        using var allowDoc = JsonDocument.Parse($$"""
            {
              "platforms": ["macos", "linux", "windows"],
              "write": { "allow": ["${env.MAIEUTICS_CARGO:-{{cargoHome.Replace("\\", "\\\\")}}}"] }
            }
            """);
        using var denyDoc = JsonDocument.Parse($$"""
            {
              "platforms": ["macos", "linux", "windows"],
              "read": { "deny": ["${env.MAIEUTICS_CARGO:-{{cargoHome.Replace("\\", "\\\\")}}}/credentials.toml", "${env.MAIEUTICS_CARGO:-{{cargoHome.Replace("\\", "\\\\")}}}/credentials"] },
              "write": { "deny": ["${env.MAIEUTICS_CARGO:-{{cargoHome.Replace("\\", "\\\\")}}}/config.toml", "${env.MAIEUTICS_CARGO:-{{cargoHome.Replace("\\", "\\\\")}}}/missing-config.toml"] }
            }
            """);

        var variables = new VariableTable(new NullVariableSource(), getEnvironmentVariable: _ => null);
        var allowProfile = PluginLayer("cargo-allow", allowDoc.RootElement);
        var denyProfile = PluginLayer("cargo-deny", denyDoc.RootElement);
        var ab = Classify(PermissionLayerStore.Build([allowProfile, denyProfile], variables, PermissionScope.Process));
        var ba = Classify(PermissionLayerStore.Build([denyProfile, allowProfile], variables, PermissionScope.Process));

        foreach (var classified in new[] { ab, ba })
        {
            Assert.Contains(cargoHome, classified.WritablePaths);
            Assert.NotNull(classified.OptionalProtectedPaths);
            Assert.Contains(existingSecret, classified.OptionalProtectedPaths);
            Assert.Contains(missingSecret, classified.OptionalProtectedPaths);
            Assert.NotNull(classified.OptionalWriteDeniedPaths);
            Assert.Contains(readOnlyConfig, classified.OptionalWriteDeniedPaths);

            var sbpl = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(classified);
            Assert.Contains($"(deny file-read* (subpath \"{existingSecret.Replace("\\", "\\\\")}\")", sbpl, StringComparison.Ordinal);
            Assert.Contains($"(deny file-read* (subpath \"{missingSecret.Replace("\\", "\\\\")}\")", sbpl, StringComparison.Ordinal);
            Assert.Contains($"(deny file-write* (subpath \"{readOnlyConfig.Replace("\\", "\\\\")}\")", sbpl, StringComparison.Ordinal);

            if (!OperatingSystem.IsWindows())
            {
                var maskFile = Path.Combine(_workspace.Path, "deny-mask");
                File.WriteAllText(maskFile, "");
                var bwrap = PolicyProcessSandboxPolicy.RenderBubblewrap("/usr/bin/bwrap", classified, "cargo", ["build"], maskFile);
                var physicalSecret = PolicyProcessSandboxPolicy.ResolveRealPath(existingSecret) ?? existingSecret;
                var physicalConfig = PolicyProcessSandboxPolicy.ResolveRealPath(readOnlyConfig) ?? readOnlyConfig;
                var physicalMissing = PolicyProcessSandboxPolicy.ResolveRealPath(missingSecret) ?? missingSecret;
                Assert.Contains(physicalSecret, bwrap);
                Assert.Contains(physicalConfig, bwrap);
                // Missing optional deny paths do not fail Linux Bubblewrap rendering.
                Assert.DoesNotContain(missingSecret, bwrap);
                Assert.DoesNotContain(physicalMissing, bwrap);
            }
        }

        var pluginRoot = Directory.CreateDirectory(Path.Combine(_workspace.Path, "deny-fp-plugin")).FullName;
        File.WriteAllText(Path.Combine(pluginRoot, "deno.json"), """{"name":"@test/deny-fp","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(pluginRoot, "maieutics.json"), JsonSerializer.Serialize(new
        {
            extensions = new
            {
                PermissionProfile = new
                {
                    cargo = new
                    {
                        platforms = new[] { "macos", "linux", "windows" },
                        read = new { allow = new[] { cargoHome }, deny = new[] { existingSecret } },
                        write = new { allow = new[] { cargoHome }, deny = new[] { readOnlyConfig } }
                    }
                }
            }
        }));
        Assert.True(PluginManifest.TryLoad(pluginRoot, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        var review = PluginDeclarationFingerprint.Describe(descriptor);
        Assert.Contains(review, item => item.Kind == "permissions.read.deny" && item.Value == existingSecret);
        Assert.Contains(review, item => item.Kind == "permissions.write.deny" && item.Value == readOnlyConfig);
    }

    [Theory]
    [InlineData("read", "${var.missing}")]
    [InlineData("write", "${env.MISSING:-relative}")]
    [InlineData("read", "${env.INVALID}")]
    [InlineData("write", "${env.MISSING:-}")]
    public void InvalidDenialBlocksLaunchAndReportsTheProfile(string field, string template)
    {
        using var document = JsonDocument.Parse($$"""
            {"{{field}}":{"allow":["${var.workspace}"],"deny":["{{template}}"]} }
            """);
        var declaration = PluginLayer("restricted", document.RootElement);
        var variables = new VariableTable(new NullVariableSource(),
            getEnvironmentVariable: name => name == "INVALID" ? Path.Combine(_workspace.Path, "..", "private") : null)
            .WithWorkspace(_workspace.Path);
        var error = Assert.Throws<PermissionException>(() =>
            PermissionLayerStore.Build([declaration], variables, PermissionScope.Process));
        Assert.Contains("restricted", error.Message);
        Assert.Contains($"{field}.deny", error.Message);
    }

    [Fact(Timeout = 60_000)]
    public async Task UnresolvedPluginDenialBlocksSpawnBeforePreparingTheLauncher()
    {
        var declaration = PluginLayer("restricted", JsonElement.Parse("""
            {"read":{"allow":["${var.workspace}"],"deny":["${var.project.absent}/private"]}}
            """));
        var layers = new ProfileSource { Profiles = [declaration] };
        var workspaces = SessionWorkspaceRouter.Fixed(Workspace.Create(_workspace.Path, _workspace.Path));
        var acquirer = new PermissionPolicyAcquirer(() => layers, new WorkspacePermissionVariableSource(workspaces));
        var launcherRoot = Path.Combine(_workspace.Path, "launcher");
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Require,
            createTemporaryDirectory: () => Directory.CreateDirectory(launcherRoot).FullName);
        var execution = new ProcessExecution(sandbox);
        var owner = AgentSessionId.Create();
        var functions = new ProcessSpawnFunctions(execution, acquirer, workspaces);
        var failure = await Assert.ThrowsAsync<PermissionException>(() =>
            InvokeAsync(functions, "process_spawn", """{"executable":"unused"}""", owner,
                TestContext.Current.CancellationToken));
        Assert.Contains("restricted", failure.Message);
        Assert.Contains("read.deny", failure.Message);
        Assert.False(Directory.Exists(launcherRoot));
        await using var terminals = new TerminalRegistry(workspaces, new TerminalOptions(),
            new LocalTerminalProcessFactory(), NullLogger<TerminalSession>.Instance, acquirer, execution);
        var source = new SandboxRuntimeStateSource(workspaces, acquirer, sandbox, terminals);
        Assert.Contains("blocked", Assert.IsType<AgentRuntimeState>(source.Capture(owner, null)).Text);
    }

    [Fact(Timeout = 60_000)]
    public async Task BuiltInPermissionProfilesFollowLiveBooleanSettings()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated plugin host uses a Unix script.");
        var token = TestContext.Current.CancellationToken;
        await using var plugins = TempArea.Create("permission-plugins");
        await using var approvals = TempArea.Create("permission-approvals");
        bool? enabled = null;
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            plugins.Path, token, Path.Combine(approvals.Path, "approvals.json"), includeBuiltInPlugins: true,
            settingsResolver: id => id == "builtin:sandbox-profiles" && enabled is not null
                ? JsonSerializer.SerializeToElement(new { swift = enabled }) : null);
        var view = harness.Manager.ForWorkspace(_workspace.Path);
        var defaults = view.SnapshotPermissionProfiles();
        Assert.Equal(8, defaults.Length);
        var profile = Assert.Single(defaults, item => item.PluginProfile == "swift");
        Assert.Equal("${var.tempDir}/clang-module-cache", profile.EnvironmentDefaults["CLANG_MODULE_CACHE_PATH"]);
        var git = Assert.Single(defaults, item => item.PluginProfile == "git");
        var variables = new VariableTable(new NullVariableSource()).WithWorkspace(_workspace.Path);
        var sockets = PermissionLayerStore.Build([git], variables, PermissionScope.Process).For(PermissionKind.UnixSocket);
        if (OperatingSystem.IsMacOS())
            Assert.Equal(Path.Combine(WorkspacePaths.Normalize(_workspace.Path), ".git/fsmonitor--daemon.ipc"),
                Assert.Single(sockets.Allow));
        else Assert.Empty(sockets.Allow);
        enabled = false;
        Assert.DoesNotContain(view.SnapshotPermissionProfiles(), item => item.PluginProfile == "swift");
        enabled = true;
        Assert.Contains(view.SnapshotPermissionProfiles(), item => item.PluginProfile == "swift");
    }

    [Fact]
    public void AProfileWithNoResolvedRulesLeavesTheActiveSet()
    {
        var variables = new VariableTable(new NullVariableSource()).WithWorkspace(_workspace.Path);
        var layer = PluginLayer("cache", JsonElement.Parse("""
            {"write":{"allow":["${var.workspace}/optional-cache"]}}
            """));
        EffectivePolicy Acquire() => PermissionLayerStore.Build([layer], variables, PermissionScope.Process);
        Assert.Empty(Acquire().ActiveProfiles);
        var cache = Directory.CreateDirectory(Path.Combine(_workspace.Path, "optional-cache"));
        Assert.Equal(["cache"], Acquire().ActiveProfiles);
        cache.Delete();
        Assert.Empty(Acquire().ActiveProfiles);
    }

    [Theory]
    [InlineData("rust", ".cargo/registry", ".cargo/git")]
    [InlineData("node", ".npm", ".bun/install/cache", "pnpm/store")]
    [InlineData("dotnet", ".nuget/packages", ".local/share/NuGet/v3-cache")]
    public void BuiltInProfilesOnlyWriteToCaches(string name, params string[] caches)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The built-in profiles target Unix toolchains.");
        var module = new PluginHostModule(TestApplicationPaths.DenoModuleCache);
        var file = Path.Combine(module.BuiltinPluginsDirectory, "sandbox-profiles", "profiles", $"{name}.sandbox.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        var declaration = PluginLayer(name, document.RootElement);
        var home = Directory.CreateDirectory(Path.Combine(_workspace.Path, "home")).FullName;
        foreach (var installation in new[] { ".cargo", ".bun", ".dotnet", "pnpm" })
            Directory.CreateDirectory(Path.Combine(home, installation, "bin"));
        var pnpm = Path.Combine(home, "pnpm");
        var expected = caches.Select(cache => Directory.CreateDirectory(Path.Combine(home, cache)).FullName).ToArray();
        var variables = new VariableTable(new NullVariableSource(),
            new Dictionary<string, string> { ["home"] = home, ["cacheDir"] = home },
            key => key == "PNPM_HOME" ? pnpm : null);
        var profile = PermissionLayerStore.Build([declaration], variables, PermissionScope.Process);
        Assert.Equal(expected.Order(StringComparer.Ordinal), profile.For(PermissionKind.Write).Allow.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = 60_000)]
    public async Task SandboxProfilesBindProjectVariablesToTheAddressedWorkspace()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated plugin host uses a Unix script.");
        var token = TestContext.Current.CancellationToken;
        await using var root = TempArea.Create("sandbox-project-plugin");
        await using var approvals = TempArea.Create("sandbox-project-approvals");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"), """{"name":"@test/project","version":"1.0.0"}""", token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"), """
            {"extensions":{"PermissionProfile":{"project":{
              "environment":{"PROJECT_DIR":"${var.project.shared}"},
              "read":{"allow":["${var.project.shared}"],"deny":["${var.project.shared}/private"]}}}}}
            """, token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, token,
            Path.Combine(approvals.Path, "approvals.json"));
        await harness.Manager.ApproveAsync(Path.GetFileName(root.Path), token);

        foreach (var name in new[] { "one", "two", "one" })
        {
            var workspace = Directory.CreateDirectory(Path.Combine(_workspace.Path, name)).FullName;
            var target = Directory.CreateDirectory(Path.Combine(_workspace.Path, name + "-project")).FullName;
            var link = new WorkspaceLinkRecord("Shared", target, null, DateTimeOffset.UnixEpoch);
            var snapshot = new WorkspaceSnapshot(workspace, 0, WorkspaceLinks.FromRecords([link]));
            var view = harness.Manager.ForWorkspace(workspace);
            EffectivePolicy Acquire(WorkspaceSnapshot current) => PermissionLayerStore.Build(
                view.SnapshotPermissionProfiles(), new VariableTable(new NullVariableSource()).WithWorkspace(workspace, current),
                PermissionScope.Process);
            var profile = Acquire(snapshot);
            Assert.Equal([target], profile.For(PermissionKind.Read).Allow);
            Assert.Equal([Path.Combine(target, "private")], profile.For(PermissionKind.Read).Deny);
            var environment = ProcessEnvironment.CaptureSandbox(profile, workspace);
            Assert.Equal(target, environment["PROJECT_DIR"]);
            var withheld = WorkspaceLinks.FromRecords([link], new Dictionary<string, WorkspaceLinkHealth>
            {
                [link.Name] = new(WorkspaceLinkState.IdentityChanged)
            });
            Assert.Throws<PermissionException>(() => Acquire(snapshot with { Links = withheld }));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task InvalidActiveLiteralBlocksLaunchButCanBeDisabledAndRestored()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Skip("Only macOS and Linux have sandbox launchers.");
        var root = _workspace.Path;
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(root, "toolchain.json");
        await File.WriteAllTextAsync(path, "{}", token);
        var declaration = PluginLayer("example", JsonSerializer.SerializeToElement(new { read = new { allow = new[] { path } } }));
        var layers = new ProfileSource { Profiles = [declaration] };
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Require,
            locateSeatbelt: () => "/usr/bin/sandbox-exec", locateBubblewrap: () => "/usr/bin/bwrap",
            tempRoot: TestApplicationPaths.Default);
        var workspaces = SessionWorkspaceRouter.Fixed(Workspace.Create(root, root));
        var acquirer = new PermissionPolicyAcquirer(() => layers, new WorkspacePermissionVariableSource(workspaces));
        await using var registry = new TerminalRegistry(workspaces, new TerminalOptions(),
            new FakeTerminalProcessFactory(new FakeTerminalProcess()), NullLogger<TerminalSession>.Instance, acquirer,
            new ProcessExecution(sandbox));
        var source = new SandboxRuntimeStateSource(workspaces, acquirer, sandbox, registry);
        var owner = AgentSessionId.Create();
        var initial = Assert.IsType<AgentRuntimeState>(source.Capture(owner, null));
        File.Delete(path);
        var blocked = Assert.IsType<AgentRuntimeState>(source.Capture(owner, initial.Revision));
        Assert.Contains("blocked", blocked.Text);
        Assert.DoesNotContain(path, blocked.Text);
        Assert.Throws<PermissionException>(() => acquirer.Acquire(PermissionLayer.Empty, owner, PermissionScope.Process));
        layers.Profiles = [];
        var disabled = Assert.IsType<AgentRuntimeState>(source.Capture(owner, blocked.Revision));
        Assert.DoesNotContain("blocked", disabled.Text);
        layers.Profiles = [declaration];
        await File.WriteAllTextAsync(path, "{}", token);
        Assert.Equal(initial.Revision, source.Capture(owner, disabled.Revision)?.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinuxDenialRevisionReflectsNewMountTargets(bool read)
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Only Bubblewrap masks existing targets at launch.");
        var path = Path.Combine(_workspace.Path, "denied");
        var profile = new PermissionLayer
        {
            PluginProfile = "example",
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [read ? PermissionKind.Read : PermissionKind.Write] = new() { Deny = [path] }
            }
        };
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Require,
            locateBubblewrap: () => "/usr/bin/bwrap");
        var owner = AgentSessionId.Create();
        var policy = PermissionLayerStore.Build([profile], VariableTable.Expanded, PermissionScope.Process);
        var missing = sandbox.CaptureSnapshot(policy, owner);
        File.WriteAllText(path, "data");
        var file = sandbox.CaptureSnapshot(policy, owner);
        Assert.NotEqual(missing.Revision, file.Revision);
        File.Delete(path);
        Directory.CreateDirectory(path);
        var directory = sandbox.CaptureSnapshot(policy, owner);
        Assert.NotEqual(file.Revision, directory.Revision);
        Directory.Delete(path);
        Assert.Equal(missing.Revision, sandbox.CaptureSnapshot(policy, owner).Revision);
    }

    [Fact(Timeout = 30_000)]
    public async Task SandboxNotificationsTrackActivationAndSameNameChangesWithoutLeakingTerminalState()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Skip("Only macOS and Linux have sandbox launchers.");
        var root = _workspace.Path;
        var privatePath = Directory.CreateDirectory(Path.Combine(root, "private-cache")).FullName;
        var workspaces = SessionWorkspaceRouter.Fixed(Workspace.Create(root, root));
        var layers = new ProfileSource();
        var acquirer = new PermissionPolicyAcquirer(() => layers, new WorkspacePermissionVariableSource(workspaces));
        using var document = JsonDocument.Parse("""
            {"write":{"allow":["${var.workspace}/private-cache"]},
             "environment":{"EXAMPLE":"private-value","CACHE":"${var.tempDir}/files"}}
            """);
        var declaration = PluginLayer("example", document.RootElement);
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Require,
            locateSeatbelt: () => "/usr/bin/sandbox-exec", locateBubblewrap: () => "/usr/bin/bwrap",
            tempRoot: TestApplicationPaths.Default);
        var process = new FakeTerminalProcess();
        await using var registry = new TerminalRegistry(workspaces, new TerminalOptions(),
            new FakeTerminalProcessFactory(process), NullLogger<TerminalSession>.Instance, acquirer,
            new ProcessExecution(sandbox));
        var source = new SandboxRuntimeStateSource(workspaces, acquirer, sandbox, registry);
        var owner = AgentSessionId.Create();
        var token = TestContext.Current.CancellationToken;
        var initial = Assert.IsType<AgentRuntimeState>(source.Capture(owner, null));
        var terminal = await registry.RunOnceAsync(owner, "sh", [], null, new TerminalSnapshotRequest(), token);
        Assert.Null(source.Capture(owner, initial.Revision));
        layers.Profiles = [declaration];
        var activated = Assert.IsType<AgentRuntimeState>(source.Capture(owner, initial.Revision));
        Assert.Contains("example", activated.Text);
        Assert.Contains(terminal.SessionId, activated.Text);
        Assert.DoesNotContain(privatePath, activated.Text);
        Assert.DoesNotContain("private-value", activated.Text);
        Assert.Null(source.Capture(owner, activated.Revision));
        var other = Assert.IsType<AgentRuntimeState>(source.Capture(AgentSessionId.Create(), null));
        Assert.DoesNotContain(terminal.SessionId, other.Text);
        layers.Profiles = [declaration with
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Write] = new() { Allow = [privatePath], Deny = [privatePath] }
            }
        }];
        var changed = Assert.IsType<AgentRuntimeState>(source.Capture(owner, activated.Revision));
        Assert.Contains("rules changed", changed.Text);
        layers.Profiles = [];
        var removed = Assert.IsType<AgentRuntimeState>(source.Capture(owner, changed.Revision));
        Assert.Contains("Inactive since last update: example", removed.Text);
        Assert.DoesNotContain(terminal.SessionId, removed.Text);
        Assert.Equal(initial.Revision, removed.Revision);
        process.EndOfOutput();
        process.RaiseExited(0);
    }

    // ---------- plan matrix ----------

    [Fact]
    public void WithoutRunRulesASandboxedCommandNeedsNoGrant()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Skip("Only macOS and Linux have a process sandbox launcher.");
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer,
            locateSeatbelt: () => "/usr/bin/sandbox-exec", locateBubblewrap: () => "/usr/bin/bwrap",
            tempRoot: TestApplicationPaths.Default);

        var launch = Assert.IsType<ProcessLaunchPlan.LaunchPlan>(
            sandbox.Plan(Policy(run: null), "/bin/echo", ["hi"]));
        try
        {
            Assert.True(launch.Sandboxed);
        }
        finally
        {
            launch.ReleaseTemporaryDirectory();
        }
    }

    [Fact]
    public void ARunDenialRefusesTheSpawn()
    {
        var policy = Policy(run: new PermissionKindRules { AllowAll = true, Deny = ["/usr/bin/curl"] });
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer, locateSeatbelt: () => "/usr/bin/sandbox-exec");

        var plan = sandbox.Plan(policy, "/usr/bin/curl", ["http://example.com"]);

        var denied = Assert.IsType<ProcessLaunchPlan.DeniedPlan>(plan);
        Assert.Contains("run policy", denied.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunDenialsApplyToBareNamesAndSymlinks(bool sandboxed)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) Assert.Skip("The fixture uses a POSIX shell.");
        var environment = ProcessEnvironment.Capture(Policy(run: null));
        var shell = Assert.IsType<string>(ProcessExecutable.Resolve("sh", _workspace.Path, environment));
        var target = Assert.IsType<string>(PolicyProcessSandboxPolicy.ResolveRealPath(shell));
        var alias = Path.Combine(_workspace.Path, "shell-alias");
        File.CreateSymbolicLink(alias, target);
        var sandbox = new PolicyProcessSandboxPolicy(
            sandboxed ? ProcessSandboxMode.Require : ProcessSandboxMode.Off,
            locateSeatbelt: () => "/usr/bin/sandbox-exec", locateBubblewrap: () => "/usr/bin/bwrap",
            createTemporaryDirectory: () => Directory.CreateDirectory(Path.Combine(_workspace.Path, "temp")).FullName);

        foreach (var (requested, deniedPath) in new[]
                 {
                     ("sh", shell), (alias, target), (target, alias), (shell, "sh"), (alias, "sh")
                 })
        {
            var policy = Policy(run: new PermissionKindRules { Deny = [deniedPath] });
            var denied = Assert.IsType<ProcessLaunchPlan.DeniedPlan>(
                sandbox.Plan(policy, requested, [], workingDirectory: _workspace.Path));
            Assert.Contains("run policy", denied.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WindowsExecutableResolutionUsesNativePathExtensionsInPolicyOrder()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This checks Windows executable suffix resolution.");
        var executable = Path.Combine(_workspace.Path, "probe.exe");
        var legacy = Path.Combine(_workspace.Path, "probe.com");
        File.WriteAllText(Path.Combine(_workspace.Path, "probe.cmd"), string.Empty);
        File.WriteAllText(executable, string.Empty);
        File.WriteAllText(legacy, string.Empty);
        var environment = new Dictionary<string, string?> { ["PATH"] = _workspace.Path, ["PATHEXT"] = ".CMD;.COM;.EXE" };

        Assert.Equal(legacy, ProcessExecutable.Resolve("probe", _workspace.Path, environment), ignoreCase: true);
        Assert.Equal(executable, ProcessExecutable.Resolve("probe.exe", _workspace.Path, environment));
        Assert.Null(ProcessExecutable.ResolvePhysicalPath(executable + "\0"));
    }

    [Fact]
    public void AnExplicitRunAllowlistRejectsOtherExecutablesBeforeApproval()
    {
        var executable = Assert.IsType<string>(Environment.ProcessPath);
        var policy = Policy(run: new PermissionKindRules { Allow = [executable] });
        var sandbox = new PolicyProcessSandboxPolicy(
            ProcessSandboxMode.Prefer,
            locateSeatbelt: () => null,
            locateBubblewrap: () => null);

        Assert.IsType<ProcessLaunchPlan.ApprovalRequiredPlan>(sandbox.Plan(policy, executable, ["hi"]));
        Assert.IsType<ProcessLaunchPlan.DeniedPlan>(sandbox.Plan(policy, "/bin/sh", [], outsideSandbox: true));
    }

    [Fact]
    public void OffModeLaunchesTheRequestedArgvUnwrapped()
    {
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Off, locateSeatbelt: () => "/usr/bin/sandbox-exec");

        var plan = sandbox.Plan(Policy(run: new PermissionKindRules { AllowAll = true }), "git", ["status"]);

        var launch = Assert.IsType<ProcessLaunchPlan.LaunchPlan>(plan);
        Assert.False(launch.Sandboxed);
        Assert.Equal(["git", "status"], launch.Argv);
    }

    [Fact]
    public void PreferWithoutALauncherRequiresApprovalAndRequireRefuses()
    {
        var policy = Policy(run: new PermissionKindRules { AllowAll = true });
        var prefer = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer, locateSeatbelt: () => null, locateBubblewrap: () => null);
        var require = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Require, locateSeatbelt: () => null, locateBubblewrap: () => null);

        var executable = Assert.IsType<string>(Environment.ProcessPath);
        var pending = Assert.IsType<ProcessLaunchPlan.ApprovalRequiredPlan>(prefer.Plan(policy, executable, ["status"]));
        Assert.False(pending.Candidate.Sandboxed);
        Assert.Equal([executable, "status"], pending.Candidate.Argv);
        Assert.IsType<ProcessLaunchPlan.DeniedPlan>(require.Plan(policy, "git", ["status"], outsideSandbox: true));

        var refusal = Assert.IsType<ProcessLaunchPlan.DeniedPlan>(require.Plan(policy, "git", ["status"]));
        Assert.Contains("sandbox launcher", refusal.Reason, StringComparison.Ordinal);
        var owner = AgentSessionId.Create();
        var approval = prefer.CaptureSnapshot(policy, owner);
        var blocked = require.CaptureSnapshot(policy, owner);
        Assert.Contains("requires approval", approval.Description);
        Assert.Equal(refusal.Reason, blocked.Description);
        Assert.NotEqual(approval.Revision, blocked.Revision);
        Assert.False(approval.CanCompareTerminals);
        Assert.False(blocked.CanCompareTerminals);
    }

    [Fact]
    public void ARefusedRequirePlanDoesNotAllocateATemporaryDirectory()
    {
        string? created = null;
        var require = new PolicyProcessSandboxPolicy(
            ProcessSandboxMode.Require,
            locateSeatbelt: () => null,
            locateBubblewrap: () => null,
            createTemporaryDirectory: () =>
            {
                created = Path.Combine(Path.GetTempPath(), $"mc-spawn-{Guid.NewGuid():N}");
                Directory.CreateDirectory(created);
                return created;
            });

        var refusal = Assert.IsType<ProcessLaunchPlan.DeniedPlan>(
            require.Plan(Policy(run: new PermissionKindRules { AllowAll = true }), "git", []));

        Assert.NotNull(refusal);
        Assert.Null(created);
    }

    [Fact]
    public void OutsideSandboxCannotDropExplicitAccessDenials()
    {
        var policy = Policy(run: null, netDeny: "example.com:443");
        var prefer = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer,
            locateSeatbelt: () => null, locateBubblewrap: () => null);

        Assert.IsType<ProcessLaunchPlan.DeniedPlan>(prefer.Plan(policy, "git", ["status"]));
        Assert.IsType<ProcessLaunchPlan.DeniedPlan>(prefer.Plan(policy, "git", ["status"], outsideSandbox: true));
    }

    [Fact]
    public void PluginReadDenialDoesNotBlockOutsideSandboxOrPreferFallback()
    {
        var pluginLayer = new PermissionLayer
        {
            PluginProfile = "rust",
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new() { Deny = [Path.Combine(_workspace.Path, "credentials.toml")] }
            }
        };
        var baseline = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { AllowAll = true }
            }
        };
        var policy = PermissionLayerStore.Build([baseline, pluginLayer], new VariableTable(new NullVariableSource()), PermissionScope.Process);
        var prefer = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer,
            locateSeatbelt: () => null, locateBubblewrap: () => null);
        var executable = Assert.IsType<string>(Environment.ProcessPath);

        Assert.IsType<ProcessLaunchPlan.ApprovalRequiredPlan>(prefer.Plan(policy, executable, ["status"]));
        Assert.IsType<ProcessLaunchPlan.ApprovalRequiredPlan>(prefer.Plan(policy, executable, ["status"], outsideSandbox: true));

        var explicitDeny = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new() { Deny = [Path.Combine(_workspace.Path, "user-secret")] }
            }
        };
        var restricted = PermissionLayerStore.Build([baseline, pluginLayer, explicitDeny],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);
        Assert.IsType<ProcessLaunchPlan.DeniedPlan>(prefer.Plan(restricted, executable, ["status"], outsideSandbox: true));
    }

    [Fact]
    public void PluginRunAllowIsAdditiveAndCannotBypassNonPluginAllowlist()
    {
        var pluginAllow = new PermissionLayer
        {
            PluginProfile = "cargo",
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { Allow = ["cargo"] }
            }
        };
        var unrestricted = PermissionLayerStore.Build([PermissionLayer.Empty, pluginAllow],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);
        Assert.True(RunGrant.Allows(unrestricted, "git"));
        Assert.True(RunGrant.Allows(unrestricted, "cargo"));

        var userRestricted = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { Allow = ["git"] }
            }
        };
        var pluginAllowAll = new PermissionLayer
        {
            PluginProfile = "wide",
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { AllowAll = true }
            }
        };
        var narrowed = PermissionLayerStore.Build([userRestricted, pluginAllowAll],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);
        Assert.True(RunGrant.Allows(narrowed, "git"));
        Assert.False(RunGrant.Allows(narrowed, "curl"));
    }

    [Fact]
    public void SeatbeltPrivateTempSocketHonorsWriteDenyAllAndAllowsMacVarAlias()
    {
        var temp = Path.Combine(_workspace.Path, "private-temp");
        var readOnlyTempProfile = new PolicyProcessSandboxPolicy.SandboxProfile(
            ReadOnlyPaths: [_workspace.Path],
            WritablePaths: [],
            ReadDeniedPaths: [],
            NetworkAllowed: false,
            TrustedPaths: [],
            PrivateTempDirectory: temp,
            UnixSocket: new PermissionKindRules { Allow = ["${var.tempDir}"] });
        var rendered = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(readOnlyTempProfile);
        Assert.DoesNotContain(temp, rendered, StringComparison.Ordinal);

        if (!OperatingSystem.IsMacOS()) return;
        var varSocketProfile = new PolicyProcessSandboxPolicy.SandboxProfile(
            ReadOnlyPaths: [_workspace.Path],
            WritablePaths: [_workspace.Path],
            ReadDeniedPaths: [],
            NetworkAllowed: false,
            TrustedPaths: [],
            UnixSocket: new PermissionKindRules { Allow = ["/var/tmp/maieutics-test.sock"] });
        var macRendered = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(varSocketProfile);
        Assert.Contains("/private/var/tmp/maieutics-test.sock", macRendered, StringComparison.Ordinal);
    }

    [Fact]
    public void SandboxSnapshotRevisionChangesWhenUserRestrictionMatchesPluginAllowlist()
    {
        var settings = new PolicyProcessSandboxPolicy.Settings(
            ProcessSandboxMode.Require,
            MaieuticsProcessSandboxReadMode.Allowlist,
            static () => null,
            []);
        var pluginLayer = new PermissionLayer
        {
            PluginProfile = "cargo",
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { Allow = ["cargo"] },
                [PermissionKind.Env] = new() { Allow = ["CARGO_HOME"] },
                [PermissionKind.Read] = new() { Deny = [Path.Combine(_workspace.Path, "secret")] }
            }
        };
        var userRunEnv = new PermissionLayer
        {
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new() { Allow = ["cargo"] },
                [PermissionKind.Env] = new() { Allow = ["CARGO_HOME"] }
            }
        };
        var userReadDeny = new PermissionLayer
        {
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new() { Deny = [Path.Combine(_workspace.Path, "secret")] }
            }
        };

        var pluginOnly = PermissionLayerStore.Build([PermissionLayer.Empty, pluginLayer],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);
        var withUserAllowlist = PermissionLayerStore.Build([PermissionLayer.Empty, pluginLayer, userRunEnv],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);
        var withUserDeny = PermissionLayerStore.Build([PermissionLayer.Empty, pluginLayer, userReadDeny],
            new VariableTable(new NullVariableSource()), PermissionScope.Process);

        var revPluginOnly = SandboxSnapshot.Capture(settings, pluginOnly).Revision;
        var revWithUserAllowlist = SandboxSnapshot.Capture(settings, withUserAllowlist).Revision;
        var revWithUserDeny = SandboxSnapshot.Capture(settings, withUserDeny).Revision;

        Assert.NotEqual(revPluginOnly, revWithUserAllowlist);
        Assert.NotEqual(revPluginOnly, revWithUserDeny);
    }

    [Fact(Timeout = 30_000)]
    public async Task MissingLauncherRequiresFreshOneShotApprovalBeforeStartingTheProcess()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Skip("This process probe uses a POSIX shell.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var publisher = new RecordingFramePublisher();
        var presenter = new FrontendToolApprovalPresenter(
            publisher,
            NullLogger<FrontendToolApprovalPresenter>.Instance,
            new ToolApprovalWaitTimeout(FrontendToolApprovalPresenter.DefaultWaitTimeout),
            new AgentRequestRegistry(TimeProvider.System),
            new AgentToolApprovalMemory(),
            new AgentChildScopeRegistry());
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Prefer,
            locateSeatbelt: () => null, locateBubblewrap: () => null);
        var functions = new ProcessSpawnFunctions(new ProcessExecution(sandbox, presenter),
            TestPermissionPolicies.Unconfigured(), SessionWorkspaceRouter.Fixed(Workspace.Create(_workspace.Path, _workspace.Path)));
        var owner = AgentSessionId.Create();
        const string command = """{"executable":"sh","arguments":["-c","printf '已启动' >> canary.txt"],"environmentNames":["PATH"]}""";
        var canary = Path.Combine(_workspace.Path, "canary.txt");

        var deniedLaunch = InvokeAsync(functions, "process_spawn", command, owner, budget.Token);
        await publisher.WaitForCountAsync(1, budget.Token);
        var deniedRequest = Assert.IsType<FrontendInputRequest>(
            publisher.Single("input.request").Data.Deserialize(FrontendEventJsonContext.Default.FrontendInputRequest));
        Assert.False(deniedRequest.AllowAlways ?? true);
        var displayed = Assert.IsType<string>(deniedRequest.Schema?.GetProperty("description").GetString());
        Assert.Contains("已启动", displayed, StringComparison.Ordinal);
        using var reviewed = JsonDocument.Parse(displayed);
        Assert.Equal(_workspace.Path, reviewed.RootElement.GetProperty("workingDirectory").GetString());
        var approvedPath = Assert.IsType<string>(reviewed.RootElement.GetProperty("argv")[0].GetString());
        Assert.True(Path.IsPathFullyQualified(approvedPath));
        Assert.Equal("sh", Path.GetFileName(approvedPath));
        Assert.Equal("printf '已启动' >> canary.txt", reviewed.RootElement.GetProperty("argv")[2].GetString());
        Assert.False(File.Exists(canary));
        Assert.True(presenter.TryCompleteInput(deniedRequest.RequestId, "always", string.Empty));
        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(() => deniedLaunch);
        Assert.Equal("process_approval_denied", failure.Code);
        Assert.Equal("This command can only be approved once.", failure.Message);
        Assert.False(File.Exists(canary));

        var approvedLaunch = InvokeAsync(functions, "process_spawn", command, owner, budget.Token);
        await publisher.WaitForCountAsync(2, budget.Token);
        var approvedRequest = Assert.IsType<FrontendInputRequest>(
            publisher.Published[1].Data.Deserialize(FrontendEventJsonContext.Default.FrontendInputRequest));
        Assert.False(presenter.TryCompleteInput(deniedRequest.RequestId, "accept", string.Empty));
        Assert.True(presenter.TryCompleteInput(approvedRequest.RequestId, "accept", string.Empty));
        var result = Assert.IsType<JsonElement>(await approvedLaunch);
        Assert.False(result.GetProperty("sandboxed").GetBoolean());
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("已启动", await File.ReadAllTextAsync(canary, budget.Token));
    }

    [Fact(Timeout = 30_000)]
    public async Task AnUnverifiedScriptCannotFallBackToProcessWidePermissions()
    {
        var functions = CreateFunctions(mode: ProcessSandboxMode.Off);
        var arguments = new AIFunctionArguments { ["executable"] = "unused" };
        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(() =>
            functions.Functions[0].InvokeAsync(arguments, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("process_session_required", failure.Code);
    }

    // ---------- profile shape ----------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SeatbeltAllowsNamedSystemServicesWithoutOpeningNetwork(bool hostRead, bool hasTerminal)
    {
        var profile = Classify(Policy(null)) with { HostRead = hostRead, NetworkAllowed = false };
        var rules = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile, hasTerminal);
        Assert.Contains("(deny network*)", rules);
        Assert.DoesNotContain("(allow network*)", rules);
        Assert.Contains("(allow mach-lookup (global-name \"com.apple.FSEvents\"))", rules);
        Assert.Contains("(allow mach-lookup (global-name \"com.apple.system.opendirectoryd.libinfo\"))", rules);
        Assert.Contains("(allow mach-lookup (global-name \"com.apple.bsd.dirhelper\"))", rules);
        Assert.Contains("(allow mach-lookup (global-name \"com.apple.SystemConfiguration.configd\"))", rules);
        Assert.Equal(4, rules.Split("(allow mach-lookup", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void ReadAndWriteDenialsRenderAsSandboxDenyRules()
    {
        var denied = Path.Combine(_workspace.Path, "secrets");
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            [_workspace.Path],
            [_workspace.Path],
            [denied],
            TrustedPaths: [],
            NetworkAllowed: false);

        var profileText = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile);

        Assert.Contains("(deny file-read* (subpath \"", profileText, StringComparison.Ordinal);
        Assert.Contains("(deny file-write* (subpath \"", profileText, StringComparison.Ordinal);
        // SBPL literals escape backslashes and quotes; the expected form mirrors the renderer.
        var expected = denied.Replace("\\", "\\\\").Replace("\"", "\\\"");
        Assert.Contains(expected, profileText, StringComparison.Ordinal);
        Assert.DoesNotContain("(allow mach-lookup)", profileText, StringComparison.Ordinal);
        Assert.Contains("(allow process-exec*)(allow process-fork)", profileText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNetSwitchFailsClosedUnderAnyDenial()
    {
        var withDeny = Classify(Policy(run: null, netAllow: "example.com:443", netDeny: "evil.com"));
        Assert.False(withDeny.NetworkAllowed, "a host denial keeps the network off entirely");

        var unqualified = Classify(Policy(run: null, netAllowAll: true));
        Assert.True(unqualified.NetworkAllowed);
    }

    [Fact]
    public void APlantedSymlinkCannotSteerAGrantToItsTarget()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The symlink stand-in needs a unix platform.");

        // The granted spelling is a symlink pointing outside itself: the steering guard drops
        // the grant instead of resolving it to the attacker-chosen target.
        var target = Directory.CreateDirectory(Path.Combine(_workspace.Path, "target"));
        var link = Path.Combine(_workspace.Path, "steer");
        File.CreateSymbolicLink(link, target.FullName);
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            [link],
            [],
            [],
            TrustedPaths: [],
            NetworkAllowed: false);

        var profileText = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile);

        Assert.DoesNotContain(target.FullName, profileText, StringComparison.Ordinal);
        Assert.DoesNotContain("(allow file-read* (subpath \"" + link, profileText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/tmp")]
    [InlineData("/private/tmp")]
    public void SeatbeltTempSubtreesCarryBothSpellingsWithoutFollowingPlantedLinks(string root)
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("The system temp alias is specific to macOS.");

        var name = $"maieutics-{Guid.NewGuid():N}";
        var directory = Directory.CreateDirectory(Path.Combine(root, name));
        try
        {
            var granted = Directory.CreateDirectory(Path.Combine(directory.FullName, "work")).FullName;
            var link = Path.Combine(directory.FullName, "link");
            Directory.CreateSymbolicLink(link, _workspace.Path);
            var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
                [granted, link], [granted, link, Path.Combine(link, "future")],
                [Path.Combine(granted, "private")], TrustedPaths: [], NetworkAllowed: false,
                WriteDeniedPaths: [Path.Combine(granted, "readonly")]);

            var rules = PolicyProcessSandboxPolicy.BuildSeatbeltProfile(profile);
            foreach (var prefix in new[] { "/tmp", "/private/tmp" })
            {
                var parent = Path.Combine(prefix, name);
                Assert.Contains($"(allow file-read* (subpath \"{parent}/work\")", rules);
                Assert.Contains($"(allow file-write* (subpath \"{parent}/work\")", rules);
                Assert.Contains($"(deny file-read* (subpath \"{parent}/work/private\")", rules);
                Assert.Contains($"(deny file-write* (subpath \"{parent}/work/readonly\")", rules);
                Assert.DoesNotContain($"(allow file-write* (subpath \"{parent}\")", rules);
                Assert.DoesNotContain($"{parent}/link", rules);
            }

            Assert.DoesNotContain(_workspace.Path, rules);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheSeatbeltRendererCarriesTheOriginalArgvAfterTheSeparator()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("The seatbelt renderer targets macOS.");

        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            ["/ws"],
            ["/tmp"],
            [],
            TrustedPaths: [],
            NetworkAllowed: false);

        var argv = PolicyProcessSandboxPolicy.RenderSeatbelt("/usr/bin/sandbox-exec", profile, "git", ["status", "--short"]);

        Assert.Equal("/usr/bin/sandbox-exec", argv[0]);
        Assert.Equal("-p", argv[1]);
        var separator = Array.IndexOf(argv.ToArray(), "--");
        Assert.True(separator > 0, "the separator precedes the requested argv");
        Assert.Equal(["git", "status", "--short"], argv.Skip(separator + 1).ToArray());
        var profileText = argv[2];
        Assert.Contains("subpath \"/ws\"", profileText, StringComparison.Ordinal);
        Assert.Contains("(deny network*)", profileText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBubblewrapRendererBindsAndSeparates()
    {
        var readable = Directory.CreateDirectory(Path.Combine(_workspace.Path, "readable")).FullName;
        var writable = Directory.CreateDirectory(Path.Combine(_workspace.Path, "writable")).FullName;
        var denied = Directory.CreateDirectory(Path.Combine(readable, "secret")).FullName;
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            [readable], [writable], [denied], TrustedPaths: [readable, writable], NetworkAllowed: false);

        var argv = PolicyProcessSandboxPolicy.RenderBubblewrap("/usr/bin/bwrap", profile, "git", ["status"]);

        Assert.Equal("/usr/bin/bwrap", argv[0]);
        Assert.Contains(argv, static argument => argument == "--ro-bind");
        Assert.Contains(argv, static argument => argument == "--bind");
        Assert.Contains(argv, static argument => argument == "--unshare-net");
        var separator = Array.IndexOf(argv.ToArray(), "--");
        Assert.Equal(["git", "status"], argv.Skip(separator + 1).ToArray());
    }

    [Fact]
    public void TheBubblewrapRendererMasksAncestorsOfBindings()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("This checks Unix namespace containment.");
        var child = Directory.CreateDirectory(Path.Combine(_workspace.Path, "granted-child")).FullName;
        var ancestor = PolicyProcessSandboxPolicy.ResolveRealPath(_workspace.Path) ?? _workspace.Path;
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            [], [child], [ancestor], TrustedPaths: [child], NetworkAllowed: false);

        var argv = PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", profile, "unused", []).ToList();

        var mask = argv.IndexOf("--tmpfs");
        Assert.True(mask >= 0, "A denied ancestor must hide its granted descendant mounts.");
        Assert.Equal(ancestor, argv[mask + 1]);
        Assert.True(mask > argv.IndexOf("--bind"), "Denial masks must be applied after descendant grants.");
    }

    [Fact]
    public void TheBubblewrapRendererMasksTheSyntheticSharedTemp()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This checks Linux's synthetic /tmp path without host aliases.");
        var denied = PolicyProcessSandboxPolicy.ResolveRealPath("/tmp") ?? "/tmp";
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            [], [], ["/tmp"], TrustedPaths: [], NetworkAllowed: false);

        var argv = PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", profile, "unused", []).ToList();

        var mask = argv.IndexOf("--tmpfs");
        Assert.True(mask >= 0, "Synthetic namespace directories also participate in deny-wins.");
        Assert.Equal(denied, argv[mask + 1]);
    }

    [Fact]
    public void TheBubblewrapRendererBindsSystemTempWritableWithoutDuplicateSyntheticDir()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("This checks Linux bubblewrap mount arguments.");
        var resolvedTmp = PolicyProcessSandboxPolicy.ResolveRealPath("/tmp") ?? "/tmp";
        var writableProfile = new PolicyProcessSandboxPolicy.SandboxProfile(
            ["/tmp"], ["/tmp"], [], TrustedPaths: ["/tmp"], NetworkAllowed: false);

        var argv = PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", writableProfile, "unused", []).ToList();

        var bindIndex = argv.IndexOf("--bind");
        Assert.True(bindIndex >= 0);
        Assert.Equal(resolvedTmp, argv[bindIndex + 1]);
        Assert.Equal(resolvedTmp, argv[bindIndex + 2]);
        if (resolvedTmp == "/tmp")
            Assert.DoesNotContain("--dir", argv);

        var deniedProfile = new PolicyProcessSandboxPolicy.SandboxProfile(
            ["/tmp"], ["/tmp"], ["/tmp"], TrustedPaths: ["/tmp"], NetworkAllowed: false);
        var deniedArgv = PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", deniedProfile, "unused", []).ToList();
        var mask = deniedArgv.IndexOf("--tmpfs");
        Assert.True(mask >= 0);
        Assert.Equal(resolvedTmp, deniedArgv[mask + 1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBubblewrapRendererAlwaysRefusesARootDenial(bool includeBindings)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("This checks the Unix filesystem root.");
        string[] bindings = includeBindings ? [_workspace.Path] : [];
        var profile = new PolicyProcessSandboxPolicy.SandboxProfile(
            bindings, [], ["/"], TrustedPaths: bindings, NetworkAllowed: false);

        Assert.Throws<NotSupportedException>(() =>
            PolicyProcessSandboxPolicy.RenderBubblewrap("bwrap", profile, "unused", []));
    }

    // ---------- the spawn tool over real processes ----------

    [Fact(Timeout = 30_000)]
    public async Task TheToolRunsARealProcessAndCapturesItsOutput()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var functions = CreateFunctions();
        var result = (JsonElement)(await InvokeAsync(functions, "process_spawn", $$"""
            {"executable":"/bin/sh","arguments":["-c","echo planned; echo oops 1>&2"],"timeoutMs":10000}
            """))!;

        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("planned\n", result.GetProperty("stdout").GetString());
        Assert.Equal("oops\n", result.GetProperty("stderr").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task TheToolForwardsStdinAndSurfacesANonZeroExit()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var functions = CreateFunctions();
        var result = (JsonElement)(await InvokeAsync(functions, "process_spawn", """
            {"executable":"/bin/sh","arguments":["-c","cat; exit 3"],"stdin":"piped\n","timeoutMs":10000}
            """))!;

        Assert.Equal(3, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("piped\n", result.GetProperty("stdout").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task TheToolRefusesARunDeniedExecutable()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var functions = CreateFunctions(denied: "/usr/bin/curl", kind: PermissionKind.Run);
        var failure = await Record.ExceptionAsync(() => InvokeAsync(functions, "process_spawn", """
            {"executable":"/usr/bin/curl","arguments":["http://example.com"]}
            """));

        Assert.Equal("process_spawn_denied", Assert.IsType<AgentToolException>(failure).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheToolRunsSandboxedWithoutARunGrant()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows has no process sandbox launcher.");
        if (OperatingSystem.IsLinux() && PolicyProcessSandboxPolicy.LocateBubblewrap(null) is null)
            Assert.Skip("The real Linux sandbox test requires bubblewrap.");

        var functions = CreateFunctions(mode: ProcessSandboxMode.Require, runRules: PermissionKindRules.Empty);
        var result = Assert.IsType<JsonElement>(await InvokeAsync(functions, "process_spawn", """
            {"executable":"/bin/echo","arguments":["hi"]}
            """, cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(result.GetProperty("sandboxed").GetBoolean());
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("hi\n", result.GetProperty("stdout").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task TheTimeoutKillsTheProcessTreeAndReportsIt()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var functions = CreateFunctions();
        var result = (JsonElement)(await InvokeAsync(functions, "process_spawn", """
            {"executable":"/bin/sh","arguments":["-c","echo partial; sleep 30"],"timeoutMs":500}
            """))!;

        Assert.True(result.GetProperty("timedOut").GetBoolean());
        Assert.Equal("partial\n", result.GetProperty("stdout").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task AWorkingDirectoryInsideTheWorkspaceRunsTheChildThere()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var inside = Path.Combine(_workspace.Path, "project");
        Directory.CreateDirectory(inside);
        var marker = Path.Combine(inside, "cwd-marker.txt");
        var functions = CreateFunctions(mode: ProcessSandboxMode.Off);
        var result = Assert.IsType<JsonElement>(await InvokeAsync(functions, "process_spawn", $$"""
            {"executable":"/bin/sh","arguments":["-c","touch cwd-marker.txt"],"cwd":{{JsonSerializer.Serialize(inside)}}}
            """, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.True(File.Exists(marker), "the child ran in the requested workspace directory");
    }

    [Fact(Timeout = 30_000)]
    public async Task AWorkingDirectoryOutsideTheWorkspaceIsRejected()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var outside = Path.GetTempPath();
        var functions = CreateFunctions(mode: ProcessSandboxMode.Off);
        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(() => InvokeAsync(
            functions, "process_spawn", $$"""
            {"executable":"/bin/sh","arguments":["-c","true"],"cwd":{{JsonSerializer.Serialize(outside)}}}
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("process_spawn_cwd_forbidden", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task AMissingWorkingDirectoryIsRejected()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var missing = Path.Combine(_workspace.Path, $"missing-{Guid.NewGuid():N}");
        var functions = CreateFunctions(mode: ProcessSandboxMode.Off);
        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(() => InvokeAsync(
            functions, "process_spawn", $$"""
            {"executable":"/bin/sh","arguments":["-c","true"],"cwd":{{JsonSerializer.Serialize(missing)}}}
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("process_spawn_cwd_unavailable", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task OutputPastTheCapIsTruncatedWithoutKillingTheChild()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var functions = CreateFunctions();
        // ~272 KiB of output against the 256 KiB per-stream cap: the child must still exit
        // cleanly with code 0 — the cap bounds the capture, never the execution.
        var result = (JsonElement)(await InvokeAsync(functions, "process_spawn", """
            {"executable":"/bin/sh","arguments":["-c","i=0; while [ $i -lt 16384 ]; do printf '0123456789ABCDEF\n'; i=$((i+1)); done; echo done"],"timeoutMs":30000}
            """))!;

        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.True(result.GetProperty("outputTruncated").GetBoolean());
        var stdout = result.GetProperty("stdout").GetString() ?? string.Empty;
        Assert.True(stdout.Length <= 256 * 1_024 + 1_024, "the captured prefix respects the cap");
        Assert.DoesNotContain("done\n", stdout, StringComparison.Ordinal);
    }

    [Fact(Timeout = 30_000)]
    public async Task NonUtf8OutputFailsTyped()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The shell stand-in is unix sh.");

        var functions = CreateFunctions();
        // Octal escapes are POSIX printf; dash (Ubuntu's /bin/sh) does not support \xHH and
        // would emit the request literally instead of the invalid byte.
        var failure = await Record.ExceptionAsync(() => InvokeAsync(functions, "process_spawn", """
            {"executable":"/bin/sh","arguments":["-c","printf \\\\377"],"timeoutMs":10000}
            """));

        Assert.Equal("process_spawn_output_not_utf8", Assert.IsType<AgentToolException>(failure).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task EnvironmentNameSelectionFiltersTheChildEnvironment()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Assert.Skip("The env-printing stand-in is unix env.");

        var functions = CreateFunctions();
        var result = (JsonElement)(await InvokeAsync(functions, "process_spawn", """
            {"executable":"/usr/bin/env","environmentNames":["TERM"],"timeoutMs":10000}
            """))!;

        var printed = result.GetProperty("stdout").GetString() ?? string.Empty;
        Assert.Contains("TERM=", printed, StringComparison.Ordinal);
        Assert.DoesNotContain("PATH=", printed, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMacOsSandboxedSpawnCannotReadOutsideItsReadableSet()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) Assert.Skip("The seatbelt launcher is macOS-only.");

        // A canary under the shared temporary directory, with the session's read rules denying
        // exactly that tree: the sandboxed read of the canary fails while the same unsandboxed
        // read (mode Off) succeeds. The read denial rides an explicit deny rule.
        var deniedTree = Path.GetTempPath();
        var canary = Path.Combine(deniedTree, $"mc-sandbox-canary-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(canary, "canary\n", TestContext.Current.CancellationToken);
        try
        {
            var sandboxed = (JsonElement)(await InvokeAsync(
                CreateFunctions(denied: deniedTree, kind: PermissionKind.Read, mode: ProcessSandboxMode.Require),
                "process_spawn",
                $$"""{"executable":"/bin/cat","arguments":["{{JsonEncoded(canary)}}"],"timeoutMs":20000}"""))!;
            Assert.NotEqual(0, sandboxed.GetProperty("exitCode").GetInt32());
            Assert.NotEqual("canary\n", sandboxed.GetProperty("stdout").GetString());

            var unsandboxed = (JsonElement)(await InvokeAsync(
                CreateFunctions(mode: ProcessSandboxMode.Off),
                "process_spawn",
                $$"""{"executable":"/bin/cat","arguments":["{{JsonEncoded(canary)}}"],"timeoutMs":20000}"""))!;
            Assert.Equal(0, unsandboxed.GetProperty("exitCode").GetInt32());
            Assert.Equal("canary\n", unsandboxed.GetProperty("stdout").GetString());
        }
        finally
        {
            File.Delete(canary);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AMacOsSandboxedSpawnWritesInsideItsWritableSet()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) Assert.Skip("The seatbelt launcher is macOS-only.");

        // The positive direction of the same sandbox: the workspace root is writable by the
        // spawn baseline, and the write lands through the real seatbelt wrapper.
        var target = Path.Combine(_workspace.Path, $"written-{Guid.NewGuid():N}.txt");
        var result = (JsonElement)(await InvokeAsync(
            CreateFunctions(mode: ProcessSandboxMode.Require),
            "process_spawn",
            $$"""{"executable":"/bin/sh","arguments":["-c","echo payload > {{JsonEncoded(target)}}"],"timeoutMs":20000}"""))!;

        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("payload\n", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
    }

    // ---------- helpers ----------

    [Fact(Timeout = 30_000)]
    public async Task AFailedLauncherStartStillDeletesTheLaunchOwnedTemporaryTree()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var temporary = Directory.CreateDirectory(Path.Combine(_workspace.Path, "launch-owned")).FullName;
        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(new PermissionLayer()), new NullVariableSource());
        var functions = new ProcessSpawnFunctions(
            new ProcessExecution(new MissingLauncherSandbox(temporary)), acquirer, SessionWorkspaceRouter.Fixed(Workspace.Create(_workspace.Path, _workspace.Path)));
        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(() => InvokeAsync(
            functions, "process_spawn", """{"executable":"unused"}"""));
        Assert.Equal("process_spawn_failed", failure.Code);
        Assert.False(Directory.Exists(temporary), "A launcher start failure must release the plan's owned filesystem resources.");
    }

    [Fact]
    public void ExistingBuildCachePathsJoinTheWritableSandboxMounts()
    {
        var cache = Directory.CreateTempSubdirectory("maieutics-cache-test-").FullName;
        var missing = Path.Combine(cache, "missing");
        try
        {
            var writable = new EffectivePolicy(
                new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Write] = new() { Allow = ["/workspace"] }
                },
                EffectivePolicy.Default.Variables);
            var profile = PolicyProcessSandboxPolicy.Classify(
                writable,
                "/bin/echo",
                [],
                sandboxedTemporaryDirectory: Path.Combine(Path.GetTempPath(), $"sandbox-{Guid.NewGuid():N}"),
                buildCachePaths: [cache, missing]);

            Assert.Contains(cache, profile.WritablePaths);
            Assert.Contains(cache, profile.TrustedPaths);
            Assert.DoesNotContain(missing, profile.WritablePaths);

            // A Read-Only baseline grants no write, so opt-in caches stay out of its sandbox.
            var readOnly = PolicyProcessSandboxPolicy.Classify(
                EffectivePolicy.Default,
                "/bin/echo",
                [],
                sandboxedTemporaryDirectory: Path.Combine(Path.GetTempPath(), $"sandbox-{Guid.NewGuid():N}"),
                buildCachePaths: [cache]);
            Assert.DoesNotContain(cache, readOnly.WritablePaths);
        }
        finally
        {
            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task APlatformWithoutALauncherReviewsPersistentShellsAndKeepsInput()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The test uses a unix shell path; the launcher-absence seam is platform-neutral.");
        var sandbox = new PolicyProcessSandboxPolicy(
            ProcessSandboxMode.Prefer,
            locateSeatbelt: () => null,
            locateBubblewrap: () => null);
        var approval = new AlwaysApprovingProcessApproval();
        var execution = new ProcessExecution(sandbox, approval);
        var session = AgentSessionId.Create();

        var persistent = await execution.PrepareAsync(
            EffectivePolicy.Default, "/bin/sh", ["-i"], "/", "terminal_run", "terminal_start_failed",
            session, outsideSandbox: false, reviewable: true, TestContext.Current.CancellationToken,
            hasTerminal: true, allowTerminalInputAfterApproval: true);
        Assert.False(persistent.Sandboxed, "no launcher means the approved launch runs unwrapped");
        Assert.True(persistent.AllowsTerminalInput, "a persistent shell remains interactive after approval");

        var oneShot = await execution.PrepareAsync(
            EffectivePolicy.Default, "/bin/sh", ["-c", "true"], "/", "process_spawn", "process_spawn_failed",
            session, outsideSandbox: false, reviewable: true, TestContext.Current.CancellationToken,
            allowTerminalInputAfterApproval: false);
        Assert.False(oneShot.AllowsTerminalInput, "an approved one-shot still cannot receive terminal input");
    }

    private sealed class AlwaysApprovingProcessApproval : IProcessExecutionApproval
    {
        public ValueTask<AgentToolApprovalDecision> RequestAsync(
            ProcessExecutionApprovalRequest request, CancellationToken cancellationToken)
        {
            _ = request;
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new AgentToolApprovalDecision(true, "Approved by the test.", true));
        }
    }

    private sealed class MissingLauncherSandbox(string temporary) : IProcessSandboxPolicy
    {
        public ProcessLaunchPlan Plan(EffectivePolicy policy, string executable, IReadOnlyList<string> arguments,
            bool outsideSandbox = false, string? workingDirectory = null, bool hasTerminal = false,
            AgentSessionId? sessionId = null) =>
            ProcessLaunchPlan.Launch([Path.Combine(temporary, "missing-launcher")],
                new Dictionary<string, string?>(), sandboxed: true, temporary);

        public ProcessSandboxStatus GetStatus(AgentSessionId? sessionId = null, string? workspaceRoot = null) =>
            new("Prefer", LauncherAvailable: false, Launcher: null, "No launcher.");
    }

    private static string JsonEncoded(string value)
    {
        return JsonEncodedText.Encode(value).ToString();
    }

    private ProcessSpawnFunctions CreateFunctions(
        string? denied = null,
        ProcessSandboxMode mode = ProcessSandboxMode.Prefer,
        PermissionKind kind = PermissionKind.Run,
        PermissionKindRules? runRules = null)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>
        {
            [PermissionKind.Run] = runRules ?? new PermissionKindRules { AllowAll = true }
        };
        if (denied is not null)
        {
            kinds[kind] = kind == PermissionKind.Run
                ? new PermissionKindRules { AllowAll = true, Deny = [denied] }
                : new PermissionKindRules { Deny = [denied] };
        }

        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(new PermissionLayer { Kinds = kinds }),
            new NullVariableSource());
        return new ProcessSpawnFunctions(
            new ProcessExecution(new PolicyProcessSandboxPolicy(mode, tempRoot: TestApplicationPaths.Default)),
            acquirer,
            SessionWorkspaceRouter.Fixed(Workspace.Create(_workspace.Path, _workspace.Path)));
    }

    private static EffectivePolicy Policy(
        PermissionKindRules? run,
        string? writeAllow = null,
        string? netAllow = null,
        bool netAllowAll = false,
        string? netDeny = null)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        if (run is not null) kinds[PermissionKind.Run] = run;
        if (writeAllow is not null) kinds[PermissionKind.Write] = new() { Allow = [writeAllow] };
        if (netAllow is not null || netAllowAll || netDeny is not null)
            kinds[PermissionKind.Net] = new()
            {
                Allow = netAllowAll ? [] : [netAllow ?? "example.com:443"],
                AllowAll = netAllowAll,
                Deny = netDeny is null ? [] : [netDeny]
            };
        return PermissionLayerStore.Build(
            [new PermissionLayer { Kinds = kinds }],
            new VariableTable(new NullVariableSource()));
    }

    private static PolicyProcessSandboxPolicy.SandboxProfile Classify(EffectivePolicy policy)
    {
        return PolicyProcessSandboxPolicy.Classify(policy, "git", []);
    }

    private static async Task<object?> InvokeAsync(
        ProcessSpawnFunctions functions,
        string name,
        string argumentsJson,
        AgentSessionId? sessionId = null,
        CancellationToken? cancellationToken = null)
    {
        var function = functions.Functions.Single(candidate => candidate.Name == name);
        using var document = JsonDocument.Parse(argumentsJson);
        return await function.InvokeAsync(
            new AIFunctionArguments(document.RootElement.EnumerateObject().ToDictionary(
                    static property => property.Name,
                    static property => (object?)property.Value.Clone()))
            {
                Context = new Dictionary<object, object?>
                {
                    [typeof(AgentSessionId)] = sessionId ?? AgentSessionId.Create()
                }
            },
            cancellationToken ?? TestContext.Current.CancellationToken);
    }

    private sealed class FixedLayerSource(PermissionLayer appDefaults) : IPermissionLayerSource
    {
        public PermissionLayer AppDefaults => appDefaults;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    private sealed class NullVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name)
        {
            return null;
        }
    }
}
