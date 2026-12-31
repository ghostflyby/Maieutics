using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Agent;
using Maieutics.Compatibility;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Processes;
using Maieutics.Prompts;
using Microsoft.Extensions.AI;
using static Maieutics.Product.Tests.PluginProviderFixture;

namespace Maieutics.Product.Tests;

public sealed class CompatibilityAdapterTests
{
    [Fact]
    public void ToolAliasCatalogMapsForeignToolsAndFailsClosed()
    {
        Assert.True(ToolAliasCatalog.TryResolve("Read", out var read));
        Assert.Equal(["read_text", "read_image"], read.LocalTools);
        Assert.Empty(read.HostedTools);

        Assert.True(ToolAliasCatalog.TryResolve("WebSearch", out var search));
        Assert.Equal(["web_search"], search.HostedTools);
        Assert.True(ToolAliasCatalog.TryResolve("WebFetch", out var fetch));
        Assert.Equal(["web_fetch"], fetch.LocalTools);
        Assert.Equal(["web_fetch"], fetch.HostedTools);
        Assert.True(ToolAliasCatalog.TryResolve("Bash", out var bash));
        Assert.Equal(["terminal_run"], bash.LocalTools);

        var diagnostics = new List<string>();
        var allowed = ToolAliasCatalog.NarrowAllowList(["Read", "NoSuchTool"], "subagent", diagnostics);
        Assert.Equal(["read_text", "read_image"], allowed);
        Assert.Contains(diagnostics, static item => item.Contains("NoSuchTool"));

        diagnostics.Clear();
        Assert.False(ToolAliasCatalog.TryNarrowDenyList(
            ["NoSuchTool"], "subagent", diagnostics, out _));
        Assert.Contains(diagnostics, static item => item.Contains("NoSuchTool"));

        diagnostics.Clear();
        Assert.True(ToolAliasCatalog.TryCompileMatcher("Bash", "hook", diagnostics, out var matcher));
        Assert.NotNull(matcher);
        Assert.True(ToolAliasCatalog.MatchesTool(matcher, "terminal_run"));
        Assert.False(ToolAliasCatalog.TryCompileMatcher("NoSuchTool", "hook", diagnostics, out _));
        Assert.Contains(diagnostics, static item => item.Contains("NoSuchTool"));
        Assert.True(ToolAliasCatalog.TryCompileMatcher("mcp__.*", "hook", diagnostics, out _));
    }

