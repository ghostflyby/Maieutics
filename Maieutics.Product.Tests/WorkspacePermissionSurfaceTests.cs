using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Web;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>The model-tool surface's permission posture: the workspace-root baseline keeps an
/// unconfigured host exactly as permissive as the kernel's containment always was, while
/// configuration denials subtract uniformly from reads, listings, searches, and writes —
/// including the search scan, which must never surface content from a denied subtree.</summary>
public sealed class WorkspacePermissionSurfaceTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    [Fact(Timeout = 30_000)]
    public async Task AnUnconfiguredPolicyKeepsTheContainmentPosture()
    {
        var functions = CreateFunctions(TestPermissionPolicies.Unconfigured());
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: TestPermissionPolicies.Unconfigured());
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "notes.md"), "hello\n", TestContext.Current.CancellationToken);

        await InvokeAsync(functions.Functions, "read_text", """{"uri":"workspace://local/notes.md"}""");
        await InvokeAsync(functions.Functions, "list_directory", """{"uri":"workspace://local"}""");
        await InvokeAsync(functions.Functions, "search_text", """{"query":"hello"}""");
        await InvokeAsync(edit.Functions, "write_text", """{"uri":"workspace://local/written.md","content":"written"}""");
        Assert.True(File.Exists(Path.Combine(_workspace.Path, "written.md")));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadDenialsBindReadTextAndListing()
    {
        var denied = Path.Combine(_workspace.Path, "secret");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(denied, "key.txt"), "needle\n", TestContext.Current.CancellationToken);
        var functions = CreateFunctions(Denying(PermissionKind.Read, denied));

        var readFailure = await Record.ExceptionAsync(() =>
            InvokeAsync(functions.Functions, "read_text", """{"uri":"workspace://local/secret/key.txt"}"""));
        Assert.Equal("workspace_read_forbidden", Assert.IsType<AgentToolException>(readFailure).Code);

        var listFailure = await Record.ExceptionAsync(() =>
            InvokeAsync(functions.Functions, "list_directory", """{"uri":"workspace://local/secret"}"""));
        Assert.Equal("workspace_read_forbidden", Assert.IsType<AgentToolException>(listFailure).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task SearchSkipsDeniedFilesSoTheirContentCannotLeakThroughMatches()
    {
        var denied = Path.Combine(_workspace.Path, "secret");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "keep.txt"), "needle\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(denied, "leak.txt"), "needle\n", TestContext.Current.CancellationToken);

        var result = (JsonElement)(await InvokeAsync(
            CreateFunctions(Denying(PermissionKind.Read, denied)).Functions,
            "search_text",
            """{"query":"needle"}"""))!;

        var uris = result.GetProperty("matches").EnumerateArray()
            .Select(static match => match.GetProperty("uri").GetString())
            .ToList();
        Assert.Contains("workspace://local/keep.txt", uris);
        Assert.DoesNotContain(
            uris,
            static uri => uri is not null && uri.Contains("secret", StringComparison.Ordinal));
        Assert.True(result.GetProperty("skippedByFilter").GetInt32() >= 1);
    }

    [Fact(Timeout = 30_000)]
    public async Task SearchOnADeniedRootIsForbidden()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var denied = Path.Combine(_workspace.Path, "secret");
        Directory.CreateDirectory(denied);
        var functions = CreateFunctions(Denying(PermissionKind.Read, denied));

        var failure = await Record.ExceptionAsync(() =>
            InvokeAsync(functions.Functions, "search_text", """{"query":"needle","uri":"workspace://local/secret"}"""));

        Assert.Equal("workspace_read_forbidden", Assert.IsType<AgentToolException>(failure).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task WriteDenialsBindWriteTextEditAndPatch()
    {
        var denied = Path.Combine(_workspace.Path, "docs");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(denied, "code.cs"), "int a = 1;\n", TestContext.Current.CancellationToken);
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: Denying(PermissionKind.Write, denied));

        var writeFailure = await Record.ExceptionAsync(() =>
            InvokeAsync(edit.Functions, "write_text", """{"uri":"workspace://local/docs/new.md","content":"x"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(writeFailure).Code);

        var editFailure = await Record.ExceptionAsync(() =>
            InvokeAsync(edit.Functions, "edit_text", """{"uri":"workspace://local/docs/code.cs","oldText":"int a = 1;","newText":"int a = 2;"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(editFailure).Code);

        var patchFailure = await Record.ExceptionAsync(() =>
            InvokeAsync(edit.Functions, "apply_patch", """{"patch":"*** Begin Patch\n*** Update File: docs/code.cs\n@@\n-int a = 1;\n+int a = 2;\n*** End Patch\n"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(patchFailure).Code);
        Assert.Equal("int a = 1;\n", await File.ReadAllTextAsync(Path.Combine(denied, "code.cs"), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 30_000)]
    public async Task ApplyPatchCannotBypassTheInstructionGateThroughUriShapedPaths()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // GatePatchSurface used to feed the full workspace:// URI where a relative path is
        // expected, so ".agents/**" paths escaped the instruction classification; the gate
        // judges the patch-relative path now, like every other write entry point.
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: TestPermissionPolicies.Unconfigured());

        var failure = await Record.ExceptionAsync(() =>
            InvokeAsync(edit.Functions, "apply_patch", """{"patch":"*** Begin Patch\n*** Add File: .agents/skills/x/SKILL.md\n+payload\n*** End Patch\n"}"""));

        Assert.Equal("instructions_write_forbidden", Assert.IsType<AgentToolException>(failure).Code);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, ".agents", "skills", "x", "SKILL.md")));
    }

    [Fact(Timeout = 30_000)]
    public async Task MountedProjectInstructionSurfacesRequireAnExplicitPhysicalAllow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project")).FullName;
        var workspace = CreateLinkedWorkspace(project, "linked");
        const string skillUri = "workspace://local/projects/linked/.agents/skills/x/SKILL.md";
        var skillPath = Path.Combine(project, ".agents", "skills", "x", "SKILL.md");

        var denied = await Record.ExceptionAsync(() => InvokeAsync(
            new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: TestPermissionPolicies.Unconfigured()).Functions,
            "write_text",
            $$"""{"uri":"{{skillUri}}","content":"payload"}"""));
        Assert.Equal("instructions_write_forbidden", Assert.IsType<AgentToolException>(denied).Code);
        Assert.False(File.Exists(skillPath));

        // The instruction gate judges the physical target, so an allow written with the real
        // project path admits the logical projects/<name> spelling too.
        Assert.Equal(skillPath, WorkspacePermissionSurface.PhysicalInstructionPath(
            workspace, "projects/linked/.agents/skills/x/SKILL.md"));
        Assert.Equal(Path.Combine(project, "AGENTS.md"), WorkspacePermissionSurface.PhysicalInstructionPath(
            workspace, "projects/linked/AGENTS.md"));

        var allowed = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: new PermissionPolicyAcquirer(
            () => new FixedLayerSource(new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Instructions] = new() { Allow = [Path.Combine(project, ".agents")] }
                }
            }), new NullVariableSource()));
        await InvokeAsync(
            allowed.Functions,
            "write_text",
            $$"""{"uri":"{{skillUri}}","content":"payload"}""");
        Assert.Equal("payload", await File.ReadAllTextAsync(skillPath, cancellationToken));
    }

    [Fact(Timeout = 30_000)]
    public async Task WithheldLinkTargetsReceiveNoSurfaceGrant()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "marker.txt"), "original project", cancellationToken);
        _ = CreateLinkedWorkspace(project, "linked");

        var replacement = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project-replacement")).FullName;
        await TempArea.DeleteAsync(project, cancellationToken);
        Directory.Move(replacement, project);

        var snapshot = Workspace.Create(WorkspaceHome.Ensure(_workspace.Path, _workspace.Path)).Capture();
        var links = snapshot.Links ?? throw new InvalidOperationException("missing links");
        Assert.Equal(WorkspaceLinkState.IdentityChanged, links.HealthByName["linked"].State);

        var policy = TestPermissionPolicies.Unconfigured()
            .Acquire(WorkspacePermissionSurface.ModelToolBaseline(snapshot, PermissionPreset.WorkspaceWrite));
        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, project));
        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Write, project));

        await TempArea.DeleteAsync(project, cancellationToken);
        var missing = Workspace.Create(WorkspaceHome.Ensure(_workspace.Path, _workspace.Path)).Capture();
        var missingLinks = missing.Links ?? throw new InvalidOperationException("missing links");
        Assert.Equal(WorkspaceLinkState.TargetMissing, missingLinks.HealthByName["linked"].State);
        var missingPolicy = TestPermissionPolicies.Unconfigured()
            .Acquire(WorkspacePermissionSurface.ModelToolBaseline(missing, PermissionPreset.WorkspaceWrite));
        Assert.False(WorkspacePermissionSurface.IsAllowed(missingPolicy, PermissionKind.Read, project));
        Assert.False(WorkspacePermissionSurface.IsAllowed(missingPolicy, PermissionKind.Write, project));
    }

    [Fact(Timeout = 30_000)]
    public void FullAccessBaselineGrantsTheDocumentedNetworkRule()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var snapshot = CreateWorkspace().Capture();
        var fullAccess = TestPermissionPolicies.Unconfigured(PermissionPreset.FullAccess)
            .Acquire(WorkspacePermissionSurface.ModelToolBaseline(snapshot, PermissionPreset.FullAccess));
        var workspaceWrite = TestPermissionPolicies.Unconfigured()
            .Acquire(WorkspacePermissionSurface.ModelToolBaseline(snapshot, PermissionPreset.WorkspaceWrite));

        Assert.True(WebPermissionSurface.IsAllowed(fullAccess, new Uri("https://example.com/")));
        Assert.False(WebPermissionSurface.IsAllowed(workspaceWrite, new Uri("https://example.com/")));
    }

    [Fact(Timeout = 30_000)]
    public void LinkTargetsThatCannotBeLiteralPatternsAreSkipped()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var comma = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project,comma")).FullName;
        var variable = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project-${env.HOME}")).FullName;
        var plain = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project")).FullName;
        var workspace = Workspace.Create(WorkspaceHome.Ensure(_workspace.Path, _workspace.Path));
        workspace.OpenLink(comma, "comma");
        workspace.OpenLink(variable, "token");
        workspace.OpenLink(plain, "plain");

        var policy = TestPermissionPolicies.Unconfigured()
            .Acquire(WorkspacePermissionSurface.ModelToolBaseline(workspace.Capture(), PermissionPreset.WorkspaceWrite));

        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, comma));
        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Write, comma));
        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, variable));
        Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Write, variable));
        Assert.True(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, plain));
        Assert.True(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Write, plain));

        // A directory literally named "${env.HOME}" is never expanded into the real home path.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
            Assert.False(WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, profile));
    }

    [Fact(Timeout = 30_000)]
    public async Task RegisteredProjectLinksAreReadableAndWritableThroughTheManagedHop()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Path.Combine(_workspace.ParentPath, "project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        await File.WriteAllTextAsync(Path.Combine(project, "src", "main.cs"), "needle\n", cancellationToken);
        var workspace = CreateLinkedWorkspace(project, "linked");
        var functions = new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: TestPermissionPolicies.Unconfigured());
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: TestPermissionPolicies.Unconfigured());

        var read = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "read_text", """{"uri":"workspace://local/projects/linked/src/main.cs"}"""));
        Assert.Equal("needle", read.GetProperty("text").GetString());

        var listed = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "list_directory", """{"uri":"workspace://local/projects/linked"}"""));
        Assert.Equal("src", Assert.Single(listed.GetProperty("entries").EnumerateArray()).GetProperty("name").GetString());

        var search = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "search_text",
            """{"query":"needle","uri":"workspace://local/projects/linked"}"""));
        Assert.Equal(
            "workspace://local/projects/linked/src/main.cs",
            Assert.Single(search.GetProperty("matches").EnumerateArray()).GetProperty("uri").GetString());

        await InvokeAsync(edit.Functions, "write_text",
            """{"uri":"workspace://local/projects/linked/written.md","content":"written"}""");
        Assert.Equal("written", await File.ReadAllTextAsync(Path.Combine(project, "written.md"), cancellationToken));

        await InvokeAsync(edit.Functions, "edit_text",
            """{"uri":"workspace://local/projects/linked/src/main.cs","oldText":"needle","newText":"edited"}""");
        Assert.Equal("edited\n", await File.ReadAllTextAsync(Path.Combine(project, "src", "main.cs"), cancellationToken));

        await InvokeAsync(edit.Functions, "apply_patch",
            """{"patch":"*** Begin Patch\n*** Add File: projects/linked/patched.md\n+patched\n*** End Patch\n"}""");
        Assert.Equal("patched\n", await File.ReadAllTextAsync(Path.Combine(project, "patched.md"), cancellationToken));
    }

    [Fact(Timeout = 30_000)]
    public async Task ConfiguredDenialsBindLinkedProjectPaths()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Path.Combine(_workspace.ParentPath, "project");
        var denied = Path.Combine(project, "private");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(denied, "key.txt"), "needle\n", cancellationToken);
        var workspace = CreateLinkedWorkspace(project, "linked");

        var readFailure = await Record.ExceptionAsync(() => InvokeAsync(
            new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: Denying(PermissionKind.Read, denied)).Functions,
            "read_text",
            """{"uri":"workspace://local/projects/linked/private/key.txt"}"""));
        Assert.Equal("workspace_read_forbidden", Assert.IsType<AgentToolException>(readFailure).Code);

        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: Denying(PermissionKind.Write, denied));
        var writeFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "write_text",
            """{"uri":"workspace://local/projects/linked/private/new.md","content":"x"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(writeFailure).Code);

        var patchFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "apply_patch",
            """{"patch":"*** Begin Patch\n*** Update File: projects/linked/private/key.txt\n@@\n-needle\n+changed\n*** End Patch\n"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(patchFailure).Code);
        Assert.Equal("needle\n", await File.ReadAllTextAsync(Path.Combine(denied, "key.txt"), cancellationToken));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadOnlyPresetAllowsReadsThroughTheRootAndMountedLinks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Path.Combine(_workspace.ParentPath, "project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "notes.md"), "needle\n", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(project, "src", "main.cs"), "needle\n", cancellationToken);
        var workspace = CreateLinkedWorkspace(project, "linked");
        var acquirer = TestPermissionPolicies.Unconfigured(PermissionPreset.ReadOnly);
        var functions = new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: acquirer);

        var rootRead = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "read_text", """{"uri":"workspace://local/notes.md"}"""));
        Assert.Equal("needle", rootRead.GetProperty("text").GetString());

        var rootList = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "list_directory", """{"uri":"workspace://local"}"""));
        Assert.Contains(
            rootList.GetProperty("entries").EnumerateArray(),
            static entry => entry.GetProperty("name").GetString() == "notes.md");

        var rootSearch = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "search_text", """{"query":"needle"}"""));
        Assert.Contains(
            rootSearch.GetProperty("matches").EnumerateArray(),
            static match => match.GetProperty("uri").GetString() == "workspace://local/notes.md");

        var linkedRead = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "read_text", """{"uri":"workspace://local/projects/linked/src/main.cs"}"""));
        Assert.Equal("needle", linkedRead.GetProperty("text").GetString());

        var linkedList = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "list_directory", """{"uri":"workspace://local/projects/linked/src"}"""));
        Assert.Equal("main.cs", Assert.Single(linkedList.GetProperty("entries").EnumerateArray()).GetProperty("name").GetString());

        var linkedSearch = Assert.IsType<JsonElement>(await InvokeAsync(
            functions.Functions, "search_text",
            """{"query":"needle","uri":"workspace://local/projects/linked"}"""));
        Assert.Equal(
            "workspace://local/projects/linked/src/main.cs",
            Assert.Single(linkedSearch.GetProperty("matches").EnumerateArray()).GetProperty("uri").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadOnlyPresetDeniesWriteEditAndPatchThroughTheRootAndMountedLinks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Path.Combine(_workspace.ParentPath, "project");
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "code.cs"), "int a = 1;\n", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(project, "linked.cs"), "int a = 1;\n", cancellationToken);
        var workspace = CreateLinkedWorkspace(project, "linked");
        var edit = new WorkspaceEditFunctions(
            SessionWorkspaceRouter.Fixed(workspace), acquirer: TestPermissionPolicies.Unconfigured(PermissionPreset.ReadOnly));

        var writeFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "write_text", """{"uri":"workspace://local/new.md","content":"x"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(writeFailure).Code);

        var editFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "edit_text",
            """{"uri":"workspace://local/code.cs","oldText":"int a = 1;","newText":"int a = 2;"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(editFailure).Code);

        var patchFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "apply_patch",
            """{"patch":"*** Begin Patch\n*** Update File: code.cs\n@@\n-int a = 1;\n+int a = 2;\n*** End Patch\n"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(patchFailure).Code);

        var linkedWriteFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "write_text", """{"uri":"workspace://local/projects/linked/new.md","content":"x"}"""));
        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(linkedWriteFailure).Code);

        Assert.Equal("int a = 1;\n", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "code.cs"), cancellationToken));
        Assert.Equal("int a = 1;\n", await File.ReadAllTextAsync(Path.Combine(project, "linked.cs"), cancellationToken));
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "new.md")));
        Assert.False(File.Exists(Path.Combine(project, "new.md")));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("workspace-write")]
    [InlineData("full-access")]
    public async Task WritablePresetsAllowWriteEditAndPatchThroughTheRootAndMountedLinks(string presetName)
    {
        var preset = PermissionPresets.Parse(presetName);
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Path.Combine(_workspace.ParentPath, "project");
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "code.cs"), "int a = 1;\n", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(project, "linked.cs"), "int a = 1;\n", cancellationToken);
        var workspace = CreateLinkedWorkspace(project, "linked");
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(workspace), acquirer: TestPermissionPolicies.Unconfigured(preset));

        await InvokeAsync(edit.Functions, "write_text",
            """{"uri":"workspace://local/new.md","content":"written"}""");
        Assert.Equal("written", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "new.md"), cancellationToken));

        await InvokeAsync(edit.Functions, "edit_text",
            """{"uri":"workspace://local/code.cs","oldText":"int a = 1;","newText":"int a = 2;"}""");
        Assert.Equal("int a = 2;\n", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "code.cs"), cancellationToken));

        await InvokeAsync(edit.Functions, "write_text",
            """{"uri":"workspace://local/projects/linked/new.md","content":"linked"}""");
        Assert.Equal("linked", await File.ReadAllTextAsync(Path.Combine(project, "new.md"), cancellationToken));

        await InvokeAsync(edit.Functions, "apply_patch",
            """{"patch":"*** Begin Patch\n*** Update File: projects/linked/linked.cs\n@@\n-int a = 1;\n+int a = 2;\n*** End Patch\n"}""");
        Assert.Equal("int a = 2;\n", await File.ReadAllTextAsync(Path.Combine(project, "linked.cs"), cancellationToken));
    }

    [Fact(Timeout = 30_000)]
    public async Task ConfiguredWriteDenialsWinOverTheWorkspaceWritePreset()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var denied = Path.Combine(_workspace.Path, "docs");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(denied, "code.cs"), "int a = 1;\n", cancellationToken);
        var edit = new WorkspaceEditFunctions(
            SessionWorkspaceRouter.Fixed(CreateWorkspace()),
            acquirer: Denying(PermissionKind.Write, denied));

        var writeFailure = await Record.ExceptionAsync(() => InvokeAsync(
            edit.Functions, "write_text", """{"uri":"workspace://local/docs/new.md","content":"x"}"""));

        Assert.Equal("workspace_write_forbidden", Assert.IsType<AgentToolException>(writeFailure).Code);
        Assert.False(File.Exists(Path.Combine(denied, "new.md")));
    }

    private Workspace CreateWorkspace()
    {
        return Workspace.Create(_workspace.Path, _workspace.Path);
    }

    private Workspace CreateLinkedWorkspace(string projectPath, string name)
    {
        var home = WorkspaceHome.Ensure(_workspace.Path, _workspace.Path);
        var workspace = Workspace.Create(home);
        workspace.OpenLink(projectPath, name);
        return workspace;
    }

    [Fact]
    public void DocumentEditsRetainWriteAndInstructionGatesWithoutWritingFiles()
    {
        var denied = Path.Combine(_workspace.Path, "docs");
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: Denying(PermissionKind.Write, denied));
        var arguments = new AIFunctionArguments();
        var write = Assert.Throws<AgentToolException>(() =>
            edit.PrepareDocumentEdit("workspace://local/docs/code.ts", "buffer", "changed", arguments));
        Assert.Equal("workspace_write_forbidden", write.Code);
        Assert.Equal("workspace_write_forbidden", Assert.Throws<AgentToolException>(() =>
            edit.AuthorizeDocumentSave("workspace://local/docs/code.ts", arguments)).Code);
        var instructions = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: TestPermissionPolicies.Unconfigured());
        var instruction = Assert.Throws<AgentToolException>(() =>
            instructions.PrepareDocumentEdit("workspace://local/AGENTS.md", "buffer", "changed", arguments));
        Assert.Equal("instructions_write_forbidden", instruction.Code);
        Assert.Equal("instructions_write_forbidden", Assert.Throws<AgentToolException>(() =>
            instructions.AuthorizeDocumentSave("workspace://local/AGENTS.md", arguments)).Code);
        Assert.False(Directory.Exists(denied));
    }

    [Fact]
    public void DocumentEditsEnforceTheSameWriteSizeBound()
    {
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), maximumWriteBytes: 4);
        var failure = Assert.Throws<AgentToolException>(() =>
            edit.PrepareDocumentEdit("workspace://local/a.ts", "x", "too long", new AIFunctionArguments()));
        Assert.Equal("ide_edit_rejected", failure.Code);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "a.ts")));
    }

    [Fact]
    public void DocumentSaveInstructionPathsAreDecodedExactlyOnce()
    {
        var acquirer = new PermissionPolicyAcquirer(() => new FixedLayerSource(new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Instructions] = new() { Allow = [Path.Combine(_workspace.Path, "literal", "AGENTS.md")] }
            }
        }), new NullVariableSource());
        var edit = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: acquirer);
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(ScriptInvocationContext)] = new ScriptInvocationContext(AgentSessionId.Create().Value.ToString("N"))
            }
        };
        // The physical parent is literally "literal%2f", not "literal/".
        var failure = Assert.Throws<AgentToolException>(() => edit.AuthorizeDocumentSave(
            "workspace://local/literal%252f/AGENTS.md", arguments));
        Assert.Equal("instructions_write_forbidden", failure.Code);
    }

    private WorkspaceFunctions CreateFunctions(PermissionPolicyAcquirer acquirer)
    {
        return new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(CreateWorkspace()), acquirer: acquirer);
    }

    private static async Task<object?> InvokeAsync(
        IReadOnlyList<AIFunction> functions,
        string name,
        string argumentsJson)
    {
        var function = functions.Single(candidate => candidate.Name == name);
        using var document = JsonDocument.Parse(argumentsJson);
        return await function.InvokeAsync(
            new AIFunctionArguments(document.RootElement.EnumerateObject().ToDictionary(
                    static property => property.Name,
                    static property => (object?)property.Value.Clone()))
            {
                Context = new Dictionary<object, object?>
                {
                    [typeof(ScriptInvocationContext)] = new ScriptInvocationContext(
                        AgentSessionId.Create().Value.ToString("N"))
                }
            },
            TestContext.Current.CancellationToken);
    }

    private PermissionPolicyAcquirer Denying(
        PermissionKind kind,
        string directory,
        PermissionPreset preset = PermissionPreset.WorkspaceWrite)
    {
        return new PermissionPolicyAcquirer(
            () => new FixedLayerSource(new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [kind] = new() { Deny = [directory] }
                }
            }),
            new NullVariableSource(),
            () => preset);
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
