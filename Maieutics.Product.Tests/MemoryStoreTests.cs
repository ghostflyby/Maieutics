using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Memory;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Persistent memory: scoped notes survive a reload, feed the prompt section, and are
/// readable as <c>memory://</c> resources.</summary>
public sealed class MemoryStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "maieutics-memory-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void ScopedNotesPersistAndComposeThePromptSection()
    {
        var path = Path.Combine(_directory, "memory.json");
        var store = new MemoryStore(path, () => "/repos/alpha");

        var user = store.Write(MemoryScope.User, null, "Prefer focused tests.");
        var project = store.Write(MemoryScope.Project, null, "The API lives under src/Api.");
        Assert.Single(store.List(MemoryScope.User));
        Assert.Single(store.List(MemoryScope.Project));
        Assert.Equal(project.Id, store.List(MemoryScope.Project)[0].Id);

        var reloaded = new MemoryStore(path, () => "/repos/alpha");
        Assert.Equal(user.Id, reloaded.List(MemoryScope.User)[0].Id);
        var section = reloaded.ComposePromptSection();
        Assert.Contains("Prefer focused tests.", section);
        Assert.Contains("The API lives under src/Api.", section);
        Assert.Contains("[project:", section);

        var updated = reloaded.Write(MemoryScope.Project, project.Id, "The API lives under src/Api2.");
        Assert.Equal(project.CreatedAt, updated.CreatedAt);
        Assert.Equal("The API lives under src/Api2.", reloaded.Find(MemoryScope.Project, project.Id)?.Text);
        Assert.True(reloaded.Delete(MemoryScope.Project, project.Id));
        Assert.Null(reloaded.Find(MemoryScope.Project, project.Id));
        Assert.Empty(reloaded.List(MemoryScope.Project));
    }

    [Fact]
    public void ProjectNotesDoNotBleedIntoAnotherWorkspace()
    {
        var path = Path.Combine(_directory, "memory.json");
        var project = new MemoryStore(path, () => "/repos/alpha");
        project.Write(MemoryScope.Project, null, "alpha-only note");
        project.Write(MemoryScope.User, null, "user-wide note");

        var other = new MemoryStore(path, () => "/repos/beta");
        Assert.Empty(other.List(MemoryScope.Project));
        Assert.Single(other.List(MemoryScope.User));
    }

    [Fact(Timeout = 30_000)]
    public async Task MemoryResourcesReadScopedNotesAndListTheCatalog()
    {
        var store = new MemoryStore(Path.Combine(_directory, "memory.json"), () => "/repos/alpha");
        var note = store.Write(MemoryScope.User, null, "remember this");
        var provider = new MemoryResourceProvider(store);

        var read = await provider.ReadAsync(
            $"memory://user/{note.Id}",
            new ResourceReadRequest(1_024),
            TestContext.Current.CancellationToken);
        using var reader = new StreamReader(read.Content);
        Assert.Equal("remember this", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.StartsWith("text/plain", read.MimeType);

        var catalog = await provider.ListAsync(TestContext.Current.CancellationToken);
        Assert.Single(catalog);
        Assert.Equal($"memory://user/{note.Id}", catalog[0].Uri);
    }

    [Fact(Timeout = 30_000)]
    public async Task MemoryToolsWriteListAndDeleteNotes()
    {
        var store = new MemoryStore(Path.Combine(_directory, "memory.json"), () => "/repos/alpha");
        var functions = new MemoryFunctions(store).Functions;
        var write = functions.Single(static function => function.Name == "memory_write");
        var written = await write.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["scope"] = "project",
                ["text"] = "Use xUnit v3."
            }),
            TestContext.Current.CancellationToken);
        var writtenResult = JsonSerializer.Deserialize<MemoryWriteResult>(
            Assert.IsType<JsonElement>(written).GetRawText(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (writtenResult is null) throw new InvalidOperationException("The write tool returned no note.");
        var note = writtenResult.Note;
        Assert.Equal("project", note.Scope);

        var list = functions.Single(static function => function.Name == "memory_list");
        var listed = await list.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>()),
            TestContext.Current.CancellationToken);
        var snapshot = JsonSerializer.Deserialize<MemoryListView>(
            Assert.IsType<JsonElement>(listed).GetRawText(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (snapshot is null) throw new InvalidOperationException("The list tool returned no snapshot.");
        Assert.Single(snapshot.Notes);

        var delete = functions.Single(static function => function.Name == "memory_delete");
        var deleted = await delete.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["scope"] = "project",
                ["id"] = note.Id
            }),
            TestContext.Current.CancellationToken);
        var outcome = JsonSerializer.Deserialize<MemoryDeleteResult>(
            Assert.IsType<JsonElement>(deleted).GetRawText(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (outcome is null) throw new InvalidOperationException("The delete tool returned no outcome.");
        Assert.True(outcome.Deleted);
        Assert.Empty(store.List(MemoryScope.Project));
    }

    [Fact(Timeout = 30_000)]
    public async Task AnInvalidScopeIsARecoverableToolFailure()
    {
        var store = new MemoryStore(Path.Combine(_directory, "memory.json"), () => "/repos/alpha");
        var write = new MemoryFunctions(store).Functions.Single(static function => function.Name == "memory_write");

        var failure = await Assert.ThrowsAnyAsync<AgentToolException>(async () =>
        {
            _ = await write.InvokeAsync(
                new AIFunctionArguments(new Dictionary<string, object?>
                {
                    ["scope"] = "global",
                    ["text"] = "note"
                }),
                TestContext.Current.CancellationToken);
        });

        Assert.Equal("memory_scope_invalid", failure.Code);
    }
}
