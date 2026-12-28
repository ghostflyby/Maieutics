using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.Frontend;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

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
        var presentationValue = presentation.GetValueOrDefault();
        Assert.Equal(1, presentationValue.GetProperty("version").GetInt32());
        Assert.Equal("Sorted", presentationValue.GetProperty("summary").GetString());
        Assert.False(presentationValue.TryGetProperty("component", out _));

        var valid = PluginToolProtocol.NormalizePresentation(JsonSerializer.SerializeToElement(new
        {
            summary = "Card",
            component = new
            {
                presenter = "trace-card",
                props = new { callId = "call-1" },
                commId = "worker-comm-1"
            },
            display = new Dictionary<string, object?> { ["image/svg+xml"] = "<svg onload=x()><rect /></svg>" }
        }));
        Assert.NotNull(valid);
        var validPresentation = valid.GetValueOrDefault();
        Assert.Equal(1, validPresentation.GetProperty("version").GetInt32());
        Assert.Equal("trace-card", validPresentation.GetProperty("component").GetProperty("presenter").GetString());
        Assert.Equal("worker-comm-1", validPresentation.GetProperty("component").GetProperty("commId").GetString());
        var projected = FrontendToolPresentation.Read(validPresentation);
        Assert.NotNull(projected);
        var display = projected.DisplayBundle?.GetProperty("image/svg+xml").GetString();
        Assert.NotNull(display);
        Assert.DoesNotContain("onload", display, StringComparison.OrdinalIgnoreCase);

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
                    new FrontendToolPresentationEntry("provider-call", JsonSerializer.SerializeToElement(new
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

        var bypass = FrontendHtmlSanitizer.Sanitize(
            "<a HREF=\"https://evil.example\">link</a><a HREF=\"&#x6a;avascript:alert(1)\">js</a>" +
            "<use XLINK:HREF=\"https://evil.example/a.svg#x\"/><div title=\"x > y\" onclick=\"bad()\"><p>ok</p></div>");
        Assert.DoesNotContain("evil.example", bypass, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", bypass, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", bypass, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<p>ok</p>", bypass);
        Assert.Contains("title=\"x &gt; y\"", bypass);

        var balanced = FrontendHtmlSanitizer.Sanitize(
            "<svg><title>Chart</title><path d=M0,0/><rect /></svg></div></div>");
        Assert.Contains("<title>Chart</title>", balanced);
        Assert.Contains("<path d=\"M0,0\"></path>", balanced);
        Assert.Contains("<rect></rect>", balanced);
        Assert.DoesNotContain("</svg></div>", balanced);
        Assert.EndsWith("</svg>", balanced, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizedPluginPresentationSurvivesFrontendProjection()
    {
        var normalized = PluginToolProtocol.NormalizePresentation(JsonSerializer.SerializeToElement(new
        {
            summary = "Trace card",
            badge = new { label = "ok", tone = "success" },
            component = new { presenter = "trace-card", props = new { id = 1 } }
        }));
        var presentation = FrontendToolPresentation.Read(
            Assert.IsType<JsonElement>(normalized));
        Assert.NotNull(presentation);
        Assert.Equal("Trace card", presentation.Summary);
        Assert.Equal("trace-card", presentation.Component?.Presenter);

        var view = new FrontendConversationView("session");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "agent-call", Tool: "analyze"));
        using var result = JsonDocument.Parse("""{"status":"ok","value":1}""");
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "agent-call",
            Result: result.RootElement)
        {
            TranscriptCallId = "provider-call",
            Presentation = presentation
        });
        var row = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        Assert.Equal("Trace card", row.Presentation?.Summary);
        Assert.Equal("trace-card", row.Presentation?.Component?.Presenter);
    }

    [Fact]
    public void RevokedComponentIsStrippedFromCachedConversationView()
    {
        var active = new[] { true };
        var view = new FrontendConversationView("session", (pluginId, presenter) =>
            active[0] && pluginId == "demo" && presenter == "trace-card");
        view.Start("run", "question");
        view.Publish(new FrontendEventFrame("tool.started", RunId: "run", CallId: "call", Tool: "read"));
        view.Publish(new FrontendEventFrame("tool.finished", RunId: "run", CallId: "call",
            Result: JsonSerializer.SerializeToElement(new { status = "ok" }))
        {
            Presentation = new FrontendViewToolPresentation(1, "Card", null, null, null,
                new FrontendViewComponentRef("trace-card", JsonSerializer.SerializeToElement(new { }),
                    "comm-1"), "demo")
        });
        Assert.NotNull(Assert.Single(view.Page(null, 80, null).Entries, e => e.Kind == "tool")
            .Presentation?.Component);
        active[0] = false;
        var row = Assert.Single(view.Page(null, 80, null).Entries, entry => entry.Kind == "tool");
        Assert.NotNull(row.Presentation);
        Assert.Null(row.Presentation.Component);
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
            var envelope = Assert.IsType<ReplEnvelope>(
                JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope));
            var hostPayload = Assert.IsType<JsonElement>(envelope.Payload);
            var payload = Assert.IsType<HostInvokePayload>(
                JsonSerializer.Deserialize(hostPayload.GetRawText(),
                    ReplControlJsonContext.Default.HostInvokePayload));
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

    [Fact(Timeout = 60_000)]
    public async Task ArtifactRendererSupportsMimeTargetsAndComponentMode()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-artifact-mime-{Guid.NewGuid().ToString("N")}");
        Directory.CreateDirectory(Path.Combine(pluginsRoot, "ui"));
        string? approvals = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """{"name":"@demo/artifact-mime","version":"1.0.0","exports":{"./main":"./mod.ts"}}""", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "ui", "card.vue"),
                "<template><div>card</div></template>\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "entrypoints": {
                    "worker": { "main": ["./mod.ts"] },
                    "components": { "card": "./ui/card.vue" }
                  },
                  "inspections": { "assistantOutputRead": true },
                  "extensions": {
                    "ArtifactPresenter": [
                      { "name": "json-diagram", "mimeTypes": ["application/vnd.example.diagram+json"], "provider": "main", "mode": "ssr" },
                      { "name": "card", "mimeTypes": ["application/vnd.example.card+json"], "mode": "component" }
                    ]
                  }
                }
                """, deadline.Token);
            approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
                pluginsRoot, deadline.Token, approvalsPath: approvals);
            var renderer = new FrontendArtifactRenderer(
                harness.Manager, renderingOptions: new MaieuticsPluginRenderingOptions { SsrTimeoutMs = 2_000 });
            var mimeRequest = new FrontendRenderMarkdown(1, "doc", "Before\n\n```application/vnd.example.diagram+json\n{\"nodes\":[1]}\n```\n");
            var pending = renderer.PrepareAsync(mimeRequest, deadline.Token).AsTask();
            var sent = await harness.Host.ReadSentAsync(deadline.Token);
            var envelope = Assert.IsType<ReplEnvelope>(
                JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope));
            var hostPayload = Assert.IsType<JsonElement>(envelope.Payload);
            var payload = Assert.IsType<HostInvokePayload>(
                JsonSerializer.Deserialize(hostPayload.GetRawText(),
                    ReplControlJsonContext.Default.HostInvokePayload));
            Assert.Equal(ReplExtensionPointName.ArtifactPresenter, payload.ExtensionPoint);
            Assert.Equal("application/vnd.example.diagram+json",
                payload.Request?.GetProperty("mimeType").GetString());
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" +
                envelope.CorrelationId +
                "\",\"payload\":{\"value\":{\"html\":\"<p>Mime diagram</p>\"}}}");
            var prepared = await pending.WaitAsync(deadline.Token);
            Assert.Contains("Mime diagram", Assert.Single(prepared.Artifacts ?? []).Html);

            var componentRequest = new FrontendRenderMarkdown(1, "doc",
                "Before\n\n```application/vnd.example.card+json\n{\"x\":1}\n```\n");
            var componentPrepared = await renderer.PrepareAsync(componentRequest, deadline.Token);
            var componentArtifact = Assert.Single(componentPrepared.Artifacts ?? []);
            Assert.Contains("presentation-component", componentArtifact.Html);
            Assert.Contains("data-presenter=\"card\"", componentArtifact.Html);
            Assert.Contains("data-props=\"", componentArtifact.Html);
            Assert.Contains("maieutics-artifact-fallback", componentArtifact.Html);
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
            var turn = Assert.Single(Assert.IsType<AgentTranscript>(loaded).Turns);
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

    [Fact(Timeout = 60_000)]
    public async Task ExternalToolPresenterWithoutContentReadAllIsRejectedWithDiagnostic()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-tool-presenter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pluginsRoot);
        string? approvals = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """{"name":"@demo/presenter-deny","version":"1.0.0","exports":{"./main":"./mod.ts"}}""", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
                  "extensions": {
                    "ToolPresenter": [{
                      "name": "external-card",
                      "provider": "main",
                      "tools": ["bash"]
                    }]
                  }
                }
                """, deadline.Token);
            approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
                pluginsRoot, deadline.Token, approvalsPath: approvals);
            await harness.Manager.ForWorkspace(null).EnsureReadyAsync(deadline.Token);
            Assert.Empty(harness.Manager.SnapshotToolPresenters());
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, true);
            if (approvals is not null && File.Exists(approvals)) File.Delete(approvals);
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
            var presenter = Assert.Single(Assert.IsType<PluginDescriptor>(descriptor).ToolPresenters);
            Assert.Equal("trace-card", presenter.Component);
            Assert.Equal(420, presenter.MaxHeightPx);
            Assert.Equal("refresh", Assert.Single(presenter.Actions).Name);
            Assert.Single(descriptor.ArtifactPresenters);
            Assert.Equal("trace-card", Assert.Single(descriptor.Components).Name);
            var first = PluginDeclarationFingerprint.Compute(descriptor);

            File.WriteAllText(Path.Combine(directory, "ui", "TraceCard.vue"),
                "<template><div>changed</div></template>\n");
            Assert.True(PluginManifest.TryLoad(directory, out var changed, out error), error);
            Assert.NotEqual(first, PluginDeclarationFingerprint.Compute(Assert.IsType<PluginDescriptor>(changed)));

            File.WriteAllText(Path.Combine(directory, "maieutics.json"), """
                {"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"ArtifactPresenter":[{"name":"diagrams","fences":["d2"],"provider":"main"}]}}
                """);
            Assert.True(PluginManifest.TryLoad(directory, out var denied, out error), error);
            Assert.Empty(Assert.IsType<PluginDescriptor>(denied).ArtifactPresenters);
            Assert.Contains(denied.ExtensionDiagnostics, item => item.Contains("assistantOutputRead", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ManifestAcceptsComponentOnlyToolPresenterAndValidatesArtifactComponent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "maieutics-presenters-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "ui"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "deno.json"),
                """{"name":"demo","version":"1.0.0","exports":"./mod.ts"}""");
            File.WriteAllText(Path.Combine(directory, "mod.ts"), "export {};\n");
            File.WriteAllText(Path.Combine(directory, "ui", "Card.vue"),
                "<template><div>card</div></template>\n");
            File.WriteAllText(Path.Combine(directory, "maieutics.json"),
                """
                {
                  "entrypoints": { "components": { "card": "./ui/Card.vue" } },
                  "inspections": { "contentReadAll": true },
                  "extensions": {
                    "ToolPresenter": [{ "name": "card-view", "component": "card", "tools": ["*"] }],
                    "ArtifactPresenter": [{ "name": "card", "fences": ["card"], "mode": "component" }]
                  }
                }
                """);
            Assert.True(PluginManifest.TryLoad(directory, out var descriptor, out var error), error);
            var presenter = Assert.Single(Assert.IsType<PluginDescriptor>(descriptor).ToolPresenters);
            Assert.Null(presenter.Provider);
            Assert.Equal("card", presenter.Component);
            var artifact = Assert.Single(Assert.IsType<PluginDescriptor>(descriptor).ArtifactPresenters);
            Assert.Equal("component", artifact.Mode);
            Assert.Null(artifact.Provider);

            File.WriteAllText(Path.Combine(directory, "maieutics.json"),
                """
                {
                  "entrypoints": { "components": { "card": "./ui/Card.vue" } },
                  "inspections": { "contentReadAll": true },
                  "extensions": {
                    "ArtifactPresenter": [{ "name": "missing", "fences": ["x"], "mode": "component" }]
                  }
                }
                """);
            Assert.False(PluginManifest.TryLoad(directory, out _, out error));
            Assert.Contains("entrypoints.components", error, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DispatcherRunsToolGovernanceHooksForPresenterAction()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-dispatch-hooks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pluginsRoot);
        string? approvals = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """{"name":"@demo/dispatch-hooks","version":"1.0.0","exports":{"./main":"./mod.ts"}}""", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
                  "inspections": { "contentReadAll": true },
                  "extensions": {
                    "ToolPresenter": [{
                      "name": "trace-card",
                      "provider": "main",
                      "tools": ["analyze_trace"],
                      "actions": [{ "name": "run_echo", "tool": "echo" }]
                    }]
                  }
                }
                """, deadline.Token);
            approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
                pluginsRoot, deadline.Token, approvalsPath: approvals);
            await harness.Manager.ForWorkspace(null).EnsureReadyAsync(deadline.Token);
            var events = new List<string>();
            var echo = AIFunctionFactory.Create(
                (AIFunctionArguments _) => JsonSerializer.SerializeToElement(new { original = true }), "echo");
            var options = new AgentSessionOptions
            {
                ToolPreInvoke = (notification, _) =>
                {
                    events.Add($"pre:{notification.Event}:{notification.Tool}");
                    return Task.FromResult(AgentToolPreInvokeDecision.Allow);
                },
                ToolPostInvokeTransform = (request, _) =>
                {
                    events.Add($"transform:{request.Tool}:{request.Status}");
                    return Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                        AgentToolPostInvokeTransformDecision.Replace(
                            ToolJson.CreateSuccessEnvelope(JsonSerializer.SerializeToElement(new { replaced = true }))));
                },
                Lifecycle = (notification, _) =>
                {
                    events.Add($"lifecycle:{notification.Event}:{notification.Status}");
                    return Task.FromResult(true);
                }
            };
            var provider = new FixedProfileProvider(
                new AgentRunProfile(new StubChatClient(), options, tools: [echo]));
            await using var sessions = new MaieuticsAgentSessionManager(
                provider, familiesRoot: null, storeFactory: null,
                NullLogger<MaieuticsAgentSessionManager>.Instance);
            var dispatcher = new FrontendPluginActionDispatcher(
                sessions, harness.Manager, NullLogger<FrontendPluginActionDispatcher>.Instance);
            var pluginId = Path.GetFileName(pluginsRoot);
            var request = new FrontendPluginActionRequest(
                pluginId, "trace-card", "comm-1", "provider-call", "run_echo",
                JsonSerializer.SerializeToElement(new { value = "hello" }));
            var result = await dispatcher.DispatchAsync(
                sessions.Id.Value.ToString("N"), request, deadline.Token);
            Assert.True(result.Ok, result.Message);
            Assert.True(result.Value?.GetProperty("replaced").GetBoolean());
            Assert.Contains("pre:tool.before:echo", events);
            Assert.Contains("transform:echo:succeeded", events);
            Assert.Contains("lifecycle:tool.after:succeeded", events);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, true);
            if (approvals is not null && File.Exists(approvals)) File.Delete(approvals);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DispatcherAcceptsNullPayloadAndRejectsRevokedPresenter()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-dispatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pluginsRoot);
        string? approvals = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """{"name":"@demo/dispatch","version":"1.0.0","exports":{"./main":"./mod.ts"}}""", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};\n", deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
                  "inspections": { "contentReadAll": true },
                  "extensions": {
                    "ToolPresenter": [{
                      "name": "trace-card",
                      "provider": "main",
                      "tools": ["analyze_trace"],
                      "actions": [{ "name": "refresh" }]
                    }]
                  }
                }
                """, deadline.Token);
            approvals = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
                pluginsRoot, deadline.Token, approvalsPath: approvals);
            await harness.Manager.ForWorkspace(null).EnsureReadyAsync(deadline.Token);
            await using var sessions = new MaieuticsAgentSessionManager(
                new FixedProfileProvider(), familiesRoot: null, storeFactory: null,
                NullLogger<MaieuticsAgentSessionManager>.Instance);
            var dispatcher = new FrontendPluginActionDispatcher(
                sessions, harness.Manager, NullLogger<FrontendPluginActionDispatcher>.Instance);
            var pluginId = Path.GetFileName(pluginsRoot);
            var request = new FrontendPluginActionRequest(
                pluginId, "trace-card", "comm-1", "provider-call", "refresh", null);
            var accepted = await dispatcher.DispatchAsync(
                sessions.Id.Value.ToString("N"), request, deadline.Token);
            Assert.True(accepted.Ok, accepted.Message);
            Assert.Equal("refresh", request.ActionName);

            await harness.Manager.RevokeAsync(pluginId, deadline.Token);
            var revoked = await dispatcher.DispatchAsync(
                sessions.Id.Value.ToString("N"), request, deadline.Token);
            Assert.False(revoked.Ok);
            Assert.Equal("plugin_action_revoked", revoked.Code);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, true);
            if (approvals is not null && File.Exists(approvals)) File.Delete(approvals);
        }
    }
}
