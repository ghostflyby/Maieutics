using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Plugins;
using Maieutics.Prompts;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class BuiltInPromptPluginTests
{
    [Fact(Timeout = 120_000)]
    public async Task ColdStartCollectsAgentsMdAndOutputTargetWithoutAttribution()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), "root rules\n", deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);
        var orchestrator = new PromptOrchestrator([new PluginPromptContributor(new PluginSystemPromptSource(host.Manager))]);
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(),
                AgentRunKind.Root,
                [],
                AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling,
                AgentOutputTarget.Human(images: true),
                null),
            temp.Path);

        var result = await orchestrator.ComposeAsync(context, null, 65_536, deadline.Token);

        Assert.Contains(result.Sections, static section =>
            section.Contains("root rules", StringComparison.Ordinal) &&
            section.Contains("workspace root", StringComparison.Ordinal));
        Assert.Contains(AgentOutputTarget.Human(true).Instructions, result.Sections);
        Assert.Equal(
            [PromptPhase.Capabilities, PromptPhase.Workspace],
            result.Report.Entries.Select(static entry => entry.Phase));
        Assert.DoesNotContain(result.Sections,
            static section => section.StartsWith("SystemPrompt", StringComparison.Ordinal));
        Assert.All(result.Report.Entries,
            static entry => Assert.Equal(PromptSourceKind.BuiltInPlugin, entry.SourceKind));
        var toolRegistrations = await WaitForRegistrationsAsync(
            host.Manager, "builtin:agents-md", ReplExtensionPointName.Tool, deadline.Token);
        Assert.Single(toolRegistrations);

        var parentCapabilities = AgentModelCapabilities.StreamingText |
                                 AgentModelCapabilities.FunctionCalling |
                                 AgentModelCapabilities.ImageInput;
        var child = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(), AgentRunKind.Child, [], AgentModelCapabilities.StreamingText,
                AgentOutputTarget.ParentModel(parentCapabilities), "child task"),
            temp.Path);
        var childResult = await orchestrator.ComposeAsync(child, null, 65_536, deadline.Token);
        Assert.Contains(AgentOutputTarget.ParentModel(parentCapabilities).Instructions,
            childResult.Sections);

        var detached = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(), AgentRunKind.Detached, [], AgentModelCapabilities.StreamingText,
                AgentOutputTarget.Unattended, "detached task"),
            temp.Path);
        var detachedResult = await orchestrator.ComposeAsync(detached, null, 65_536, deadline.Token);
        Assert.Contains(AgentOutputTarget.Unattended.Instructions, detachedResult.Sections);
    }

    [Fact(Timeout = 120_000)]
    public async Task RealHostExposesTheStaticCompanionExtensions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);

        var compaction = await host.Manager.GetCompactionPromptsAsync(
            new CompactionPromptContext(null, "auto", 2, 1, 1, 512), null, deadline.Token);
        Assert.Contains(compaction, static entry => entry.Source == "builtin:compaction");
        Assert.Contains(host.Manager.SnapshotSubagentProfiles(), static profile =>
            profile.PluginId == "builtin:subagent-profiles" && profile.Declaration.Name == "researcher");
    }

    [Fact(Timeout = 120_000)]
    public async Task AgentsMdPromptOptionsSelectFilesAndClampCharacterBudgets()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), "ignored\n", deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "TASKS.md"), new string('x', 100), deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(AgentSessionId.Create(), AgentRunKind.Root, [],
                AgentModelCapabilities.StreamingText, null, null),
            temp.Path);

        var entries = await host.Manager.GetSystemPromptsAsync(
            context,
            JsonSerializer.SerializeToElement(new
            {
                filenames = new[] { "TASKS.md" },
                maxFileCharacters = 200,
                maxTotalCharacters = 200
            }),
            deadline.Token);

        var agentsMd = Assert.Single(entries,
            static entry => entry.Source == "builtin:agents-md" && entry.Phase == PromptPhase.Workspace);
        Assert.Contains("Workspace instructions from TASKS.md (workspace root)", agentsMd.Content);
        Assert.Equal(200, agentsMd.Content.Length);
        Assert.EndsWith("…", agentsMd.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored", agentsMd.Content);
    }

    [Fact(Timeout = 120_000)]
    public async Task AgentsMdSectionsRespectTheKernelCeilingInsteadOfBeingRejected()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), new string('a', 20_000),
            deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);

        var entries = await PromptEntriesAsync(host.Manager, temp.Path, deadline.Token);

        var agentsMd = Assert.Single(entries, static entry => entry.Source == "builtin:agents-md");
        Assert.Equal(16_384, agentsMd.Content.Length);
        Assert.EndsWith("…", agentsMd.Content, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120_000)]
    public async Task ReenablingABuiltInPluginRestoresItsPromptProvider()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), "root rules\n", deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(AgentSessionId.Create(), AgentRunKind.Root, [],
                AgentModelCapabilities.StreamingText, null, null),
            temp.Path);

        var initial = await host.Manager.GetSystemPromptsAsync(context, (JsonElement?)null, deadline.Token);
        Assert.Contains(initial, static entry => entry.Source == "builtin:agents-md");

        Assert.True(host.Manager.IsBuiltInPluginAvailable("builtin:agents-md"));
        await File.WriteAllTextAsync(
            host.ConfigurationFile,
            """{"Maieutics":{"Prompts":{"Contributors":{"builtin:agents-md":{"Enabled":false}}}}}""",
            deadline.Token);
        await host.Reloader.ReloadNowAsync(deadline.Token);
        Assert.False(host.Manager.IsBuiltInPluginAvailable("builtin:agents-md"));
        var disabled = await host.Manager.GetSystemPromptsAsync(context, (JsonElement?)null, deadline.Token);
        Assert.DoesNotContain(disabled, static entry => entry.Source == "builtin:agents-md");

        await File.WriteAllTextAsync(
            host.ConfigurationFile,
            """{"Maieutics":{}}""",
            deadline.Token);
        await host.Reloader.ReloadNowAsync(deadline.Token);
        Assert.True(host.Manager.IsBuiltInPluginAvailable("builtin:agents-md"));
        var reenabled = await host.Manager.GetSystemPromptsAsync(context, (JsonElement?)null, deadline.Token);
        Assert.Contains(reenabled, static entry => entry.Source == "builtin:agents-md");
    }

    [Fact(Timeout = 120_000)]
    public async Task ReadInstructionsToolWalksAncestorsAndReportsMissingTargets()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), "root rules\n", deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "src", "AGENTS.md"), "source rules\n", deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);
        await WaitForRegistrationsAsync(host.Manager, "builtin:agents-md", ReplExtensionPointName.Tool,
            deadline.Token);

        var sessionId = AgentSessionId.Create();
        host.Workspaces.BindWorkspaceRoot(sessionId, workspace.RootPath);
        var session = sessionId.ToString();
        var result = await InvokeToolAsync(host.Manager,
            new { uri = "workspace://local/src" }, session, "call-1", deadline.Token);
        Assert.Equal("ok", result.GetProperty("outcome").GetString());
        var value = result.GetProperty("value");
        Assert.Equal("workspace://local/src", value.GetProperty("uri").GetString());
        Assert.False(value.GetProperty("truncated").GetBoolean());
        var files = value.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(2, files.Length);
        Assert.Equal("workspace://local/AGENTS.md", files[0].GetProperty("uri").GetString());
        Assert.Contains("root rules", files[0].GetProperty("text").GetString());
        Assert.Equal("workspace://local/src/AGENTS.md", files[1].GetProperty("uri").GetString());
        Assert.Contains("source rules", files[1].GetProperty("text").GetString());

        var missing = await InvokeToolAsync(host.Manager,
            new { uri = "workspace://local/missing" }, session, "call-2", deadline.Token);
        Assert.Equal("error", missing.GetProperty("outcome").GetString());
        Assert.Equal("instructions_path_not_found", missing.GetProperty("code").GetString());

        var root = await InvokeToolAsync(host.Manager, new { }, session, "call-3", deadline.Token);
        Assert.Equal("ok", root.GetProperty("outcome").GetString());
        Assert.Equal("workspace://local/", root.GetProperty("value").GetProperty("uri").GetString());
        Assert.Equal("workspace://local/AGENTS.md",
            Assert.Single(root.GetProperty("value").GetProperty("files").EnumerateArray())
                .GetProperty("uri").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task AgentsMdReadsHealthyMountedProjectsAndSkipsWithheldLinks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        var dataRoot = Path.Combine(temp.ParentPath, "shared-data");
        var project = Directory.CreateDirectory(Path.Combine(temp.ParentPath, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "AGENTS.md"), "linked rules\n", deadline.Token);
        await using (var healthy = await BuiltInHost.StartAsync(
                         Workspace.Create(temp.Path, temp.Path), deadline.Token, dataRoot))
        {
            _ = healthy.Workspace.OpenLink(project, "linked");
            var entries = await PromptEntriesAsync(healthy.Manager, temp.Path, deadline.Token);
            Assert.Contains(entries, static entry =>
                entry.Content.Contains("linked rules", StringComparison.Ordinal) &&
                entry.Content.Contains("project linked", StringComparison.Ordinal));
        }

        var replacement = Directory.CreateDirectory(Path.Combine(temp.ParentPath, "replacement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(replacement, "AGENTS.md"), "foreign rules\n", deadline.Token);
        await TempArea.DeleteAsync(project, deadline.Token);
        Directory.Move(replacement, project);
        await using (var withheld = await BuiltInHost.StartAsync(
                         Workspace.Create(temp.Path, temp.Path), deadline.Token, dataRoot))
        {
            var withheldLinks = withheld.Workspace.Capture().Links ??
                                throw new InvalidOperationException("missing links");
            Assert.Equal(WorkspaceLinkState.IdentityChanged, withheldLinks.HealthByName["linked"].State);
            var linkPath = Path.Combine(temp.Path, WorkspaceHome.ProjectsDirectoryName, "linked");
            ManagedWorkspaceLink.Delete(linkPath);
            ManagedWorkspaceLink.Create(linkPath, project);
            var withheldEntries = await PromptEntriesAsync(withheld.Manager, temp.Path, deadline.Token);
            Assert.DoesNotContain(withheldEntries, static entry =>
                entry.Content.Contains("foreign rules", StringComparison.Ordinal) ||
                entry.Content.Contains("linked rules", StringComparison.Ordinal));
        }

        await TempArea.DeleteAsync(project, deadline.Token);
        await using var missing = await BuiltInHost.StartAsync(
            Workspace.Create(temp.Path, temp.Path), deadline.Token, dataRoot);
        var missingLinks = missing.Workspace.Capture().Links ??
                           throw new InvalidOperationException("missing links");
        Assert.Equal(WorkspaceLinkState.TargetMissing, missingLinks.HealthByName["linked"].State);
        Assert.Empty(await PromptEntriesAsync(missing.Manager, temp.Path, deadline.Token));
    }

    [Fact(Timeout = 120_000)]
    public async Task AgentsMdFailsClosedWhenAProjectIdentityChangesAfterTheSnapshot()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        var project = Directory.CreateDirectory(Path.Combine(temp.ParentPath, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "AGENTS.md"), "linked rules\n", deadline.Token);
        await using var host = await BuiltInHost.StartAsync(Workspace.Create(temp.Path, temp.Path), deadline.Token);
        _ = host.Workspace.OpenLink(project, "linked");

        var replacement = Directory.CreateDirectory(Path.Combine(temp.ParentPath, "replacement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(replacement, "AGENTS.md"), "foreign rules\n", deadline.Token);
        await TempArea.DeleteAsync(project, deadline.Token);
        Directory.Move(replacement, project);

        var entries = await PromptEntriesAsync(host.Manager, temp.Path, deadline.Token);
        Assert.DoesNotContain(entries, static entry =>
            entry.Content.Contains("foreign rules", StringComparison.Ordinal) ||
            entry.Content.Contains("linked rules", StringComparison.Ordinal));
    }

    [Fact(Timeout = 120_000)]
    public async Task ReadInstructionsToolBoundsTheAncestorChain()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        using var temp = TemporaryWorkspace.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "src")).FullName;
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "AGENTS.md"), new string('a', 20_000),
            deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(source, "AGENTS.md"), "second file", deadline.Token);
        var workspace = Workspace.Create(temp.Path, temp.Path);
        await using var host = await BuiltInHost.StartAsync(workspace, deadline.Token);
        await WaitForRegistrationsAsync(host.Manager, "builtin:agents-md", ReplExtensionPointName.Tool,
            deadline.Token);

        var sessionId = AgentSessionId.Create();
        host.Workspaces.BindWorkspaceRoot(sessionId, workspace.RootPath);
        var result = await InvokeToolAsync(host.Manager,
            new { uri = "workspace://local/src" }, sessionId.ToString(), "call-bounded",
            deadline.Token);
        Assert.Equal("ok", result.GetProperty("outcome").GetString());
        var value = result.GetProperty("value");
        Assert.True(value.GetProperty("truncated").GetBoolean());
        var file = Assert.Single(value.GetProperty("files").EnumerateArray());
        var text = file.GetProperty("text").GetString();
        Assert.Equal(16_384, text?.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<Plugins.Contributions.SystemPromptContribution>>
        PromptEntriesAsync(PluginHostManager manager, string workspaceRoot, CancellationToken cancellationToken)
    {
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(AgentSessionId.Create(), AgentRunKind.Root, [],
                AgentModelCapabilities.StreamingText, null, null),
            workspaceRoot);
        return await manager.GetSystemPromptsAsync(context, (JsonElement?)null, cancellationToken);
    }

    private static async Task<JsonElement> InvokeToolAsync(
        PluginHostManager manager,
        object arguments,
        string sessionId,
        string callId,
        CancellationToken cancellationToken)
    {
        var request = JsonSerializer.SerializeToElement(
            new PluginToolRequest("call", callId, sessionId, JsonSerializer.SerializeToElement(arguments)),
            PluginToolJsonContext.Default.PluginToolRequest);
        var outcome = await manager.InvokeExtensionPointAsync(
            "builtin:agents-md", "main", ReplExtensionPointName.Tool, request, cancellationToken,
            TimeSpan.FromSeconds(30));
        Assert.False(outcome.IsError, outcome.Message);
        return outcome.Value ?? throw new InvalidOperationException("Missing tool outcome.");
    }

    private static async Task<PluginRegistration[]> WaitForRegistrationsAsync(
        PluginHostManager manager,
        string pluginId,
        string extensionPoint,
        CancellationToken cancellationToken)
    {
        var existing = manager.GetRegistrations(extensionPoint)
            .Where(registration => registration.PluginId == pluginId).ToArray();
        if (existing.Length > 0) return existing;

        await foreach (var registrations in manager.RegistryChanges.Reader.ReadAllAsync(cancellationToken))
        {
            var matches = registrations
                .Where(registration =>
                    registration.PluginId == pluginId && registration.ExtensionPoint == extensionPoint)
                .ToArray();
            if (matches.Length > 0) return matches;
        }

        return [];
    }

    private sealed class BuiltInHost : IAsyncDisposable
    {
        private readonly IAsyncDisposable _application;
        private readonly TempArea _area;

        private BuiltInHost(
            IAsyncDisposable application,
            TempArea area,
            PluginHostManager manager,
            string configurationFile,
            MaieuticsConfigurationReloader reloader,
            SessionWorkspaceRouter workspaces,
            Workspace workspace)
        {
            _application = application;
            _area = area;
            Manager = manager;
            ConfigurationFile = configurationFile;
            Reloader = reloader;
            Workspaces = workspaces;
            Workspace = workspace;
        }

        internal PluginHostManager Manager { get; }

        internal string ConfigurationFile { get; }

        internal MaieuticsConfigurationReloader Reloader { get; }

        internal SessionWorkspaceRouter Workspaces { get; }

        internal Workspace Workspace { get; }

        internal static async Task<BuiltInHost> StartAsync(
            Workspace workspace,
            CancellationToken cancellationToken,
            string? dataRoot = null)
        {
            var area = TempArea.Create("builtin-prompt-host");
            IAsyncDisposable? application = null;
            try
            {
                var configurationFile = Path.Combine(area.Path, "maieutics.json");
                await File.WriteAllTextAsync(
                    configurationFile, """{"Maieutics":{}}""", cancellationToken);
                var host = MaieuticsHost.CreateApplication(
                    [
                        "--config", configurationFile,
                        "--Maieutics:DataRoot", dataRoot ?? Path.Combine(area.Path, "data")
                    ]);
                application = host;
                await host.StartAsync(cancellationToken);
                var workspaces = host.Services.GetRequiredService<SessionWorkspaceRouter>();
                var registered = workspaces.Registry.OpenOrCreateAtPath(workspace.RootPath);
                var manager = host.Services.GetRequiredService<PluginHostManager>();
                var reloader = host.Services.GetRequiredService<MaieuticsConfigurationReloader>();
                await manager.WaitUntilReadyAsync(cancellationToken);
                return new BuiltInHost(host, area, manager, configurationFile, reloader, workspaces, registered);
            }
            catch
            {
                if (application is not null) await application.DisposeAsync();
                await area.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _application.DisposeAsync();
            await _area.DisposeAsync();
        }
    }
}
