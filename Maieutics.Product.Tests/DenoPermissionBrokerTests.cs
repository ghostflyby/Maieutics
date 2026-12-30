using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Processes;
using Microsoft.Extensions.Logging;

namespace Maieutics.Product.Tests;

public sealed class DenoPermissionBrokerTests
{
    [Fact(Timeout = 30_000)]
    public async Task RealDenoChildGetsAllowAndDenyDecisionsFromTheBroker()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var root = Path.Combine(Path.GetTempPath(), $"mc-broker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scriptPath = Path.Combine(root, "probe.ts");
            var targetPath = Path.Combine(root, "target.txt");
            await File.WriteAllTextAsync(targetPath, "payload", deadline.Token);
            var escapedTarget = targetPath.Replace("\\", "\\\\");
            await File.WriteAllTextAsync(
                scriptPath,
                "try { await Deno.readTextFile(\"" + escapedTarget + "\"); console.log(\"read OK\"); }\n" +
                "catch (e) { console.log(\"read DENIED:\", String(e).split(\"\\n\")[0]); }\n" +
                "try { console.log(\"PATH:\", Deno.env.get(\"PATH\")); }\n" +
                "catch (e) { console.log(\"env DENIED:\", String(e).split(\"\\n\")[0]); }\n",
                deadline.Token);
            var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, new CollectingLogger<DenoPermissionBroker>());

            var output = await RunChildAsync(broker, CreatePolicy(root), scriptPath, deadline.Token);

