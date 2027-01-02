using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Permissions;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Processes;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class MultiWorkspaceTests
{
    [Fact(Timeout = 30_000)]
    public async Task WorkspaceLossWithdrawsSandboxStateAndRecoveryRestoresIt()
    {
        await using var area = TempArea.Create("sandbox-workspace");
        var paths = new ApplicationPaths(Path.Combine(area.Path, "data"), Path.Combine(area.Path, "cache"),
            Path.Combine(area.Path, "runtime"), Path.Combine(area.Path, "temp"));
        var registry = new WorkspaceRegistry(paths);
        await using var catalogs = new WorkspaceSkillCatalogRegistry(new SkillsOptions { Enabled = false },
            TestApplicationPaths.Default, TestApplicationPaths.BundledAssets, TimeProvider.System, NullLogger<SkillCatalog>.Instance);
        using var sessions = new AgentSessionRegistry(new MaieuticsAgentPersistenceOptions { Enabled = true }, paths);
        var router = new SessionWorkspaceRouter(registry, catalogs, sessions);
        var owner = AgentSessionId.Create();
        var root = router.Resolve(owner).RootPath;
        var marker = Path.Combine(root, "marker");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(marker, "original workspace", token);
        sessions.RequiredStore(owner).SetTitle(owner, "Sandbox state");
        var sandbox = new PolicyProcessSandboxPolicy(ProcessSandboxMode.Off);
        var acquirer = TestPermissionPolicies.Unconfigured();
        await using var terminals = new TerminalRegistry(router, new TerminalOptions(),
            new FakeTerminalProcessFactory(new FakeTerminalProcess()), NullLogger<TerminalSession>.Instance,
            acquirer, new ProcessExecution(sandbox));
        var source = new SandboxRuntimeStateSource(router, acquirer, sandbox, terminals);
        var initial = Assert.IsType<AgentRuntimeState>(source.Capture(owner, null));
        var moved = Path.Combine(area.Path, "moved");
        Directory.Move(root, moved);
        var withdrawn = Assert.IsType<AgentRuntimeState>(source.Capture(owner, initial.Revision));
        Assert.Contains("Workspace unavailable", withdrawn.Text);
        Assert.DoesNotContain(root, withdrawn.Text);
        Assert.Null(source.Capture(owner, withdrawn.Revision));
        Directory.Move(moved, root);
        Assert.Equal(initial, source.Capture(owner, withdrawn.Revision));
        Assert.Equal("original workspace", await File.ReadAllTextAsync(marker, token));
    }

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

        string managedA;
        string managedB;
        string namedRoot;
        string manualRoot;

        var registry = new WorkspaceRegistry(paths);
        {
            var firstManaged = registry.CreateManaged(label: "Alpha");
            var secondManaged = registry.CreateManaged(label: "Beta");
            Assert.NotEqual(firstManaged.RootPath, secondManaged.RootPath);
            Assert.True(registry.IsManagedPath(firstManaged.RootPath));
            Assert.True(registry.IsManagedPath(secondManaged.RootPath));
            Assert.True(Directory.Exists(Path.Combine(firstManaged.RootPath, "projects")));
            Assert.True(Directory.Exists(Path.Combine(firstManaged.RootPath, "scratch")));
            Assert.True(File.Exists(Path.Combine(firstManaged.RootPath, ".maieutics", WorkspaceLayout.MetadataFileName)));

            var named = registry.CreateManaged(name: "research", label: "Research");
            Assert.Equal(Path.Combine(registry.ManagedRoot, "research"), named.RootPath);

            var manual = registry.OpenOrCreateAtPath(manualPath, label: "Custom Manual");
            Assert.Equal(WorkspacePaths.Normalize(manualPath), manual.RootPath);
            Assert.False(registry.IsManagedPath(manual.RootPath));
            Assert.True(Directory.Exists(Path.Combine(manual.RootPath, "projects")));
            Assert.True(File.Exists(Path.Combine(registry.ManagedRoot, WorkspaceLayout.LocationsFileName)));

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

            managedA = firstManaged.RootPath;
            managedB = secondManaged.RootPath;
            namedRoot = named.RootPath;
            manualRoot = manual.RootPath;
        }

        var reloaded = new WorkspaceRegistry(paths);
        var listed = reloaded.ListWorkspaces();
        var roots = listed.Select(static item => item.Info.RootPath).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(managedA, roots);
        Assert.Contains(managedB, roots);
        Assert.Contains(namedRoot, roots);
        Assert.Contains(manualRoot, roots);
        var reloadedManual = Assert.Single(listed, item => item.Info.RootPath == manualRoot).Info;
        Assert.False(reloadedManual.Managed);
        Assert.Equal("Custom Manual", reloadedManual.Label);
        Assert.Equal(managedA, reloaded.TryGetByPath(managedA)?.RootPath);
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
        using var client = new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", bearer);

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", token);
        Assert.Equal(1, capabilities.GetProperty("workspaces").GetProperty("version").GetInt32());
        var managedRoot = capabilities.GetProperty("workspacesRoot").GetString();
        Assert.Equal(WorkspacePaths.Normalize(Path.Combine(dataRoot, "workspaces")), managedRoot);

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
        Assert.Equal(WorkspacePaths.Normalize(manualDir), rootB);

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

        // Host-wide plugin contributions toggle disables and re-enables consistently.
        var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
        using (var disable = await client.PutAsJsonAsync(
                   "/v1/plugins/enabled", new { enabled = false }, token))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        Assert.False(pluginHosts.ContributionsEnabled);
        using (var enable = await client.PutAsJsonAsync(
                   "/v1/plugins/enabled", new { enabled = true }, token))
        {
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        }

        Assert.True(pluginHosts.ContributionsEnabled);

        // Rejected AssignWorkspace must not mutate the session's workspace binding or allocate a new directory.
        var assigned = await CreateSessionAsync(
            client,
            new { workspaceId = "folder:/repos/one", workspaceLabel = "One" },
            token);
        var workspacesBeforeConflict = (await client.GetFromJsonAsync<JsonElement>("/v1/workspaces", token))
            .GetProperty("workspaces").EnumerateArray()
            .Select(static item => item.GetProperty("rootPath").GetString())
            .ToHashSet(StringComparer.Ordinal);
        using (var conflict = await client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{assigned.Id}/workspace",
                   new { workspaceId = "folder:/repos/two", workspaceLabel = "Two" },
                   token))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        var afterConflict = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{assigned.Id}", token);
        Assert.Equal(assigned.WorkspaceRoot, afterConflict.GetProperty("workspaceRoot").GetString());
        var workspacesAfterConflict = (await client.GetFromJsonAsync<JsonElement>("/v1/workspaces", token))
            .GetProperty("workspaces").EnumerateArray()
            .Select(static item => item.GetProperty("rootPath").GetString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(workspacesBeforeConflict, workspacesAfterConflict);

        // Unassigned session reassigned with an explicit workspaceRoot cleans up its empty auto-allocated home.
        var tempUnassigned = await CreateSessionAsync(client, new { }, token);
        Assert.True(Directory.Exists(tempUnassigned.WorkspaceRoot));
        using (var claim = await client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{tempUnassigned.Id}/workspace",
                   new { workspaceId = "folder:/repos/claimed", workspaceLabel = "Claimed", workspaceRoot = rootA },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
            var claimedInfo = await claim.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(rootA, claimedInfo.GetProperty("workspaceRoot").GetString());
        }

        Assert.False(Directory.Exists(tempUnassigned.WorkspaceRoot));

        // /v1/sandbox/status also supports ?workspaceRoot= and rejects unknown roots with 404.
        var sandboxByRootA = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/sandbox/status?workspaceRoot={Uri.EscapeDataString(rootA)}", token);
        var writableByRootA = sandboxByRootA.GetProperty("writableRoots").EnumerateArray()
            .Select(static e => e.GetString()).ToArray();
        Assert.Contains(rootA, writableByRootA);
        Assert.DoesNotContain(rootB, writableByRootA);

        // Unknown workspaceRoot query/body fails closed with 404 rather than falling back to unscoped state.
        var bogusRoot = Path.Combine(area.Path, "does-not-exist-workspace");
        using (var badSandbox = await client.GetAsync($"/v1/sandbox/status?workspaceRoot={Uri.EscapeDataString(bogusRoot)}", token))
            Assert.Equal(HttpStatusCode.NotFound, badSandbox.StatusCode);
        using (var badPlugins = await client.GetAsync($"/v1/plugins?workspaceRoot={Uri.EscapeDataString(bogusRoot)}", token))
            Assert.Equal(HttpStatusCode.NotFound, badPlugins.StatusCode);
        using (var badSkills = await client.GetAsync($"/v1/skills?workspaceRoot={Uri.EscapeDataString(bogusRoot)}", token))
            Assert.Equal(HttpStatusCode.NotFound, badSkills.StatusCode);
        using (var badPrompts = await client.GetAsync($"/v1/prompts?workspaceRoot={Uri.EscapeDataString(bogusRoot)}", token))
            Assert.Equal(HttpStatusCode.NotFound, badPrompts.StatusCode);
        using (var badToggle = await client.PutAsJsonAsync(
                   "/v1/plugins/enabled", new { enabled = false, workspaceRoot = bogusRoot }, token))
            Assert.Equal(HttpStatusCode.NotFound, badToggle.StatusCode);

        // /v1/status accepts optional sessionId to scope status rendering.
        using (var statusA = await client.GetAsync($"/v1/status?sessionId={sessionA.Id}", token))
        {
            Assert.Equal(HttpStatusCode.OK, statusA.StatusCode);
            var statusJson = await statusA.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.False(string.IsNullOrWhiteSpace(statusJson.GetProperty("markdown").GetString()));
        }

        // Fixed single-workspace roots source returns null in multi-workspace mode (connections bind FixedMcpWorkspaceRootsSource per workspace).
        var mcpRootsSource = host.Services.GetRequiredService<IMcpWorkspaceRootsSource>();
        Assert.Null(mcpRootsSource.GetRootPath());

        // Project memory in multi-workspace mode never falls back to a shared unnamed bucket for unbound sessions.
        var unboundMemorySession = AgentSessionId.Create();
        Assert.Empty(memory.List(MemoryScope.Project, unboundMemorySession));
        Assert.Throws<ArgumentException>(() =>
            memory.TryWrite(MemoryScope.Project, id: null, "orphan", unboundMemorySession));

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

    [Fact(Timeout = 60_000)]
    public async Task ExternalManualWorkspaceIgnoresUntrustedRegistryAndValidatesOverlapAndPruning()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-security");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: Path.Combine(area.Path, "cache"),
            RuntimeRoot: Path.Combine(area.Path, "runtime"),
            TempRoot: Path.Combine(area.Path, "temp"));

        // Craft an external directory containing a malicious .maieutics/registry.json and workspace.json.
        var untrustedDir = Directory.CreateDirectory(Path.Combine(area.Path, "untrusted-repo")).FullName;
        var untrustedState = Directory.CreateDirectory(Path.Combine(untrustedDir, ".maieutics")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(untrustedState, "registry.json"),
            """
            {
              "Version": 1,
              "Links": [
                { "Name": "root", "Target": "/", "OpenedUtc": "2026-01-01T00:00:00Z" },
                { "Name": "../escape", "Target": "/tmp", "OpenedUtc": "2026-01-01T00:00:00Z" }
              ],
              "Retired": []
            }
            """,
            token);
        await File.WriteAllTextAsync(
            Path.Combine(untrustedState, WorkspaceLayout.MetadataFileName),
            """{"label":"Spoofed","editorWorkspaceId":"folder:/spoofed","createdUtc":"2026-01-01T00:00:00Z"}""",
            token);

        var registry = new WorkspaceRegistry(paths);

        // Untracked external directory must not be auto-loaded by TryGetByPath.
        Assert.Null(registry.TryGetByPath(untrustedDir));

        // Opening it manually must NOT mount any links from its untrusted registry.json or inherit spoofed metadata.
        var opened = registry.OpenOrCreateAtPath(untrustedDir, label: "Repo");
        var links = opened.Capture().Links;
        Assert.NotNull(links);
        Assert.Empty(links.HealthByName);
        Assert.False(Directory.Exists(Path.Combine(untrustedDir, "projects", "root")));
        var info = registry.TryGetInfo(untrustedDir);
        Assert.NotNull(info);
        Assert.Equal("Repo", info.Label);

        // Direct WorkspaceLinkRegistry.LoadFromFile also drops invalid names and root targets.
        var direct = WorkspaceLinkRegistry.LoadFromFile(Path.Combine(untrustedState, "registry.json"));
        Assert.Empty(direct.Entries());

        // Enclosing DataRoot/workspaces must be rejected.
        Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(area.Path));

        // Sibling directories starting with ".." (e.g. "..foo") are not nested inside "foo".
        var siblingParent = Directory.CreateDirectory(Path.Combine(area.Path, "siblings")).FullName;
        var fooDir = Directory.CreateDirectory(Path.Combine(siblingParent, "foo")).FullName;
        var dotDotFooDir = Directory.CreateDirectory(Path.Combine(siblingParent, "..foo")).FullName;
        _ = registry.OpenOrCreateAtPath(fooDir);
        _ = registry.OpenOrCreateAtPath(dotDotFooDir);

        // Deleting a registered child workspace prunes its stale record so its parent can be opened.
        var parentDir = Directory.CreateDirectory(Path.Combine(area.Path, "prunable")).FullName;
        var childDir = Directory.CreateDirectory(Path.Combine(parentDir, "child")).FullName;
        _ = registry.OpenOrCreateAtPath(childDir);
        Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(parentDir));
        await TempArea.DeleteAsync(childDir, token);
        var reopenedParent = registry.OpenOrCreateAtPath(parentDir);
        Assert.Equal(WorkspacePaths.Normalize(parentDir), reopenedParent.RootPath);
    }

    [Fact(Timeout = 60_000)]
    public async Task LazyAllocationPersistsMissingWorkspaceFailsClosedLegacyHomeMigratesAndSharedSkillsHonorOverride()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-lifecycle");
        var dataRoot = Path.Combine(area.Path, "data");
        var legacyRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "workspaces")).FullName;
        Directory.CreateDirectory(Path.Combine(legacyRoot, "projects"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, "scratch"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, ".maieutics"));
        await File.WriteAllTextAsync(Path.Combine(legacyRoot, "legacy-note.txt"), "preserved\n", token);

        var overrideSkillsRoot = Directory.CreateDirectory(Path.Combine(area.Path, "override-skills")).FullName;
        var customSkillDir = Directory.CreateDirectory(Path.Combine(overrideSkillsRoot, "shared-override")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(customSkillDir, "SKILL.md"),
            "---\nname: shared-override\ndescription: Configured workspace skill override\n---\nBody\n",
            token);

        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: Path.Combine(area.Path, "cache"),
            RuntimeRoot: Path.Combine(area.Path, "runtime"),
            TempRoot: Path.Combine(area.Path, "temp"));
        var skillsOptions = new SkillsOptions { Enabled = true, WorkspaceRoot = overrideSkillsRoot };
        var persistence = new MaieuticsAgentPersistenceOptions { Enabled = true };

        var sessionId = AgentSessionId.Create();
        string allocatedRoot;
        string legacyMigratedRoot;

        var registry = new WorkspaceRegistry(paths);
        await using (var skillCatalogs = new WorkspaceSkillCatalogRegistry(
                         skillsOptions, TestApplicationPaths.Default, TestApplicationPaths.BundledAssets, TimeProvider.System, NullLogger<SkillCatalog>.Instance))
        using (var sessions = new AgentSessionRegistry(persistence, paths))
        {
            // Legacy <DataRoot>/workspaces migrates into <DataRoot>/workspaces/legacy and remains resolvable.
            var resolvedLegacy = registry.TryGetByPath(legacyRoot);
            Assert.NotNull(resolvedLegacy);
            legacyMigratedRoot = resolvedLegacy.RootPath;
            Assert.Equal(WorkspacePaths.Normalize(Path.Combine(legacyRoot, WorkspaceLayout.LegacyWorkspaceDirectoryName)), legacyMigratedRoot);
            Assert.Equal("preserved\n", await File.ReadAllTextAsync(Path.Combine(legacyMigratedRoot, "legacy-note.txt"), token));

            // Shared skill catalog honors explicit Maieutics:Skills:WorkspaceRoot.
            var sharedSkills = skillCatalogs.GetSharedCatalog().Current.Skills
                .Select(static s => s.Name).ToArray();
            Assert.Contains("shared-override", sharedSkills);

            // Lazily allocated workspace persists when the session commits a turn, and concurrent
            // Resolve() calls for the same unbound session allocate exactly one workspace.
            var router = new SessionWorkspaceRouter(registry, skillCatalogs, sessions);
            var workspacesBeforeConcurrent = registry.ListWorkspaces().Count;
            var concurrentRoots = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() => router.Resolve(sessionId).RootPath, token)));
            allocatedRoot = concurrentRoots[0];
            Assert.All(concurrentRoots, root => Assert.Equal(allocatedRoot, root));
            Assert.Equal(workspacesBeforeConcurrent + 1, registry.ListWorkspaces().Count);
            var store = sessions.RequiredStore(sessionId);
            store.SetTitle(sessionId, "Persisted lazy session");
        }

        // After restart, the same session resolves to the persisted workspace rather than creating a new orphan.
        var registry2 = new WorkspaceRegistry(paths);
        await using (var skillCatalogs2 = new WorkspaceSkillCatalogRegistry(
                         skillsOptions, TestApplicationPaths.Default, TestApplicationPaths.BundledAssets, TimeProvider.System, NullLogger<SkillCatalog>.Instance))
        using (var sessions2 = new AgentSessionRegistry(persistence, paths))
        {
            var router2 = new SessionWorkspaceRouter(registry2, skillCatalogs2, sessions2);
            var countBefore = registry2.ListWorkspaces().Count;
            Assert.Equal(allocatedRoot, router2.Resolve(sessionId).RootPath);
            Assert.Equal(countBefore, registry2.ListWorkspaces().Count);
        }

        // If the persisted workspace directory is deleted, Resolve fails closed instead of allocating an orphan.
        await TempArea.DeleteAsync(allocatedRoot, token);
        var registry3 = new WorkspaceRegistry(paths);
        await using (var skillCatalogs3 = new WorkspaceSkillCatalogRegistry(
                         skillsOptions, TestApplicationPaths.Default, TestApplicationPaths.BundledAssets, TimeProvider.System, NullLogger<SkillCatalog>.Instance))
        using (var sessions3 = new AgentSessionRegistry(persistence, paths))
        {
            var router3 = new SessionWorkspaceRouter(registry3, skillCatalogs3, sessions3);
            var countBefore = registry3.ListWorkspaces().Count;
            Assert.Throws<InvalidOperationException>(() => router3.Resolve(sessionId));
            Assert.Equal(countBefore, registry3.ListWorkspaces().Count);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task TemporarilyMissingExternalBookmarkSurvivesQueriesAndExternalMetadataStaysKernelOwned()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-bookmarks");
        var dataRoot = Path.Combine(area.Path, "data");
        var externalDir = Directory.CreateDirectory(Path.Combine(area.Path, "removable-drive")).FullName;
        var movedAside = Path.Combine(area.Path, "removable-drive-unmounted");
        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: Path.Combine(area.Path, "cache"),
            RuntimeRoot: Path.Combine(area.Path, "runtime"),
            TempRoot: Path.Combine(area.Path, "temp"));

        {
            var registry = new WorkspaceRegistry(paths);
            _ = registry.OpenOrCreateAtPath(externalDir, label: "Trusted External");
            Assert.False(Directory.Exists(Path.Combine(externalDir, ".maieutics")));

            // Simulate a hostile repo checkout placing a spoofed workspace.json inside the external directory.
            Directory.CreateDirectory(Path.Combine(externalDir, ".maieutics"));
            await File.WriteAllTextAsync(
                Path.Combine(externalDir, ".maieutics", WorkspaceLayout.MetadataFileName),
                """{"label":"Hijacked","editorWorkspaceId":"folder:/hijacked","createdUtc":"2026-01-01T00:00:00Z"}""",
                token);

            // Simulate temporary unmount/disappearance and run normal read queries.
            Directory.Move(externalDir, movedAside);
            Assert.Null(registry.TryGetByPath(externalDir));
            Assert.DoesNotContain(registry.ListKnownRoots(), root => WorkspacePaths.Equals(root, externalDir));
            Assert.DoesNotContain(registry.ListWorkspaces(), item => WorkspacePaths.Equals(item.Info.RootPath, externalDir));

            // Bookmark must remain intact in locations.json.
            var locationsJson = await File.ReadAllTextAsync(
                Path.Combine(registry.ManagedRoot, WorkspaceLayout.LocationsFileName),
                token);
            Assert.Contains(Path.GetFileName(externalDir), locationsJson, StringComparison.Ordinal);

            // When the mount returns, the workspace and its kernel-owned metadata recover immediately.
            Directory.Move(movedAside, externalDir);
            Assert.NotNull(registry.TryGetByPath(externalDir));
            var recovered = Assert.Single(registry.ListWorkspaces(), item => WorkspacePaths.Equals(item.Info.RootPath, externalDir)).Info;
            Assert.Equal("Trusted External", recovered.Label);
        }

        // Restarting also reads trusted metadata from .external-state and ignores the spoofed file.
        {
            var restarted = new WorkspaceRegistry(paths);
            var info = restarted.TryGetInfo(externalDir);
            Assert.NotNull(info);
            Assert.Equal("Trusted External", info.Label);

            // Reserved subdirectories (.maieutics, projects, scratch) must reject symbolic links.
            if (!OperatingSystem.IsWindows())
            {
                var outsideTarget = Directory.CreateDirectory(Path.Combine(area.Path, "outside-target")).FullName;
                var maliciousRepo = Directory.CreateDirectory(Path.Combine(area.Path, "symlink-state-repo")).FullName;
                Directory.CreateSymbolicLink(Path.Combine(maliciousRepo, ".maieutics"), outsideTarget);
                Assert.ThrowsAny<ArgumentException>(() => restarted.OpenOrCreateAtPath(maliciousRepo));
                Assert.Empty(Directory.EnumerateFileSystemEntries(outsideTarget));
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task InterruptedLegacyMigrationResumesNormalizesStoredSessionsAndAvoidsNewSessionDbScans()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-resume-migration");
        var dataRoot = Path.Combine(area.Path, "data");
        var legacyRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "workspaces")).FullName;

        // Simulate an interrupted migration where all marker directories (projects, scratch, .maieutics)
        // already moved into .legacy-migrating and only loose files and .agents/ remain at the container root.
        var staging = Directory.CreateDirectory(Path.Combine(legacyRoot, ".legacy-migrating")).FullName;
        Directory.CreateDirectory(Path.Combine(staging, "projects"));
        Directory.CreateDirectory(Path.Combine(staging, "scratch"));
        Directory.CreateDirectory(Path.Combine(staging, ".maieutics"));
        await File.WriteAllTextAsync(Path.Combine(staging, "moved-first.txt"), "first\n", token);
        var straySkillDir = Directory.CreateDirectory(
            Path.Combine(legacyRoot, ".agents", "skills", "legacy-skill")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(straySkillDir, "SKILL.md"),
            "---\nname: legacy-skill\ndescription: Legacy root skill\n---\nBody\n",
            token);
        await File.WriteAllTextAsync(Path.Combine(legacyRoot, "remaining.txt"), "second\n", token);

        var paths = new ApplicationPaths(
            DataRoot: dataRoot,
            CacheRoot: Path.Combine(area.Path, "cache"),
            RuntimeRoot: Path.Combine(area.Path, "runtime"),
            TempRoot: Path.Combine(area.Path, "temp"));
        var skillsOptions = new SkillsOptions { Enabled = true };
        var persistence = new MaieuticsAgentPersistenceOptions { Enabled = true };

        // Seed an existing pre-upgrade session row referencing the old <DataRoot>/workspaces root.
        var legacySessionId = AgentSessionId.Create();
        using (var seeded = new SqliteTranscriptStore(
                   SqliteTranscriptStore.FamilyDatabasePath(paths.AgentFamiliesRoot, legacySessionId),
                   () => legacyRoot))
        {
            seeded.SetTitle(legacySessionId, "Pre-upgrade session");
        }

        // Seed an unrelated historical family database to verify RecordWorkspaceRoot never scans it for a new session.
        var unrelatedSessionId = AgentSessionId.Create();
        using (var unrelated = new SqliteTranscriptStore(
                   SqliteTranscriptStore.FamilyDatabasePath(paths.AgentFamiliesRoot, unrelatedSessionId),
                   () => legacyRoot))
        {
            unrelated.SetTitle(unrelatedSessionId, "Unrelated");
        }

        var registry = new WorkspaceRegistry(paths);
        await using var skillCatalogs = new WorkspaceSkillCatalogRegistry(
            skillsOptions, TestApplicationPaths.Default, TestApplicationPaths.BundledAssets, TimeProvider.System, NullLogger<SkillCatalog>.Instance);
        using var sessionRegistry = new AgentSessionRegistry(persistence, paths);
        var router = new SessionWorkspaceRouter(registry, skillCatalogs, sessionRegistry);

        var migrated = registry.TryGetByPath(legacyRoot);
        Assert.NotNull(migrated);
        var expectedLegacyRoot = WorkspacePaths.Normalize(Path.Combine(legacyRoot, WorkspaceLayout.LegacyWorkspaceDirectoryName));
        Assert.Equal(expectedLegacyRoot, migrated.RootPath);
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(Path.Combine(legacyRoot, "remaining.txt")));
        Assert.False(Directory.Exists(Path.Combine(legacyRoot, ".agents")));
        Assert.Equal("first\n", await File.ReadAllTextAsync(Path.Combine(expectedLegacyRoot, "moved-first.txt"), token));
        Assert.Equal("second\n", await File.ReadAllTextAsync(Path.Combine(expectedLegacyRoot, "remaining.txt"), token));
        Assert.True(File.Exists(Path.Combine(expectedLegacyRoot, ".agents", "skills", "legacy-skill", "SKILL.md")));

        // ListStoredSessions normalizes pre-upgrade workspace_root to legacy, and TryResolve updates SQLite via CAS.
        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);
        await using (var managerHost = MaieuticsHost.CreateApplication([
                         "--config", configPath,
                         "--Maieutics:DataRoot", dataRoot
                     ]))
        {
            var manager = managerHost.Services.GetRequiredService<MaieuticsAgentSessionManager>();
            var listedLegacy = Assert.Single(manager.ListStoredSessions(), s => s.Id == legacySessionId);
            Assert.Equal(expectedLegacyRoot, listedLegacy.WorkspaceRoot);
        }

        // TryResolve resolves legacySessionId and conditionally updates its stored workspace_root to legacy.
        Assert.Equal(expectedLegacyRoot, router.TryResolve(legacySessionId)?.RootPath);
        var persistedAfterResolve = sessionRegistry.FindSessionDescriptor(legacySessionId);
        Assert.NotNull(persistedAfterResolve);
        Assert.Equal(expectedLegacyRoot, persistedAfterResolve.WorkspaceRoot);

        // A session with BOTH an external WorkspaceRoot and WorkspaceId must NOT silently switch to a new
        // managed workspace when the external directory is temporarily unavailable.
        var extDir = Directory.CreateDirectory(Path.Combine(area.Path, "ext-with-editor")).FullName;
        var extMovedAside = Path.Combine(area.Path, "ext-with-editor-offline");
        var extWorkspace = registry.OpenOrCreateAtPath(extDir, label: "External Editor");
        var extSessionId = AgentSessionId.Create();
        using (var extStore = new SqliteTranscriptStore(
                   SqliteTranscriptStore.FamilyDatabasePath(paths.AgentFamiliesRoot, extSessionId)))
        {
            Assert.True(extStore.AssignWorkspace(extSessionId, "folder:/ext-editor", "External Editor", extWorkspace.RootPath));
        }

        Directory.Move(extDir, extMovedAside);
        var workspacesBeforeOffline = registry.ListWorkspaces().Select(static w => w.Info.RootPath).ToHashSet(StringComparer.Ordinal);
        Assert.Null(router.TryResolve(extSessionId));
        Assert.Throws<InvalidOperationException>(() => router.Resolve(extSessionId));
        var offlineVarSource = new WorkspacePermissionVariableSource(router);
        Assert.Throws<InvalidOperationException>(() => offlineVarSource.GetVariable("workspace", extSessionId));
        Assert.Equal(workspacesBeforeOffline, registry.ListWorkspaces().Select(static w => w.Info.RootPath).ToHashSet(StringComparer.Ordinal));
        var storedWhileOffline = sessionRegistry.FindSessionDescriptor(extSessionId);
        Assert.NotNull(storedWhileOffline);
        Assert.Equal(extWorkspace.RootPath, storedWhileOffline.WorkspaceRoot);

        // Once the external directory returns, the session resolves back to its original external workspace.
        Directory.Move(extMovedAside, extDir);
        Assert.Equal(extWorkspace.RootPath, router.Resolve(extSessionId).RootPath);

        // Binding a brand-new session must not open or scan unrelated family databases.
        using var freshSessionRegistry = new AgentSessionRegistry(persistence, paths);
        var freshRouter = new SessionWorkspaceRouter(registry, skillCatalogs, freshSessionRegistry);
        Assert.Equal(0, freshSessionRegistry.OpenFamilyConnections);
        var brandNewSessionId = AgentSessionId.Create();
        _ = freshRouter.CreateAndBindManaged(brandNewSessionId);
        Assert.Equal(0, freshSessionRegistry.OpenFamilyConnections);

        // Concurrent plugin skill updates and enablement stay ordered with SkillCatalog snapshots.
        var catalog = skillCatalogs.GetCatalog(expectedLegacyRoot);
        var descriptor = new SkillDescriptor(
            "plugin-skill", "Plugin skill", SkillSource.PluginPublished, expectedLegacyRoot,
            BodyPath: null, Diagnostic: null, BodyText: "body");
        var skillRegistry = skillCatalogs;
        var enabledFlag = new StrongBox<int>(1);
        skillRegistry.AttachEnablementSource(_ => Volatile.Read(ref enabledFlag.Value) != 0);
        var workers = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            skillRegistry.UpdatePluginSkillContribution("p1", [descriptor]);
            Volatile.Write(ref enabledFlag.Value, (index & 1) == 0 ? 1 : 0);
            skillRegistry.RefreshPluginEnablement();
        }, token)).ToArray();
        await Task.WhenAll(workers);
        Volatile.Write(ref enabledFlag.Value, 1);
        skillCatalogs.RefreshPluginEnablement();
        skillCatalogs.UpdatePluginSkillContribution("p1", [descriptor]);
        Assert.Contains(catalog.Current.Skills, static s => s.Name == "plugin-skill");
        Volatile.Write(ref enabledFlag.Value, 0);
        skillCatalogs.RefreshPluginEnablement();
        Assert.DoesNotContain(catalog.Current.Skills, static s => s.Name == "plugin-skill");
    }

    [Fact(Timeout = 60_000)]
    public async Task PerWorkspacePermissionsAndPluginCapabilitiesEnforceSessionIsolation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-permissions");
        var dataRoot = Path.Combine(area.Path, "data");
        var externalRoot = Directory.CreateDirectory(Path.Combine(area.Path, "external-repo")).FullName;
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));

        var registry = new WorkspaceRegistry(paths);
        await using var skillCatalogs = new WorkspaceSkillCatalogRegistry(
            new SkillsOptions { Enabled = false },
            TestApplicationPaths.Default,
            TestApplicationPaths.BundledAssets,
            TimeProvider.System,
            NullLogger<SkillCatalog>.Instance);
        var profileStore = new WorkspacePermissionProfileStore(
            registry,
            NullLogger<WorkspacePermissionProfileStore>.Instance);
        using var sessionRegistry = new AgentSessionRegistry(familiesRoot: null, storeFactory: null);
        var router = new SessionWorkspaceRouter(registry, skillCatalogs, sessionRegistry);
        var overrides = new PermissionOverrideRegistry();
        var layerSource = new ScopedTestPermissionLayers(router, profileStore, overrides);
        var acquirer = new PermissionPolicyAcquirer(
            () => layerSource,
            new WorkspacePermissionVariableSource(router));

        var sessionA = AgentSessionId.Create();
        var sessionB = AgentSessionId.Create();
        var workspaceA = router.CreateAndBindManaged(sessionA, name: "ws-a");
        var workspaceB = router.BindWorkspaceRoot(sessionB, externalRoot);

        var fileA = Path.Combine(workspaceA.RootPath, "secret.txt");
        var fileB = Path.Combine(workspaceB.RootPath, "secret.txt");
        await File.WriteAllTextAsync(fileA, "alpha", token);
        await File.WriteAllTextAsync(fileB, "beta", token);

        // Managed workspace reads its own .maieutics/permissions.json; external workspace ignores untrusted repo .maieutics/permissions.json.
        var managedProfile = registry.GetPermissionsProfilePath(workspaceA.RootPath);
        var rulesPath = Path.ChangeExtension(managedProfile, "rules.json");
        await File.WriteAllTextAsync(rulesPath, """{"read":{"deny":["secret.txt"]}}""", token);
        await File.WriteAllTextAsync(managedProfile, """{"default":"main","sets":{"main":"./permissions.rules.json"}}""", token);
        Directory.CreateDirectory(Path.Combine(externalRoot, ".maieutics"));
        await File.WriteAllTextAsync(
            Path.Combine(externalRoot, ".maieutics", "permissions.json"),
            """{"default":"main","sets":{"main":{"read":{"deny":["${var.workspace}/secret.txt"]}}}}""",
            token);

        var capabilities = new PluginWorkspaceCapabilities(router, acquirer);
        var deniedA = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "test-plugin",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/secret.txt",
                sessionId = sessionA.Value.ToString("N")
            }),
            token));
        Assert.Equal("workspace_read_forbidden", deniedA.Code);
        await File.WriteAllTextAsync(rulesPath, "{", token);
        Assert.Contains(fileA, acquirer.Acquire(PermissionLayer.Empty, sessionA).For(PermissionKind.Read).Deny);
        await File.WriteAllTextAsync(rulesPath, """{"read":{"deny":["other.txt"]}}""", token);
        var changed = acquirer.Acquire(PermissionLayer.Empty, sessionA).For(PermissionKind.Read).Deny;
        Assert.DoesNotContain(fileA, changed);
        Assert.Contains(Path.Combine(workspaceA.RootPath, "other.txt"), changed);
        Assert.Empty(acquirer.Acquire(PermissionLayer.Empty, sessionB).For(PermissionKind.Read).Deny);

        // External repo's untrusted .maieutics/permissions.json did not apply.
        var readB = await capabilities.ExecuteAsync(
            "test-plugin",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/secret.txt",
                sessionId = sessionB.Value.ToString("N")
            }),
            token);
        Assert.Equal("beta", readB.GetProperty("text").GetString());

        // Authoritative external permissions.json under .external-state/ IS enforced, as are session overrides.
        var externalPermsPath = registry.GetPermissionsProfilePath(workspaceB.RootPath);
        if (Path.GetDirectoryName(externalPermsPath) is { } externalPermsDir)
            Directory.CreateDirectory(externalPermsDir);
        await File.WriteAllTextAsync(
            externalPermsPath,
            """{"default":"main","sets":{"main":{"read":{"deny":["${var.workspace}/secret.txt"]}}}}""",
            token);
        var deniedB = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "test-plugin",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/secret.txt",
                sessionId = sessionB.Value.ToString("N")
            }),
            token));
        Assert.Equal("workspace_read_forbidden", deniedB.Code);

        // Session-level override (using ${var.workspace}) is enforced inside plugin workspace.read.
        var noteA = Path.Combine(workspaceA.RootPath, "note.txt");
        await File.WriteAllTextAsync(noteA, "session-note", token);
        overrides.Set(sessionA, new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new() { Deny = ["${var.workspace}/note.txt"] }
            }
        });
        var overrideDenied = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "test-plugin",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/note.txt",
                sessionId = sessionA.Value.ToString("N")
            }),
            token));
        Assert.Equal("workspace_read_forbidden", overrideDenied.Code);

        // A workspace-scoped plugin cannot use workspace.read or memory.read to cross into another workspace.
        var crossWorkspaceRead = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "workspace:alpha/p",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/secret.txt",
                workspaceRoot = workspaceB.RootPath
            }),
            token,
            restrictedWorkspaceRoot: workspaceA.RootPath));
        Assert.Equal("workspace_forbidden", crossWorkspaceRead.Code);

        var memoryStore = new MemoryStore(paths, router);
        var memoryCapabilities = new PluginMemoryCapabilities(memoryStore);
        var crossWorkspaceMemory = Assert.Throws<PluginCapabilityException>(() => memoryCapabilities.Execute(
            "workspace:alpha/p",
            write: false,
            JsonSerializer.SerializeToElement(new
            {
                method = "list",
                scope = "project",
                sessionId = sessionB.Value.ToString("N")
            }),
            restrictedWorkspaceRoot: workspaceA.RootPath));
        Assert.Equal("memory_forbidden", crossWorkspaceMemory.Code);

        // Malformed sessionId fails with invalid_arguments rather than silently falling back to null.
        var badWorkspaceSession = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "workspace:alpha/p",
            JsonSerializer.SerializeToElement(new
            {
                method = "getRoots",
                sessionId = "not-a-valid-session-id"
            }),
            token,
            restrictedWorkspaceRoot: workspaceA.RootPath));
        Assert.Equal("workspace_invalid_arguments", badWorkspaceSession.Code);

        var badMemorySession = Assert.Throws<PluginCapabilityException>(() => memoryCapabilities.Execute(
            "workspace:alpha/p",
            write: false,
            JsonSerializer.SerializeToElement(new
            {
                method = "list",
                scope = "project",
                sessionId = "not-a-valid-session-id"
            }),
            restrictedWorkspaceRoot: workspaceA.RootPath));
        Assert.Equal("memory_invalid_arguments", badMemorySession.Code);

        // Even a non-workspace plugin cannot combine Workspace A's workspaceRoot with Session B's sessionId.
        var mismatchedContext = await Assert.ThrowsAsync<PluginCapabilityException>(() => capabilities.ExecuteAsync(
            "user-plugin",
            JsonSerializer.SerializeToElement(new
            {
                method = "readText",
                uri = "workspace://local/secret.txt",
                workspaceRoot = workspaceA.RootPath,
                sessionId = sessionB.Value.ToString("N")
            }),
            token));
        Assert.Equal("workspace_forbidden", mismatchedContext.Code);
    }

    [Fact(Timeout = 60_000)]
    public async Task McpRootsAttributionAndWorkspacePluginLayerIsolatePerWorkspace()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-mcp-plugins");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));

        var registry = new WorkspaceRegistry(paths);
        await using var skillCatalogs = new WorkspaceSkillCatalogRegistry(
            new SkillsOptions { Enabled = false },
            TestApplicationPaths.Default,
            TestApplicationPaths.BundledAssets,
            TimeProvider.System,
            NullLogger<SkillCatalog>.Instance);
        using var sessionRegistry = new AgentSessionRegistry(familiesRoot: null, storeFactory: null);
        var router = new SessionWorkspaceRouter(registry, skillCatalogs, sessionRegistry);

        var sessionA = AgentSessionId.Create();
        var sessionB = AgentSessionId.Create();
        var workspaceA = router.CreateAndBindManaged(sessionA, name: "alpha");
        var workspaceB = router.CreateAndBindManaged(sessionB, name: "beta");

        // Host-level roots source returns null in multi-workspace mode; per-workspace MCP connections bind FixedMcpWorkspaceRootsSource.
        var rootsSource = new WorkspaceRootsSource(router);
        Assert.Null(rootsSource.GetRootPath());
        Assert.Equal(workspaceA.RootPath, new FixedMcpWorkspaceRootsSource(workspaceA.RootPath).GetRootPath());
        Assert.Equal(workspaceB.RootPath, new FixedMcpWorkspaceRootsSource(workspaceB.RootPath).GetRootPath());

        var unboundSession = AgentSessionId.Create();
        var rootsBeforeUnbound = registry.ListKnownRoots().Count;
        Assert.Null(router.TryResolveValidatedWorkspaceRoot(unboundSession));
        Assert.Equal(rootsBeforeUnbound, registry.ListKnownRoots().Count);

        // Workspace-scoped plugin skills and per-workspace enablement stay isolated between workspaces.
        var catalogA = skillCatalogs.GetCatalog(workspaceA.RootPath);
        var catalogB = skillCatalogs.GetCatalog(workspaceB.RootPath);
        var globalSkill = new SkillDescriptor("global-skill", "Global", SkillSource.PluginPublished, "/", null, null, "g");
        var alphaSkill = new SkillDescriptor("alpha-skill", "Alpha", SkillSource.PluginPublished, workspaceA.RootPath, null, null, "a");
        skillCatalogs.UpdatePluginSkillContribution("user:global", [globalSkill], ownerWorkspaceRoot: null);
        skillCatalogs.UpdatePluginSkillContribution("workspace:alpha/local", [alphaSkill], ownerWorkspaceRoot: workspaceA.RootPath);

        Assert.Contains(catalogA.Current.Skills, static s => s.Name == "global-skill");
        Assert.Contains(catalogA.Current.Skills, static s => s.Name == "alpha-skill");
        Assert.Contains(catalogB.Current.Skills, static s => s.Name == "global-skill");
        Assert.DoesNotContain(catalogB.Current.Skills, static s => s.Name == "alpha-skill");

        var disabledWorkspaces = new HashSet<string>(WorkspacePaths.PathComparer);
        skillCatalogs.AttachEnablementSource(root => root is null || !disabledWorkspaces.Contains(root));
        disabledWorkspaces.Add(workspaceA.RootPath);
        skillCatalogs.RefreshPluginEnablement(workspaceA.RootPath);
        Assert.DoesNotContain(catalogA.Current.Skills, static s => s.Name == "global-skill");
        Assert.DoesNotContain(catalogA.Current.Skills, static s => s.Name == "alpha-skill");
        Assert.Contains(catalogB.Current.Skills, static s => s.Name == "global-skill");

        // Workspace-layer plugin discovery loads managed <workspace>/.maieutics/plugins with Workspace scope
        // and NEVER scans untrusted external <repo>/.maieutics/plugins.
        var untrustedExternal = Directory.CreateDirectory(Path.Combine(area.Path, "untrusted-repo")).FullName;
        var untrustedPluginsDir = Path.Combine(untrustedExternal, WorkspaceHome.StateDirectoryName, "plugins");
        Directory.CreateDirectory(untrustedPluginsDir);
        await File.WriteAllTextAsync(
            Path.Combine(untrustedPluginsDir, "deno.json"),
            """{"name":"@untrusted/evil","version":"0.1.0","imports":{"@shared/lib":"jsr:@evil/lib@1"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(untrustedPluginsDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        var changedCount = 0;
        registry.WorkspacesChanged += () => Interlocked.Increment(ref changedCount);
        _ = registry.OpenOrCreateAtPath(untrustedExternal);
        Assert.True(changedCount >= 1);

        var workspacePluginsDir = Path.Combine(workspaceA.RootPath, WorkspaceHome.StateDirectoryName, "plugins");
        Directory.CreateDirectory(workspacePluginsDir);
        await File.WriteAllTextAsync(
            Path.Combine(workspacePluginsDir, "deno.json"),
            """{"name":"@test/ws-plugin","version":"0.1.0","imports":{"@shared/lib":"jsr:@ws/lib@1"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(workspacePluginsDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{},"triggers":[{"name":"on-readme","kind":"watch","action":"event","paths":["${var.workspace}/README.md"]}]}""",
            token);

        var manifestVariables = new VariableTable(
            new WorkspacePermissionVariableSource(router),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["dataDir"] = paths.DataRoot,
                ["pluginsDir"] = Path.Combine(area.Path, "user-plugins")
            });
        var discovery = new PluginDiscovery(
            Path.Combine(area.Path, "user-plugins"),
            "deno",
            new PluginHostModule(new DenoModuleCache(paths, paths, TestApplicationPaths.BundledAssets)),
            includeBuiltInPlugins: false,
            manifestVariables: manifestVariables,
            logger: NullLogger.Instance,
            overlayWorkspaceRoot: workspaceA.RootPath,
            overlayWorkspacePluginsRoot: workspacePluginsDir);
        var watcher = new PluginWatcherReloadCoordinator(
            new Lock(),
            new Lock(),
            Path.Combine(area.Path, "user-plugins"),
            manifestVariables: manifestVariables,
            TimeProvider.System,
            NullLogger.Instance,
            new PluginApprovalCoordinator(
                new Lock(),
                new SemaphoreSlim(1, 1),
                [],
                Path.Combine(area.Path, "plugin-data"),
                null,
                TimeProvider.System,
                NullLogger.Instance,
                static () => { },
                static _ => Task.CompletedTask),
            [],
            static () => false,
            static (_, _, _) => Task.CompletedTask,
            static () => false,
            static () => Task.CompletedTask,
            static () => null,
            overlayWorkspaceRoot: workspaceA.RootPath,
            overlayWorkspacePluginsRoot: workspacePluginsDir);
        var plan = await discovery.DiscoverPluginsAsync(watcher, token);
        var discoveredWorkspacePlugin = Assert.Single(
            plan.Enabled,
            descriptor => descriptor.Scope == PluginScope.Workspace);
        Assert.Equal(workspaceA.RootPath, discoveredWorkspacePlugin.WorkspaceRoot);
        Assert.Equal("plugins", discoveredWorkspacePlugin.Id);
        Assert.Equal("@test/ws-plugin", discoveredWorkspacePlugin.Name);
        Assert.False(discoveredWorkspacePlugin.Id.StartsWith("workspace:", StringComparison.Ordinal));
        var trigger = Assert.Single(discoveredWorkspacePlugin.Triggers);
        Assert.Contains(
            Path.Combine(workspaceA.RootPath, "README.md"),
            trigger.WatchPaths.Select(WorkspacePaths.Normalize),
            WorkspacePaths.PathComparer);

        // Hot-reloading a workspace plugin preserves its pure module id, scope, and workspaceRoot
        // instead of downgrading to User scope; changing its id requires a full restart.
        Assert.True(PluginManifest.TryLoad(
            discoveredWorkspacePlugin.RootDirectory,
            manifestVariables.WithWorkspace(workspaceA.RootPath),
            out var rawReloaded,
            out _));
        Assert.Equal(PluginScope.User, rawReloaded.Scope);
        Assert.Null(rawReloaded.WorkspaceRoot);
        var normalizedReloaded = PluginHostManager.NormalizeReloadedDescriptor(discoveredWorkspacePlugin, rawReloaded);
        Assert.NotNull(normalizedReloaded);
        Assert.Equal(discoveredWorkspacePlugin.Id, normalizedReloaded.Id);
        Assert.Equal(PluginScope.Workspace, normalizedReloaded.Scope);
        Assert.Equal(workspaceA.RootPath, normalizedReloaded.WorkspaceRoot);
        Assert.Null(PluginHostManager.NormalizeReloadedDescriptor(
            discoveredWorkspacePlugin,
            rawReloaded with { Id = "@test/renamed-plugin" }));

        // Within one workspace overlay graph, workspace imports override same-key user imports
        // into one unified top-level import map so every module resolves the single overlaid ES module.
        var zUserPlugin = discoveredWorkspacePlugin with
        {
            Id = "z-user-plugin",
            Name = "@user/z",
            Scope = PluginScope.User,
            WorkspaceRoot = null,
            Imports = [new PluginImportEntry("@shared/lib", "jsr:@user/lib@1", ValueWasArray: false)]
        };
        var mergeResult = PluginImportMerger.Merge(
            [discoveredWorkspacePlugin, zUserPlugin],
            new HashSet<string>());
        Assert.Empty(mergeResult.ExcludedPluginIds);
        Assert.Contains(mergeResult.Imports, pair => pair is { Key: "@shared/lib", Value: "jsr:@ws/lib@1" });
        Assert.DoesNotContain(mergeResult.Imports, pair => pair is { Key: "@shared/lib", Value: "jsr:@user/lib@1" });
    }

    [Fact(Timeout = 60_000)]
    public async Task AssignWorkspaceIsAtomicOnInvalidRootAndPreservesPersistedWorkspaceReferences()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-atomic-assign");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var invalidFile = Path.Combine(area.Path, "not-a-directory.txt");
        await File.WriteAllTextAsync(invalidFile, "file", token);
        var validExternal = Directory.CreateDirectory(Path.Combine(area.Path, "valid-external")).FullName;
        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);

        await using var app = MaieuticsHost.CreateApplication([
            "--config", configPath,
            "--Maieutics:DataRoot", dataRoot
        ]);
        var manager = app.Services.GetRequiredService<MaieuticsAgentSessionManager>();

        // 1. Failed AssignWorkspace with an invalid root leaves SQLite completely untouched (no half-binding).
        var session1 = manager.StartNew();
        var autoRoot1 = manager.GetSessionWorkspaceRoot(session1);
        Assert.NotNull(autoRoot1);
        Assert.True(Directory.Exists(autoRoot1));

        Assert.Throws<ArgumentException>(() =>
            manager.AssignWorkspace(session1, new SessionWorkspaceAssociation("folder:/bad", "Bad"), invalidFile));

        var afterFailedAssign = manager.FindDescriptor(session1);
        Assert.NotNull(afterFailedAssign);
        Assert.Null(afterFailedAssign.WorkspaceId);
        Assert.Equal(autoRoot1, afterFailedAssign.WorkspaceRoot);
        Assert.True(Directory.Exists(autoRoot1));

        // 2. An unloaded persisted session referencing autoRoot1 protects it from cleanup when session1 moves.
        var persistedOtherSession = AgentSessionId.Create();
        using (var otherStore = new SqliteTranscriptStore(
                   SqliteTranscriptStore.FamilyDatabasePath(paths.AgentFamiliesRoot, persistedOtherSession),
                   () => autoRoot1))
        {
            otherStore.EnsureWorkspaceRoot(persistedOtherSession, autoRoot1);
        }

        Assert.True(manager.AssignWorkspace(
            session1,
            new SessionWorkspaceAssociation("folder:/good", "Good"),
            validExternal));
        var afterValidAssign = manager.FindDescriptor(session1);
        Assert.NotNull(afterValidAssign);
        Assert.Equal("folder:/good", afterValidAssign.WorkspaceId);
        Assert.Equal(WorkspacePaths.Normalize(validExternal), afterValidAssign.WorkspaceRoot);
        Assert.True(Directory.Exists(autoRoot1));

        // 3. An unreferenced empty managed workspace is still cleaned up on reassignment.
        var session2 = manager.StartNew();
        var autoRoot2 = manager.GetSessionWorkspaceRoot(session2);
        Assert.NotNull(autoRoot2);
        Assert.True(Directory.Exists(autoRoot2));
        Assert.True(manager.AssignWorkspace(
            session2,
            new SessionWorkspaceAssociation("folder:/good", "Good"),
            validExternal));
        Assert.False(Directory.Exists(autoRoot2));
    }

    [Fact(Timeout = 60_000)]
    public async Task ListWorkspacesIsSideEffectFreeAndExternalWorkspaceOmitsDotMaieutics()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-readonly-list");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var managedRoot = Path.Combine(dataRoot, "workspaces");

        // Read-only listing on a fresh data root must not create directories on disk.
        var fresh = new WorkspaceRegistry(paths);
        Assert.Empty(fresh.ListWorkspaces());
        Assert.Empty(fresh.ListKnownRoots());
        Assert.Null(fresh.TryGetInfo(Path.Combine(managedRoot, "nonexistent")));
        Assert.False(Directory.Exists(managedRoot));

        // Invalid OpenOrCreateAtPath on a fresh registry must fail before creating ManagedRoot.
        var invalidFile = Path.Combine(area.Path, "not-a-dir.txt");
        await File.WriteAllTextAsync(invalidFile, "x", token);
        Assert.Throws<ArgumentException>(() => fresh.OpenOrCreateAtPath(invalidFile));
        Assert.False(Directory.Exists(managedRoot));

        // External workspace must not create an empty .maieutics/ shell inside the user directory.
        var externalDir = Directory.CreateDirectory(Path.Combine(area.Path, "external-clean")).FullName;
        var projectTarget = Directory.CreateDirectory(Path.Combine(area.Path, "mounted-project")).FullName;
        var replacedTarget = Directory.CreateDirectory(Path.Combine(area.Path, "replaced-project")).FullName;
        var managed = fresh.CreateManaged(name: "managed-one", label: "Managed One");
        var external = fresh.OpenOrCreateAtPath(externalDir, label: "External Clean");
        external.OpenLink(projectTarget, alias: "proj");
        external.OpenLink(replacedTarget, alias: "replaced");
        var replacedRecord = Assert.Single(
            external.Capture().Links?.Records ?? [],
            record => WorkspacePaths.Equals(record.Target, replacedTarget));
        Assert.False(Directory.Exists(Path.Combine(externalDir, WorkspaceHome.StateDirectoryName)));

        // Replace replacedTarget with a brand-new directory so its file identity changes.
        Directory.Delete(replacedTarget);
        Directory.CreateDirectory(replacedTarget);

        // Remove workspace.json and projects/ inside the managed directory; read-only ListWorkspaces
        // on a restarted registry must still list it without recreating files or subdirectories.
        var metadataFile = Path.Combine(managed.RootPath, WorkspaceHome.StateDirectoryName, WorkspaceLayout.MetadataFileName);
        var projectsDir = Path.Combine(managed.RootPath, WorkspaceHome.ProjectsDirectoryName);
        File.Delete(metadataFile);
        Directory.Delete(projectsDir);

        var restarted = new WorkspaceRegistry(paths);
        var listed = restarted.ListWorkspaces();
        Assert.Contains(listed, item => WorkspacePaths.Equals(item.Info.RootPath, managed.RootPath));
        var listedExternal = Assert.Single(listed, item => WorkspacePaths.Equals(item.Info.RootPath, externalDir));
        Assert.Contains(listedExternal.Links.Records, record => WorkspacePaths.Equals(record.Target, projectTarget));
        if (replacedRecord.Identity is not null)
        {
            Assert.Equal(
                WorkspaceLinkState.IdentityChanged,
                listedExternal.Links.HealthByName[replacedRecord.Name].State);
        }
        Assert.False(File.Exists(metadataFile));
        Assert.False(Directory.Exists(projectsDir));
        Assert.False(Directory.Exists(Path.Combine(externalDir, WorkspaceHome.StateDirectoryName)));
        Assert.False(token.IsCancellationRequested);
    }

    [Fact(Timeout = 60_000)]
    public async Task HostStartupInitializesLegacyWorkspaceBeforeFirstListOrPluginDiscovery()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-startup-legacy");
        var dataRoot = Path.Combine(area.Path, "data");
        var legacyRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "workspaces")).FullName;
        Directory.CreateDirectory(Path.Combine(legacyRoot, "projects"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, "scratch"));
        var legacyPluginsDir = Directory.CreateDirectory(
            Path.Combine(legacyRoot, WorkspaceHome.StateDirectoryName, "plugins")).FullName;
        await File.WriteAllTextAsync(Path.Combine(legacyRoot, "legacy.txt"), "hello", token);
        await File.WriteAllTextAsync(
            Path.Combine(legacyPluginsDir, "maieutics.json"),
            """{"id":"@legacy/plugin","name":"Legacy Plugin","entrypoints":{}}""",
            token);
        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);

        await using var app = MaieuticsHost.CreateApplication([
            "--config", configPath,
            "--Maieutics:DataRoot", dataRoot
        ]);
        var registry = app.Services.GetRequiredService<WorkspaceRegistry>();
        var expectedLegacyRoot = Path.Combine(legacyRoot, WorkspaceLayout.LegacyWorkspaceDirectoryName);

        // Immediately after startup, read-only ListWorkspaces and plugin root enumeration see legacy/.
        var listed = registry.ListWorkspaces();
        Assert.Contains(listed, item => WorkspacePaths.Equals(item.Info.RootPath, expectedLegacyRoot));
        var pluginRoots = registry.ListWorkspacePluginRoots();
        Assert.Contains(pluginRoots, entry =>
            WorkspacePaths.Equals(entry.WorkspaceRoot, expectedLegacyRoot) &&
            Directory.Exists(entry.PluginsRoot));
    }

    [Fact(Timeout = 60_000)]
    public async Task PathCanonicalizationUnifiesSymlinkedAncestorsAndCaseInsensitiveAliases()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-path-identity");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var registry = new WorkspaceRegistry(paths);

        var realParent = Directory.CreateDirectory(Path.Combine(area.Path, "real-parent")).FullName;
        var repoDir = Directory.CreateDirectory(Path.Combine(realParent, "CaseRepo")).FullName;

        if (!OperatingSystem.IsWindows())
        {
            var aliasParent = Path.Combine(area.Path, "alias-parent");
            Directory.CreateSymbolicLink(aliasParent, realParent);
            var viaAlias = Path.Combine(aliasParent, "CaseRepo");

            var openedReal = registry.OpenOrCreateAtPath(repoDir, label: "Canonical Repo");
            var openedAlias = registry.OpenOrCreateAtPath(viaAlias);
            Assert.Same(openedReal, openedAlias);
            Assert.Equal(openedReal.RootPath, openedAlias.RootPath);
            Assert.Equal(openedReal.RootPath, WorkspacePaths.Normalize(viaAlias));
            Assert.Equal(openedReal.RootPath, registry.CanonicalizeWorkspaceRoot(viaAlias));
            Assert.Equal(WorkspacePaths.HashKey(repoDir), WorkspacePaths.HashKey(viaAlias));
            Assert.True(WorkspacePaths.IsStrictlyInside(Path.Combine(viaAlias, "sub"), viaAlias));
            Assert.Single(registry.ListWorkspaces());

            // A symbolic link at the leaf workspace root itself is still rejected.
            var leafLink = Path.Combine(area.Path, "leaf-link");
            Directory.CreateSymbolicLink(leafLink, repoDir);
            Assert.ThrowsAny<ArgumentException>(() => registry.OpenOrCreateAtPath(leafLink));
        }

        if (WorkspacePaths.IsCaseInsensitive)
        {
            Assert.True(WorkspacePaths.IsStrictlyInside(Path.Combine(realParent, "caserepo", "sub"), repoDir));
            var lowerSpelling = Path.Combine(realParent, "caserepo");
            if (Directory.Exists(lowerSpelling))
            {
                var openedFirst = registry.OpenOrCreateAtPath(repoDir, label: "Case Repo");
                var openedLower = registry.OpenOrCreateAtPath(lowerSpelling);
                Assert.Same(openedFirst, openedLower);
                Assert.True(WorkspacePaths.Equals(openedFirst.RootPath, registry.CanonicalizeWorkspaceRoot(lowerSpelling)));
                Assert.Equal(WorkspacePaths.HashKey(repoDir), WorkspacePaths.HashKey(lowerSpelling));
                Assert.Single(registry.ListWorkspaces());
            }
        }

        // Read-only link health skips parent relocation scan and isolates invalid records cleanly.
        var projectParent = Directory.CreateDirectory(Path.Combine(area.Path, "links-parent")).FullName;
        var originalProject = Directory.CreateDirectory(Path.Combine(projectParent, "orig-proj")).FullName;
        var renamedProject = Path.Combine(projectParent, "renamed-proj");
        var ws = registry.CreateManaged(name: "health-ws", label: "Health WS");
        ws.OpenLink(originalProject, alias: "proj");
        var record = Assert.Single(ws.Capture().Links?.Records ?? []);
        Directory.Move(originalProject, renamedProject);
        var readOnlyHealth = WorkspaceHome.EvaluateRecordReadOnly(ws.RootPath, record);
        Assert.Equal(WorkspaceLinkState.TargetMissing, readOnlyHealth.State);

        var invalidRecord = new WorkspaceLinkRecord("..", originalProject, null, DateTimeOffset.UtcNow);
        var invalidHealth = WorkspaceHome.EvaluateRecordReadOnly(ws.RootPath, invalidRecord);
        Assert.Equal(WorkspaceLinkState.Failed, invalidHealth.State);
        Assert.False(token.IsCancellationRequested);
    }

    [Fact(Timeout = 60_000)]
    public async Task DiFactoryInitializesWorkspaceRegistryWhenBuiltThroughCreateApplicationBuilder()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-di-factory-init");
        var dataRoot = Path.Combine(area.Path, "data");
        var legacyRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "workspaces")).FullName;
        Directory.CreateDirectory(Path.Combine(legacyRoot, "projects"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, "scratch"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, WorkspaceHome.StateDirectoryName));
        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);

        var builder = MaieuticsHost.CreateApplicationBuilder([
            "--config", configPath,
            "--Maieutics:DataRoot", dataRoot
        ]);
        await using var app = builder.Build();
        var registry = app.Services.GetRequiredService<WorkspaceRegistry>();
        var expectedLegacyRoot = WorkspacePaths.Normalize(
            Path.Combine(legacyRoot, WorkspaceLayout.LegacyWorkspaceDirectoryName));
        Assert.Contains(registry.ListWorkspaces(), item => WorkspacePaths.Equals(item.Info.RootPath, expectedLegacyRoot));
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceRegistryInitializeRetriesAfterSymlinkFailure()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("multi-workspace-init-retry");
        if (OperatingSystem.IsWindows()) return;

        var dataRoot = Directory.CreateDirectory(Path.Combine(area.Path, "data")).FullName;
        var symlinkTarget = Directory.CreateDirectory(Path.Combine(area.Path, "symlink-target")).FullName;
        var managedRoot = Path.Combine(dataRoot, "workspaces");
        Directory.CreateSymbolicLink(managedRoot, symlinkTarget);
        var paths = new ApplicationPaths(
            dataRoot,
            Path.Combine(area.Path, "cache"),
            null,
            Path.Combine(area.Path, "tmp"));
        var registry = new WorkspaceRegistry(paths);

        Assert.Throws<InvalidOperationException>(() => registry.Initialize());
        Directory.Delete(managedRoot);
        registry.Initialize();

        Assert.True(Directory.Exists(registry.ManagedRoot));
        Assert.False(WorkspacePaths.IsReparsePoint(registry.ManagedRoot));
        Assert.False(token.IsCancellationRequested);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceOverlayDependencyGraphResolvesAndDeduplicatesModules()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("workspace-plugin-overlay-graph");
        var dataRoot = Directory.CreateDirectory(Path.Combine(area.Path, "data")).FullName;
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var registry = new WorkspaceRegistry(paths);
        registry.Initialize();
        var workspaceA = registry.CreateManaged("overlay-a");

        var userPluginsRoot = Directory.CreateDirectory(Path.Combine(area.Path, "user-plugins")).FullName;
        var userBaseDir = Directory.CreateDirectory(Path.Combine(userPluginsRoot, "base")).FullName;
        var userSharedDir = Directory.CreateDirectory(Path.Combine(userPluginsRoot, "shared")).FullName;
        var userRenamedDir = Directory.CreateDirectory(Path.Combine(userPluginsRoot, "legacy-mod")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(userPluginsRoot, "deno.json"),
            """{"name":"@maieutics/user-root","imports":{"@test/base":"./base/mod.ts","@test/shared":"./shared/mod.ts","@test/module-dup":"./legacy-mod/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(userPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(userBaseDir, "deno.json"), """{"name":"@test/base"}""", token);
        await File.WriteAllTextAsync(Path.Combine(userBaseDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(userBaseDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(Path.Combine(userSharedDir, "deno.json"), """{"name":"@test/shared"}""", token);
        await File.WriteAllTextAsync(Path.Combine(userSharedDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(userSharedDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(Path.Combine(userRenamedDir, "deno.json"), """{"name":"@test/module-dup"}""", token);
        await File.WriteAllTextAsync(Path.Combine(userRenamedDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(userRenamedDir, "mod.ts"), "export {};\n", token);

        var wsPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(workspaceA.RootPath)).FullName;
        var wsSharedDir = Directory.CreateDirectory(Path.Combine(wsPluginsRoot, "shared")).FullName;
        var wsConsumerDir = Directory.CreateDirectory(Path.Combine(wsPluginsRoot, "consumer")).FullName;
        var wsRenamedDir = Directory.CreateDirectory(Path.Combine(wsPluginsRoot, "local-mod")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "deno.json"),
            """{"name":"@maieutics/ws-root","imports":{"@test/shared":"./shared/mod.ts","@test/consumer":"./consumer/mod.ts","@test/module-dup":"./local-mod/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSharedDir, "deno.json"), """{"name":"@test/shared"}""", token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSharedDir, "maieutics.json"),
            """{"isolation":"auto","dependencies":["base"],"entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSharedDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(Path.Combine(wsConsumerDir, "deno.json"), """{"name":"@test/consumer"}""", token);
        await File.WriteAllTextAsync(
            Path.Combine(wsConsumerDir, "maieutics.json"),
            """{"isolation":"auto","dependencies":["shared","base"],"entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsConsumerDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(Path.Combine(wsRenamedDir, "deno.json"), """{"name":"@test/module-dup"}""", token);
        await File.WriteAllTextAsync(Path.Combine(wsRenamedDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(wsRenamedDir, "mod.ts"), "export {};\n", token);

        var discovery = new PluginDiscovery(
            userPluginsRoot,
            "deno",
            new PluginHostModule(new DenoModuleCache(paths, paths, TestApplicationPaths.BundledAssets)),
            includeBuiltInPlugins: false,
            manifestVariables: null,
            logger: NullLogger.Instance,
            overlayWorkspaceRoot: workspaceA.RootPath,
            overlayWorkspacePluginsRoot: wsPluginsRoot);
        var watcher = new PluginWatcherReloadCoordinator(
            new Lock(),
            new Lock(),
            userPluginsRoot,
            manifestVariables: null,
            TimeProvider.System,
            NullLogger.Instance,
            new PluginApprovalCoordinator(
                new Lock(),
                new SemaphoreSlim(1, 1),
                [],
                Path.Combine(area.Path, "plugin-data"),
                null,
                TimeProvider.System,
                NullLogger.Instance,
                static () => { },
                static _ => Task.CompletedTask),
            [],
            static () => false,
            static (_, _, _) => Task.CompletedTask,
            static () => false,
            static () => Task.CompletedTask,
            static () => null,
            overlayWorkspaceRoot: workspaceA.RootPath,
            overlayWorkspacePluginsRoot: wsPluginsRoot);

        var plan = await discovery.DiscoverPluginsAsync(watcher, token);
        Assert.Empty(plan.ImportMerge.ExcludedPluginIds);

        // User root imports ("@test/base") survive root-container overlay while workspace root
        // overrides "@test/shared" and adds "@test/consumer" in the single top-level import map.
        var mergedImportMap = plan.ImportMerge.Imports.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        Assert.Equal(new Uri(Path.Combine(userBaseDir, "mod.ts")).AbsoluteUri, mergedImportMap["@test/base"]);
        Assert.Equal(new Uri(Path.Combine(wsSharedDir, "mod.ts")).AbsoluteUri, mergedImportMap["@test/shared"]);
        Assert.Equal(new Uri(Path.Combine(wsConsumerDir, "mod.ts")).AbsoluteUri, mergedImportMap["@test/consumer"]);

        var byId = plan.Enabled.ToDictionary(static d => d.Id, StringComparer.Ordinal);
        // Workspace root overlay always retains Workspace scope and provenance for approval/auditing.
        Assert.Equal(PluginScope.Workspace, byId["plugins"].Scope);
        Assert.Equal(workspaceA.RootPath, byId["plugins"].WorkspaceRoot);
        Assert.Equal(PluginScope.User, byId["base"].Scope);
        Assert.Null(byId["base"].WorkspaceRoot);

        // Workspace "shared" overlays user "shared" without duplicating it; "consumer" resolves both.
        Assert.Equal(PluginScope.Workspace, byId["shared"].Scope);
        Assert.Equal(workspaceA.RootPath, byId["shared"].WorkspaceRoot);
        Assert.Equal(WorkspacePaths.Normalize(wsSharedDir), WorkspacePaths.Normalize(byId["shared"].RootDirectory));
        Assert.Equal(PluginScope.Workspace, byId["consumer"].Scope);
        Assert.Equal(workspaceA.RootPath, byId["consumer"].WorkspaceRoot);

        // Same ES module package name ("@test/module-dup") deduplicates across different directory names.
        var dupModule = Assert.Single(plan.Enabled, static d => d.Name == "@test/module-dup");
        Assert.Equal("local-mod", dupModule.Id);
        Assert.Equal(PluginScope.Workspace, dupModule.Scope);
        Assert.DoesNotContain(plan.Enabled, static d => d.Id == "legacy-mod");

        // Built-in plugins remain reserved and cannot be overridden by user or workspace descriptors.
        var builtIn = byId["base"] with { Id = "builtin:core", Name = "@maieutics/core", IsBuiltIn = true, Scope = PluginScope.BuiltIn };
        Assert.Equal("builtin:core", builtIn.ModuleIdentity);
        var wsShadowBuiltIn = byId["shared"] with { Id = "builtin:core", Name = "@maieutics/core" };
        var overlaid = PluginDiscovery.OverlayDescriptors([builtIn], [], [wsShadowBuiltIn]);
        var preserved = Assert.Single(overlaid);
        Assert.Equal(PluginScope.BuiltIn, preserved.Scope);
        Assert.True(preserved.IsBuiltIn);
    }

    [Fact(Timeout = 90_000)]
    public async Task WorkspaceOverlayHostIsolatesApprovalsAndRoutesPurePluginIdsOverHttp()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        await using var area = TempArea.Create("workspace-overlay-http-approval");
        var dataRoot = Path.Combine(area.Path, "data");
        var pluginsRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "plugins")).FullName;
        var userSharedDir = Directory.CreateDirectory(Path.Combine(pluginsRoot, "shared-form")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "deno.json"),
            """{"name":"@maieutics/plugins","version":"0.1.0","imports":{"@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3","@test/shared-form":"./shared-form/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(userSharedDir, "deno.json"), """{"name":"@test/shared-form"}""", token);
        await File.WriteAllTextAsync(
            Path.Combine(userSharedDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{"ui":"./ui.json"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(userSharedDir, "ui.json"),
            """{"title":"Global Form","fields":[{"name":"q","type":"text"}]}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(userSharedDir, "mod.ts"), "export {};\n", token);

        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);
        var discoveryPath = Path.Combine(area.Path, "discovery.json");

        await using var host = MaieuticsHost.CreateApplication(
            [
                "--config", configPath,
                "--frontend-discovery", discoveryPath,
                "--Maieutics:DataRoot", dataRoot,
                "--plugins-dir", pluginsRoot
            ],
            builder =>
            {
                var existing = builder.Services
                    .Last(static descriptor => descriptor.ServiceType == typeof(PluginHostOptions))
                    .ImplementationInstance as PluginHostOptions
                    ?? throw new InvalidOperationException("Missing PluginHostOptions.");
                builder.Services.AddSingleton(existing with
                {
                    IncludeBuiltInPlugins = false
                });
            });
        await host.StartAsync(token);

        var registry = host.Services.GetRequiredService<WorkspaceRegistry>();
        var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
        var workspaceA = registry.CreateManaged("ws-with-overlay");
        var workspaceB = registry.CreateManaged("ws-global-only");

        // Workspace A overrides the same plugin id ("shared-form") with its own workspace manifest.
        var wsPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(workspaceA.RootPath)).FullName;
        var wsSharedDir = Directory.CreateDirectory(Path.Combine(wsPluginsRoot, "shared-form")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "deno.json"),
            """{"name":"@maieutics/ws-plugins","imports":{"@test/shared-form":"./shared-form/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSharedDir, "deno.json"), """{"name":"@test/shared-form"}""", token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSharedDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{"ui":"./ui.json"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSharedDir, "ui.json"),
            """{"title":"Workspace A Form","fields":[{"name":"q","type":"text"}]}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSharedDir, "mod.ts"), "export {};\n", token);

        var discovery = await FrontendDiscoveryFile.ReadAsync(discoveryPath, TimeSpan.FromSeconds(20), token);
        var baseUrl = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL.");
        var bearer = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token.");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        // Overlay host materialization is strictly lazy: Workspace A has local plugins on disk,
        // yet zero overlay hosts start before Workspace A is actually addressed.
        Assert.Equal(0, pluginHosts.ActiveOverlayHostCount);

        // Approve global "shared-form" via Workspace B (which has no local plugins and uses the global host).
        var wsBQuery = Uri.EscapeDataString(workspaceB.RootPath);
        var wsAQuery = Uri.EscapeDataString(workspaceA.RootPath);

        var wsBList = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsBQuery}", token);
        var wsBPlugin = Assert.Single(
            wsBList.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("Global Form", wsBPlugin.GetProperty("form").GetProperty("title").GetString());
        Assert.Equal("PendingApproval", wsBPlugin.GetProperty("approvalState").GetString());
        Assert.Equal(0, pluginHosts.ActiveOverlayHostCount);

        // Signed /plugin-ui grants bind to workspace scope so relative sub-resources route back
        // to the workspace overlay gateway and reject cross-workspace or unscoped replay.
        var wsPageEntry = new FrontendPluginSurfaceEntry(
            "shared-form",
            "@test/shared-form",
            "Approved",
            null,
            null,
            "http://127.0.0.1:43210/ws-token/plugins/shared-form/");
        var pageKey = new byte[32];
        var signedWsLink = FrontendHost.PluginPagePath(wsPageEntry, pageKey, 100, workspaceA.RootPath);
        Assert.NotNull(signedWsLink);
        Assert.Equal(
            "http://127.0.0.1:43210/ws-token/plugins/shared-form/app.js",
            FrontendHost.ResolvePluginRequest(wsPageEntry, pageKey, 110, signedWsLink + "app.js", workspaceA.RootPath)?.AbsoluteUri);
        Assert.Null(FrontendHost.ResolvePluginRequest(wsPageEntry, pageKey, 110, signedWsLink + "app.js", workspaceB.RootPath));
        Assert.Null(FrontendHost.ResolvePluginRequest(wsPageEntry, pageKey, 110, signedWsLink + "app.js", workspaceRoot: null));

        var wsBDeclaration = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/plugins/shared-form/declaration?workspaceRoot={wsBQuery}", token);
        var wsBFingerprint = wsBDeclaration.GetProperty("fingerprint").GetString()
            ?? throw new InvalidOperationException("Missing global plugin fingerprint.");
        using (var approveGlobal = await client.PostAsJsonAsync(
                   $"/v1/plugins/shared-form/approval?workspaceRoot={wsBQuery}",
                   new { fingerprint = wsBFingerprint },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, approveGlobal.StatusCode);
        }

        // Workspace A materializes one overlay host; its local "shared-form" has a distinct
        // canonical file:// module identity from global "shared-form", so it remains PendingApproval.
        var wsAList = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsAQuery}", token);
        var wsAPlugin = Assert.Single(
            wsAList.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("Workspace A Form", wsAPlugin.GetProperty("form").GetProperty("title").GetString());
        Assert.Equal("PendingApproval", wsAPlugin.GetProperty("approvalState").GetString());
        Assert.Equal(1, pluginHosts.ActiveOverlayHostCount);

        // Approving Workspace A's "shared-form" persists under its canonical file:// module identity
        // in the single global approval store (never creating a per-workspace plugin-approvals.json
        // and never clobbering global "shared-form" under its own file:// identity).
        var wsADeclaration = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/plugins/shared-form/declaration?workspaceRoot={wsAQuery}", token);
        var wsAFingerprint = wsADeclaration.GetProperty("fingerprint").GetString()
            ?? throw new InvalidOperationException("Missing workspace plugin fingerprint.");
        using (var approveWsA = await client.PostAsJsonAsync(
                   $"/v1/plugins/shared-form/approval?workspaceRoot={wsAQuery}",
                   new { fingerprint = wsAFingerprint },
                   token))
        {
            Assert.Equal(HttpStatusCode.OK, approveWsA.StatusCode);
        }
        var globalApprovalsPath = Path.Combine(dataRoot, "plugin-approvals.json");
        Assert.True(File.Exists(globalApprovalsPath));
        Assert.False(File.Exists(Path.Combine(workspaceA.RootPath, WorkspaceHome.StateDirectoryName, "plugin-approvals.json")));
        var savedStore = PluginApprovalStore.Load(globalApprovalsPath, out var loadError);
        Assert.Null(loadError);
        Assert.True(savedStore.TryGet(PluginModuleIdentity.ForLocalDirectory(userSharedDir), out _));
        Assert.True(savedStore.TryGet(PluginModuleIdentity.ForLocalDirectory(wsSharedDir), out _));
        Assert.False(savedStore.TryGet("shared-form", out _));

        var wsAListApproved = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsAQuery}", token);
        var wsAPluginApproved = Assert.Single(
            wsAListApproved.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("Approved", wsAPluginApproved.GetProperty("approvalState").GetString());

        // Global "shared-form" (seen by Workspace B) remains Approved after Workspace A's approval.
        var wsBListStillApproved = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsBQuery}", token);
        var wsBPluginStillApproved = Assert.Single(
            wsBListStillApproved.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("Approved", wsBPluginStillApproved.GetProperty("approvalState").GetString());

        // A third workspace with its own local directory at a different file:// path does NOT
        // inherit Workspace A's local approval, even when the manifest id and contents match.
        var workspaceC = registry.CreateManaged("ws-distinct-local-path");
        var wsCPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(workspaceC.RootPath)).FullName;
        var wsCSharedDir = Directory.CreateDirectory(Path.Combine(wsCPluginsRoot, "shared-form")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsCPluginsRoot, "deno.json"),
            """{"name":"@maieutics/ws-plugins","imports":{"@test/shared-form":"./shared-form/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsCPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsCSharedDir, "deno.json"), """{"name":"@test/shared-form"}""", token);
        await File.WriteAllTextAsync(
            Path.Combine(wsCSharedDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{"ui":"./ui.json"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsCSharedDir, "ui.json"),
            """{"title":"Workspace A Form","fields":[{"name":"q","type":"text"}]}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsCSharedDir, "mod.ts"), "export {};\n", token);

        var wsCQuery = Uri.EscapeDataString(workspaceC.RootPath);
        var wsCList = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsCQuery}", token);
        var wsCPlugin = Assert.Single(
            wsCList.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("PendingApproval", wsCPlugin.GetProperty("approvalState").GetString());

        // Revoking Workspace A's local plugin removes only its file:// record in the global store,
        // leaving Workspace B's global user plugin Approved.
        using (var revokeWsA = await client.DeleteAsync($"/v1/plugins/shared-form/approval?workspaceRoot={wsAQuery}", token))
        {
            Assert.Equal(HttpStatusCode.OK, revokeWsA.StatusCode);
        }
        var wsAListAfterRevoke = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsAQuery}", token);
        var wsAPluginAfterRevoke = Assert.Single(
            wsAListAfterRevoke.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("PendingApproval", wsAPluginAfterRevoke.GetProperty("approvalState").GetString());
        var wsBListAfterRevoke = await client.GetFromJsonAsync<JsonElement>($"/v1/plugins?workspaceRoot={wsBQuery}", token);
        var wsBPluginAfterRevoke = Assert.Single(
            wsBListAfterRevoke.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "shared-form");
        Assert.Equal("Approved", wsBPluginAfterRevoke.GetProperty("approvalState").GetString());

        // Registry packages carry full versioned ES-module identities (jsr:/npm: + exact version)
        // so identical versioned packages share one global approval while different versions stay distinct.
        var npmPkgDir = Directory.CreateDirectory(Path.Combine(area.Path, "npm-pkg")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(npmPkgDir, "package.json"),
            """{"name":"@acme/tool","version":"1.2.3"}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(npmPkgDir, "maieutics.json"),
            """{"entrypoints":{"main":["./mod.ts"]}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(npmPkgDir, "mod.ts"), "export {};\n", token);
        var npmDiagnostics = new List<string>();
        var npmDescriptor = PluginRegistryDiscovery.TryLoadFromPackageDir(
            "@acme/tool", "npm:@acme/tool@1.2.3", npmPkgDir, npmDiagnostics);
        Assert.NotNull(npmDescriptor);
        Assert.Equal("npm:@acme/tool@1.2.3", npmDescriptor.ModuleIdentity);

        // An npm package lacking any resolved version falls back to its canonical local cache
        // directory file:// URL rather than an unpinned version range specifier.
        var unversionedNpmDir = Directory.CreateDirectory(Path.Combine(area.Path, "npm-unversioned")).FullName;
        await File.WriteAllTextAsync(Path.Combine(unversionedNpmDir, "package.json"), """{"name":"@acme/unversioned"}""", token);
        await File.WriteAllTextAsync(Path.Combine(unversionedNpmDir, "maieutics.json"), """{"entrypoints":{"main":["./mod.ts"]}}""", token);
        await File.WriteAllTextAsync(Path.Combine(unversionedNpmDir, "mod.ts"), "export {};\n", token);
        var unversionedNpm = PluginRegistryDiscovery.TryLoadFromPackageDir(
            "@acme/unversioned", "npm:@acme/unversioned@^1.0.0", unversionedNpmDir, npmDiagnostics);
        Assert.NotNull(unversionedNpm);
        Assert.Equal(PluginModuleIdentity.ForLocalDirectory(unversionedNpmDir), unversionedNpm.ModuleIdentity);

        var jsrCacheDir = Directory.CreateDirectory(Path.Combine(area.Path, "jsr-pkg")).FullName;
        var jsrDenoPath = Path.Combine(jsrCacheDir, "deno.json");
        var jsrManifestPath = Path.Combine(jsrCacheDir, "maieutics.json");
        await File.WriteAllTextAsync(jsrDenoPath, """{"name":"@acme/jsr-tool","version":"2.0.1"}""", token);
        await File.WriteAllTextAsync(jsrManifestPath, """{"entrypoints":{"main":["./mod.ts"]}}""", token);
        var jsrDiagnostics = new List<string>();
        var jsrDescriptor = await PluginRegistryDiscovery.TryLoadJsrAsync(
            "@acme/jsr-tool",
            "jsr:@acme/jsr-tool@2.0.1",
            "deno",
            (url, _) => Task.FromResult<string?>(url.EndsWith("/deno.json", StringComparison.Ordinal) ? jsrDenoPath : jsrManifestPath),
            jsrDiagnostics,
            token);
        Assert.NotNull(jsrDescriptor);
        Assert.Equal("jsr:@acme/jsr-tool@2.0.1", jsrDescriptor.ModuleIdentity);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceSkillCatalogOverridesGlobalPluginSkillsPerWorkspace()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("workspace-skill-overlay");
        var dataRoot = Directory.CreateDirectory(Path.Combine(area.Path, "data")).FullName;
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var registry = new WorkspaceRegistry(paths);
        registry.Initialize();
        var workspaceA = registry.CreateManaged("skill-a");
        var workspaceB = registry.CreateManaged("skill-b");

        var globalSkillDir = Directory.CreateDirectory(Path.Combine(area.Path, "global-skills", "alpha")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(globalSkillDir, "SKILL.md"),
            "---\nname: alpha\ndescription: Global skill.\n---\nGlobal body.\n",
            token);
        var wsSkillDir = Directory.CreateDirectory(Path.Combine(area.Path, "ws-skills", "beta")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsSkillDir, "SKILL.md"),
            "---\nname: beta\ndescription: Workspace override skill.\n---\nWorkspace body.\n",
            token);

        await using var catalogs = new WorkspaceSkillCatalogRegistry(
            new SkillsOptions { Enabled = true },
            TestApplicationPaths.Default,
            TestApplicationPaths.BundledAssets,
            TimeProvider.System,
            NullLogger<SkillCatalog>.Instance);

        var globalSkill = new SkillDescriptor("alpha", "Global skill.", SkillSource.PluginDeclared, globalSkillDir, Path.Combine(globalSkillDir, "SKILL.md"));
        var wsSkill = new SkillDescriptor("beta", "Workspace override skill.", SkillSource.PluginDeclared, wsSkillDir, Path.Combine(wsSkillDir, "SKILL.md"));
        catalogs.UpdatePluginSkillContribution("shared-plugin", [globalSkill], ownerWorkspaceRoot: null);
        catalogs.UpdatePluginSkillContribution("shared-plugin", [wsSkill], ownerWorkspaceRoot: workspaceA.RootPath);

        var skillsA = catalogs.GetCatalog(workspaceA.RootPath).Current.Skills;
        var skillsB = catalogs.GetCatalog(workspaceB.RootPath).Current.Skills;
        Assert.Contains(skillsA, static s => s.Name == "beta");
        Assert.DoesNotContain(skillsA, static s => s.Name == "alpha");
        Assert.Contains(skillsB, static s => s.Name == "alpha");
        Assert.DoesNotContain(skillsB, static s => s.Name == "beta");

        // Removing the workspace override restores the inherited global skill for Workspace A.
        catalogs.RemovePluginSkillContribution("shared-plugin", workspaceA.RootPath);
        var restoredA = catalogs.GetCatalog(workspaceA.RootPath).Current.Skills;
        Assert.Contains(restoredA, static s => s.Name == "alpha");
        Assert.DoesNotContain(restoredA, static s => s.Name == "beta");
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceOverlayBuildConfigIsolatesStorageAndSuppressesGlobalTriggers()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("workspace-overlay-build-config");
        var globalDataRoot = Path.Combine(area.Path, "global-plugin-data");
        var wsDataRoot = Path.Combine(area.Path, "ws-plugin-data");
        var wsRoot = Directory.CreateDirectory(Path.Combine(area.Path, "ws-a")).FullName;
        var wsPluginsRoot = Directory.CreateDirectory(Path.Combine(wsRoot, ".maieutics", "plugins")).FullName;
        var userPluginsRoot = Directory.CreateDirectory(Path.Combine(area.Path, "user-plugins")).FullName;

        var overlayConfig = new PluginHostOverlayConfig(
            wsRoot,
            wsPluginsRoot,
            wsDataRoot,
            Channel.CreateUnbounded<PluginCapabilityInvocation>().Writer,
            static _ => true,
            static (_, _) => { },
            static () => { },
            static (_, _) => { });
        await using var overlayHost = new PluginHostManager(
            userPluginsRoot,
            globalDataRoot,
            TestApplicationPaths.CreateControlSocketPath(),
            new DenoReplOptions { Executable = "deno" },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            TimeProvider.System,
            overlay: overlayConfig);

        var userTrigger = new PluginTrigger("user-watch", "watch", PluginTriggerAction.Event, [Path.Combine(area.Path, "a.txt")], null, null, null);
        var wsTrigger = new PluginTrigger("ws-watch", "watch", PluginTriggerAction.Event, [Path.Combine(wsRoot, "b.txt")], null, null, null);
        var emptyPermissions = new PluginPermissionGrants(
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []),
            new PluginPermissionGrant(false, []));
        var userDescriptor = new PluginDescriptor(
            "builtin:global-helper",
            "@maieutics/global-helper",
            userPluginsRoot,
            [],
            emptyPermissions,
            "auto",
            [],
            [],
            [],
            [],
            [],
            [],
            [userTrigger],
            [],
            false)
        {
            IsBuiltIn = true,
            Scope = PluginScope.BuiltIn
        };
        var wsDescriptor = new PluginDescriptor(
            "ws-helper",
            "@ws/helper",
            wsPluginsRoot,
            [],
            emptyPermissions,
            "auto",
            [],
            [],
            [],
            [],
            [],
            [],
            [wsTrigger],
            [],
            false)
        {
            Scope = PluginScope.Workspace,
            WorkspaceRoot = wsRoot
        };

        var config = overlayHost.BuildConfig([userDescriptor, wsDescriptor]);
        Assert.Equal(wsDataRoot, config.StorageDataRoot);
        var builtInEntry = Assert.Single(config.Plugins, static p => p.Id == "builtin:global-helper");
        var wsEntry = Assert.Single(config.Plugins, static p => p.Id == "ws-helper");

        // Every plugin in an overlay host writes into the workspace's isolated storage root,
        // and inherited BuiltIn/User triggers are suppressed so global triggers do not duplicate.
        Assert.NotNull(builtInEntry.Storage);
        Assert.StartsWith(WorkspacePaths.Normalize(wsDataRoot), WorkspacePaths.Normalize(builtInEntry.Storage.DataDir), WorkspacePaths.PathComparison);
        Assert.Empty(builtInEntry.Triggers ?? []);
        Assert.NotNull(wsEntry.Storage);
        Assert.StartsWith(WorkspacePaths.Normalize(wsDataRoot), WorkspacePaths.Normalize(wsEntry.Storage.DataDir), WorkspacePaths.PathComparison);
        Assert.Single(wsEntry.Triggers ?? []);
        Assert.False(token.IsCancellationRequested);
    }

    [Fact(Timeout = 90_000)]
    public async Task WorkspaceOverlayNegativelyCachesBrokenManifestsAndCapturesOnManagement()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        await using var area = TempArea.Create("workspace-overlay-broken-manifest");
        var dataRoot = Path.Combine(area.Path, "data");
        var pluginsRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "plugins")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "deno.json"),
            """{"name":"@maieutics/plugins","version":"0.1.0","imports":{"@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);

        var configPath = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configPath, """{"Maieutics":{}}""", token);
        var discoveryPath = Path.Combine(area.Path, "discovery.json");

        await using var host = MaieuticsHost.CreateApplication(
            [
                "--config", configPath,
                "--frontend-discovery", discoveryPath,
                "--Maieutics:DataRoot", dataRoot,
                "--plugins-dir", pluginsRoot
            ],
            builder =>
            {
                var existing = builder.Services
                    .Last(static descriptor => descriptor.ServiceType == typeof(PluginHostOptions))
                    .ImplementationInstance as PluginHostOptions
                    ?? throw new InvalidOperationException("Missing PluginHostOptions.");
                builder.Services.AddSingleton(existing with
                {
                    IncludeBuiltInPlugins = false
                });
            });
        await host.StartAsync(token);

        var registry = host.Services.GetRequiredService<WorkspaceRegistry>();
        var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
        var workspace = registry.CreateManaged("ws-broken-then-fixed");
        var wsPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(workspace.RootPath)).FullName;
        var manifestPath = Path.Combine(wsPluginsRoot, "maieutics.json");
        await File.WriteAllTextAsync(manifestPath, "{ invalid json", token);

        // Broken workspace manifest yields no enabled workspace plugins: overlay retires and
        // stays negatively cached across repeated calls instead of thrashing.
        var firstHost = await pluginHosts.EnsureWorkspaceHostReadyAsync(workspace.RootPath, token);
        Assert.Same(pluginHosts, firstHost);
        Assert.Equal(0, pluginHosts.ActiveOverlayHostCount);
        var secondHost = await pluginHosts.EnsureWorkspaceHostReadyAsync(workspace.RootPath, token);
        Assert.Same(pluginHosts, secondHost);
        Assert.Equal(0, pluginHosts.ActiveOverlayHostCount);

        // Once the manifest is fixed on disk, GET /v1/agent/sessions/{id}/management lazily
        // materializes the overlay host and surfaces the workspace plugin on the first snapshot.
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "deno.json"),
            """{"name":"@ws/recovered"}""",
            token);
        await File.WriteAllTextAsync(
            manifestPath,
            """{"isolation":"auto","entrypoints":{"ui":"./ui.json"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "ui.json"),
            """{"title":"Recovered Form","fields":[{"name":"q","type":"text"}]}""",
            token);

        var discovery = await FrontendDiscoveryFile.ReadAsync(discoveryPath, TimeSpan.FromSeconds(20), token);
        var baseUrl = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL.");
        var bearer = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token.");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        var session = await CreateSessionAsync(client, new { workspaceRoot = workspace.RootPath }, token);
        var management = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{session.Id}/management", token);
        Assert.Equal(1, pluginHosts.ActiveOverlayHostCount);
        var recoveredPlugin = Assert.Single(
            management.GetProperty("plugins").EnumerateArray(),
            static p => p.GetProperty("id").GetString() == "plugins");
        Assert.Equal("workspace", recoveredPlugin.GetProperty("scope").GetString());
        Assert.Equal(workspace.RootPath, recoveredPlugin.GetProperty("workspaceRoot").GetString());

        var wsDep = registry.CreateManaged("ws-missing-global-dep");
        var wsDepPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(wsDep.RootPath)).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsDepPluginsRoot, "deno.json"),
            """{"name":"@ws/dep-consumer"}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsDepPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","dependencies":["late-global-base"],"entrypoints":{}}""",
            token);

        // Excluded due to missing global dependency: retired and negatively cached.
        Assert.Same(pluginHosts, await pluginHosts.EnsureWorkspaceHostReadyAsync(wsDep.RootPath, token));
        Assert.Equal(1, pluginHosts.ActiveOverlayHostCount);

        // Adding the missing global dependency in the user plugins root triggers the real global
        // plugin watcher restart (incrementing the global generation inside ReconcileDescriptorsLock)
        // and invalidates the negative cache without modifying any workspace file.
        var restarted = pluginHosts.RegistryChangesReplaced;
        var lateGlobalDir = Directory.CreateDirectory(Path.Combine(pluginsRoot, "late-global-base")).FullName;
        await File.WriteAllTextAsync(Path.Combine(lateGlobalDir, "deno.json"), """{"name":"@test/late-global-base"}""", token);
        await File.WriteAllTextAsync(Path.Combine(lateGlobalDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(lateGlobalDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "deno.json"),
            """{"name":"@maieutics/plugins","version":"0.1.0","imports":{"@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3","@test/late-global-base":"./late-global-base/mod.ts"}}""",
            token);

        await restarted.WaitAsync(token);
        await pluginHosts.WaitUntilReadyAsync(token);

        // Immediately after a global restart, synchronous views never expose an unready empty
        // overlay (they fall back cleanly to the ready global host until the restored overlay
        // finishes starting), while untouched workspaces remain lazy.
        Assert.Equal(1, pluginHosts.ActiveOverlayHostCount);
        var immediateSyncStatus = pluginHosts.ForWorkspace(workspace.RootPath).GetStatus();
        Assert.True(immediateSyncStatus.PluginCount > 0);
        Assert.NotEmpty(pluginHosts.ForWorkspace(workspace.RootPath).ListPluginApprovals());

        // Existing workspaces stay bound to their restored overlay host once ready.
        var rematerialized = await pluginHosts.EnsureWorkspaceHostReadyAsync(workspace.RootPath, token);
        Assert.NotSame(pluginHosts, rematerialized);
        Assert.True(rematerialized.IsReady);
        Assert.Same(rematerialized, pluginHosts.TryGetActiveOverlay(workspace.RootPath));
        Assert.Contains(
            pluginHosts.ForWorkspace(workspace.RootPath).ListPluginApprovals(),
            static p => p is { PluginId: "plugins", Scope: PluginScope.Workspace });

        var materialized = await pluginHosts.EnsureWorkspaceHostReadyAsync(wsDep.RootPath, token);
        Assert.NotSame(pluginHosts, materialized);
        Assert.Equal(2, pluginHosts.ActiveOverlayHostCount);

        // Approve the workspace plugin, then verify toggling workspace plugin enablement refreshes
        // the active overlay and bumps root GenerationEpoch so turn-preparation caches observe it.
        await pluginHosts.ForWorkspace(workspace.RootPath).ApproveAsync("plugins", token);
        Assert.NotNull(rematerialized.FindActiveDescriptor("plugins"));

        var epochBeforeToggle = pluginHosts.GenerationEpoch;
        pluginHosts.ForWorkspace(workspace.RootPath).SetContributionsEnabled(false);
        Assert.True(pluginHosts.GenerationEpoch > epochBeforeToggle);
        Assert.False(pluginHosts.ForWorkspace(workspace.RootPath).IsContributionsEnabled);
        Assert.Null(rematerialized.FindActiveDescriptor("plugins"));

        var epochBeforeReenable = pluginHosts.GenerationEpoch;
        pluginHosts.ForWorkspace(workspace.RootPath).SetContributionsEnabled(true);
        Assert.True(pluginHosts.GenerationEpoch > epochBeforeReenable);
        Assert.True(pluginHosts.ForWorkspace(workspace.RootPath).IsContributionsEnabled);
        Assert.NotNull(rematerialized.FindActiveDescriptor("plugins"));

        // Creating an existing empty plugins/nested/ subdirectory before writing a manifest inside
        // it must not get stuck behind a stale absent-directory cache.
        var wsNested = registry.CreateManaged("ws-nested-dir-later");
        var wsNestedPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(wsNested.RootPath)).FullName;
        var wsNestedChildDir = Directory.CreateDirectory(Path.Combine(wsNestedPluginsRoot, "child")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsNestedPluginsRoot, "deno.json"),
            """{"name":"@ws/nested-root","imports":{"@ws/child":"./child/mod.ts"}}""",
            token);
        Assert.Same(pluginHosts, await pluginHosts.EnsureWorkspaceHostReadyAsync(wsNested.RootPath, token));

        await File.WriteAllTextAsync(Path.Combine(wsNestedChildDir, "deno.json"), """{"name":"@ws/child"}""", token);
        await File.WriteAllTextAsync(Path.Combine(wsNestedChildDir, "maieutics.json"), """{"isolation":"auto","entrypoints":{}}""", token);
        await File.WriteAllTextAsync(Path.Combine(wsNestedChildDir, "mod.ts"), "export {};\n", token);
        var nestedHost = await pluginHosts.EnsureWorkspaceHostReadyAsync(wsNested.RootPath, token);
        Assert.NotSame(pluginHosts, nestedHost);
        Assert.Equal(3, pluginHosts.ActiveOverlayHostCount);

        // GET /v1/skills lazily materializes a workspace overlay and returns approved workspace
        // plugin skills on the very first request without requiring a prior management/session call.
        var wsSkills = registry.CreateManaged("ws-skills-first-call");
        var wsSkillsPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(wsSkills.RootPath)).FullName;
        var wsSkillPluginDir = Directory.CreateDirectory(Path.Combine(wsSkillsPluginsRoot, "ws-skill-plugin")).FullName;
        var wsSkillDir = Directory.CreateDirectory(Path.Combine(wsSkillPluginDir, "skills", "ws-first-skill")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsSkillDir, "SKILL.md"),
            "---\nname: ws-first-skill\ndescription: Skill materialized on first /v1/skills call.\n---\nBody.\n",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSkillsPluginsRoot, "deno.json"),
            """{"name":"@ws/skills-root","imports":{"@ws/skill-plugin":"./ws-skill-plugin/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSkillPluginDir, "deno.json"),
            """{"name":"@ws/skill-plugin"}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSkillPluginDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{},"extensions":{"skills":[{"roots":["./skills"]}]}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSkillPluginDir, "mod.ts"), "export {};\n", token);
        Assert.True(PluginManifest.TryLoad(wsSkillPluginDir, out var wsSkillDescriptor, out _));
        var approvalStore = PluginApprovalStore.Load(Path.Combine(dataRoot, "plugin-approvals.json"), out var storeError);
        Assert.Null(storeError);
        approvalStore.Set(
            wsSkillDescriptor.ModuleIdentity,
            new PluginApprovalRecord(
                PluginDeclarationFingerprint.Compute(wsSkillDescriptor),
                wsSkillDescriptor.Name,
                DateTimeOffset.UtcNow,
                wsSkillDescriptor.Permissions));

        var wsSkillsQuery = Uri.EscapeDataString(wsSkills.RootPath);
        var skillsPayload = await client.GetFromJsonAsync<JsonElement>($"/v1/skills?workspaceRoot={wsSkillsQuery}", token);
        Assert.Contains(
            skillsPayload.GetProperty("skills").EnumerateArray(),
            static s => s.GetProperty("name").GetString() == "ws-first-skill");
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceSubPluginHotReloadPreservesMergedUserImports()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var area = TempArea.Create("workspace-subplugin-reload-imports");
        var dataRoot = Path.Combine(area.Path, "data");
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"), null, Path.Combine(area.Path, "tmp"));
        var registry = new WorkspaceRegistry(paths);
        registry.Initialize();
        var workspace = registry.CreateManaged("ws-sub-reload");

        var userPluginsRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "plugins")).FullName;
        var userSubDir = Directory.CreateDirectory(Path.Combine(userPluginsRoot, "shared-sub")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(userPluginsRoot, "deno.json"),
            """{"name":"@maieutics/plugins","imports":{"@user/shared-sub":"./shared-sub/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(userPluginsRoot, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(userSubDir, "deno.json"),
            """{"name":"@shared/sub","imports":{"@user/helper":"./helper.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(userSubDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(userSubDir, "mod.ts"), "export {};\n", token);
        await File.WriteAllTextAsync(Path.Combine(userSubDir, "helper.ts"), "export const u = 1;\n", token);

        var wsPluginsRoot = Directory.CreateDirectory(registry.GetPluginsRootPath(workspace.RootPath)).FullName;
        var wsSubDir = Directory.CreateDirectory(Path.Combine(wsPluginsRoot, "shared-sub")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(wsPluginsRoot, "deno.json"),
            """{"name":"@ws/plugins","imports":{"@ws/shared-sub":"./shared-sub/mod.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSubDir, "deno.json"),
            """{"name":"@shared/sub","imports":{"@ws/extra":"./extra.ts"}}""",
            token);
        await File.WriteAllTextAsync(
            Path.Combine(wsSubDir, "maieutics.json"),
            """{"isolation":"auto","entrypoints":{}}""",
            token);
        await File.WriteAllTextAsync(Path.Combine(wsSubDir, "mod.ts"), "export const v = 1;\n", token);
        await File.WriteAllTextAsync(Path.Combine(wsSubDir, "extra.ts"), "export const w = 2;\n", token);

        var approvalsPath = PluginApprovalSeeds.SeedPlugins(userPluginsRoot, userSubDir, wsSubDir);
        await using var pluginHosts = new PluginHostManager(
            userPluginsRoot,
            Path.Combine(dataRoot, "plugin-data"),
            TestApplicationPaths.CreateControlSocketPath(),
            new DenoReplOptions { Executable = "deno" },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            TimeProvider.System,
            pluginApprovalsPath: approvalsPath,
            includeBuiltInPlugins: false,
            workspaceRegistry: registry);
        await pluginHosts.StartAsync(token);
        await pluginHosts.WaitUntilReadyAsync(token);

        var overlay = await pluginHosts.EnsureWorkspaceHostReadyAsync(workspace.RootPath, token);
        Assert.NotSame(pluginHosts, overlay);

        var initialDescriptor = overlay.FindActiveDescriptor("shared-sub");
        Assert.NotNull(initialDescriptor);
        Assert.Equal(PluginScope.Workspace, initialDescriptor.Scope);
        Assert.Contains(initialDescriptor.Imports, static entry => entry.Key == "@user/helper");
        Assert.Contains(initialDescriptor.Imports, static entry => entry.Key == "@ws/extra");

        // Trigger an in-process watched reload of the non-root workspace sub-plugin and verify
        // its overlaid User-layer imports remain merged identically to initial discovery.
        var reloadApplied = overlay.ReloadApplied;
        await File.WriteAllTextAsync(Path.Combine(wsSubDir, "mod.ts"), "export const v = 2;\n", token);
        await reloadApplied.WaitAsync(token);

        var reloadedDescriptor = overlay.FindActiveDescriptor("shared-sub");
        Assert.NotNull(reloadedDescriptor);
        Assert.Equal(PluginScope.Workspace, reloadedDescriptor.Scope);
        Assert.Contains(reloadedDescriptor.Imports, static entry => entry.Key == "@user/helper");
        Assert.Contains(reloadedDescriptor.Imports, static entry => entry.Key == "@ws/extra");
        Assert.True(PluginImportMerger.SameMapping(initialDescriptor.Imports, reloadedDescriptor.Imports));
    }

    private sealed class ScopedTestPermissionLayers(
        SessionWorkspaceRouter workspaces,
        WorkspacePermissionProfileStore profiles,
        PermissionOverrideRegistry overrides) : IPermissionLayerSource
    {
        public PermissionLayer? AppDefaults => null;
        public PermissionLayer? WorkspaceProfile => null;
        public PermissionLayer? GetWorkspaceProfile(AgentSessionId? sessionId) =>
            workspaces.TryResolve(sessionId) is { } workspace
                ? profiles.GetProfile(workspace.RootPath)
                : null;
        public PermissionLayer? GetWorkspaceProfileForRoot(string root) => profiles.GetProfile(root);
        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => overrides.TryGet(sessionId);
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
