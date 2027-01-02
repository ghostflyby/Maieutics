using System.Collections.Immutable;
using System.Text;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Product tests for the SQLite Agent transcript store: durable round trips across
/// reopen, session metadata, and schema-version refusal (ADR 0009 metadata store, v1).</summary>
public sealed class SqliteTranscriptStoreTests : IAsyncDisposable
{
    private readonly string _databaseDirectory;
    private readonly string _databasePath;

    public SqliteTranscriptStoreTests()
    {
        _databaseDirectory = Path.Combine(
            Path.GetTempPath(),
            "maieutics-transcript-store-tests",
            Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_databaseDirectory, "history.db");
    }

    /// <summary>A WAL database's last handle can outlive the store's disposal by a moment
    /// (Windows releases the file asynchronously, and a scanner may still hold it), so the
    /// directory is removed through the shared retrying cleanup instead of a bare recursive
    /// delete that turns that window into a cleanup failure.</summary>
    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_databaseDirectory, CancellationToken.None);
    }

    [Fact]
    public void DetachedReportsSurviveReopenWithoutChangingTurnsOrCrossingForks()
    {
        var session = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        var child = AgentRunId.Create();
        var report = new AgentChildRunReport(child.Value, AgentSubagentStatus.Completed, "late", false, null);
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            var turn = new AgentTranscriptTurn(AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "request"), new ChatMessage(ChatRole.Assistant, "answer")]);
            store.AppendTurn(session, turn, []);
            store.SaveDetachedReport(session, report);
            store.SaveDetachedReport(session, report);
            store.CreateForkSession(fork, session, forkPointSeq: 1, title: null);
        }
        using var reopened = new SqliteTranscriptStore(_databasePath);
        Assert.Equal(report, Assert.Single(reopened.ReadChildReports(session, null, 256)));
        Assert.Equal(report, Assert.Single(reopened.ReadChildReports(session, child, 1)));
        Assert.Empty(reopened.ReadChildReports(fork, null, 256));
        var transcript = reopened.LoadTranscript(session);
        Assert.NotNull(transcript);
        Assert.Single(transcript.Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task RuntimeNoticesKeepTheirPositionAndCheckpointAcrossContinuationAndReopen()
    {
        var token = TestContext.Current.CancellationToken;
        var source = new TestRuntimeSource();
        using var client = new ScriptedChatClient(
            (_, _) => Answer("draft"),
            (_, _) => Answer("fixed"),
            (_, _) => Answer("next"));
        var profile = new AgentRunProfile(client, new AgentSessionOptions
        {
            RuntimeStateSources = [source],
            MaxTurnStopContinuations = 1,
            TurnStop = (request, _) =>
            {
                if (request.AssistantText != "draft") return Task.FromResult<AgentTurnStopDecision?>(null);
                source.Changed = true;
                return Task.FromResult<AgentTurnStopDecision?>(AgentTurnStopDecision.Continue("check"));
            }
        });
        var provider = new FixedProfileProvider(profile);
        var id = AgentSessionId.Create();
        using (var first = new SqliteTranscriptStore(_databasePath))
        {
            var session = new AgentSession(provider, transcriptStore: first, sessionId: id);
            await RunAsync(session);
        }
        using var reopened = new SqliteTranscriptStore(_databasePath);
        await RunAsync(AgentSession.Resume(provider, reopened, id));
        Assert.Equal(["question", "[Runtime notification: sample]\nbefore", "draft", "check",
            "[Runtime notification: sample]\nafter"], client.Requests[1].Select(static message => message.Text));
        Assert.Equal(client.Requests[1].Select(static message => (message.Role, message.Text)),
            client.Requests[2].Take(5).Select(static message => (message.Role, message.Text)));
        Assert.Equal(["fixed", "question"], client.Requests[2].Skip(5).Select(static message => message.Text));

        async Task RunAsync(AgentSession session)
        {
            await using var run = await session.StartTurnAsync(AgentTurn.FromText("question"), token);
            await foreach (var unused in run.Events.WithCancellation(token)) { }
            await run.Completion.WaitAsync(token);
        }

        static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }
    }

    private sealed class TestRuntimeSource : IAgentRuntimeStateSource
    {
        public string Name => "sample";
        internal bool Changed { get; set; }
        public AgentRuntimeState Capture(AgentSessionId sessionId, string? previousRevision) =>
            Changed ? new("second", "after") : new("first", "before");
    }

    [Fact]
    public void WorkspaceOwnershipIsWriteOnceAndInheritedByForks()
    {
        var root = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        var legacy = AgentSessionId.Create();
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.AssignWorkspace(legacy, "file:///alpha", "Alpha");
            store.SetTitle(legacy, "legacy unassigned");
            Assert.False(store.AssignWorkspace(legacy, "file:///beta", "Beta"));
            Assert.True(store.AssignWorkspace(root, "file:///alpha", "Alpha"));
            store.SetTitle(root, "assigned root");
            store.CreateForkSession(fork, root, forkPointSeq: 0, title: "branch");
            Assert.False(store.AssignWorkspace(fork, "file:///beta", "Beta"));
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var sessions = reopened.ListSessions().ToDictionary(session => session.Id);
        Assert.Equal("file:///alpha", sessions[root].WorkspaceId);
        Assert.Equal("Alpha", sessions[root].WorkspaceLabel);
        Assert.Equal("file:///alpha", sessions[fork].WorkspaceId);
        Assert.Equal("Alpha", sessions[fork].WorkspaceLabel);
        Assert.Equal("file:///alpha", sessions[legacy].WorkspaceId);
        Assert.Equal("Alpha", sessions[legacy].WorkspaceLabel);

        var missing = AgentSessionId.Create();
        Assert.True(reopened.AssignWorkspace(missing, "file:///beta", "Beta"));
        var created = Assert.Single(reopened.ListSessions(), session => session.Id == missing);
        Assert.Equal("file:///beta", created.WorkspaceId);
        Assert.Equal("Beta", created.WorkspaceLabel);
        Assert.Equal(0, created.TurnCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task RetainedChildReportsSurviveReopenAndFollowTheForkBoundary()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        var parent = AgentSessionId.Create();
        var before = AgentSessionId.Create();
        var after = AgentSessionId.Create();
        var unrelated = AgentSessionId.Create();
        var visibleChild = AgentRunId.Create();
        var laterChild = AgentRunId.Create();
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            var first = new AgentTranscriptTurn(AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "first"), new ChatMessage(ChatRole.Assistant, "answer")])
            {
                ChildReports =
                [
                    new AgentChildRunReport(visibleChild.Value, AgentSubagentStatus.Completed, "settled report", true,
                        new AgentTurnUsage(inputTokens: 3, outputTokens: 4, totalTokens: 7))
                ]
            };
            var later = new AgentTranscriptTurn(AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "second"), new ChatMessage(ChatRole.Assistant, "other")])
            {
                ChildReports = [new AgentChildRunReport(laterChild.Value, AgentSubagentStatus.Cancelled, null, false, null)]
            };
            store.AppendTurn(parent, first, []);
            store.AppendTurn(parent, later, []);
            store.CreateForkSession(before, parent, forkPointSeq: 0, title: null);
            store.CreateForkSession(after, parent, forkPointSeq: 1, title: null);
            store.SetTitle(unrelated, "standalone");
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var resources = new TaskResourceProvider([new AgentTaskResourceSource(_ => null, () => [], reopened.ReadChildReports)]);

        Assert.Empty(await resources.ListSnapshotsAsync(before, token));
        Assert.Empty(await resources.ListSnapshotsAsync(unrelated, token));
        var snapshot = Assert.Single(await resources.ListSnapshotsAsync(after, token));
        Assert.True(snapshot.Historical);
        Assert.Equal("complete", snapshot.Status);
        var child = Assert.IsType<AgentSubagentDetail>(snapshot.Agent);
        Assert.Equal(after.ToString(), child.AgentSessionId);
        Assert.Equal(visibleChild.ToString(), child.RunId);
        Assert.Equal("settled report", child.Report);
        Assert.True(child.ReportTruncated);
        Assert.Equal(7, child.Usage?.TotalTokens);

        Assert.Equal(snapshot, await resources.CancelSessionTaskByIdAsync(after, visibleChild.ToString(), token));
        var unknown = await Assert.ThrowsAnyAsync<ResourceException>(
            () => resources.ReadSessionTaskByIdAsync(after, laterChild.ToString(), token).AsTask());
        Assert.Equal("resource_not_found", unknown.Code);
        var cancelled = await resources.ReadSessionTaskByIdAsync(parent, laterChild.ToString(), token);
        Assert.Equal("cancel", cancelled.Status);
        Assert.True(cancelled.Historical);
    }

    [Fact]
    public void ReopenSettlesAbandonedTitleAttemptsAndRejectsTheirStaleWrites()
    {
        var id = AgentSessionId.Create();
        SessionTitleState pending;
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.SetTitle(id, null);
            var state = store.GetTitleState(id);
            pending = state with { Title = "Preview", Mode = "initial", Initial = "pending", Revision = state.Revision + 1 };
            Assert.True(store.TrySetTitleState(id, state, pending));
        }
        using var reopened = new SqliteTranscriptStore(_databasePath);
        var recovered = reopened.GetTitleState(id);
        Assert.Equal("Preview", recovered.Title);
        Assert.Equal("initial", recovered.Mode);
        Assert.Equal("settled", recovered.Initial);
        Assert.False(recovered.Manual);
        Assert.True(recovered.ControlRevision > pending.ControlRevision);
        Assert.False(reopened.TrySetTitleState(id, pending, pending with { Title = "Stale result", Revision = pending.Revision + 1 }));
    }

    [Fact]
    public void SummaryRetentionRoundTripsAcrossReopenAndFork()
    {
        var root = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            var first = Turn("a", null, false, ("user", "first"), ("assistant", "answer"));
            var retained = Turn("b", null, false, ("user", "retained"), ("assistant", "answer"));
            var summary = new AgentTranscriptTurn(AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "summary"), new ChatMessage(ChatRole.Assistant, "ack")],
                summary: true)
            {
                SummaryRetainedTurns = 1,
                SummaryCoverage = new AgentSummaryCoverage([first.RunId.Value], [retained.RunId.Value])
            };
            store.AppendTurn(root, first, []);
            store.AppendTurn(root, retained, []);
            store.AppendTurn(root, summary, []);
            store.CreateForkSession(fork, root, forkPointSeq: 3, title: null);
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var turns = Assert.IsType<AgentTranscript>(reopened.LoadTranscript(fork)).Turns;
        Assert.Equal(["first", "retained", "summary"], turns.Select(static turn => turn.Messages[0].Text));
        var restored = Assert.Single(turns, static turn => turn.IsSummary);
        Assert.Equal(1, restored.SummaryRetainedTurns);
        var coverage = Assert.IsType<AgentSummaryCoverage>(restored.SummaryCoverage);
        Assert.Equal([turns[0].RunId.Value], coverage.ReplacedRunIds);
        Assert.Equal([turns[1].RunId.Value], coverage.RetainedRunIds);
        var wire = FrontendTranscriptMapper.ToTurn(restored);
        var wireCoverage = Assert.IsType<FrontendSummaryCoverage>(wire.SummaryCoverage);
        Assert.Equal([turns[0].RunId.ToString()], wireCoverage.ReplacedRunIds);
        Assert.Equal([turns[1].RunId.ToString()], wireCoverage.RetainedRunIds);

        using var client = new ScriptedChatClient();
        var profiles = new FixedProfileProvider(client);
        var resumed = AgentSession.Resume(profiles, reopened, fork).GetTranscriptSnapshot();
        var branched = AgentSession.Fork(profiles, reopened, root, AgentSessionId.Create(), 3).GetTranscriptSnapshot();
        foreach (var context in new[] { resumed, branched })
        {
            Assert.Equal(3, context.Version);
            Assert.Equal([turns[2].RunId, turns[1].RunId], context.Turns.Select(turn => turn.RunId));
        }
        var before = AgentSession.Fork(profiles, reopened, root, AgentSessionId.Create(), 2).GetTranscriptSnapshot();
        Assert.Equal([turns[0].RunId, turns[1].RunId], before.Turns.Select(turn => turn.RunId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedTurnRoundTripsAcrossReopen(bool hasToolResult)
    {
        var sessionId = AgentSessionId.Create();
        List<ChatMessage> messages = [new(ChatRole.User, "interrupted question")];
        if (hasToolResult)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("pending", "wait")]));
            messages.Add(new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("pending", ToolJson.CreateCancelledEnvelope())]));
        }
        var turn = new AgentTranscriptTurn(AgentRunId.Create(), messages, truncated: true);
        using (var store = new SqliteTranscriptStore(_databasePath))
            store.AppendTurn(sessionId, turn, []);

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var transcript = Assert.IsType<AgentTranscript>(reopened.LoadTranscript(sessionId));
        var restored = Assert.Single(transcript.Turns);
        Assert.Equal(turn.RunId, restored.RunId);
        Assert.True(restored.Truncated);
        Assert.Equal(messages.Select(message => message.Role), restored.Messages.Select(message => message.Role));
        Assert.Equal("interrupted question", restored.Messages[0].Text);
        if (hasToolResult)
            Assert.Equal("cancelled", Assert.IsType<System.Text.Json.JsonElement>(Assert.Single(
                restored.Messages[^1].Contents.OfType<FunctionResultContent>()).Result)
                .GetProperty("status").GetString());
    }

    [Fact]
    public void SummaryTurnsRoundTripAndStayDistinctFromRawTurns()
    {
        var sessionId = AgentSessionId.Create();
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.AppendTurn(sessionId, new AgentTranscriptTurn(
                AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "old question"), new ChatMessage(ChatRole.Assistant, "old answer")]), []);
            store.AppendTurn(sessionId, new AgentTranscriptTurn(
                AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "summary body"), new ChatMessage(ChatRole.Assistant, "ack")],
                summary: true), []);
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var transcript = Assert.IsType<AgentTranscript>(reopened.LoadTranscript(sessionId));
        Assert.Equal(2, transcript.Turns.Length);
        Assert.False(transcript.Turns[0].IsSummary);
        Assert.True(transcript.Turns[1].IsSummary);
        Assert.Equal("summary body", transcript.Turns[1].Messages[0].Text);
    }

    [Fact]
    public void TurnUsageRoundTripsWithItsCommittedTurn()
    {
        var sessionId = AgentSessionId.Create();
        var usage = new AgentTurnUsage(120, 30, 150, cachedInputTokens: 80, cacheCreationInputTokens: 12,
            reasoningTokens: 9);
        using (var store = new SqliteTranscriptStore(_databasePath))
            store.AppendTurn(sessionId, new AgentTranscriptTurn(
                AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "question"), new ChatMessage(ChatRole.Assistant, "answer")],
                usage: usage), []);

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var restored = Assert.Single(Assert.IsType<AgentTranscript>(reopened.LoadTranscript(sessionId)).Turns);
        Assert.Equal(usage, restored.Usage);
        Assert.Equal(usage, Assert.Single(reopened.ReadSessionTurnUsages(sessionId)).Usage);
    }

    [Fact]
    public void SessionUsageSumsOnlyTheVisibleForkPrefix()
    {
        var parent = AgentSessionId.Create();
        var parentRuns = new[] { AgentRunId.Create(), AgentRunId.Create() };
        using var store = new SqliteTranscriptStore(_databasePath);
        store.AppendTurn(parent, new AgentTranscriptTurn(parentRuns[0],
            [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.Assistant, "first")],
            usage: new AgentTurnUsage(10, 2, 12)), []);
        store.AppendTurn(parent, new AgentTranscriptTurn(parentRuns[1],
            [new ChatMessage(ChatRole.User, "two"), new ChatMessage(ChatRole.Assistant, "second")],
            usage: new AgentTurnUsage(20, 4, 24, cachedInputTokens: 5)), []);
        var fork = AgentSessionId.Create();
        store.CreateForkSession(fork, parent, 1, null);
        store.AppendTurn(fork, new AgentTranscriptTurn(AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "branch"), new ChatMessage(ChatRole.Assistant, "third")],
            usage: new AgentTurnUsage(7, 1, 8)), []);

        Assert.Equal([new AgentTurnUsage(10, 2, 12), new AgentTurnUsage(20, 4, 24, cachedInputTokens: 5)],
            store.ReadSessionTurnUsages(parent).Select(row => row.Usage));
        Assert.Equal([new AgentTurnUsage(10, 2, 12), new AgentTurnUsage(7, 1, 8)],
            store.ReadSessionTurnUsages(fork).Select(row => row.Usage));
    }

    [Fact]
    public void AppendedObjectReferencesFeedGarbageCollection()
    {
        var sessionId = AgentSessionId.Create();
        var turn = Turn("a", identity: null, truncated: false,
            ("user", "Question"), ("assistant", "Answer"));
        var referenced = new string('b', 64);
        var alsoReferenced = new string('c', 64);

        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.AppendTurn(sessionId, turn, [referenced, alsoReferenced, referenced]);
            store.AppendTurn(sessionId, turn, []);
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var references = reopened.GetReferencedObjectIds();
        Assert.Equivalent(new[] { referenced, alsoReferenced }, references);
    }

    [Fact]
    public void MetadataMembershipIncludesZeroTurnSessionsAndForkHeads()
    {
        using var store = new SqliteTranscriptStore(_databasePath);
        var root = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        Assert.False(store.ContainsSession(root));
        store.SetTitle(root, "Named before its first turn");
        store.CreateForkSession(fork, root, 0, null);

        Assert.True(store.ContainsSession(root));
        Assert.True(store.ContainsSession(fork));
        Assert.False(store.ContainsSession(AgentSessionId.Create()));
    }

    [Fact]
    public void MigratesVersionOneDatabasesToTheCurrentSchema()
    {
        Directory.CreateDirectory(_databaseDirectory);
        using (var legacy = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            legacy.Open();
            using var script = legacy.CreateCommand();
            script.CommandText = """
                CREATE TABLE sessions (id TEXT PRIMARY KEY, created_at TEXT NOT NULL,
                    last_activity_at TEXT NOT NULL, turn_count INTEGER NOT NULL);
                CREATE TABLE turns (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    run_id TEXT NOT NULL, truncated INTEGER NOT NULL, profile_id TEXT, model_provider TEXT,
                    model_name TEXT, messages BLOB NOT NULL, byte_count INTEGER NOT NULL,
                    created_at TEXT NOT NULL, PRIMARY KEY (session_id, seq));
                INSERT INTO sessions VALUES('00000000000000000000000000000001', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-01T00:00:00.0000000+00:00', 0);
                PRAGMA user_version=1;
                """;
            script.ExecuteNonQuery();
        }

        using var store = new SqliteTranscriptStore(_databasePath);
        Assert.Single(store.ListSessions());
        using var check = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(16, Convert.ToInt32(version.ExecuteScalar()));
    }

    [Fact]
    public void MigratesVersionFourteenDatabaseWithToolPresentationTable()
    {
        using (var store = new SqliteTranscriptStore(_databasePath))
            store.SetTitle(AgentSessionId.Create(), "legacy");
        using (var legacy = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            legacy.Open();
            using var script = legacy.CreateCommand();
            script.CommandText = """
                DROP TABLE turn_tool_presentations;
                PRAGMA user_version=14;
                """;
            script.ExecuteNonQuery();
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        Assert.Single(reopened.ListSessions());
        using var check = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name = 'turn_tool_presentations';
            """;
        Assert.Equal(1L, Convert.ToInt64(query.ExecuteScalar()));
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(16, Convert.ToInt32(version.ExecuteScalar()));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void MigratesPriorSummaryRowsWithoutGuessingTheirCoverage(int version)
    {
        var id = AgentSessionId.Create();
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.SetTitle(id, "existing");
            store.AppendTurn(id, new AgentTranscriptTurn(AgentRunId.Create(),
                [new ChatMessage(ChatRole.User, "summary"), new ChatMessage(ChatRole.Assistant, "ack")],
                summary: true)
            { SummaryRetainedTurns = 1 }, []);
        }

        using (var legacy = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            legacy.Open();
            using var script = legacy.CreateCommand();
            script.CommandText = "ALTER TABLE turns DROP COLUMN summary_coverage;";
            if (version == 10)
                script.CommandText += "ALTER TABLE turns DROP COLUMN summary_retained_turns;";
            script.CommandText += $"PRAGMA user_version={version};";
            script.ExecuteNonQuery();
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        Assert.Equal("existing", Assert.Single(reopened.ListSessions()).Title);
        var summary = Assert.Single(Assert.IsType<AgentTranscript>(reopened.LoadTranscript(id)).Turns);
        Assert.True(summary.IsSummary);
        Assert.Equal(version == 10 ? 0 : 1, summary.SummaryRetainedTurns);
        Assert.Null(summary.SummaryCoverage);
    }

    [Fact]
    public void MigratesVersionThreeDatabasesWithoutLosingMetadata()
    {
        Directory.CreateDirectory(_databaseDirectory);
        var sessionId = AgentSessionId.Create();
        using (var v3 = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            v3.Open();
            using var script = v3.CreateCommand();
            script.CommandText = $"""
                CREATE TABLE sessions (id TEXT PRIMARY KEY, created_at TEXT NOT NULL,
                    last_activity_at TEXT NOT NULL, turn_count INTEGER NOT NULL, title TEXT,
                    preview TEXT, workspace_root TEXT);
                CREATE TABLE turns (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    run_id TEXT NOT NULL, truncated INTEGER NOT NULL, profile_id TEXT, model_provider TEXT,
                    model_name TEXT, messages BLOB NOT NULL, byte_count INTEGER NOT NULL,
                    created_at TEXT NOT NULL, PRIMARY KEY (session_id, seq));
                CREATE TABLE blob_refs (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    sha256 TEXT NOT NULL, PRIMARY KEY (session_id, seq, sha256));
                INSERT INTO sessions VALUES('{sessionId.Value.ToString("N")}', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-02T00:00:00.0000000+00:00', 0, 'v3 title', NULL, '/repos/v3');
                PRAGMA user_version=3;
                """;
            script.ExecuteNonQuery();
        }

        using var store = new SqliteTranscriptStore(_databasePath);
        var descriptor = Assert.Single(store.ListSessions());
        Assert.Equal(sessionId, descriptor.Id);
        Assert.Equal("v3 title", descriptor.Title);
        Assert.True(store.GetTitleState(sessionId).Manual);
        Assert.Equal("/repos/v3", descriptor.WorkspaceRoot);
        Assert.Null(descriptor.WorkspaceId);
        Assert.Null(descriptor.WorkspaceLabel);
        Assert.Null(descriptor.ParentSessionId);
        Assert.Null(descriptor.ForkPointSeq);
    }

    [Fact]
    public void MigratesVersionTwoDatabasesWithoutLosingMetadata()
    {
        Directory.CreateDirectory(_databaseDirectory);
        var sessionId = AgentSessionId.Create();
        using (var v2 = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            v2.Open();
            using var script = v2.CreateCommand();
            script.CommandText = $"""
                CREATE TABLE sessions (id TEXT PRIMARY KEY, created_at TEXT NOT NULL,
                    last_activity_at TEXT NOT NULL, turn_count INTEGER NOT NULL);
                CREATE TABLE turns (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    run_id TEXT NOT NULL, truncated INTEGER NOT NULL, profile_id TEXT, model_provider TEXT,
                    model_name TEXT, messages BLOB NOT NULL, byte_count INTEGER NOT NULL,
                    created_at TEXT NOT NULL, PRIMARY KEY (session_id, seq));
                CREATE TABLE blob_refs (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    sha256 TEXT NOT NULL, PRIMARY KEY (session_id, seq, sha256));
                INSERT INTO sessions VALUES('{sessionId.Value.ToString("N")}', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-02T00:00:00.0000000+00:00', 1);
                PRAGMA user_version=2;
                """;
            script.ExecuteNonQuery();
        }

        using var store = new SqliteTranscriptStore(_databasePath);
        var descriptor = Assert.Single(store.ListSessions());
        Assert.Equal(sessionId, descriptor.Id);
        Assert.Equal(1, descriptor.TurnCount);
        Assert.Null(descriptor.Title);
        Assert.Null(descriptor.Preview);
        Assert.Null(descriptor.WorkspaceRoot);
    }

    [Fact]
    public void MigratesVersionSixDatabasesToSevenAndRecoversPendingTitles()
    {
        Directory.CreateDirectory(_databaseDirectory);
        var sessionId = AgentSessionId.Create();
        var runId = AgentRunId.Create();
        var encoded = AgentTranscriptEncoding.Encode([
            new ChatMessage(ChatRole.User, "v6 question"),
            new ChatMessage(ChatRole.Assistant, "v6 answer")
        ]);
        using (var v6 = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            v6.Open();
            using var script = v6.CreateCommand();
            script.CommandText = $"""
                CREATE TABLE sessions (id TEXT PRIMARY KEY, created_at TEXT NOT NULL,
                    last_activity_at TEXT NOT NULL, turn_count INTEGER NOT NULL, title TEXT,
                    preview TEXT, workspace_root TEXT, parent_session_id TEXT, fork_point_seq INTEGER,
                    title_manual INTEGER NOT NULL DEFAULT 0, title_revision INTEGER NOT NULL DEFAULT 0,
                    title_mode TEXT, title_control INTEGER NOT NULL DEFAULT 0,
                    title_initial TEXT NOT NULL DEFAULT 'eligible', title_source TEXT NOT NULL DEFAULT 'preview');
                CREATE TABLE turns (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    run_id TEXT NOT NULL, truncated INTEGER NOT NULL, profile_id TEXT, model_provider TEXT,
                    model_name TEXT, messages BLOB NOT NULL, byte_count INTEGER NOT NULL,
                    created_at TEXT NOT NULL, PRIMARY KEY (session_id, seq));
                CREATE TABLE blob_refs (session_id TEXT NOT NULL REFERENCES sessions(id), seq INTEGER NOT NULL,
                    sha256 TEXT NOT NULL, PRIMARY KEY (session_id, seq, sha256));
                INSERT INTO sessions VALUES('{sessionId.Value:N}', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-02T00:00:00.0000000+00:00', 1, 'Pending v6', NULL, NULL, NULL, NULL,
                    0, 2, 'initial', 1, 'pending', 'preview');
                INSERT INTO turns VALUES('{sessionId.Value:N}', 0, '{runId}', 0, NULL, NULL, NULL,
                    $messages, {encoded.Length}, '2026-01-02T00:00:00.0000000+00:00');
                PRAGMA user_version=6;
                """;
            script.Parameters.AddWithValue("$messages", encoded);
            script.ExecuteNonQuery();
        }

        using var store = new SqliteTranscriptStore(_databasePath);
        var title = store.GetTitleState(sessionId);
        Assert.Equal("settled", title.Initial);
        Assert.Equal(3, title.Revision);
        Assert.Equal(2, title.ControlRevision);
        var loaded = Assert.IsType<AgentTranscript>(store.LoadTranscript(sessionId));
        var turn = Assert.Single(loaded.Turns);
        Assert.Null(turn.AuthoredInput);
        var boundary = store.FindCommittedTurn(sessionId, runId);
        Assert.Equal(1, boundary?.KeepCount);
        Assert.Null(boundary?.Input);

        var zeroFork = AgentSessionId.Create();
        store.CreateForkSession(zeroFork, sessionId, forkPointSeq: 0, title: null);
        Assert.Null(store.FindCommittedTurn(zeroFork, runId));
        var zeroHistory = store.ReadHistory(zeroFork, 0, 10, null);
        Assert.True(zeroHistory.HasValue);
        Assert.Equal(0, zeroHistory.Value.Count);
        Assert.Empty(zeroHistory.Value.Turns);
    }

    [Fact]
    public void FirstTurnStampsPreviewAndWorkspaceRootWriteOnce()
    {
        var sessionId = AgentSessionId.Create();
        var identity = new AgentModelIdentity(new AgentModelProfileId("default"), "OpenAI", "gpt-test");
        // The accessor moves between calls: a rewrite of the write-once stamp on
        // the second turn would surface as the second root winning.
        var calls = 0;
        using var store = new SqliteTranscriptStore(_databasePath, () => calls++ == 0 ? "/repos/alpha" : "/repos/beta");

        store.AppendTurn(sessionId, Turn("a", identity, truncated: false,
            ("user", "First\nquestion\r\nspans lines"), ("assistant", "Answer")), []);
        store.AppendTurn(sessionId, Turn("b", identity: null, truncated: false,
            ("user", "Second question"), ("assistant", "Answer two")), []);

        var descriptor = Assert.Single(store.ListSessions());
        Assert.Equal("First question spans lines", descriptor.Preview);
        Assert.Equal("/repos/alpha", descriptor.WorkspaceRoot);
    }

    [Fact]
    public void PreviewIsTruncatedToTheDisplayCap()
    {
        var sessionId = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath);
        store.AppendTurn(sessionId, Turn("a", identity: null, truncated: false,
            ("user", new string('x', 500)), ("assistant", "Answer")), []);

        var descriptor = Assert.Single(store.ListSessions());
        Assert.NotNull(descriptor.Preview);
        Assert.Equal(SqliteTranscriptStore.MaxDisplayTextLength, (descriptor.Preview ?? throw new InvalidOperationException("the assertion subject is null")).Length);
        Assert.EndsWith("…", descriptor.Preview);
    }

    [Fact]
    public void SetTitleUpdatesExistingSessionsAndCreatesZeroTurnRowsForUnknownOnes()
    {
        var committed = AgentSessionId.Create();
        var unknown = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath, () => "/repos/alpha");
        store.AppendTurn(committed, Turn("a", identity: null, truncated: false,
            ("user", "Question"), ("assistant", "Answer")), []);

        store.SetTitle(committed, "Refactor vfs lenses");
        store.SetTitle(unknown, "Named before first turn");

        var descriptors = store.ListSessions();
        Assert.Equal(2, descriptors.Count());
        Assert.Equal("Refactor vfs lenses", descriptors.Single(session => session.Id == committed).Title);
        Assert.Equal("Question", descriptors.Single(session => session.Id == committed).Preview);
        var named = descriptors.Single(session => session.Id == unknown);
        Assert.Equal(0, named.TurnCount);
        Assert.Equal("Named before first turn", named.Title);
        Assert.Null(named.Preview);
        Assert.Equal("/repos/alpha", named.WorkspaceRoot);
        Assert.True(named.CreatedAt <= named.LastActivityAt);

        // Clearing stores null.
        store.SetTitle(committed, null);
        Assert.Null(store.ListSessions().Single(session => session.Id == committed).Title);
    }

    [Fact]
    public void FamilyDatabasePathJoinsTheFamilyDirectory()
    {
        var familyId = AgentSessionId.Create();
        var path = SqliteTranscriptStore.FamilyDatabasePath("/data/agent/families", familyId);
        Assert.Equal($"/data/agent/families/{familyId.Value.ToString("N")}/history.db", path.Replace('\\', '/'));
    }

    [Fact]
    public void AppendedTurnsSurviveReopenWithCanonicalContent()
    {
        var sessionId = AgentSessionId.Create();
        var identity = new AgentModelIdentity(new AgentModelProfileId("default"), "OpenAI", "gpt-test");
        var first = Turn(
            "a",
            identity,
            truncated: false,
            ("user", "Question one"),
            ("assistant", "Answer one"));
        var second = Turn(
            "b",
            identity: null,
            truncated: true,
            ("user", "Question two"),
            ("assistant", "Answer two"));

        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.AppendTurn(sessionId, first, []);
            store.AppendTurn(sessionId, second, []);
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var transcript = reopened.LoadTranscript(sessionId);
        Assert.NotNull(transcript);
        Assert.Equal(sessionId, transcript.SessionId);
        Assert.Equal(2, transcript.Turns.Count());
        Assert.Equal(first.RunId, transcript.Turns[0].RunId);
        Assert.Equal(identity, transcript.Turns[0].ModelIdentity);
        Assert.False(transcript.Turns[0].Truncated);
        Assert.Equal(["Question one", "Answer one"], transcript.Turns[0].Messages.Select(message => message.Text));
        Assert.Null(transcript.Turns[1].ModelIdentity);
        Assert.True(transcript.Turns[1].Truncated);
        Assert.Equal(["Question two", "Answer two"], transcript.Turns[1].Messages.Select(message => message.Text));

        var sessions = reopened.ListSessions();
        var item = Assert.Single(sessions);
        Assert.Equal(sessionId, item.Id);
        Assert.Equal(2, sessions[0].TurnCount);
        Assert.True(sessions[0].LastActivityAt >= sessions[0].CreatedAt);
    }

    [Fact]
    public void RetainsProviderReasoningContentAcrossTheStore()
    {
        var sessionId = AgentSessionId.Create();
        var assistant = new ChatMessage(ChatRole.Assistant, [
            new TextReasoningContent("private reasoning summary"),
            new TextContent("public answer"),
        ]);
        var turn = new AgentTranscriptTurn(
            AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "ask"), assistant],
            modelIdentity: null);

        using var store = new SqliteTranscriptStore(_databasePath);
        store.AppendTurn(sessionId, turn, []);
        var loaded = store.LoadTranscript(sessionId);

        Assert.NotNull(loaded);
        var contents = loaded.Turns[0].Messages[^1].Contents;
        Assert.Equal("private reasoning summary", Assert.Single(contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("public answer", Assert.Single(contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public void UnknownSessionsLoadAsAbsent()
    {
        using var store = new SqliteTranscriptStore(_databasePath);
        Assert.Null(store.LoadTranscript(AgentSessionId.Create()));
        Assert.Empty(store.ListSessions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForkTitleOwnershipIsExplicitAndDefaultsToAutomatic(bool manual)
    {
        using var store = new SqliteTranscriptStore(_databasePath);
        var parent = AgentSessionId.Create();
        store.SetTitle(parent, "Parent");
        var fork = AgentSessionId.Create();
        store.CreateForkSession(fork, parent, 0, "Fork", manualTitle: manual);
        var title = store.GetTitleState(fork);
        Assert.Equal(manual, title.Manual);
        Assert.Equal(manual ? "manual" : "derived", title.Source);
        Assert.Equal(manual ? "settled" : "eligible", title.Initial);
        var defaultFork = AgentSessionId.Create();
        store.CreateForkSession(defaultFork, parent, 0, "Derived");
        Assert.False(store.GetTitleState(defaultFork).Manual);
    }

    [Fact]
    public void CreateForkSessionPersistsLineageAndLoadWalksTheChain()
    {
        var root = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        var identity = new AgentModelIdentity(new AgentModelProfileId("default"), "OpenAI", "gpt-test");
        using var store = new SqliteTranscriptStore(_databasePath, () => "/repos/alpha");
        store.AppendTurn(root, Turn("a", identity, truncated: false,
            ("user", "Question one"), ("assistant", "Answer one")), []);
        store.AppendTurn(root, Turn("b", identity: null, truncated: false,
            ("user", "Question two"), ("assistant", "Answer two")), []);
        store.AppendTurn(root, Turn("c", identity: null, truncated: false,
            ("user", "Question three"), ("assistant", "Answer three")), []);

        store.CreateForkSession(fork, root, forkPointSeq: 2, title: "root · branch @ turn 3");

        // The fork sees the prefix; the root keeps its whole history.
        var forkTranscript = store.LoadTranscript(fork);
        Assert.NotNull(forkTranscript);
        Assert.Equal(fork, forkTranscript.SessionId);
        Assert.Equal(2, forkTranscript.Turns.Select(turn => turn.RunId).Count());
        Assert.Equal("Question one", forkTranscript.Turns[0].Messages[0].Text);
        Assert.Equal("Answer two", forkTranscript.Turns[1].Messages[^1].Text);
        Assert.Equal(3, store.LoadTranscript(root)!.Turns.Count());

        // The fork's own turns append after the prefix.
        store.AppendTurn(fork, Turn("d", identity: null, truncated: false,
            ("user", "Fork question"), ("assistant", "Fork answer")), []);
        var grown = store.LoadTranscript(fork)!.Turns;
        Assert.Equal(3, grown.Count());
        Assert.Equal("Fork question", grown[2].Messages[0].Text);

        var descriptor = store.ListSessions().Single(session => session.Id == fork);
        Assert.Equal(root, descriptor.ParentSessionId);
        Assert.Equal(2, descriptor.ForkPointSeq);
        Assert.Equal("root · branch @ turn 3", descriptor.Title);
        Assert.Equal(1, descriptor.TurnCount);
    }

    [Fact]
    public void ForkOfForkLoadsTheDeepChain()
    {
        var root = AgentSessionId.Create();
        var forkA = AgentSessionId.Create();
        var forkB = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath);
        foreach (var suffix in new[] { "a", "b", "c" })
        {
            store.AppendTurn(root, Turn(suffix, identity: null, truncated: false,
                ("user", $"Question {suffix}"), ("assistant", $"Answer {suffix}")), []);
        }

        store.CreateForkSession(forkA, root, forkPointSeq: 2, title: null);
        store.AppendTurn(forkA, Turn("d", identity: null, truncated: false,
            ("user", "Question d"), ("assistant", "Answer d")), []);
        // forkB keeps all three of forkA's visible turns.
        store.CreateForkSession(forkB, forkA, forkPointSeq: 3, title: null);

        var loaded = store.LoadTranscript(forkB)!.Turns;
        Assert.Equal(3, loaded.Count());
        Assert.Equal(["Question a", "Question b", "Question d"], loaded.Select(turn => turn.Messages[0].Text));
        Assert.Equal(forkA, store.ListSessions().Single(session => session.Id == forkB)
            .ParentSessionId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void NestedForkPreservesTheSamePrefixAndAuthoredInputAfterReopen(int keepCount)
    {
        var root = AgentSessionId.Create();
        var parent = AgentSessionId.Create();
        var child = AgentSessionId.Create();
        var first = Turn("a", null, false, ("user", "expanded A"), ("assistant", "answer")) with
        {
            AuthoredInput = new AgentAuthoredInput("A [example](skill://literal)",
                [new AgentAuthoredSkill("chosen"), new AgentAuthoredPrompt("test", "brief",
                    ImmutableDictionary<string, string>.Empty.Add("subject", "测试"))])
        };
        string[] expected = keepCount == 1 ? ["expanded A"] : ["expanded A", "B", "D"];
        using (var store = new SqliteTranscriptStore(_databasePath))
        {
            store.AppendTurn(root, first, []);
            store.AppendTurn(root, Turn("b", null, false, ("user", "B"), ("assistant", "answer")), []);
            store.AppendTurn(root, Turn("c", null, false, ("user", "C"), ("assistant", "answer")), []);
            store.CreateForkSession(parent, root, 2, null);
            store.AppendTurn(parent, Turn("d", null, false, ("user", "D"), ("assistant", "answer")), []);
            store.AppendTurn(parent, Turn("e", null, false, ("user", "E"), ("assistant", "answer")), []);
            var livePrefix = Assert.IsType<AgentTranscript>(store.LoadTranscript(parent)).Turns.Take(keepCount);
            Assert.Equal(expected, livePrefix.Select(turn => turn.Messages[0].Text));
            store.CreateForkSession(child, parent, keepCount, null);
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var loaded = Assert.IsType<AgentTranscript>(reopened.LoadTranscript(child));
        Assert.Equal(expected, loaded.Turns.Select(turn => turn.Messages[0].Text));
        var page = reopened.ReadHistory(child, 0, 1, null);
        Assert.True(page.HasValue);
        Assert.Equal(keepCount, page.Value.Count);
        var authored = Assert.IsType<AgentAuthoredInput>(Assert.Single(page.Value.Turns).AuthoredInput);
        Assert.Equal(first.AuthoredInput?.Text, authored.Text);
        Assert.Equal(new AgentAuthoredSkill("chosen"), authored.Context[0]);
        var prompt = Assert.IsType<AgentAuthoredPrompt>(authored.Context[1]);
        Assert.Equal("test", prompt.ServerId);
        Assert.Equal("brief", prompt.Name);
        Assert.Equal("测试", prompt.Arguments["subject"]);
        var target = reopened.FindCommittedTurn(child, first.RunId);
        Assert.Equal(1, target?.KeepCount);
        Assert.IsType<AgentAuthoredPrompt>(target?.Input?.Context[1]);
        var parentHistory = Assert.IsType<AgentTranscript>(reopened.LoadTranscript(parent));
        var boundaries = reopened.FindCommittedTurnBoundaries(child,
            [.. parentHistory.Turns.Select(static turn => turn.RunId), AgentRunId.Create()]);
        Assert.Equal(keepCount, boundaries.Count);
        Assert.Equal(Enumerable.Range(1, keepCount), loaded.Turns.Select(turn => boundaries[turn.RunId]));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"text":"draft","context":[{"kind":"future-kind"}]}""")]
    [InlineData("""{"text":"draft","context":[{"kind":"prompt","serverId":"s","name":"p"}]}""")]
    public void UnreadableAuthoredMetadataLeavesTheCommittedTurnAndBranchBoundaryAvailable(string metadata)
    {
        var session = AgentSessionId.Create();
        var turn = Turn("a", null, false, ("user", "canonical user"), ("assistant", "canonical assistant"));
        using (var store = new SqliteTranscriptStore(_databasePath))
            store.AppendTurn(session, turn, []);
        using (var raw = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "UPDATE turns SET authored_input = $metadata;";
            command.Parameters.AddWithValue("$metadata", Encoding.UTF8.GetBytes(metadata));
            command.ExecuteNonQuery();
        }

        using var reopened = new SqliteTranscriptStore(_databasePath);
        var stored = Assert.Single(Assert.IsType<AgentTranscript>(reopened.LoadTranscript(session)).Turns);
        Assert.Equal("canonical user", stored.Messages[0].Text);
        Assert.Equal("canonical assistant", stored.Messages[1].Text);
        Assert.Null(stored.AuthoredInput);
        var target = reopened.FindCommittedTurn(session, turn.RunId);
        Assert.Equal(1, target?.KeepCount);
        Assert.Null(target?.Input);
        Assert.Equal(1, reopened.FindCommittedTurnBoundaries(session, [turn.RunId])[turn.RunId]);
    }

    [Fact]
    public void ZeroTurnRowsLoadAsEmptyTranscripts()
    {
        var renamed = AgentSessionId.Create();
        var freshFork = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath);
        store.SetTitle(renamed, "Named before first turn");
        store.CreateForkSession(freshFork, renamed, forkPointSeq: 0, title: null);

        var forkTranscript = store.LoadTranscript(freshFork);
        Assert.NotNull(forkTranscript);
        Assert.Equal(freshFork, forkTranscript.SessionId);
        Assert.Empty(forkTranscript.Turns);
        Assert.Empty(store.LoadTranscript(renamed)!.Turns);
    }

    [Fact]
    public void CyclicForkParentLinksFailTyped()
    {
        // CreateForkSession cannot produce a cycle (the parent row must exist
        // first), so this simulates external corruption of the parent links.
        var a = AgentSessionId.Create();
        var b = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath);
        Assert.Empty(store.ListSessions());
        using (var raw = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            raw.Open();
            using var insert = raw.CreateCommand();
            insert.CommandText = $"""
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, parent_session_id, fork_point_seq)
                VALUES('{a.Value.ToString("N")}', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-01T00:00:00.0000000+00:00', 0, '{b.Value.ToString("N")}', 1);
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, parent_session_id, fork_point_seq)
                VALUES('{b.Value.ToString("N")}', '2026-01-01T00:00:00.0000000+00:00',
                    '2026-01-01T00:00:00.0000000+00:00', 0, '{a.Value.ToString("N")}', 1);
                """;
            insert.ExecuteNonQuery();
        }

        var assertion33 = Assert.ThrowsAny<InvalidOperationException>(() => store.LoadTranscript(a));
        Assert.Matches("(?is)^.*exceeds\\ 64.*$", assertion33.Message);
    }

    [Fact]
    public void DanglingForkParentFailsTyped()
    {
        var missing = AgentSessionId.Create().Value.ToString("N");
        var fork = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath);
        Assert.Empty(store.ListSessions());
        using (var raw = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            raw.Open();
            using var insert = raw.CreateCommand();
            insert.CommandText =
                $"INSERT INTO sessions(id, created_at, last_activity_at, turn_count, parent_session_id, fork_point_seq) " +
                $"VALUES('{fork.Value:N}', '2026-01-01T00:00:00.0000000+00:00', " +
                $"'2026-01-01T00:00:00.0000000+00:00', 0, '{missing}', 1);";
            insert.ExecuteNonQuery();
        }

        var assertion34 = Assert.ThrowsAny<InvalidOperationException>(() => store.LoadTranscript(fork));
        Assert.Matches("(?is)^.*has\\ no\\ session\\ row.*$", assertion34.Message);
    }

    [Fact]
    public void ForkPreviewArrivesWithTheFirstOwnTurn()
    {
        var root = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        using var store = new SqliteTranscriptStore(_databasePath, () => "/repos/alpha");
        store.AppendTurn(root, Turn("a", identity: null, truncated: false,
            ("user", "Original question"), ("assistant", "Answer")), []);
        store.CreateForkSession(fork, root, forkPointSeq: 0, title: null);

        Assert.Null(store.ListSessions().Single(session => session.Id == fork).Preview);
        store.AppendTurn(fork, Turn("b", identity: null, truncated: false,
            ("user", "Fork question"), ("assistant", "Fork answer")), []);

        var descriptor = store.ListSessions().Single(session => session.Id == fork);
        Assert.Equal("Fork question", descriptor.Preview);
        Assert.Equal("/repos/alpha", descriptor.WorkspaceRoot);
    }

    [Fact]
    public void RefusesDatabasesWrittenByANewerSchema()
    {
        Directory.CreateDirectory(_databaseDirectory);
        using (var newer = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            newer.Open();
            using var bump = newer.CreateCommand();
            bump.CommandText = "PRAGMA user_version=99;";
            bump.ExecuteNonQuery();
        }

        using var store = new SqliteTranscriptStore(_databasePath);
        var assertion35 = Assert.ThrowsAny<InvalidOperationException>(() => store.ListSessions());
        Assert.Matches("(?is)^.*newer\\ build.*$", assertion35.Message);
    }

    [Fact]
    public void HandleEvictionPreservesPendingTitleUntilTheStoreIsReopened()
    {
        var id = AgentSessionId.Create();
        using (var cache = new TranscriptConnectionCache(1))
        using (var first = new SqliteTranscriptStore(_databasePath))
        using (var other = new SqliteTranscriptStore(_databasePath + ".second"))
        {
            first.UseCache(cache);
            other.UseCache(cache);
            var state = first.GetTitleState(id);
            var pending = state with { Title = "Preview", Mode = "initial", Initial = "pending", Revision = state.Revision + 1 };
            Assert.True(first.TrySetTitleState(id, state, pending));
            Assert.Empty(other.ListSessions());
            Assert.Equal(1, cache.OpenCount);
            Assert.Equal("pending", first.GetTitleState(id).Initial);
        }
        using var reopened = new SqliteTranscriptStore(_databasePath);
        Assert.Equal("settled", reopened.GetTitleState(id).Initial);
    }

    [Fact]
    public void FamilyLookupIndexesColdForksAndPreservesLiveStoreIdentityAcrossEviction()
    {
        SqliteTranscriptStore Open(AgentSessionId id) =>
            new(SqliteTranscriptStore.FamilyDatabasePath(_databaseDirectory, id));
        var family = AgentSessionId.Create();
        var fork = AgentSessionId.Create();
        using (var store = Open(family))
        {
            store.SetTitle(family, "root");
            store.CreateForkSession(fork, family, 0, "branch");
        }

        using var registry = new AgentSessionRegistry(_databaseDirectory, Open);
        Assert.Null(registry.ResolveFamily(AgentSessionId.Create()));
        Assert.Equal(family, registry.ResolveFamily(fork));
        var retained = registry.RequiredStore(family);
        for (var index = 0; index < AgentSessionRegistry.FamilyConnectionCapacity; index++)
            Assert.Empty(registry.RequiredStore(AgentSessionId.Create()).ListSessions());
        Assert.Same(retained, registry.RequiredStore(family));
        Assert.True(retained.ContainsSession(fork));
        Assert.Equal(AgentSessionRegistry.FamilyConnectionCapacity, registry.OpenFamilyConnections);
    }

    [Fact(Timeout = 10_000)]
    public async Task EncodedAppendYieldsUntilConnectionCapacityReturns()
    {
        using var cache = new TranscriptConnectionCache(1);
        using var store = new SqliteTranscriptStore(_databasePath);
        store.UseCache(cache);
        var id = AgentSessionId.Create();
        var turn = new AgentTranscriptTurn(AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "hello"), new ChatMessage(ChatRole.Assistant, "answer")]);
        Task append;
        using (await cache.ReserveAsync())
        {
            append = store.AppendEncodedTurnAsync(id, turn, [], AgentTranscriptEncoding.Encode(turn.Messages)).AsTask();
            Assert.False(append.IsCompleted);
        }
        await append.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(turn.RunId, Assert.Single(Assert.IsType<AgentTranscript>(store.LoadTranscript(id)).Turns).RunId);
    }

    [Fact(Timeout = 10_000)]
    public async Task CacheShutdownReleasesBlockedReservationsAndAcceptsLateReturns()
    {
        var cache = new TranscriptConnectionCache(1);
        try
        {
            using var occupied = await cache.ReserveAsync();
            var pending = cache.ReserveAsync().AsTask();
            Assert.False(pending.IsCompleted);
            cache.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.WaitAsync(TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.ReserveAsync().AsTask());
        }
        finally
        {
            cache.Dispose();
        }
    }

    [Fact]
    public void HistoryPagesShareAbsolutePositionsWithBoundaryLookups()
    {
        var queryCount = 0;
        using var store = new SqliteTranscriptStore(_databasePath) { BoundaryQueryStarted = () => queryCount++ };
        var session = AgentSessionId.Create();
        var first = Turn("1", null, false, ("user", "first"), ("assistant", "answer"));
        var second = Turn("2", null, false, ("user", "second"), ("assistant", "answer"));
        store.AppendTurn(session, first, []);
        store.AppendTurn(session, second, []);
        var page = store.ReadHistory(session, 1, 1, null);
        Assert.NotNull(page);
        Assert.Equal(second.RunId, Assert.Single(page.Value.Turns).RunId);
        Assert.Equal(2, store.FindCommittedTurnBoundaries(session, [second.RunId])[second.RunId]);
        Assert.Equal(0, queryCount);
    }

    [Fact]
    public void LoadedBoundariesAreSharedAndMissesRemainVisibleAfterCommit()
    {
        var queryCount = 0;
        using var store = new SqliteTranscriptStore(_databasePath) { BoundaryQueryStarted = () => queryCount++ };
        var session = AgentSessionId.Create();
        var first = Turn("1", null, false, ("user", "first"), ("assistant", "answer"));
        var second = Turn("2", null, false, ("user", "second"), ("assistant", "answer"));
        store.AppendTurn(session, first, []);
        Assert.NotNull(store.LoadTranscript(session));
        Assert.Equal(1, store.FindCommittedTurnBoundaries(session, [first.RunId])[first.RunId]);
        Assert.Equal(0, queryCount);
        Assert.Empty(store.FindCommittedTurnBoundaries(session, [second.RunId]));
        store.AppendTurn(session, second, []);
        Assert.Equal(2, store.FindCommittedTurnBoundaries(session, [first.RunId, second.RunId])[second.RunId]);
        var queries = queryCount;
        Assert.Equal(2, store.FindCommittedTurnBoundaries(session, [first.RunId, second.RunId]).Count);
        Assert.Equal(queries, queryCount);
    }

    private static AgentTranscriptTurn Turn(
        string runIdSuffix,
        AgentModelIdentity? identity,
        bool truncated,
        params (string Role, string Text)[] messages)
    {
        var chatMessages = messages.Select(pair => new ChatMessage(
            pair.Role == "user" ? ChatRole.User : ChatRole.Assistant,
            pair.Text)).ToArray();
        return new AgentTranscriptTurn(
            new AgentRunId(RunGuid(runIdSuffix)),
            chatMessages,
            identity,
            truncated);
    }

    private static Guid RunGuid(string suffix) =>
        Guid.Parse($"00000000-0000-0000-0000-{suffix.PadLeft(12, '0')}");
}
