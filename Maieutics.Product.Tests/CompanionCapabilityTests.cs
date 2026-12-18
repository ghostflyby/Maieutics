using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Memory;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class CompanionCapabilityTests
{
    [Fact(Timeout = 30_000)]
    public async Task MemoryCapabilityRoundTripsWithinOneScope()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await using var area = TempArea.Create("plugin-memory-capability");
        var store = new MemoryStore(Path.Combine(area.Path, "memory.json"), static () => null);
        var capabilities = new PluginMemoryCapabilities(store);

        var written = capabilities.Execute("plugin-1", write: true,
            JsonSerializer.SerializeToElement(new { method = "write", scope = "project", input = new { text = "remember this" } }));
        var id = written.GetProperty("id").GetString();
        Assert.NotNull(id);
        Assert.Equal("remember this", written.GetProperty("text").GetString());

        var listed = capabilities.Execute("plugin-1", write: false,
            JsonSerializer.SerializeToElement(new { method = "list", scope = "project" }));
        Assert.False(listed.GetProperty("truncated").GetBoolean());
        Assert.Equal(id, Assert.Single(listed.GetProperty("notes").EnumerateArray())
            .GetProperty("id").GetString());

        var found = capabilities.Execute("plugin-1", write: false,
            JsonSerializer.SerializeToElement(new { method = "find", scope = "project", id }));
        Assert.Equal(id, found.GetProperty("id").GetString());

        var deleted = capabilities.Execute("plugin-1", write: true,
            JsonSerializer.SerializeToElement(new { method = "delete", scope = "project", id }));
        Assert.True(deleted.GetProperty("deleted").GetBoolean());
        var missing = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: false,
                JsonSerializer.SerializeToElement(new { method = "find", scope = "project", id })));
        Assert.Equal("memory_not_found", missing.Code);
    }

    [Fact]
    public void MemoryCapabilityRejectsInvalidPayloadsAndReportsMissingStore()
    {
        var capabilities = new PluginMemoryCapabilities(store: null);
        var noStore = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: false,
                JsonSerializer.SerializeToElement(new { method = "list", scope = "user" })));
        Assert.Equal("memory_unavailable", noStore.Code);

        var malformed = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: true,
                JsonDocument.Parse("[]").RootElement.Clone()));
        Assert.Equal("memory_invalid_arguments", malformed.Code);

        var badScope = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: false,
                JsonSerializer.SerializeToElement(new { method = "list", scope = "global" })));
        Assert.Equal("memory_invalid_arguments", badScope.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task MemoryWriteReportsTheAtomicLimitAndMissingIdOutcomes()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await using var area = TempArea.Create("plugin-memory-limit");
        var store = new MemoryStore(Path.Combine(area.Path, "memory.json"), static () => null);
        for (var index = 0; index < MemoryStore.MaximumNotesPerScope; index++)
            store.TryWrite(MemoryScope.Project, null, $"note-{index}");
        var capabilities = new PluginMemoryCapabilities(store);

        var limit = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: true,
                JsonSerializer.SerializeToElement(new
                {
                    method = "write",
                    scope = "project",
                    input = new { text = "one too many" }
                })));
        Assert.Equal("memory_limit_reached", limit.Code);
        var missing = Assert.Throws<PluginCapabilityException>(() =>
            capabilities.Execute("plugin-1", write: true,
                JsonSerializer.SerializeToElement(new
                {
                    method = "write",
                    scope = "project",
                    input = new { id = "missing", text = "replacement" }
                })));
        Assert.Equal("memory_not_found", missing.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionCapabilityReadsTheForegroundSessionWithoutCallerIdentity()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(),
            null,
            null,
            NullLogger<MaieuticsAgentSessionManager>.Instance);
        // Capabilities are exercised within this scope, before the manager is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var capabilities = new PluginSessionCapabilities(() => manager);

        var metadata = capabilities.Execute("plugin-1",
            JsonSerializer.SerializeToElement(new { method = "getMetadata" }));
        Assert.Equal(manager.Id.ToString(), metadata.GetProperty("sessionId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(metadata.GetProperty("titleMode").GetString()));
        Assert.Equal(0, metadata.GetProperty("turnCount").GetInt32());
        Assert.False(metadata.GetProperty("manualTitle").GetBoolean());
        Assert.True(metadata.TryGetProperty("title", out var title));
        Assert.Equal(JsonValueKind.Null, title.ValueKind);
        Assert.True(metadata.TryGetProperty("modelProfile", out _));
        Assert.True(metadata.TryGetProperty("createdAt", out _));
        Assert.True(metadata.TryGetProperty("updatedAt", out _));

        var turns = capabilities.Execute("plugin-1",
            JsonSerializer.SerializeToElement(new { method = "getRecentTurns" }));
        Assert.Equal(manager.Id.ToString(), turns.GetProperty("sessionId").GetString());
        Assert.False(turns.GetProperty("truncated").GetBoolean());
        Assert.Empty(turns.GetProperty("turns").EnumerateArray());
    }

    [Fact]
    public void SessionCapabilityMatchesItsTypedErrorContract()
    {
        var unavailable = new PluginSessionCapabilities(() => null);
        var missingManager = Assert.Throws<PluginCapabilityException>(() =>
            unavailable.Execute("plugin-1",
                JsonSerializer.SerializeToElement(new { method = "getMetadata" })));
        Assert.Equal("session_unavailable", missingManager.Code);

        var invalid = Assert.Throws<PluginCapabilityException>(() =>
            unavailable.Execute("plugin-1", JsonDocument.Parse("[]").RootElement.Clone()));
        Assert.Equal("session_invalid_arguments", invalid.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionCapabilityReadsStoredTurnsWithoutPrivateOrToolContent()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("plugin-session-capability");
        var areaPath = area.Path;
        var sessionId = AgentSessionId.Create();
        var identity = new AgentModelIdentity(
            new AgentModelProfileId("stored-profile"), "test-provider", "test-model");
        using (var store = new SqliteTranscriptStore(
                   SqliteTranscriptStore.FamilyDatabasePath(areaPath, sessionId)))
        {
            store.AppendTurn(
                sessionId,
                new AgentTranscriptTurn(
                    AgentRunId.Create(),
                    [
                        new ChatMessage(ChatRole.User,
                        [
                            new TextContent("visible question"),
                            new TextReasoningContent("private reasoning"),
                            new DataContent(new byte[] { 1, 2, 3 }, "image/png")
                        ]),
                        new ChatMessage(ChatRole.Assistant, [new TextContent("visible answer")]),
                        new ChatMessage(ChatRole.System, "system secret"),
                        new ChatMessage(ChatRole.Tool,
                        [
                            new FunctionResultContent(
                                "call-1", JsonSerializer.SerializeToElement(new { status = "ok" }))
                        ]),
                        new ChatMessage(ChatRole.Assistant,
                            [new FunctionCallContent("call-2", "tool")])
                    ],
                    modelIdentity: identity),
                []);
        }

        await using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(),
            areaPath,
            family => new SqliteTranscriptStore(
                SqliteTranscriptStore.FamilyDatabasePath(areaPath, family)),
            NullLogger<MaieuticsAgentSessionManager>.Instance);
        // Capabilities are exercised within this scope, before the manager is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var capabilities = new PluginSessionCapabilities(() => manager);
        var metadata = capabilities.Execute("plugin-1",
            JsonSerializer.SerializeToElement(new
            {
                method = "getMetadata",
                sessionId = sessionId.ToString()
            }));
        Assert.Equal(sessionId.ToString(), metadata.GetProperty("sessionId").GetString());
        Assert.Equal(1, metadata.GetProperty("turnCount").GetInt32());
        Assert.Equal("stored-profile", metadata.GetProperty("modelProfile").GetString());

        var turns = capabilities.Execute("plugin-1",
            JsonSerializer.SerializeToElement(new
            {
                method = "getRecentTurns",
                sessionId = sessionId.ToString(),
                maxTurns = 4,
                maxCharacters = 1_000
            }));
        var turn = Assert.Single(turns.GetProperty("turns").EnumerateArray());
        Assert.Equal("visible question", turn.GetProperty("userText").GetString());
        Assert.Equal("visible answer", turn.GetProperty("assistantText").GetString());
        Assert.False(turns.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("private reasoning", turns.GetRawText());
        Assert.DoesNotContain("system secret", turns.GetRawText());
        Assert.DoesNotContain("status", turns.GetRawText());

        var truncated = capabilities.Execute("plugin-1",
            JsonSerializer.SerializeToElement(new
            {
                method = "getRecentTurns",
                sessionId = sessionId.ToString(),
                maxTurns = 4,
                maxCharacters = 10
            }));
        Assert.True(truncated.GetProperty("truncated").GetBoolean());
        var truncatedTurn = Assert.Single(truncated.GetProperty("turns").EnumerateArray());
        var truncatedLength =
            (truncatedTurn.GetProperty("userText").GetString()?.Length ?? 0) +
            (truncatedTurn.GetProperty("assistantText").GetString()?.Length ?? 0);
        Assert.InRange(truncatedLength, 0, 10);
        token.ThrowIfCancellationRequested();
    }

    [Fact(Timeout = 30_000)]
    public async Task ModelCapabilityValidatesInputBeforeAcquiringARuntime()
    {
        var capabilities = new PluginModelCapabilities(() => null);
        var token = TestContext.Current.CancellationToken;

        var invalid = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1",
                JsonSerializer.SerializeToElement(new { input = "" }), token));
        Assert.Equal("model_invalid_arguments", invalid.Code);

        var oversizedPrompt = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1",
                JsonSerializer.SerializeToElement(new { input = "hello", systemPrompt = new string('x', 8193) }),
                token));
        Assert.Equal("model_invalid_arguments", oversizedPrompt.Code);

        var unavailable = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1",
                JsonSerializer.SerializeToElement(new { input = "hello" }), token));
        Assert.Equal("model_unavailable", unavailable.Code);
    }

    [Fact]
    public void SubagentProfileDeclarationRejectsUnknownAndRepeatedFields()
    {
        var valid = SubagentProfileContributionKind.Parse(JsonDocument.Parse(
            """
            {"name":"researcher","description":"Read only.","instructions":"Explore.",
             "tools":["read_text"],"excludeTools":["agent_spawn"],
             "maxTurnDurationSeconds":180,"maxDepth":0}
            """).RootElement);
        Assert.Equal("researcher", valid.Name);
        Assert.Equal(180, valid.MaxTurnDurationSeconds);
        Assert.Equal(0, valid.MaxDepth);
        Assert.Equal(["read_text"], valid.Tools);
        Assert.Equal(["agent_spawn"], valid.ExcludeTools);

        Assert.Throws<JsonException>(() => SubagentProfileContributionKind.Parse(JsonDocument.Parse(
            """{"name":"researcher","description":"d","instructions":"i","unknown":true}""").RootElement));
        Assert.Throws<JsonException>(() => SubagentProfileContributionKind.Parse(JsonDocument.Parse(
            """{"name":"researcher","name":"reviewer","description":"d","instructions":"i"}""").RootElement));
    }

    [Fact(Timeout = 60_000)]
    public async Task CompanionConfigurationSectionsBindAndParticipateInSnapshots()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("companion-config");
        var configurationFile = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(
            configurationFile,
            """
            {
              "Maieutics": {
                "Model": { "Provider": "OpenAI", "Name": "test-model" },
                "Providers": { "OpenAI": { "ApiFlavor": "Responses", "ApiKey": "test-key" } },
                "SessionTitle": { "Provider": "test:title" },
                "Compaction": { "Contributors": { "builtin:compaction": { "Enabled": false } } },
                "Plugins": { "ModelComplete": {
                  "MaxConcurrentPerPlugin": 3, "MaxOutputTokens": 512, "TimeoutSeconds": 7 } },
                "Subagents": { "Profiles": { "researcher": {
                  "Enabled": false, "Tools": ["read_text"], "MaxDepth": 1,
                  "MaxTurnDurationSeconds": 45 }, "reviewer": { "Tools": [] } } }
              }
            }
            """,
            token);
        var builder = TestMaieuticsHost.CreateApplicationBuilder(["--config", configurationFile]);
        var host = builder.Build();
        try
        {
            var runtime = host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
            var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
            await pluginHosts.StartAsync(token);
            await runtime.InitializeAsync(pluginHosts, token);

            Assert.Equal("test:title", runtime.GetSessionTitleProviderId());
            Assert.False(runtime.IsCompactionContributorEnabled("builtin:compaction"));
            var settings = runtime.GetPluginModelCompleteSettings();
            Assert.Equal(3, settings.MaxConcurrentPerPlugin);
            Assert.Equal(512, settings.MaxOutputTokens);
            Assert.Equal(TimeSpan.FromSeconds(7), settings.Timeout);
            var profiles = runtime.SnapshotSubagentProfileOverrides();
            var profile = Assert.Single(profiles, static item => item.Name == "researcher");
            Assert.Equal("researcher", profile.Name);
            Assert.False(profile.Enabled);
            Assert.Equal(["read_text"], profile.Tools);
            Assert.Equal(1, profile.MaxDepth);
            Assert.Equal(45, profile.MaxTurnDurationSeconds);
            var reviewer = Assert.Single(profiles, static item => item.Name == "reviewer");
            Assert.NotNull(reviewer.Tools);
            Assert.Empty(reviewer.Tools ?? []);
            Assert.Empty(await pluginHosts.GetCompactionPromptsAsync(
                new CompactionPromptContext(null, "auto", 1, 1, 1, 128), null, token));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DisablingTheCompanionPromptContributorLeavesTheBuiltInPluginActive()
    {
        var token = TestContext.Current.CancellationToken;
        await using var area = TempArea.Create("companion-prompt-id");
        var configurationFile = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(
            configurationFile,
            """
            {
              "Maieutics": {
                "Model": { "Provider": "OpenAI", "Name": "test-model" },
                "Providers": { "OpenAI": { "ApiFlavor": "Responses", "ApiKey": "test-key" } },
                "Prompts": { "Contributors": {
                  "builtin:subagent-profiles-prompt": { "Enabled": false }
                } }
              }
            }
            """,
            token);
        var builder = TestMaieuticsHost.CreateApplicationBuilder(["--config", configurationFile]);
        var host = builder.Build();
        try
        {
            var runtime = host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
            var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
            await pluginHosts.StartAsync(token);
            await runtime.InitializeAsync(pluginHosts, token);
            Assert.False(runtime.ResolvePromptContributor("builtin:subagent-profiles-prompt")?.Enabled);
            Assert.Null(runtime.ResolvePromptContributor("builtin:subagent-profiles"));
            var registry = new SubagentProfileRegistry(() => pluginHosts, () => runtime);
            Assert.Contains(registry.Snapshot(), static profile =>
                profile.Name == "researcher" && profile.Source == "builtin:subagent-profiles");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task BuiltInSubagentProfilesResolveFromThePluginHost()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-profile-registry-{Guid.NewGuid():N}"),
            budget.Token,
            includeBuiltInPlugins: true);
        // The registry only resolves through harness during this test, before disposal.
        // ReSharper disable once AccessToDisposedClosure
        var registry = new SubagentProfileRegistry(() => harness.Manager);

        var researcher = registry.Resolve("researcher");

        Assert.NotNull(researcher);
        Assert.Equal("builtin:subagent-profiles", researcher.Source);
        Assert.True(researcher.IsBuiltIn);
        Assert.True(researcher.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(180), researcher.MaxTurnDuration);
        Assert.Equal(0, researcher.MaxDepth);
        Assert.Contains("read_text", researcher.Tools ?? []);
        Assert.Contains("agent_spawn", researcher.ExcludeTools ?? []);
        Assert.Contains(registry.Snapshot(), static profile => profile.Name == "reviewer");
        Assert.Contains(registry.Snapshot(), static profile => profile.Name == "planner");
    }

    [Fact(Timeout = 60_000)]
    public async Task BuiltInCompactionAndTitlePluginsAreActive()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-builtin-companions-{Guid.NewGuid():N}"),
            budget.Token,
            includeBuiltInPlugins: true);

        var approvals = harness.Manager.ListPluginApprovals();
        Assert.Contains(approvals, static plugin => plugin.PluginId == "builtin:compaction");
        Assert.Contains(approvals, static plugin => plugin.PluginId == "builtin:session-title");

        var entries = await harness.Manager.GetCompactionPromptsAsync(
            new CompactionPromptContext(null, "auto", 2, 1, 1, 512), null, budget.Token);
        var entry = Assert.Single(entries);
        Assert.Equal("builtin:compaction", entry.Source);
        Assert.Contains("compress an ongoing coding-assistant conversation", entry.Content);
    }

    [Fact(Timeout = 60_000)]
    public async Task NewCompanionDeclarationsRequireApprovalBeforeActivation()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var root = TempArea.Create("companion-approval");
        await using var approvals = TempArea.Create("companion-approval-store");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/companion"}""", budget.Token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """
            {
              "capabilities": ["model.complete", "session.read", "memory.read", "memory.write"],
              "extensions": {
                "SubagentProfile": [{ "name": "researcher", "description": "Read.",
                  "instructions": "Explore." }],
                "CompactionPrompt": [{ "name": "default", "content": "Summarize." }],
                "SessionTitle": [{ "provider": "main" }]
              }
            }
            """,
            budget.Token);
        var approvalsPath = Path.Combine(approvals.Path, "approvals.json");
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, approvalsPath);
        var pluginId = Path.GetFileName(root.Path);

        var approval = Assert.Single(harness.Manager.ListPluginApprovals(),
            plugin => plugin.PluginId == pluginId);
        Assert.Equal(PluginApprovalState.PendingApproval, approval.State);
        var review = Assert.IsType<PluginDeclarationReview>(
            harness.Manager.ReviewDeclaration(pluginId));
        Assert.Contains(review.Proposed, static item =>
            item.Kind == "capability" && item.Name == "model.complete");
        Assert.Contains(review.Proposed, static item =>
            item.Kind == "capability" && item.Name == "session.read");
        Assert.Contains(review.Proposed, static item =>
            item.Kind == "extension" && item.Name == "SubagentProfile");
        Assert.Contains(review.Proposed, static item =>
            item.Kind == "extension" && item.Name == "CompactionPrompt");
        Assert.Contains(review.Proposed, static item =>
            item.Kind == "extension" && item.Name == "SessionTitle");
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionTitleProviderRoundTripsThroughTheHostConnection()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-session-title-host-{Guid.NewGuid():N}"),
            budget.Token,
            includeBuiltInPlugins: true);

        var call = harness.Manager.GetSessionTitleAsync(
            new SessionTitleContext("request", "answer", null, "session-profile"),
            "builtin:session-title",
            null,
            budget.Token);
        var sent = await harness.Host.ReadSentAsync(budget.Token);
        var envelope = JsonSerializer.Deserialize(
            sent, ReplControlJsonContext.Default.ReplEnvelope) ??
            throw new InvalidOperationException("Missing host invoke envelope.");
        var invoke = JsonSerializer.Deserialize(
            envelope.Payload?.GetRawText() ?? string.Empty,
            ReplControlJsonContext.Default.HostInvokePayload) ??
            throw new InvalidOperationException("Missing host invoke payload.");
        Assert.Equal("builtin:session-title", invoke.PluginId);
        Assert.Equal("main", invoke.ExportName);
        Assert.Equal(ReplExtensionPointName.SessionTitle, invoke.ExtensionPoint);
        using var request = JsonDocument.Parse(invoke.Request?.GetRawText() ?? "{}");
        Assert.Equal("request", request.RootElement.GetProperty("initialRequest").GetString());
        Assert.Equal("answer", request.RootElement.GetProperty("latestAnswer").GetString());
        Assert.Equal("session-profile", request.RootElement.GetProperty("profile").GetString());

        using var title = JsonDocument.Parse("""{"title":"Plugin title"}""");
        var reply = new ReplEnvelope(
            envelope.Version,
            ReplMessageType.HostInvokeResult,
            envelope.CorrelationId,
            JsonSerializer.SerializeToElement(
                new HostInvokeResultPayload(title.RootElement.Clone()),
                ReplControlJsonContext.Default.HostInvokeResultPayload));
        harness.Manager.HandleHostMessage(JsonSerializer.Serialize(
            reply, ReplControlJsonContext.Default.ReplEnvelope));

        var result = await call;
        Assert.True(result.Executed);
        Assert.Equal("Plugin title", result.Title);

        harness.Manager.SetContributionsEnabled(false);
        var disabled = await harness.Manager.GetSessionTitleAsync(
            new SessionTitleContext("request", "answer", null),
            "builtin:session-title",
            null,
            budget.Token);
        Assert.False(disabled.Executed);

        Assert.True(
            SessionTitleContributionKind.CollectionWaitBudget > TimeSpan.FromSeconds(35));
    }

    [Fact(Timeout = 30_000)]
    public async Task CompactionOrchestratorOrdersByPriorityBuiltInSourceThenName()
    {
        var source = new FixedCompactionSource(
        [
            new CompactionPromptContribution("plugin:z", "default", "external-zero", 0),
            new CompactionPromptContribution("builtin:z", "default", "builtin-zero-z", 0),
            new CompactionPromptContribution("builtin:a", "default", "builtin-zero-a", 0),
            new CompactionPromptContribution("plugin:a", "default", "external-negative", -1),
            new CompactionPromptContribution("builtin:z", "aaa", "builtin-zero-aaa", 0)
        ]);
        var orchestrator = new CompactionPromptOrchestrator(source, configuration: null);

        var composed = await orchestrator.ComposeAsync(
            new CompactionPromptContext(null, "auto", 2, 1, 1, 512), null,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            "external-negative\n\nbuiltin-zero-a\n\nbuiltin-zero-aaa\n\nbuiltin-zero-z\n\nexternal-zero",
            composed);
    }

    private sealed class FixedCompactionSource(
        IReadOnlyList<CompactionPromptContribution> entries) : ICompactionPromptSource
    {
        public Task<IReadOnlyList<CompactionPromptContribution>> GetCompactionPromptsAsync(
            CompactionPromptContext context,
            Func<string, JsonElement?>? optionsAccessor,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(entries);
        }
    }

}
