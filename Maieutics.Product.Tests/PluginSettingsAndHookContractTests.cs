using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.AI;
using static Maieutics.Product.Tests.PluginProviderFixture;

namespace Maieutics.Product.Tests;

public sealed class PluginSettingsAndHookContractTests
{
    [Fact]
    public void SettingsSchemaPreservesJsonTypesAppliesLegacyOverridesAndMasksWriteOnly()
    {
        using var schemaDocument = JsonDocument.Parse(
            """
            {
              "type":"object",
              "title":"Plugin settings",
              "description":"Test settings schema",
              "additionalProperties":false,
              "properties":{
                "strictMode":{"type":"boolean","default":false},
                "maxRetries":{"type":"integer","minimum":0,"maximum":3,"default":1},
                "mode":{"type":"string","enum":["fast","full"],"default":"full"},
                "tags":{"type":"array","items":{"type":"string"},"default":[]},
                "secret":{"type":"string","writeOnly":true}
              }
            }
            """);
        var schema = PluginSettingsSchema.Parse(schemaDocument.RootElement);
        Assert.Equal("Plugin settings", schema.Root.Title);
        Assert.Equal("Test settings schema", schema.Root.Description);
        using var settingsDocument = JsonDocument.Parse(
            """{"strictMode":true,"maxRetries":2,"mode":"fast","tags":["001"],"secret":"top-secret","unknown":1}""");
        using var legacyDocument = JsonDocument.Parse("""{"maxRetries":3}""");
        var diagnostics = new List<string>();
        var resolved = schema.Resolve(settingsDocument.RootElement, legacyDocument.RootElement, diagnostics);

        Assert.True(resolved.GetProperty("strictMode").GetBoolean());
        Assert.Equal(JsonValueKind.Number, resolved.GetProperty("maxRetries").ValueKind);
        Assert.Equal(3, resolved.GetProperty("maxRetries").GetInt32());
        Assert.Equal("fast", resolved.GetProperty("mode").GetString());
        Assert.Equal("001", resolved.GetProperty("tags")[0].GetString());
        Assert.Equal("top-secret", resolved.GetProperty("secret").GetString());
        Assert.False(resolved.TryGetProperty("unknown", out _));

        var masked = schema.Mask(resolved);
        Assert.False(masked.TryGetProperty("secret", out _));
        Assert.Equal("fast", masked.GetProperty("mode").GetString());

        using var invalidDocument = JsonDocument.Parse("""{"maxRetries":9,"mode":"invalid"}""");
        var invalidDiagnostics = new List<string>();
        var fallback = schema.Resolve(invalidDocument.RootElement, null, invalidDiagnostics);
        Assert.Equal(1, fallback.GetProperty("maxRetries").GetInt32());
        Assert.Equal("full", fallback.GetProperty("mode").GetString());
        Assert.NotEmpty(invalidDiagnostics);
    }

    [Fact]
    public void SettingsSchemaValidatesNestedObjectsEnumNumbersAndMasksArrayWriteOnlyItems()
    {
        using var schemaDocument = JsonDocument.Parse(
            """
            {"type":"object","properties":{
              "tags":{"type":"array","items":{"type":"string","writeOnly":true}},
              "nested":{"type":"object","required":["id"],"additionalProperties":false,
                "properties":{"id":{"type":"integer"}}},
              "choice":{"type":"number","enum":[1]},
              "text":{"type":"string"}
            }}
            """);
        var schema = PluginSettingsSchema.Parse(schemaDocument.RootElement);
        using var candidate = JsonDocument.Parse(
            """{"tags":["secret"],"nested":{"id":1.0},"choice":1.0,"text":"value"}""");
        var diagnostics = new List<string>();
        var resolved = schema.Validate(candidate.RootElement, diagnostics);
        Assert.Empty(diagnostics);
        Assert.False(schema.Mask(resolved).TryGetProperty("tags", out _));

        using var invalid = JsonDocument.Parse("""{"nested":{"id":1,"extra":true}}""");
        var invalidDiagnostics = new List<string>();
        _ = schema.Validate(invalid.RootElement, invalidDiagnostics);
        Assert.Contains(invalidDiagnostics, static item => item.Contains("is not allowed"));
        using var missing = JsonDocument.Parse("""{"nested":{}}""");
        var missingDiagnostics = new List<string>();
        _ = schema.Validate(missing.RootElement, missingDiagnostics);
        Assert.Contains(missingDiagnostics, static item => item.Contains("required property 'id'"));
        Assert.True(schema.TryCoerceConfigurationPath(
            ["text"], "  keep  ", out var stringValue, out _));
        Assert.Equal("  keep  ", stringValue.GetString());

        using var closedSchemaDocument = JsonDocument.Parse(
            """{"type":"object","additionalProperties":false}""");
        var closedSchema = PluginSettingsSchema.Parse(closedSchemaDocument.RootElement);
        using var undeclaredDocument = JsonDocument.Parse("""{"bogus":1}""");
        var undeclaredDiagnostics = new List<string>();
        _ = closedSchema.Validate(undeclaredDocument.RootElement, undeclaredDiagnostics);
        Assert.Contains(undeclaredDiagnostics,
            static item => item.Contains("is not declared by settingsSchema"));
    }

