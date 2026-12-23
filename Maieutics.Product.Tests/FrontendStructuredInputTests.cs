using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maieutics.Frontend;
using Maieutics.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendStructuredInputTests
{
    [Fact]
    public void CompatibilityFixturePreservesLegacyAndExplicitReferences()
    {
        using var stream = typeof(FrontendStructuredInputTests).Assembly.GetManifestResourceStream(
            "Maieutics.Product.Tests.Fixtures.structured-input-v1.json")
            ?? throw new InvalidOperationException("Missing structured input fixture.");
        using var fixture = JsonDocument.Parse(stream);
        foreach (var name in new[] { "legacy", "structured" })
        {
            var request = JsonSerializer.Deserialize(fixture.RootElement.GetProperty(name),
                FrontendSessionJsonContext.Default.FrontendTurnRequest)
                ?? throw new InvalidOperationException("Missing fixture request.");
            var submission = FrontendTurnSubmission.Create(request.Text, request.Input);
            Assert.Equal("[example](skill://absent)", submission.Text);
            if (name == "legacy") Assert.Null(submission.Input);
            else
            {
                Assert.NotNull(submission.Input);
                Assert.Collection(submission.Input.Context ?? [],
                    item => Assert.Equal("alpha", Assert.IsType<FrontendSkillContext>(item).Name),
                    item => Assert.Equal("yes", Assert.IsType<FrontendPromptContext>(item).Arguments?["question"]),
                    item => Assert.Equal("note.txt", Assert.IsType<FrontendObjectContext>(item).Name));
                var encoded = JsonSerializer.Serialize(new FrontendTurnRequest(Input: submission.Input),
                    FrontendSessionJsonContext.Default.FrontendTurnRequest);
                Assert.DoesNotContain("futureField", encoded);
                var roundTrip = JsonSerializer.Deserialize(encoded, FrontendSessionJsonContext.Default.FrontendTurnRequest);
                Assert.NotNull(roundTrip?.Input);
                Assert.Equal(3, roundTrip.Input.Context?.Count);
            }
        }
    }

    [Fact]
    public void CapturedPromptArgumentsCannotBeChangedByTheCaller()
    {
        var arguments = new Dictionary<string, string> { ["question"] = "original" };
        var context = new List<FrontendInputContext> { new FrontendPromptContext("server", "ask", arguments) };
        var submission = FrontendTurnSubmission.Create(null, new FrontendStructuredInput("", context));
        context.Clear();
        arguments["question"] = "changed";
        Assert.NotNull(submission.Input);
        var captured = Assert.IsType<FrontendPromptContext>(Assert.Single(submission.Input.Context ?? []));
        Assert.Equal("original", captured.Arguments?["question"]);
    }

    [Fact]
    public void SubmissionBoundsCountSelectedMetadataAndArguments()
    {
        var tooMany = Enumerable.Repeat<FrontendInputContext>(new FrontendSkillContext("alpha"), 65).ToArray();
        Assert.Equal(FrontendErrors.InvalidRequest, Assert.Throws<FrontendFailureException>(() =>
            FrontendTurnSubmission.Create(null, new FrontendStructuredInput("", tooMany))).Code);
        var tooLarge = new FrontendPromptContext("server", "ask",
            new Dictionary<string, string> { ["question"] = new('x', 32_000) });
        Assert.Equal(FrontendErrors.InputTooLarge, Assert.Throws<FrontendFailureException>(() =>
            FrontendTurnSubmission.Create(null, new FrontendStructuredInput("", [tooLarge]))).Code);
        Assert.Equal(FrontendErrors.InputTooLarge, Assert.Throws<FrontendFailureException>(() =>
            FrontendTurnSubmission.Create(null, new FrontendStructuredInput(new string('x', 32_001)))).Code);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LiteralMarkersStayVerbatimWithOrWithoutSelectedContext(bool queued, bool selected)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        await using var harness = await StartHostAsync(budget.Token);
        var sessionId = await harness.GetSessionIdAsync(budget.Token);
        var stored = harness.ObjectStore.Ingest(new MemoryStream([1, 2, 3]));
        var literal = $"[literal](skill://absent) [literal](mcp-prompt://absent/missing) " +
            $"[[maieutics:object sha256={new string('a', 64)} mime=text/plain name=\"missing.txt\"]]";
        object[] context = selected
            ? [new { kind = "object", sha256 = stored.Sha256, mediaType = "text/plain", name = "note.txt" },
               new { kind = "skill", name = "alpha" }]
            : [];
        var input = new { text = literal, context };
        await using var events = await harness.OpenEventsAsync(sessionId, budget.Token);
        await events.ReceiveFrameAsync(budget.Token);
        using var response = queued
            ? await harness.Client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/queue",
                new { items = new[] { new { input } } }, budget.Token)
            : await harness.Client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/turns", new { input }, budget.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await events.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "run.status" &&
            frame.GetProperty("state").GetString() == "idle", budget.Token);
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", budget.Token);
        var turn = Assert.Single(transcript.GetProperty("turns").EnumerateArray());
        var parts = turn.GetProperty("messages")[0].GetProperty("parts");
        Assert.Equal(literal, parts[0].GetProperty("text").GetString());
        Assert.Equal(selected ? 3 : 1, parts.GetArrayLength());
        if (selected)
        {
            Assert.Equal(stored.Sha256, parts[1].GetProperty("value").GetProperty("sha256").GetString());
            Assert.Contains("Alpha selected body", parts[2].GetProperty("text").GetString());
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextOnlyTurnIsAdmitted(bool queued)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        await using var harness = await StartHostAsync(budget.Token);
        var sessionId = await harness.GetSessionIdAsync(budget.Token);
        var input = new { text = "", context = new[] { new { kind = "skill", name = "alpha" } } };
        await using var events = await harness.OpenEventsAsync(sessionId, budget.Token);
        await events.ReceiveFrameAsync(budget.Token);
        using var response = queued
            ? await harness.Client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/queue",
                new { items = new[] { new { input } } }, budget.Token)
            : await harness.Client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/turns", new { input }, budget.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await events.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "run.status" &&
            frame.GetProperty("state").GetString() == "idle", budget.Token);
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", budget.Token);
        Assert.Single(transcript.GetProperty("turns").EnumerateArray());
        Assert.Contains("Alpha selected body", transcript.GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task CommittedBranchTargetReturnsOriginalInputAndCanBeLocated()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        await using var harness = await StartHostAsync(budget.Token);
        var sessionId = await harness.GetSessionIdAsync(budget.Token);
        var path = $"/v1/agent/sessions/{sessionId}";
        using var response = await harness.Client.PostAsJsonAsync($"{path}/turns",
            new { input = new { text = "find authored", context = new[] { new { kind = "skill", name = "alpha" } } } }, budget.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        var runId = Assert.IsType<string>(accepted.GetProperty("runId").GetString());
        await harness.WaitForTurnCommittedAsync(sessionId, budget.Token, runId);

        var view = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/entries", budget.Token);
        var row = Assert.Single(view.GetProperty("entries").EnumerateArray(), entry => entry.GetProperty("kind").GetString() == "input");
        var target = row.GetProperty("branch");
        Assert.Equal(1, target.GetProperty("keepCount").GetInt32());
        Assert.True(target.GetProperty("hasAuthoredInput").GetBoolean());
        var source = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/turns/{runId}/input", budget.Token);
        Assert.Equal("find authored", source.GetProperty("input").GetProperty("text").GetString());
        Assert.Equal("alpha", source.GetProperty("input").GetProperty("context")[0].GetProperty("name").GetString());
        var search = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=authored", budget.Token);
        Assert.Equal("durable", search.GetProperty("coverage").GetString());
        var hit = Assert.Single(search.GetProperty("hits").EnumerateArray());
        Assert.Equal(runId, hit.GetProperty("runId").GetString());
        var location = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/locate?runId={runId}&messageIndex=0", budget.Token);
        Assert.Equal(row.GetProperty("id").GetString(), location.GetProperty("entryId").GetString());
        var history = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/history?limit=1", budget.Token);
        Assert.Equal("find authored", history.GetProperty("turns")[0].GetProperty("authoredInput").GetProperty("text").GetString());
        Assert.Contains("Alpha selected body", history.GetProperty("turns")[0].GetProperty("messages").GetRawText());
        var assistantSearch = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=seen", budget.Token);
        var assistantHit = Assert.Single(assistantSearch.GetProperty("hits").EnumerateArray());
        var assistantIndex = assistantHit.GetProperty("messageIndex").GetInt32();
        var assistantLocation = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/view/locate?runId={runId}&messageIndex={assistantIndex}", budget.Token);
        var assistantRow = Assert.Single(view.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("kind").GetString() == "message");
        Assert.Equal(assistantRow.GetProperty("id").GetString(), assistantLocation.GetProperty("entryId").GetString());
        var unavailable = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/view/locate?runId={runId}&messageIndex=99", budget.Token);
        Assert.False(unavailable.GetProperty("available").GetBoolean());
        Assert.False(unavailable.TryGetProperty("entryId", out _));
    }

    [Fact(Timeout = 60_000)]
    public async Task QueueReadbackKeepsSelectionsAndResolvesTheirCurrentCatalogAtAdmission()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var provider = new GatedModelProvider(answer: "seen");
        SkillCatalog? catalog = null;
        await using var harness = await StartHostAsync(budget.Token, provider, value => catalog = value);
        Assert.NotNull(catalog);
        var sessionId = await harness.GetSessionIdAsync(budget.Token);
        var capabilities = await harness.Client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", budget.Token);
        Assert.Equal(1, capabilities.GetProperty("structuredInput").GetProperty("version").GetInt32());
        await using var events = await harness.OpenEventsAsync(sessionId, budget.Token);
        await events.ReceiveFrameAsync(budget.Token);
        using var response = await harness.Client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/queue",
            new
            {
                items = new object[] {
                new { text = "hold the queue" },
                new { input = new { text = "", context = new[] { new { kind = "skill", name = "alpha" } } } },
                new { input = new { text = "recover me", context = new[] { new { kind = "skill", name = "gone" } } } }
            }
            }, budget.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        var lastId = accepted.GetProperty("items")[2].GetProperty("id").GetString();
        await provider.WaitForParkedAsync(budget.Token);
        var snapshot = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/queue", budget.Token);
        Assert.Equal(2, snapshot.GetProperty("items").GetArrayLength());
        var pending = snapshot.GetProperty("items")[0];
        Assert.False(pending.TryGetProperty("text", out _));
        Assert.Equal("alpha", pending.GetProperty("input").GetProperty("context")[0].GetProperty("name").GetString());

        catalog.UpdatePluginContribution("test", [new SkillDescriptor("alpha", "Updated skill",
            SkillSource.PluginGenerated, "generated", BodyText: "Fresh body at queue admission")]);
        provider.ReleaseNext();
        await provider.WaitForParkedAsync(budget.Token);
        provider.ReleaseNext();
        var frames = await events.CollectUntilAsync(frame =>
            frame.GetProperty("type").GetString() == "queue.updated" &&
            frame.GetProperty("queue").GetProperty("outcomes").EnumerateArray().Any(outcome =>
                outcome.GetProperty("itemId").GetString() == lastId && outcome.GetProperty("state").GetString() == "failed"),
            budget.Token);
        var failed = Assert.Single(frames[^1].GetProperty("queue").GetProperty("outcomes").EnumerateArray(),
            outcome => outcome.GetProperty("itemId").GetString() == lastId);
        Assert.Equal("skill_unknown", failed.GetProperty("error").GetProperty("code").GetString());
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/transcript", budget.Token);
        Assert.Equal(2, transcript.GetProperty("turns").GetArrayLength());
        Assert.Contains("Fresh body at queue admission", transcript.GetRawText());
        Assert.DoesNotContain("Alpha selected body", transcript.GetRawText());
    }

    [Theory(Timeout = 60_000)]
    [InlineData("{}")]
    [InlineData("{\"text\":\"legacy\",\"input\":{\"text\":\"literal\"}}")]
    [InlineData("{\"input\":{\"text\":\"\"}}")]
    [InlineData("{\"input\":{\"text\":null}}")]
    [InlineData("{\"input\":{\"text\":\"%status\",\"context\":[{\"kind\":\"skill\",\"name\":\"alpha\"}]}}")]
    [InlineData("{\"input\":{\"text\":\"x\",\"context\":[null]}}")]
    [InlineData("{\"input\":{\"text\":\"x\",\"context\":[{\"name\":\"alpha\"}]}}")]
    [InlineData("{\"input\":{\"text\":\"x\",\"context\":[{\"kind\":\"future\"}]}}")]
    [InlineData("{\"input\":{\"text\":\"x\",\"context\":[{\"kind\":\"skill\",\"name\":\"BAD\"}]}}")]
    [InlineData("{\"input\":{\"text\":\"x\",\"context\":[{\"kind\":\"object\",\"sha256\":\"invalid\"}]}}")]
    public async Task InvalidInputIsRejectedBeforeTurnOrQueueMutation(string json)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        await using var harness = await StartHostAsync(budget.Token);
        var sessionId = await harness.GetSessionIdAsync(budget.Token);
        foreach (var route in new[] { "turns", "queue" })
        {
            using var payload = new StringContent(route == "queue" ? $"{{\"items\":[{json}]}}" : json,
                System.Text.Encoding.UTF8, "application/json");
            using var response = await harness.Client.PostAsync($"/v1/agent/sessions/{sessionId}/{route}", payload, budget.Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var failure = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
            Assert.Equal("invalid_request", failure.GetProperty("code").GetString());
        }
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/transcript", budget.Token);
        Assert.Empty(transcript.GetProperty("turns").EnumerateArray());
        var queue = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/queue", budget.Token);
        Assert.Empty(queue.GetProperty("outcomes").EnumerateArray());
    }

    private static Task<FrontendApiIntegrationTests.FrontendHarness> StartHostAsync(CancellationToken cancellationToken,
        GatedModelProvider? provider = null, Action<SkillCatalog>? captureCatalog = null) =>
        FrontendApiIntegrationTests.FrontendHarness.StartAsync(cancellationToken,
            provider ?? new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "seen"),
            hanging: false,
            configureBuilder: builder => builder.Services.AddSingleton(_ =>
            {
                var catalog = SkillCatalog.Create([], TimeProvider.System, NullLogger<SkillCatalog>.Instance);
                catalog.UpdatePluginContribution("test", [new SkillDescriptor("alpha", "Test skill",
                    SkillSource.PluginGenerated, "generated", BodyText: "Alpha selected body"),
                    new SkillDescriptor("gone", "Removed skill", SkillSource.PluginGenerated, "generated", BodyText: "Gone body")]);
                captureCatalog?.Invoke(catalog);
                return catalog;
            }),
            transformConfiguration: body => body.Replace("\"Maieutics\": {",
                "\"Maieutics\": { \"Agent\": { \"Persistence\": { \"Enabled\": true } },", StringComparison.Ordinal));
}