    [Fact(Timeout = 60_000)]
    public async Task ClaudePluginAdapterCompilesAllAssetsDeterministically()
    {
        using var area = TempArea.Create("claude-adapter");
        var root = area.Path;
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(root, "commands"));
        Directory.CreateDirectory(Path.Combine(root, "agents"));
        Directory.CreateDirectory(Path.Combine(root, "rules"));
        Directory.CreateDirectory(Path.Combine(root, "skills", "demo"));
        Directory.CreateDirectory(Path.Combine(root, "hooks"));
        await File.WriteAllTextAsync(Path.Combine(root, ".claude-plugin", "plugin.json"),
            """{"name":"fixture-plugin","version":"1.0.0","description":"Fixture"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "commands", "review.md"),
            """
            ---
            description: Review a change
            arguments: [target]
            ---
            Review $ARGUMENTS at $1.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "agents", "reader.md"),
            """
            ---
            name: reader
            description: Reads files
            tools: [Read, WebSearch]
            disallowedTools: [Bash]
            maxDepth: 2
            ---
            Read the files carefully.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "rules", "python.md"),
            """
            ---
            description: Python conventions
            globs: ["**/*.py"]
            ---
            Prefer small functions.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "skills", "demo", "SKILL.md"),
            """
            ---
            name: demo
            description: Demo skill
            ---
            Demo skill body.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, ".mcp.json"),
            """
            {"mcpServers":{"fixture":{"command":"echo","args":["ok"]}}}
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "hooks", "hooks.json"),
            """
            {"hooks":{
              "PreToolUse":[{"matcher":"Bash","hooks":[
                {"type":"command","command":"printf '{\"decision\":\"allow\"}'","timeout":30}]}],
              "UserPromptSubmit":[{"hooks":[{"type":"prompt","prompt":"Evaluate the submission."}]}],
              "PermissionRequest":[{"hooks":[{"type":"command","command":"true"}]}],
              "PreToolUseExtra":[{"hooks":[{"type":"command","command":"true"}]}],
              "PostToolUse":[{"hooks":[{"type":"http","url":"https://invalid.example"}]}]
            }}
            """, TestContext.Current.CancellationToken);

        Assert.True(CompatibilityPluginAdapters.TryLoad(
            root, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out var format, out var descriptor, out var error), error);
        Assert.Equal(PluginManifestFormat.ClaudePlugin, format);
        Assert.NotNull(descriptor);
        Assert.Equal("fixture-plugin", descriptor.Id);
        Assert.Equal("claude-plugin", descriptor.CompatibilityFormat);
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(descriptor));
        Assert.True(descriptor.InspectionsContentReadAll);
        Assert.True(descriptor.InspectionsUserInputRead == false);
        Assert.Contains("model.complete", descriptor.Capabilities);
        Assert.Contains(descriptor.Extensions, static entry => entry.Kind == "PromptTemplate");
        Assert.Contains(descriptor.Extensions, static entry => entry.Kind == "SubagentProfile");
        Assert.Contains(descriptor.Extensions, static entry => entry.Kind == "SystemPrompt");
        Assert.Contains(descriptor.Extensions, static entry => entry.Kind == "Skills");
        Assert.Contains(descriptor.Extensions, static entry => entry.Kind == "ExternalHookCommand");
        Assert.Single(descriptor.McpServers);
        Assert.Contains(descriptor.CompatibilityDiagnostics, static item => item.Contains("commands/review.md"));
        Assert.Contains(descriptor.CompatibilityDiagnostics, static item => item.Contains("PermissionRequest"));
        Assert.Contains(descriptor.CompatibilityDiagnostics, static item => item.Contains("http"));

        var hookEntry = descriptor.Extensions.Single(static entry =>
            entry.Kind == "ExternalHookCommand" && ExternalHookCommandContributionKind.Parse(entry.Data).Event == "PreToolUse");
        var hook = ExternalHookCommandContributionKind.Parse(hookEntry.Data);
        Assert.Equal(5000, hook.TimeoutMs);
        Assert.Equal("Bash", hook.Matcher);
        var review = PluginDeclarationFingerprint.Describe(descriptor);
        Assert.Contains(review, static item =>
            item is { Kind: "externalHookCommand", Value: not null } &&
            item.Value.Contains("sandbox=require") && item.Value.Contains("matcher=Bash") &&
            item.Value.Contains("printf"));
        Assert.Contains(review, static item => item is { Kind: "compatibility", Value: "claude-plugin" });

        var promptEntry = descriptor.Extensions.Single(static entry =>
            entry.Kind == "SubagentProfile");
        var profile = SubagentProfileContributionKind.Parse(promptEntry.Data);
        Assert.Equal("reader", profile.Name);
        Assert.Equal(["read_text", "read_image", "web_search"], profile.Tools);
        Assert.Equal(["terminal_run"], profile.ExcludeTools);
        Assert.Equal(2, profile.MaxDepth);

        var templateEntry = descriptor.Extensions.Single(static entry => entry.Kind == "PromptTemplate");
        var template = PromptTemplateContributionKind.ParseStatic(templateEntry.Data, descriptor.Id);
        Assert.Equal("review", template.Name);
        Assert.Contains("{{target}}", template.Template);
        Assert.Contains(template.Arguments, static argument => argument.Name == "target");

        Assert.True(CompatibilityPluginAdapters.TryLoad(
            root, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var second, out _));
        Assert.Equal(
            PluginDeclarationFingerprint.Compute(descriptor),
            PluginDeclarationFingerprint.Compute(second!));
    }

    [Fact(Timeout = 60_000)]
    public async Task UnmappableDenyListAndMatcherInvalidateDeclarations()
    {
        using var area = TempArea.Create("compat-fail-closed");
        var root = area.Path;
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(root, "agents"));
        Directory.CreateDirectory(Path.Combine(root, "hooks"));
        await File.WriteAllTextAsync(Path.Combine(root, ".claude-plugin", "plugin.json"),
            """{"name":"fail-closed"}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "agents", "bad.md"),
            """
            ---
            name: bad
            description: Bad role
            disallowedTools: [UnknownTool]
            ---
            Instructions.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "agents", "narrow.md"),
            """
            ---
            name: narrow
            description: Narrow role
            tools: [UnknownTool]
            ---
            Instructions.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "hooks", "hooks.json"),
            """
            {"hooks":{"PreToolUse":[{"matcher":"UnknownTool","hooks":[
              {"type":"command","command":"true"}]}]}}
            """, TestContext.Current.CancellationToken);

        Assert.True(CompatibilityPluginAdapters.TryLoad(
            root, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        var profiles = descriptor.Extensions
            .Where(static entry => entry.Kind == "SubagentProfile")
            .Select(static entry => SubagentProfileContributionKind.Parse(entry.Data))
            .ToArray();
        Assert.Equal("narrow", Assert.Single(profiles).Name);
        Assert.Empty(profiles[0].Tools!);
        Assert.DoesNotContain(descriptor.Extensions,
            static entry => entry.Kind == "ExternalHookCommand");
        Assert.Contains(descriptor.CompatibilityDiagnostics, static item => item.Contains("UnknownTool"));
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceMarkdownAssetsCompileRulesGlobsAndPromptTemplate()
    {
        using var area = TempArea.Create("workspace-assets");
        var root = area.Path;
        Directory.CreateDirectory(Path.Combine(root, ".agents", "commands"));
        Directory.CreateDirectory(Path.Combine(root, ".agents", "agents"));
        Directory.CreateDirectory(Path.Combine(root, ".agents", "rules"));
        Directory.CreateDirectory(Path.Combine(root, ".claude", "rules"));
        await File.WriteAllTextAsync(Path.Combine(root, ".agents", "commands", "hello.md"),
            """
            ---
            description: Say hello
            ---
            Hello $ARGUMENTS!
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, ".agents", "agents", "reviewer.md"),
            """
            ---
            description: Review code
            tools: [Read]
            ---
            Review the code.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, ".agents", "rules", "python.md"),
            """
            ---
            globs: ["**/*.py"]
            ---
            Python only rule.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, ".claude", "rules", "claude.md"),
            """
            ---
            alwaysApply: true
            ---
            Claude workspace rule.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "CLAUDE.md"),
            "Root Claude instructions.", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, ".agents", "plugins.json"),
            """
            {"plugins":[{"name":"suggested","source":"https://example.invalid/repo.git","ref":"v1","rationale":"Useful"}]}
            """, TestContext.Current.CancellationToken);

        var options = new MaieuticsCompatibilityOptions
        {
            ClaudeWorkspace =
            {
                ReadOnlyAssets = true
            }
        };
        var assets = WorkspaceCompatibilityAssets.Load(root, options);
        Assert.Equal(2, assets.Descriptors.Count);
        Assert.Contains(assets.Descriptors, static descriptor => descriptor.Id == "workspace:.agents");
        Assert.Contains(assets.Descriptors, static descriptor => descriptor.Id == "workspace:.claude");
        var suggestion = Assert.Single(assets.Recommendations);
        Assert.Equal("suggested", suggestion.Name);
        Assert.Equal("v1", suggestion.Ref);
        Assert.False(suggestion.Installed);

        var agents = assets.Descriptors.Single(static descriptor => descriptor.Id == "workspace:.agents");
        var template = PromptTemplateContributionKind.ParseStatic(
            agents.Extensions.Single(static entry => entry.Kind == "PromptTemplate").Data, agents.Id);
        Assert.Equal("hello", template.Name);
        Assert.Contains("{{arguments}}", template.Template);
        var profile = SubagentProfileContributionKind.Parse(
            agents.Extensions.Single(static entry => entry.Kind == "SubagentProfile").Data);
        Assert.Equal("reviewer", profile.Name);
        Assert.Equal(["read_text", "read_image"], profile.Tools);

        var candidates = new List<PromptSegmentCandidate>();
        foreach (var descriptor in assets.Descriptors)
        {
            foreach (var entry in descriptor.Extensions.Where(static entry => entry.Kind == "SystemPrompt"))
            {
                using var document = JsonDocument.Parse("[" + entry.Data.GetRawText() + "]");
                Assert.True(SystemPromptContributionKind.TryRead(
                    document.RootElement, descriptor.Id, out var entries, out var ruleError, PromptPhase.Workspace),
                    ruleError);
                foreach (var item in entries)
                    candidates.Add(new PromptSegmentCandidate(item.Name, item.Content,
                        PathGlobs: item.PathGlobs));
            }
        }

        var context = new PromptComposeContext(
            null, AgentRunKind.Root, root, [], new HashSet<string>(), new HashSet<string>(),
            new HashSet<string>(), AgentModelCapabilities.StreamingText, new HashSet<string>(),
            null, null, ImmutableDictionary<string, object?>.Empty,
            ["src/main.py", "README.md"]);
        var orchestrator = new PromptOrchestrator([new StaticContributor(candidates)]);
        var composition = await orchestrator.ComposeAsync(context, null, 10_000, TestContext.Current.CancellationToken);
        Assert.Contains(composition.Sections, static section => section.Contains("Python only rule."));
        Assert.Contains(composition.Sections, static section => section.Contains("Claude workspace rule."));
        Assert.Contains(composition.Sections, static section => section.Contains("Root Claude instructions."));
        var filtered = new PromptComposeContext(
            null, AgentRunKind.Root, root, [], new HashSet<string>(), new HashSet<string>(),
            new HashSet<string>(), AgentModelCapabilities.StreamingText, new HashSet<string>(),
            null, null, ImmutableDictionary<string, object?>.Empty, ["README.md"]);
        var filteredComposition = await orchestrator.ComposeAsync(
            filtered, null, 10_000, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(filteredComposition.Sections, static section => section.Contains("Python only rule."));
    }

    [Fact]
    public void InstructionSurfaceRegistryProtectsClaudeInstructionAssets()
    {
        var registry = InstructionSurfaceRegistry.Core;
        Assert.True(registry.IsInstructionSurface(".claude/rules/style.md"));
        Assert.True(registry.IsInstructionSurface(".claude/commands/deploy.md"));
        Assert.True(registry.IsInstructionSurface(".claude/agents/reviewer.md"));
        Assert.True(registry.IsInstructionSurface(".claude/skills/demo/SKILL.md"));
        Assert.True(registry.IsInstructionSurface(".cursor/rules/style.mdc"));
        Assert.True(registry.IsInstructionSurface("CLAUDE.md"));
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginInstallerInstallsUpdatesDiffsAndRemovesLocalPlugin()
    {
        using var area = TempArea.Create("plugin-install");
        var source = Path.Combine(area.Path, "source");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        Directory.CreateDirectory(Path.Combine(source, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(source, "commands"));
        await File.WriteAllTextAsync(Path.Combine(source, ".claude-plugin", "plugin.json"),
            """{"name":"installable"}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nFirst command.", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);

        var installed = await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        Assert.Equal("installable", installed.PluginId);
        Assert.True(File.Exists(lockPath));
        var lockFile = manager.LoadLockFile();
        var entry = Assert.Single(lockFile.Plugins).Value;
        Assert.Equal("installable", entry.PluginId);
        Assert.Equal("claude-plugin", entry.CompatibilityFormat);
        Assert.Equal(64, entry.ContentHash.Length);
        Assert.StartsWith("file://", entry.SourceUri);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "installable");
        Assert.True(Directory.Exists(installedRoot));
        var deno = File.ReadAllText(Path.Combine(pluginsRoot, "deno.json"));
        Assert.Contains("./installed/installable", deno);

        var unchanged = await manager.UpdateAsync("installable", TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(unchanged).Changed);

        await File.WriteAllTextAsync(Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nChanged command.", TestContext.Current.CancellationToken);
        var updated = await manager.UpdateAsync("installable", TestContext.Current.CancellationToken);
        var updateResult = Assert.Single(updated);
        Assert.True(updateResult.Changed);
        Assert.NotNull(updateResult.DeclarationDiff);
        Assert.Contains("PromptTemplate", updateResult.DeclarationDiff);
        Assert.Contains("Changed command.", File.ReadAllText(
            Path.Combine(installedRoot, "commands", "one.md")));
        Assert.NotEqual(entry.ContentHash, manager.LoadLockFile().Plugins["installable"].ContentHash);

        var removed = manager.Remove("installable", TestContext.Current.CancellationToken);
        Assert.True(removed.Removed);
        Assert.False(Directory.Exists(installedRoot));
        Assert.Empty(manager.LoadLockFile().Plugins);
    }

    [Fact(Timeout = 60_000)]
    public async Task ExternalCommandHookRequiresSandboxAndFiltersContent()
    {
        RequireSimulatedHost();
        using var pluginArea = TempArea.Create("external-hook-plugin");
        using var workspaceArea = TempArea.Create("external-hook-workspace");
        var sessionId = AgentSessionId.Create();
        var workspace = workspaceArea.Path;
        var pluginRoot = pluginArea.Path;
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "maieutics.json"),
            """
            {
              "extensions":{
                "ExternalHookCommand":[{
                  "name":"pre",
                  "event":"PreToolUse",
                  "type":"command",
                  "matcher":"read_text",
                  "command":"cat > \"$MAIEUTICS_WORKSPACE_ROOT/hook-stdin.json\"; printf '{\"decision\":\"allow\"}'"
                }]
              }
            }
            """, TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginArea.Path);
        var sandbox = new PolicyProcessSandboxPolicy(
            ProcessSandboxMode.Require,
            createTemporaryDirectory: static () => Directory.CreateTempSubdirectory("mc-hook-sandbox-").FullName,
            workspaceRoot: () => workspace);
        var sandboxAvailable = sandbox.GetStatus().LauncherAvailable;
        var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            pluginArea.Path, TestContext.Current.CancellationToken, approvalsPath: approvals,
            processSandboxPolicy: sandbox,
            sessionWorkspaceRootResolver: id => id == sessionId ? workspace : null,
            permissionAcquirer: TestPermissionPolicies.Unconfigured());

        await using (harness)
        {
            var hook = harness.Manager.CaptureToolPreInvokeHook();
            Assert.NotNull(hook);
            using var arguments = JsonDocument.Parse("""{"secret":"argument-secret"}""");
            var notification = new AgentLifecycleEvent(
                "tool.before", sessionId.Value, AgentRunId.Create().Value, Tool: "read_text",
                CallId: Guid.NewGuid(), Arguments: arguments.RootElement.Clone());
            var decision = await hook(notification, TestContext.Current.CancellationToken);
            if (!sandboxAvailable)
            {
                Assert.Equal(AgentToolPreInvokeAction.Deny, decision.Action);
                return;
            }

            Assert.Equal(AgentToolPreInvokeAction.Allow, decision.Action);
            var stdin = await File.ReadAllTextAsync(
                Path.Combine(workspace, "hook-stdin.json"), TestContext.Current.CancellationToken);
            using var payload = JsonDocument.Parse(stdin);
            Assert.Equal("PreToolUse", payload.RootElement.GetProperty("event").GetString());
            Assert.Equal("read_text", payload.RootElement.GetProperty("tool_name").GetString());
            Assert.False(payload.RootElement.TryGetProperty("arguments", out _));
            Assert.False(payload.RootElement.TryGetProperty("tool_input", out _));
            Assert.DoesNotContain("argument-secret", stdin);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task UnsandboxedPlanningIsRefusedClosedForExternalHooks()
    {
        RequireSimulatedHost();
        using var pluginArea = TempArea.Create("external-hook-unsandboxed");
        using var workspaceArea = TempArea.Create("external-hook-unsandboxed-workspace");
        var sessionId = AgentSessionId.Create();
        var pluginRoot = pluginArea.Path;
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "maieutics.json"),
            """
            {
              "extensions":{
                "ExternalHookCommand":[{
                  "name":"pre",
                  "event":"PreToolUse",
                  "type":"command",
                  "matcher":"read_text",
                  "command":"printf '{\"decision\":\"allow\"}'"
                }]
              }
            }
            """, TestContext.Current.CancellationToken);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginArea.Path);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            pluginArea.Path, TestContext.Current.CancellationToken, approvalsPath: approvals,
            processSandboxPolicy: new UnsandboxedPolicy(),
            sessionWorkspaceRootResolver: id => id == sessionId ? workspaceArea.Path : null,
            permissionAcquirer: TestPermissionPolicies.Unconfigured());
        var hook = harness.Manager.CaptureToolPreInvokeHook();
        Assert.NotNull(hook);
        var notification = new AgentLifecycleEvent(
            "tool.before", sessionId.Value, AgentRunId.Create().Value, Tool: "read_text",
            CallId: Guid.NewGuid());
        var decision = await hook(notification, TestContext.Current.CancellationToken);
        Assert.Equal(AgentToolPreInvokeAction.Deny, decision.Action);
        Assert.Contains("Sandboxed", decision.Reason);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("read", new[] { "read_text" }, new string[0])]
    [InlineData("empty", new string[0], new string[0])]
    [InlineData("exclude", null, new[] { "web_search" })]
    public async Task SubagentNarrowingAppliesToLocalAndHostedTools(
        string mode,
        string[]? allowed,
        string[] excluded)
    {
        var token = TestContext.Current.CancellationToken;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "spawn_probe")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var readText = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "read_text" });
        var writeText = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "write_text" });
        var spawnTool = AIFunctionFactory.Create(
            async (AIFunctionArguments arguments, CancellationToken cancellation) =>
            {
                var spawner = AgentSubagentContext.GetRequired(arguments);
                var handle = await spawner.StartChildAsync(new AgentSubagentSpec
                {
                    Input = "child task",
                    AllowedTools = allowed,
                    ExcludeTools = excluded
                }, cancellation);
                var result = await handle.Completion.WaitAsync(cancellation);
                return JsonSerializer.SerializeToElement(result.Report);
            },
            new AIFunctionFactoryOptions { Name = "spawn_probe" });
        var hosted = new AITool[]
        {
            new HostedWebSearchTool(), new FakeHostedTool("web_fetch"), new FakeHostedTool("code_interpreter")
        };
        var profile = new AgentRunProfile(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new NoopSink() }
            },
            tools: [readText, writeText, spawnTool],
            hostedTools: hosted);
        var session = new AgentSession(new FixedTestProfileProvider(profile));
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("go"), token);
        await foreach (var _ in run.Events.WithCancellation(token)) { }
        await run.Completion.WaitAsync(token);
        Assert.True(client.Options.Count >= 2);
        var childTools = client.Options[1]?.Tools ?? [];
        var localNames = childTools.OfType<AIFunction>().Select(static tool => tool.Name)
            .OrderBy(static name => name, StringComparer.Ordinal).ToArray();
        var hostedNames = childTools.Where(static tool => tool is not AIFunction)
            .Select(static tool => tool.Name)
            .OrderBy(static name => name, StringComparer.Ordinal).ToArray();
        if (mode == "read")
        {
            Assert.Equal(["read_text"], localNames);
            Assert.Empty(hostedNames);
        }
        else if (mode == "empty")
        {
            Assert.Empty(localNames);
            Assert.Empty(hostedNames);
        }
        else
        {
            Assert.Contains("read_text", localNames);
            Assert.Contains("write_text", localNames);
            Assert.Equal(["code_interpreter", "web_fetch"], hostedNames);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ForeignPluginRemainsInertUntilApprovedAndPromptHookRunsModelComplete()
    {
        RequireSimulatedHost();
        using var pluginArea = TempArea.Create("compat-prompt-hook");
        var root = pluginArea.Path;
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(root, "hooks"));
        Directory.CreateDirectory(Path.Combine(root, "commands"));
        await File.WriteAllTextAsync(Path.Combine(root, ".claude-plugin", "plugin.json"),
            """{"name":"prompt-hook-plugin"}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "commands", "review.md"),
            """
            ---
            description: Review
            ---
            Review $ARGUMENTS
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "hooks", "hooks.json"),
            """
            {"hooks":{"UserPromptSubmit":[{"hooks":[
              {"type":"prompt","prompt":"Check the user submission."}]}]}}
            """, TestContext.Current.CancellationToken);
        var completionClient = new ScriptedChatClient(
            (_, _) => StreamAsync("{\"decision\":\"deny\",\"reason\":\"prompt says no\"}"));
        var model = new PluginModelCapabilities(
            (Func<PluginModelCompleteSettings>)(() => new PluginModelCompleteSettings(1, 512, TimeSpan.FromSeconds(5))),
            (_, _) => Task.FromResult<(IChatClient ChatClient, AgentModelIdentity? Identity, IAsyncDisposable Lease)?>(
                (completionClient, null, new NoopDisposable())));
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root, TestContext.Current.CancellationToken, modelCapabilities: model);
        var pluginId = "prompt-hook-plugin";
        var approvals = await harness.Manager.ForWorkspace(null).ListPluginApprovalsAsync(TestContext.Current.CancellationToken);
        var pending = Assert.Single(approvals, item => item.PluginId == pluginId);
        Assert.Equal(PluginApprovalState.PendingApproval, pending.State);
        Assert.Empty(harness.Manager.SnapshotPromptTemplates());
        var blocked = await harness.Manager.EvaluateUserPromptSubmitAsync(
            new UserPromptSubmitEvaluateRequest("sub-1", AgentSessionId.Create().ToString(), "hello", null, 0, null),
            TestContext.Current.CancellationToken);
        Assert.True(blocked.Allowed);
        var review = await harness.Manager.ForWorkspace(null).ReviewDeclarationAsync(pluginId, TestContext.Current.CancellationToken);
        Assert.NotNull(review);
        Assert.Contains(review.Proposed, static item => item is { Kind: "compatibility", Value: "claude-plugin" });
        Assert.Contains(review.Proposed, static item => item is { Kind: "observation", Name: "userInputRead" });
        Assert.Contains(review.Proposed, static item => item is { Kind: "capability", Name: "model.complete" });
        await harness.Manager.ApproveAsync(pluginId, TestContext.Current.CancellationToken);
        Assert.Contains(harness.Manager.SnapshotPromptTemplates(), static template => template.Name == "review");
        var denied = await harness.Manager.EvaluateUserPromptSubmitAsync(
            new UserPromptSubmitEvaluateRequest("sub-2", AgentSessionId.Create().ToString(), "hello", null, 0, null),
            TestContext.Current.CancellationToken);
        Assert.False(denied.Allowed);
        Assert.Equal("prompt says no", denied.Reason);
        Assert.NotEmpty(completionClient.Requests);
        var promptInput = completionClient.Requests[0].SelectMany(static message => message.Contents)
            .OfType<TextContent>().First().Text;
        Assert.Contains("Check the user submission.", promptInput);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceAssetsFeedPromptTemplatesRulesAndSubagentProfiles()
    {
        RequireSimulatedHost();
        using var workspaceArea = TempArea.Create("compat-workspace-manager");
        var workspace = workspaceArea.Path;
        Directory.CreateDirectory(Path.Combine(workspace, ".agents", "commands"));
        Directory.CreateDirectory(Path.Combine(workspace, ".agents", "agents"));
        Directory.CreateDirectory(Path.Combine(workspace, ".agents", "rules"));
        await File.WriteAllTextAsync(Path.Combine(workspace, ".agents", "commands", "hello.md"),
            """
            ---
            description: Hello
            ---
            Hello $ARGUMENTS!
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".agents", "agents", "reviewer.md"),
            """
            ---
            description: Reviews
            ---
            Review carefully.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".agents", "rules", "style.md"),
            """
            ---
            ---
            Always use tabs.
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".agents", "plugins.json"),
            """{"plugins":[{"name":"suggested","source":"https://example.invalid/p.git"}]}""",
            TestContext.Current.CancellationToken);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(workspaceArea.Path, "plugins"), TestContext.Current.CancellationToken);
        var scoped = harness.Manager.ForWorkspace(workspace);
        var templates = scoped.SnapshotPromptTemplates();
        Assert.Contains(templates, static template => template is { Name: "hello", Source: "workspace" });
        var expanded = await harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/hello world", AgentSessionId.Create().ToString(), workspace, TestContext.Current.CancellationToken);
        Assert.True(expanded.Found);
        Assert.True(expanded.Success, expanded.Error);
        Assert.Equal("Hello world!", expanded.Text);
        Assert.False(Assert.Single(scoped.GetPluginRecommendations()).Installed);
        var context = new PromptComposeContext(
            null, AgentRunKind.Root, workspace, [], new HashSet<string>(), new HashSet<string>(),
            new HashSet<string>(), AgentModelCapabilities.StreamingText, new HashSet<string>(),
            null, null, ImmutableDictionary<string, object?>.Empty);
        var prompts = await harness.Manager.GetSystemPromptsAsync(
            context, (JsonElement?)null, TestContext.Current.CancellationToken);
        Assert.Contains(prompts, static prompt => prompt.Name == "style" && prompt.Content.Contains("Always use tabs."));
        var hostManager = harness.Manager;
        var registry = new SubagentProfileRegistry(() => hostManager);
        Assert.Contains(registry.Snapshot(workspace),
            static profile => profile is { Name: "reviewer", Source: "workspace:.agents" });
    }

    [Fact]
    public void PromptPathExtractionNormalizesWorkspaceUrisAndLineSuffixes()
    {
        using var area = TempArea.Create("compat-paths");
        var request = new AgentPromptComposeRequest(
            AgentSessionId.Create(), AgentRunKind.Root, [], AgentModelCapabilities.StreamingText, null, null)
        {
            InputTexts =
            [
                "Please update workspace://local/src/main.py:12 and tests/test_app.py:3.",
                "Also workspace://local/src/my%20file.py and workspace://local/src/a%23b.py."
            ]
        };
        var context = PromptComposeContext.Create(request, area.Path);
        Assert.Contains("src/main.py", context.WorkspaceFilePaths!);
        Assert.Contains("tests/test_app.py", context.WorkspaceFilePaths!);
        Assert.Contains("src/my file.py", context.WorkspaceFilePaths!);
        Assert.Contains("src/a#b.py", context.WorkspaceFilePaths!);
    }

    [Fact(Timeout = 60_000)]
    public async Task FailedInstallAndUpdateLeavePreviousPluginStateIntact()
    {
        using var area = TempArea.Create("compat-install-rollback");
        var source = Path.Combine(area.Path, "source");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        Directory.CreateDirectory(Path.Combine(source, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(source, "commands"));
        await File.WriteAllTextAsync(Path.Combine(source, ".claude-plugin", "plugin.json"),
            """{"name":"rollback"}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nVersion one.", TestContext.Current.CancellationToken);

        Directory.CreateDirectory(pluginsRoot);
        var denoPath = Path.Combine(pluginsRoot, "deno.json");
        var conflictingDeno =
            """{"imports":{"@maieutics/installed-rollback":"./installed/elsewhere"}}""";
        await File.WriteAllTextAsync(denoPath, conflictingDeno, TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);
        await Assert.ThrowsAsync<PluginInstallException>(() =>
            manager.InstallAsync(source, null, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(pluginsRoot, "installed", "rollback")));
        Assert.Empty(manager.LoadLockFile().Plugins);
        Assert.Equal(conflictingDeno, await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken));

        await File.WriteAllTextAsync(denoPath,
            """{"imports":{"@maieutics/installed-rollback":"./installed/rollback"}}""",
            TestContext.Current.CancellationToken);
        await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "rollback");
        var installedCommand = Path.Combine(installedRoot, "commands", "one.md");
        await File.WriteAllTextAsync(installedCommand,
            "---\ndescription: One\n---\nVersion one in managed directory.",
            TestContext.Current.CancellationToken);
        var hashBefore = manager.LoadLockFile().Plugins["rollback"].ContentHash;
        await File.WriteAllTextAsync(Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nVersion two.", TestContext.Current.CancellationToken);
        var conflictingUpdate =
            """{"imports":{"@maieutics/installed-rollback":"./installed/other"}}""";
        await File.WriteAllTextAsync(denoPath, conflictingUpdate, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<PluginInstallException>(() =>
            manager.UpdateAsync("rollback", TestContext.Current.CancellationToken));
        Assert.Contains("Version one in managed directory.",
            await File.ReadAllTextAsync(installedCommand, TestContext.Current.CancellationToken));
        Assert.Equal(hashBefore, manager.LoadLockFile().Plugins["rollback"].ContentHash);
        Assert.Equal(conflictingUpdate, await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken));
        var stagingRoot = Path.Combine(pluginsRoot, ".installing");
        if (Directory.Exists(stagingRoot))
            Assert.Empty(Directory.EnumerateDirectories(stagingRoot));
    }

    [Fact(Timeout = 60_000)]
    public async Task InstallerOwnsOnlyImportsItCreated()
    {
        using var area = TempArea.Create("compat-import-ownership");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        Directory.CreateDirectory(pluginsRoot);
        var denoPath = Path.Combine(pluginsRoot, "deno.json");
        var hexKey = "@maieutics/jsr-" +
                     Convert.ToHexStringLower(Encoding.UTF8.GetBytes("@a/b"));
        await File.WriteAllTextAsync(denoPath,
            new JsonObject
            {
                ["imports"] = new JsonObject
                {
                    [hexKey] = "jsr:@a/b@1.0.0",
                    ["user-alias"] = "jsr:@a/b@1.0.0"
                }
            }.ToJsonString(), TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);

        await manager.InstallAsync("jsr:@a/b@1.0.0", null, TestContext.Current.CancellationToken);
        Assert.False(manager.LoadLockFile().Plugins["@a/b"].ImportOwned ?? true);
        var removed = manager.Remove("@a/b", TestContext.Current.CancellationToken);
        Assert.True(removed.Removed);
        var imports = JsonDocument.Parse(
                await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.Equal("jsr:@a/b@1.0.0", imports.GetProperty(hexKey).GetString());
        Assert.Equal("jsr:@a/b@1.0.0", imports.GetProperty("user-alias").GetString());

        var arrayPluginsRoot = Path.Combine(area.Path, "plugins-array");
        Directory.CreateDirectory(arrayPluginsRoot);
        var arrayDenoPath = Path.Combine(arrayPluginsRoot, "deno.json");
        await File.WriteAllTextAsync(arrayDenoPath, "[]", TestContext.Current.CancellationToken);
        var arrayManager = new PluginInstallationManager(
            arrayPluginsRoot, Path.Combine(area.Path, "array.lock.json"), approvalsPath);
        await Assert.ThrowsAsync<PluginInstallException>(() =>
            arrayManager.InstallAsync("jsr:@a/b@1.0.0", null, TestContext.Current.CancellationToken));
        Assert.Equal("[]", await File.ReadAllTextAsync(arrayDenoPath, TestContext.Current.CancellationToken));
        Assert.Empty(arrayManager.LoadLockFile().Plugins);
    }

    [Fact(Timeout = 60_000)]
    public async Task LegacyJsrLockfileRemovalCleansOnlyMatchingImport()
    {
        using var area = TempArea.Create("compat-legacy-jsr");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        Directory.CreateDirectory(pluginsRoot);
        var denoPath = Path.Combine(pluginsRoot, "deno.json");
        await File.WriteAllTextAsync(denoPath,
            """
            {"imports":{
              "@maieutics/jsr-a-b-c":"jsr:@a/b-c@1.0.0",
              "user-alias":"jsr:@a/b-c@1.0.0"
            }}
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(lockPath,
            """
            {
              "version":1,
              "plugins":{
                "@a/b-c":{
                  "pluginId":"@a/b-c",
                  "sourceUri":"jsr:@a/b-c@1.0.0",
                  "pinnedRef":"1.0.0",
                  "resolvedCommit":null,
                  "contentHash":"legacy",
                  "compatibilityFormat":"registry",
                  "installedAt":"2026-01-01T00:00:00Z"
                }
              }
            }
            """, TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);
        Assert.NotEqual(false, manager.LoadLockFile().Plugins["@a/b-c"].ImportOwned);

        var removed = manager.Remove("@a/b-c", TestContext.Current.CancellationToken);
        Assert.True(removed.Removed);
        var imports = JsonDocument.Parse(
                await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.False(imports.TryGetProperty("@maieutics/jsr-a-b-c", out _));
        Assert.Equal("jsr:@a/b-c@1.0.0", imports.GetProperty("user-alias").GetString());
        Assert.Empty(manager.LoadLockFile().Plugins);
    }

    [Fact(Timeout = 60_000)]
    public async Task JsrImportsAreUnambiguousAndRemovalKeepsUserAliases()
    {
        using var area = TempArea.Create("compat-jsr");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "approvals.json"));
        await manager.InstallAsync("jsr:@a-b/c@1.0.0", null, TestContext.Current.CancellationToken);
        await manager.InstallAsync("jsr:@a/b-c@1.0.0", null, TestContext.Current.CancellationToken);
        var denoPath = Path.Combine(pluginsRoot, "deno.json");
        var imports = JsonDocument.Parse(await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        var pluginImports = imports.EnumerateObject()
            .Where(static item => item.Name.StartsWith("@maieutics/jsr-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, pluginImports.Length);
        var keys = pluginImports.Select(static item => item.Name).ToArray();
        Assert.Equal(2, keys.Distinct(StringComparer.Ordinal).Count());
        var lockFile = manager.LoadLockFile();
        Assert.Equal(2, lockFile.Plugins.Count);
        var root = JsonNode.Parse(await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))!
            .AsObject();
        root["imports"]!["user-alias"] = "jsr:@a/b-c@1.0.0";
        await File.WriteAllTextAsync(denoPath, root.ToJsonString(), TestContext.Current.CancellationToken);
        var removed = manager.Remove("@a/b-c", TestContext.Current.CancellationToken);
        Assert.True(removed.Removed);
        var after = JsonDocument.Parse(await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.Equal("jsr:@a/b-c@1.0.0", after.GetProperty("user-alias").GetString());
        Assert.False(after.TryGetProperty(lockFile.Plugins["@a/b-c"].ImportKey!, out _));
    }

    [Fact]
    public void WorkspaceAssetCacheScopesExtensionsAndRefreshesRecommendations()
    {
        using var area = TempArea.Create("compat-cache");
        var workspace = area.Path;
        var rules = Path.Combine(workspace, ".agents", "rules");
        Directory.CreateDirectory(rules);
        for (var index = 0; index < 129; index++)
            File.WriteAllText(Path.Combine(rules, $"note-{index:D3}.txt"), "ignored");
        var markdownOptions = new MaieuticsCompatibilityOptions();
        var before = WorkspaceCompatibilityAssets.Load(workspace, markdownOptions);
        Assert.Empty(before.Descriptors);
        File.WriteAllText(Path.Combine(rules, "z.md"), "---\ndescription: New\n---\nNew rule.");
        Assert.Contains(
            WorkspaceCompatibilityAssets.Load(workspace, markdownOptions).Descriptors,
            static descriptor => descriptor.Extensions.Any(static entry => entry.Kind == "SystemPrompt"));

        var recommendationOptions = new MaieuticsCompatibilityOptions { MarkdownAssets = false };
        Assert.Empty(WorkspaceCompatibilityAssets.Load(workspace, recommendationOptions).Recommendations);
        File.WriteAllText(Path.Combine(workspace, ".agents", "plugins.json"),
            """{"plugins":[{"name":"suggested","source":"https://example.invalid/p.git"}]}""");
        Assert.Single(WorkspaceCompatibilityAssets.Load(workspace, recommendationOptions).Recommendations);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentInstallsPreserveBothLockEntries()
    {
        using var area = TempArea.Create("compat-concurrent-install");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        var arrived = 0;
        var bothFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PluginInstallationManager.ProcessResult> Run(
            string executable,
            string workingDirectory,
            string? _,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            if (arguments[0] == "clone")
            {
                var staging = arguments[^1];
                var source = new Uri(arguments[^2]);
                var name = Path.GetFileNameWithoutExtension(source.AbsolutePath);
                Directory.CreateDirectory(staging);
                await File.WriteAllTextAsync(
                    Path.Combine(staging, "maieutics.json"),
                    """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", cancellationToken);
                await File.WriteAllTextAsync(
                    Path.Combine(staging, "mod.ts"), $"export const name = '{name}';", cancellationToken);
                if (Interlocked.Increment(ref arrived) == 2) bothFetched.SetResult();
                await bothFetched.Task.WaitAsync(cancellationToken);
                return new PluginInstallationManager.ProcessResult(0, string.Empty, string.Empty);
            }

            if (arguments[0] == "rev-parse")
                return new PluginInstallationManager.ProcessResult(0, "commit", string.Empty);
            return new PluginInstallationManager.ProcessResult(1, string.Empty, "unexpected command");
        }

        var managerA = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath, runProcess: Run);
        var managerB = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath, runProcess: Run);

        var results = await Task.WhenAll(
            managerA.InstallAsync("https://example.invalid/alpha.git", null, TestContext.Current.CancellationToken),
            managerB.InstallAsync("https://example.invalid/beta.git", null, TestContext.Current.CancellationToken));

        Assert.Equal(["alpha", "beta"], results.Select(static result => result.PluginId).Order().ToArray());
        var lockFile = managerA.LoadLockFile();
        Assert.Equal(["alpha", "beta"], lockFile.Plugins.Keys.Order().ToArray());
        var imports = JsonDocument.Parse(
                await File.ReadAllTextAsync(
                    Path.Combine(pluginsRoot, "deno.json"), TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.Equal("./installed/alpha", imports.GetProperty("@maieutics/installed-alpha").GetString());
        Assert.Equal("./installed/beta", imports.GetProperty("@maieutics/installed-beta").GetString());
        Assert.True(Directory.Exists(Path.Combine(pluginsRoot, "installed", "alpha")));
        Assert.True(Directory.Exists(Path.Combine(pluginsRoot, "installed", "beta")));
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentUpdatesRejectStaleCommit()
    {
        using var area = TempArea.Create("compat-concurrent-update");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        async Task<PluginInstallationManager.ProcessResult> WriteModuleCloneAsync(
            IReadOnlyList<string> arguments,
            string version,
            string commit,
            CancellationToken cancellationToken)
        {
            if (arguments[0] == "clone")
            {
                var staging = arguments[^1];
                Directory.CreateDirectory(staging);
                await File.WriteAllTextAsync(
                    Path.Combine(staging, "maieutics.json"),
                    """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", cancellationToken);
                await File.WriteAllTextAsync(
                    Path.Combine(staging, "mod.ts"), $"export const version = '{version}';", cancellationToken);
                return new PluginInstallationManager.ProcessResult(0, string.Empty, string.Empty);
            }

            if (arguments[0] == "rev-parse")
                return new PluginInstallationManager.ProcessResult(0, commit, string.Empty);
            return new PluginInstallationManager.ProcessResult(1, string.Empty, "unexpected command");
        }

        var installer = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath,
            runProcess: (_, _, _, arguments, cancellationToken) =>
                WriteModuleCloneAsync(arguments, "v1", "commit-1", cancellationToken));
        await installer.InstallAsync(
            "https://example.invalid/native.git", null, TestContext.Current.CancellationToken);

        var fetchedV2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseV2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowManager = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath,
            runProcess: async (_, _, _, arguments, cancellationToken) =>
            {
                if (arguments[0] == "clone")
                {
                    var staging = arguments[^1];
                    Directory.CreateDirectory(staging);
                    await File.WriteAllTextAsync(
                        Path.Combine(staging, "maieutics.json"),
                        """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", cancellationToken);
                    await File.WriteAllTextAsync(
                        Path.Combine(staging, "mod.ts"), "export const version = 'v2';", cancellationToken);
                    fetchedV2.SetResult();
                    await releaseV2.Task.WaitAsync(cancellationToken);
                    return new PluginInstallationManager.ProcessResult(0, string.Empty, string.Empty);
                }

                if (arguments[0] == "rev-parse")
                    return new PluginInstallationManager.ProcessResult(0, "commit-2", string.Empty);
                return new PluginInstallationManager.ProcessResult(1, string.Empty, "unexpected command");
            });
        var fastManager = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath,
            runProcess: (_, _, _, arguments, cancellationToken) =>
                WriteModuleCloneAsync(arguments, "v3", "commit-3", cancellationToken));

        var slowUpdate = slowManager.UpdateAsync("native", TestContext.Current.CancellationToken);
        await fetchedV2.Task.WaitAsync(TestContext.Current.CancellationToken);
        var fastResult = Assert.Single(
            await fastManager.UpdateAsync("native", TestContext.Current.CancellationToken));
        Assert.True(fastResult.Changed);
        releaseV2.SetResult();
        await Assert.ThrowsAsync<PluginInstallException>(async () => await slowUpdate);

        var installedRoot = Path.Combine(pluginsRoot, "installed", "native");
        Assert.Contains("version = 'v3'", await File.ReadAllTextAsync(
            Path.Combine(installedRoot, "mod.ts"), TestContext.Current.CancellationToken));
        Assert.Equal("commit-3", installer.LoadLockFile().Plugins["native"].ResolvedCommit);
    }

    [Fact(Timeout = 60_000)]
    public async Task McpVariableInterpolationFingerprintMatchesDiscovery()
    {
        using var area = TempArea.Create("compat-mcp-variables");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var source = Path.Combine(area.Path, "demo");
        Directory.CreateDirectory(Path.Combine(source, ".claude-plugin"));
        await File.WriteAllTextAsync(
            Path.Combine(source, ".claude-plugin", "plugin.json"),
            """
            {
              "name":"demo",
              "mcpServers":{"demo":{"command":"echo","args":["${var.pluginsDir}"]}}
            }
            """, TestContext.Current.CancellationToken);
        var paths = new ApplicationPaths(
            Path.Combine(area.Path, "data"),
            Path.Combine(area.Path, "cache"),
            null,
            Path.Combine(area.Path, "temp"));
        var variables = PluginManifestVariables.CreateTable(pluginsRoot, paths);
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"),
            manifestVariables: variables);

        var installed = await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "demo");
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            installedRoot, variables, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        Assert.Single(descriptor.McpServers);
        Assert.Equal(PluginDeclarationFingerprint.Compute(descriptor), installed.Fingerprint);
    }

    [Fact(Timeout = 60_000)]
    public async Task RemoveRejectsUnusableApprovalStore()
    {
        using var area = TempArea.Create("compat-remove-approvals");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        var source = Path.Combine(area.Path, "alpha");
        await WriteNativePluginAsync(source, "export const alpha = 1;", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"), approvalsPath);
        await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(approvalsPath, "{ broken", TestContext.Current.CancellationToken);

        Assert.Throws<PluginInstallException>(() =>
            manager.Remove("alpha", TestContext.Current.CancellationToken));

        Assert.Contains("alpha", manager.LoadLockFile().Plugins.Keys);
        Assert.True(Directory.Exists(Path.Combine(pluginsRoot, "installed", "alpha")));
        Assert.Equal("{ broken", await File.ReadAllTextAsync(approvalsPath, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 60_000)]
    public async Task PermanentLockErrorFailsWithoutRetrying()
    {
        using var area = TempArea.Create("compat-lock-permanent");
        var fileAsParent = Path.Combine(area.Path, "not-a-directory");
        await File.WriteAllTextAsync(fileAsParent, "x", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(
            Path.Combine(area.Path, "plugins"),
            Path.Combine(fileAsParent, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<PluginInstallException>(() =>
            manager.InstallAsync("jsr:@a/b@1.0.0", null, timeout.Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task LockWaitHonorsCancellation()
    {
        using var area = TempArea.Create("compat-lock-cancel");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        Directory.CreateDirectory(pluginsRoot);
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        await using var held = new FileStream(
            lockPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var manager = new PluginInstallationManager(
            pluginsRoot, lockPath, Path.Combine(area.Path, "plugin-approvals.json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.InstallAsync("jsr:@a/b@1.0.0", null, timeout.Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task FailedInstallDoesNotRollbackAnotherInstall()
    {
        using var area = TempArea.Create("compat-rollback-other-install");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var lockPath = Path.Combine(area.Path, "plugins.lock.json");
        var approvalsPath = Path.Combine(area.Path, "plugin-approvals.json");
        var sourceB = Path.Combine(area.Path, "beta");
        var sourceA = Path.Combine(area.Path, "alpha");
        await WriteNativePluginAsync(sourceB, "export const beta = 1;", TestContext.Current.CancellationToken);
        await WriteNativePluginAsync(sourceA, "export const alpha = 1;", TestContext.Current.CancellationToken);
        var committed = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);
        await committed.InstallAsync(sourceB, null, TestContext.Current.CancellationToken);
        var blockedLockPath = Path.Combine(area.Path, "blocked-lock");
        Directory.CreateDirectory(blockedLockPath);
        var failing = new PluginInstallationManager(pluginsRoot, blockedLockPath, approvalsPath);

        await Assert.ThrowsAsync<PluginInstallException>(() =>
            failing.InstallAsync(sourceA, null, TestContext.Current.CancellationToken));

        var imports = JsonDocument.Parse(
                await File.ReadAllTextAsync(
                    Path.Combine(pluginsRoot, "deno.json"), TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.Equal("./installed/beta", imports.GetProperty("@maieutics/installed-beta").GetString());
        Assert.False(imports.TryGetProperty("@maieutics/installed-alpha", out _));
        Assert.Equal(["beta"], committed.LoadLockFile().Plugins.Keys.Order().ToArray());
        Assert.True(Directory.Exists(Path.Combine(pluginsRoot, "installed", "beta")));
        Assert.False(Directory.Exists(Path.Combine(pluginsRoot, "installed", "alpha")));
    }

    [Fact(Timeout = 60_000)]
    public async Task InstallFingerprintMatchesDiscoveredDescriptor()
    {
        using var area = TempArea.Create("compat-install-fingerprint");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var source = Path.Combine(area.Path, "native");
        await WriteNativePluginAsync(source, "export const version = 1;", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"));

        var installed = await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "native");
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            installedRoot, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        Assert.Equal(PluginDeclarationFingerprint.Compute(descriptor), installed.Fingerprint);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkerCodeOnlyUpdatePreservesDeclarationFingerprint()
    {
        using var area = TempArea.Create("compat-update-fingerprint");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var source = Path.Combine(area.Path, "native");
        await WriteNativePluginAsync(source, "export const version = 1;", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"));
        var installed = await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "native");
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            installedRoot, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var beforeDescriptor, out var beforeError), beforeError);
        var beforeFingerprint = PluginDeclarationFingerprint.Compute(beforeDescriptor!);
        Assert.Equal(beforeFingerprint, installed.Fingerprint);

        await File.WriteAllTextAsync(
            Path.Combine(source, "mod.ts"), "export const version = 2;", TestContext.Current.CancellationToken);
        var updated = Assert.Single(await manager.UpdateAsync("native", TestContext.Current.CancellationToken));

        Assert.True(updated.Changed);
        Assert.True(string.IsNullOrEmpty(updated.DeclarationDiff));
        Assert.Equal(beforeFingerprint, updated.Fingerprint);
        Assert.Contains("Declarations are unchanged", updated.Message, StringComparison.Ordinal);
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            installedRoot, null, new MaieuticsCompatibilityOptions(), allowStandalone: true,
            out _, out var afterDescriptor, out var afterError), afterError);
        Assert.Equal(
            beforeFingerprint,
            PluginDeclarationFingerprint.Compute(afterDescriptor!));
        Assert.Contains("version = 2", await File.ReadAllTextAsync(
            Path.Combine(installedRoot, "mod.ts"), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 60_000)]
    public async Task FailedRemovalLeavesRetryableStateAndReportsFailure()
    {
        using var area = TempArea.Create("compat-remove-failure");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var source = Path.Combine(area.Path, "alpha");
        await WriteNativePluginAsync(source, "export const alpha = 1;", TestContext.Current.CancellationToken);
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"));
        await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var denoPath = Path.Combine(pluginsRoot, "deno.json");
        var validDeno = await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "alpha");
        await File.WriteAllTextAsync(denoPath, "{ invalid", TestContext.Current.CancellationToken);

        Assert.Throws<PluginInstallException>(() =>
            manager.Remove("alpha", TestContext.Current.CancellationToken));

        Assert.Contains("alpha", manager.LoadLockFile().Plugins.Keys);
        Assert.True(Directory.Exists(installedRoot));
        Assert.Equal("{ invalid", await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken));

        await File.WriteAllTextAsync(denoPath, validDeno, TestContext.Current.CancellationToken);
        var removed = manager.Remove("alpha", TestContext.Current.CancellationToken);
        Assert.True(removed.Removed);
        Assert.Empty(manager.LoadLockFile().Plugins);
        Assert.False(Directory.Exists(installedRoot));
        var imports = JsonDocument.Parse(
                await File.ReadAllTextAsync(denoPath, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("imports");
        Assert.False(imports.TryGetProperty("@maieutics/installed-alpha", out _));
    }

    [Fact]
    public void CompatibilityConfigurationResolvesHostSources()
    {
        using var area = TempArea.Create("compat-config-resolution");
        var configPath = Path.Combine(area.Path, "maieutics.json");
        File.WriteAllText(configPath,
            """
            {
              "Maieutics": {
                "Compatibility": {
                  "MarkdownAssets": false,
                  "ExternalPluginAdapters": false,
                  "ClaudeWorkspace": { "ReadOnlyAssets": true }
                }
              }
            }
            """);

        var environment = ImmutableDictionary<string, string?>.Empty;
        var options = MaieuticsCompatibilityConfiguration.Resolve(
            ["install", "source", "--config", configPath],
            area.Path,
            area.Path,
            Path.Combine(area.Path, "missing-app-data"),
            environment);
        Assert.False(options.MarkdownAssets);
        Assert.False(options.ExternalPluginAdapters);
        Assert.True(options.ClaudeWorkspace.ReadOnlyAssets);

        var defaults = MaieuticsCompatibilityConfiguration.Resolve(
            ["install", "source"],
            Path.Combine(area.Path, "no-portable-config"),
            Path.Combine(area.Path, "no-portable-config"),
            Path.Combine(area.Path, "missing-app-data"),
            environment);
        Assert.True(defaults.MarkdownAssets);
        Assert.True(defaults.ExternalPluginAdapters);

        var commandLineOverride = MaieuticsCompatibilityConfiguration.Resolve(
            ["--config", configPath, "--Maieutics:Compatibility:MarkdownAssets=true"],
            area.Path,
            area.Path,
            Path.Combine(area.Path, "missing-app-data"),
            environment);
        Assert.True(commandLineOverride.MarkdownAssets);

        var environmentOverride = MaieuticsCompatibilityConfiguration.Resolve(
            ["--config", configPath],
            area.Path,
            area.Path,
            Path.Combine(area.Path, "missing-app-data"),
            new Dictionary<string, string?>
            {
                ["Maieutics__Compatibility__MarkdownAssets"] = "true"
            });
        Assert.True(environmentOverride.MarkdownAssets);

        var commandLineOverEnvironment = MaieuticsCompatibilityConfiguration.Resolve(
            ["--config", configPath, "--Maieutics:Compatibility:MarkdownAssets=false"],
            area.Path,
            area.Path,
            Path.Combine(area.Path, "missing-app-data"),
            new Dictionary<string, string?>
            {
                ["Maieutics__Compatibility__MarkdownAssets"] = "true"
            });
        Assert.False(commandLineOverEnvironment.MarkdownAssets);

        var environmentSelectedFile = MaieuticsCompatibilityConfiguration.Resolve(
            ["update"],
            Path.Combine(area.Path, "no-portable-config"),
            Path.Combine(area.Path, "no-portable-config"),
            Path.Combine(area.Path, "missing-app-data"),
            new Dictionary<string, string?> { ["MAIEUTICS_CONFIG"] = configPath });
        Assert.False(environmentSelectedFile.MarkdownAssets);
    }

    [Fact]
    public void PluginCliInvocationSeparatesConfigurationOptions()
    {
        var update = PluginCliInvocation.Parse(["update", "--config", "/tmp/maieutics.json"]);
        Assert.Equal("update", update.Command);
        Assert.Empty(update.Positionals);
        Assert.Equal(["--config", "/tmp/maieutics.json"], update.ConfigurationArguments);

        var install = PluginCliInvocation.Parse(
            ["install", "--config=/tmp/maieutics.json", "source", "--ref", "main"]);
        Assert.Equal("install", install.Command);
        Assert.Equal("source", Assert.Single(install.Positionals));
        Assert.Equal("main", install.Reference);
        Assert.Equal(["--config=/tmp/maieutics.json"], install.ConfigurationArguments);

        var overrideInvocation = PluginCliInvocation.Parse(
            ["update", "plugin-id", "--Maieutics:Compatibility:MarkdownAssets=true"]);
        Assert.Equal("plugin-id", Assert.Single(overrideInvocation.Positionals));
        Assert.Equal(
            ["--Maieutics:Compatibility:MarkdownAssets=true"],
            overrideInvocation.ConfigurationArguments);
    }

    [Fact(Timeout = 60_000)]
    public async Task ImplicitNativeSkillRootsRequireMarkdownCompatibility()
    {
        using var area = TempArea.Create("native-skills");
        var source = Path.Combine(area.Path, "native");
        await WriteNativePluginAsync(source, "export const version = 1;", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(source, "skills"));
        Directory.CreateDirectory(Path.Combine(source, ".claude", "skills"));

        Assert.True(CompatibilityPluginAdapters.TryLoad(
            source, null, new MaieuticsCompatibilityOptions { MarkdownAssets = false }, allowStandalone: true,
            out _, out var disabled, out var error), error);
        Assert.NotNull(disabled);
        Assert.DoesNotContain(disabled.Extensions, static entry => entry.Kind == "Skills");
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            source, null, new MaieuticsCompatibilityOptions { MarkdownAssets = true }, allowStandalone: true,
            out _, out var enabled, out error), error);
        Assert.NotNull(enabled);
        Assert.Contains(enabled.Extensions, static entry => entry.Kind == "Skills");
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(disabled), PluginDeclarationFingerprint.Compute(enabled));
    }

    [Fact(Timeout = 60_000)]
    public async Task NonDefaultCompatibilityOptionsKeepMarkdownEditsOutOfFingerprint()
    {
        using var area = TempArea.Create("compat-markdown-disabled");
        var pluginsRoot = Path.Combine(area.Path, "plugins");
        var source = Path.Combine(area.Path, "native");
        await WriteNativePluginAsync(source, "export const version = 1;", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(source, "commands"));
        await File.WriteAllTextAsync(
            Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nFirst command.", TestContext.Current.CancellationToken);
        var compatibilityOptions = new MaieuticsCompatibilityOptions { MarkdownAssets = false };
        var manager = new PluginInstallationManager(
            pluginsRoot, Path.Combine(area.Path, "plugins.lock.json"),
            Path.Combine(area.Path, "plugin-approvals.json"),
            compatibilityOptions: compatibilityOptions);

        var installed = await manager.InstallAsync(source, null, TestContext.Current.CancellationToken);
        var installedRoot = Path.Combine(pluginsRoot, "installed", "native");
        Assert.True(CompatibilityPluginAdapters.TryLoad(
            installedRoot, null, compatibilityOptions, allowStandalone: true,
            out _, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        Assert.DoesNotContain(descriptor.Extensions, static entry => entry.Kind == "PromptTemplate");
        var beforeFingerprint = PluginDeclarationFingerprint.Compute(descriptor);
        Assert.Equal(beforeFingerprint, installed.Fingerprint);

        await File.WriteAllTextAsync(
            Path.Combine(source, "commands", "one.md"),
            "---\ndescription: One\n---\nChanged command.", TestContext.Current.CancellationToken);
        var updated = Assert.Single(await manager.UpdateAsync("native", TestContext.Current.CancellationToken));

        Assert.True(updated.Changed);
        Assert.True(string.IsNullOrEmpty(updated.DeclarationDiff));
        Assert.Equal(beforeFingerprint, updated.Fingerprint);
        Assert.Contains("Declarations are unchanged", updated.Message, StringComparison.Ordinal);
        Assert.Contains("Changed command.", await File.ReadAllTextAsync(
            Path.Combine(installedRoot, "commands", "one.md"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PluginCliInvocationValidatesSubcommandArguments()
    {
        Assert.Null(PluginCliInvocation.Parse(["install", "source"]).Validate());
        Assert.Null(PluginCliInvocation.Parse(["install", "source", "--ref", "main"]).Validate());
        Assert.Null(PluginCliInvocation.Parse(["install", "--ref=main", "source"]).Validate());
        Assert.Null(PluginCliInvocation.Parse(["update"]).Validate());
        Assert.Null(PluginCliInvocation.Parse(["update", "plugin-id"]).Validate());
        Assert.Null(PluginCliInvocation.Parse(["remove", "plugin-id"]).Validate());

        Assert.NotNull(PluginCliInvocation.Parse(["install"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["install", "alpha", "beta"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["install", "alpha", "--ref", "a", "--ref", "b"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["update", "--ref", "alpha"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["update", "--ref=alpha"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["update", "alpha", "beta"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["remove", "alpha", "--ref", "main"]).Validate());
        Assert.NotNull(PluginCliInvocation.Parse(["remove"]).Validate());
        Assert.Throws<PluginInstallException>(() =>
            PluginCliInvocation.Parse(["update", "--profile", "--ref=alpha"]));
        Assert.Throws<PluginInstallException>(() =>
            PluginCliInvocation.Parse(["update", "--profile", "-h"]));
        Assert.Throws<PluginInstallException>(() =>
            PluginCliInvocation.Parse(["install", "alpha", "--ref", "--ref=main"]));
        Assert.Throws<PluginInstallException>(() =>
            PluginCliInvocation.Parse(["install", "alpha", "--ref", "-h"]));
        Assert.Throws<PluginInstallException>(() =>
            PluginCliInvocation.Parse(["install", "alpha", "--Maieutics:Compatibility:MarkdownAssets", "--ref=main"]));
    }

    private static async Task WriteNativePluginAsync(
        string directory,
        string module,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "maieutics.json"),
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "mod.ts"), module, cancellationToken);
    }

    private sealed class NoopDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeHostedTool(string name) : AITool
    {
        public override string Name => name;
    }

    private sealed class NoopSink : IAgentSubagentEventSink
    {
        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId, AgentRunId? ownerRunId, AgentSessionId childSessionId,
            AgentEvent agentEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class FixedTestProfileProvider(AgentRunProfile profile) : IAgentRunProfileProvider
    {
        public Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAgentRunProfileLease>(new Lease(profile));

        private sealed class Lease(AgentRunProfile profile) : IAgentRunProfileLease
        {
            public AgentRunProfile Profile => profile;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(ChatResponseUpdate update)
    {
        await Task.Yield();
        yield return update;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private static ChatResponseUpdate ToolCallUpdate(string callId, string name) =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId, name, new Dictionary<string, object?>())]);

    private sealed class UnsandboxedPolicy : IProcessSandboxPolicy
    {
        public ProcessLaunchPlan Plan(
            EffectivePolicy policy,
            string executable,
            IReadOnlyList<string> arguments,
            bool outsideSandbox = false,
            string? workingDirectory = null,
            bool hasTerminal = false,
            AgentSessionId? sessionId = null) =>
            ProcessLaunchPlan.Launch([executable, .. arguments], new Dictionary<string, string?>(), false, null);

        public ProcessSandboxStatus GetStatus(AgentSessionId? sessionId = null, string? workspaceRoot = null) =>
            new("Prefer", false, null, "none");
    }

    private sealed class StaticContributor(IReadOnlyList<PromptSegmentCandidate> candidates) : IPromptContributor
    {
        public string Id => "test";
        public string Source => "test";
        public PromptSourceKind SourceKind => PromptSourceKind.Plugin;
        public PromptPhase Phase => PromptPhase.Workspace;
        public int Priority => 0;

        public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
            PromptComposeContext context,
            PromptContributorConfig? config,
            CancellationToken cancellationToken) =>
            Task.FromResult(candidates);
    }
}