            Assert.Contains("read OK", output);
            Assert.Contains("env DENIED: NotCapable", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task UnmatchedRequestsDenyByDefault()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var root = Path.Combine(Path.GetTempPath(), $"mc-broker-default-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scriptPath = Path.Combine(root, "probe.ts");
            await File.WriteAllTextAsync(
                scriptPath,
                """
                try { await Deno.readTextFile("target.txt"); console.log("read OK"); }
                catch (e) { console.log("read DENIED:", String(e).split("\n")[0]); }
                """,
                deadline.Token);
            var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, new CollectingLogger<DenoPermissionBroker>());

            var output = await RunChildAsync(broker, EffectivePolicy.Default, scriptPath, deadline.Token);

            Assert.Contains("read DENIED: NotCapable", output);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task TimedOutUnknownPidReleasesItsPendingSlot()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var root = Path.Combine(Path.GetTempPath(), $"mc-broker-timeout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scriptPath = Path.Combine(root, "probe.ts");
            var targetPath = Path.Combine(root, "target.txt");
            await File.WriteAllTextAsync(targetPath, "payload", deadline.Token);
            var escapedTarget = targetPath.Replace("\\", "\\\\");
            await File.WriteAllTextAsync(
                scriptPath,
                "try { await Deno.readTextFile(\"" + escapedTarget + "\"); console.log(\"read OK\"); }\n" +
                "catch (e) { console.log(\"read DENIED:\", String(e).split(\"\\n\")[0]); }\n",
                deadline.Token);
            // A short policy-arrival wait makes the timeout path (and its cleanup) testable
            // without the production 10s bound.
            var broker = DenoPermissionBroker.Create(
                TestApplicationPaths.Default,
                new CollectingLogger<DenoPermissionBroker>(),
                TimeSpan.FromMilliseconds(500));

            // The child connects and blocks on its first broker request; no policy is ever
            // registered for it, so the slot times out, the request is denied by default, and the
            // pending slot must be released instead of leaking (UnregisterProcess never runs for
            // a pid the owner never registered).
            var output = await RunChildAsync(
                broker,
                EffectivePolicy.Default,
                scriptPath,
                deadline.Token,
                register: false);

            Assert.Contains("read DENIED: NotCapable", output);
            Assert.Equal(0, broker.RegistrationCount);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 10_000)]
    public void ResolverMatchesExactDenyOverAllow()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = ["/tmp"], Deny = ["/tmp/secret"] }));

        var decision = DenoPermissionResolver.Resolve(policy, "read", "/tmp/secret/file.txt");

        Assert.False(decision.IsAllowed);
        Assert.Contains("read access", decision.Reason);
    }

    [Fact(Timeout = 10_000)]
    public void ResolverAllowsExactGrantAndDeniesUnknownKind()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules { Allow = ["HOME"] }));

        Assert.True(DenoPermissionResolver.Resolve(policy, "env", "HOME").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "env", "PATH").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "unknown", "x").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void PathGrantsMatchInsideButNotSiblingPaths()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = ["/tmp"] }));

        // Inside the granted directory: allowed; the grant root itself: allowed.
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/tmp/x").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/tmp").IsAllowed);
        // A sibling whose name merely starts with the pattern: not covered by the grant.
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "/tmp-evil").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void PathDeniesMatchInsideButNotSiblingPaths()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules
            {
                Allow = ["/data"],
                Deny = ["/data/secret"]
            }));

        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "/data/secret/key").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/data/secret-appended").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void EnvAndSysMatchExactNamesWhileNetAndImportKeepPrefixes()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules { Allow = ["MAIEUTICS_TEST"] }),
            (PermissionKind.Sys, new PermissionKindRules { Allow = ["hostname"] }),
            (PermissionKind.Net, new PermissionKindRules { Allow = ["localhost"] }),
            (PermissionKind.Import, new PermissionKindRules { Allow = ["jsr.io:443"] }));

        // env and sys match whole names (the kind table): a grant of one name never covers a
        // longer name that shares its prefix.
        Assert.False(DenoPermissionResolver.Resolve(policy, "env", "MAIEUTICS_TEST_SUFFIX").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "sys", "hostname").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "sys", "hostnameExtra").IsAllowed);
        // net hosts and import specifiers stay prefix-matched: a host grant covers its ports and
        // a specifier covers the paths under it.
        Assert.True(DenoPermissionResolver.Resolve(policy, "net", "localhost:8080").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "import", "jsr.io:443/mod.ts").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void FfiGrantsMatchOnDirectoryBoundaries()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // ffi is a filesystem-path kind: the loader resolves its patterns against the profile
        // directory, so the resolver must judge them with the boundary rule like read/write.
        var policy = Build((PermissionKind.Ffi, new PermissionKindRules { Allow = ["/opt/lib"] }));

        Assert.True(DenoPermissionResolver.Resolve(policy, "ffi", "/opt/lib/libfoo.so").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "ffi", "/opt/lib-evil/libbar.so").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void RunRequestsJudgeWithTheSameBoundaryAsTheLaunchGate()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // The broker and the general-start gate share the kind table, so a run grant cannot be
        // wider inside a Deno child than at a terminal/MCP launch.
        var policy = Build((PermissionKind.Run, new PermissionKindRules { Allow = ["/usr/bin"] }));

        Assert.True(DenoPermissionResolver.Resolve(policy, "run", "/usr/bin/deno").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "run", "/usr/bin-evil").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void DotSegmentRequestsCannotPrefixMatchPastAGrant()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // Deno sends broker request paths exactly as the caller wrote them (verified 2.9.8:
        // /tmp/x/../y arrives verbatim), so a grant of /granted must not prefix-match a request
        // phrased /granted/../outside — the file it opens lies outside the grant.
        var policy = Build((PermissionKind.Read, new PermissionKindRules { Allow = ["/granted"] }));

        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "/granted/../outside/secret").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "/granted/sub/../../outside/secret").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/granted/sub/./target.txt").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/granted/x/../y").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void DotSegmentRequestsCannotEvadeADenyEither()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules
            {
                AllowAll = true,
                Deny = ["/granted/secret"]
            }));

        // Phrased through a sibling hop but actually accessing the denied file: the deny must
        // see through the phrasing (a raw prefix check would miss /granted/other/../secret/key).
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "/granted/other/../secret/key").IsAllowed);
        // The converse: /granted/secret/../key accesses /granted/key, not the denied tree.
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "/granted/secret/../key").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void RelativePathsAnchorAgainstWorkingDirectoryAndRespectDeniesAndTraversal()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"mc-anchor-{Guid.NewGuid():N}"));
        var secret = Path.Combine(root, "sub", "secret.txt");
        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = [root], Deny = [secret] }))
            with
        { WorkingDirectory = root };

        Assert.True(DenoPermissionResolver.Resolve(policy, "read", ".").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "sub/file.txt").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "sub/secret.txt").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "../outside.txt").IsAllowed);

        // Live cwd takes precedence over the startup directory after Deno.chdir.
        var subDir = Path.Combine(root, "sub");
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "secret.txt", subDir).IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "read", "file.txt", subDir).IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "read", "file.txt", Path.GetDirectoryName(root)).IsAllowed);

        // Root working directory ("/") must not slice off the first character of a child path.
        if (!OperatingSystem.IsWindows())
        {
            var rootCwdPolicy = Build(
                (PermissionKind.Read, new PermissionKindRules { Allow = ["/tmp"] }))
                with
            { WorkingDirectory = "/" };
            Assert.True(DenoPermissionResolver.Resolve(rootCwdPolicy, "read", "file.txt", "/tmp").IsAllowed);
        }

        // Deno's "<TMP>" sentinel maps to the platform system temp roots rather than a relative
        // filename in the working directory, so denying system temp blocks makeTempFile even when
        // the workspace root itself is writable.
        Assert.False(DenoPermissionResolver.NeedsWorkingDirectory("write", "<TMP>"));
        var systemTemp = WorkspacePermissionSurface.SystemTempPaths();
        var allowTemp = Build(
            (PermissionKind.Write, new PermissionKindRules { Allow = [root, .. systemTemp] }))
            with
        { WorkingDirectory = root };
        var denyTemp = Build(
            (PermissionKind.Write, new PermissionKindRules { Allow = [root, .. systemTemp], Deny = [.. systemTemp] }))
            with
        { WorkingDirectory = root };
        Assert.True(DenoPermissionResolver.Resolve(allowTemp, "write", "<TMP>").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(denyTemp, "write", "<TMP>").IsAllowed);
    }

    [Fact(Timeout = 10_000)]
    public void MacOsTempAliasAppliesBidirectionallyForAllowsAndDenies()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("The /tmp <-> /private/tmp alias is macOS-specific.");

        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var denyByTmp = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = ["/tmp"], Deny = ["/tmp/secret"] }),
            (PermissionKind.Write, new PermissionKindRules { Allow = ["/tmp"], Deny = ["/private/tmp/blocked"] }));

        Assert.True(DenoPermissionResolver.Resolve(denyByTmp, "read", "/tmp").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(denyByTmp, "read", "/private/tmp").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(denyByTmp, "read", "/private/tmp/ok.txt").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(denyByTmp, "read", "/private/tmp-evil").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(denyByTmp, "read", "/private/tmp/secret/a.txt").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(denyByTmp, "write", "/tmp/blocked/a.txt").IsAllowed);

        var denyPrivate = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = ["/tmp"], Deny = ["/private"] }));
        Assert.False(DenoPermissionResolver.Resolve(denyPrivate, "read", "/tmp/any.txt").IsAllowed);
    }

    [Fact(Timeout = 30_000)]
    public async Task RealDenoChildResolvesRelativeAndSymlinkPathsAndLiveChdirThroughBroker()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Directory symbolic links require elevated privileges or Developer Mode on Windows.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mc-broker-rel-{Guid.NewGuid():N}");
        var workspace = Path.Combine(tempRoot, "ws");
        var repo = Path.Combine(tempRoot, "repo");
        var outside = Path.Combine(tempRoot, "outside.txt");
        Directory.CreateDirectory(Path.Combine(workspace, "projects"));
        Directory.CreateDirectory(repo);
        Directory.CreateSymbolicLink(Path.Combine(workspace, "projects", "linked"), repo);
        try
        {
            var packagePath = Path.Combine(repo, "Package.swift");
            var secretPath = Path.Combine(repo, "secret.txt");
            var agentsPath = Path.Combine(repo, "AGENTS.md");
            await File.WriteAllTextAsync(packagePath, "// swift-tools-version:6.0\n", deadline.Token);
            await File.WriteAllTextAsync(secretPath, "top-secret\n", deadline.Token);
            await File.WriteAllTextAsync(agentsPath, "# Instructions\n", deadline.Token);
            await File.WriteAllTextAsync(outside, "outside\n", deadline.Token);

            var scriptPath = Path.Combine(workspace, "probe.ts");
            await File.WriteAllTextAsync(
                scriptPath,
                """
                async function check(label: string, fn: () => Promise<unknown>) {
                  try {
                    await fn();
                    console.log(`${label}: OK`);
                  } catch (e) {
                    console.log(`${label}: DENY ${String(e).split("\n")[0]}`);
                  }
                }
                await check("readDirDot", async () => { for await (const _ of Deno.readDir(".")) {} });
                await check("statRel", () => Deno.stat("projects/linked/Package.swift"));
                await check("readRel", () => Deno.readTextFile("projects/linked/Package.swift"));
                await check("realPathRel", () => Deno.realPath("projects/linked/Package.swift"));
                await check("statOutsideRel", () => Deno.stat("../outside.txt"));
                await check("statDeniedPhysicalViaLink", () => Deno.stat("projects/linked/secret.txt"));
                Deno.chdir("projects/linked");
                await check("chdirStatAllowed", () => Deno.stat("Package.swift"));
                await check("chdirStatDenied", () => Deno.stat("secret.txt"));
                await check("chdirWriteDeniedAgents", () => Deno.writeTextFile("AGENTS.md", "tampered"));
                """,
                deadline.Token);

            var policy = Build(
                (PermissionKind.Read, new PermissionKindRules { Allow = [workspace, repo], Deny = [secretPath] }),
                (PermissionKind.Write, new PermissionKindRules { Allow = [workspace, repo], Deny = [agentsPath] }))
                with
            { WorkingDirectory = workspace };

            await using var broker = DenoPermissionBroker.Create(
                TestApplicationPaths.Default,
                new CollectingLogger<DenoPermissionBroker>());
            var output = await RunChildAsync(broker, policy, scriptPath, deadline.Token, workingDirectory: workspace);

            Assert.Contains("readDirDot: OK", output);
            Assert.Contains("statRel: OK", output);
            Assert.Contains("readRel: OK", output);
            Assert.Contains("realPathRel: OK", output);
            Assert.Contains("statOutsideRel: DENY NotCapable", output);
            Assert.Contains("statDeniedPhysicalViaLink: DENY NotCapable", output);
            Assert.Contains("chdirStatAllowed: OK", output);
            Assert.Contains("chdirStatDenied: DENY NotCapable", output);
            Assert.Contains("chdirWriteDeniedAgents: DENY NotCapable", output);
        }
        finally
        {
            await TempArea.DeleteAsync(tempRoot, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task RealDenoChildCanUseSystemTempUnderReplWritablePreset()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var workspace = TemporaryWorkspace.Create();
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        var snapshot = context.Capture();
        var scriptPath = Path.Combine(context.RootPath, "temp_probe.ts");
        await File.WriteAllTextAsync(
            scriptPath,
            """
            const tempFile = await Deno.makeTempFile({ prefix: "mc-repl-temp-" });
            try {
              await Deno.writeTextFile(tempFile, "ok");
              const readBack = await Deno.readTextFile(tempFile);
              console.log("makeTempFile:", readBack);
            } finally {
              await Deno.remove(tempFile);
            }
            if (Deno.build.os !== "windows") {
              const info = await Deno.stat("/tmp");
              console.log("statTmp:", info.isDirectory);
            }
            """,
            deadline.Token);

        var policy = DenoReplPolicyBuilder.Build(
            Path.Combine(workspace.Path, "modules"),
            context.RootPath,
            Path.Combine(workspace.Path, "deno.json"),
            Path.Combine(workspace.Path, "deno.lock"),
            OperatingSystem.IsWindows() ? "127.0.0.1:45123" : Path.Combine(workspace.Path, "ctrl.sock"),
            Path.Combine(workspace.Path, "esbuild.wasm"),
            OperatingSystem.IsWindows() ? "mc-pipe" : null,
            TestPermissionPolicies.Unconfigured(),
            ownerSessionId: null,
            workspaceSnapshot: snapshot,
            preset: PermissionPreset.WorkspaceWrite);

        await using var broker = DenoPermissionBroker.Create(
            TestApplicationPaths.Default,
            new CollectingLogger<DenoPermissionBroker>());
        var output = await RunChildAsync(broker, policy, scriptPath, deadline.Token, workingDirectory: context.RootPath);

        Assert.True(output.Contains("makeTempFile: ok", StringComparison.Ordinal), output);
        if (!OperatingSystem.IsWindows())
            Assert.True(output.Contains("statTmp: true", StringComparison.Ordinal), output);
    }

    [Fact(Timeout = 10_000)]
    public void AllowLeafSymlinkCannotSteerGrantWhileAncestorSymlinkMatches()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Directory symbolic links require elevated privileges or Developer Mode on Windows.");

        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mc-leaf-link-{Guid.NewGuid():N}");
        var grantedParent = Path.Combine(tempRoot, "parent");
        var outside = Path.Combine(tempRoot, "outside");
        var leafLink = Path.Combine(grantedParent, "link");
        var ancestorReal = Path.Combine(tempRoot, "real-ancestor");
        var ancestorLink = Path.Combine(tempRoot, "alias-ancestor");
        var nestedReal = Path.Combine(ancestorReal, "project");
        Directory.CreateDirectory(grantedParent);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(nestedReal);
        Directory.CreateSymbolicLink(leafLink, outside);
        Directory.CreateSymbolicLink(ancestorLink, ancestorReal);
        try
        {
            var outsideSecret = Path.Combine(outside, "secret.txt");
            File.WriteAllText(outsideSecret, "secret");
            var physicalOutsideSecret = PolicyProcessSandboxPolicy.ResolveRealPath(outsideSecret)
                                        ?? outsideSecret;
            var policy = Build(
                (PermissionKind.Read, new PermissionKindRules
                {
                    Allow = [leafLink, Path.Combine(ancestorLink, "project")]
                }));

            // A symlink at the allow pattern's own leaf must not expand to grant its target.
            Assert.False(DenoPermissionResolver.Resolve(policy, "read", outsideSecret).IsAllowed);
            Assert.False(DenoPermissionResolver.Resolve(policy, "read", physicalOutsideSecret).IsAllowed);

            // An ancestor symlink (non-leaf) does expand so physical live cwd paths match.
            var physicalNested = PolicyProcessSandboxPolicy.ResolveRealPath(nestedReal) ?? nestedReal;
            Assert.True(DenoPermissionResolver.Resolve(policy, "read", Path.Combine(physicalNested, "a.ts")).IsAllowed);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact(Timeout = 10_000)]
    public void RunPermissionAnchorsRelativePathsButKeepsBareCommandNames()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"mc-run-anchor-{Guid.NewGuid():N}"));
        var policy = Build(
            (PermissionKind.Run, new PermissionKindRules { Allow = ["git", root] }))
            with
        { WorkingDirectory = root };

        Assert.False(DenoPermissionResolver.NeedsWorkingDirectory("run", "git"));
        Assert.True(DenoPermissionResolver.NeedsWorkingDirectory("run", "./tool.sh"));
        Assert.True(DenoPermissionResolver.Resolve(policy, "run", "git").IsAllowed);
        Assert.True(DenoPermissionResolver.Resolve(policy, "run", "./tool.sh").IsAllowed);
        Assert.False(DenoPermissionResolver.Resolve(policy, "run", "../evil.sh").IsAllowed);
    }

    [Fact(Timeout = 30_000)]
    public async Task RealDenoChildResolvesRelativePathsOnAllPlatforms()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var area = TempArea.Create("broker-rel-all");
        var workspace = Directory.CreateDirectory(Path.Combine(area.Path, "ws")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(workspace, "sub")).FullName;
        var okFile = Path.Combine(sub, "file.txt");
        var secretFile = Path.Combine(sub, "secret.txt");
        var outsideFile = Path.Combine(area.Path, "outside.txt");
        await File.WriteAllTextAsync(okFile, "inside", deadline.Token);
        await File.WriteAllTextAsync(secretFile, "secret", deadline.Token);
        await File.WriteAllTextAsync(outsideFile, "outside", deadline.Token);

        var scriptPath = Path.Combine(workspace, "probe.ts");
        await File.WriteAllTextAsync(
            scriptPath,
            """
            async function check(label: string, fn: () => Promise<unknown>) {
              try {
                await fn();
                console.log(`${label}: OK`);
              } catch (e) {
                console.log(`${label}: DENY ${String(e).split("\n")[0]}`);
              }
            }
            await check("readDirDot", async () => { for await (const _ of Deno.readDir(".")) {} });
            await check("statSub", () => Deno.stat("sub/file.txt"));
            await check("readSub", () => Deno.readTextFile("sub/file.txt"));
            await check("statSecret", () => Deno.stat("sub/secret.txt"));
            await check("statOutside", () => Deno.stat("../outside.txt"));
            """,
            deadline.Token);

        var policy = Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = [workspace], Deny = [secretFile] }))
            with
        { WorkingDirectory = workspace };

        await using var broker = DenoPermissionBroker.Create(
            TestApplicationPaths.Default,
            new CollectingLogger<DenoPermissionBroker>());
        var output = await RunChildAsync(broker, policy, scriptPath, deadline.Token, workingDirectory: workspace);

        Assert.Contains("readDirDot: OK", output);
        Assert.Contains("statSub: OK", output);
        Assert.Contains("readSub: OK", output);
        Assert.Contains("statSecret: DENY NotCapable", output);
        Assert.Contains("statOutside: DENY NotCapable", output);
    }

    [Fact(Timeout = 30_000)]
    public async Task RealDenoChildDeniesSystemTempUnderReadOnlyPresetAndExplicitDenials()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var workspace = TemporaryWorkspace.Create();
        var home = WorkspaceHome.Ensure(workspace.Path, workspace.Path);
        var context = Workspace.Create(home);
        var snapshot = context.Capture();

        var deniedTempFile = Path.Combine(
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"mc-repl-denied-{Guid.NewGuid():N}.txt");
        var probeDeniedPath = OperatingSystem.IsMacOS()
            ? "/private" + deniedTempFile
            : deniedTempFile;
        await File.WriteAllTextAsync(deniedTempFile, "secret-temp", deadline.Token);
        try
        {
            var readOnlyScript = Path.Combine(context.RootPath, "readonly_temp_probe.ts");
            await File.WriteAllTextAsync(
                readOnlyScript,
                """
                async function check(label: string, fn: () => Promise<unknown>) {
                  try {
                    await fn();
                    console.log(`${label}: OK`);
                  } catch (e) {
                    console.log(`${label}: DENY ${String(e).split("\n")[0]}`);
                  }
                }
                await check("makeTempFile", () => Deno.makeTempFile({ prefix: "mc-ro-" }));
                if (Deno.build.os !== "windows") {
                  await check("statTmp", () => Deno.stat("/tmp"));
                }
                """,
                deadline.Token);

            var readOnlyPolicy = DenoReplPolicyBuilder.Build(
                Path.Combine(workspace.Path, "modules"),
                context.RootPath,
                Path.Combine(workspace.Path, "deno.json"),
                Path.Combine(workspace.Path, "deno.lock"),
                OperatingSystem.IsWindows() ? "127.0.0.1:45124" : Path.Combine(workspace.Path, "ctrl-ro.sock"),
                Path.Combine(workspace.Path, "esbuild.wasm"),
                OperatingSystem.IsWindows() ? "mc-pipe-ro" : null,
                TestPermissionPolicies.Unconfigured(PermissionPreset.ReadOnly),
                ownerSessionId: null,
                workspaceSnapshot: snapshot,
                preset: PermissionPreset.ReadOnly);

            await using var broker = DenoPermissionBroker.Create(
                TestApplicationPaths.Default,
                new CollectingLogger<DenoPermissionBroker>());
            var readOnlyOutput = await RunChildAsync(
                broker, readOnlyPolicy, readOnlyScript, deadline.Token, workingDirectory: context.RootPath);

            Assert.Contains("makeTempFile: DENY NotCapable", readOnlyOutput);
            if (!OperatingSystem.IsWindows())
                Assert.Contains("statTmp: DENY NotCapable", readOnlyOutput);

            var escapedDenied = probeDeniedPath.Replace("\\", "\\\\");
            var explicitDenyScript = Path.Combine(context.RootPath, "explicit_deny_temp_probe.ts");
            await File.WriteAllTextAsync(
                explicitDenyScript,
                "async function check(label: string, fn: () => Promise<unknown>) {\n" +
                "  try { await fn(); console.log(`${label}: OK`); }\n" +
                "  catch (e) { console.log(`${label}: DENY ${String(e).split(\"\\n\")[0]}`); }\n" +
                "}\n" +
                $"await check(\"readDenied\", () => Deno.readTextFile(\"{escapedDenied}\"));\n" +
                $"await check(\"writeDenied\", () => Deno.writeTextFile(\"{escapedDenied}\", \"tampered\"));\n" +
                "await check(\"otherTemp\", async () => { const f = await Deno.makeTempFile({ prefix: \"mc-ok-\" }); await Deno.remove(f); });\n",
                deadline.Token);

            var denyAcquirer = new PermissionPolicyAcquirer(
                () => new FixedAppLayerSource(new PermissionLayer
                {
                    Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                    {
                        [PermissionKind.Read] = new() { Deny = [deniedTempFile] },
                        [PermissionKind.Write] = new() { Deny = [deniedTempFile] }
                    }
                }),
                new FakeVariableSource());
            var denyPolicy = DenoReplPolicyBuilder.Build(
                Path.Combine(workspace.Path, "modules"),
                context.RootPath,
                Path.Combine(workspace.Path, "deno.json"),
                Path.Combine(workspace.Path, "deno.lock"),
                OperatingSystem.IsWindows() ? "127.0.0.1:45125" : Path.Combine(workspace.Path, "ctrl-deny.sock"),
                Path.Combine(workspace.Path, "esbuild.wasm"),
                OperatingSystem.IsWindows() ? "mc-pipe-deny" : null,
                denyAcquirer,
                ownerSessionId: null,
                workspaceSnapshot: snapshot,
                preset: PermissionPreset.WorkspaceWrite);

            var denyOutput = await RunChildAsync(
                broker, denyPolicy, explicitDenyScript, deadline.Token, workingDirectory: context.RootPath);

            Assert.True(denyOutput.Contains("readDenied: DENY NotCapable", StringComparison.Ordinal), denyOutput);
            Assert.True(denyOutput.Contains("writeDenied: DENY NotCapable", StringComparison.Ordinal), denyOutput);
            Assert.True(denyOutput.Contains("otherTemp: OK", StringComparison.Ordinal), denyOutput);
        }
        finally
        {
            if (File.Exists(deniedTempFile)) File.Delete(deniedTempFile);
        }
    }

    private sealed class FixedAppLayerSource(PermissionLayer appDefaults) : IPermissionLayerSource
    {
        public PermissionLayer AppDefaults => appDefaults;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    [Theory(Timeout = 10_000)]
    [InlineData(true, null, "allow")]
    [InlineData(false, "permission denied", "deny")]
    public void BrokerResponsePreservesDecisionOnTheWire(
        bool allowed,
        string? reason,
        string expectedResult)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        const long id = 4_294_967_297L;

        var decision = new DenoBrokerDecision(allowed, reason);
        var response = DenoBrokerResponse.ForDecision(id, decision);

        var json = JsonSerializer.SerializeToElement(
            response,
            DenoBrokerJsonContext.Default.DenoBrokerResponse);

        Assert.Equal(id, json.GetProperty("id").GetInt64());
        Assert.Equal(expectedResult, json.GetProperty("result").GetString());
        Assert.Equal(reason, json.GetProperty("reason").GetString());
    }

    /// <summary>A later registration for the same pid must replace an already-settled slot.
    /// <para>
    /// The broker keys registrations by pid and resolves a connection's policy once, at accept.
    /// A slot whose owner never retired it — the recycled-pid case: the OS hands a new child the
    /// id of a child whose registration outlived it — would otherwise be found already completed,
    /// and completing a completed source does nothing. Every request from the new child would then
    /// be evaluated against the dead child's policy for its whole lifetime, which can over-grant.
    /// </para>
    /// <para>
    /// The test drives the broker's real request path over its socket from this process, so the
    /// peer pid is this process's own id: a stable, known pid across both connections. Each
    /// connection re-resolves the policy, so the second connection observes whether the
    /// replacement took effect.
    /// </para></summary>
    [Fact(Timeout = 30_000)]
    public async Task ALaterRegistrationForTheSameProcessReplacesASettledOne()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The broker socket harness is a Unix domain socket.");

        var cancellationToken = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"mc-broker-reregister-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var firstPath = Path.Combine(root, "first.txt");
            var secondPath = Path.Combine(root, "second.txt");
            await File.WriteAllTextAsync(firstPath, "payload", cancellationToken);
            await File.WriteAllTextAsync(secondPath, "payload", cancellationToken);

            var broker = DenoPermissionBroker.Create(TestApplicationPaths.Default, new CollectingLogger<DenoPermissionBroker>());
            var pid = Environment.ProcessId;

            // First registration settles the slot for this pid.
            broker.RegisterPolicy(
                pid,
                Build((PermissionKind.Read, new PermissionKindRules { Allow = [firstPath] })));

            Assert.Equal("allow", await AskAsync(broker, firstPath, cancellationToken));
            Assert.Equal("deny", await AskAsync(broker, secondPath, cancellationToken));

            // Second registration for the same pid, without retiring the slot first: the state a
            // recycled pid would find. Only the replacement policy allows the second path.
            broker.RegisterPolicy(
                pid,
                Build((PermissionKind.Read, new PermissionKindRules { Allow = [firstPath, secondPath] })));

            Assert.Equal("allow", await AskAsync(broker, secondPath, cancellationToken));

            broker.UnregisterProcess(pid);
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    /// <summary>Opens one broker connection and asks it to resolve one read permission. The
    /// connection is what makes the policy observable: the broker captures the pid's policy when
    /// the connection is accepted.</summary>
    private static async Task<string> AskAsync(
        DenoPermissionBroker broker,
        string path,
        CancellationToken cancellationToken)
    {
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Unspecified);
        await socket.ConnectAsync(
            new System.Net.Sockets.UnixDomainSocketEndPoint(broker.Address),
            cancellationToken);

        var request = Encoding.UTF8.GetBytes(
            $"{{\"v\":1,\"pid\":{Environment.ProcessId},\"id\":1,\"permission\":\"read\",\"value\":\"{path}\"}}\n");
        await socket.SendAsync(request, System.Net.Sockets.SocketFlags.None, cancellationToken);

        var buffer = new byte[1024];
        var read = await socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None, cancellationToken);
        var response = Encoding.UTF8.GetString(buffer, 0, read);
        using var document = JsonDocument.Parse(response.TrimEnd('\n'));
        return document.RootElement.GetProperty("result").GetString() ?? string.Empty;
    }

    private static EffectivePolicy CreatePolicy(string readableRoot)
    {
        return Build(
            (PermissionKind.Read, new PermissionKindRules { Allow = [readableRoot] }),
            (PermissionKind.Env, new PermissionKindRules { Allow = ["HOME"] }));
    }

    private static EffectivePolicy Build(params (PermissionKind Kind, PermissionKindRules Rules)[] kinds)
    {
        return PermissionLayerStore.Build(
            [
                new PermissionLayer
                    { Kinds = kinds.ToDictionary(static entry => entry.Kind, static entry => entry.Rules) }
            ],
            new VariableTable(new FakeVariableSource()));
    }

    private static async Task<string> RunChildAsync(
        DenoPermissionBroker broker,
        EffectivePolicy policy,
        string scriptPath,
        CancellationToken cancellationToken,
        bool register = true,
        string? workingDirectory = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "deno",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            startInfo.WorkingDirectory = workingDirectory;
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--no-prompt");
        startInfo.Environment["DENO_PERMISSION_BROKER_PATH"] = broker.Address;
        startInfo.ArgumentList.Add(scriptPath);
        await using var child = await TestChildProcess.StartAsync(startInfo, cancellationToken)
            .ConfigureAwait(false);
        var process = child.Raw;
        if (register) broker.RegisterPolicy(process.Id, policy);
        try
        {
            // Drain both pipes concurrently: completing the stdout read before starting the
            // stderr read can deadlock once the child fills the stderr buffer. Disposal kills
            // the tree, so no probe child outlives the test.
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            var outputs = await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return outputs[0] + outputs[1];
        }
        finally
        {
            if (register) broker.UnregisterProcess(process.Id);
        }
    }

    private sealed class FakeVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name)
        {
            return null;
        }
    }

    private sealed class CollectingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }
}
