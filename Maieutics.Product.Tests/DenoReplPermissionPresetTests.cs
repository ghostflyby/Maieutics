using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>The Deno REPL shares the workspace plane with the model tools: the broker baseline
/// always reads the workspace root and every mounted project target, writes them only under the
/// writable presets, and keeps the module, socket, environment, and import grants unchanged. The
/// host-derived pre-cache computes the same policy the kernel-derived launch uses.</summary>
public sealed class DenoReplPermissionPresetTests
{
    [Theory]
    [InlineData("read-only", false)]
    [InlineData("workspace-write", true)]
    [InlineData("full-access", true)]
    public void TheBrokerBaselineCarriesTheWorkspacePlaneUnderEveryPreset(
        string presetName,
        bool writesAllowed)
    {
        var preset = PermissionPresets.Parse(presetName);
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var snapshot = context.Capture();
        var moduleDirectory = Path.Combine(workspace.Path, "modules");
        var configFile = Path.Combine(workspace.Path, "deno.json");
        var lockFile = Path.Combine(workspace.Path, "deno.lock");
        var esbuildWasm = Path.Combine(workspace.Path, "esbuild.wasm");

        var policy = DenoReplPolicyBuilder.Build(
            moduleDirectory,
            context.RootPath,
            configFile,
            lockFile,
            ControlAddressForTests(),
            esbuildWasm,
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(preset),
            ownerSessionId: null,
            workspaceSnapshot: snapshot,
            preset: preset);

        var read = policy.For(PermissionKind.Read).Allow;
        Assert.Contains(context.RootPath, read);
        Assert.Contains(project, read);
        Assert.Contains(moduleDirectory, read);
        Assert.Contains(configFile, read);
        Assert.Contains(lockFile, read);
        Assert.Contains(esbuildWasm, read);

        var write = policy.For(PermissionKind.Write).Allow;
        foreach (var tempPath in WorkspacePermissionSurface.SystemTempPaths())
        {
            Assert.Equal(writesAllowed, read.Contains(tempPath));
            Assert.Equal(writesAllowed, write.Contains(tempPath));
        }

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.RootPath)), policy.WorkingDirectory);
        if (writesAllowed)
        {
            Assert.Contains(context.RootPath, write);
            Assert.Contains(project, write);
        }
        else
        {
            Assert.DoesNotContain(context.RootPath, write);
            Assert.DoesNotContain(project, write);
        }

        Assert.Equal(["jsr.io:443"], policy.For(PermissionKind.Import).Allow);
        Assert.Contains("jsr.io:443", policy.For(PermissionKind.Net).Allow);
        Assert.Contains(DenoReplEnvironment.SessionId, policy.For(PermissionKind.Env).Allow);
        Assert.DoesNotContain("HOME", policy.For(PermissionKind.Env).Allow);

        // The host-derived static shell is rendered from this same policy, so the mounted
        // targets reach the worker-as-actor spawn under the same tier.
        var shell = DenoPermissionRenderer.BuildHostReplPermissions(policy);
        Assert.NotNull(shell);
        Assert.NotNull(shell.Read);
        Assert.Contains(context.RootPath, JsonStrings(shell.Read.Value));
        Assert.Contains(project, JsonStrings(shell.Read.Value));
        // The host shell renders no write key when the policy carries no write grants (the
        // Windows ReadOnly case); the deny-by-default shell must never name a workspace path.
        if (writesAllowed)
        {
            Assert.NotNull(shell.Write);
            Assert.Contains(context.RootPath, JsonStrings(shell.Write.Value));
            Assert.Contains(project, JsonStrings(shell.Write.Value));
        }
        else if (shell.Write is { } renderedWrite)
        {
            Assert.DoesNotContain(context.RootPath, JsonStrings(renderedWrite));
            Assert.DoesNotContain(project, JsonStrings(renderedWrite));
        }
    }

    [Theory]
    [InlineData("read-only", false)]
    [InlineData("workspace-write", true)]
    [InlineData("full-access", true)]
    public void ThePresetOnlyChangesTheWorkspacePlaneOfTheReplBaseline(
        string presetName,
        bool writesAllowed)
    {
        var preset = PermissionPresets.Parse(presetName);
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var moduleDirectory = Path.Combine(workspace.Path, "modules");
        var configFile = Path.Combine(workspace.Path, "deno.json");
        var lockFile = Path.Combine(workspace.Path, "deno.lock");
        var esbuildWasm = Path.Combine(workspace.Path, "esbuild.wasm");
        var controlAddress = ControlAddressForTests();

        var withWorkspace = DenoReplPolicyBuilder.Build(
            moduleDirectory,
            context.RootPath,
            configFile,
            lockFile,
            controlAddress,
            esbuildWasm,
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(preset),
            ownerSessionId: null,
            workspaceSnapshot: context.Capture(),
            preset: preset);
        var withoutWorkspace = DenoReplPolicyBuilder.Build(
            moduleDirectory,
            context.RootPath,
            configFile,
            lockFile,
            controlAddress,
            esbuildWasm,
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(preset),
            ownerSessionId: null);

        foreach (var kind in new[]
                 {
                     PermissionKind.Net, PermissionKind.Env, PermissionKind.Run,
                     PermissionKind.Ffi, PermissionKind.Sys, PermissionKind.Import
                 })
            AssertEquivalentRules(kind, withoutWorkspace, withWorkspace);
        Assert.DoesNotContain(project, withoutWorkspace.For(PermissionKind.Read).Allow);
        Assert.Contains(project, withWorkspace.For(PermissionKind.Read).Allow);
        Assert.Equal(
            writesAllowed,
            withWorkspace.For(PermissionKind.Write).Allow.Contains(context.RootPath));
        Assert.Equal(
            writesAllowed,
            withWorkspace.For(PermissionKind.Write).Allow.Contains(project));
    }

    [Fact]
    public void TheDerivedOverlayDeniesInstructionSurfacesInsideMountedProjects()
    {
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var sourceDirectory = Directory.CreateDirectory(Path.Combine(project, "src")).FullName;
        var skillDirectory = Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", "x")).FullName;
        var projectAgents = Path.Combine(project, "AGENTS.md");
        var projectSkill = Path.Combine(skillDirectory, "SKILL.md");
        var ordinaryFile = Path.Combine(sourceDirectory, "main.ts");
        File.WriteAllText(projectAgents, "instructions\n");
        File.WriteAllText(projectSkill, "skill\n");
        File.WriteAllText(ordinaryFile, "export const value = 1;\n");
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var logicalAgents = Path.Combine(context.RootPath, "projects", "linked", "AGENTS.md");
        var logicalSkill = Path.Combine(context.RootPath, "projects", "linked", ".agents", "skills", "x", "SKILL.md");
        var logicalAgentsDirectory = Path.Combine(context.RootPath, "projects", "linked", ".agents");

        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null,
            workspaceSnapshot: context.Capture());

        Assert.False(DenoPermissionResolver.Resolve(policy, "write", projectAgents).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", projectSkill).IsAllowed);
        // The broker matches lexically: the logical projects/<name> spelling hits the root
        // allow, so the overlay must deny it as well as the physical target spelling.
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", logicalAgents).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", logicalSkill).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", logicalAgentsDirectory).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(
            policy, "write", Path.Combine(project, ".agents")).IsAllowed);
        // A .agents directory denied as a directory still covers children created after
        // acquisition within the documented residual.
        var newLogicalSkill = Path.Combine(logicalAgentsDirectory, "skills", "new", "SKILL.md");
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", newLogicalSkill).IsAllowed);

        // The deny overlay is surface-specific: the rest of the mounted project stays writable.
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", ordinaryFile).IsAllowed);
        Assert.Contains(project, policy.For(PermissionKind.Write).Allow);
        // The workspace root and the snapshot root are the same directory; the shared walk must
        // emit each instruction surface once.
        Assert.Single(
            policy.For(PermissionKind.Write).Deny,
            path => string.Equals(path, projectAgents, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASingleSkillInstructionAllowSurvivesTheDerivedOverlay(bool allowDirectory)
    {
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var sourceDirectory = Directory.CreateDirectory(Path.Combine(project, "src")).FullName;
        var skillDirectory = Directory.CreateDirectory(
            Path.Combine(project, ".agents", "skills", "my-skill")).FullName;
        var otherSkillDirectory = Directory.CreateDirectory(
            Path.Combine(project, ".agents", "skills", "other")).FullName;
        var allowedSkill = Path.Combine(skillDirectory, "SKILL.md");
        var unallowedSkill = Path.Combine(otherSkillDirectory, "SKILL.md");
        var ordinaryFile = Path.Combine(sourceDirectory, "main.ts");
        File.WriteAllText(allowedSkill, "skill\n");
        File.WriteAllText(unallowedSkill, "other\n");
        File.WriteAllText(ordinaryFile, "export const value = 1;\n");
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var snapshot = context.Capture();
        var physicalAgents = Path.Combine(project, ".agents");
        var logicalAgents = Path.Combine(context.RootPath, "projects", "linked", ".agents");
        var logicalSkill = Path.Combine(logicalAgents, "skills", "my-skill", "SKILL.md");
        var logicalUnallowedSkill = Path.Combine(logicalAgents, "skills", "other", "SKILL.md");
        var allow = allowDirectory ? skillDirectory : allowedSkill;

        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            new PermissionPolicyAcquirer(
                () => new FixedLayerSource(new PermissionLayer
                {
                    Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                    {
                        [PermissionKind.Instructions] = new() { Allow = [allow] }
                    }
                }),
                new NullVariableSource()),
            ownerSessionId: null,
            workspaceSnapshot: snapshot);

        // Denying .agents to cover future files must not win over an allow for a skill inside
        // it: the broker's path-boundary match would refuse the allowed child under both its
        // physical and its logical projects/<name> spelling.
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", physicalAgents).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", logicalAgents).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", allowedSkill).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", logicalSkill).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", ordinaryFile).IsAllowed);

        // The walk still denies the unallowed sibling under both spellings.
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", unallowedSkill).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", logicalUnallowedSkill).IsAllowed);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheReplPolicyExcludesWithheldMountedProjectTargets()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var cancellationToken = deadline.Token;
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "instructions\n");
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");

        var replacement = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "replacement")).FullName;
        File.WriteAllText(Path.Combine(replacement, "AGENTS.md"), "replacement\n");
        await TempArea.DeleteAsync(project, cancellationToken);
        Directory.Move(replacement, project);
        var withheld = Workspace.Create(WorkspaceHome.Ensure(workspace.Path, workspace.Path)).Capture();
        var withheldLinks = withheld.Links ??
                            throw new InvalidOperationException("the captured workspace has no managed links");
        Assert.Equal(WorkspaceLinkState.IdentityChanged, withheldLinks.HealthByName["linked"].State);

        var withheldPolicy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null,
            workspaceSnapshot: withheld);

        Assert.DoesNotContain(project, withheldPolicy.For(PermissionKind.Read).Allow);
        Assert.DoesNotContain(project, withheldPolicy.For(PermissionKind.Write).Allow);
        Assert.DoesNotContain(
            Path.Combine(project, "AGENTS.md"),
            withheldPolicy.For(PermissionKind.Write).Deny);

        await TempArea.DeleteAsync(project, cancellationToken);
        var missing = Workspace.Create(WorkspaceHome.Ensure(workspace.Path, workspace.Path)).Capture();
        var missingLinks = missing.Links ??
                           throw new InvalidOperationException("the captured workspace has no managed links");
        Assert.Equal(WorkspaceLinkState.TargetMissing, missingLinks.HealthByName["linked"].State);
        var missingPolicy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null,
            workspaceSnapshot: missing);
        Assert.DoesNotContain(project, missingPolicy.For(PermissionKind.Read).Allow);
        Assert.DoesNotContain(project, missingPolicy.For(PermissionKind.Write).Allow);
    }

    [Theory]
    [InlineData("read-only", false)]
    [InlineData("workspace-write", true)]
    public void AnOmittedPresetFallsBackToTheAcquirer(string presetName, bool writesAllowed)
    {
        var preset = PermissionPresets.Parse(presetName);
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var snapshot = context.Capture();

        // The builder must not pin workspace-write for a caller that omits the tier: the
        // acquirer's per-acquisition preset is authoritative.
        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(preset),
            ownerSessionId: null,
            workspaceSnapshot: snapshot);

        Assert.Equal(writesAllowed, policy.For(PermissionKind.Write).Allow.Contains(context.RootPath));
        Assert.Equal(writesAllowed, policy.For(PermissionKind.Write).Allow.Contains(project));
        Assert.Contains(context.RootPath, policy.For(PermissionKind.Read).Allow);
        Assert.Contains(project, policy.For(PermissionKind.Read).Allow);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheHostDerivedPreCacheComputesThePresetAwarePolicy()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The scripted fake launcher is a POSIX shell script.");

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(20));
        using var workspace = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(workspace.ParentPath, "project")).FullName;
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        context.OpenLink(project, "linked");
        var snapshot = context.Capture();
        var moduleDirectory = Path.Combine(workspace.Path, "modules");
        Directory.CreateDirectory(moduleDirectory);
        var configFile = Path.Combine(workspace.Path, "deno.json");
        var lockFile = Path.Combine(workspace.Path, "deno.lock");
        var esbuildWasm = Path.Combine(workspace.Path, "esbuild.wasm");
        await File.WriteAllTextAsync(esbuildWasm, "wasm", cancellation.Token);
        var executable = await WriteFakeDenoAsync(workspace.Path, esbuildWasm, cancellation.Token);
        var controlAddress = ControlAddressForTests();
        var registrar = new RecordingReplPolicyRegistrar();

        var prepared = await DenoReplPolicyCache.PrepareAsync(
            registrar,
            executable,
            moduleDirectory,
            context.RootPath,
            configFile,
            lockFile,
            controlAddress,
            WindowsPipeNameForTests(),
            "preset-session",
            AgentSessionId.Create(),
            TestPermissionPolicies.Unconfigured(),
            NullLogger.Instance,
            cancellation.Token,
            workspaceSnapshot: snapshot);

        Assert.NotNull(prepared);
        Assert.Same(prepared, registrar.Policy);
        Assert.Contains(context.RootPath, prepared.For(PermissionKind.Read).Allow);
        Assert.Contains(project, prepared.For(PermissionKind.Read).Allow);
        Assert.Contains(context.RootPath, prepared.For(PermissionKind.Write).Allow);
        Assert.Contains(project, prepared.For(PermissionKind.Write).Allow);

        var direct = DenoReplPolicyBuilder.Build(
            moduleDirectory,
            context.RootPath,
            configFile,
            lockFile,
            controlAddress,
            esbuildWasm,
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null,
            workspaceSnapshot: snapshot);
        foreach (var kind in Enum.GetValues<PermissionKind>())
            AssertEquivalentRules(kind, direct, prepared);
    }

    [Theory]
    [InlineData("/tmp", "/private/tmp")]
    [InlineData("/private/tmp", "/tmp")]
    public void MacOsReplTempDenialsBlockBothSpellings(string deniedRoot, string requestedRoot)
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("The /tmp <-> /private/tmp alias is macOS-specific.");

        using var workspace = TemporaryWorkspace.Create();
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        var snapshot = context.Capture();
        var deniedTarget = Path.Combine(deniedRoot, "maieutics-denied");
        var requestedTarget = Path.Combine(requestedRoot, "maieutics-denied", "file.txt");
        var allowedTarget = Path.Combine(requestedRoot, "maieutics-allowed", "file.txt");
        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Read] = new() { Deny = [deniedTarget] },
                    [PermissionKind.Write] = new() { Deny = [deniedTarget] }
                }
            }),
            new NullVariableSource());

        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            acquirer,
            ownerSessionId: null,
            workspaceSnapshot: snapshot,
            preset: PermissionPreset.WorkspaceWrite);

        Assert.True(DenoPermissionResolver.Resolve(policy, "read", allowedTarget).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", allowedTarget).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", requestedTarget).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", requestedTarget).IsAllowed);
    }

    private static IEnumerable<string?> JsonStrings(System.Text.Json.JsonElement element)
    {
        return element.EnumerateArray().Select(static value => value.GetString());
    }

    private static void AssertEquivalentRules(
        PermissionKind kind,
        EffectivePolicy expected,
        EffectivePolicy actual)
    {
        var expectedRules = expected.For(kind);
        var actualRules = actual.For(kind);
        Assert.Equal(expectedRules.AllowAll, actualRules.AllowAll);
        Assert.Equal(expectedRules.DenyAll, actualRules.DenyAll);
        Assert.Equal(expectedRules.Allow, actualRules.Allow);
        Assert.Equal(expectedRules.Deny, actualRules.Deny);
    }

    private static string ControlAddressForTests()
    {
        return OperatingSystem.IsWindows()
            ? $"127.0.0.1:{Random.Shared.Next(20000, 60000)}"
            : ReplControlHost.CreateControlAddress(TestApplicationPaths.Default);
    }

    private static string? WindowsPipeNameForTests()
    {
        return OperatingSystem.IsWindows() ? $"mc-test-{Guid.NewGuid():N}" : null;
    }

    private static async Task<string> WriteFakeDenoAsync(
        string directory,
        string esbuildWasm,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, "fake-deno.sh");
        var location = new Uri(esbuildWasm).AbsoluteUri;
        await File.WriteAllTextAsync(
            path,
            $"#!/bin/sh\nprintf '%s\\n' '{location}'\n",
            cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private sealed class FixedLayerSource(PermissionLayer appDefaults) : IPermissionLayerSource
    {
        public PermissionLayer AppDefaults => appDefaults;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    private sealed class NullVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }

    private sealed class RecordingReplPolicyRegistrar : IReplPolicyRegistrar
    {
        internal EffectivePolicy? Policy { get; private set; }

        public void RegisterReplPolicy(string sessionId, EffectivePolicy policy) => Policy = policy;

        public void UnregisterReplPolicy(string sessionId) => Policy = null;
    }
}