    [Fact(Timeout = 30_000)]
    public async Task ManifestRecordsInspectionGrantsSettingsSchemaAndTransformPolicy()
    {
        await using var root = TempArea.Create("settings-manifest");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """
            {
              "entrypoints":{"worker":{"main":["./mod.ts"]}},
              "inspections":{
                "agentHooks":{"main":["UserPromptSubmit","TurnStop","AgentToolPostInvoke"]},
                "userInputRead":true,
                "assistantOutputRead":true,
                "toolResultTransform":true
              },
              "toolResultTransformFailurePolicy":"failClosed",
              "settingsSchema":{
                "type":"object",
                "properties":{"strictMode":{"type":"boolean","default":false}}
              }
            }
            """, token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "mod.ts"), "export {};", token);
        Assert.True(PluginManifest.TryLoad(root.Path, out var descriptor, out var error), error);
        Assert.NotNull(descriptor);
        Assert.True(descriptor.InspectionsUserInputRead);
        Assert.True(descriptor.InspectionsAssistantOutputRead);
        Assert.True(descriptor.InspectionsToolResultTransform);
        Assert.Equal("failClosed", descriptor.ToolResultTransformFailurePolicy);
        Assert.NotNull(descriptor.SettingsSchema);
        Assert.Contains(descriptor.AgentHooks, static hook => hook.Point == ReplExtensionPointName.UserPromptSubmit);
        Assert.Contains(descriptor.AgentHooks, static hook => hook.Point == ReplExtensionPointName.TurnStop);
        var review = PluginDeclarationFingerprint.Describe(descriptor);
        Assert.Contains(review, static item => item.Name == "userInputRead");
        Assert.Contains(review, static item => item.Name == "assistantOutputRead");
        Assert.Contains(review, static item => item.Name == "toolResultTransform");
        Assert.Contains(review, static item => item.Kind == "settingsSchema");
        var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(descriptor));

        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},"settingsSchema":{"type":"object","$ref":"https://example.invalid/schema"}}
            """, token);
        Assert.False(PluginManifest.TryLoad(root.Path, out _, out var invalidError));
        Assert.Contains("settingsSchema", invalidError);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", token);
        Assert.True(PluginManifest.TryLoad(root.Path, out var stripped, out var strippedError), strippedError);
        Assert.NotNull(stripped);
        Assert.NotEqual(fingerprint, PluginDeclarationFingerprint.Compute(stripped));
    }

    [Fact]
    public void PromptTemplateValidatesNamesPlaceholdersAndInterpolatesDeclaredArguments()
    {
        using var entry = JsonDocument.Parse(
            """
            {"name":"review-pr","description":"Review a branch.","arguments":[
              {"name":"base","description":"Target branch.","required":false,"default":"main"}
            ],"template":"Review changes against {{base}} and cite files."}
            """);
        var declaration = PromptTemplateContributionKind.ParseStatic(entry.RootElement, "plugin");
        Assert.Equal("plugin", declaration.Source);
        Assert.True(PromptTemplateContributionKind.TryInterpolate(
            declaration, new Dictionary<string, string>(), out var defaulted, out _));
        Assert.Equal("Review changes against main and cite files.", defaulted);
        Assert.True(PromptTemplateContributionKind.TryInterpolate(
            declaration, new Dictionary<string, string> { ["base"] = "release" }, out var expanded, out _));
        Assert.Equal("Review changes against release and cite files.", expanded);
        Assert.False(PromptTemplateContributionKind.TryInterpolate(
            declaration, new Dictionary<string, string> { ["other"] = "x" }, out _, out _));

        using var invalid = JsonDocument.Parse(
            """{"name":"BadName","template":"hello"}""");
        Assert.Throws<JsonException>(() =>
            PromptTemplateContributionKind.ParseStatic(invalid.RootElement, "plugin"));
        using var undeclared = JsonDocument.Parse(
            """{"name":"review","template":"Review {{missing}}."}""");
        Assert.Throws<JsonException>(() =>
            PromptTemplateContributionKind.ParseStatic(undeclared.RootElement, "plugin"));
    }

    [Fact(Timeout = 60_000)]
    public async Task StaticPromptTemplateIsDiscoveredExpandedAndApprovalGated()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("prompt-template");
        await using var approvals = TempArea.Create("prompt-template-approvals");
        await WritePluginAsync(root.Path,
            """
            {"extensions":{"PromptTemplate":[{
              "name":"review-pr",
              "description":"Review a branch.",
              "arguments":[{"name":"base","description":"Target branch.","default":"main"}],
              "template":"Review changes against {{base}}."
            }]}}
            """,
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, Path.Combine(approvals.Path, "approvals.json"));
        var id = Path.GetFileName(root.Path);
        Assert.Empty(harness.Manager.SnapshotPromptTemplates());
        await harness.Manager.ApproveAsync(id, budget.Token);
        var template = Assert.Single(harness.Manager.SnapshotPromptTemplates());
        Assert.Equal("review-pr", template.Name);
        Assert.Equal("plugin", template.Source);
        Assert.False(template.IsBuiltIn);
        Assert.Equal("base", Assert.Single(template.Arguments).Name);

        var expanded = await harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/review-pr base=release", Guid.NewGuid().ToString("N"), "/workspace", budget.Token);
        Assert.True(expanded.Found);
        Assert.True(expanded.Success);
        Assert.Equal("review-pr", expanded.TemplateName);
        Assert.Equal("Review changes against release.", expanded.Text);

        var cleared = await harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/review-pr base=\"\"", Guid.NewGuid().ToString("N"), "/workspace", budget.Token);
        Assert.True(cleared.Found);
        Assert.True(cleared.Success, cleared.Error);
        Assert.Equal("Review changes against .", cleared.Text);

        var invalid = await harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/review-pr other=value", Guid.NewGuid().ToString("N"), "/workspace", budget.Token);
        Assert.True(invalid.Found);
        Assert.False(invalid.Success);
    }

    [Fact(Timeout = 60_000)]
    public async Task DynamicPromptTemplateProviderReceivesArgumentsAndResolvedOptions()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("prompt-template-provider");
        await using var approvals = TempArea.Create("prompt-template-provider-approvals");
        await WritePluginAsync(root.Path,
            """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},
             "extensions":{"PromptTemplate":[{"name":"summarize","description":"Summarize a topic.","arguments":[{"name":"tone","default":"normal"}],"provider":"main"}]},
             "settingsSchema":{"type":"object","properties":{"prefix":{"type":"string","default":"P"}}}}
            """,
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path),
            settingsResolver: _ => JsonDocument.Parse("""{"prefix":"dynamic"}""").RootElement.Clone());
        var id = Path.GetFileName(root.Path);
        Register(harness.Manager, id, 0, "PromptTemplate");

        var expanding = harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/summarize tone=brief", Guid.NewGuid().ToString("N"), "/workspace", budget.Token);
        var invoke = await ReadInvokeAsync(harness, "PromptTemplate", budget.Token);
        var payload = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal("summarize", payload.GetProperty("name").GetString());
        Assert.Equal("brief", payload.GetProperty("arguments").GetProperty("tone").GetString());
        Assert.Equal("dynamic", payload.GetProperty("options").GetProperty("prefix").GetString());
        Reply(harness.Manager, invoke, """{"value":{"text":"Dynamic expanded prompt."}}""");
        var result = await expanding;
        Assert.True(result.Found);
        Assert.True(result.Success);
        Assert.Equal("Dynamic expanded prompt.", result.Text);
        Assert.Contains(harness.Manager.SnapshotPromptTemplates(),
            template => template.Name == "summarize" && template.PluginId == id &&
                        template.Arguments.Count == 1 && template.Arguments[0].Name == "tone");
        var ordinary = await harness.Manager.ExpandPromptTemplateInvocationAsync(
            "/not-a-template it's ordinary text", Guid.NewGuid().ToString("N"), "/workspace", budget.Token);
        Assert.False(ordinary.Found);
        Assert.False(ordinary.Success);
    }

    [Fact(Timeout = 30_000)]
    public async Task PreparedSubmissionCacheIsScopedByGenerationAndSession()
    {
        var submission = FrontendTurnSubmission.Create("hello", null);
        var calls = 0;
        Task<PreparedSubmission> Prepare(CancellationToken _)
        {
            calls++;
            return Task.FromResult(new PreparedSubmission(AgentTurn.FromText("prepared"), null, 0));
        }

        var token = TestContext.Current.CancellationToken;
        var first = await submission.GetOrPrepareAsync(1, "session-a", Prepare, token);
        var cached = await submission.GetOrPrepareAsync(1, "session-a", Prepare, token);
        Assert.Same(first, cached);
        Assert.Equal(1, calls);
        var nextGeneration = await submission.GetOrPrepareAsync(2, "session-a", Prepare, token);
        Assert.NotSame(first, nextGeneration);
        Assert.Equal(2, calls);
        var otherSession = await submission.GetOrPrepareAsync(2, "session-b", Prepare, token);
        Assert.NotSame(nextGeneration, otherSession);
        Assert.Equal(3, calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task CanceledPreparedSubmissionIsNotCachedOrLeftRunning()
    {
        var submission = FrontendTurnSubmission.Create("hello", null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        var calls = 0;
        var pending = submission.GetOrPrepareAsync(1, "session-a", async token =>
        {
            calls++;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new PreparedSubmission(AgentTurn.FromText("prepared"), null, 0);
        }, cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        var recovered = await submission.GetOrPrepareAsync(
            1, "session-a",
            _ =>
            {
                calls++;
                return Task.FromResult(new PreparedSubmission(AgentTurn.FromText("recovered"), null, 0));
            },
            TestContext.Current.CancellationToken);
        Assert.Equal("recovered", recovered.Turn.Contents.OfType<TextContent>().Single().Text);
        Assert.Equal(2, calls);
    }

    [Fact(Timeout = 60_000)]
    public async Task UserPromptSubmitHookHidesTextWithoutGrantAndReturnsBoundedDecision()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("user-submit-hook");
        await using var approvals = TempArea.Create("user-submit-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"agentHooks":{"main":["UserPromptSubmit"]}}}""",
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path),
            settingsResolver: _ => JsonDocument.Parse("""{"mode":"strict"}""").RootElement.Clone());
        var id = Path.GetFileName(root.Path);
        Register(harness.Manager, id, 0, "UserPromptSubmit");

        var pending = harness.Manager.EvaluateUserPromptSubmitAsync(
            new UserPromptSubmitEvaluateRequest("sub-1", Guid.NewGuid().ToString("D"), "raw secret", null, 1, "/work"),
            budget.Token);
        var invoke = await ReadInvokeAsync(harness, "UserPromptSubmit", budget.Token);
        var request = invoke.Payload?.GetProperty("request") ??
                      throw new InvalidOperationException("Missing request payload.");
        Assert.False(request.TryGetProperty("text", out _));
        Assert.Equal("strict", request.GetProperty("options").GetProperty("mode").GetString());
        Assert.Equal(1, request.GetProperty("attachmentCount").GetInt32());
        Reply(harness.Manager, invoke, """{"value":{"decision":"allow","additionalUserContext":"context"}}""");
        var allowed = await pending;
        Assert.True(allowed.Allowed);
        Assert.Equal(["context"], allowed.AdditionalContext);

        pending = harness.Manager.EvaluateUserPromptSubmitAsync(
            new UserPromptSubmitEvaluateRequest("sub-2", Guid.NewGuid().ToString("D"), "raw", null, 0, null),
            budget.Token);
        invoke = await ReadInvokeAsync(harness, "UserPromptSubmit", budget.Token);
        Reply(harness.Manager, invoke, JsonSerializer.Serialize(new
        {
            value = new { decision = "deny", reason = new string('r', 400) }
        }));
        var denied = await pending;
        Assert.False(denied.Allowed);
        Assert.NotNull(denied.Reason);
        Assert.True(denied.Reason?.Length <= 256);
    }

    [Fact(Timeout = 60_000)]
    public async Task TurnStopHookObeysContentGrantContinuationCeilingAndSubagentOptIn()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("turn-stop-hook");
        await using var approvals = TempArea.Create("turn-stop-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"agentHooks":{"main":["TurnStop"]}}}""",
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path));
        Register(harness.Manager, Path.GetFileName(root.Path), 0, "TurnStop");
        var hook = harness.Manager.CaptureTurnStopHook();
        Assert.NotNull(hook);
        var request = new AgentTurnStopRequest(
            AgentSessionId.Create(), AgentRunId.Create(), AgentRunKind.Root, 0, 2, "secret answer", ["echo"]);
        var pending = hook(request, budget.Token);
        var invoke = await ReadInvokeAsync(harness, "TurnStop", budget.Token);
        var payload = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.False(payload.TryGetProperty("assistantText", out _));
        Assert.Equal("root", payload.GetProperty("runKind").GetString());
        Assert.Equal("echo", payload.GetProperty("toolsInvoked")[0].GetString());
        Reply(harness.Manager, invoke, """{"value":{"decision":"continue","feedback":"Add a test."}}""");
        var decision = await pending;
        Assert.NotNull(decision);
        Assert.Equal(AgentTurnStopAction.Continue, decision.Action);
        Assert.Equal("Add a test.", decision.Feedback);

        var childRequest = request with { RunKind = AgentRunKind.Child };
        var childDecision = await hook(childRequest, budget.Token);
        Assert.NotNull(childDecision);
        Assert.Equal(AgentTurnStopAction.Accept, childDecision.Action);

        var followUp = hook(request with { ContinuationAttempt = 1 }, budget.Token);
        var followUpInvoke = await ReadInvokeAsync(harness, "TurnStop", budget.Token);
        Assert.Equal(1, followUpInvoke.Payload?.GetProperty("request").GetProperty("continuationAttempt").GetInt32());
        Reply(harness.Manager, followUpInvoke, """{"value":{"decision":"accept"}}""");
        var accepted = await followUp;
        Assert.NotNull(accepted);
        Assert.Equal(AgentTurnStopAction.Accept, accepted.Action);
    }

    [Fact(Timeout = 60_000)]
    public async Task ToolResultTransformRequiresBothGrantsAndFailClosedWithholdsOutput()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("tool-transform-hook");
        await using var approvals = TempArea.Create("tool-transform-approvals");
        await WritePluginAsync(root.Path,
            """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},
             "inspections":{"agentHooks":{"main":["AgentToolPostInvoke"]},
               "contentReadAll":true,"toolResultTransform":true},
             "toolResultTransformFailurePolicy":"failClosed"}
            """,
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path));
        Register(harness.Manager, Path.GetFileName(root.Path), 0, "AgentToolPostInvoke");
        var hook = harness.Manager.CaptureToolPostInvokeTransformHook();
        Assert.NotNull(hook);
        using var envelope = JsonDocument.Parse("""{"status":"ok","value":"SECRET"}""");
        var pending = hook(new AgentToolPostInvokeTransformRequest(
            AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), "provider-call",
            "tool", JsonDocument.Parse("""{"x":1}""").RootElement, "succeeded", envelope.RootElement.Clone()),
            budget.Token);
        var invoke = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        var payload = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal("tool.after", payload.GetProperty("event").GetString());
        Assert.False(payload.TryGetProperty("providerCallId", out _));
        Assert.Equal("SECRET", payload.GetProperty("result").GetProperty("value").GetString());
        Reply(harness.Manager, invoke, "{}", error: true);
        var decision = await pending;
        Assert.NotNull(decision);
        Assert.Equal(AgentToolPostInvokeTransformAction.Replace, decision.Action);
        var stub = decision.Result ?? throw new InvalidOperationException();
        Assert.Equal("ok", stub.GetProperty("status").GetString());
        Assert.Contains("Tool output withheld", stub.GetProperty("value").GetString());

        using var invalidEnvelope = JsonDocument.Parse("""{"status":"ok","value":"SECRET-2"}""");
        pending = hook(new AgentToolPostInvokeTransformRequest(
            AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), "provider-call-2",
            "tool", JsonDocument.Parse("""{"x":2}""").RootElement, "succeeded", invalidEnvelope.RootElement.Clone()),
            budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        Reply(harness.Manager, invoke, """{"value":{"action":"replace","result":"[REDACTED]"}}""");
        decision = await pending;
        Assert.NotNull(decision);
        Assert.Equal(AgentToolPostInvokeTransformAction.Replace, decision.Action);
        stub = decision.Result ?? throw new InvalidOperationException();
        Assert.Equal("ok", stub.GetProperty("status").GetString());
        Assert.Contains("Tool output withheld", stub.GetProperty("value").GetString());
        Assert.DoesNotContain("SECRET-2", stub.GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task UnapprovedPluginDescribeSettingsReturnsEmptyPair()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("unapproved-settings");
        await WritePluginAsync(root.Path,
            """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},
             "settingsSchema":{"type":"object","properties":{"mode":{"type":"string","default":"fast"}}}}
            """,
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token);
        var pluginId = Path.GetFileName(root.Path);
        Assert.Contains(harness.Manager.ListPluginApprovals(),
            plugin => plugin.PluginId == pluginId && plugin.State == PluginApprovalState.PendingApproval);
        var (schema, settings) = harness.Manager.ForWorkspace(null).DescribePluginSettings(pluginId);
        Assert.Null(schema);
        Assert.Null(settings);
        await harness.Manager.ApproveAsync(pluginId, budget.Token);
        var (approvedSchema, _) = harness.Manager.ForWorkspace(null).DescribePluginSettings(pluginId);
        Assert.NotNull(approvedSchema);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChainedToolTransformsRejectInvalidSecondReplacementUnderFailurePolicy(bool failClosed)
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("chained-transform");
        await WriteChainedTransformPluginsAsync(root.Path, failClosed, budget.Token);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root.Path);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, approvals);
        var registry = new
        {
            plugins = new[]
            {
                new { pluginId = "a-redactor", exportName = "main",
                    extensionPoints = new[] { "AgentToolPostInvoke" } },
                new { pluginId = "b-rejector", exportName = "main",
                    extensionPoints = new[] { "AgentToolPostInvoke" } }
            },
            reloadEpochs = new Dictionary<string, int>
            {
                ["a-redactor"] = 0,
                ["b-rejector"] = 0
            }
        };
        harness.Manager.HandleHostMessage(JsonSerializer.Serialize(new ReplEnvelope(1,
            ReplMessageType.ExtensionRegistry, null,
            JsonSerializer.SerializeToElement(registry)),
            ReplControlJsonContext.Default.ReplEnvelope));
        var hook = harness.Manager.CaptureToolPostInvokeTransformHook();
        Assert.NotNull(hook);
        using var envelope = JsonDocument.Parse("""{"status":"ok","value":"SECRET"}""");
        var pending = hook(new AgentToolPostInvokeTransformRequest(
            AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), "provider-call",
            "tool", JsonDocument.Parse("""{"x":1}""").RootElement, "succeeded", envelope.RootElement.Clone()),
            budget.Token);
        var first = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        Assert.Equal("a-redactor", first.Payload?.GetProperty("pluginId").GetString());
        Reply(harness.Manager, first,
            """{"value":{"action":"replace","result":{"status":"ok","value":"[REDACTED]"},"note":"redacted"}}""");
        var second = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        Assert.Equal("b-rejector", second.Payload?.GetProperty("pluginId").GetString());
        Assert.Equal("[REDACTED]",
            second.Payload?.GetProperty("request").GetProperty("result").GetProperty("value").GetString());
        Reply(harness.Manager, second,
            """{"value":{"action":"replace","result":"not-an-object"}}""");
        var decision = await pending;
        Assert.NotNull(decision);
        Assert.Equal(AgentToolPostInvokeTransformAction.Replace, decision.Action);
        var result = decision.Result ?? throw new InvalidOperationException();
        Assert.DoesNotContain("SECRET", result.GetRawText());
        if (failClosed)
        {
            Assert.Contains("Tool output withheld", result.GetProperty("value").GetString());
            Assert.Null(decision.Note);
        }
        else
        {
            Assert.Equal("[REDACTED]", result.GetProperty("value").GetString());
            Assert.Equal("redacted", decision.Note);
        }

        using var nextEnvelope = JsonDocument.Parse("""{"status":"ok","value":"SECRET-2"}""");
        var nextPending = hook(new AgentToolPostInvokeTransformRequest(
            AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), "provider-call-2",
            "tool", JsonDocument.Parse("""{"x":2}""").RootElement, "succeeded", nextEnvelope.RootElement.Clone()),
            budget.Token);
        var nextFirst = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        Reply(harness.Manager, nextFirst,
            """{"value":{"action":"replace","result":{"status":"ok","value":"[FIRST]"},"note":"first note"}}""");
        var nextSecond = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        Assert.Equal("[FIRST]",
            nextSecond.Payload?.GetProperty("request").GetProperty("result").GetProperty("value").GetString());
        Reply(harness.Manager, nextSecond,
            """{"value":{"action":"replace","result":{"status":"ok","value":"[SECOND]"}}}""");
        var nextDecision = await nextPending;
        Assert.NotNull(nextDecision);
        Assert.Equal("[SECOND]", nextDecision.Result?.GetProperty("value").GetString());
        Assert.Null(nextDecision.Note);
    }

    private static async Task WriteChainedTransformPluginsAsync(
        string root,
        bool failClosed,
        CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"),
            """
            {
              "name": "@test/root",
              "version": "0.1.0",
              "imports": {
                "a-redactor": "./a-redactor/mod.ts",
                "b-rejector": "./b-rejector/mod.ts"
              }
            }
            """, token);
        await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"),
            """{"entrypoints":{}}""", token);
        foreach (var id in new[] { "a-redactor", "b-rejector" })
        {
            var directory = Path.Combine(root, id);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "deno.json"),
                """{"name":"@test/PLUGIN_ID","version":"0.1.0"}"""
                    .Replace("PLUGIN_ID", id, StringComparison.Ordinal), token);
            var policy = id == "b-rejector"
                ? failClosed ? "failClosed" : "failOpen"
                : "failOpen";
            await File.WriteAllTextAsync(Path.Combine(directory, "maieutics.json"),
                """
                {
                  "entrypoints":{"worker":{"main":["./mod.ts"]}},
                  "inspections":{"agentHooks":{"main":["AgentToolPostInvoke"]},
                    "contentReadAll":true,"toolResultTransform":true},
                  "toolResultTransformFailurePolicy":"POLICY"
                }
                """.Replace("POLICY", policy, StringComparison.Ordinal), token);
            await File.WriteAllTextAsync(Path.Combine(directory, "mod.ts"), "export {};", token);
        }
    }

    private static void Register(PluginHostManager manager, string id, int epoch, string extensionPoint) =>
        manager.HandleHostMessage(JsonSerializer.Serialize(new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, null,
            JsonSerializer.SerializeToElement(new
            {
                plugins = new[]
                {
                    new { pluginId = id, exportName = "main", extensionPoints = new[] { extensionPoint } }
                },
                reloadEpochs = new Dictionary<string, int> { [id] = epoch }
            })),
            ReplControlJsonContext.Default.ReplEnvelope));
}
