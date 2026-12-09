using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Workspace instruction discovery: root and project instruction files are injected;
/// nested directory instructions are read on demand and stay bounded.</summary>
public sealed class WorkspaceInstructionsTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    [Fact(Timeout = 30_000)]
    public async Task ComposeInjectsTheWorkspaceRootInstructionFile()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "AGENTS.md"),
            "Always run the focused tests first.\n",
            TestContext.Current.CancellationToken);
        var instructions = new WorkspaceInstructions(Workspace.Create(_workspace.Path, _workspace.Path));

        var sections = await instructions.ComposeAsync(TestContext.Current.CancellationToken);

        var section = Assert.Single(sections);
        Assert.Contains("workspace root", section);
        Assert.Contains("Always run the focused tests first.", section);
        Assert.Contains("protected instruction surfaces", section);
    }

    [Fact(Timeout = 30_000)]
    public async Task NestedInstructionsReadTheDirectoryChainOnDemand()
    {
        var source = Path.Combine(_workspace.Path, "src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "AGENTS.md"), "root rules\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(source, "AGENTS.md"), "source rules\n",
            TestContext.Current.CancellationToken);
        var instructions = new WorkspaceInstructions(Workspace.Create(_workspace.Path, _workspace.Path));

        var result = await InvokeAsync(instructions, """{"uri":"workspace://local/src"}""");

        Assert.False(result.Truncated);
        Assert.Equal(2, result.Files.Length);
        Assert.Equal("workspace://local/AGENTS.md", result.Files[0].Uri);
        Assert.Contains("root rules", result.Files[0].Text);
        Assert.Equal("workspace://local/src/AGENTS.md", result.Files[1].Uri);
        Assert.Contains("source rules", result.Files[1].Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task ComposeSkipsWithheldAndMissingProjectLinks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(project, "AGENTS.md"), "linked rules\n", cancellationToken);
        var home = WorkspaceHome.Ensure(_workspace.Path, _workspace.Path);
        _ = Workspace.Create(home).OpenLink(project, "linked");

        // A different project now occupies the registered path, so the link's health is
        // IdentityChanged and the managed link is withheld.
        var replacement = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "replacement")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(replacement, "AGENTS.md"), "foreign rules\n", cancellationToken);
        await TempArea.DeleteAsync(project, cancellationToken);
        Directory.Move(replacement, project);

        var remounted = WorkspaceHome.Ensure(_workspace.Path, _workspace.Path);
        var withheld = Workspace.Create(remounted);
        var withheldLinks = withheld.Capture().Links ?? throw new InvalidOperationException("missing links");
        Assert.Equal(WorkspaceLinkState.IdentityChanged, withheldLinks.HealthByName["linked"].State);

        // Reconstitute the physical managed hop: an unfiltered walk would resolve it and
        // either read the foreign AGENTS.md or fail with an identity-changed exception.
        var linkPath = Path.Combine(remounted.ProjectsRoot, "linked");
        ManagedWorkspaceLink.Delete(linkPath);
        ManagedWorkspaceLink.Create(linkPath, project);

        var withheldSections = await new WorkspaceInstructions(withheld).ComposeAsync(cancellationToken);
        Assert.DoesNotContain(withheldSections,
            section => section.Contains("foreign rules", StringComparison.Ordinal));
        Assert.DoesNotContain(withheldSections,
            section => section.Contains("linked rules", StringComparison.Ordinal));

        await TempArea.DeleteAsync(project, cancellationToken);
        var missing = Workspace.Create(WorkspaceHome.Ensure(_workspace.Path, _workspace.Path));
        var missingLinks = missing.Capture().Links ?? throw new InvalidOperationException("missing links");
        Assert.Equal(WorkspaceLinkState.TargetMissing, missingLinks.HealthByName["linked"].State);

        var missingSections = await new WorkspaceInstructions(missing).ComposeAsync(cancellationToken);
        Assert.Empty(missingSections);
    }

    [Fact(Timeout = 30_000)]
    public async Task ComposeTreatsAProjectWhoseIdentityChangedAfterTheSnapshotAsAbsent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var project = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "project")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(project, "AGENTS.md"), "linked rules\n", cancellationToken);
        var workspace = Workspace.Create(WorkspaceHome.Ensure(_workspace.Path, _workspace.Path));
        _ = workspace.OpenLink(project, "linked");

        // Replace the registered directory without remounting: the snapshot still reports a
        // verified link, so the read itself must fail closed instead of failing the turn.
        var replacement = Directory.CreateDirectory(Path.Combine(_workspace.ParentPath, "replacement")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(replacement, "AGENTS.md"), "foreign rules\n", cancellationToken);
        await TempArea.DeleteAsync(project, cancellationToken);
        Directory.Move(replacement, project);

        var sections = await new WorkspaceInstructions(workspace).ComposeAsync(cancellationToken);
        Assert.DoesNotContain(sections, section => section.Contains("foreign rules", StringComparison.Ordinal));
        Assert.DoesNotContain(sections, section => section.Contains("linked rules", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task AMissingDirectoryIsARecoverableToolFailure()
    {
        var instructions = new WorkspaceInstructions(Workspace.Create(_workspace.Path, _workspace.Path));

        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(
            () => InvokeAsync(instructions, """{"uri":"workspace://local/missing"}"""));
        _ = TestContext.Current.CancellationToken;

        Assert.Equal("instructions_path_not_found", failure.Code);
    }

    private static async Task<WorkspaceInstructionsResult> InvokeAsync(
        WorkspaceInstructions instructions,
        string json)
    {
        var function = Assert.Single(instructions.Functions);
        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? [];
        var result = await function.InvokeAsync(
            new AIFunctionArguments(arguments),
            TestContext.Current.CancellationToken);
        var element = Assert.IsType<JsonElement>(result);
        return JsonSerializer.Deserialize<WorkspaceInstructionsResult>(
                   element.GetRawText(),
                   new JsonSerializerOptions(JsonSerializerDefaults.Web))
               ?? throw new InvalidOperationException("Empty instructions result.");
    }
}
