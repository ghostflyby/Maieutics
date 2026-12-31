using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class WorkspaceCheckpointTests
{
    [Fact(Timeout = 30_000)]
    public async Task RestoreAcquiresEachSharedDiskGateOnlyOnce()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)));
        var session = AgentSessionId.Create();
        var arguments = ContextArguments(session);

        // More files than the 32 disk gates guarantee a collision for every path hash seed.
        for (var index = 0; index < 33; index++)
            await InvokeAsync(edits, "write_text",
                $$"""{"uri":"workspace://local/file-{{index}}.txt","content":"created"}""", arguments, token);

        var run = AgentToolContext.GetRequired(arguments).RunId;
        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, run));
        Assert.Equal(33, checkpoint.FileCount);
        var restored = await edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, token);
        Assert.True(restored.Summary.Restored);
        Assert.Empty(Directory.EnumerateFiles(workspace.Path, "file-*.txt"));
    }

    [Fact(Timeout = 30_000)]
    public async Task WholeCheckpointRestoresMultiFileTurnAndInspectsItsCombinedDiff()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)));
        var session = AgentSessionId.Create();
        var arguments = ContextArguments(session);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.txt"), "one\n", token);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "b.txt"), "two\n", token);

        await InvokeAsync(edits, "write_text",
            """{"uri":"workspace://local/a.txt","content":"alpha\nbeta\n"}""", arguments, token);
        await InvokeAsync(edits, "write_text",
            """{"uri":"workspace://local/b.txt","content":"gamma\n"}""", arguments, token);
        await InvokeAsync(edits, "edit_text",
            """{"uri":"workspace://local/a.txt","oldText":"beta","newText":"BETA"}""", arguments, token);

        var run = AgentToolContext.GetRequired(arguments).RunId;
        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, run));
        Assert.True(checkpoint.Complete);
        Assert.Equal(2, checkpoint.FileCount);
        var review = edits.Checkpoints.Read(checkpoint.Id);
        Assert.NotNull(review);
        var a = Assert.Single(review.Files, file => file.Path == "a.txt");
        Assert.Contains("-one", a.Diff, StringComparison.Ordinal);
        Assert.Contains("+alpha", a.Diff, StringComparison.Ordinal);
        Assert.Contains("+BETA", a.Diff, StringComparison.Ordinal);

        var restored = await edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, token);

        Assert.True(restored.Summary.Restored);
        Assert.Equal("one\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "a.txt"), token));
        Assert.Equal("two\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "b.txt"), token));
        Assert.All(edits.Changes.Read(session, run), change => Assert.True(change.Reverted));
    }

    [Fact(Timeout = 30_000)]
    public async Task RestoreFailsClosedOnAnyConflictAndLeavesEveryFileUntouched()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)));
        var session = AgentSessionId.Create();
        var arguments = ContextArguments(session);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.txt"), "one\n", token);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "b.txt"), "two\n", token);
        await InvokeAsync(edits, "write_text",
            """{"uri":"workspace://local/a.txt","content":"changed\n"}""", arguments, token);
        await InvokeAsync(edits, "write_text",
            """{"uri":"workspace://local/b.txt","content":"changed\n"}""", arguments, token);

        var run = AgentToolContext.GetRequired(arguments).RunId;
        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, run));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.txt"), "user edit\n", token);

        var conflict = await Assert.ThrowsAsync<WorkspaceException>(() =>
            edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, token));
        Assert.Equal("workspace_checkpoint_conflict", conflict.Code);
        Assert.Equal("user edit\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "a.txt"), token));
        Assert.Equal("changed\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "b.txt"), token));
        Assert.False(Assert.Single(edits.Checkpoints.ReadSummaries(session, run)).Restored);
    }

    [Fact(Timeout = 30_000)]
    public async Task StaleCheckpointRevisionAndCancellationNeverWrite()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)));
        var session = AgentSessionId.Create();
        var arguments = ContextArguments(session);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.txt"), "one\n", token);
        await InvokeAsync(edits, "write_text",
            """{"uri":"workspace://local/a.txt","content":"changed\n"}""", arguments, token);
        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, null));

        var stale = await Assert.ThrowsAsync<WorkspaceException>(() =>
            edits.RestoreCheckpointAsync(session, checkpoint.Id, new string('0', 64), token));
        Assert.Equal("workspace_checkpoint_conflict", stale.Code);
        Assert.Equal("changed\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "a.txt"), token));

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, canceled.Token));
        Assert.Equal("changed\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "a.txt"), token));
    }

    [Fact(Timeout = 30_000)]
    public async Task PersistedCheckpointSurvivesReopenAndRestoresFromTheObjectStore()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(workspace.Path, "state");
        var database = Path.Combine(root, "checkpoints.db");
        var objects = Path.Combine(root, "objects");
        Directory.CreateDirectory(root);
        var session = AgentSessionId.Create();
        var arguments = ContextArguments(session);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.txt"), "one\n", token);

        Guid checkpointId;
        string revision;
        {
            var store = new ObjectStore(objects);
            using var checkpointStore = new WorkspaceCheckpointStore(database, store);
            var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                checkpoints: checkpointStore);
            await InvokeAsync(edits, "write_text",
                """{"uri":"workspace://local/a.txt","content":"changed\n"}""", arguments, token);
            var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, null));
            checkpointId = checkpoint.Id;
            revision = checkpoint.Revision;
        }

        {
            var store = new ObjectStore(objects);
            using var reopened = new WorkspaceCheckpointStore(database, store);
            var review = reopened.Read(checkpointId);
            Assert.NotNull(review);
            Assert.True(review.Summary.Complete);
            Assert.Contains(reopened.GetReferencedObjectIds(),
                id => review.Files.Any(file => file.BeforeSha256 == id));
            var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                checkpoints: reopened);
            _ = await edits.RestoreCheckpointAsync(session, checkpointId, revision, token);
        }

        Assert.Equal("one\n", await File.ReadAllTextAsync(Path.Combine(workspace.Path, "a.txt"), token));
    }

    [Fact(Timeout = 30_000)]
    public void CheckpointFileMetadataSurvivesPersistence()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        using var workspace = TemporaryWorkspace.Create();
        var root = Path.Combine(workspace.Path, "state");
        var database = Path.Combine(root, "checkpoints.db");
        var objects = Path.Combine(root, "objects");
        Directory.CreateDirectory(root);
        var session = AgentSessionId.Create();
        var run = AgentRunId.Create();
        var manyBefore = string.Concat(Enumerable.Range(0, 450).Select(index => $"before {index:D4}\n"));
        var manyAfter = string.Concat(Enumerable.Range(0, 450).Select(index => $"after {index:D4}\n"));
        var longBefore = new string('a', 12_000) + "\n";

        WorkspaceCheckpointCapture Capture(string name, string? before, string after, bool bridged = false) => new(
            Uri: $"workspace://local/{name}",
            Path: name,
            PhysicalPath: Path.Combine(workspace.Path, name),
            WorkspaceVersion: 7,
            Bridged: bridged,
            Before: before is null ? null : Encoding.UTF8.GetBytes(before),
            After: Encoding.UTF8.GetBytes(after),
            Reversible: true);

        void AssertMetadata(WorkspaceCheckpointReview review)
        {
            var modified = Assert.Single(review.Files, file => file.Path == "modified.txt");
            Assert.False(modified.Bridged);
            Assert.NotNull(modified.BeforeSha256);
            Assert.Equal("before\n", modified.BeforePreview);
            Assert.Equal("after\n", modified.AfterPreview);
            Assert.False(modified.DiffTruncated);
            Assert.False(modified.PreviewTruncated);
            Assert.True(modified.CanRestore);

            var bridged = Assert.Single(review.Files, file => file.Path == "bridged-new.txt");
            Assert.True(bridged.Bridged);
            Assert.Null(bridged.BeforeSha256);
            Assert.Equal("", bridged.BeforePreview);
            Assert.Equal("created\n", bridged.AfterPreview);
            Assert.False(bridged.DiffTruncated);
            Assert.False(bridged.PreviewTruncated);
            Assert.True(bridged.CanRestore);

            var many = Assert.Single(review.Files, file => file.Path == "many-lines.txt");
            Assert.False(many.Bridged);
            Assert.NotNull(many.BeforeSha256);
            Assert.True(many.DiffTruncated);
            Assert.False(many.PreviewTruncated);
            Assert.True(many.CanRestore);

            var longPreview = Assert.Single(review.Files, file => file.Path == "long-preview.txt");
            Assert.False(longPreview.Bridged);
            Assert.NotNull(longPreview.BeforeSha256);
            Assert.True(longPreview.DiffTruncated);
            Assert.True(longPreview.PreviewTruncated);
            Assert.True(longPreview.CanRestore);
        }

        WorkspaceCheckpointReview active;
        {
            var store = new ObjectStore(objects);
            using var checkpoints = new WorkspaceCheckpointStore(database, store);
            checkpoints.Capture(session, run, Capture("modified.txt", "before\n", "after\n"));
            checkpoints.Capture(session, run, Capture("bridged-new.txt", null, "created\n", bridged: true));
            checkpoints.Capture(session, run, Capture("many-lines.txt", manyBefore, manyAfter));
            checkpoints.Capture(session, run, Capture("long-preview.txt", longBefore, "short\n"));
            var summary = Assert.Single(checkpoints.ReadSummaries(session, run));
            active = Assert.IsType<WorkspaceCheckpointReview>(checkpoints.Read(summary.Id));
            AssertMetadata(active);
            checkpoints.CompleteRun(session, run);
            var settled = Assert.IsType<WorkspaceCheckpointReview>(checkpoints.Read(summary.Id));
            AssertMetadata(settled);
            Assert.Equal(active.Files.ToArray(), settled.Files.ToArray());
        }

        {
            var store = new ObjectStore(objects);
            using var reopened = new WorkspaceCheckpointStore(database, store);
            var summary = Assert.Single(reopened.ReadSummaries(session, run));
            var persisted = Assert.IsType<WorkspaceCheckpointReview>(reopened.Read(summary.Id));
            AssertMetadata(persisted);
            Assert.Equal(active.Files.ToArray(), persisted.Files.ToArray());
        }
    }

    [Fact(Timeout = 120_000)]
    public void PersistedCheckpointsStayBoundedAcrossReopenAndReload()
    {
        using var workspace = TemporaryWorkspace.Create();
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = Path.Combine(workspace.Path, "state");
        var database = Path.Combine(root, "checkpoints.db");
        var objects = Path.Combine(root, "objects");
        Directory.CreateDirectory(root);
        var session = AgentSessionId.Create();
        var firstRun = AgentRunId.Create();
        var snapshot = Workspace.Create(workspace.Path, workspace.Path).Capture();
        var store = new ObjectStore(objects);

        using (var checkpoints = new WorkspaceCheckpointStore(database, store))
        {
            var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                checkpoints: checkpoints);
            for (var index = 0; index <= WorkspaceCheckpointStore.MaximumCheckpoints + 2; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var run = index == 0 ? firstRun : AgentRunId.Create();
                var name = $"bounded-{index:D4}.txt";
                edits.Changes.Record(ArgumentContext(session, run), snapshot,
                    $"workspace://local/{name}", name, [name],
                    Encoding.UTF8.GetBytes($"before {index}"), Encoding.UTF8.GetBytes($"after {index}"),
                    diff: null);
            }

            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints, checkpoints.PersistedCheckpointCount);
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints,
                checkpoints.ReadSummaries(session, null).Count);
            Assert.Empty(checkpoints.ReadSummaries(session, firstRun));
        }

        var extraSession = AgentSessionId.Create();
        var extraIds = new List<string>();
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            for (var index = 0; index < 3; index++)
            {
                var id = Guid.NewGuid().ToString("N");
                extraIds.Add(id);
                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO checkpoints(id, session_id, run_id, created_at, complete,
                        incomplete_reason, file_count, total_bytes, restored, revision)
                    VALUES($id, $session, $run, $created, 1, NULL, 1, 0, 0, $revision);
                    INSERT INTO checkpoint_files(checkpoint_id, ordinal, uri, path, physical_path,
                        workspace_version, bridged, before_sha256, before_size, before_revision,
                        after_revision, diff, diff_truncated, before_preview, after_preview,
                        preview_truncated, can_restore)
                    VALUES($id, 0, $uri, $path, $physical, 0, 0, NULL, 0, 'missing',
                        'missing', NULL, 0, '', '', 0, 1);
                    """;
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$session", extraSession.Value.ToString("N"));
                insert.Parameters.AddWithValue("$run", AgentRunId.Create().ToString());
                insert.Parameters.AddWithValue("$created",
                    DateTimeOffset.UtcNow.AddHours(1).AddSeconds(index).ToString("O"));
                insert.Parameters.AddWithValue("$revision", new string('a', 64));
                insert.Parameters.AddWithValue("$uri", $"workspace://local/legacy-{index}.txt");
                insert.Parameters.AddWithValue("$path", $"legacy-{index}.txt");
                insert.Parameters.AddWithValue("$physical", Path.Combine(workspace.Path, $"legacy-{index}.txt"));
                insert.ExecuteNonQuery();
            }
        }

        using (var reopened = new WorkspaceCheckpointStore(database, store))
        {
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints + 3,
                reopened.PersistedCheckpointCount);
            var loaded = reopened.ReadSummaries(extraSession, null);
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints, reopened.PersistedCheckpointCount);
            Assert.Equal(3, loaded.Count);
            Assert.All(loaded, summary => Assert.Contains(summary.Id.ToString("N"), extraIds));
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints - extraIds.Count,
                reopened.ReadSummaries(session, null).Count);
            Assert.Empty(reopened.ReadSummaries(session, firstRun));

            using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
            connection.Open();
            using var orphans = connection.CreateCommand();
            orphans.CommandText = """
                SELECT COUNT(*) FROM checkpoint_files files
                LEFT JOIN checkpoints checkpoints ON checkpoints.id = files.checkpoint_id
                WHERE checkpoints.id IS NULL;
                """;
            Assert.Equal(0, Convert.ToInt32(orphans.ExecuteScalar()));
        }

        using (var reopened = new WorkspaceCheckpointStore(database, store))
        {
            var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                checkpoints: reopened);
            var nextRun = AgentRunId.Create();
            edits.Changes.Record(ArgumentContext(session, nextRun), snapshot,
                "workspace://local/bounded-next.txt", "bounded-next.txt", ["bounded-next.txt"],
                Encoding.UTF8.GetBytes("before next"), Encoding.UTF8.GetBytes("after next"), diff: null);
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints, reopened.PersistedCheckpointCount);
            Assert.Single(reopened.ReadSummaries(session, nextRun));
        }

        using (var reopened = new WorkspaceCheckpointStore(database, store))
        {
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints, reopened.PersistedCheckpointCount);
            Assert.Equal(WorkspaceCheckpointStore.MaximumCheckpoints - extraIds.Count,
                reopened.ReadSummaries(session, null).Count);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task MidRestoreFailureRemovesADeletedFileTheRestoreRecreated()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var deletedPath = Path.Combine(workspace.Path, "deleted.txt");
        await File.WriteAllTextAsync(deletedPath, "restored\n", token);
        var snapshot = Workspace.Create(workspace.Path, workspace.Path).Capture();
        var edits = new WorkspaceEditFunctions(
            SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
            bridge: new FailingRestoreBridge("after bridge\n"));
        var session = AgentSessionId.Create();
        var run = AgentRunId.Create();
        var arguments = ArgumentContext(session, run);
        edits.Changes.Record(arguments, snapshot, "workspace://local/deleted.txt", "deleted.txt",
            ["deleted.txt"], Encoding.UTF8.GetBytes("restored\n"), after: null, diff: null);
        edits.Changes.Record(arguments, snapshot, "workspace://local/bridged.txt", "bridged.txt",
            ["bridged.txt"], Encoding.UTF8.GetBytes("before bridge\n"),
            Encoding.UTF8.GetBytes("after bridge\n"), diff: null, bridged: true);
        File.Delete(deletedPath);

        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, run));
        var failure = await Assert.ThrowsAsync<WorkspaceException>(() =>
            edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, token));

        Assert.Equal("workspace_checkpoint_conflict", failure.Code);
        Assert.False(File.Exists(deletedPath));
    }

    [Fact(Timeout = 30_000)]
    public async Task UnreversibleCaptureStaysInspectableButCannotRestore()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        var snapshot = Workspace.Create(workspace.Path, workspace.Path).Capture();
        var session = AgentSessionId.Create();
        var run = AgentRunId.Create();
        var edits = new WorkspaceEditFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)));
        edits.Changes.Record(ArgumentContext(session, run), snapshot, "workspace://local/a.txt", "a.txt",
            ["a.txt"], before: null, after: [1, 2, 3], diff: null, reversible: false);

        var checkpoint = Assert.Single(edits.Checkpoints.ReadSummaries(session, run));
        Assert.False(checkpoint.Complete);
        Assert.Equal("before_image_unavailable", checkpoint.IncompleteReason);
        var incomplete = await Assert.ThrowsAsync<WorkspaceException>(() =>
            edits.RestoreCheckpointAsync(session, checkpoint.Id, checkpoint.Revision, token));
        Assert.Equal("workspace_checkpoint_incomplete", incomplete.Code);

        var review = Assert.IsType<WorkspaceCheckpointReview>(edits.Checkpoints.Read(checkpoint.Id));
        var file = Assert.Single(review.Files);
        Assert.False(file.CanRestore);
        Assert.Null(file.BeforeSha256);
    }

    [Fact(Timeout = 30_000)]
    public async Task GitProbeReportsRepositoryCleanlinessAndAffectedPathStatus()
    {
        using var workspace = TemporaryWorkspace.Create();
        var token = TestContext.Current.CancellationToken;
        if (!await TryRunGitAsync(workspace.Path, token, "init", "-q")) Assert.Skip("git is not available.");
        var path = Path.Combine(workspace.Path, "tracked.txt");
        await File.WriteAllTextAsync(path, "one\n", token);
        var snapshot = Workspace.Create(workspace.Path, workspace.Path).Capture();

        var untracked = await WorkspaceGitProbe.InspectAsync(snapshot, [path], token);
        Assert.True(untracked.Available);
        var repository = Assert.Single(untracked.Repositories);
        Assert.False(repository.Clean);
        var entry = Assert.Single(repository.Affected);
        Assert.True(entry.Untracked);
        Assert.Equal("??", entry.Status);

        Assert.True(await TryRunGitAsync(workspace.Path, token, "add", "tracked.txt"));
        Assert.True(await TryRunGitAsync(workspace.Path, token, "-c", "user.email=test@example.invalid",
            "-c", "user.name=Test", "commit", "-q", "-m", "initial"));
        var clean = await WorkspaceGitProbe.InspectAsync(snapshot, [path], token);
        var cleanRepository = Assert.Single(clean.Repositories);
        Assert.True(cleanRepository.Clean);
        Assert.Empty(cleanRepository.Affected[0].Status);

        await File.WriteAllTextAsync(path, "two\n", token);
        var modified = await WorkspaceGitProbe.InspectAsync(snapshot, [path], token);
        var modifiedEntry = Assert.Single(Assert.Single(modified.Repositories).Affected);
        Assert.True(modifiedEntry.Unstaged);
        Assert.Equal("tracked.txt", modifiedEntry.Path);
        ClearReadOnlyAttributes(workspace.Path);
    }

    private sealed class FailingRestoreBridge(string afterText) : IWorkspaceIoBridge
    {
        public WorkspaceBridgeChannel Acquire(string? sessionId) => new FailingChannel(afterText);

        private sealed class FailingChannel(string afterText) : WorkspaceBridgeChannel
        {
            public override Task<string> ReadTextAsync(IReadOnlyList<string> segments, int maximumBytes,
                CancellationToken cancellationToken) => Task.FromResult(afterText);

            public override ValueTask<WorkspaceBridgeListing> ListAsync(IReadOnlyList<string> segments,
                int maximumEntries, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public override Task WriteAsync(IReadOnlyList<string> segments, string content,
                string? expectedContentHash, bool createExclusive, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public override Task DeleteAsync(IReadOnlyList<string> segments,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public override Task EnsureCleanAsync(IReadOnlyList<string> segments,
                CancellationToken cancellationToken) => Task.CompletedTask;

            public override Task<WorkspaceBridgeSearch?> SearchAsync(IReadOnlyList<string> segments,
                string query, bool regex, bool caseSensitive, int maximumMatches,
                IReadOnlyList<string>? include, IReadOnlyList<string>? exclude, bool respectIgnore,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            internal override Task RestoreAsync(IReadOnlyList<string> segments, string? content,
                string expectedRevision, CancellationToken cancellationToken) =>
                Task.FromException(new WorkspaceException("workspace_write_conflict",
                    "The test forces a mid-restore failure."));
        }
    }

    private static void ClearReadOnlyAttributes(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static async Task InvokeAsync(WorkspaceEditFunctions edits, string name, string json,
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(json);
        var call = new AIFunctionArguments(document.RootElement.EnumerateObject().ToDictionary(
            static property => property.Name,
            static property => (object?)property.Value.Clone()))
        {
            Context = arguments.Context
        };
        _ = await edits.Functions.Single(function => function.Name == name)
            .InvokeAsync(call, cancellationToken);
    }

    private static AIFunctionArguments ContextArguments(AgentSessionId sessionId) =>
        new(new Dictionary<string, object?>())
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = new AgentToolContext(
                    sessionId, AgentRunId.Create(), AgentToolCallId.Create(),
                    static (_, _) => ValueTask.CompletedTask)
            }
        };

    private static AIFunctionArguments ArgumentContext(AgentSessionId sessionId, AgentRunId runId) =>
        new(new Dictionary<string, object?>())
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = new AgentToolContext(
                    sessionId, runId, AgentToolCallId.Create(),
                    static (_, _) => ValueTask.CompletedTask)
            }
        };

    private static async Task<bool> TryRunGitAsync(string directory, CancellationToken cancellationToken,
        params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(directory);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return false;
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
