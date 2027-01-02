using System.Globalization;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

public sealed class FrontendConversationViewTests
{
    [Fact]
    public void RuntimeNoticesAreDistinctFromUserInputInLiveAndReplayedViews()
    {
        var notice = new AgentRuntimeNotification(AgentRunId.Create(), 3, "Changed", 1);
        var frame = AgentEventFrameMapper.Render(notice);
        Assert.NotNull(frame);
        Assert.Equal("runtime.notification", frame.Type);
        var live = new FrontendConversationView("session");
        live.Start(notice.RunId.ToString(), "question");
        live.Publish(frame);
        live.Publish(frame);
        live.Publish(new FrontendEventFrame("repl.clear", RunId: notice.RunId.ToString()));
        var message = new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, notice.Text)
        {
            AdditionalProperties = new Microsoft.Extensions.AI.AdditionalPropertiesDictionary
            {
                [AgentRuntimeNotifications.SourceProperty] = "test"
            }
        };
        var mapped = FrontendTranscriptMapper.ToMessage(AgentTranscriptCodec.CreatePublicMessage(message));
        Assert.Equal("runtime", mapped.Role);
        var replay = new FrontendConversationView("session");
        replay.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("run", false, null,
                [new FrontendMessage("user", [new FrontendMessagePart("text", "question")]), mapped])
        ]));
        foreach (var view in new[] { live, replay })
        {
            var entries = view.Page(null, 80, null).Entries;
            Assert.Equal(["input", "display"], entries.Select(static entry => entry.Kind));
            Assert.Equal(notice.Text, entries[1].Preview);
            Assert.Equal(entries[1].Id, view.Locate(entries[1].InteractionId, 1).EntryId);
        }
    }

    [Fact]
    public void TurnContinuationMapsToDedicatedFrameAndPublishesDistinctLiveIndicator()
    {
        var continuation = new AgentTurnContinuationRequested(
            AgentRunId.Create(), 4, 2, 3, "Please add a regression test.", "missing coverage");
        var frame = AgentEventFrameMapper.Render(continuation);
        Assert.NotNull(frame);
        Assert.Equal("turn.continuation", frame.Type);
        Assert.Equal(2, frame.ContinuationAttempt);
        Assert.Equal(3, frame.MaxContinuations);
        Assert.Equal("Please add a regression test.", frame.Feedback);
        Assert.Equal("missing coverage", frame.Reason);

        var view = new FrontendConversationView("session");
        view.Start(continuation.RunId.Value.ToString("N"), "question");
        view.Publish(frame);
        view.Publish(frame);
        var page = view.Page(null, 80, null);
        var row = Assert.Single(page.Entries, entry => entry.Kind == "continuation");
        Assert.Equal("sealed", row.State);
        var text = view.Content(row.Id, row.ContentRevision, page.Epoch).Text;
        Assert.Contains("2/3", text);
        Assert.Contains("Please add a regression test.", text);
        Assert.Contains("missing coverage", text);

        var serialized = JsonSerializer.SerializeToElement(
            new FrontendEventFrame("turn.continuation", RunId: "run", ContinuationAttempt: 2,
                MaxContinuations: 3, Feedback: "feedback", Reason: "reason"),
            FrontendEventJsonContext.Default.FrontendEventFrame);
        Assert.Equal(2, serialized.GetProperty("continuationAttempt").GetInt32());
        Assert.Equal(3, serialized.GetProperty("maxContinuations").GetInt32());
        Assert.Equal("feedback", serialized.GetProperty("feedback").GetString());
        Assert.Equal("reason", serialized.GetProperty("reason").GetString());
    }

    [Fact]
    public void SeededContinuationFeedbackReplaysAsContinuationRow()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("run", false, null,
            [
                new FrontendMessage("user", [new FrontendMessagePart("text", "question")]),
                new FrontendMessage("continuation", [new FrontendMessagePart("text", "Please verify.")],
                    ContinuationAttempt: 2, ContinuationMax: 3, ContinuationReason: "missing coverage"),
                new FrontendMessage("assistant", [new FrontendMessagePart("text", "answer")])
            ])
        ]));
        var page = view.Page(null, 80, null);
        var continuation = Assert.Single(page.Entries, entry => entry.Kind == "continuation");
        var content = view.Content(continuation.Id, continuation.ContentRevision, page.Epoch);
        Assert.Contains("2/3", content.Text);
        Assert.Contains("Please verify.", content.Text);
        Assert.Contains("missing coverage", content.Text);
        var presentation = Assert.IsType<FrontendContinuationPresentation>(
            content.Presentation?.Value?.Deserialize(
                FrontendViewJsonContext.Default.FrontendContinuationPresentation));
        Assert.Equal(2, presentation.Attempt);
        Assert.Equal(3, presentation.MaxContinuations);
        Assert.Equal("Please verify.", presentation.Feedback);
        Assert.Equal("missing coverage", presentation.Reason);
    }

    [Fact]
    public void SeededSystemMessagesStayOrdinaryMessages()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("run", false, null,
            [
                new FrontendMessage("user", [new FrontendMessagePart("text", "question")]),
                new FrontendMessage("system", [new FrontendMessagePart("text", "System note.")])
            ])
        ]));
        var page = view.Page(null, 80, null);
        Assert.DoesNotContain(page.Entries, entry => entry.Kind == "continuation");
        Assert.Contains(page.Entries, entry => entry is { Kind: "message", Preview: "System note." });
    }

    [Fact]
    public void ToolFinishedNoteSurvivesProjectionWithoutEnteringTheResultEnvelope()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "call", Tool: "read"));
        using var result = JsonDocument.Parse("""{"status":"ok","value":"redacted"}""");
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "call",
            Result: result.RootElement, Note: "Removed personal data."));
        var page = view.Page(null, 80, null);
        var row = Assert.Single(page.Entries, entry => entry.Kind == "tool");
        var content = view.Content(row.Id, row.ContentRevision, page.Epoch);
        Assert.Contains("Removed personal data.", content.Text);
        var tool = Assert.IsType<FrontendViewTool>(
            content.Presentation?.Value?.Deserialize(FrontendViewJsonContext.Default.FrontendViewTool));
        Assert.Equal("Removed personal data.", tool.Note);
        Assert.Equal("redacted", tool.Result?.GetProperty("value").GetString());
        Assert.DoesNotContain("Removed personal data.", tool.Result?.GetRawText() ?? "");
    }

    [Fact]
    public void SeededToolResultNoteSurvivesTranscriptReplay()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("run", false, null,
            [
                new FrontendMessage("user", [new FrontendMessagePart("text", "question")]),
                new FrontendMessage("assistant", [
                    new FrontendMessagePart("tool_call", CallId: "provider-call", Name: "read")
                ]),
                new FrontendMessage("tool", [
                    new FrontendMessagePart("tool_result", CallId: "provider-call",
                        Value: JsonSerializer.SerializeToElement(new { status = "ok", value = "redacted" }),
                        Note: "Removed personal data.")
                ])
            ])
        ]));
        var page = view.Page(null, 80, null);
        var row = Assert.Single(page.Entries, entry => entry.Kind == "tool");
        var content = view.Content(row.Id, row.ContentRevision, page.Epoch);
        Assert.Contains("Removed personal data.", content.Text);
        var tool = Assert.IsType<FrontendViewTool>(
            content.Presentation?.Value?.Deserialize(FrontendViewJsonContext.Default.FrontendViewTool));
        Assert.Equal("Removed personal data.", tool.Note);
    }

    [Fact]
    public void MessageTextJoinsEveryTextPartForDisplayAndSearch()
    {
        var message = new FrontendMessage("assistant", [
            new FrontendMessagePart("text", Text: "[Documentation][ref]"),
            new FrontendMessagePart("text", Text: "[ref]: https://example.com")
        ]);
        Assert.Equal("[Documentation][ref]\n[ref]: https://example.com",
            FrontendTranscriptMapper.MessageText(message));
    }

    [Fact]
    public void CancelledToolResultLocatesTheLiveRowByTranscriptIdentity()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "input");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "agent-call", Tool: "read")
        { TranscriptCallId = "provider-call" });
        view.Publish(new FrontendEventFrame("run.failed", RunId: "run", Code: "cancelled"));
        var location = view.Locate("run", 2,
            new FrontendMessage("tool", [new FrontendMessagePart("tool_result", CallId: "provider-call")]));
        Assert.True(location.Available, "Interrupted tool results must still resolve after the live activity row is sealed.");
        Assert.Equal("run:tool:agent-call", location.EntryId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ToolOnlyMessagesLocateTheSeededActivityRow(int messageIndex)
    {
        var messages = new FrontendMessage[]
        {
            new("user", [new FrontendMessagePart("text", "input")]),
            new("assistant", [new FrontendMessagePart("tool_call", CallId: "provider-call", Name: "read")]),
            new("tool", [new FrontendMessagePart("tool_result", CallId: "provider-call")])
        };
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1, [new FrontendTranscriptTurn("run", false, null, messages)]));
        var tool = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        var location = view.Locate("run", messageIndex, messages[messageIndex]);
        Assert.True(location.Available, "A committed tool call/result must resolve to its seeded activity row.");
        Assert.Equal(tool.Id, location.EntryId);
        Assert.Equal(tool.ContentRevision, location.Revision);
    }

    [Fact]
    public void FetchDiagnosticsSurviveTheConversationDisplayLimit()
    {
        const string toolResult = """
            {"status":"ok","value":{"contentType":"text/html","truncated":true,"bodyTruncated":true,"contentTruncated":false,"content":"PAYLOAD"}}
            """;
        using var result = JsonDocument.Parse(toolResult.Replace("PAYLOAD", new string('x', 70_000),
            StringComparison.Ordinal));
        var view = new FrontendConversationView("session");
        view.Start("run", "input");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "fetch", Tool: "web_fetch"));
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "fetch", Result: result.RootElement));

        var row = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        Assert.True(row.Truncated);
        Assert.Equal(new FrontendFetchDiagnostics("text/html", true, true, false), row.Fetch);
    }

    [Fact]
    public void SeededTurnsCarryTheirUsageOnTheReplyRowAndLiveRunsAttachItOnCompletion()
    {
        var usage = new FrontendUsage(80, 20, 100, 40, 6, 3);
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("stored", false, null,
            [
                new FrontendMessage("user", [new FrontendMessagePart("text", "question")]),
                new FrontendMessage("assistant", [new FrontendMessagePart("text", "answer")])
            ], Usage: usage)
        ]));

        var reply = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "message");
        Assert.Equal(usage, reply.Usage);
        Assert.Null(Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "input").Usage);

        view.Start("live", "next question");
        view.Publish(new FrontendEventFrame("message.completed", RunId: "live", MessageId: "m",
            AgentMessage: new FrontendMessage("assistant", [new FrontendMessagePart("text", "next answer")])));
        view.Publish(new FrontendEventFrame("run.completed", RunId: "live", Usage: new FrontendUsage(9, 4, 13)));
        var live = Assert.Single(view.Page(null, 80, null).Entries,
            entry => entry is { Kind: "message", InteractionId: "live" });
        Assert.Equal(new FrontendUsage(9, 4, 13), live.Usage);
    }

    [Fact]
    public void VersionOneFixturesRoundTripWithNativeAotMetadataAndTolerateUnknownFields()
    {
        using var stream = typeof(FrontendConversationViewTests).Assembly.GetManifestResourceStream(
            "Maieutics.Product.Tests.Fixtures.conversation-view-v1.json") ?? throw new InvalidOperationException("Missing view wire fixture");
        using var fixture = JsonDocument.Parse(stream);
        foreach (var name in new[] { "snapshot", "change", "committedChange" })
        {
            var expected = fixture.RootElement.GetProperty(name);
            var extended = expected.GetRawText().Replace("\"type\":", "\"futureField\":true,\"type\":", StringComparison.Ordinal);
            var frame = JsonSerializer.Deserialize(extended, FrontendViewJsonContext.Default.FrontendViewFrame);
            Assert.NotNull(frame);
            var actual = JsonSerializer.SerializeToElement(frame, FrontendViewJsonContext.Default.FrontendViewFrame);
            Assert.True(JsonElement.DeepEquals(expected, actual), $"The {name} v1 wire fixture changed.");
        }
        foreach (var name in new[] { "content", "richContent" })
        {
            var content = fixture.RootElement.GetProperty(name);
            var body = content.Deserialize(FrontendViewJsonContext.Default.FrontendViewContent);
            Assert.NotNull(body);
            Assert.True(JsonElement.DeepEquals(content, JsonSerializer.SerializeToElement(body, FrontendViewJsonContext.Default.FrontendViewContent)));
        }
    }

    [Fact]
    public void AppendOperationsSerializeAtTheProtocolShapeAndKeepUpsertsCompatible()
    {
        var frame = new FrontendViewFrame("view.change", Change: new FrontendViewChange("epoch", "7", "8", 2,
        [
            FrontendViewOperation.Append("run:message:answer", "7", "8", "delta"),
            FrontendViewOperation.Upsert(new FrontendViewEntry("run:message:answer", 1, "run", "message", "8", "preview", "open"))
        ]));
        var operations = JsonSerializer.SerializeToElement(frame, FrontendViewJsonContext.Default.FrontendViewFrame)
            .GetProperty("change").GetProperty("operations");
        var append = operations[0];
        Assert.Equal("append", append.GetProperty("type").GetString());
        Assert.Equal("run:message:answer", append.GetProperty("id").GetString());
        Assert.Equal("7", append.GetProperty("baseRevision").GetString());
        Assert.Equal("8", append.GetProperty("revision").GetString());
        Assert.Equal("delta", append.GetProperty("text").GetString());
        Assert.False(append.TryGetProperty("entry", out _));
        var upsert = operations[1];
        Assert.Equal("upsert", upsert.GetProperty("type").GetString());
        Assert.True(upsert.TryGetProperty("entry", out var entry));
        Assert.Equal("run:message:answer", entry.GetProperty("id").GetString());
        Assert.False(upsert.TryGetProperty("text", out _));
    }
    [Fact]
    public void PagesContainOnlyTheRequestedIndexWindowAndBodiesAreSeparate()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
            [new FrontendTranscriptTurn("stored", false, null, Enumerable.Range(0, 200)
                .Select(index => new FrontendMessage("user", [new FrontendMessagePart("text", $"body {index}")])).ToArray())]));
        var tail = view.Page(null, 80, null);
        Assert.Equal(200, tail.Total);
        Assert.Equal(80, tail.Entries.Length);
        Assert.Equal(120, tail.Entries[0].Ordinal);
        var page = view.Page(40, 3, tail.Epoch);
        Assert.Equal([40, 41, 42], page.Entries.Select(entry => entry.Ordinal));
        var entry = page.Entries[1];
        Assert.Equal("body 41", view.Content(entry.Id, entry.ContentRevision, tail.Epoch).Text);
        Assert.Equal(tail.Revision, page.Revision);
    }

    [Theory]
    [InlineData("run.completed", null)]
    [InlineData("run.failed", "run_cancelled")]
    public void ParentTerminalSealsAStillRunningChildRowAsInterrupted(string terminal, string? code)
    {
        var view = new FrontendConversationView("session");
        view.Start("parent", "question");
        view.Publish(new FrontendEventFrame("run.started", RunId: "detached"));
        view.Publish(new FrontendEventFrame("text.delta", RunId: "detached", MessageId: "answer", Text: "working"));
        Assert.Equal(1, view.PendingChildRunCount);

        view.Publish(new FrontendEventFrame(terminal, RunId: "parent", Code: code, Message: "parent stopped"));

        var page = view.Page(null, 80, null);
        var row = Assert.Single(page.Entries, entry => entry.Id == "detached:child-run");
        Assert.Equal("child-run", row.Kind);
        Assert.Equal("sealed", row.State);
        var summary = view.Content(row.Id, row.ContentRevision, page.Epoch).Text;
        Assert.StartsWith("Subagent run interrupted", summary);
        Assert.DoesNotContain("completed", summary);
        Assert.Equal(0, view.PendingChildRunCount);
    }

    [Fact]
    public void ChildActivityAtEntryCapacityDoesNotPublishAnEmptyChange()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
            [new FrontendTranscriptTurn("stored", false, null, Enumerable.Range(0, 99_999)
                .Select(_ => new FrontendMessage("assistant", [new FrontendMessagePart("text", "x")]))
                .ToArray())]));
        // The next row is the capacity marker, so no child-run row can be created afterwards.
        view.Start("parent", "question");
        var before = view.Page(null, 1, null).Revision;
        view.Publish(new FrontendEventFrame("run.started", RunId: "child"));
        Assert.Equal(before, view.Page(null, 1, null).Revision);
    }

    [Fact(Timeout = 10_000)]
    public async Task SnapshotSubscriptionFenceAndPageWatermarksRemainContiguous()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
            [new FrontendTranscriptTurn("stored", false, null, [new FrontendMessage("user", [new FrontendMessagePart("text", "old")])])]));
        var (snapshot, channel) = view.Subscribe();
        try
        {
            var page = Assert.IsType<FrontendViewPage>(snapshot.Page);
            view.Start("run", "question");
            var change = Assert.IsType<FrontendViewChange>((await channel.Reader.ReadAsync(TestContext.Current.CancellationToken)).Change);
            Assert.Equal(page.Revision, change.BaseRevision);
            Assert.Equal(2, change.Total);
            Assert.Equal("question", EntryOf(Assert.Single(change.Operations)).Preview);
            var advanced = view.Page(0, 1, page.Epoch);
            Assert.Equal(change.Revision, advanced.Revision);
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "first"));
            var next = Assert.IsType<FrontendViewChange>((await channel.Reader.ReadAsync(TestContext.Current.CancellationToken)).Change);
            Assert.Equal(advanced.Revision, next.BaseRevision);
        }
        finally { view.Unsubscribe(channel); }
    }

    [Fact]
    public void OpenBlocksServeTheirCurrentRevisionWhileSealedBlocksRejectStaleReads()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "first"));
        var page = view.Page(null, 80, null);
        var entry = page.Entries[^1];
        view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: " second"));
        var current = view.Page(null, 80, page.Epoch).Entries[^1];
        var caughtUp = view.Content(entry.Id, entry.ContentRevision, page.Epoch);
        Assert.Equal(current.ContentRevision, caughtUp.Revision);
        Assert.Equal("first second", caughtUp.Text);
        var future = (long.Parse(current.ContentRevision, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        Assert.Equal("content_revision_gap", Assert.Throws<FrontendFailureException>(() => view.Content(entry.Id, future, page.Epoch)).Code);
        view.Publish(new FrontendEventFrame("run.failed", RunId: "run", Code: "cancelled", Message: "cancelled"));
        Assert.All(view.Page(null, 80, page.Epoch).Entries, row => Assert.Equal("sealed", row.State));
        Assert.Equal("content_revision_gap", Assert.Throws<FrontendFailureException>(() => view.Content(entry.Id, entry.ContentRevision, page.Epoch)).Code);
        Assert.Equal("epoch_changed", Assert.Throws<FrontendFailureException>(() => view.Page(0, 1, "other")).Code);
        Assert.Equal("invalid_request", Assert.Throws<FrontendFailureException>(() => view.Page(-1, 1, page.Epoch)).Code);
    }

    [Theory]
    [InlineData("run.completed", null)]
    [InlineData("run.failed", "cancelled")]
    [InlineData("run.failed", "agent_error")]
    public void ChildRunActivityBecomesOneOpenChildRowAndSealsOnItsTerminalFrame(string terminal, string? code)
    {
        var view = new FrontendConversationView("session");
        view.Start("parent", "question");
        view.Publish(new FrontendEventFrame("text.delta", RunId: "parent", MessageId: "parent-answer", Text: "parent"));
        view.Publish(new FrontendEventFrame("run.started", RunId: "child"));
        view.Publish(new FrontendEventFrame("tool.started", RunId: "child", CallId: "tool", Tool: "read"));
        for (var index = 0; index < 64; index++)
        {
            view.Publish(new FrontendEventFrame("text.delta", RunId: "child", MessageId: "answer",
                Text: $"partial child {index}"));
        }
        view.Publish(new FrontendEventFrame("reasoning.delta", RunId: "child", MessageId: "summary", Text: "summary"));
        view.Publish(new FrontendEventFrame("message.completed", RunId: "child", MessageId: "answer",
            AgentMessage: new FrontendMessage("assistant", [new FrontendMessagePart("text", "child report")])));

        var running = view.Page(null, 80, null);
        var open = Assert.Single(running.Entries, entry => entry.InteractionId == "child");
        Assert.Equal("child-run", open.Kind);
        Assert.Equal("open", open.State);
        Assert.DoesNotContain(running.Entries, entry => entry.InteractionId == "child" && entry.Kind != "child-run");
        var parentEntry = Assert.Single(running.Entries, entry => entry.Id == "parent:message:parent-answer");
        Assert.Equal("parent", view.Content(parentEntry.Id, parentEntry.ContentRevision, running.Epoch).Text);

        view.Publish(new FrontendEventFrame(terminal, RunId: "child", Code: code, Message: "child stopped"));

        var settled = view.Page(null, 80, null);
        var sealedRow = Assert.Single(settled.Entries, entry => entry.InteractionId == "child");
        Assert.Equal("child-run", sealedRow.Kind);
        Assert.Equal("sealed", sealedRow.State);
        var summary = view.Content(sealedRow.Id, sealedRow.ContentRevision, settled.Epoch).Text;
        Assert.StartsWith("Subagent run ", summary);
        Assert.True(summary.Length <= 240, "The child-run summary must stay bounded.");
        Assert.DoesNotContain("partial child", summary);
        Assert.DoesNotContain("child report", summary);
        Assert.Equal("open", Assert.Single(settled.Entries, entry => entry.Id == "parent:message:parent-answer").State);
    }

    [Fact]
    public void EachChildRunOwnsExactlyOneChildRunRow()
    {
        var view = new FrontendConversationView("session");
        view.Start("parent", "question");
        foreach (var child in new[] { "child-a", "child-b" })
        {
            view.Publish(new FrontendEventFrame("run.started", RunId: child));
            view.Publish(new FrontendEventFrame("tool.started", RunId: child, CallId: "tool", Tool: "read"));
            view.Publish(new FrontendEventFrame("run.completed", RunId: child));
        }

        var rows = view.Page(null, 80, null).Entries.Where(entry => entry.Kind == "child-run").ToArray();
        Assert.Equal(["child-a", "child-b"], rows.Select(row => row.InteractionId));
        Assert.All(rows, row => Assert.Equal("sealed", row.State));
        Assert.DoesNotContain(view.Page(null, 80, null).Entries,
            entry => entry.Kind is "message" or "tool" && entry.InteractionId is "child-a" or "child-b");
    }

    [Fact(Timeout = 10_000)]
    public async Task SlowSubscriberFailsExplicitlyWithoutStoppingTheProducer()
    {
        var view = new FrontendConversationView("session");
        var (_, channel) = view.Subscribe();
        view.Start("run", "question");
        for (var index = 0; index < 300; index++)
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "x"));
        while (channel.Reader.TryRead(out _)) { }
        var failure = await Assert.ThrowsAsync<FrontendFailureException>(() => channel.Reader.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal("view_backpressure", failure.Code);
        var page = view.Page(null, 80, null);
        var entry = page.Entries[^1];
        Assert.Equal(300, view.Content(entry.Id, entry.ContentRevision, page.Epoch).Text.Length);
        view.Unsubscribe(channel);
    }

    [Fact]
    public void OversizedLiveBodyHasAnExplicitBoundedPreview()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", new string('中', 100_000));
        var page = view.Page(null, 80, null);
        var entry = Assert.Single(page.Entries);
        var body = view.Content(entry.Id, entry.ContentRevision, page.Epoch).Text;
        Assert.Equal(64_000, body.Length);
        Assert.True(entry.Truncated);
        Assert.Equal(240, entry.Preview.Length);
    }
    [Fact]
    public void RichDisplayKeepsStructuredDataAtItsExactRevisionAndUpdatesInPlace()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "input");
        using var first = JsonDocument.Parse("""{"application/vnd.maieutics.vue+json":{"version":1,"format":"sfc","source":"<template><button>First</button></template>"},"text/plain":"fallback"}""");
        view.Publish(new FrontendEventFrame("repl.display", RunId: "run", DisplayId: "display", Data: first.RootElement));
        var page = view.Page(null, 80, null);
        var entry = page.Entries[^1];
        var content = view.Content(entry.Id, entry.ContentRevision, page.Epoch);
        var presentation = Assert.IsType<FrontendViewPresentation>(content.Presentation);
        Assert.Equal("fallback", content.Text);
        Assert.Equal("mime", presentation.Kind);
        Assert.True(JsonElement.DeepEquals(first.RootElement, presentation.Value ?? default));
        using var second = JsonDocument.Parse("""{"application/vnd.maieutics.form+json":{"version":1,"modelId":"form","state":{"fields":[],"values":{}}}}""");
        view.Publish(new FrontendEventFrame("repl.updateDisplay", RunId: "run", DisplayId: "display", Data: second.RootElement));
        var updated = view.Page(null, 80, null).Entries[^1];
        Assert.Equal(entry.Id, updated.Id);
        Assert.Equal(page.Total, view.Page(null, 80, null).Total);
        Assert.NotEqual(entry.ContentRevision, updated.ContentRevision);
        Assert.Equal("content_revision_gap", Assert.Throws<FrontendFailureException>(() => view.Content(entry.Id, entry.ContentRevision, page.Epoch)).Code);
        Assert.True(JsonElement.DeepEquals(second.RootElement, view.Content(updated.Id, updated.ContentRevision, page.Epoch).Presentation?.Value ?? default));
        view.Publish(new FrontendEventFrame("repl.clear", RunId: "run"));
        var cleared = view.Page(null, 80, null).Entries[^1];
        Assert.Null(view.Content(cleared.Id, cleared.ContentRevision, page.Epoch).Presentation);
    }

    [Fact]
    public void ToolArgumentsAndResultsStayStructuredAndInterruptedToolsStopRunning()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "input");
        using var arguments = JsonDocument.Parse("""{"path":"workspace://local/a","count":3}""");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "read", Tool: "read", Arguments: arguments.RootElement));
        view.Publish(new FrontendEventFrame("run.failed", RunId: "run", Code: "cancelled"));
        var page = view.Page(null, 80, null);
        var entry = Assert.Single(page.Entries, row => row.Kind == "tool");
        var content = view.Content(entry.Id, entry.ContentRevision, page.Epoch);
        var tool = content.Presentation?.Value?.Deserialize(FrontendViewJsonContext.Default.FrontendViewTool);
        Assert.NotNull(tool);
        Assert.Equal("error", tool.Status);
        Assert.True(JsonElement.DeepEquals(arguments.RootElement, tool.Arguments ?? default));
        Assert.Equal("sealed", entry.State);
    }

    [Fact]
    public void OversizedPresentationFallsBackWithoutRetainingPartialExecutableData()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "input");
        using var display = JsonDocument.Parse("{\"application/json\":\"" + new string('x', 100_000) + "\"}");
        view.Publish(new FrontendEventFrame("repl.display", RunId: "run", DisplayId: "display", Data: display.RootElement));
        var page = view.Page(null, 80, null);
        var entry = page.Entries[^1];
        var content = view.Content(entry.Id, entry.ContentRevision, page.Epoch);
        Assert.Null(content.Presentation);
        Assert.Equal("", content.Text);
        Assert.Equal("richContent", entry.StatusKey);
        Assert.True(entry.Truncated);
    }

    [Theory]
    [InlineData(false, "tool.finished")]
    [InlineData(false, "run.completed")]
    [InlineData(false, "run.failed")]
    [InlineData(true, "tool.finished")]
    [InlineData(true, "run.completed")]
    [InlineData(true, "run.failed")]
    public void TruncatedToolTerminationPreservesItsLastKnownPreview(bool sharedCapacity, string terminal)
    {
        var view = new FrontendConversationView("session");
        if (sharedCapacity)
            for (var index = 0; index < 62; index++)
                view.Start($"filler-{index}", new string('x', 64_000));
        view.Start("run", "input");
        using var arguments = JsonDocument.Parse("{\"path\":\"retained-" + new string('x', sharedCapacity ? 20_000 : 100_000) + "\"}");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "call", Tool: "read_known_file", Arguments: arguments.RootElement));
        var page = view.Page(null, 80, null);
        var entry = Assert.Single(page.Entries, row => row.Kind == "tool");
        var before = view.Content(entry.Id, entry.ContentRevision, page.Epoch);
        Assert.Null(before.Presentation);
        Assert.Contains("read_known_file", before.Text, StringComparison.Ordinal);
        Assert.Contains("retained-", before.Text, StringComparison.Ordinal);
        Assert.True(entry.Truncated);

        using var result = JsonDocument.Parse("""{"status":"ok","value":"finished"}""");
        view.Publish(new FrontendEventFrame(terminal, RunId: "run", CallId: "call", Result: result.RootElement, Code: "cancelled"));
        var sealedEntry = Assert.Single(view.Page(null, 80, null).Entries, row => row.Id == entry.Id);
        Assert.Equal("sealed", sealedEntry.State);
        Assert.Equal(entry.ContentRevision, sealedEntry.ContentRevision);
        Assert.Equal(before, view.Content(sealedEntry.Id, sealedEntry.ContentRevision, page.Epoch));
    }

    [Theory]
    [InlineData("run.completed", false, "assistant")]
    [InlineData("run.completed", true, "markdown")]
    [InlineData("run.failed", false, "markdown")]
    public void AssistantExecutionRequiresSuccessfulUntruncatedRunCompletion(string terminal, bool truncated, string expected)
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "<button>input is always passive</button>");
        view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "<button>reply</button>"));
        view.Publish(new FrontendEventFrame("message.completed", RunId: "run", MessageId: "answer",
            AgentMessage: new FrontendMessage("assistant", [new FrontendMessagePart("text", "<button>reply</button>")])));
        var page = view.Page(null, 80, null);
        var entry = Assert.Single(page.Entries, row => row.Kind == "message");
        Assert.Equal("markdown", view.Content(entry.Id, entry.ContentRevision, page.Epoch).Presentation?.Kind);
        var input = Assert.Single(page.Entries, row => row.Kind == "input");
        Assert.Null(view.Content(input.Id, input.ContentRevision, page.Epoch).Presentation);
        view.Publish(new FrontendEventFrame(terminal, RunId: "run", Truncated: truncated, Code: "cancelled"));
        var completed = Assert.Single(view.Page(null, 80, null).Entries, row => row.Kind == "message");
        Assert.Equal(expected, view.Content(completed.Id, completed.ContentRevision, page.Epoch).Presentation?.Kind);
    }

    [Theory]
    [InlineData(false, "assistant")]
    [InlineData(true, "markdown")]
    public void RestoredAssistantExecutionUsesCanonicalTurnTruncation(bool truncated, string expected)
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
            [new FrontendTranscriptTurn("run", truncated, null, [new FrontendMessage("assistant", [new FrontendMessagePart("text", "reply")])])]));
        var page = view.Page(null, 80, null);
        var entry = Assert.Single(page.Entries);
        Assert.Equal(expected, view.Content(entry.Id, entry.ContentRevision, page.Epoch).Presentation?.Kind);
    }

    [Fact]
    public void StreamingDeltasAppendToTheOpenRowAndSealingReplacesIt()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        var (snapshot, channel) = view.Subscribe();
        try
        {
            var epoch = Assert.IsType<FrontendViewPage>(snapshot.Page).Epoch;
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "Hel"));
            Assert.True(channel.Reader.TryRead(out var createdFrame));
            var creation = Assert.Single(Assert.IsType<FrontendViewChange>(createdFrame.Change).Operations);
            Assert.Equal("upsert", creation.Type);
            var row = Assert.IsType<FrontendViewEntry>(creation.Entry);
            Assert.Equal("open", row.State);

            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "lo "));
            Assert.True(channel.Reader.TryRead(out var appendedFrame));
            var change = Assert.IsType<FrontendViewChange>(appendedFrame.Change);
            var append = Assert.Single(change.Operations);
            Assert.Equal("append", append.Type);
            Assert.Null(append.Entry);
            Assert.Equal(row.Id, append.Id);
            Assert.Equal(row.ContentRevision, append.BaseRevision);
            Assert.Equal(change.Revision, append.Revision);
            Assert.Equal("lo ", append.Text);
            var open = Assert.Single(view.Page(null, 80, epoch).Entries, entry => entry.Id == row.Id);
            Assert.Equal(append.Revision, open.ContentRevision);
            Assert.Equal("Hello ", view.Content(open.Id, open.ContentRevision, epoch).Text);

            view.Publish(new FrontendEventFrame("message.completed", RunId: "run", MessageId: "answer",
                AgentMessage: new FrontendMessage("assistant", [new FrontendMessagePart("text", "Hello world")])));
            Assert.True(channel.Reader.TryRead(out var sealedFrame));
            var seal = Assert.Single(Assert.IsType<FrontendViewChange>(sealedFrame.Change).Operations);
            Assert.Equal("upsert", seal.Type);
            var sealedEntry = Assert.IsType<FrontendViewEntry>(seal.Entry);
            Assert.Equal("sealed", sealedEntry.State);
            Assert.Equal("Hello world", view.Content(sealedEntry.Id, sealedEntry.ContentRevision, epoch).Text);

            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "!"));
            Assert.True(channel.Reader.TryRead(out var reopenedFrame));
            var reopened = Assert.Single(Assert.IsType<FrontendViewChange>(reopenedFrame.Change).Operations);
            Assert.Equal("upsert", reopened.Type);
            Assert.Equal("open", Assert.IsType<FrontendViewEntry>(reopened.Entry).State);

            view.Publish(new FrontendEventFrame("run.completed", RunId: "run"));
            Assert.True(channel.Reader.TryRead(out var completedFrame));
            var completion = Assert.Single(Assert.IsType<FrontendViewChange>(completedFrame.Change).Operations);
            Assert.Equal("upsert", completion.Type);
            var completedEntry = Assert.IsType<FrontendViewEntry>(completion.Entry);
            Assert.Equal("sealed", completedEntry.State);
            Assert.Equal("Hello world!", view.Content(completedEntry.Id, completedEntry.ContentRevision, epoch).Text);
        }
        finally { view.Unsubscribe(channel); }
    }

    [Theory]
    [InlineData("text.delta")]
    [InlineData("reasoning.delta")]
    public void LongOpenRowsAppendWithoutReplacingTheirStablePreview(string kind)
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        var (snapshot, channel) = view.Subscribe();
        try
        {
            var epoch = Assert.IsType<FrontendViewPage>(snapshot.Page).Epoch;
            var frame = new FrontendEventFrame(kind, RunId: "run", MessageId: "answer", Text: new string('a', 240));
            view.Publish(frame);
            Assert.True(channel.Reader.TryRead(out var initial));
            var row = Assert.IsType<FrontendViewEntry>(Assert.Single(Assert.IsType<FrontendViewChange>(initial.Change).Operations).Entry);
            var delta = frame with { Text = "b" };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var index = 0; index < 10000; index++)
            {
                view.Publish(delta);
                Assert.True(channel.Reader.TryRead(out var next));
                Assert.Equal("append", Assert.Single(Assert.IsType<FrontendViewChange>(next.Change).Operations).Type);
            }
            TestContext.Current.TestOutputHelper?.WriteLine($"Ten thousand {kind} operations took {clock.Elapsed}");
            var last = Assert.Single(view.Page(null, 80, epoch).Entries, entry => entry.Id == row.Id);
            Assert.Same(row.Preview, last.Preview);
            Assert.Equal(frame.Text + new string('b', 10000), view.Content(last.Id, last.ContentRevision, epoch).Text);
        }
        finally { view.Unsubscribe(channel); }
    }

    [Fact]
    public void EmptyStreamingDeltasAdvanceNeitherTheRevisionNorTheSubscription()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        var (snapshot, channel) = view.Subscribe();
        try
        {
            var epoch = Assert.IsType<FrontendViewPage>(snapshot.Page).Epoch;
            var revision = view.Page(null, 80, epoch).Revision;
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: null));
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: ""));
            view.Publish(new FrontendEventFrame("reasoning.delta", RunId: "run", MessageId: "answer", Text: ""));
            Assert.False(channel.Reader.TryRead(out _));
            Assert.Equal(revision, view.Page(null, 80, epoch).Revision);
            Assert.DoesNotContain(view.Page(null, 80, epoch).Entries, row => row.Kind is "message" or "reasoning-summary");
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "token"));
            Assert.True(channel.Reader.TryRead(out var frame));
            Assert.Equal(revision, Assert.IsType<FrontendViewChange>(frame.Change).BaseRevision);
        }
        finally { view.Unsubscribe(channel); }
    }

    [Fact]
    public void AppendsNeverExceedTheSharedRetentionBudget()
    {
        var view = new FrontendConversationView("session");
        for (var index = 0; index < 62; index++)
            view.Start($"filler-{index}", new string('x', 64_000));
        view.Start("filler-tight", new string('x', 31_982));
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "a"));
        // Only ten characters remain in the shared budget: the next delta must take the bounded
        // replacement path instead of appending past MaximumRetainedCharacters.
        view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('b', 12)));
        Assert.True(view.RetainedCharacters <= 4_000_000, "the append path exceeded the shared retention budget");
        var entry = view.Page(null, 80, null).Entries[^1];
        Assert.Equal("message", entry.Kind);
        Assert.True(entry.Truncated, "the bounded replacement must flag its truncation");
    }

    [Fact]
    public void DeltaThatWouldExceedTheBodyLimitFallsBackToATruncatingUpsert()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        var epoch = view.Page(null, 80, null).Epoch;
        var (_, channel) = view.Subscribe();
        try
        {
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('a', 32_000)));
            Assert.True(channel.Reader.TryRead(out _));
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('b', 32_001)));
            Assert.True(channel.Reader.TryRead(out var fallbackFrame));
            var operation = Assert.Single(Assert.IsType<FrontendViewChange>(fallbackFrame.Change).Operations);
            Assert.Equal("upsert", operation.Type);
            var entry = Assert.IsType<FrontendViewEntry>(operation.Entry);
            var body = view.Content(entry.Id, entry.ContentRevision, epoch);
            Assert.Equal(64_000, body.Text.Length);
            Assert.True(entry.Truncated);
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: "ignored"));
            Assert.False(channel.Reader.TryRead(out _));
        }
        finally { view.Unsubscribe(channel); }
    }

    [Fact]
    public void DeltaThatWouldCrossTheSharedBudgetAppendsUntilItFallsBackToATruncatingUpsert()
    {
        var view = new FrontendConversationView("session");
        for (var index = 0; index < 62; index++)
            view.Start($"filler-{index}", new string('x', 64_000));
        view.Start("run", "input");
        var epoch = view.Page(null, 80, null).Epoch;
        var (_, channel) = view.Subscribe();
        try
        {
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('a', 1_000)));
            Assert.True(channel.Reader.TryRead(out _));
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('b', 30_000)));
            Assert.True(channel.Reader.TryRead(out var appendedFrame));
            var appended = Assert.Single(Assert.IsType<FrontendViewChange>(appendedFrame.Change).Operations);
            Assert.Equal("append", appended.Type);
            view.Publish(new FrontendEventFrame("text.delta", RunId: "run", MessageId: "answer", Text: new string('c', 1_000)));
            Assert.True(channel.Reader.TryRead(out var fallbackFrame));
            var operation = Assert.Single(Assert.IsType<FrontendViewChange>(fallbackFrame.Change).Operations);
            Assert.Equal("upsert", operation.Type);
            var entry = Assert.IsType<FrontendViewEntry>(operation.Entry);
            var body = view.Content(entry.Id, entry.ContentRevision, epoch);
            Assert.True(entry.Truncated);
            Assert.True(body.Text.Length < 32_000, "The shared budget must bound the retained body, not the dropped delta.");
        }
        finally { view.Unsubscribe(channel); }
    }

    private static FrontendViewEntry EntryOf(FrontendViewOperation operation) =>
        Assert.IsType<FrontendViewEntry>(operation.Entry);

}
