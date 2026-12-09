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
