using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Plugins;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class MultiWorkspaceTests
{
    [Fact(Timeout = 60_000)]
    public async Task ManagedAndManualWorkspacesPersistAcrossRestartAndRejectUnsafePaths()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-registry");
        var dataRoot = Path.Combine(area.Path, "data");
        var manualPath = Directory.CreateDirectory(Path.Combine(area.Path, "manual-home")).FullName;
        var nestedPath = Directory.CreateDirectory(Path.Combine(manualPath, "child")).FullName;
        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: Path.Combine(area.Path, "cache"),
            RuntimeRoot: Path.Combine(area.Path, "runtime"),
            TempRoot: Path.Combine(area.Path, "temp"));
        var skillsOptions = new SkillsOptions { Enabled = false };

        string editorA;
        string editorB;
        string namedRoot;
        string manualRoot;

        await using (var registry = new WorkspaceRegistry(
                         paths, skillsOptions, TimeProvider.System, NullLogger<SkillCatalog>.Instance))
        {
            var firstEditor = registry.GetOrCreateForEditor("folder:/repos/alpha", "Alpha");
            var firstEditorAgain = registry.GetOrCreateForEditor("folder:/repos/alpha", "Alpha");
            var secondEditor = registry.GetOrCreateForEditor("folder:/repos/beta", "Beta");
            Assert.Equal(firstEditor.RootPath, firstEditorAgain.RootPath);
            Assert.NotEqual(firstEditor.RootPath, secondEditor.RootPath);
            Assert.True(registry.IsManagedPath(firstEditor.RootPath));
            Assert.True(registry.IsManagedPath(secondEditor.RootPath));
            Assert.True(Directory.Exists(Path.Combine(firstEditor.RootPath, "projects")));
            Assert.True(Directory.Exists(Path.Combine(firstEditor.RootPath, "scratch")));
            Assert.True(File.Exists(Path.Combine(firstEditor.RootPath, ".maieutics", WorkspaceRegistry.MetadataFileName)));

            var named = registry.CreateManaged(name: "research", label: "Research");
            Assert.Equal(Path.Combine(registry.ManagedRoot, "research"), named.RootPath);

            var manual = registry.OpenOrCreateAtPath(manualPath, label: "Custom Manual");
            Assert.Equal(Path.GetFullPath(manualPath), manual.RootPath);
            Assert.False(registry.IsManagedPath(manual.RootPath));
            Assert.True(Directory.Exists(Path.Combine(manual.RootPath, "projects")));
            Assert.True(File.Exists(Path.Combine(registry.ManagedRoot, WorkspaceRegistry.LocationsFileName)));

            Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath("relative/path"));
            Assert.ThrowsAny<ArgumentException>(() =>
                registry.OpenOrCreateAtPath(Path.GetPathRoot(manualPath) ?? "/"));
            Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(registry.ManagedRoot));
            Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(nestedPath));

            if (!OperatingSystem.IsWindows())
            {
                var linkPath = Path.Combine(area.Path, "manual-symlink");
                Directory.CreateSymbolicLink(linkPath, manualPath);
                Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(linkPath));
            }

            editorA = firstEditor.RootPath;
            editorB = secondEditor.RootPath;
            namedRoot = named.RootPath;
            manualRoot = manual.RootPath;
        }

        await using var reloaded = new WorkspaceRegistry(
            paths, skillsOptions, TimeProvider.System, NullLogger<SkillCatalog>.Instance);
        var listed = reloaded.ListWorkspaces();
        var roots = listed.Select(static item => item.Info.RootPath).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(editorA, roots);
        Assert.Contains(editorB, roots);
        Assert.Contains(namedRoot, roots);
        Assert.Contains(manualRoot, roots);
        var reloadedManual = Assert.Single(listed, item => item.Info.RootPath == manualRoot).Info;
        Assert.False(reloadedManual.Managed);
        Assert.Equal("Custom Manual", reloadedManual.Label);
        Assert.Equal(editorA, reloaded.GetOrCreateForEditor("folder:/repos/alpha", "Alpha").RootPath);
        Assert.NotNull(reloaded.TryGetByPath(manualRoot));
        Assert.False(token.IsCancellationRequested);
    }

    [Fact(Timeout = 90_000)]
    public async Task SessionsInDifferentWorkspacesIsolateFilesProjectsPermissionsSkillsMemoryAndPlugins()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        await using var area = TempArea.Create("multi-workspace-isolation");
        var dataRoot = Path.Combine(area.Path, "data");
        var manualDir = Directory.CreateDirectory(Path.Combine(area.Path, "manual-ws")).FullName;
        var projectA = Directory.CreateDirectory(Path.Combine(area.Path, "proj-a")).FullName;
        var projectB = Directory.CreateDirectory(Path.Combine(area.Path, "proj-b")).FullName;
        await File.WriteAllTextAsync(Path.Combine(projectA, "readme.txt"), "project A content\n", token);
        await File.WriteAllTextAsync(Path.Combine(projectB, "readme.txt"), "project B content\n", token);

        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);
        var discoveryPath = Path.Combine(area.Path, "discovery.json");

        await using var host = MaieuticsHost.CreateApplication([
            "--config", configPath,
            "--frontend-discovery", discoveryPath,
            "--Maieutics:DataRoot", dataRoot
        ]);
        await host.StartAsync(token);

        var discovery = await FrontendDiscoveryFile.ReadAsync(discoveryPath, TimeSpan.FromSeconds(20), token);
        var baseUrl = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL.");
        var bearer = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token.");
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", token);
        Assert.Equal(1, capabilities.GetProperty("workspaces").GetProperty("version").GetInt32());
        var managedRoot = capabilities.GetProperty("workspacesRoot").GetString();
        Assert.Equal(Path.Combine(Path.GetFullPath(dataRoot), "workspaces"), managedRoot);

        // Two unbound sessions each allocate a distinct new managed workspace (never sharing a default).
        var unbound1 = await CreateSessionAsync(client, new { }, token);
        var unbound2 = await CreateSessionAsync(client, new { }, token);
        Assert.NotEqual(unbound1.WorkspaceRoot, unbound2.WorkspaceRoot);
        Assert.StartsWith(managedRoot ?? string.Empty, unbound1.WorkspaceRoot, StringComparison.Ordinal);
        Assert.StartsWith(managedRoot ?? string.Empty, unbound2.WorkspaceRoot, StringComparison.Ordinal);

        // Create one managed named workspace (A) and one manually located workspace (B).
        using var createAResponse = await client.PostAsJsonAsync(
            "/v1/workspaces", new { name = "workspace-a", label = "Workspace A" }, token);
        Assert.Equal(HttpStatusCode.OK, createAResponse.StatusCode);
        var wsA = await createAResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var rootA = wsA.GetProperty("rootPath").GetString() ?? throw new InvalidOperationException("Missing rootA.");
        Assert.True(wsA.GetProperty("managed").GetBoolean());

        using var createBResponse = await client.PostAsJsonAsync(
            "/v1/workspaces", new { rootPath = manualDir, label = "Workspace B" }, token);
        Assert.Equal(HttpStatusCode.OK, createBResponse.StatusCode);
        var wsB = await createBResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var rootB = wsB.GetProperty("rootPath").GetString() ?? throw new InvalidOperationException("Missing rootB.");
        Assert.False(wsB.GetProperty("managed").GetBoolean());
        Assert.Equal(Path.GetFullPath(manualDir), rootB);

        // Place distinct workspace-scoped skills in workspace A and workspace B.
        var skillADir = Directory.CreateDirectory(Path.Combine(rootA, ".agents", "skills", "skill-alpha")).FullName;
        var skillBDir = Directory.CreateDirectory(Path.Combine(rootB, ".agents", "skills", "skill-beta")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(skillADir, "SKILL.md"),
            "---\nname: skill-alpha\ndescription: Alpha workspace skill\n---\nAlpha body\n",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(skillBDir, "SKILL.md"),
            "---\nname: skill-beta\ndescription: Beta workspace skill\n---\nBeta body\n",
            token);

        // Mount separate external projects into A and B via the explicit workspace endpoints.
        using (var mountA = await client.PostAsJsonAsync(
                   "/v1/workspaces/projects/mount",
                   new { workspaceRoot = rootA, path = projectA, alias = "alpha" },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, mountA.StatusCode);
        }

        using (var mountB = await client.PostAsJsonAsync(
                   "/v1/workspaces/projects/mount",
                   new { workspaceRoot = rootB, path = projectB, alias = "beta" },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, mountB.StatusCode);
        }

        // Bind session A to workspace A and session B to workspace B.
        var sessionA = await CreateSessionAsync(client, new { workspaceRoot = rootA }, token);
        var sessionB = await CreateSessionAsync(client, new { workspaceRoot = rootB }, token);
        Assert.Equal(rootA, sessionA.WorkspaceRoot);
        Assert.Equal(rootB, sessionB.WorkspaceRoot);
        var idA = new AgentSessionId(Guid.ParseExact(sessionA.Id, "N"));
        var idB = new AgentSessionId(Guid.ParseExact(sessionB.Id, "N"));

        // Management snapshots and sandbox roots stay isolated per session.
        var mgmtA = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionA.Id}/management", token);
        var mgmtB = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionB.Id}/management", token);
        Assert.Equal(rootA, mgmtA.GetProperty("workspaceRoot").GetString());
        Assert.Equal(rootB, mgmtB.GetProperty("workspaceRoot").GetString());
        Assert.Equal(["alpha"],
            mgmtA.GetProperty("projects").EnumerateArray().Select(static p => p.GetProperty("name").GetString()));
        Assert.Equal(["beta"],
            mgmtB.GetProperty("projects").EnumerateArray().Select(static p => p.GetProperty("name").GetString()));

        var sandboxA = await client.GetFromJsonAsync<JsonElement>($"/v1/sandbox/status?sessionId={sessionA.Id}", token);
        var sandboxB = await client.GetFromJsonAsync<JsonElement>($"/v1/sandbox/status?sessionId={sessionB.Id}", token);
        var writableA = sandboxA.GetProperty("writableRoots").EnumerateArray().Select(static e => e.GetString()).ToArray();
        var writableB = sandboxB.GetProperty("writableRoots").EnumerateArray().Select(static e => e.GetString()).ToArray();
        Assert.Contains(rootA, writableA);
        Assert.DoesNotContain(rootB, writableA);
        Assert.Contains(rootB, writableB);
        Assert.DoesNotContain(rootA, writableB);

        // Permission variables resolve to each session's workspace and mounted projects.
        var varSource = host.Services.GetRequiredService<IPermissionVariableSource>();
        Assert.Equal(rootA, varSource.GetVariable("workspace", idA));
        Assert.Equal(rootB, varSource.GetVariable("workspace", idB));
        Assert.Equal(Path.GetFullPath(projectA), varSource.GetVariable("project.alpha", idA));
        Assert.Null(varSource.GetVariable("project.beta", idA));
        Assert.Equal(Path.GetFullPath(projectB), varSource.GetVariable("project.beta", idB));
        Assert.Null(varSource.GetVariable("project.alpha", idB));

        // File edits and reads isolate workspace://local per session.
        var edits = host.Services.GetRequiredService<WorkspaceEditFunctions>();
        var files = host.Services.GetRequiredService<WorkspaceFunctions>();
        var argsA = ToolArgs(idA);
        var argsB = ToolArgs(idB);
        await edits.ApplyComputedContentAsync("workspace://local/only-a.txt", "secret A", argsA, token);
        await edits.ApplyComputedContentAsync("workspace://local/only-b.txt", "secret B", argsB, token);
        Assert.True(File.Exists(Path.Combine(rootA, "only-a.txt")));
        Assert.False(File.Exists(Path.Combine(rootB, "only-a.txt")));
        Assert.True(File.Exists(Path.Combine(rootB, "only-b.txt")));
        Assert.False(File.Exists(Path.Combine(rootA, "only-b.txt")));

        var readTool = files.Functions.Single(static fn => fn.Name == "read_text");
        var readAFromA = await InvokeAsync(readTool, idA, new Dictionary<string, object?> { ["uri"] = "workspace://local/only-a.txt" }, token);
        Assert.Contains("secret A", readAFromA.GetRawText(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<AgentToolException>(() =>
            InvokeAsync(readTool, idB, new Dictionary<string, object?> { ["uri"] = "workspace://local/only-a.txt" }, token));

        // Per-workspace skills stay isolated across workspaces.
        var skillsA = await client.GetFromJsonAsync<JsonElement>($"/v1/skills?sessionId={sessionA.Id}", token);
        var skillsB = await client.GetFromJsonAsync<JsonElement>($"/v1/skills?sessionId={sessionB.Id}", token);
        var skillsByRootA = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/skills?workspaceRoot={Uri.EscapeDataString(rootA)}", token);
        var skillNamesA = skillsA.GetProperty("skills").EnumerateArray()
            .Select(static s => s.GetProperty("name").GetString()).ToArray();
        var skillNamesB = skillsB.GetProperty("skills").EnumerateArray()
            .Select(static s => s.GetProperty("name").GetString()).ToArray();
        var skillNamesByRootA = skillsByRootA.GetProperty("skills").EnumerateArray()
            .Select(static s => s.GetProperty("name").GetString()).ToArray();
        Assert.Contains("skill-alpha", skillNamesA);
        Assert.Contains("skill-alpha", skillNamesByRootA);
        Assert.DoesNotContain("skill-beta", skillNamesA);
        Assert.Contains("skill-beta", skillNamesB);
        Assert.DoesNotContain("skill-alpha", skillNamesB);

        // Project-scoped memory isolates per workspace while user memory stays shared.
        var memory = host.Services.GetRequiredService<MemoryStore>();
        var writeA = memory.TryWrite(MemoryScope.Project, id: null, "alpha note", idA);
        var writeB = memory.TryWrite(MemoryScope.Project, id: null, "beta note", idB);
        var writeUser = memory.TryWrite(MemoryScope.User, id: null, "shared user note", idA);
        Assert.Equal(MemoryWriteStatus.Stored, writeA.Status);
        Assert.Equal(MemoryWriteStatus.Stored, writeB.Status);
        Assert.Equal(MemoryWriteStatus.Stored, writeUser.Status);
        Assert.Equal(["alpha note"], memory.List(MemoryScope.Project, idA).Select(static n => n.Text));
        Assert.Equal(["beta note"], memory.List(MemoryScope.Project, idB).Select(static n => n.Text));
        Assert.Equal(["shared user note"], memory.List(MemoryScope.User, idB).Select(static n => n.Text));

        // Per-workspace plugin contributions trust toggle applies only to the targeted workspace.
        var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
        using (var disableA = await client.PutAsJsonAsync(
                   "/v1/plugins/enabled", new { enabled = false, workspaceRoot = rootA }, token))
        {
            Assert.Equal(HttpStatusCode.OK, disableA.StatusCode);
        }

        Assert.False(pluginHosts.IsContributionsEnabled(rootA));
        Assert.True(pluginHosts.IsContributionsEnabled(rootB));
        Assert.True(pluginHosts.IsContributionsEnabled());

        // MCP workspace roots source exposes all known workspace roots.
        var mcpRoots = host.Services.GetRequiredService<IMcpWorkspaceRootsSource>().GetRootPaths();
        Assert.Contains(rootA, mcpRoots);
        Assert.Contains(rootB, mcpRoots);

        // Unmounting a project from workspace A does not affect workspace B.
        using (var unmountA = await client.PostAsJsonAsync(
                   "/v1/workspaces/projects/unmount",
                   new { workspaceRoot = rootA, name = "alpha" },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, unmountA.StatusCode);
            var updatedA = await unmountA.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Empty(updatedA.GetProperty("projects").EnumerateArray());
        }

        var listedWorkspaces = await client.GetFromJsonAsync<JsonElement>("/v1/workspaces", token);
        var listedB = listedWorkspaces.GetProperty("workspaces").EnumerateArray()
            .Single(item => item.GetProperty("rootPath").GetString() == rootB);
        Assert.Equal(["beta"],
            listedB.GetProperty("projects").EnumerateArray().Select(static p => p.GetProperty("name").GetString()));
    }

    private static async Task<(string Id, string WorkspaceRoot)> CreateSessionAsync(
        HttpClient client,
        object body,
        CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("/v1/agent/sessions", body, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var id = payload.GetProperty("id").GetString()
                 ?? throw new InvalidOperationException("Missing session id.");
        var root = payload.GetProperty("workspaceRoot").GetString()
                   ?? throw new InvalidOperationException("Missing workspaceRoot.");
        return (id, root);
    }

    private static AIFunctionArguments ToolArgs(
        AgentSessionId sessionId,
        IDictionary<string, object?>? values = null)
    {
        var arguments = values is null ? new AIFunctionArguments() : new AIFunctionArguments(values);
        arguments.Context = new Dictionary<object, object?>
        {
            [typeof(AgentToolContext)] = new AgentToolContext(
                sessionId,
                AgentRunId.Create(),
                AgentToolCallId.Create(),
                static (_, _) => ValueTask.CompletedTask)
        };
        return arguments;
    }

    private static async Task<JsonElement> InvokeAsync(
        AIFunction tool,
        AgentSessionId sessionId,
        IDictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        var result = await tool.InvokeAsync(ToolArgs(sessionId, values), cancellationToken);
        return Assert.IsType<JsonElement>(result);
    }
}
