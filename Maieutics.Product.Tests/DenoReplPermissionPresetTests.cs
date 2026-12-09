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
        if (OperatingSystem.IsWindows()) Assert.Skip("Creating a mounted project link needs a privilege on Windows.");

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

        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            ControlAddressForTests(),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            WindowsPipeNameForTests(),
            TestPermissionPolicies.Unconfigured(PermissionPreset.WorkspaceWrite),
            ownerSessionId: null,
            workspaceSnapshot: context.Capture(),
            preset: PermissionPreset.WorkspaceWrite);

        Assert.False(DenoPermissionResolver.Resolve(policy, "write", projectAgents).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "write", projectSkill).IsAllowed);
        // The deny overlay is surface-specific: the rest of the mounted project stays writable.
        Assert.True(DenoPermissionResolver.Resolve(policy, "write", ordinaryFile).IsAllowed);
        Assert.Contains(project, policy.For(PermissionKind.Write).Allow);
        // The workspace root and the snapshot root are the same directory; the shared walk must
        // emit each instruction surface once.
        Assert.Single(
            policy.For(PermissionKind.Write).Deny,
            path => string.Equals(path, projectAgents, StringComparison.Ordinal));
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
            TestPermissionPolicies.Unconfigured(PermissionPreset.WorkspaceWrite),
            NullLogger.Instance,
            cancellation.Token,
            workspaceSnapshot: snapshot,
            preset: PermissionPreset.WorkspaceWrite);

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
            TestPermissionPolicies.Unconfigured(PermissionPreset.WorkspaceWrite),
            ownerSessionId: null,
            workspaceSnapshot: snapshot,
            preset: PermissionPreset.WorkspaceWrite);
        foreach (var kind in Enum.GetValues<PermissionKind>())
            AssertEquivalentRules(kind, direct, prepared);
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
            : ReplControlHost.CreateControlAddress();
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

    private sealed class RecordingReplPolicyRegistrar : IReplPolicyRegistrar
    {
        internal EffectivePolicy? Policy { get; private set; }

        public void RegisterReplPolicy(string sessionId, EffectivePolicy policy) => Policy = policy;

        public void UnregisterReplPolicy(string sessionId) => Policy = null;
    }
}
