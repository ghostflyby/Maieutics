using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Frontend;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

public sealed class InlinePresentationTests
{
    [Fact]
    public void PluginToolProtocolExtractsAndStripsInvalidPresentation()
    {
        using var response = JsonDocument.Parse("""
            {"outcome":"ok","value":{"answer":1},"presentation":{
              "summary":"Sorted","badge":{"label":"ok","tone":"success"},
              "blocks":[{"kind":"table","columns":["a"],"rows":[["b"]]}],
              "component":{"presenter":"../bad","props":{}}}}
            """);
        Assert.True(PluginToolProtocol.TryReadCallResponse(
            response.RootElement, out var result, out _, out _, out var presentation));
        Assert.Equal(1, result?.GetProperty("answer").GetInt32());
        Assert.NotNull(presentation);
        Assert.Equal("Sorted", presentation?.GetProperty("summary").GetString());
        Assert.False(presentation?.TryGetProperty("component", out _));

        var oversized = JsonSerializer.SerializeToElement(new
        {
            outcome = "ok", value = 1, presentation = new { summary = new string('x', 140_000) }
        });
        Assert.True(PluginToolProtocol.TryReadCallResponse(
            oversized, out _, out _, out _, out var stripped));
        Assert.Null(stripped);
    }

    [Fact]
    public void FrontendConversationViewAttachesAndUpdatesValidatedPresentation()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "agent-call",
            Tool: "analyze", Arguments: JsonSerializer.SerializeToElement(new { path = "a" }))
        { TranscriptCallId = "provider-call" });
        using var result = JsonDocument.Parse("""{"status":"ok","value":{"ok":true}}""");
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "agent-call",
            Result: result.RootElement)
        {
            TranscriptCallId = "provider-call",
            Presentation = new FrontendViewToolPresentation(1, "Done",
                new FrontendViewBadge("ok", "success"),
                JsonSerializer.SerializeToElement(new[] { new { kind = "code", code = "x = 1" } }))
        });
        var page = view.Page(null, 80, null);
        var row = Assert.Single(page.Entries, entry => entry.Kind == "tool");
        Assert.Equal("Done", row.Presentation?.Summary);
        var content = view.Content(row.Id, row.ContentRevision, page.Epoch);
        var tool = Assert.IsType<FrontendViewTool>(
            content.Presentation?.Value?.Deserialize(FrontendViewJsonContext.Default.FrontendViewTool));
        Assert.Equal("Done", tool.Presentation?.Summary);
        Assert.Equal("success", tool.Presentation?.Badge?.Tone);

        view.Publish(new FrontendEventFrame("tool.presentation", RunId: "run", CallId: "agent-call")
        {
            Presentation = new FrontendViewToolPresentation(1, "Updated")
        });
        var updatedPage = view.Page(null, 80, null);
        var updatedRow = Assert.Single(updatedPage.Entries, entry => entry.Kind == "tool");
        Assert.Equal("Updated", updatedRow.Presentation?.Summary);
    }

    [Fact]
    public void OversizedPresentationIsStripped()
    {
        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "call", Tool: "tool"));
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "call",
            Result: JsonSerializer.SerializeToElement(new { status = "ok" }))
        {
            Presentation = new FrontendViewToolPresentation(1, new string('x', 200_000))
        });
        var row = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        Assert.Null(row.Presentation);
        var epoch = view.Page(null, 80, null).Epoch;
        var tool = Assert.IsType<FrontendViewTool>(
            view.Content(row.Id, row.ContentRevision, epoch).Presentation?.Value?.Deserialize(
                FrontendViewJsonContext.Default.FrontendViewTool));
        Assert.Null(tool.Presentation);
    }

    [Fact]
    public void SeededTranscriptRestoresToolPresentationByTranscriptCallId()
    {
        var view = new FrontendConversationView("session");
        view.Seed(new FrontendTranscript("session", 1,
        [
            new FrontendTranscriptTurn("run", false, null,
            [
                new FrontendMessage("user", [new FrontendMessagePart("text", "question")]),
                new FrontendMessage("assistant", [new FrontendMessagePart("tool_call", CallId: "provider-call", Name: "read")]),
                new FrontendMessage("tool", [new FrontendMessagePart("tool_result", CallId: "provider-call",
                    Value: JsonSerializer.SerializeToElement(new { status = "ok" }))])
            ])
            {
                ToolPresentations =
                [
                    new AgentToolPresentation("provider-call", JsonSerializer.SerializeToElement(new
                    {
                        version = 1, summary = "Persisted", badge = new { label = "ok", tone = "success" }
                    }))
                ]
            }
        ]));
        var row = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        Assert.Equal("Persisted", row.Presentation?.Summary);
    }

    [Fact]
    public void SanitizerStripsActiveAndExternalContent()
    {
        var sanitized = FrontendHtmlSanitizer.Sanitize(
            "<div onclick=\"x()\"><script>alert(1)</script><img src=\"https://evil.example/a.png\">" +
            "<a href=\"javascript:alert(1)\">x</a><a href=\"#ok\">ok</a><svg onload=\"x()\"><use href=\"https://evil\"/></svg></div>");
        Assert.DoesNotContain("<script", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"#ok\"", sanitized);
    }


    [Fact(Timeout = 60_000)]
    public async Task ArtifactRendererSanitizesCachesAndFallsBackOnTimeout()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-presenter-{Guid.NewGuid().ToString("N")}");
        Directory.CreateDirectory(pluginsRoot);
        string? approvals = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """{"name":"@demo/presenter","version":"1.0.0","exports":{"./main":"./mod.ts"}}""", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
                  "inspections": { "assistantOutputRead": true },
                  "extensions": {
                    "ArtifactPresenter": [{ "name": "diagrams", "fences": ["d2"], "provider": "main", "mode": "ssr" }]
                  }
                }
                """, deadline.Token);
            approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
                pluginsRoot, deadline.Token, approvalsPath: approvals);
            var options = new MaieuticsPluginRenderingOptions { SsrTimeoutMs = 150 };
            var renderer = new FrontendArtifactRenderer(harness.Manager, renderingOptions: options);
            var request = new FrontendRenderMarkdown(1, "doc", "Before\n\n```d2\nroot -> child\n```\n",
                SessionId: "session-1");
            var pending = renderer.PrepareAsync(request, deadline.Token).AsTask();
            var sent = await harness.Host.ReadSentAsync(deadline.Token);
            var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
            var payload = JsonSerializer.Deserialize(envelope.Payload!.Value.GetRawText(),
                ReplControlJsonContext.Default.HostInvokePayload)!;
            Assert.Equal(ReplExtensionPointName.ArtifactPresenter, payload.ExtensionPoint);
            Assert.Equal("d2", payload.Request?.GetProperty("fenceLanguage").GetString());
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" +
                envelope.CorrelationId +
                "\",\"payload\":{\"value\":{\"html\":\"<div onclick=x()><script>bad()</script><p>Diagram</p><img src=https://evil.example/x></div>\"}}}");
            var prepared = await pending.WaitAsync(deadline.Token);
            var artifact = Assert.Single(prepared.Artifacts ?? []);
            Assert.Equal("a0", artifact.Key);
            Assert.Contains("Diagram", artifact.Html);
            Assert.DoesNotContain("script", artifact.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onclick", artifact.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", artifact.Html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("```maieutics-artifact-a0", prepared.Source);

            var cached = await renderer.PrepareAsync(request, deadline.Token);
            Assert.Equal(artifact.Html, Assert.Single(cached.Artifacts ?? []).Html);

            var timeoutRequest = new FrontendRenderMarkdown(1, "doc", "Before\n\n```d2\nother -> graph\n```\n",
                SessionId: "session-1");
            var fallback = await renderer.PrepareAsync(timeoutRequest, deadline.Token);
            Assert.Null(fallback.Artifacts);
            Assert.Contains("```d2", fallback.Source);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, true);
            if (approvals is not null && File.Exists(approvals)) File.Delete(approvals);
        }
    }

    [Fact]
    public void SqliteRoundTripsInlineAndSpilledPresentationsWithObjectReferences()
    {
        var directory = Path.Combine(Path.GetTempPath(), "maieutics-presentation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var database = Path.Combine(directory, "history.db");
            var objects = new ObjectStore(Path.Combine(directory, "objects"));
            var sessionId = AgentSessionId.Create();
            var runId = AgentRunId.Create();
            var inline = JsonSerializer.SerializeToElement(new { version = 1, summary = "inline" });
            var spill = JsonSerializer.SerializeToElement(new
            {
                version = 1,
                summary = "spill",
                blocks = new[] { new { kind = "markdown", text = new string('a', 20_000) } }
            });
            using (var store = new SqliteTranscriptStore(database, workspaceRootAccessor: null, objectStore: objects))
            {
                store.AppendTurn(sessionId, new AgentTranscriptTurn(runId,
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.Assistant, "answer")
                ])
                {
                    ToolPresentations =
                    [
                        new AgentToolPresentation("call-inline", inline),
                        new AgentToolPresentation("call-spill", spill)
                    ]
                }, []);
                using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
                connection.Open();
                using var query = connection.CreateCommand();
                query.CommandText = "SELECT transcript_call_id, snapshot FROM turn_tool_presentations ORDER BY transcript_call_id;";
                using var reader = query.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal("call-inline", reader.GetString(0));
                Assert.StartsWith("{", reader.GetString(1), StringComparison.Ordinal);
                Assert.True(reader.Read());
                Assert.Equal("call-spill", reader.GetString(0));
                var reference = reader.GetString(1);
                Assert.StartsWith("object://", reference, StringComparison.Ordinal);
                var sha = reference["object://".Length..];
                Assert.Contains(sha, store.GetReferencedObjectIds());
                Assert.Contains(store.GetSessionObjectReferences(),
                    pair => pair.Session == sessionId && pair.Sha256 == sha);
            }

            using var reopened = new SqliteTranscriptStore(database, workspaceRootAccessor: null, objectStore: objects);
            var loaded = reopened.LoadTranscript(sessionId);
            Assert.NotNull(loaded);
            var turn = Assert.Single(loaded!.Turns);
            Assert.Equal(2, turn.ToolPresentations.Length);
            Assert.Equal("inline", turn.ToolPresentations.Single(item => item.TranscriptCallId == "call-inline")
                .Presentation.GetProperty("summary").GetString());
            Assert.Equal("spill", turn.ToolPresentations.Single(item => item.TranscriptCallId == "call-spill")
                .Presentation.GetProperty("summary").GetString());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ManifestLoadsPresentersAndFingerprintsComponentSource()
    {
        var directory = Path.Combine(Path.GetTempPath(), "maieutics-presenters-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "ui"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "deno.json"),
                """{"name":"demo","version":"1.0.0","exports":"./mod.ts"}""");
            File.WriteAllText(Path.Combine(directory, "mod.ts"), "export {};\n");
            File.WriteAllText(Path.Combine(directory, "ui", "TraceCard.vue"),
                "<template><div>trace</div></template>\n");
            var manifest = """
                {
                  "entrypoints": {
                    "worker": { "main": ["./mod.ts"] },
                    "components": { "trace-card": "./ui/TraceCard.vue" }
                  },
                  "inspections": { "contentReadAll": true, "assistantOutputRead": true },
                  "extensions": {
                    "ToolPresenter": [{ "name": "trace-card", "component": "trace-card", "tools": ["analyze_trace"], "maxHeightPx": 420, "actions": [{ "name": "refresh", "tool": "echo" }] }],
                    "ArtifactPresenter": [{ "name": "diagrams", "fences": ["d2"], "provider": "main", "mode": "ssr" }]
                  }
                }
                """;
            File.WriteAllText(Path.Combine(directory, "maieutics.json"), manifest);
            Assert.True(PluginManifest.TryLoad(directory, out var descriptor, out var error), error);
            var presenter = Assert.Single(descriptor!.ToolPresenters);
            Assert.Equal("trace-card", presenter.Component);
            Assert.Equal(420, presenter.MaxHeightPx);
            Assert.Equal("refresh", Assert.Single(presenter.Actions).Name);
            Assert.Single(descriptor.ArtifactPresenters);
            var component = Assert.Single(descriptor.Components);
            var first = PluginDeclarationFingerprint.Compute(descriptor);

            File.WriteAllText(Path.Combine(directory, "ui", "TraceCard.vue"),
                "<template><div>changed</div></template>\n");
            Assert.True(PluginManifest.TryLoad(directory, out var changed, out error), error);
            Assert.NotEqual(first, PluginDeclarationFingerprint.Compute(changed!));

            File.WriteAllText(Path.Combine(directory, "maieutics.json"), """
                {"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"ArtifactPresenter":[{"name":"diagrams","fences":["d2"],"provider":"main"}]}}
                """);
            Assert.True(PluginManifest.TryLoad(directory, out var denied, out error), error);
            Assert.Empty(denied!.ArtifactPresenters);
            Assert.Contains(denied.ExtensionDiagnostics, item => item.Contains("assistantOutputRead", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
