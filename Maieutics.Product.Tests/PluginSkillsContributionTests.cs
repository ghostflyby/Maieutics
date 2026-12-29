using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Skills;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

/// <summary>Plugin skill contributions (ADR 0039 stage 2): declarative roots through the
/// extensions Skills kind, the read-grant gate for outside-root roots, approval gating,
/// and the worker generator invoke with sticky-last-good.</summary>
public sealed class PluginSkillsContributionTests : IAsyncDisposable
{
    private const int Deadline = 60_000;
    private static readonly TimeSpan CatalogWaitBudget = TimeSpan.FromSeconds(15);

    /// <summary>Observation window for negative assertions ("nothing else happens"):
    /// long enough for same-tick async work to surface, short enough to keep the
    /// suite's real-time cost negligible.</summary>
    private static readonly TimeSpan NegativeWindow = TimeSpan.FromMilliseconds(300);

    private readonly string _workspaceRoot =
        Path.Combine(Path.GetTempPath(), $"maieutics-skill-plugin-ws-{Guid.NewGuid():N}");

    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_workspaceRoot, CancellationToken.None);
    }

    private static void WriteSkill(string root, string name, string description)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "SKILL.md"),
            $"---\nname: {name}\ndescription: {description}\n---\n\nBody of {name}.\n");
    }

    /// <summary>A plugins root whose single plugin declares Skills roots; read grants are
    /// the caller's choice. The directory carries a unique suffix — tests in this class run
    /// in parallel collections and a fixed path would let one run delete another's live
    /// tree — and the plugin id is the directory name, so callers derive it from the
    /// returned path instead of assuming the label.</summary>
    private static string CreateSkillsPluginsRoot(string pluginName, string rootsJson, string readGrantJson)
    {
        var root = Path.Combine(Path.GetTempPath(), $"{pluginName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "deno.json"),
            $$"""
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": {{readGrantJson}} } }
            }
            """);
        File.WriteAllText(
            Path.Combine(root, "maieutics.json"),
            $$"""
            {
              "extensions": { "Skills": [ { "roots": {{rootsJson}} } ] }
            }
            """);
        return root;
    }

    private static SkillCatalog CreateCatalog(string workspaceRoot) =>
        SkillCatalog.Create(
            [(SkillSource.Workspace, workspaceRoot)],
            new FakeTimeProvider(),
            NullLogger<SkillCatalog>.Instance);

    private static VariableTable CreateVariables(Dictionary<string, string> environment) =>
        new(
            new EmptyVariableSource(),
            new Dictionary<string, string>(StringComparer.Ordinal),
            name => environment.GetValueOrDefault(name));

    /// <summary>CI diagnosis: when MAIEUTICS_LOG_DIR is set (CI sets it and uploads the
    /// directory on failure), the managers under test log their reload and approval
    /// chains to the shared maieutics-{pid}.log instead of running silent. Locally the
    /// factory stays null and the managers keep the NullLogger.</summary>
    private static readonly ILoggerFactory? ManagerLoggerFactory = CreateManagerLoggerFactory();

    private static ILoggerFactory? CreateManagerLoggerFactory()
    {
        var logDirectory = Environment.GetEnvironmentVariable("MAIEUTICS_LOG_DIR");
        if (string.IsNullOrEmpty(logDirectory)) return null;
        return LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug)
            .AddProvider(new FileLoggerProvider(logDirectory)));
    }

    private static PluginHostManager CreateManager(
        string root,
        TimeProvider clock,
        SkillCatalog catalog,
        VariableTable variables,
        string? approvalsPath)
    {
        var loggerFactory = ManagerLoggerFactory;
        return new PluginHostManager(
            root,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            ReplControlHost.CreateSocketPath(TestApplicationPaths.Default),
            new DenoReplOptions { Executable = FakeDenoExecutable.Path },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            loggerFactory?.CreateLogger<PluginHostManager>() ?? NullLogger<PluginHostManager>.Instance,
            loggerFactory ?? NullLoggerFactory.Instance,
            clock,
            pluginApprovalsPath: approvalsPath,
            skillCatalog: new SingleCatalogSkillSink(catalog),
            manifestVariables: variables);
    }

    private sealed class SingleCatalogSkillSink(SkillCatalog catalog) : IPluginSkillSink
    {
        private Func<string?, bool>? _enablementSource;

        public void UpdatePluginSkillContribution(
            string pluginId,
            IReadOnlyList<SkillDescriptor> descriptors,
            string? ownerWorkspaceRoot = null) =>
            catalog.UpdatePluginContribution(pluginId, descriptors);

        public void RemovePluginSkillContribution(string pluginId, string? ownerWorkspaceRoot = null) =>
            catalog.RemovePluginContribution(pluginId);

        public void AttachEnablementSource(Func<string?, bool> isEnabled)
        {
            _enablementSource = isEnabled;
            catalog.SetPluginContributionsEnabled(isEnabled(null));
        }

        public void RefreshPluginEnablement(string? workspaceRoot = null)
        {
            if (_enablementSource is { } source)
                catalog.SetPluginContributionsEnabled(source(workspaceRoot));
        }
    }

    private static async Task<PluginCapabilityService> StartCapabilitiesAsync(
        PluginHostManager manager,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var capabilities = new PluginCapabilityService(
            manager,
            new PluginCapabilityDispatcher(NullLogger<PluginCapabilityService>.Instance),
            clock);
        await capabilities.StartAsync(cancellationToken);
        return capabilities;
    }

    private static async Task AwaitCatalogAsync(
        SkillCatalog catalog,
        Func<SkillCatalogSnapshot, bool> predicate,
        CancellationToken cancellationToken)
    {
        // Subscribe before the first predicate read: a publication landing after the
        // check completes the held wait, so no publication can fall into the gap
        // between checking and subscribing (which would idle out the whole budget).
        var changed = catalog.WaitForNextSnapshotAsync();
        while (!predicate(catalog.Current))
        {
            try
            {
                await changed.WaitAsync(CatalogWaitBudget, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }

            changed = catalog.WaitForNextSnapshotAsync();
        }

        if (!predicate(catalog.Current))
            Assert.Fail(
                $"The skill catalog did not reach the expected state within 15s " +
                $"(currently {catalog.Current.Skills.Length} skills, {catalog.Current.Diagnostics.Length} diagnostics).");
    }

    /// <summary>Gives one bounded publication window for anything still in flight to
    /// land (or not land) before a negative assertion re-checks its invariant on
    /// <see cref="SkillCatalog.Current"/>: the wait is the catalog's own publish
    /// signal bounded by the window, never a fixed sleep.</summary>
    private static async Task AwaitCatalogQuietAsync(
        SkillCatalog catalog,
        CancellationToken cancellationToken)
    {
        try
        {
            await catalog.WaitForNextSnapshotAsync()
                .WaitAsync(NegativeWindow, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // No publication within the window: the invariant check below runs on the
            // unchanged snapshot, which is the expected outcome for a negative assert.
        }
    }

    /// <summary>Negative assertion for the invoke stream: no further Skills invoke may
    /// arrive within the observation window.</summary>
    private static async Task AssertNoFurtherSkillInvokeAsync(
        FakeHostWebSocket fakeSocket,
        CancellationToken cancellationToken)
    {
        Assert.False(
            await fakeSocket.TryAwaitNextSkillInvokeAsync(NegativeWindow, cancellationToken).ConfigureAwait(false),
            "The plugin host issued an unexpected further skill invoke within the observation window.");
    }

    [Fact(Timeout = Deadline)]
    public async Task DeclarativeRootInsideThePluginIsEnumerated()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateSkillsPluginsRoot(
            "skills-plain",
            """["./skills"]""",
            """["./"]""");
        WriteSkill(Path.Combine(root, "skills"), "alpha", "declared by the plugin");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(
            root,
            clock,
            catalog,
            CreateVariables([]),
            PluginApprovalSeeds.SeedLocalPlugins(root));
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await manager.WaitUntilReadyAsync(TestContext.Current.CancellationToken);

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "alpha"),
                TestContext.Current.CancellationToken);

            var skill = catalog.Current.Skills.Single(skill => skill.Name == "alpha");
            Assert.Equal(SkillSource.PluginDeclared, skill.Source);
            Assert.Contains(Path.GetFileName(root), skill.BodyPath);

            catalog.SetPluginContributionsEnabled(false);
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.All(contribution => contribution.Name != "alpha"),
                TestContext.Current.CancellationToken);
            Assert.Empty(catalog.Current.Skills);

            catalog.SetPluginContributionsEnabled(true);
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(contribution => contribution.Name == "alpha"),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task LowercaseManifestKindIsAccepted()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateSkillsPluginsRoot(
            "skills-lowercase",
            """["./skills"]""",
            """["./"]""");
        // Rewrite the manifest with the recommended lowercase spelling of the kind.
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "extensions": { "skills": [ { "roots": ["./skills"] } ] }
            }
            """, TestContext.Current.CancellationToken);
        WriteSkill(Path.Combine(root, "skills"), "delta", "declared in lowercase");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(
            root,
            clock,
            catalog,
            CreateVariables([]),
            PluginApprovalSeeds.SeedLocalPlugins(root));
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await manager.WaitUntilReadyAsync(TestContext.Current.CancellationToken);

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "delta"),
                TestContext.Current.CancellationToken);

            Assert.Equal(SkillSource.PluginDeclared, catalog.Current.Skills.Single(skill => skill.Name == "delta").Source);
        }
        finally
        {
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task InterpolatedOutsideRootRequiresReadGrantCoverage()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var outside = Path.Combine(Path.GetTempPath(), $"maieutics-skill-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        WriteSkill(outside, "beta", "lives outside the plugin root");

        // Same plugin shape, once with a grant covering the outside root and once with
        // only the in-plugin-root grant.
        var granted = CreateSkillsPluginsRoot(
            "skills-granted",
            $$"""["${env.SKILL_TEST_ROOT}"]""",
            $$"""["./", "{{outside.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}}"]""");
        var ungranted = CreateSkillsPluginsRoot(
            "skills-ungranted",
            $$"""["${env.SKILL_TEST_ROOT}"]""",
            """["./"]""");
        var variables = CreateVariables(new Dictionary<string, string> { ["SKILL_TEST_ROOT"] = outside });
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var grantedManager = CreateManager(
            granted, clock, catalog, variables, PluginApprovalSeeds.SeedLocalPlugins(granted));
        var ungrantedManager = CreateManager(
            ungranted, clock, catalog, variables, PluginApprovalSeeds.SeedLocalPlugins(ungranted));
        try
        {
            await grantedManager.StartAsync(TestContext.Current.CancellationToken);
            await ungrantedManager.StartAsync(TestContext.Current.CancellationToken);

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "beta"),
                TestContext.Current.CancellationToken);
            // The ungranted sibling publishes its read-grant diagnostic through its own
            // contribution, which need not coincide with the granted plugin's snapshot.
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Diagnostics.Any(diagnostic =>
                    diagnostic.Contains("not covered by a read grant")),
                TestContext.Current.CancellationToken);

            var skill = catalog.Current.Skills.Single(skill => skill.Name == "beta");
            Assert.Equal(SkillSource.PluginDeclared, skill.Source);
            Assert.Contains(catalog.Current.Diagnostics, diagnostic =>
                diagnostic.Contains("not covered by a read grant"));
        }
        finally
        {
            await grantedManager.DisposeAsync();
            await ungrantedManager.DisposeAsync();
            if (Directory.Exists(granted)) await TempArea.DeleteAsync(granted, CancellationToken.None);
            if (Directory.Exists(ungranted)) await TempArea.DeleteAsync(ungranted, CancellationToken.None);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task UnapprovedPluginContributesNothing()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = CreateSkillsPluginsRoot(
            "skills-unapproved",
            """["./skills"]""",
            """["./"]""");
        WriteSkill(Path.Combine(root, "skills"), "gamma", "never loads without approval");
        var approvals = Path.Combine(Path.GetTempPath(), $"mc-approvals-empty-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(approvals, """{"approvals": []}""", TestContext.Current.CancellationToken);
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await manager.WaitUntilReadyAsync(TestContext.Current.CancellationToken);
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);

            Assert.Empty(catalog.Current.Skills);
        }
        finally
        {
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
            File.Delete(approvals);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task GeneratorContributionValidatesAndServesInlineBody()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-generator-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "entrypoints": { "worker": { "main": ["./mod.ts"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n", TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            // The host reports the worker's Skills export; the kernel reconciles and
            // invokes the generator through the same socket.
            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));

            var invokeEnvelope = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                invokeEnvelope,
                """
                {"value":[{"name":"gen-skill","description":"computed by the worker","body":"# Generated\n"}]}
                """);

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);

            var skill = catalog.Current.Skills.Single(skill => skill.Name == "gen-skill");
            Assert.Equal(SkillSource.PluginGenerated, skill.Source);
            Assert.Equal("# Generated\n", skill.BodyText);

            // The plane serves the inline body like any filesystem skill.
            var provider = new SkillResourceProvider(catalog);
            var result = await provider.ReadAsync(
                "skill://gen-skill",
                new ResourceReadRequest(long.MaxValue),
                TestContext.Current.CancellationToken);
            using var reader = new StreamReader(result.Content);
            Assert.Contains("# Generated", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));

            // A later failing invoke keeps the last good contribution (sticky). An
            // unchanged registry frame no longer re-invokes the generator (the
            // differential reconcile), so the re-run rides a trigger — the event whose
            // semantics are exactly "re-run this plugin".
            manager.HandleHostMessage(PluginTriggerFrame(pluginId));
            var secondInvoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.ReplyError(manager, secondInvoke, "generator_broken", "the worker failed");
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);

            Assert.Contains(catalog.Current.Skills, contributed => contributed.Name == "gen-skill");
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task PublishedSkillsReplaceThePluginSPublishedPartAtRuntime()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-publisher-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "capabilities": ["skills.publish"],
              "entrypoints": { "worker": { "main": ["./mod.ts"] } },
              "extensions": { "skills": [ { "roots": ["./skills"] } ] }
            }
            """, TestContext.Current.CancellationToken);
        WriteSkill(Path.Combine(root, "skills"), "declared", "the declarative part");
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n", TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await using var capabilities = await StartCapabilitiesAsync(manager, clock, TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            // The declarative part is reconciled at start.
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "declared"),
                TestContext.Current.CancellationToken);

            // A granted publish adds the published part beside it.
            manager.HandleHostMessage(SkillsPublishFrame(
                pluginId,
                """[{"name":"published-one","description":"pushed at runtime","body":"# Pushed\n"}]"""));
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "published-one"),
                TestContext.Current.CancellationToken);
            var published = catalog.Current.Skills.Single(skill => skill.Name == "published-one");
            Assert.Equal(SkillSource.PluginPublished, published.Source);
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "declared");

            // The next publish replaces the published set wholesale (empty clears it)
            // while the declarative part survives.
            manager.HandleHostMessage(
                SkillsPublishFrame(pluginId, """[{"name":"published-two","description":"the replacement"}]"""));
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "published-two"),
                TestContext.Current.CancellationToken);
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "declared");
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "published-two");
            Assert.DoesNotContain(catalog.Current.Skills, skill => skill.Name == "published-one");

            manager.HandleHostMessage(SkillsPublishFrame(pluginId, "[]"));
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.All(skill => skill.Name != "published-two"),
                TestContext.Current.CancellationToken);
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "declared");
            Assert.DoesNotContain(catalog.Current.Skills, skill => skill.Name == "published-two");

            // An unrelated reconcile event (any registry frame) must not wipe the
            // published part of a publish-only plugin: cleanup is keyed on descriptor
            // presence and approval, not on pass participation.
            manager.HandleHostMessage(SkillsPublishFrame(
                pluginId,
                """[{"name":"published-three","description":"after a reconcile"}]"""));
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "published-three"),
                TestContext.Current.CancellationToken);
            manager.HandleHostMessage(
                SkillsRegistryFrame((pluginId, "./mod.ts")));
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "declared");
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "published-three");
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task PublishWithoutTheCapabilityGrantIsDenied()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-ungranted-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "entrypoints": { "worker": { "main": ["./mod.ts"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n", TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await using var capabilities = await StartCapabilitiesAsync(manager, clock, TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsPublishFrame(
                pluginId,
                """[{"name":"denied","description":"never lands"}]"""));

            var reply = await fakeSocket.ReadAsync(TestContext.Current.CancellationToken);
            Assert.Contains("capability_denied", reply);
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);
            Assert.Empty(catalog.Current.Skills);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task APoisonRootDegradesToADiagnosticWithoutAbortingThePass()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        // One poisoned plugin (a NUL-bearing root throws in Path.GetFullPath) enumerated
        // ahead of a healthy one: the healthy plugin must still contribute.
        var poisoned = CreateSkillsPluginsRoot(
            "skills-poisoned",
            $$"""["bad\u0000root"]""",
            """["./"]""");
        var healthy = CreateSkillsPluginsRoot(
            "skills-healthy",
            """["./skills"]""",
            """["./"]""");
        WriteSkill(Path.Combine(healthy, "skills"), "epsilon", "after the poison");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var poisonedManager = CreateManager(
            poisoned, clock, catalog, CreateVariables([]), PluginApprovalSeeds.SeedLocalPlugins(poisoned));
        var healthyManager = CreateManager(
            healthy, clock, catalog, CreateVariables([]), PluginApprovalSeeds.SeedLocalPlugins(healthy));
        try
        {
            await poisonedManager.StartAsync(TestContext.Current.CancellationToken);
            await healthyManager.StartAsync(TestContext.Current.CancellationToken);

            // Epsilon and the poison diagnostic come from two independent managers whose
            // publication order is undefined: pin both in one wait (the diagnostic is not
            // epsilon's strict successor) before the synchronous assertion re-checks it.
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "epsilon") &&
                            snapshot.Diagnostics.Any(diagnostic =>
                                diagnostic.Contains("cannot be resolved") ||
                                diagnostic.Contains("not covered by a read grant")),
                TestContext.Current.CancellationToken);
            Assert.Contains(catalog.Current.Diagnostics, diagnostic =>
                diagnostic.Contains("cannot be resolved") ||
                diagnostic.Contains("not covered by a read grant"));
        }
        finally
        {
            await poisonedManager.DisposeAsync();
            await healthyManager.DisposeAsync();
            if (Directory.Exists(poisoned)) await TempArea.DeleteAsync(poisoned, CancellationToken.None);
            if (Directory.Exists(healthy)) await TempArea.DeleteAsync(healthy, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task OversizedPublishArrayIsCappedWithAVisibleDiagnostic()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-flood-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "capabilities": ["skills.publish"],
              "entrypoints": { "worker": { "main": ["./mod.ts"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n", TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await using var capabilities = await StartCapabilitiesAsync(manager, clock, TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            var entries = string.Join(
                ",",
                Enumerable.Range(0, 300).Select(index => $"{{\"name\":\"flood-{index:D4}\",\"description\":\"flood\"}}"));
            manager.HandleHostMessage(SkillsPublishFrame(pluginId, $"[{entries}]"));

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "flood-0000"),
                TestContext.Current.CancellationToken);
            Assert.Equal(256, catalog.Current.Skills.Count(skill => skill.Name.StartsWith("flood-", StringComparison.Ordinal)));
            Assert.Contains(catalog.Current.Diagnostics, diagnostic =>
                diagnostic.Contains("exceeds") && diagnostic.Contains("256"));
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task AnUnchangedRegistryFrameInvokesNoGenerator()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-diff-zero-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "entrypoints": { "worker": { "main": ["./mod.ts"] } }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n", TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                invoke,
                """{"value":[{"name":"gen-skill","description":"computed by the worker","body":"# Generated\n"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // The differential reconcile: a registry frame whose Skills export set is
            // identical to the previous frame's takes zero action — the generator is
            // not re-invoked and the contribution stays as committed.
            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "gen-skill");
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task AWatchedReloadDefersTheForcedRediscoveryUntilTheReloadEpochFrame()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                invoke,
                """{"value":[{"name":"gen-skill","description":"before the reload","body":"# Old\n"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // A watched source edit reloads the owner's worker. The forced rediscovery
            // must not run against the outgoing worker: it defers to the registry frame
            // whose reload epoch proves the replacement worker is live — the unchanged
            // export-set frame alone would never re-run the generator.
            var applied = manager.ReloadApplied;
            await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const Skills = {};\n// edited\n", TestContext.Current.CancellationToken);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, applied, TestContext.Current.CancellationToken);
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // A frame carrying epochs but no bump for the plugin (another plugin's
            // reload completing, a mount-table change) must not drain the mark.
            manager.HandleHostMessage(SkillsRegistryFrameWithEpochs(
                new Dictionary<string, int>(), (pluginId, "./mod.ts")));
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // The post-reload frame reports the plugin's epoch: the forced re-invoke
            // runs against the reloaded worker and its new output replaces the old.
            manager.HandleHostMessage(SkillsRegistryFrameWithEpochs(
                new Dictionary<string, int> { [pluginId] = 1 }, (pluginId, "./mod.ts")));
            var reloadInvoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                reloadInvoke,
                """{"value":[{"name":"gen-skill","description":"after the reload","body":"# New\n"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill =>
                    skill is { Name: "gen-skill", Description: "after the reload" }),
                TestContext.Current.CancellationToken);
            Assert.Equal(2, fakeSocket.TotalSkillInvokes);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Theory(Timeout = Deadline)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIsolationChangeRevokesGeneratedSkillsAndRejectsStaleRegistryFrames(bool removeWorkers)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                invoke,
                """{"value":[{"name":"gen-skill","description":"before the isolation reload"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // Isolation is approval-bearing. Revoke the outgoing worker and its generated
            // contribution even though the replacement cannot run in-process.
            var restarted = manager.RegistryChangesReplaced;
            var applied = manager.ReloadApplied;
            await File.WriteAllTextAsync(
                Path.Combine(root, "maieutics.json"),
                removeWorkers ? """{"isolation":"process","entrypoints":{}}""" : """
                {
                  "isolation": "process",
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } }
                }
                """, TestContext.Current.CancellationToken);
            await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(
                manager, clock, applied, TestContext.Current.CancellationToken);
            Task? unexpectedRestart = null;
            if (removeWorkers)
            {
                await restarted.WaitAsync(TestContext.Current.CancellationToken);
                await attach.WaitAsync(TestContext.Current.CancellationToken);
                await manager.WaitUntilReadyAsync(TestContext.Current.CancellationToken);
                _ = manager.RegistryChangesReplaced;
                unexpectedRestart = manager.RegistryChangesReplaced;
                Assert.False(manager.GetStatus().HostProcessRequired);
                Assert.False(manager.GetStatus().ControlConnected);
                Assert.Empty(manager.ListPluginApprovals());
                Assert.False(manager.LocalPluginSetDiffers());
            }
            else
            {
                using var stop = JsonDocument.Parse(await fakeSocket.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal("plugin.reload", stop.RootElement.GetProperty("type").GetString());
                Assert.True(stop.RootElement.GetProperty("payload").GetProperty("stop").GetBoolean());
                Assert.Equal(PluginApprovalState.PendingApproval, Assert.Single(manager.ListPluginApprovals()).State);
                Assert.False(manager.LocalPluginSetDiffers());
            }
            await AwaitCatalogAsync(catalog, snapshot => snapshot.Skills.All(skill => skill.Name != "gen-skill"),
                TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            manager.HandleHostMessage(SkillsRegistryFrameWithEpochs(
                new Dictionary<string, int> { [pluginId] = 1 }, (pluginId, "./mod.ts")));
            await manager.ContributionsIdle.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);
            Assert.DoesNotContain(catalog.Current.Skills, skill => skill.Name == "gen-skill");
            if (unexpectedRestart is not null) Assert.False(unexpectedRestart.IsCompleted);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task StoppingTheHostDetachesTheDynamicMcpCoordinatorBeforeDisposal()
    {
        var root = CreateGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await manager.StopAsync(TestContext.Current.CancellationToken);

            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            await manager.ContributionsIdle.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task LocalPluginSetDiffersConvergesForExcludedPluginsAndDetectsRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var processRoot = CreateGeneratorPluginsRoot();
        var depExcludedRoot = CreateGeneratorPluginsRoot();
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        PluginHostManager? processManager = null;
        PluginHostManager? depExcludedManager = null;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(processRoot, "maieutics.json"),
                """{"isolation":"process","entrypoints":{}}""",
                ct);
            processManager = CreateManager(processRoot, clock, catalog, CreateVariables([]),
                PluginApprovalSeeds.SeedLocalPlugins(processRoot));
            await processManager.StartAsync(ct);
            Assert.False(processManager.GetStatus().HostProcessRequired);
            Assert.Empty(processManager.ListPluginApprovals());
            Assert.False(processManager.LocalPluginSetDiffers());

            await File.WriteAllTextAsync(
                Path.Combine(processRoot, "maieutics.json"),
                """{"isolation":"auto","entrypoints":{}}""",
                ct);
            Assert.True(processManager.LocalPluginSetDiffers());

            await File.WriteAllTextAsync(
                Path.Combine(depExcludedRoot, "maieutics.json"),
                """{"isolation":"auto","dependencies":["@missing/dependency"],"entrypoints":{}}""",
                ct);
            depExcludedManager = CreateManager(depExcludedRoot, clock, catalog, CreateVariables([]),
                PluginApprovalSeeds.SeedLocalPlugins(depExcludedRoot));
            await depExcludedManager.StartAsync(ct);
            Assert.False(depExcludedManager.GetStatus().HostProcessRequired);
            Assert.False(depExcludedManager.LocalPluginSetDiffers());
        }
        finally
        {
            if (processManager is not null) await processManager.DisposeAsync();
            if (depExcludedManager is not null) await depExcludedManager.DisposeAsync();
            if (Directory.Exists(processRoot)) await TempArea.DeleteAsync(processRoot, CancellationToken.None);
            if (Directory.Exists(depExcludedRoot)) await TempArea.DeleteAsync(depExcludedRoot, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task AFailedGeneratorInvokeIsRetriedByTheNextRegistryFrame()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.ReplyError(manager, invoke, "generator_busy", "a transient failure");
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);
            Assert.Empty(catalog.Current.Skills);
            Assert.Equal(1, fakeSocket.TotalSkillInvokes);

            // The next registry frame retries the failed plugin even though its Skills
            // export set is unchanged — the MCP coordinator's "never-succeeded stays
            // new" discipline — instead of keeping the empty contribution until an
            // export-set change that may never come.
            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var retry = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                retry,
                """{"value":[{"name":"gen-skill","description":"recovered on retry"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);
            Assert.Equal(2, fakeSocket.TotalSkillInvokes);

            // A fully successful pass clears the retry flag: a further unchanged frame
            // invokes nothing.
            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);
            Assert.Equal(2, fakeSocket.TotalSkillInvokes);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task ApprovingABlockedPluginAtRuntimeBringsItsGeneratorSkillsBack()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateGeneratorPluginsRoot();
        // A nonexistent approvals path loads as a fresh writable store: the plugin
        // starts blocked and only the runtime approval can activate it.
        var approvals = Path.Combine(Path.GetTempPath(), $"mc-approvals-blocked-{Guid.NewGuid():N}.json");
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;
            await AwaitCatalogQuietAsync(catalog, TestContext.Current.CancellationToken);
            Assert.Empty(catalog.Current.Skills);

            // The runtime approval activates the plugin: the host upserts the worker and
            // its post-activation registry frame joins the Skills export, whose
            // generator invoke then contributes.
            await manager.ApproveAsync(pluginId, TestContext.Current.CancellationToken);
            manager.HandleHostMessage(SkillsRegistryFrame((pluginId, "./mod.ts")));
            var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            fakeSocket.Reply(
                manager,
                invoke,
                """{"value":[{"name":"gen-skill","description":"after the approval"}]}""");
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "gen-skill"),
                TestContext.Current.CancellationToken);

            Assert.Equal(SkillSource.PluginGenerated, catalog.Current.Skills.Single(skill => skill.Name == "gen-skill").Source);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
            if (File.Exists(approvals)) File.Delete(approvals);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task RevokingAPublishOnlyPluginRemovesItsPublishedPart()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = Path.Combine(Path.GetTempPath(), $"skills-pubonly-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, TestContext.Current.CancellationToken);
        // No entrypoints and no declared skills: the plugin's only skill face is the
        // contribution slot its runtime publish holds.
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "capabilities": ["skills.publish"]
            }
            """, TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var pluginId = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            await using var capabilities = await StartCapabilitiesAsync(manager, clock, TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(SkillsPublishFrame(
                pluginId,
                """[{"name":"published-one","description":"pushed by a faceless plugin"}]"""));
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "published-one"),
                TestContext.Current.CancellationToken);

            // Revocation must clear the published part even though the plugin holds no
            // generator or declared face: the held contribution slot alone is a skill
            // face for the approval transition.
            await manager.RevokeAsync(pluginId, TestContext.Current.CancellationToken);
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.All(skill => skill.Name != "published-one"),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task ATriggerReinvokesOnlyTheTriggeredPluginGenerator()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateTwoGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(
                SkillsRegistryFrame(("alpha", "./mod.ts"), ("beta", "./mod.ts")));

            // Answer both plugins' first invokes; the two reconciles run in parallel,
            // so the arrival order is not deterministic.
            var answered = new HashSet<string>(StringComparer.Ordinal);
            while (answered.Count < 2)
            {
                var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
                var owner = PluginIdOf(invoke);
                answered.Add(owner);
                fakeSocket.Reply(
                    manager,
                    invoke,
                    $$"""{"value":[{"name":"{{owner}}-skill","description":"computed by {{owner}}"}]}""");
            }

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "alpha-skill") &&
                            snapshot.Skills.Any(skill => skill.Name == "beta-skill"),
                TestContext.Current.CancellationToken);

            // A trigger re-runs exactly the triggered plugin's generator; the sibling's
            // contribution is untouched and its generator is never invoked.
            manager.HandleHostMessage(PluginTriggerFrame("alpha"));
            var triggerInvoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
            Assert.Equal("alpha", PluginIdOf(triggerInvoke));
            fakeSocket.Reply(manager, triggerInvoke, """{"value":[]}""");
            await AssertNoFurtherSkillInvokeAsync(fakeSocket, TestContext.Current.CancellationToken);

            Assert.Equal(2, fakeSocket.SkillInvokesBy("alpha"));
            Assert.Equal(1, fakeSocket.SkillInvokesBy("beta"));
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "alpha-skill");
            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "beta-skill");
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = Deadline)]
    public async Task RevokingAPluginRemovesOnlyItsContribution()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket harness.");

        var root = CreateTwoGeneratorPluginsRoot();
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root);
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(_workspaceRoot);
        var manager = CreateManager(root, clock, catalog, CreateVariables([]), approvals);
        var fakeSocket = new FakeHostWebSocket();
        try
        {
            await manager.StartAsync(TestContext.Current.CancellationToken);
            var attached = manager.HostConnectionAttached;
            var attach = manager.AttachHostAsync(fakeSocket, TestContext.Current.CancellationToken);
            await attached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            _ = attach;

            manager.HandleHostMessage(
                SkillsRegistryFrame(("alpha", "./mod.ts"), ("beta", "./mod.ts")));
            var answered = new HashSet<string>(StringComparer.Ordinal);
            while (answered.Count < 2)
            {
                var invoke = await fakeSocket.ReadSkillInvokeAsync(TestContext.Current.CancellationToken);
                var owner = PluginIdOf(invoke);
                answered.Add(owner);
                fakeSocket.Reply(
                    manager,
                    invoke,
                    $$"""{"value":[{"name":"{{owner}}-skill","description":"computed by {{owner}}"}]}""");
            }

            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.Any(skill => skill.Name == "alpha-skill") &&
                            snapshot.Skills.Any(skill => skill.Name == "beta-skill"),
                TestContext.Current.CancellationToken);

            // The approval transition touches only the transitioning plugin: beta's
            // contribution slot is removed, alpha's stays, and neither alpha's nor
            // beta's generator is invoked again.
            await manager.RevokeAsync("beta", TestContext.Current.CancellationToken);
            await AwaitCatalogAsync(
                catalog,
                snapshot => snapshot.Skills.All(skill => skill.Name != "beta-skill"),
                TestContext.Current.CancellationToken);

            Assert.Contains(catalog.Current.Skills, skill => skill.Name == "alpha-skill");
            Assert.Equal(1, fakeSocket.SkillInvokesBy("alpha"));
            Assert.Equal(1, fakeSocket.SkillInvokesBy("beta"));
        }
        finally
        {
            fakeSocket.Dispose();
            await manager.DisposeAsync();
            if (Directory.Exists(root)) await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    /// <summary>A plugins root whose single project plugin exports a Skills generator
    /// (the plugins-root descriptor's workers are the kernel's invoke targets).</summary>
    private static string CreateGeneratorPluginsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"skills-gen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """);
        File.WriteAllText(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "entrypoints": { "worker": { "main": ["./mod.ts"] } }
            }
            """);
        File.WriteAllText(Path.Combine(root, "mod.ts"), "export const Skills = {};\n");
        return root;
    }

    /// <summary>A plugins root whose project imports two worker plugins (<c>alpha</c>,
    /// <c>beta</c>), each exporting a Skills generator; the import target's directory
    /// names are the kernel plugin ids (import targets resolve to entry files).</summary>
    private static string CreateTwoGeneratorPluginsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"skills-two-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "deno.json"),
            """
            {
              "name": "@maieutics/plugins",
              "version": "0.1.0",
              "imports": {
                "alpha": "./plugins/alpha/mod.ts",
                "beta": "./plugins/beta/mod.ts"
              }
            }
            """);
        foreach (var plugin in (string[])["alpha", "beta"])
        {
            var directory = Path.Combine(root, "plugins", plugin);
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                Path.Combine(directory, "deno.json"),
                $$"""
                {
                  "name": "@maieutics/{{plugin}}",
                  "permissions": { "default": { "read": ["./"] } }
                }
                """);
            File.WriteAllText(
                Path.Combine(directory, "maieutics.json"),
                """
                {
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } }
                }
                """);
            File.WriteAllText(Path.Combine(directory, "mod.ts"), "export const Skills = {};\n");
        }

        return root;
    }

    private static string SkillsRegistryFrame(params (string PluginId, string ExportName)[] workers)
    {
        var payload = JsonSerializer.SerializeToElement(
            new
            {
                plugins = workers
                    .Select(worker => new
                    {
                        pluginId = worker.PluginId,
                        exportName = worker.ExportName,
                        extensionPoints = new[] { ReplExtensionPointName.Skills }
                    })
                    .ToArray()
            });
        var envelope = JsonSerializer.SerializeToElement(
            new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, Guid.NewGuid().ToString("N"), payload),
            ReplControlJsonContext.Default.ReplEnvelope);
        return envelope.GetRawText();
    }

    /// <summary>One <c>extension.registry</c> frame carrying per-plugin reload epochs —
    /// the shape the host sends after completing a requested reload (each completed
    /// reload or stop of a plugin bumps its epoch in the reporting frame).</summary>
    private static string SkillsRegistryFrameWithEpochs(
        IReadOnlyDictionary<string, int> reloadEpochs,
        params (string PluginId, string ExportName)[] workers)
    {
        var payload = JsonSerializer.SerializeToElement(
            new
            {
                plugins = workers
                    .Select(worker => new
                    {
                        pluginId = worker.PluginId,
                        exportName = worker.ExportName,
                        extensionPoints = new[] { ReplExtensionPointName.Skills }
                    })
                    .ToArray(),
                reloadEpochs
            });
        var envelope = JsonSerializer.SerializeToElement(
            new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, Guid.NewGuid().ToString("N"), payload),
            ReplControlJsonContext.Default.ReplEnvelope);
        return envelope.GetRawText();
    }

    /// <summary>One <c>plugin.trigger</c> frame for the named plugin.</summary>
    private static string PluginTriggerFrame(string pluginId)
    {
        var payload = JsonSerializer.SerializeToElement(
            new PluginTriggerPayload(pluginId, "watch"),
            ReplControlJsonContext.Default.PluginTriggerPayload);
        var envelope = JsonSerializer.SerializeToElement(
            new ReplEnvelope(1, ReplMessageType.PluginTrigger, Guid.NewGuid().ToString("N"), payload),
            ReplControlJsonContext.Default.ReplEnvelope);
        return envelope.GetRawText();
    }

    /// <summary>The owning plugin id of one outbound Skills host.invoke envelope.</summary>
    private static string PluginIdOf(string invokeEnvelope)
    {
        using var document = JsonDocument.Parse(invokeEnvelope);
        return document.RootElement.GetProperty("payload").GetProperty("pluginId").GetString()
               ?? string.Empty;
    }

    /// <summary>One <c>capability.invoke</c> frame for skills.publish, carrying the
    /// replacement entry array as the payload.</summary>
    private static string SkillsPublishFrame(string pluginId, string entriesJson)
    {
        var payload = JsonSerializer.SerializeToElement(
            new CapabilityInvokePayload(
                pluginId,
                ReplCapabilityName.SkillsPublish,
                JsonDocument.Parse(entriesJson).RootElement.Clone()),
            ReplControlJsonContext.Default.CapabilityInvokePayload);
        var envelope = JsonSerializer.SerializeToElement(
            new ReplEnvelope(1, ReplMessageType.CapabilityInvoke, Guid.NewGuid().ToString("N"), payload),
            ReplControlJsonContext.Default.ReplEnvelope);
        return envelope.GetRawText();
    }


    private sealed class EmptyVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }

    /// <summary>The host socket for the Skills contribution flow: the shared test
    /// socket's capture machinery plus the Skills-specific invoke counting, bounded
    /// readers, and reply helpers.</summary>
    private sealed class FakeHostWebSocket : TestWebSocket
    {
        private readonly Dictionary<string, int> _skillInvokes = new(StringComparer.Ordinal);

        internal int TotalSkillInvokes => _skillInvokes.Values.Sum(static count => count);

        internal int SkillInvokesBy(string pluginId) => _skillInvokes.GetValueOrDefault(pluginId, 0);

        public async Task<string> ReadSkillInvokeAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var deadline = Task.Delay(TimeSpan.FromSeconds(15), linked.Token);
            while (true)
            {
                var message = await ReadNextAsync(
                    deadline,
                    linked,
                    "No Skills host.invoke envelope arrived.").ConfigureAwait(false);
                if (message.Contains("\"Skills\"", StringComparison.Ordinal)) return message;
            }
        }

        public async Task<string> ReadAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var deadline = Task.Delay(TimeSpan.FromSeconds(15), linked.Token);
            return await ReadNextAsync(
                deadline,
                linked,
                "No host envelope arrived.").ConfigureAwait(false);
        }

        /// <summary>Awaits one bounded window for the next outbound Skills invoke and
        /// reports whether one arrived — the negative-assertion probe for "the manager
        /// must not invoke anything further". Non-invoke messages are consumed and
        /// skipped, mirroring <see cref="ReadSkillInvokeAsync"/>. On window expiry the
        /// in-flight read is canceled and observed: a left-behind read would linger as
        /// a zombie channel reader and consume the very next message the caller's
        /// subsequent <see cref="ReadSkillInvokeAsync"/> is owed. A message racing the
        /// expiry boundary may be consumed and reported as quiet — boundary arrivals
        /// count as quiet is the chosen, stable semantics.</summary>
        public async Task<bool> TryAwaitNextSkillInvokeAsync(
            TimeSpan window,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var deadline = Task.Delay(window, linked.Token);
            while (true)
            {
                var read = ReadSentAsync(linked.Token).AsTask();
                var completed = await Task.WhenAny(read, deadline).ConfigureAwait(false);
                if (completed != read)
                {
                    linked.Cancel();
                    try
                    {
                        await read.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    return false;
                }

                var message = await read.ConfigureAwait(false);
                if (message.Contains("\"Skills\"", StringComparison.Ordinal)) return true;
            }
        }

        private async Task<string> ReadNextAsync(
            Task deadline,
            CancellationTokenSource linked,
            string timeoutMessage)
        {
            var read = ReadSentAsync(linked.Token).AsTask();
            var completed = await Task.WhenAny(read, deadline).ConfigureAwait(false);
            if (completed != read)
            {
                // Deadline won: cancel and observe the in-flight read so no zombie
                // channel reader survives (see TryAwaitNextSkillInvokeAsync).
                linked.Cancel();
                try
                {
                    await read.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }

                throw new TimeoutException(timeoutMessage);
            }

            return await read.ConfigureAwait(false);
        }

        public void Reply(PluginHostManager manager, string invokeEnvelope, string resultJson)
        {
            var envelope = JsonSerializer.Deserialize(
                invokeEnvelope,
                ReplControlJsonContext.Default.ReplEnvelope)!;
            manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" + envelope.CorrelationId +
                "\",\"payload\":" + resultJson + "}");
        }

        public void ReplyError(PluginHostManager manager, string invokeEnvelope, string code, string message)
        {
            var envelope = JsonSerializer.Deserialize(
                invokeEnvelope,
                ReplControlJsonContext.Default.ReplEnvelope)!;
            manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeError\",\"correlationId\":\"" + envelope.CorrelationId +
                "\",\"payload\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"}}");
        }

        public override ValueTask SendAsync(
            ReadOnlyMemory<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messageType != WebSocketMessageType.Text || !endOfMessage)
                throw new InvalidOperationException("The test socket only accepts complete text messages.");
            CountSkillInvoke(Encoding.UTF8.GetString(buffer.Span));
            return base.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }

        /// <summary>Counts one Skills host.invoke envelope per owning plugin; the send
        /// path is serialized through the kernel's outbound queue, so no lock is
        /// needed.</summary>
        private void CountSkillInvoke(string message)
        {
            if (!message.Contains("\"host.invoke\"", StringComparison.Ordinal) ||
                !message.Contains("\"Skills\"", StringComparison.Ordinal))
                return;
            try
            {
                var pluginId = PluginIdOf(message);
                if (pluginId.Length == 0) return;
                _skillInvokes[pluginId] = _skillInvokes.GetValueOrDefault(pluginId, 0) + 1;
            }
            catch (JsonException)
            {
                // Not a parsable invoke envelope; nothing to count.
            }
        }
    }
}
