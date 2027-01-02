using System.Runtime.CompilerServices;
using System.Text.Json;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

/// <summary>
///     Plugin declaration approval (ADR 0037): the declaration fingerprint, the persisted
///     approval store, the fail-closed gate, change-revokes on reload, and the
///     <c>%plugin</c> command surface.
/// </summary>
public sealed class PluginApprovalTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    // —— Fingerprint ——

    [Fact]
    public void FingerprintIgnoresDeclarationOrderingAndJsonFormatting()
    {
        var first = LoadManifest(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./src", "./"], "env": ["A", "B"] } }
            }
            """,
            """
            {
              "capabilities": ["tools.invoke", "content.read"],
              "dependencies": ["beta", "alpha"],
              "extensions": {
                "McpDiscover": [
                  { "module": "npm:@maieutics/one", "transport": { "type": "stdio", "command": "deno" } },
                  { "module": "npm:@maieutics/two", "transport": { "type": "stdio", "command": "node" } }
                ]
              }
            }
            """);
        // Same declarations, reordered arrays, reordered JSON members, extra whitespace:
        // the fingerprint covers the declaration surface, not its spelling.
        var second = LoadManifest(
            """
            {
              "permissions": {
                "default": {
                  "env":     ["B", "A"],
                  "read": ["./", "./src"]
                }
              },
              "name": "@maieutics/probe"
            }
            """,
            """
            {
              "extensions": {
                "McpDiscover": [
                  { "transport": { "command": "node", "type": "stdio" }, "module": "npm:@maieutics/two" },
                  { "transport": { "command": "deno", "type": "stdio" }, "module": "npm:@maieutics/one" }
                ]
              },
              "dependencies": ["alpha", "beta"],
              "capabilities": ["content.read", "tools.invoke"]
            }
            """);
        Assert.Equal(PluginDeclarationFingerprint.Compute(second), PluginDeclarationFingerprint.Compute(first));
    }

    [Fact]
    public void EveryDeclarationSurfaceChangeChangesTheFingerprint()
    {
        var baseline = LoadManifest(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./"] } }
            }
            """,
            """
            { "entrypoints": { "worker": { "main": ["./main.ts"] } } }
            """);
        var baselineFingerprint = PluginDeclarationFingerprint.Compute(baseline);
        var observer = baseline with { AgentHooks = [new("main", "AgentToolPostInvoke")] };
        var policy = baseline with { AgentHooks = [new("main", "AgentToolPreInvoke")] };
        Assert.NotEqual(baselineFingerprint, PluginDeclarationFingerprint.Compute(observer));
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(observer), PluginDeclarationFingerprint.Compute(policy));
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(policy), PluginDeclarationFingerprint.Compute(
            policy with { AgentHooks = [new("other", "AgentToolPreInvoke")] }));

        void AssertDiffers(string denoJson, string maieuticsJson) => Assert.NotEqual(baselineFingerprint, PluginDeclarationFingerprint.Compute(LoadManifest(denoJson, maieuticsJson)));

        AssertDiffers(
            """
            {
              "name": "@maueutics-typo",
              "permissions": { "default": { "read": ["./"] } }
            }
            """,
            """
            { "entrypoints": { "worker": { "main": ["./main.ts"] } } }
            """);
        AssertDiffers(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./"], "env": ["PROBE"] } }
            }
            """,
            """
            { "entrypoints": { "worker": { "main": ["./main.ts"] } } }
            """);
        AssertDiffers(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./", "/tmp"] } }
            }
            """,
            """
            { "entrypoints": { "worker": { "main": ["./main.ts"] } } }
            """);
        AssertDiffers(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./"] } }
            }
            """,
            """
            { "entrypoints": { "worker": { "main": ["./other.ts"] } } }
            """);
        AssertDiffers(
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./"] } }
            }
            """,
            """
            {
              "entrypoints": { "worker": { "main": ["./main.ts"] } },
              "dependencies": ["other"],
              "inspections": { "contentReadAll": true }
            }
            """);
    }

    [Fact]
    public void CompanionCapabilitiesAndExtensionsAreNeverApprovalExempt()
    {
        const string denoJson = """{ "name": "@maieutics/companion" }""";
        var baseline = LoadManifest(denoJson, "{}");
        var baselineFingerprint = PluginDeclarationFingerprint.Compute(baseline);
        Assert.True(PluginDeclarationFingerprint.IsApprovalExempt(baseline));

        foreach (var declaration in new[]
                 {
                     """{ "capabilities": ["model.complete"] }""",
                     """{ "capabilities": ["session.read"] }""",
                     """{ "capabilities": ["memory.read"] }""",
                     """{ "capabilities": ["memory.write"] }""",
                     """
                     {"extensions":{"SubagentProfile":[{"name":"researcher","description":"Read.",
                       "instructions":"Explore.","tools":["read_text"]}]}}
                     """,
                     """
                     {"extensions":{"CompactionPrompt":[{"name":"default","priority":0,"content":"Summarize."}]}}
                     """,
                     """{"extensions":{"SessionTitle":[{"provider":"main"}]}}"""
                 })
        {
            var descriptor = LoadManifest(denoJson, declaration);
            Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(descriptor), declaration);
            Assert.NotEqual(baselineFingerprint, PluginDeclarationFingerprint.Compute(descriptor));
        }
    }

    [Fact]
    public void OnlyEmptyDeclarationsAreApprovalExempt()
    {
        var empty = LoadManifest(
            """
            { "name": "@maieutics/empty" }
            """,
            """
            { "entrypoints": {} }
            """);
        Assert.True(PluginDeclarationFingerprint.IsApprovalExempt(empty));

        var skeleton = LoadManifest(
            """
            {
              "name": "@maieutics/plugins",
              "imports": { "@maieutics/plugin-sdk": "jsr:@maieutics/plugin-sdk@^0.3" }
            }
            """,
            """
            { "isolation": "auto", "entrypoints": {} }
            """);
        Assert.True(PluginDeclarationFingerprint.IsApprovalExempt(skeleton));

        var grantsOnly = LoadManifest(
            """
            { "name": "@maieutics/grants", "permissions": { "default": { "net": true } } }
            """,
            """
            { "entrypoints": {} }
            """);
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(grantsOnly));

        var fragmentsOnly = LoadManifest(
            """
            { "name": "@maieutics/fragments" }
            """,
            """
            { "ssrFragments": { "card": "./card.vue" } }
            """);
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(fragmentsOnly));
    }

    [Fact]
    public void PermissionProfileNetAndImportReviewItemsRedactCredentialsAndQueries()
    {
        var descriptor = LoadManifest(
            """{ "name": "@maieutics/net-profile" }""",
            """
            {
              "extensions": {
                "PermissionProfile": {
                  "proxy": {
                    "net": { "allow": ["https://user:net-pass@example.com/path?token=net-query"] },
                    "import": { "deny": ["https://user:imp-pass@example.com/mod?key=imp-query"] }
                  }
                }
              }
            }
            """);

        var items = PluginDeclarationFingerprint.Describe(descriptor);
        Assert.Contains(items, item => item.Kind == "permissions.net");
        Assert.Contains(items, item => item.Kind == "permissions.import.deny");
        Assert.DoesNotContain(items, item => item.Value?.Contains("net-pass", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(items, item => item.Value?.Contains("net-query", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(items, item => item.Value?.Contains("imp-pass", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(items, item => item.Value?.Contains("imp-query", StringComparison.Ordinal) == true);

        var path = Path.Combine(Path.GetTempPath(), $"approvals-redact-{Guid.NewGuid():N}.json");
        try
        {
            var store = PluginApprovalStore.Load(path, out var error);
            Assert.Null(error);
            store.Set("net-profile", new PluginApprovalRecord(
                "F2", "net-profile", DateTimeOffset.UtcNow, descriptor.Permissions,
                [
                    new PluginDeclarationReviewItem("permissions.net", "proxy", "https://user:disk-secret@example.com/a?q=disk-query"),
                    new PluginDeclarationReviewItem("permissions.import.deny", "proxy", "https://user:disk-imp@example.com/b?q=disk-imp-q")
                ]));
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("disk-secret", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("disk-query", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("disk-imp", raw, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // —— Approval store ——

    [Fact]
    public void ApprovalStoreRoundTripsRecordsAndRemovals()
    {
        var path = Path.Combine(Path.GetTempPath(), $"approvals-{Guid.NewGuid():N}.json");
        var store = PluginApprovalStore.Load(path, out var loadError);
        Assert.Null(loadError);
        Assert.False(store.TryGet("probe", out _));

        var grants = new PluginPermissionGrants(
            new PluginPermissionGrant(false, ["A"]),
            new PluginPermissionGrant(false, ["example.org:443", "ftp://user:net-secret@example.org/path"]),
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            new PluginPermissionGrant(false, ["custom://user:import-secret@example.org/mod?token=query-secret"]));
        var proposed = PluginDeclarationFingerprint.DescribeGrants(grants);
        Assert.DoesNotContain(proposed, item => item.Value?.Contains("secret", StringComparison.Ordinal) == true);
        store.Set("probe", new PluginApprovalRecord("F1", "probe", DateTimeOffset.UtcNow, grants,
            [new PluginDeclarationReviewItem("permission", "net", grants.Net.Values[1])]));
        Assert.DoesNotContain("secret", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.False(store.Remove("missing"));

        // A fresh load of the same file observes the persisted record — the in-memory
        // view and the file never diverge.
        var reloaded = PluginApprovalStore.Load(path, out loadError);
        Assert.Null(loadError);
        Assert.True(reloaded.TryGet("probe", out var record));
        var persisted = record ?? throw new InvalidOperationException("The record is missing.");
        Assert.Equal("F1", persisted.Fingerprint);
        Assert.Equal(["A"], persisted.Grants.Env.Values);
        Assert.Equal(["example.org:443", "ftp://example.org/path"], persisted.Grants.Net.Values);
        Assert.Equal(["custom://example.org/mod"], persisted.Grants.Import.Values);

        Assert.True(store.Remove("probe"));
        Assert.False(PluginApprovalStore.Load(path, out _).TryGet("probe", out _));
    }

    [Fact]
    public void DeclarationsKeepPackageSpecifiersReadable()
    {
        var packages = new[] { "npm:@scope/pkg", "jsr:@scope/pkg@1", "npm:pkg@1.2.0", "@scope/pkg", "pkg?mode#part" };
        var descriptor = LoadManifest(
            """{"permissions":{"default":{"import":["npm:@scope/pkg","jsr:@scope/pkg@1","npm:pkg@1.2.0","@scope/pkg","pkg?mode#part"]}}}""",
            "{}");
        Assert.Equal(packages, PluginDeclarationFingerprint.DescribeGrants(descriptor.Permissions)
            .Where(item => item.Name == "import").Select(item => item.Value));
        Assert.Equal(packages, PluginDeclarationFingerprint.RedactAddressGrants(descriptor.Permissions).Import.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyApprovalScrubsTheFileWhenWritableAndPreservesTheDecision(bool readOnly)
    {
        var path = Path.Combine(Path.GetTempPath(), $"approvals-legacy-{Guid.NewGuid():N}.json");
        const string legacy = """
            {
              "version": 2,
              "approvals": {
                "test": {
                  "name": "Test", "fingerprint": "legacy-fingerprint", "approvedAt": "2025-11-01T00:00:00+00:00",
                  "grants": {"net": ["ftp://user:legacy-secret@example.org/path"], "import": ["npm:@scope/pkg"], "futureGrant": true},
                  "declaration": [{"kind": "entrypoint", "name": "worker", "value": "custom://user:worker-secret@example.org/mod?token=query-secret", "futureItem": 42}]
                }
              },
              "futureField": "preserved"
            }
            """;
        File.WriteAllText(path, legacy);
        try
        {
            if (readOnly) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            var store = PluginApprovalStore.Load(path, out var error);
            Assert.True(store.TryGet("test", out var record));
            Assert.NotNull(record);
            Assert.Equal("legacy-fingerprint", record.Fingerprint);
            Assert.Equal(["ftp://example.org/path"], record.Grants.Net.Values);
            Assert.Equal(["npm:@scope/pkg"], record.Grants.Import.Values);
            Assert.Equal("custom://example.org/mod", Assert.Single(record.Declaration ?? []).Value);
            var disk = File.ReadAllText(path);
            if (readOnly)
            {
                Assert.Contains("read-only", error);
                Assert.Equal(legacy, disk);
                return;
            }
            Assert.Null(error);
            Assert.DoesNotContain("secret", disk, StringComparison.Ordinal);
            using var result = JsonDocument.Parse(disk);
            Assert.Equal("preserved", result.RootElement.GetProperty("futureField").GetString());
            var approval = result.RootElement.GetProperty("approvals").GetProperty("test");
            Assert.True(approval.GetProperty("grants").GetProperty("futureGrant").GetBoolean());
            Assert.Equal(42, approval.GetProperty("declaration")[0].GetProperty("futureItem").GetInt32());
            _ = PluginApprovalStore.Load(path, out error);
            Assert.Null(error);
            Assert.Equal(disk, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void ApprovalStoreFailsClosedOnUnusableFiles()
    {
        var invalid = Path.Combine(Path.GetTempPath(), $"approvals-{Guid.NewGuid():N}.json");
        File.WriteAllText(invalid, "{ not json");
        var invalidStore = PluginApprovalStore.Load(invalid, out var invalidError);
        Assert.NotNull(invalidError);
        Assert.False(invalidStore.TryGet("probe", out _));

        var newer = Path.Combine(Path.GetTempPath(), $"approvals-{Guid.NewGuid():N}.json");
        File.WriteAllText(newer, """{ "version": 3, "approvals": {} }""");
        var newerStore = PluginApprovalStore.Load(newer, out var newerError);
        Assert.NotNull(newerError);
        Assert.False(newerStore.TryGet("probe", out _));
        Assert.False(newerStore.IsUsable);
    }

    [Fact]
    public void LegacyVersion1ApprovalFileResetsFailClosedAndRewritesCleanV2OnApproval()
    {
        var path = Path.Combine(Path.GetTempPath(), $"approvals-v1-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            path,
            """
            {
              "version": 1,
              "approvals": {
                "old-bare-id": {
                  "name": "Old", "fingerprint": "abc", "approvedAt": "2025-11-01T00:00:00+00:00",
                  "grants": {}
                }
              }
            }
            """);
        try
        {
            var store = PluginApprovalStore.Load(path, out var warning);
            Assert.NotNull(warning);
            Assert.Contains("legacy version 1", warning, StringComparison.OrdinalIgnoreCase);
            Assert.True(store.IsUsable);
            Assert.Equal(PluginApprovalLoadStatus.LegacyReset, store.LoadStatus);
            Assert.False(store.TryGet("old-bare-id", out _));

            var moduleKey = "jsr:@acme/fresh@1.0.0";
            store.Set(moduleKey, new PluginApprovalRecord("fp-1", "@acme/fresh", DateTimeOffset.UtcNow, EmptyGrants()));

            var reloaded = PluginApprovalStore.Load(path, out var reloadError);
            Assert.Null(reloadError);
            Assert.Equal(PluginApprovalLoadStatus.Loaded, reloaded.LoadStatus);
            Assert.False(reloaded.TryGet("old-bare-id", out _));
            Assert.True(reloaded.TryGet(moduleKey, out var saved));
            Assert.Equal("fp-1", saved?.Fingerprint);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(PluginApprovalStore.CurrentVersion, doc.RootElement.GetProperty("version").GetInt32());
            Assert.False(doc.RootElement.GetProperty("approvals").TryGetProperty("old-bare-id", out _));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ApprovalStoreFileIdentityMatchingRespectsPlatformCaseSensitivity()
    {
        var path = Path.Combine(Path.GetTempPath(), $"approvals-case-{Guid.NewGuid():N}.json");
        try
        {
            var store = PluginApprovalStore.Load(path, out var error);
            Assert.Null(error);
            store.Set("file:///Repo/Plugins/Demo", new PluginApprovalRecord("fp-file", "demo", DateTimeOffset.UtcNow, EmptyGrants()));
            store.Set("jsr:@Acme/Tool@1.0.0", new PluginApprovalRecord("fp-jsr", "@Acme/Tool", DateTimeOffset.UtcNow, EmptyGrants()));

            Assert.Equal(Execution.WorkspacePaths.IsCaseInsensitive, store.TryGet("file:///repo/plugins/demo", out _));
            Assert.True(store.TryGet("jsr:@Acme/Tool@1.0.0", out _));
            Assert.False(store.TryGet("jsr:@acme/tool@1.0.0", out _));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PluginDescriptorModuleIdentityPreservesRecordEqualityAndBuiltInPrecedence()
    {
        var emptyPermissions = EmptyGrants();
        var root = Path.Combine(Path.GetTempPath(), $"plugin-id-eq-{Guid.NewGuid():N}");
        var first = new PluginDescriptor(
            "demo", "demo", root, [], emptyPermissions, "auto", [], [], [], [], [], [], [], [], false);
        var second = new PluginDescriptor(
            "demo", "demo", root, [], emptyPermissions, "auto", [], [], [], [], [], [], [], [], false);

        Assert.Equal(first, second);
        Assert.Equal(PluginModuleIdentity.ForLocalDirectory(root), first.ModuleIdentity);

        var registry = first with { RegistryModuleIdentity = "npm:@acme/demo@1.2.3" };
        Assert.Equal("npm:@acme/demo@1.2.3", registry.ModuleIdentity);

        var promotedBuiltIn = registry with { Id = "builtin:demo", IsBuiltIn = true, Scope = PluginScope.BuiltIn };
        Assert.Equal("builtin:demo", promotedBuiltIn.ModuleIdentity);
    }

    private static PluginPermissionGrants EmptyGrants() =>
        new(
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []));

    // —— Manager gate ——

    [Fact(Timeout = 60_000)]
    public async Task UnapprovedPluginsStayCompletelyInertUntilApproved()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateProbePluginsRoot("approval-pending");
        var pluginId = Path.GetFileName(root);
        // An explicit per-test approvals path: the null fallback derives a fixed shared
        // temp location, and the approve/revoke below would poison later runs through it.
        var approvalsPath = Path.Combine(Path.GetTempPath(), $"mc-plugin-approvals-{Guid.NewGuid():N}.json");
        var manager = CreateManager(root, approvalsPath, new FakeTimeProvider());
        try
        {
            await StartAsync(manager);

            // Fail-closed: no synthetic registration, pending in status, and an
            // extension-point invoke refuses with the typed error instead of waking
            // a worker (ADR 0035 would otherwise restart it on demand).
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            Assert.Equal(1, manager.GetStatus().PendingApprovals);
            var approval = Assert.Single(manager.ListPluginApprovals());
            Assert.Equal(pluginId, approval.PluginId);
            Assert.Equal(PluginApprovalState.PendingApproval, approval.State);
            Assert.Null(approval.ApprovedGrants);

            var invoke = await manager.InvokeExtensionPointAsync(
                pluginId, "./main", McpDiscoverContributionKind.ExtensionKind, null, TestContext.Current.CancellationToken);
            Assert.True(invoke.IsError);
            Assert.Equal("plugin_pending_approval", invoke.Code);

            // Approval persists the fingerprint and activates in-process: the
            // synthetic registration appears without a host restart.
            var review = Assert.IsType<PluginDeclarationReview>(manager.ReviewDeclaration(pluginId));
            Assert.NotEmpty(review.Proposed);
            Assert.Null(review.Approved);
            await Assert.ThrowsAsync<PluginDeclarationChangedException>(() =>
                manager.ApproveAsync(pluginId, TestContext.Current.CancellationToken, new string('0', 64)));
            var adapter = new FrontendPluginManagement(manager);
            var gate = ReconcileGate(manager);
            await gate.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                using var cancellation = new CancellationTokenSource();
                var pending = adapter.ApproveAsync(pluginId, review.Fingerprint, workspaceRoot: null, cancellation.Token);
                Assert.False(pending.IsCompleted, "The real adapter must wait on plugin reconciliation.");
                await cancellation.CancelAsync();
                var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                Assert.Equal(cancellation.Token, canceled.CancellationToken);
            }
            finally { gate.Release(); }
            var stale = await Assert.ThrowsAsync<FrontendFailureException>(() =>
                adapter.ApproveAsync(pluginId, new string('0', 64), workspaceRoot: null, TestContext.Current.CancellationToken));
            Assert.Equal("plugin_declaration_changed", stale.Code);
            Assert.False(File.Exists(approvalsPath));
            await adapter.ApproveAsync(pluginId, review.Fingerprint, workspaceRoot: null, TestContext.Current.CancellationToken);
            var saved = PluginApprovalStore.Load(approvalsPath, out var loadError);
            Assert.Null(loadError);
            Assert.True(saved.TryGet(PluginModuleIdentity.ForLocalDirectory(root), out var record));
            Assert.Equal(review.Proposed, Assert.IsType<PluginApprovalRecord>(record).Declaration);
            Assert.Equal(pluginId, Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind)).PluginId);
            Assert.Equal(0, manager.GetStatus().PendingApprovals);
            Assert.Equal(PluginApprovalState.Approved, Assert.Single(manager.ListPluginApprovals()).State);

            // Revocation returns the plugin to pending and withdraws the registration.
            await manager.RevokeAsync(pluginId, TestContext.Current.CancellationToken);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            Assert.Equal(1, manager.GetStatus().PendingApprovals);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task SeededApprovalsActivateAtStartup()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateProbePluginsRoot("approval-seeded");
        var approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(root);
        var manager = CreateManager(root, approvalsPath, new FakeTimeProvider());
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            deadline.CancelAfter(Deadline);
            await manager.StartAsync(deadline.Token);
            await manager.WaitUntilReadyAsync(deadline.Token);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            Assert.Equal(0, manager.GetStatus().PendingApprovals);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DeclarationChangeRevokesUntilReapproved()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateProbePluginsRoot("approval-revoke");
        var pluginId = Path.GetFileName(root);
        var approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(root);
        var clock = new FakeTimeProvider();
        var manager = CreateManager(root, approvalsPath, clock);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            deadline.CancelAfter(Deadline);
            await manager.StartAsync(deadline.Token);
            await manager.WaitUntilReadyAsync(deadline.Token);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));

            // Widen the declared read grant: the fingerprint no longer matches the
            // persisted approval, so the reload revokes instead of applying it.
            var applied = manager.ReloadApplied;
            await File.WriteAllTextAsync(
                Path.Combine(root, "deno.json"),
                """
                {
                  "name": "@maieutics/probe",
                  "permissions": { "default": { "read": ["./", "/tmp"] } }
                }
                """, deadline.Token);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, applied, deadline.Token);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            Assert.Equal(1, manager.GetStatus().PendingApprovals);
            var approval = Assert.Single(manager.ListPluginApprovals());
            Assert.Equal(PluginApprovalState.PendingApproval, approval.State);
            Assert.NotNull(approval.ApprovedGrants);

            // Reverting to the previously approved shape re-matches the still-stored
            // record: the manifest revert reactivates without a new approval.
            var reverted = manager.ReloadApplied;
            await File.WriteAllTextAsync(
                Path.Combine(root, "deno.json"),
                """
                {
                  "name": "@maieutics/probe",
                  "permissions": { "default": { "read": ["./"] } }
                }
                """, deadline.Token);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, reverted, deadline.Token);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            Assert.Equal(0, manager.GetStatus().PendingApprovals);

            // Widening again revokes again, and this time the user re-approves the new
            // declarations explicitly.
            var widened = manager.ReloadApplied;
            await File.WriteAllTextAsync(
                Path.Combine(root, "deno.json"),
                """
                {
                  "name": "@maieutics/probe",
                  "permissions": { "default": { "read": ["./", "/tmp"] } }
                }
                """, deadline.Token);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, widened, deadline.Token);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            await manager.ApproveAsync(pluginId, TestContext.Current.CancellationToken);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ExternalApprovalFileEditsApplyWithoutRestart()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateProbePluginsRoot("approval-external");
        var approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(root);
        var seeded = await File.ReadAllTextAsync(approvalsPath, TestContext.Current.CancellationToken);
        var clock = new FakeTimeProvider();
        var manager = CreateManager(root, approvalsPath, clock);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            deadline.CancelAfter(Deadline);
            await manager.StartAsync(deadline.Token);
            await manager.WaitUntilReadyAsync(deadline.Token);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));

            // An external revoke (another tool emptying the registry) is observed and
            // applied: the plugin returns to pending without a process restart.
            var revoked = manager.ReloadApplied;
            await File.WriteAllTextAsync(
                approvalsPath, """{"version":2,"approvals":{}}""", deadline.Token);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, revoked, deadline.Token);
            Assert.Equal(PluginApprovalState.PendingApproval, Assert.Single(manager.ListPluginApprovals()).State);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));

            // Restoring the approved registry reactivates the plugin the same way.
            var restored = manager.ReloadApplied;
            await File.WriteAllTextAsync(approvalsPath, seeded, deadline.Token);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, restored, deadline.Token);
            Assert.Equal(0, manager.GetStatus().PendingApprovals);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData("process")]
    [InlineData("run")]
    [InlineData("ffi")]
    public async Task IsolationRequiringDeclarationChangesRevokeApproval(string change)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The fake deno executable is a shell script.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var root = CreateProbePluginsRoot("approval-isolation");
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var clock = new FakeTimeProvider();
        var manager = CreateManager(root, approvals, clock);
        try
        {
            await StartAsync(manager);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            manager.StopPluginWatcher();
            var applied = manager.ReloadApplied;
            if (change == "process")
                await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"),
                    """{"isolation":"process","capabilities":["tools.invoke"]}""", deadline.Token);
            else
                await File.WriteAllTextAsync(Path.Combine(root, "deno.json"),
                    $$$$"""{"name":"@maieutics/probe","permissions":{"default":{"read":["./"],"{{{{change}}}}":["/tmp/probe"]}}}""",
                    deadline.Token);
            manager.OnPluginFileChanged(manager, new FileSystemEventArgs(WatcherChangeTypes.Changed, root,
                change == "process" ? "maieutics.json" : "deno.json"));
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(manager, clock, applied, deadline.Token);

            Assert.Equal(PluginApprovalState.PendingApproval, Assert.Single(manager.ListPluginApprovals()).State);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            File.Delete(approvals);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AWatcherBatchReconcilesEveryChangedPlugin()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The fake deno executable is a shell script.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var root = CreateProbePluginsRoot("approval-batch");
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"),
            """{"name":"@maieutics/root","imports":{"alpha":"./alpha/mod.ts","beta":"./beta/mod.ts"}}""", deadline.Token);
        WriteNestedPlugin(root, "alpha", null);
        WriteNestedPlugin(root, "beta", null);
        var approvals = PluginApprovalSeeds.SeedPlugins(root, Path.Combine(root, "alpha"), Path.Combine(root, "beta"));
        var clock = new FakeTimeProvider();
        var manager = CreateManager(root, approvals, clock);
        try
        {
            await StartAsync(manager);
            manager.StopPluginWatcher();
            foreach (var name in new[] { "alpha", "beta" })
            {
                var directory = Path.Combine(root, name);
                await File.WriteAllTextAsync(Path.Combine(directory, "deno.json"),
                    $$$$"""{"name":"@maieutics/{{{{name}}}}","permissions":{"default":{"read":["./","/tmp"]}}}""", deadline.Token);
                var registered = manager.WatcherDebounceRegistered;
                if (registered.IsCompleted) registered = manager.WatcherDebounceRegistered;
                manager.OnPluginFileChanged(manager, new FileSystemEventArgs(WatcherChangeTypes.Changed, directory, "deno.json"));
                await registered.WaitAsync(deadline.Token);
            }

            var applied = manager.ReloadApplied;
            clock.Advance(PluginHostManager.PluginReloadDebounce);
            await applied.WaitAsync(deadline.Token);
            var changed = manager.ListPluginApprovals().Where(plugin => plugin.PluginId is "alpha" or "beta").ToArray();
            Assert.Equal(new[] { "alpha", "beta" }, changed.Select(plugin => plugin.PluginId));
            Assert.All(changed,
                plugin => Assert.Equal(PluginApprovalState.PendingApproval, plugin.State));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            File.Delete(approvals);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task PendingDependenciesBlockTheirDependents()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        // Two nested plugins: `dep` declares an mcp data file (unapproved), and
        // `consumer` depends on `dep` and declares one of its own. Both stay inert
        // until `dep` is approved — approving the dependency unblocks the dependent.
        var root = Path.Combine(Path.GetTempPath(), $"approval-cascade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        // Import-map values point at module files; the kernel derives the package
        // directory from each target's parent (ScanProject).
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"), """
            {
              "name": "@maieutics/plugins",
              "imports": { "dep": "./dep/mod.ts", "consumer": "./consumer/mod.ts" }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"), """{ "entrypoints": {} }""", TestContext.Current.CancellationToken);
        WriteNestedPlugin(root, "dep", dependencies: null);
        WriteNestedPlugin(root, "consumer", dependencies: ["dep"]);
        var approvalsPath = PluginApprovalSeeds.SeedPlugins(
            Path.Combine(root, "consumer"));

        var manager = CreateManager(root, approvalsPath, new FakeTimeProvider());
        try
        {
            await StartAsync(manager);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));
            var approvals = manager.ListPluginApprovals();
            Assert.Equal(3, approvals.Count());
            Assert.Equal(PluginApprovalState.PendingApproval, approvals.Single(approval => approval.PluginId == "dep").State);
            Assert.Equal(PluginApprovalState.BlockedByDependency, approvals.Single(approval => approval.PluginId == "consumer").State);

            // Approving the dependency unblocks the dependent: both contribute
            // without a restart.
            await manager.ApproveAsync("dep", TestContext.Current.CancellationToken);
            Assert.Equal(2, manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind).Count());
            Assert.All(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind), registration => Assert.True(registration.PluginId == "dep" || registration.PluginId == "consumer"));
            Assert.Equal(0, manager.GetStatus().PendingApprovals);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginCommandsListApproveAndRevoke()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateProbePluginsRoot("approval-commands");
        var pluginId = Path.GetFileName(root);
        var approvalsPath = Path.Combine(Path.GetTempPath(), $"mc-plugin-approvals-{Guid.NewGuid():N}.json");
        var manager = CreateManager(root, approvalsPath, new FakeTimeProvider());
        var executor = MaieuticsCommandExecutor.CreateForTesting(pluginHosts: manager);
        try
        {
            await StartAsync(manager);

            Assert.Equal(new[] { "%maieutics", "plugin", "list" }, MaieuticsCommandLanguage.NormalizeCommandArguments(["%plugin", "list"]));
            Assert.True(MaieuticsCommandLanguage.IsCommandCell("%plugin approve x"));

            var list = await executor.ExecuteAsync("%plugin list", null, TestContext.Current.CancellationToken);
            Assert.Contains(pluginId, list.Markdown);
            Assert.Contains("pending approval", list.Markdown);

            var review = await executor.ExecuteAsync(
                $"%plugin review {pluginId}", null, TestContext.Current.CancellationToken);
            Assert.Contains("Plugin review", review.Markdown);
            Assert.Contains(pluginId, review.Markdown);
            Assert.Contains("McpDiscover", review.Markdown);
            Assert.Contains("No approved declaration record", review.Markdown);

            var approve = await executor.ExecuteAsync(
                $"%plugin approve {pluginId}", null, TestContext.Current.CancellationToken);
            Assert.Contains("Approved", approve.Markdown);
            Assert.Single(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));

            var revoke = await executor.ExecuteAsync(
                $"%plugin revoke {pluginId}", null, TestContext.Current.CancellationToken);
            Assert.Contains("Revoked", revoke.Markdown);
            Assert.Empty(manager.GetRegistrations(McpDiscoverContributionKind.ExtensionKind));

            var unknown = () => executor.ExecuteAsync(
                "%plugin approve missing", null, TestContext.Current.CancellationToken);
            await Assert.ThrowsAnyAsync<MaieuticsCommandException>(async () => { await unknown.Invoke(); });
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task FragmentOnlyPluginNeedsAndAcceptsApproval()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = Path.Combine(Path.GetTempPath(), $"approval-fragment-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var approvalsPath = Path.Combine(Path.GetTempPath(), $"mc-plugin-approvals-{Guid.NewGuid():N}.json");
        var manager = CreateManager(root, approvalsPath, new FakeTimeProvider());
        try
        {
            File.WriteAllText(
                Path.Combine(root, "deno.json"),
                """{ "name": "@maieutics/fragment-approval", "version": "0.1.0" }""");
            File.WriteAllText(
                Path.Combine(root, "maieutics.json"),
                """{ "ssrFragments": { "card": "./card.vue" } }""");
            File.WriteAllText(
                Path.Combine(root, "card.vue"),
                "<template><p>card</p></template>");
            var pluginId = Path.GetFileName(root);

            await StartAsync(manager);
            Assert.Equal(PluginApprovalState.PendingApproval,
                Assert.Single(manager.ListPluginApprovals()).State);
            Assert.Null(await manager.GetSsrFragmentAsync(
                pluginId, "card", TestContext.Current.CancellationToken));

            await manager.ApproveAsync(pluginId, TestContext.Current.CancellationToken);
            Assert.Equal(PluginApprovalState.Approved,
                Assert.Single(manager.ListPluginApprovals()).State);
            var fragment = await manager.GetSsrFragmentAsync(
                pluginId, "card", TestContext.Current.CancellationToken);
            Assert.NotNull(fragment);
            Assert.Equal("<template><p>card</p></template>", fragment.Source);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
        }
    }

    // —— Harness ——

    private static PluginDescriptor LoadManifest(string denoJson, string maieuticsJson)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "deno.json"), denoJson);
        File.WriteAllText(Path.Combine(directory, "maieutics.json"), maieuticsJson);
        Assert.True(PluginManifest.TryLoad(directory, out var descriptor, out var error), error);
        return descriptor ?? throw new InvalidOperationException("The manifest did not load.");
    }

    /// <summary>A plugins root that is itself one declarative probe plugin: an mcp data
    /// file plus an extensions section, no workers — the registration surface the gate
    /// controls, without needing a real host connection.</summary>
    private static string CreateProbePluginsRoot(string pluginName)
    {
        // Unique suffix: these classes run in parallel collections, and a fixed path would
        // let one run delete another run's live tree. The plugin id is the directory name,
        // so callers derive it from the returned path.
        var root = Path.Combine(Path.GetTempPath(), $"{pluginName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/probe",
              "permissions": { "default": { "read": ["./"] } }
            }
            """);
        File.WriteAllText(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "capabilities": ["tools.invoke"],
              "extensions": {
                "McpDiscover": [
                  { "module": "npm:@maieutics/probe-server", "transport": { "type": "stdio", "command": "deno" } }
                ]
              }
            }
            """);
        return root;
    }

    private static void WriteNestedPlugin(string root, string name, string[]? dependencies)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "deno.json"),
            $$"""
            {
              "name": "@maieutics/{{name}}",
              "exports": { "./main": "./mod.ts" },
              "permissions": { "default": { "read": ["./"] } }
            }
            """);
        File.WriteAllText(Path.Combine(directory, "mod.ts"), "export const marker = 1;\n");
        File.WriteAllText(
            Path.Combine(directory, "maieutics.json"),
            $$"""
            {
              "capabilities": ["tools.invoke"],
              {{(dependencies is null ? "" : $"\"dependencies\": [\"{string.Join("\", \"", dependencies)}\"],")}}
              "extensions": {
                "McpDiscover": [
                  { "module": "npm:@maieutics/{{name}}-server", "transport": { "type": "stdio", "command": "deno" } }
                ]
              }
            }
            """);
    }

    private static async Task StartAsync(PluginHostManager manager)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await manager.StartAsync(deadline.Token);
        await manager.WaitUntilReadyAsync(deadline.Token);
    }

    /// <summary>The manager construction every suite test shares. The fake clock owns the
    /// watcher debounce: tests that change watched files advance it past
    /// <see cref="PluginHostManager.PluginReloadDebounce"/> through
    /// <see cref="PluginWatcherTestWaits"/> instead of waiting the window out in real time.</summary>
    private static PluginHostManager CreateManager(string root, string? approvalsPath, FakeTimeProvider clock)
    {
        return new PluginHostManager(
            root,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            TestApplicationPaths.CreateControlSocketPath(),
            new DenoReplOptions { Executable = FakeDenoExecutable.Path },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            clock,
            pluginApprovalsPath: approvalsPath);
    }


    private static void Cleanup(string root)
    {
        TempArea.DeleteTree(root);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_reconcile")]
    private static extern ref readonly SemaphoreSlim ReconcileGate(PluginHostManager manager);
}
