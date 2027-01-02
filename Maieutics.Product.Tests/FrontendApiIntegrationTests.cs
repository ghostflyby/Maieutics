using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Permissions;
using Maieutics.Persistence;
using Maieutics.Plugins;
using Maieutics.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendApiIntegrationTests
{
    private const string Answer = "streamed answer";

    [Fact(Timeout = 60_000)]
    public async Task ManagementMutationsKeepBodyRejectionsAndApplyOnlyReviewedRevisions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var plugins = new ReviewedPlugin();
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false, configureBuilder: builder =>
        {
            builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 256);
            builder.Services.Replace(ServiceDescriptor.Singleton<IFrontendPluginManagement>(plugins));
        });
        var sessionId = await harness.GetSessionIdAsync(token);
        var id = new AgentSessionId(Guid.ParseExact(sessionId, "N"));
        var runId = AgentRunId.Create();
        var changeName = $"review-{Guid.NewGuid():N}.txt";
        var root = harness.Workspaces.Resolve(id).RootPath;
        var local = Path.Combine(root, changeName);
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = new AgentToolContext(id, runId, AgentToolCallId.Create(), static (_, _) => ValueTask.CompletedTask)
            }
        };
        const string approval = "/v1/plugins/test/approval";
        var changes = $"/v1/agent/sessions/{sessionId}/changes";
        await harness.WorkspaceEdits.ApplyComputedContentAsync($"workspace://local/{changeName}", "created content", arguments, token);
        try
        {
            var change = Assert.Single(await harness.Client.GetFromJsonAsync<FrontendFileChange[]>(
                $"{changes}?runId={runId}", FrontendWorkspaceJsonContext.Default.FrontendFileChangeArray, token) ?? []);
            harness.PermissionOverrides.Set(id, new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Read] = new() { DenyAll = true }
                }
            });
            using var forbidden = await harness.Client.GetAsync($"{changes}/{change.Id}", token);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("workspace_read_forbidden",
                (await forbidden.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
            harness.PermissionOverrides.Clear(id);
            var revert = $"{changes}/{change.Id}/revert";
            foreach (var path in new[] { approval, revert })
            {
                foreach (var malformed in new[] { "", "{", "null", "{}" })
                {
                    using var response = await harness.Client.PostAsync(path,
                        new StringContent(malformed, Encoding.UTF8, "application/json"), token);
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    var problem = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                    Assert.Equal("invalid_request", problem.GetProperty("code").GetString());
                }
                using var oversized = await harness.Client.PostAsync(path,
                    new StringContent(new string(' ', 1024), Encoding.UTF8, "application/json"), token);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
            }
            Assert.False(plugins.Approved);
            Assert.Equal("created content", await File.ReadAllTextAsync(local, token));

            var review = await harness.Client.GetFromJsonAsync<FrontendPluginDeclaration>("/v1/plugins/test/declaration",
                FrontendPluginJsonContext.Default.FrontendPluginDeclaration, token);
            Assert.NotNull(review);
            using var stale = await harness.Client.PostAsJsonAsync(approval, new { fingerprint = new string('A', 64) }, token);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using var approve = await harness.Client.PostAsJsonAsync(approval, new { fingerprint = review.Fingerprint }, token);
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
            Assert.True(plugins.Approved);

            using var revoke = await harness.Client.DeleteAsync(approval, token);
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
            Assert.False(plugins.Approved);
            var revoked = await revoke.Content.ReadFromJsonAsync<FrontendPluginDeclaration>(
                FrontendPluginJsonContext.Default.FrontendPluginDeclaration, token);
            Assert.Equal("PendingApproval", revoked?.State);

            using var disable = await harness.Client.PutAsJsonAsync(
                "/v1/plugins/enabled", new { enabled = false }, token);
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            Assert.False(plugins.Enabled);
            using var enable = await harness.Client.PutAsJsonAsync(
                "/v1/plugins/enabled", new { enabled = true }, token);
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            Assert.True(plugins.Enabled);

            await File.WriteAllTextAsync(local, "user edit", token);
            using var conflict = await harness.Client.PostAsJsonAsync(revert, new { expectedRevision = change.AfterRevision }, token);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("user edit", await File.ReadAllTextAsync(local, token));
            await File.WriteAllTextAsync(local, "created content", token);
            using var restored = await harness.Client.PostAsJsonAsync(revert, new { expectedRevision = change.AfterRevision }, token);
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            Assert.False(File.Exists(local));
        }
        finally { File.Delete(local); }
    }

    [Fact(Timeout = 60_000)]
    public async Task CheckpointRoutesInspectAndRestoreTheWholeMutatingRunOrFailClosed()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var id = new AgentSessionId(Guid.ParseExact(sessionId, "N"));
        var runId = AgentRunId.Create();
        var root = harness.Workspaces.Resolve(id).RootPath;
        var first = $"checkpoint-a-{Guid.NewGuid():N}.txt";
        var second = $"checkpoint-b-{Guid.NewGuid():N}.txt";
        var firstPath = Path.Combine(root, first);
        var secondPath = Path.Combine(root, second);
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = new AgentToolContext(id, runId, AgentToolCallId.Create(),
                    static (_, _) => ValueTask.CompletedTask)
            }
        };
        var checkpoints = $"/v1/agent/sessions/{sessionId}/checkpoints";
        try
        {
            await File.WriteAllTextAsync(firstPath, "one", token);
            await File.WriteAllTextAsync(secondPath, "two", token);
            await harness.WorkspaceEdits.ApplyComputedContentAsync($"workspace://local/{first}", "changed one",
                arguments, token);
            await harness.WorkspaceEdits.ApplyComputedContentAsync($"workspace://local/{second}", "changed two",
                arguments, token);

            var summaries = await harness.Client.GetFromJsonAsync(checkpoints,
                FrontendWorkspaceJsonContext.Default.FrontendCheckpointSummaryArray, token) ?? [];
            var summary = Assert.Single(summaries);
            Assert.True(summary.Complete);
            Assert.Equal(2, summary.FileCount);

            var review = await harness.Client.GetFromJsonAsync($"{checkpoints}/{summary.Id}",
                FrontendWorkspaceJsonContext.Default.FrontendCheckpointReview, token);
            Assert.NotNull(review);
            Assert.Equal(2, review.Files.Length);
            Assert.Contains(review.Files, file => file.Diff is not null && file.Diff.Contains("+changed one",
                StringComparison.Ordinal));
            Assert.True(review.Git?.Available);

            await File.WriteAllTextAsync(firstPath, "user edit", token);
            using var conflict = await harness.Client.PostAsJsonAsync($"{checkpoints}/{summary.Id}/restore",
                new { expectedRevision = summary.Revision }, token);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("user edit", await File.ReadAllTextAsync(firstPath, token));
            Assert.Equal("changed two", await File.ReadAllTextAsync(secondPath, token));

            await File.WriteAllTextAsync(firstPath, "changed one", token);
            using var restored = await harness.Client.PostAsJsonAsync($"{checkpoints}/{summary.Id}/restore",
                new { expectedRevision = summary.Revision }, token);
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            var response = await restored.Content.ReadFromJsonAsync(
                FrontendWorkspaceJsonContext.Default.FrontendCheckpointRestoreResponse, token);
            Assert.True(response?.Checkpoint.Restored);
            Assert.Equal("one", await File.ReadAllTextAsync(firstPath, token));
            Assert.Equal("two", await File.ReadAllTextAsync(secondPath, token));

            using var git = await harness.Client.GetAsync(
                $"/v1/agent/sessions/{sessionId}/workspace/git", token);
            Assert.Equal(HttpStatusCode.OK, git.StatusCode);
        }
        finally
        {
            File.Delete(firstPath);
            File.Delete(secondPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AViewlessRunAdmissionRejectsANewViewUntilItsCommittedSnapshotCanBeSeeded()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false, configureBuilder: builder =>
        {
            RegisterVolatileManager(builder, inner => new PausedProfileProvider(inner, entered, release.Task));
        });
        var sessionId = harness.SessionManager.Id.ToString();
        var pinned = new List<FrontendSessionService.ConversationReservation>();
        Task<FrontendTurnAccepted>? starting = null;
        try
        {
            for (var index = 0; index < 16; index++)
            {
                var other = harness.SessionManager.StartNew();
                pinned.Add(harness.SessionService.OpenConversation(other.ToString()));
            }
            starting = harness.SessionService.StartTurnAsync(sessionId, "viewless run", token);
            var admission = await Task.WhenAny(entered.Task, starting).WaitAsync(token);
            Assert.Same(entered.Task, admission);
            pinned[0].Dispose();
            var viewPath = $"/v1/agent/sessions/{sessionId}/view/entries";
            using var unavailable = await harness.Client.GetAsync(viewPath, token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal("view_unavailable",
                (await unavailable.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
            release.TrySetResult();
            var accepted = await starting;
            await harness.WaitForTurnCommittedAsync(sessionId, token, accepted.RunId);
            var page = await harness.Client.GetFromJsonAsync<JsonElement>(viewPath, token);
            Assert.Contains(page.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("preview").GetString() == "viewless run");
        }
        finally
        {
            foreach (var reservation in pinned) reservation.Dispose();
            release.TrySetResult();
            if (starting is not null) await starting.WaitAsync(token);
        }
    }

    private static void RegisterVolatileManager(WebApplicationBuilder builder,
        Func<IAgentRunProfileProvider, IAgentRunProfileProvider>? decorate = null) =>
        builder.Services.Replace(ServiceDescriptor.Singleton(services =>
        {
            var provider = services.GetRequiredService<IMaieuticsRunProfileProvider>();
            return new MaieuticsAgentSessionManager(decorate?.Invoke(provider) ?? provider,
                familiesRoot: null, storeFactory: null,
                services.GetRequiredService<ILogger<MaieuticsAgentSessionManager>>());
        }));

    private sealed class SwitchingProjector : ISearchTextProjector
    {
        internal SearchTextProjectionQuality Quality { get; set; } =
            SearchTextProjectionQuality.Unavailable;

        public Task<SearchTextProjection[]> ProjectAsync(IReadOnlyList<string> sources,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(sources.Select(source => new SearchTextProjection(
                Quality == SearchTextProjectionQuality.Exact
                    ? source.Replace("(https://needle.example)", "", StringComparison.Ordinal)
                    : source,
                Quality)).ToArray());
        }
    }

    private sealed class PausedProfileProvider(
        IAgentRunProfileProvider inner, TaskCompletionSource entered, Task release) : IAgentRunProfileProvider
    {
        public async Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return await inner.AcquireAsync(cancellationToken);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task RetainedHistoryLocatesCommittedRowsButNotTheActiveInput()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false,
            configureBuilder: builder => RegisterVolatileManager(builder));
        var sessionId = harness.SessionManager.Id.ToString();
        var path = $"/v1/agent/sessions/{sessionId}";
        var run = await harness.SubmitTurnAsync(sessionId, "retained needle", token);
        await provider.WaitForParkedAsync(token);
        var active = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/entries", token);
        Assert.Contains(active.GetProperty("entries").EnumerateArray(), entry => entry.GetProperty("kind").GetString() == "input");
        var uncommitted = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/locate?runId={run}&messageIndex=0", token);
        Assert.False(uncommitted.GetProperty("available").GetBoolean());

        provider.ReleaseNext();
        await harness.WaitForTurnCommittedAsync(sessionId, token, run);
        var page = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/entries", token);
        foreach (var (query, kind) in new[] { ("needle", "input"), (Answer, "message") })
        {
            var search = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q={Uri.EscapeDataString(query)}", token);
            Assert.Equal("retained", search.GetProperty("coverage").GetString());
            var hit = Assert.Single(search.GetProperty("hits").EnumerateArray());
            var index = hit.GetProperty("messageIndex").GetInt32();
            var location = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/locate?runId={run}&messageIndex={index}", token);
            Assert.True(location.GetProperty("available").GetBoolean(), "Committed retained history must locate its visible projection row without SQLite.");
            var row = Assert.Single(page.GetProperty("entries").EnumerateArray(), entry => entry.GetProperty("kind").GetString() == kind);
            Assert.Equal(row.GetProperty("id").GetString(), location.GetProperty("entryId").GetString());
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task HistorySearchEnumeratesAndLocatesRepeatedMessageOccurrences()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        await using var harness = await StartHostAsync(token);
        var sessionId = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{sessionId}";
        var runId = await harness.SubmitTurnAsync(sessionId, "needle needle", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var first = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&limit=1", token);
        var firstHit = Assert.Single(first.GetProperty("hits").EnumerateArray());
        Assert.Equal("needle", firstHit.GetProperty("query").GetString());
        Assert.Equal(0, firstHit.GetProperty("occurrence").GetInt32());
        Assert.Equal(2, firstHit.GetProperty("occurrenceCount").GetInt32());
        var messageIndex = firstHit.GetProperty("messageIndex").GetInt32();
        var cursor = Assert.IsType<string>(first.GetProperty("cursor").GetString());

        var second = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&limit=1&cursor={Uri.EscapeDataString(cursor)}", token);
        var secondHit = Assert.Single(second.GetProperty("hits").EnumerateArray());
        Assert.Equal(messageIndex, secondHit.GetProperty("messageIndex").GetInt32());
        Assert.Equal(1, secondHit.GetProperty("occurrence").GetInt32());
        Assert.Equal(2, secondHit.GetProperty("occurrenceCount").GetInt32());
        var secondCursor = Assert.IsType<string>(second.GetProperty("cursor").GetString());
        var last = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&limit=1&cursor={Uri.EscapeDataString(secondCursor)}", token);
        Assert.Empty(last.GetProperty("hits").EnumerateArray());
        Assert.True(!last.TryGetProperty("cursor", out var nextCursor) ||
            nextCursor.ValueKind == JsonValueKind.Null);

        var location = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/view/locate?runId={runId}&messageIndex={messageIndex}&q=needle&occurrence=1&occurrences=2",
            token);
        Assert.True(location.GetProperty("available").GetBoolean());
        Assert.Equal("needle", location.GetProperty("query").GetString());
        Assert.Equal(1, location.GetProperty("occurrence").GetInt32());
        Assert.Equal(2, location.GetProperty("occurrenceCount").GetInt32());
        var page = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/entries", token);
        var input = Assert.Single(page.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("kind").GetString() == "input");
        Assert.Equal(input.GetProperty("id").GetString(), location.GetProperty("entryId").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task HistorySearchProjectsRenderedMarkdownInlineFormatting()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: "**wo**rld Hello **world** 你**好**世界\n\nmatrix[row][column]\n\n[Linux][Windows]\n\n    **literal**\n    [label](https://example.com)");
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{sessionId}";
        var runId = await harness.SubmitTurnAsync(sessionId, "question", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        foreach (var (query, expected) in new[]
                 {
                     ("world", 2), ("Hello world", 1), ("你好世界", 1), ("column", 1),
                     ("[Linux][Windows]", 1), ("literal", 1), ("https://example.com", 1)
                 })
        {
            var search = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"{path}/search?q={Uri.EscapeDataString(query)}", token);
            var hits = search.GetProperty("hits").EnumerateArray().ToArray();
            Assert.Equal(expected, hits.Length);
            for (var index = 0; index < hits.Length; index++)
            {
                Assert.Equal(query, hits[index].GetProperty("query").GetString());
                Assert.Equal(index, hits[index].GetProperty("occurrence").GetInt32());
                Assert.Equal(expected, hits[index].GetProperty("occurrenceCount").GetInt32());
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task HistorySearchMarksProjectionFallbackIncomplete()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: "---\nfoo: [\n---\n\nbody needle");
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{sessionId}";
        var runId = await harness.SubmitTurnAsync(sessionId, "question", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var search = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=needle", token);
        Assert.True(search.GetProperty("incomplete").GetBoolean());
        var hit = Assert.Single(search.GetProperty("hits").EnumerateArray());
        Assert.Equal("needle", hit.GetProperty("query").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task HistorySearchIncompleteCoversOnlyVisitedMessages()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: "---\nfoo: [\n---\n\nbody needle");
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{sessionId}";
        var runId = await harness.SubmitTurnAsync(sessionId,
            string.Join(" ", Enumerable.Repeat("needle", 20)), token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var first = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=needle", token);
        Assert.False(first.TryGetProperty("incomplete", out var firstIncomplete) &&
            firstIncomplete.GetBoolean());
        Assert.Equal(16, first.GetProperty("hits").GetArrayLength());
        var cursor = Assert.IsType<string>(first.GetProperty("cursor").GetString());
        var second = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&cursor={Uri.EscapeDataString(cursor)}", token);
        Assert.True(second.GetProperty("incomplete").GetBoolean());
        Assert.Equal(5, second.GetProperty("hits").GetArrayLength());
    }

    [Fact(Timeout = 60_000)]
    public async Task HistorySearchPinsMatchModeAcrossSameMessagePages()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        var projector = new SwitchingProjector();
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: string.Concat(Enumerable.Repeat("[needle](https://needle.example)\n\n", 20)));
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false,
            configureBuilder: builder => builder.Services.Replace(
                ServiceDescriptor.Singleton<ISearchTextProjector>(projector)));
        var sessionId = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{sessionId}";
        var runId = await harness.SubmitTurnAsync(sessionId, "question", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var first = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=needle", token);
        Assert.True(first.GetProperty("incomplete").GetBoolean());
        Assert.Equal(Enumerable.Range(0, 16), Occurrences(first));
        var cursor = Assert.IsType<string>(first.GetProperty("cursor").GetString());

        projector.Quality = SearchTextProjectionQuality.Exact;
        var second = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&cursor={Uri.EscapeDataString(cursor)}", token);
        Assert.True(second.GetProperty("incomplete").GetBoolean());
        Assert.Equal(Enumerable.Range(16, 16), Occurrences(second));
        var next = Assert.IsType<string>(second.GetProperty("cursor").GetString());

        var third = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle&cursor={Uri.EscapeDataString(next)}", token);
        Assert.True(third.GetProperty("incomplete").GetBoolean());
        Assert.Equal(Enumerable.Range(32, 8), Occurrences(third));
        Assert.False(third.TryGetProperty("cursor", out var end) && end.ValueKind != JsonValueKind.Null);

        var projected = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"{path}/search?q=needle", token);
        Assert.Equal(Enumerable.Range(0, 16), Occurrences(projected));
        var projectedCursor = Assert.IsType<string>(projected.GetProperty("cursor").GetString());
        projector.Quality = SearchTextProjectionQuality.Unavailable;
        using var expired = await harness.Client.GetAsync(
            $"{path}/search?q=needle&cursor={Uri.EscapeDataString(projectedCursor)}", token);
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
    }

    private static IEnumerable<int> Occurrences(JsonElement page) =>
        page.GetProperty("hits").EnumerateArray().Select(hit => hit.GetProperty("occurrence").GetInt32());

    [Fact(Timeout = 60_000)]
    public async Task RetainedHistoryRejectsTamperedAndSupersededCursors()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: Answer, requestCount: 3);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false,
            configureBuilder: builder => RegisterVolatileManager(builder));
        var sessionId = harness.SessionManager.Id.ToString();
        var path = $"/v1/agent/sessions/{sessionId}/history?limit=1";
        foreach (var text in new[] { "first", "second" })
        {
            var run = await harness.SubmitTurnAsync(sessionId, text, token);
            await harness.WaitForTurnCommittedAsync(sessionId, token, run);
        }
        var first = await harness.Client.GetFromJsonAsync<JsonElement>(path, token);
        Assert.Equal("retained", first.GetProperty("coverage").GetString());
        var cursor = Assert.IsType<string>(first.GetProperty("cursor").GetString());
        var next = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}&cursor={cursor}", token);
        Assert.Equal(1, next.GetProperty("offset").GetInt32());
        var tampered = $"{(cursor[0] == 'A' ? 'B' : 'A')}{cursor[1..]}";

        static async Task AssertExpiredAsync(FrontendHarness harness, string path, string value, CancellationToken token)
        {
            using var response = await harness.Client.GetAsync($"{path}&cursor={value}", token);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("history_snapshot_expired",
                (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        await AssertExpiredAsync(harness, path, tampered, token);
        var last = await harness.SubmitTurnAsync(sessionId, "third", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, last);
        await AssertExpiredAsync(harness, path, cursor, token);
    }

    [Fact(Timeout = 60_000)]
    public async Task DurableHistoryReturnsTypedFailureWhenOneTurnExceedsThePageBudget()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false,
            transformConfiguration: body => body.Replace("\"Maieutics\": {",
                "\"Maieutics\": { \"Agent\": { \"Persistence\": { \"Enabled\": true } },", StringComparison.Ordinal));
        var sessionId = await harness.GetSessionIdAsync(token);
        var id = new AgentSessionId(Guid.ParseExact(sessionId, "N"));
        using (var store = new SqliteTranscriptStore(SqliteTranscriptStore.FamilyDatabasePath(harness.FamiliesRoot, id)))
        {
            var message = new ChatMessage(ChatRole.User, new string('界', 1_100_000));
            store.AppendTurn(id, new AgentTranscriptTurn(AgentRunId.Create(),
                [message, new ChatMessage(ChatRole.Assistant, "answer")], truncated: false), []);
        }
        using var response = await harness.Client.GetAsync($"/v1/agent/sessions/{sessionId}/history?limit=1", token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("history_turn_too_large",
            (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
    }

    private sealed class ReviewedPlugin : IFrontendPluginManagement
    {
        private static readonly string Fingerprint = new('B', 64);
        public bool Approved { get; private set; }
        public bool Enabled { get; private set; } = true;
        public Task<FrontendPluginStatus[]> GetStatusAsync(string? workspaceRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Array.Empty<FrontendPluginStatus>());
        }
        public void SetEnabled(bool enabled, string? workspaceRoot) => Enabled = enabled;
        public Task<FrontendPluginDeclaration?> ReviewAsync(string id, string? workspaceRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<FrontendPluginDeclaration?>(id == "test"
                ? new(id, "Test", Approved ? "Approved" : "PendingApproval", Fingerprint,
                    Approved ? Fingerprint : null, [], Approved ? [] : null)
                : null);
        }
        public Task ApproveAsync(string id, string fingerprint, string? workspaceRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fingerprint != Fingerprint) throw new FrontendFailureException("plugin_declaration_changed", "Stale review.");
            Approved = true;
            return Task.CompletedTask;
        }

        public Task RevokeAsync(string id, string? workspaceRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Approved = false;
            return Task.CompletedTask;
        }
    }

    [Fact(Timeout = 45_000)]
    public async Task ScopedInputRecoversAcrossReconnectAndOnlyTheAddressedSessionCanAnswer()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var harness = await StartHostAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var caller = new AgentToolContext(new AgentSessionId(Guid.ParseExact(sessionId, "N")),
            AgentRunId.Create(), AgentToolCallId.Create(), static (_, _) => ValueTask.CompletedTask)
        {
            MaxToolResultBytes = 8192
        };
        string requestId;
        Task<AgentRequestOutcome> pending;
        await using (var first = await harness.OpenEventsAsync(sessionId, deadline.Token, announceInputs: true))
        {
            var initial = await first.CollectUntilAsync(IsPending, deadline.Token);
            Assert.Empty(initial[^1].GetProperty("requests").EnumerateArray());
            pending = harness.InputRequests.RequestAsync(caller, "What name?", schema.RootElement,
                TimeSpan.FromSeconds(20), deadline.Token);
            var frames = await first.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "input.request",
                deadline.Token);
            requestId = frames[^1].GetProperty("requestId").GetString() ?? throw new InvalidOperationException("Missing request id.");
            Assert.Equal("request", frames[^1].GetProperty("kind").GetString());
        }

        await using var resumed = await harness.OpenEventsAsync(sessionId, deadline.Token, announceInputs: true,
            resumeRunId: Guid.NewGuid().ToString("N"));
        var sawMissing = false;
        var sawSnapshot = false;
        var replay = await resumed.CollectUntilAsync(frame =>
        {
            sawMissing |= frame.GetProperty("type").GetString() == "run.missing";
            sawSnapshot |= IsPending(frame);
            return sawMissing && sawSnapshot;
        }, deadline.Token);
        var snapshot = Assert.Single(replay, IsPending);
        var restored = Assert.Single(snapshot.GetProperty("requests").EnumerateArray());
        Assert.Equal(requestId, restored.GetProperty("requestId").GetString());

        var endpoint = $"/v1/agent/sessions/{sessionId}/inputs/{requestId}";
        var answer = new { action = "accept", value = """{"name":"Ada"}""" };
        using var wrongSession = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{Guid.NewGuid():N}/inputs/{requestId}", answer, deadline.Token);
        Assert.Equal(HttpStatusCode.Forbidden, wrongSession.StatusCode);
        using var legacy = await harness.Client.PostAsJsonAsync($"/v1/agent/inputs/{requestId}", answer, deadline.Token);
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        using var invalid = await harness.Client.PostAsJsonAsync(endpoint,
            new { action = "accept", value = """{"name":1}""" }, deadline.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var otherClient = harness.CreateClient();
        using var accepted = await otherClient.PostAsJsonAsync(endpoint, answer, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var resolved = await resumed.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "input.resolved",
            deadline.Token);
        Assert.Equal(requestId, resolved[^1].GetProperty("requestId").GetString());
        var result = await pending.WaitAsync(deadline.Token);
        Assert.Equal("accept", result.Outcome);
        Assert.Equal("Ada", result.Value?.GetProperty("name").GetString());
        using var retry = await harness.Client.PostAsJsonAsync(endpoint, answer, deadline.Token);
        Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);

        static bool IsPending(JsonElement frame) => frame.GetProperty("type").GetString() == "input.pending";
    }

    [Fact(Timeout = 45_000)]
    public async Task ConversationSocketSnapshotPagesAndChangesShareOneWatermark()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var harness = await StartHostAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {harness.Token}");
        await socket.ConnectAsync(new Uri($"{harness.Url.Replace("http://", "ws://")}/v1/agent/sessions/{sessionId.ToUpperInvariant()}/view/events"), deadline.Token);
        await using var reader = new FrontendEventsConnection(socket);
        var snapshot = await reader.ReceiveFrameAsync(deadline.Token);
        Assert.Equal("view.snapshot", snapshot.GetProperty("type").GetString());
        var initial = snapshot.GetProperty("page");
        Assert.Equal(sessionId, initial.GetProperty("sessionId").GetString());
        Assert.Equal(0, initial.GetProperty("total").GetInt32());
        var revision = initial.GetProperty("revision").GetString();
        var epoch = initial.GetProperty("epoch").GetString();
        var runId = await harness.SubmitTurnAsync(sessionId, "conversation question", deadline.Token);
        var changes = await reader.CollectUntilAsync(frame => !frame.TryGetProperty("activeRunId", out _), deadline.Token);
        foreach (var frame in changes)
        {
            Assert.Equal("view.change", frame.GetProperty("type").GetString());
            var change = frame.GetProperty("change");
            Assert.Equal(revision, change.GetProperty("baseRevision").GetString());
            Assert.Equal(epoch, change.GetProperty("epoch").GetString());
            revision = change.GetProperty("revision").GetString();
        }
        await harness.WaitForTurnCommittedAsync(sessionId, deadline.Token, runId);
        var page = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/view/entries?offset=2&limit=1&epoch={epoch}", deadline.Token);
        Assert.Equal(revision, page.GetProperty("revision").GetString());
        var entry = Assert.Single(page.GetProperty("entries").EnumerateArray());
        Assert.Equal(2, entry.GetProperty("ordinal").GetInt32());
        var id = Uri.EscapeDataString(entry.GetProperty("id").GetString() ?? throw new InvalidOperationException("Missing block id"));
        var content = await harness.Client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}/view/blocks/{id}?epoch={epoch}&revision={entry.GetProperty("contentRevision").GetString()}", deadline.Token);
        Assert.Equal(Answer, content.GetProperty("text").GetString());
        Assert.Equal(1, content.GetProperty("presentation").GetProperty("version").GetInt32());
        Assert.Equal("assistant", content.GetProperty("presentation").GetProperty("kind").GetString());
        using var stale = await harness.Client.GetAsync($"/v1/agent/sessions/{sessionId}/view/entries?epoch=stale", deadline.Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact(Timeout = 45_000)]
    public async Task ClosingConversationSocketAcknowledgesCloseWithoutCancellingTheRun()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var harness = await StartHostWithHangingProviderAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        var runId = await harness.SubmitTurnAsync(sessionId, "keep running", deadline.Token);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {harness.Token}");
        await socket.ConnectAsync(new Uri($"{harness.Url.Replace("http://", "ws://")}/v1/agent/sessions/{sessionId}/view/events"), deadline.Token);
        var reader = new FrontendEventsConnection(socket);
        var snapshot = await reader.ReceiveFrameAsync(deadline.Token);
        Assert.Equal(runId, snapshot.GetProperty("activeRunId").GetString());
        using var close = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        close.CancelAfter(TimeSpan.FromSeconds(5));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "view closed", close.Token);
        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.True(harness.SessionService.TryGetRun(runId, out var stream));
        Assert.NotNull(stream);
        Assert.False(stream.Completion.IsCompleted, "Closing a view must leave the Agent run owned by the executable.");
        harness.ReleaseProvider();
        await harness.WaitForTurnCommittedAsync(sessionId, deadline.Token, runId);
    }

    private const string DualProviderConfigTemplate = """
        {
          "Maieutics": {
            "DefaultProfile": "openai-profile",
            "Sources": {
              "openai": {
                "Provider": "OpenAI",
                "ApiKey": "test-key",
                "ApiFlavor": "ChatCompletions",
                "Endpoint": "{{openaiEndpoint}}"
              },
              "anthropic": {
                "Provider": "Anthropic",
                "ApiKey": "anthropic-key",
                "Endpoint": "{{anthropicEndpoint}}"
              }
            },
            "Profiles": {
              "openai-profile": { "Source": "openai", "Model": "test-model" },
              "claude-profile": { "Source": "anthropic", "Model": "claude-test" }
            }
          }
        }
        """;

    private const string AnthropicConfigTemplate = """
        {
          "Maieutics": {
            "DefaultProfile": "claude",
            "Sources": {
              "anthropic": {
                "Provider": "Anthropic",
                "ApiKey": "anthropic-key",
                "Endpoint": "{{endpoint}}"
              }
            },
            "Profiles": {
              "claude": { "Source": "anthropic", "Model": "claude-test" }
            }
          }
        }
        """;

    private const string ConfigurationTemplate = """
        {
          "Maieutics": {
            "Model": { "Provider": "OpenAI", "Name": "{{model}}" },
            "Providers": {
              "OpenAI": {
                "ApiFlavor": "ChatCompletions",
                "ApiKey": "test-key",
                "Endpoint": "{{endpoint}}"
              }
            }
          }
        }
        """;

    [Fact(Timeout = 60_000)]
    public async Task DiscoveryFileIsPublishedAndRetired()
    {
        var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        try
        {
            var discovery = harness.Discovery;
            Assert.Equal(1, discovery.GetProperty("version").GetInt32());
            Assert.StartsWith("http://127.0.0.1:", discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("the assertion subject is null"));
            Assert.Equal(64, (discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("the assertion subject is null")).Length);
            Assert.True(discovery.GetProperty("pid").GetInt32() > 0);
        }
        finally
        {
            await harness.DisposeAsync();
        }

        // The discovery file must disappear with the process so a stale instance is never
        // rediscovered by a frontend.
        Assert.False(File.Exists(harness.DiscoveryPath));
    }

    [Fact(Timeout = 60_000)]
    public async Task DiscoveryFileIsOwnerOnly()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);

        // The discovery file carries the bearer token; on Unix it must be readable and
        // writable by the owner only (Windows relies on the user-scoped temp ACLs).
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(harness.DiscoveryPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task FrontendEndpointsRejectMissingOrWrongBearerTokens()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        // One anonymous client per test is deliberate; it is disposed with the test, so
        // the socket-exhaustion concern behind the short-lived-client guidance does not apply.
        // ReSharper disable once ShortLivedHttpClient
        using var anonymous = new HttpClient();
        anonymous.BaseAddress = new Uri(harness.Url);
        using var forged = harness.CreateClient(token: "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/v1/agent/session", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await forged.GetAsync("/v1/agent/session", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/v1/status", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task CapabilitiesAndSessionDescribeTheActiveSession()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", TestContext.Current.CancellationToken);
        Assert.Equal(1, capabilities.GetProperty("protocolVersion").GetInt32());
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", TestContext.Current.CancellationToken);
        Assert.Equal(session.GetProperty("id").GetString(), capabilities.GetProperty("session").GetProperty("id").GetString());
        Assert.Equal(32, (capabilities.GetProperty("session").GetProperty("id").GetString() ?? throw new InvalidOperationException("the assertion subject is null")).Length);
        Assert.Contains("document", capabilities.GetProperty("inputMedia").GetProperty("media")
            .EnumerateArray().Select(static value => value.GetString()));
        Assert.Equal(0, session.GetProperty("turns").GetInt64());
        // The composition root wires the SQLite family store whenever ApplicationPaths
        // resolve, so the active session always reports persistence enabled.
        Assert.True(session.GetProperty("persistenceEnabled").GetBoolean());
        Assert.Equal(0, session.GetProperty("context").GetProperty("usedTokens").GetInt64());
        Assert.Equal(1, capabilities.GetProperty("context").GetProperty("version").GetInt32());
        Assert.Equal(1, capabilities.GetProperty("memory").GetProperty("version").GetInt32());
    }

    [Fact(Timeout = 60_000)]
    public async Task MemoryInspectorRoutesCreateListAndDeleteNotes()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();
        var session = await client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/session", TestContext.Current.CancellationToken);
        var sessionId = session.GetProperty("id").GetString()
                        ?? throw new InvalidOperationException("The session id is missing.");
        var route = $"/v1/agent/sessions/{sessionId}/memory";

        var empty = await client.GetFromJsonAsync<JsonElement>(route, TestContext.Current.CancellationToken);
        Assert.Equal(0, empty.GetProperty("notes").GetArrayLength());

        using var response = await client.PostAsJsonAsync(
            route,
            new { scope = "project", text = "Remember the build command." },
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var written = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        var note = written.GetProperty("note");
        var noteId = note.GetProperty("id").GetString()
                     ?? throw new InvalidOperationException("The note id is missing.");
        Assert.Equal("project", note.GetProperty("scope").GetString());

        var listed = await client.GetFromJsonAsync<JsonElement>(route, TestContext.Current.CancellationToken);
        Assert.Equal(1, listed.GetProperty("notes").GetArrayLength());

        using var deleted = await client.DeleteAsync(
            $"{route}/{noteId}?scope=project",
            TestContext.Current.CancellationToken);
        deleted.EnsureSuccessStatusCode();
        var deletedBody = await deleted.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        Assert.True(deletedBody.GetProperty("deleted").GetBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task EphemeralHostKeepsProfilesCommandsAndSkillInjectionAvailable()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        await using var area = TempArea.Create("ephemeral-host");
        var skillsRoot = Path.Combine(area.Path, "skills");
        var skillDirectory = Path.Combine(skillsRoot, "ephemeral-probe");
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(skillDirectory, "SKILL.md"),
            "---\nname: ephemeral-probe\ndescription: Ephemeral host probe\n---\nSkill body.\n",
            token);
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(
            token,
            provider,
            hanging: false,
            extraArguments: ["--ephemeral"],
            transformConfiguration: body =>
            {
                var configuration = JsonNode.Parse(body)
                    ?? throw new InvalidOperationException("The test configuration is missing.");
                var maieutics = configuration["Maieutics"]
                    ?? throw new InvalidOperationException("The Maieutics section is missing.");
                maieutics["Skills"] = new JsonObject
                {
                    ["WorkspaceRoot"] = skillsRoot,
                    // Pin the user source inside the test area so the developer's own skills
                    // never change the composed prompt.
                    ["UserRoot"] = Path.Combine(area.Path, "user-skills")
                };
                return configuration.ToJsonString();
            });
        using var client = harness.CreateClient();

        // The ephemeral process must keep the profile and prompt wiring even though it has
        // no transcript store: DescribeSession feeds both capabilities and session.
        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", token);
        Assert.Equal(1, capabilities.GetProperty("protocolVersion").GetInt32());
        Assert.False(capabilities.GetProperty("session").GetProperty("persistenceEnabled").GetBoolean());
        Assert.Equal(1, capabilities.GetProperty("sessionProfile").GetProperty("version").GetInt32());
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", token);
        Assert.False(session.GetProperty("persistenceEnabled").GetBoolean());
        var sessionId = Assert.IsType<string>(session.GetProperty("id").GetString());

        // The session-addressed command path resolves the profile wrapper, which used to
        // throw before the ephemeral manager carried the runtime configuration.
        foreach (var text in new[] { "%session current", "%session list", "%model list" })
        {
            using var response = await client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns", new { text }, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("markdown").GetString()));
        }

        // A real turn must carry the composed skill catalogue, not silently drop it.
        await harness.SubmitTurnAsync(sessionId, "which skills are available?", token);
        await provider.Completion.WaitAsync(token);
        var prompt = provider.RequestBody.GetRawText();
        Assert.Contains("## Skills", prompt);
        Assert.Contains("ephemeral-probe: Ephemeral host probe (skill://ephemeral-probe)", prompt);
        Assert.Contains("skill://maieutics-rendering", prompt);
        Assert.DoesNotContain("VitePress-based Markdown", prompt);
        var catalog = await client.GetFromJsonAsync<JsonElement>("/v1/skills", token);
        var guides = catalog.GetProperty("skills").EnumerateArray()
            .Where(entry => entry.GetProperty("source").GetString() == "BuiltIn");
        Assert.Contains(guides, entry => entry.GetProperty("name").GetString() == "maieutics-repl");
    }

    [Fact(Timeout = 60_000)]
    public async Task TurnStreamsEventsAndCommitsTheTranscript()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        var hello = await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        Assert.Equal("hello", hello.GetProperty("type").GetString());
        Assert.Equal(sessionId, hello.GetProperty("session").GetProperty("id").GetString());

        var runId = await harness.SubmitTurnAsync(sessionId, "hello", TestContext.Current.CancellationToken);
        var frames = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var types = frames.Select(frame => frame.GetProperty("type").GetString()).ToArray();
        Assert.Equal(["run.started", "run.status"], types.Take(2));
        Assert.Equal(["message.completed", "run.completed", "run.status"], types.TakeLast(3));
        Assert.Contains("text.delta", types);
        Assert.False(frames[^2].GetProperty("truncated").GetBoolean());
        var statuses = frames
            .Where(frame => frame.GetProperty("type").GetString() == "run.status")
            .Select(frame => frame.GetProperty("state").GetString());
        Assert.Equal(["busy", "idle"], statuses);
        var deltas = frames
            .Where(frame => frame.GetProperty("type").GetString() == "text.delta")
            .Select(frame => frame.GetProperty("text").GetString());
        Assert.Equal(Answer, string.Concat(deltas));
        Assert.True(frames.Select(frame => frame.TryGetProperty("sequence", out var sequence) ? sequence.GetInt64() : 0)
            .Where(sequence => sequence > 0).SequenceEqual(frames.Select(frame => frame.TryGetProperty("sequence", out var sequence) ? sequence.GetInt64() : 0)
                .Where(sequence => sequence > 0).OrderBy(static item => item)));
        Assert.All(frames.Select(frame => frame.TryGetProperty("runId", out var run) ? run.GetString() : null)
            .Where(value => value is not null), value => Assert.True(value == runId));

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal(1, transcript.GetProperty("turns").GetArrayLength());
        var turn = transcript.GetProperty("turns")[0];
        Assert.Equal(runId, turn.GetProperty("runId").GetString());
        Assert.Equal(["user", "runtime", "assistant"], turn.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("role").GetString()));
        var notice = Assert.Single(frames, frame => frame.GetProperty("type").GetString() == "runtime.notification");
        var noticeText = notice.GetProperty("text").GetString();
        Assert.StartsWith("[Runtime notification: sandbox]", noticeText);
        Assert.Equal(noticeText, turn.GetProperty("messages")[1].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(Answer, AssistantAnswer(transcript, 0));
    }

    private static string? AssistantAnswer(JsonElement transcript, int turnIndex) =>
        transcript.GetProperty("turns")[turnIndex].GetProperty("messages").EnumerateArray()
            .Last(message => message.GetProperty("role").GetString() == "assistant")
            .GetProperty("parts")[0].GetProperty("text").GetString();

    [Fact(Timeout = 60_000)]
    public async Task EventsReplayRetainedFramesAfterReconnect()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        string runId;
        var liveTypes = new List<string>();
        await using (var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken))
        {
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            runId = await harness.SubmitTurnAsync(sessionId, "hello", TestContext.Current.CancellationToken);
            liveTypes.AddRange((await events.CollectUntilAsync(
                    frame => frame.GetProperty("type").GetString() == "run.completed",
                    TestContext.Current.CancellationToken))
                .Select(frame => frame.GetProperty("type").GetString()!));
        }

        Assert.Contains("runtime.notification", liveTypes);
        Assert.Contains("text.delta", liveTypes);

        // A reconnecting frontend that observed sequence 1 resumes after it and receives the
        // retained remainder exactly once and in order (the trailing run.status idle frame
        // follows run.completed but the collector stops at the terminal frame).
        await using var replay = await harness.OpenEventsAsync(
            sessionId,
            TestContext.Current.CancellationToken,
            sinceSequence: 1);
        await replay.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        var replayed = await replay.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.completed",
            TestContext.Current.CancellationToken);
        Assert.Equal(["text.delta", "message.completed", "run.completed"], replayed.Select(frame => frame.GetProperty("type").GetString()));
        Assert.All(replayed.Select(frame => frame.TryGetProperty("runId", out var run) ? run.GetString() : null)
            .Where(value => value is not null), value => Assert.True(value == runId));
    }

    [Fact(Timeout = 60_000)]
    public async Task ReconnectingAfterANewerRunRetiresTheOldCursorBeforeReplayingTheReplacement()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var cancellation = deadline.Token;
        await using var harness = await FrontendHarness.StartAsync(
            cancellation,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
                answer: Answer, requestCount: 2),
            hanging: false);
        var sessionId = await harness.GetSessionIdAsync(cancellation);
        var first = await harness.SubmitTurnAsync(sessionId, "first", cancellation);
        await harness.WaitForTurnCommittedAsync(sessionId, cancellation, first);
        var replacement = await harness.SubmitTurnAsync(sessionId, "replacement", cancellation);
        Assert.True(harness.SessionService.TryGetRun(replacement, out var replacementStream));
        Assert.NotNull(replacementStream);
        await replacementStream.Settled.WaitAsync(cancellation);

        await using var replay = await harness.OpenEventsAsync(
            sessionId, cancellation, sinceSequence: 1, resumeRunId: first);
        var frames = await replay.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.completed", cancellation);
        Assert.Collection(frames,
            hello => Assert.Equal("hello", hello.GetProperty("type").GetString()),
            missing =>
            {
                Assert.Equal("run.missing", missing.GetProperty("type").GetString());
                Assert.Equal(first, missing.GetProperty("runId").GetString());
            },
            started =>
            {
                Assert.Equal("run.started", started.GetProperty("type").GetString());
                Assert.Equal(replacement, started.GetProperty("runId").GetString());
                Assert.False(started.GetProperty("runActive").GetBoolean());
            },
            busy => Assert.Equal("busy", busy.GetProperty("state").GetString()),
            delta =>
            {
                Assert.Equal("text.delta", delta.GetProperty("type").GetString());
                Assert.Equal(1, delta.GetProperty("sequence").GetInt64());
            },
            message => Assert.Equal("message.completed", message.GetProperty("type").GetString()),
            terminal => Assert.Equal(replacement, terminal.GetProperty("runId").GetString()));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunScopedEventsDeliverTerminalFramesBeforeNormalClose(bool missingRun)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        var runId = Guid.NewGuid().ToString("N");
        if (!missingRun)
        {
            runId = await harness.SubmitTurnAsync(sessionId, "hello", deadline.Token);
            await harness.WaitForTurnCommittedAsync(sessionId, deadline.Token, runId);
        }

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {harness.Token}");
        await socket.ConnectAsync(new Uri(
            $"{harness.Url.Replace("http://", "ws://")}/v1/agent/sessions/{sessionId}/events?runId={runId}"), deadline.Token);
        var types = new List<string>();
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                Assert.Equal(WebSocketCloseStatus.NormalClosure, result.CloseStatus);
                Assert.NotEmpty(types);
                Assert.Equal("hello", types[0]);
                if (missingRun) Assert.Equal(["hello", "run.missing"], types);
                else Assert.Equal(["run.completed", "run.status"], types.TakeLast(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "replay received", deadline.Token);
                break;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            using var frame = JsonDocument.Parse(message.ToArray());
            types.Add(frame.RootElement.GetProperty("type").GetString()
                ?? throw new InvalidOperationException("The replay frame has no type."));
            message.SetLength(0);
        }
    }

    [Theory(Timeout = 45_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClientCloseCompletesWithoutANewRunOrQueueMutation(bool activeRun, bool runScoped)
    {
        if (runScoped) Assert.True(activeRun, "A run-scoped socket requires an active run.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var harness = activeRun
            ? await StartHostWithHangingProviderAsync(deadline.Token)
            : await StartHostAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        var runId = activeRun ? await harness.SubmitTurnAsync(sessionId, "park until released", deadline.Token) : null;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {harness.Token}");
        var query = runScoped ? $"?runId={runId}" : string.Empty;
        await socket.ConnectAsync(new Uri(
            $"{harness.Url.Replace("http://", "ws://")}/v1/agent/sessions/{sessionId}/events{query}"), deadline.Token);
        var reader = new FrontendEventsConnection(socket);
        try
        {
            if (activeRun)
                await reader.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "run.status" &&
                    frame.GetProperty("state").GetString() == "busy", deadline.Token);
            else
                Assert.Equal("hello", (await reader.ReceiveFrameAsync(deadline.Token)).GetProperty("type").GetString());

            // The handshake itself is the completion signal. No turn, queue mutation,
            // host shutdown, or provider release is allowed to wake the server first.
            using var close = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            close.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "client done", close.Token);
            Assert.Equal(WebSocketState.Closed, socket.State);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
            if (runId is not null)
            {
                Assert.True(harness.SessionService.TryGetRun(runId, out var stream));
                Assert.NotNull(stream);
                Assert.False(stream.Completion.IsCompleted, "closing one subscriber must not cancel the session's run");
            }
        }
        finally
        {
            harness.ReleaseProvider();
        }
        if (runId is not null) await harness.WaitForTurnCommittedAsync(sessionId, deadline.Token, runId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentTurnsAreRejectedAsBusy()
    {
        await using var harness = await StartHostWithHangingProviderAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var first = await harness.SubmitTurnAsync(sessionId, "first", TestContext.Current.CancellationToken);
        var second = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "second" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var error = await second.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("agent_busy", error.GetProperty("code").GetString());

        // "busy" has two causes with different remedies: the first run holding the
        // session's single-run gate (what this test is about), or the previous run still
        // detaching its presentation scope. The code alone cannot tell them apart, so pin
        // the intended one — the first run must still be in flight against the hanging
        // provider. Without this, a race satisfies the assertion for the wrong reason and
        // the real failure lands later as an opaque wait timeout.
        Assert.True(harness.SessionService.TryGetRun(first, out var firstStream));
        if (firstStream is null)
            throw new InvalidOperationException(
                $"Run {first} is not retained; the busy rejection cannot be attributed to an in-flight run.");
        Assert.False(firstStream.Completion.IsCompleted, "the first turn must still be running when the second submission is rejected as busy");

        harness.ReleaseProvider();
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken, runId: first);
    }

    [Fact(Timeout = 60_000)]
    public async Task CancelTerminatesTheRunAndFramesCarryTheOutcome()
    {
        await using var harness = await StartHostWithHangingProviderAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        var runId = await harness.SubmitTurnAsync(sessionId, "first", TestContext.Current.CancellationToken);

        var cancel = await harness.Client.PostAsync(
            $"/v1/agent/runs/{runId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        harness.ReleaseProvider();

        var frames = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);
        var failure = frames.Single(frame => frame.GetProperty("type").GetString() == "run.failed");
        Assert.Equal("run_cancelled", failure.GetProperty("code").GetString());
        Assert.Equal(runId, failure.GetProperty("runId").GetString());
        Assert.Equal(["run.failed", "run.status"], frames.Select(frame => frame.GetProperty("type").GetString()).TakeLast(2));

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        var turn = Assert.Single(transcript.GetProperty("turns").EnumerateArray());
        Assert.Equal(runId, turn.GetProperty("runId").GetString());
        Assert.True(turn.GetProperty("truncated").GetBoolean());
        Assert.Equal("first", turn.GetProperty("messages")[0].GetProperty("parts")[0].GetProperty("text").GetString());

        var missing = await harness.Client.PostAsync(
            $"/v1/agent/runs/{Guid.NewGuid():N}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionLifecycleArchivesPinsDeletesAndRejectsForks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var runId = await harness.SubmitTurnAsync(sessionId, "root turn", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        foreach (var route in new[] { "archive", "pin" })
        {
            using var missing = await harness.Client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{sessionId}/{route}", new { }, token);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("invalid_request",
                (await missing.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        using (var archive = await harness.Client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{sessionId}/archive", new { archived = true }, token))
        {
            Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
            var updated = await archive.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(updated.GetProperty("archived").GetBoolean());
            Assert.False(updated.TryGetProperty("pinned", out var pinnedFlag) && pinnedFlag.GetBoolean());
        }

        using (var pin = await harness.Client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{sessionId}/pin", new { pinned = true }, token))
        {
            Assert.Equal(HttpStatusCode.OK, pin.StatusCode);
            var updated = await pin.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(updated.GetProperty("pinned").GetBoolean());
            Assert.True(updated.GetProperty("archived").GetBoolean());
        }

        // Archive hides a session from the default conversation list; the archive view opts back in.
        var activeCatalog = await harness.Client.GetFromJsonAsync<JsonElement>("/v1/agent/sessions", token);
        Assert.Empty(activeCatalog.EnumerateArray());
        var catalog = await harness.Client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/sessions?includeArchived=1", token);
        var listed = Assert.Single(catalog.EnumerateArray());
        Assert.Equal(sessionId, listed.GetProperty("id").GetString());
        Assert.True(listed.GetProperty("archived").GetBoolean());
        Assert.True(listed.GetProperty("pinned").GetBoolean());

        string childId;
        using (var fork = await harness.Client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{sessionId}/fork", new { seq = 1 }, token))
        {
            Assert.Equal(HttpStatusCode.OK, fork.StatusCode);
            childId = (await fork.Content.ReadFromJsonAsync<JsonElement>(token))
                .GetProperty("id").GetString() ?? throw new InvalidOperationException("The fork returned no id.");
        }

        using (var refused = await harness.Client.DeleteAsync($"/v1/agent/sessions/{sessionId}", token))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("session_has_children",
                (await refused.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        using (var deleteChild = await harness.Client.DeleteAsync($"/v1/agent/sessions/{childId}", token))
        {
            Assert.Equal(HttpStatusCode.OK, deleteChild.StatusCode);
            var answer = await deleteChild.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(childId, answer.GetProperty("deletedId").GetString());
            // The fork was the foreground, so deleting it answers a fresh replacement.
            Assert.Equal(JsonValueKind.Object, answer.GetProperty("session").ValueKind);
        }

        using (var missing = await harness.Client.DeleteAsync($"/v1/agent/sessions/{Guid.NewGuid():N}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("not_found",
                (await missing.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        using (var deleteRoot = await harness.Client.DeleteAsync($"/v1/agent/sessions/{sessionId}", token))
            Assert.Equal(HttpStatusCode.OK, deleteRoot.StatusCode);
        using (var gone = await harness.Client.GetAsync($"/v1/agent/sessions/{sessionId}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            Assert.Equal("not_found",
                (await gone.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        using (var resumed = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/resume", content: null, token))
            Assert.Equal(HttpStatusCode.NotFound, resumed.StatusCode);

        var foreground = await harness.GetSessionIdAsync(token);
        using var deleteForeground = await harness.Client.DeleteAsync($"/v1/agent/sessions/{foreground}", token);
        Assert.Equal(HttpStatusCode.OK, deleteForeground.StatusCode);
        var replacement = await deleteForeground.Content.ReadFromJsonAsync<JsonElement>(token);
        var next = replacement.GetProperty("session").GetProperty("id").GetString();
        Assert.NotNull(next);
        Assert.NotEqual(foreground, next);
        Assert.Equal(next, await harness.GetSessionIdAsync(token));
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionDeletionIsRefusedWhileTheSessionRuns()
    {
        await using var harness = await StartHostWithHangingProviderAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        var runId = await harness.SubmitTurnAsync(sessionId, "busy turn", TestContext.Current.CancellationToken);

        using (var refused = await harness.Client.DeleteAsync(
                   $"/v1/agent/sessions/{sessionId}", TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("session_busy",
                (await refused.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                .GetProperty("code").GetString());
        }

        using (var cancel = await harness.Client.PostAsync(
                   $"/v1/agent/runs/{runId}/cancel", content: null, TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        harness.ReleaseProvider();
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken, runId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ForkPointsExposeInlineSiblingBranchNavigation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var runId = await harness.SubmitTurnAsync(sessionId, "branch root", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        string childId;
        using (var fork = await harness.Client.PostAsJsonAsync(
                   $"/v1/agent/sessions/{sessionId}/fork", new { seq = 1 }, token))
        {
            Assert.Equal(HttpStatusCode.OK, fork.StatusCode);
            childId = (await fork.Content.ReadFromJsonAsync<JsonElement>(token))
                .GetProperty("id").GetString() ?? throw new InvalidOperationException("The fork returned no id.");
        }

        static JsonElement NavigationOf(JsonElement page)
        {
            var entry = Assert.Single(page.GetProperty("entries").EnumerateArray(),
                candidate => candidate.TryGetProperty("branch", out var branch) &&
                             branch.ValueKind == JsonValueKind.Object &&
                             branch.TryGetProperty("navigation", out var navigation) &&
                             navigation.ValueKind == JsonValueKind.Object);
            return entry.GetProperty("branch").GetProperty("navigation");
        }

        var rootNavigation = NavigationOf(await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/view/entries", token));
        Assert.Equal(1, rootNavigation.GetProperty("position").GetInt32());
        Assert.Equal(2, rootNavigation.GetProperty("total").GetInt32());
        var rootOptions = rootNavigation.GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(sessionId, rootOptions[0].GetProperty("sessionId").GetString());
        Assert.True(rootOptions[0].GetProperty("current").GetBoolean());
        Assert.Equal(childId, rootOptions[1].GetProperty("sessionId").GetString());
        Assert.False(rootOptions[1].GetProperty("current").GetBoolean());

        var childNavigation = NavigationOf(await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{childId}/view/entries", token));
        Assert.Equal(2, childNavigation.GetProperty("position").GetInt32());
        Assert.Equal(2, childNavigation.GetProperty("total").GetInt32());
        var childOptions = childNavigation.GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(sessionId, childOptions[0].GetProperty("sessionId").GetString());
        Assert.False(childOptions[0].GetProperty("current").GetBoolean());
        Assert.True(childOptions[1].GetProperty("current").GetBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task ContinueAppendsAfterTheInterruptedTurnAndRejectsOtherTurns()
    {
        await using var harness = await StartHostWithHangingProviderAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        var runId = await harness.SubmitTurnAsync(sessionId, "interrupted turn", TestContext.Current.CancellationToken);

        using (var cancel = await harness.Client.PostAsync(
                   $"/v1/agent/runs/{runId}/cancel", content: null, TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        harness.ReleaseProvider();
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken, runId);

        var interrupted = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(interrupted.GetProperty("turns").EnumerateArray())
            .GetProperty("truncated").GetBoolean());

        string continuedRunId;
        using (var response = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{runId}/continue",
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            continuedRunId = (await response.Content.ReadFromJsonAsync<JsonElement>(
                    TestContext.Current.CancellationToken))
                .GetProperty("runId").GetString() ?? throw new InvalidOperationException("No continuation run id.");
        }

        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken, continuedRunId);
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        var turns = transcript.GetProperty("turns").EnumerateArray().ToArray();
        Assert.Equal(2, turns.Length);
        Assert.Equal(runId, turns[0].GetProperty("runId").GetString());
        Assert.True(turns[0].GetProperty("truncated").GetBoolean(), "continuing must not rewrite the interrupted turn");
        Assert.Equal(continuedRunId, turns[1].GetProperty("runId").GetString());
        Assert.False(turns[1].GetProperty("truncated").GetBoolean());
        Assert.Equal("Continue from where you stopped.",
            turns[1].GetProperty("messages")[0].GetProperty("parts")[0].GetProperty("text").GetString());

        using (var older = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{runId}/continue",
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, older.StatusCode);
            Assert.Equal("turn_not_latest",
                (await older.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                .GetProperty("code").GetString());
        }

        using (var completed = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{continuedRunId}/continue",
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, completed.StatusCode);
            Assert.Equal("turn_not_truncated",
                (await completed.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                .GetProperty("code").GetString());
        }

        using (var unknown = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{Guid.NewGuid():N}/continue",
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("not_found",
                (await unknown.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                .GetProperty("code").GetString());
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ManagementExposesThePromptOrchestrationReport()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = await StartHostAsync(token);
        var sessionId = await harness.GetSessionIdAsync(token);
        var runId = await harness.SubmitTurnAsync(sessionId, "hello", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var management = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/management", token);

        var prompts = management.GetProperty("prompts");
        Assert.True(prompts.GetProperty("contributors").GetArrayLength() > 0);
        var latest = prompts.GetProperty("latestReport");
        Assert.Equal("root", latest.GetProperty("runKind").GetString());
        Assert.True(latest.GetProperty("totalCharacters").GetInt32() > 0);
        Assert.Contains(latest.GetProperty("entries").EnumerateArray(),
            static entry => entry.GetProperty("status").GetString() == "Included");
    }

    [Fact(Timeout = 60_000)]
    public async Task ManagementMountsAndUnmountsProjectsFromTheAddressedSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);
        var initialManagement = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/management", token);
        var workspaceRoot = initialManagement.GetProperty("workspaceRoot").GetString()
                            ?? throw new InvalidOperationException("Missing workspaceRoot.");
        var projectRoot = Path.Combine(Path.GetTempPath(), $"maieutics-mounted-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectRoot);
        try
        {
            using var mount = await harness.Client.PostAsJsonAsync(
                "/v1/workspaces/projects/mount",
                new { workspaceRoot, path = projectRoot, alias = "mounted" },
                token);
            Assert.Equal(HttpStatusCode.OK, mount.StatusCode);
            var mounted = await mount.Content.ReadFromJsonAsync<JsonElement>(token);
            var project = Assert.Single(mounted.GetProperty("projects").EnumerateArray());
            Assert.Equal("mounted", project.GetProperty("name").GetString());
            Assert.Equal(projectRoot, project.GetProperty("path").GetString());

            var refreshed = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/management", token);
            Assert.Single(refreshed.GetProperty("projects").EnumerateArray());

            using var unmount = await harness.Client.PostAsJsonAsync(
                "/v1/workspaces/projects/unmount",
                new { workspaceRoot, name = "mounted" },
                token);
            Assert.Equal(HttpStatusCode.OK, unmount.StatusCode);
            var removed = await unmount.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Empty(removed.GetProperty("projects").EnumerateArray());

            using var missing = await harness.Client.PostAsJsonAsync(
                "/v1/workspaces/projects/unmount",
                new { workspaceRoot, name = "absent" },
                token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            using var invalid = await harness.Client.PostAsJsonAsync(
                "/v1/workspaces/projects/mount",
                new { workspaceRoot, path = Path.Combine(projectRoot, "missing") },
                token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("invalid_request",
                (await invalid.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());

            using var unknownWorkspace = await harness.Client.PostAsJsonAsync(
                "/v1/workspaces/projects/mount",
                new { workspaceRoot = Path.Combine(Path.GetTempPath(), $"missing-ws-{Guid.NewGuid():N}"), path = projectRoot },
                token);
            Assert.Equal(HttpStatusCode.NotFound, unknownWorkspace.StatusCode);
        }
        finally
        {
            try
            {
                Directory.Delete(projectRoot, recursive: true);
            }
            catch (IOException)
            {
                // A scanner may still hold a handle; the temp directory is disposable.
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task PlanToolPinsSessionScopedChecklistProgress()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            answer: Answer,
            toolFlow: true,
            toolName: "update_plan",
            toolArgumentsJson: """
                {"explanation":"working through the task","plan":[{"step":"Inspect the workspace","status":"completed"},{"step":"Implement the change","status":"in_progress"},{"step":"Run the tests","status":"pending"}]}
                """,
            expectedToolResultText: "revision");
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);

        await using var events = await harness.OpenEventsAsync(sessionId, token);
        await events.ReceiveFrameAsync(token);
        var runId = await harness.SubmitTurnAsync(sessionId, "plan the work", token);
        await harness.WaitForTurnCommittedAsync(sessionId, token, runId);

        var updated = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "session.updated" &&
                     frame.GetProperty("session").TryGetProperty("plan", out _),
            token);
        var pushed = Assert.Single(updated, frame =>
            frame.GetProperty("type").GetString() == "session.updated" &&
            frame.GetProperty("session").TryGetProperty("plan", out _));
        var pushedPlan = pushed.GetProperty("session").GetProperty("plan");
        Assert.Equal("working through the task", pushedPlan.GetProperty("explanation").GetString());
        Assert.Equal(3, pushedPlan.GetProperty("steps").GetArrayLength());

        var session = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}", token);
        var plan = session.GetProperty("plan");
        Assert.Equal(1L, plan.GetProperty("revision").GetInt64());
        var steps = plan.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(["completed", "in_progress", "pending"],
            steps.Select(step => step.GetProperty("status").GetString()).ToArray());
        Assert.Equal("Implement the change", steps[1].GetProperty("step").GetString());

        using var created = await harness.Client.PostAsync("/v1/agent/sessions", content: null, token);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var fresh = await created.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(fresh.TryGetProperty("plan", out _), "a plan is session-scoped, not process-wide");
    }

    [Fact(Timeout = 60_000)]
    public async Task ContinueCannotAppendAfterAConcurrentlyAdmittedTurn()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var provider = new GatedModelProvider(answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(token);

        var interrupted = await harness.SubmitTurnAsync(sessionId, "first turn", token);
        await provider.WaitForParkedAsync(token);
        using (var cancel = await harness.Client.PostAsync(
                   $"/v1/agent/runs/{interrupted}/cancel", content: null, token))
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        provider.ReleaseNext();
        await harness.WaitForTurnCommittedAsync(sessionId, token, interrupted);

        // A second turn is admitted but has not committed. Continue must not wait out the run and
        // then append behind it: the guarded admission rejects immediately as busy.
        var second = await harness.SubmitTurnAsync(sessionId, "second turn", token);
        await provider.WaitForParkedAsync(token);
        using (var busy = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{interrupted}/continue",
                   content: null,
                   token))
        {
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            Assert.Equal("agent_busy",
                (await busy.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        var during = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", token);
        Assert.Single(during.GetProperty("turns").EnumerateArray());

        provider.ReleaseNext();
        await harness.WaitForTurnCommittedAsync(sessionId, token, second);
        using (var stale = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{sessionId}/turns/{interrupted}/continue",
                   content: null,
                   token))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("turn_not_latest",
                (await stale.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }

        var after = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", token);
        var turns = after.GetProperty("turns").EnumerateArray().ToArray();
        Assert.Equal(2, turns.Length);
        Assert.Equal(second, turns[^1].GetProperty("runId").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task PermissionManagementReportsProvenanceAndEditsPresetAndSessionOverrides()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            answer: Answer);
        // The profile resolves relative path patterns against its own directory; an absolute
        // path keeps the assertion platform-neutral (a leading slash is relative on Windows).
        var secret = Path.GetFullPath(
            Path.Combine(Path.GetTempPath(), $"maieutics-permission-secret-{Guid.NewGuid():N}"));
        await using var harness = await FrontendHarness.StartAsync(
            deadline.Token,
            provider,
            hanging: false,
            configureBuilder: builder =>
                builder.Configuration["Maieutics:Permissions:Net:Deny:0"] = "/blocked.example",
            workspacePermissions:
                "{\"default\":\"main\",\"sets\":{\"main\":[{\"read\":{\"deny\":[" +
                JsonSerializer.Serialize(secret) + "]}},{\"scopes\":[\"process\"],\"machLookup\":{\"deny\":[\"test.private\"]}}]}}");
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);

        var report = await GetAsync(harness, $"/v1/agent/sessions/{sessionId}/permissions", deadline.Token);
        Assert.Equal("workspace-write", report.GetProperty("preset").GetString());
        Assert.Equal("workspace-write", report.GetProperty("configuredPreset").GetString());
        Assert.False(report.GetProperty("presetOverridden").GetBoolean());
        Assert.False(report.GetProperty("hasSessionOverride").GetBoolean());
        var mach = Assert.Single(report.GetProperty("rules").EnumerateArray(),
            rule => rule.GetProperty("kind").GetString() == "machLookup");
        Assert.Equal("process", mach.GetProperty("scope").GetString());
        Assert.Contains(mach.GetProperty("deny").EnumerateArray(),
            item => item.GetProperty("pattern").GetString() == "test.private");
        Assert.Contains(Patterns(report, "read", "allow"),
            entry => entry.GetProperty("sources").EnumerateArray()
                .Any(source => source.GetString() == "preset"));
        Assert.Contains(Patterns(report, "net", "deny"),
            entry => entry.GetProperty("pattern").GetString() == "/blocked.example" &&
                     entry.GetProperty("sources").EnumerateArray()
                         .Any(source => source.GetString() == "maieutics.json"));
        Assert.Contains(Patterns(report, "read", "deny"),
            entry => entry.GetProperty("pattern").GetString() == secret &&
                     entry.GetProperty("sources").EnumerateArray()
                         .Any(source => source.GetString() == "permissions.json"));

        using var sessionUpdate = JsonDocument.Parse(
            """{"session":{"deny":[{"kind":"net","pattern":"session.example"}]}}""");
        var updated = await PutAsync(
            harness, $"/v1/agent/sessions/{sessionId}/permissions", sessionUpdate.RootElement, deadline.Token);
        Assert.True(updated.GetProperty("hasSessionOverride").GetBoolean());
        Assert.Contains(Patterns(updated, "net", "deny"),
            entry => entry.GetProperty("pattern").GetString() == "session.example" &&
                     entry.GetProperty("sources").EnumerateArray()
                         .Any(source => source.GetString() == "session"));

        using var presetUpdate = JsonDocument.Parse("""{"preset":"read-only"}""");
        var pinned = await PutAsync(
            harness, $"/v1/agent/sessions/{sessionId}/permissions", presetUpdate.RootElement, deadline.Token);
        Assert.Equal("read-only", pinned.GetProperty("preset").GetString());
        Assert.Equal("workspace-write", pinned.GetProperty("configuredPreset").GetString());
        Assert.True(pinned.GetProperty("presetOverridden").GetBoolean());

        using var reset = JsonDocument.Parse("""{"resetPreset":true}""");
        var restored = await PutAsync(
            harness, $"/v1/agent/sessions/{sessionId}/permissions", reset.RootElement, deadline.Token);
        Assert.Equal("workspace-write", restored.GetProperty("preset").GetString());
        Assert.False(restored.GetProperty("presetOverridden").GetBoolean());

        using var clear = JsonDocument.Parse("""{"session":{"clear":true}}""");
        var cleared = await PutAsync(
            harness, $"/v1/agent/sessions/{sessionId}/permissions", clear.RootElement, deadline.Token);
        Assert.False(cleared.GetProperty("hasSessionOverride").GetBoolean());

        static JsonElement[] Patterns(JsonElement report, string kind, string direction) =>
            report.GetProperty("rules").EnumerateArray()
                .Single(rule => rule.GetProperty("scope").GetString() == "workspace" && rule.GetProperty("kind").GetString() == kind)
                .GetProperty(direction).EnumerateArray().ToArray();
    }

    [Fact(Timeout = 60_000)]
    public async Task ApprovalManagementListsAndRevokesOnlyTheAddressedSessionsAllowances()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(deadline.Token);
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        var session = new AgentSessionId(Guid.ParseExact(sessionId, "N"));
        var other = AgentSessionId.Create();
        harness.ApprovalMemory.AllowAlways(
            session,
            "terminal_run",
            classification: null,
            scope: AgentToolApprovalScope.CommandPrefix("/usr/bin/git status"));
        harness.ApprovalMemory.AllowAlways(other, "write_text");

        var list = await GetAsync(
            harness, $"/v1/agent/sessions/{sessionId}/approvals", deadline.Token);
        var approval = Assert.Single(list.GetProperty("approvals").EnumerateArray());
        Assert.Equal("terminal_run", approval.GetProperty("tool").GetString());
        Assert.Equal("command", approval.GetProperty("scope").GetProperty("kind").GetString());
        Assert.Equal("/usr/bin/git status", approval.GetProperty("scope").GetProperty("value").GetString());
        var approvalId = approval.GetProperty("id").GetString()!;

        using var revoke = await harness.Client.DeleteAsync(
            $"/v1/agent/sessions/{sessionId}/approvals/{approvalId}", deadline.Token);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Empty(harness.ApprovalMemory.Snapshot(session));
        Assert.Single(harness.ApprovalMemory.Snapshot(other));

        using var missing = await harness.Client.DeleteAsync(
            $"/v1/agent/sessions/{sessionId}/approvals/{approvalId}", deadline.Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var error = await missing.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        Assert.Equal("not_found", error.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task SandboxStatusReportsModeReadModeLauncherAndPaths()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(deadline.Token);
        using var created = await harness.Client.PostAsJsonAsync("/v1/agent/sessions", new { }, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var session = await created.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        var sessionId = Assert.IsType<string>(session.GetProperty("id").GetString());
        var status = await GetAsync(harness, $"/v1/sandbox/status?sessionId={sessionId}", deadline.Token);

        Assert.Equal("Prefer", status.GetProperty("mode").GetString());
        Assert.False(string.IsNullOrEmpty(status.GetProperty("readMode").GetString()));
        Assert.True(status.TryGetProperty("launcherAvailable", out _));
        Assert.NotEmpty(status.GetProperty("writableRoots").EnumerateArray());
        Assert.NotEmpty(status.GetProperty("protectedReadPaths").EnumerateArray());
    }

    [Fact(Timeout = 60_000)]
    public async Task PermissionRoutesAnswerTypedNotFoundForAnUnknownSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(deadline.Token);
        var unknown = Guid.NewGuid().ToString("N");
        foreach (var path in new[]
                 {
                     $"/v1/agent/sessions/{unknown}/permissions",
                     $"/v1/agent/sessions/{unknown}/approvals"
                 })
        {
            using var response = await harness.Client.GetAsync(path, deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            Assert.Equal("not_found", error.GetProperty("code").GetString());
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DeletingAnUnknownPluginApprovalAnswersNotFound()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(deadline.Token);

        using var response = await harness.Client.DeleteAsync(
            "/v1/plugins/missing-plugin/approval", deadline.Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        Assert.Equal("not_found", error.GetProperty("code").GetString());
    }

    private static async Task<JsonElement> GetAsync(FrontendHarness harness, string path, CancellationToken token)
    {
        using var response = await harness.Client.GetAsync(path, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    private static async Task<JsonElement> PutAsync(
        FrontendHarness harness, string path, JsonElement body, CancellationToken token)
    {
        using var content = JsonContent.Create(body);
        using var response = await harness.Client.PutAsync(path, content, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    [Fact(Timeout = 60_000)]
    public async Task ActiveRunReplayOffersOnlyPendingProcessApprovals()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var cancellation = deadline.Token;
        await using var harness = await StartHostWithHangingProviderAsync(cancellation);
        var sessionId = await harness.GetSessionIdAsync(cancellation);
        await using var live = await harness.OpenEventsAsync(sessionId, cancellation);
        await live.ReceiveFrameAsync(cancellation);
        var runId = await harness.SubmitTurnAsync(sessionId, "hold", cancellation);
        var session = new AgentSessionId(Guid.ParseExact(sessionId, "N"));
        var command = JsonSerializer.SerializeToElement(new { workingDirectory = Path.GetFullPath("."), argv = new[] { Path.GetFullPath("echo") } });

        async Task<string> ReceiveApprovalAsync(FrontendEventsConnection connection, string reason)
        {
            var frames = await connection.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "input.request" &&
                         frame.GetProperty("reason").GetString() == reason,
                cancellation);
            var approval = Assert.Single(frames, frame => frame.GetProperty("type").GetString() == "input.request");
            // The wire omits allowAlways when the command has a safe scope.
            Assert.False(approval.TryGetProperty("allowAlways", out _));
            return Assert.IsType<string>(approval.GetProperty("requestId").GetString());
        }

        static async Task DeclineAsync(HttpClient client, string id, CancellationToken cancellation)
        {
            using var response = await client.PostAsJsonAsync(
                $"/v1/agent/inputs/{id}", new { action = "decline", value = "" }, cancellation);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        try
        {
            var answered = harness.ProcessApproval.RequestAsync(
                new ProcessExecutionApprovalRequest(session, "fixture", "first approval", command), cancellation);
            await DeclineAsync(harness.Client, await ReceiveApprovalAsync(live, "first approval"), cancellation);
            Assert.False((await answered).Approved);

            var pending = harness.ProcessApproval.RequestAsync(
                new ProcessExecutionApprovalRequest(session, "fixture", "pending approval", command), cancellation);
            var pendingId = await ReceiveApprovalAsync(live, "pending approval");
            await using var reconnect = await harness.OpenEventsAsync(sessionId, cancellation);
            Assert.Equal(pendingId, await ReceiveApprovalAsync(reconnect, "pending approval"));
            await DeclineAsync(harness.Client, pendingId, cancellation);
            Assert.False((await pending).Approved);
        }
        finally
        {
            harness.ReleaseProvider();
        }
        await harness.WaitForTurnCommittedAsync(sessionId, cancellation, runId);
    }

    [Fact(Timeout = 60_000)]
    public async Task InputAnswersCompletePendingReplStdinRequests()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var target = new FakePresentationTarget();
        var scope = harness.AttachPresentation(sessionId, target);
        using var waitDeadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        waitDeadline.CancelAfter(TimeSpan.FromSeconds(10));
        var wait = scope.Sink.RequestInputAsync("Name:", password: false, waitDeadline.Token);

        var published = target.Published.Single(entry => entry.Type == "input.request");
        var requestId = published.Data.GetProperty("requestId").GetString();
        Assert.NotNull(requestId);

        var answer = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/inputs/{requestId}",
            new { value = "ghost" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);

        Assert.Equal("ghost", await wait);

        // A second answer for the same id is a typed 404, and so is an unknown id.
        var duplicate = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/inputs/{requestId}",
            new { value = "again" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, duplicate.StatusCode);
        var duplicateError = await duplicate.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("not_found", duplicateError.GetProperty("code").GetString());

        var unknown = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/inputs/input-{Guid.NewGuid():N}",
            new { value = "x" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // A run ending (the presentation scope detaching) cancels pending requests
        // server-side, so the late answer for an outstanding id is a typed 404 too.
        var lateTask = scope.Sink.RequestInputAsync("late:", password: false, waitDeadline.Token);
        Assert.Contains(target.Published, entry => entry.Type == "input.request");
        await scope.DisposeAsync();
        var lateAct = async () => await lateTask;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await lateAct.Invoke(); });
        var lateId = target.Published.Last(entry => entry.Type == "input.request")
            .Data.GetProperty("requestId").GetString()!;
        var lateAnswer = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/inputs/{lateId}",
            new { value = "late" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, lateAnswer.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task InputAnswersWithMissingOrMalformedBodiesAreRejected()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);

        var empty = await harness.Client.PostAsync(
            "/v1/agent/inputs/input-unknown",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        var malformed = await harness.Client.PostAsync(
            "/v1/agent/inputs/input-unknown",
            new StringContent("not json", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task CanceledTurnStartAbortsTheHandshakeWithoutReservingTheSession()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        // The cancellation token only reaches the pre-run handshake: AgentSession
        // aborts before the session reservation, so the turn start leaves the
        // session free and the transcript untouched.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await harness.SessionService.StartTurnAsync(
                sessionId,
                "hello",
                new CancellationToken(canceled: true));
        });

        Assert.Equal(0, harness.SessionService.DescribeSession(sessionId).Turns);

        // The session still accepts a normal turn afterwards.
        var runId = await harness.SubmitTurnAsync(sessionId, "hello", TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(runId));
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken);
    }

    private sealed class ProviderActivitySource(GatedModelProvider provider) : IAgentRuntimeStateSource
    {
        public string Name => "activity";
        public AgentRuntimeState? Capture(AgentSessionId sessionId, string? previousRevision) =>
            provider.RequestBodies.IsEmpty ? null : new("private-checkpoint", "Request received.");
    }

    private static void AssertNotificationAfterTool(GatedModelProvider provider, bool anthropic)
    {
        var requests = provider.RequestBodies.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.DoesNotContain("Request received.", requests[0].GetRawText());
        Assert.DoesNotContain("private-checkpoint", requests[1].GetRawText());
        var messages = requests[1].GetProperty("messages").EnumerateArray().ToArray();
        if (anthropic)
            Assert.Equal("tool_result", messages[^2].GetProperty("content")[0].GetProperty("type").GetString());
        else
            Assert.Equal("tool", messages[^2].GetProperty("role").GetString());
        Assert.Equal("user", messages[^1].GetProperty("role").GetString());
        Assert.Contains("[Runtime notification: activity]", messages[^1].GetProperty("content").GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task ToolLoopStreamsToolActivityFramesAndFinalAnswer()
    {
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            toolFlow: true,
            toolName: "echo",
            toolArgumentsJson: "{\"text\":\"hello\"}");
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: builder =>
            {
                builder.Services.RemoveAll<IReadOnlyList<AIFunction>>();
                builder.Services.AddSingleton<IReadOnlyList<AIFunction>>([FrontendTestFunctions.CreateEchoFunction()]);
                builder.Services.AddSingleton<IAgentRuntimeStateSource>(new ProviderActivitySource(provider));
            });
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            var runId = await harness.SubmitTurnAsync(sessionId, "use echo", TestContext.Current.CancellationToken);

            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            var types = frames.Select(frame => frame.GetProperty("type").GetString()).ToArray();
            Assert.Contains("tool.started", types);
            Assert.Contains("tool.finished", types);
            var started = frames.Single(frame => frame.GetProperty("type").GetString() == "tool.started");
            Assert.Equal("echo", started.GetProperty("tool").GetString());
            Assert.Equal(runId, started.GetProperty("runId").GetString());
            AssertNotificationAfterTool(provider, anthropic: false);
            Assert.Equal("tool-backed answer", frames.Single(frame => frame.GetProperty("type").GetString() == "text.delta")
                .GetProperty("text").GetString());

            var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                TestContext.Current.CancellationToken);
            Assert.Equal(1, transcript.GetProperty("turns").GetArrayLength());
            var path = $"/v1/agent/sessions/{sessionId}";
            var page = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/entries", TestContext.Current.CancellationToken);
            var toolRow = Assert.Single(page.GetProperty("entries").EnumerateArray(), entry => entry.GetProperty("kind").GetString() == "tool");
            var search = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/search?q=hello", TestContext.Current.CancellationToken);
            var hits = search.GetProperty("hits").EnumerateArray().ToArray();
            Assert.Equal(2, hits.Length);
            Assert.False(started.TryGetProperty("transcriptCallId", out _));
            var recordedCall = transcript.GetProperty("turns")[0].GetProperty("messages").EnumerateArray()
                .First(message => message.GetProperty("role").GetString() == "assistant")
                .GetProperty("parts")[0].GetProperty("callId").GetString();
            Assert.NotEqual(recordedCall, started.GetProperty("callId").GetString());
            foreach (var hit in hits)
            {
                var index = hit.GetProperty("messageIndex").GetInt32();
                var location = await harness.Client.GetFromJsonAsync<JsonElement>($"{path}/view/locate?runId={runId}&messageIndex={index}", TestContext.Current.CancellationToken);
                Assert.True(location.GetProperty("available").GetBoolean(), "Tool-only transcript messages must locate their live Agent activity row.");
                Assert.Equal(toolRow.GetProperty("id").GetString(), location.GetProperty("entryId").GetString());
            }
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task CommandCellsAnswerInlineOnTheTurnEndpoint()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var response = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "%status" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Contains("### Maieutics status", body.GetProperty("markdown").GetString());
        // Command answers always carry the active session so frontends can re-pin.
        Assert.Equal(sessionId, body.GetProperty("sessionId").GetString());

        Assert.Equal(HttpStatusCode.OK, (await harness.Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns",
                new { text = "%session list" },
                TestContext.Current.CancellationToken))
            .StatusCode);

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal(0, transcript.GetProperty("turns").GetArrayLength());
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuiltInCompletionAndCommandsDoNotRequireAWorkingModel(bool missingProvider)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(
            deadline.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer),
            hanging: false,
            transformConfiguration: body => missingProvider
                ? "{\"Maieutics\":{}}"
                : JsonNode.Parse(body) is { } configuration
                    ? WithUnreachableProvider(configuration)
                    : throw new InvalidOperationException("The test configuration is missing."));
        static string WithUnreachableProvider(JsonNode configuration)
        {
            var provider = configuration["Maieutics"]?["Providers"]?["OpenAI"]
                ?? throw new InvalidOperationException("The test provider is missing.");
            provider["ApiKey"] = "invalid-key";
            provider["Endpoint"] = "https://provider.invalid/v1";
            return configuration.ToJsonString();
        }

        if (missingProvider) Assert.Empty(harness.ModelCatalog.GetModelProfileSelection().Profiles);
        using var client = harness.CreateClient();
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        foreach (var text in new[] { "%", "/", "%session ", "%model " })
        {
            using var response = await client.PostAsJsonAsync(
                "/v1/agent/complete", new { text, cursor = text.Length }, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var completion = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            Assert.NotEmpty(completion.GetProperty("matches").EnumerateArray());
        }

        foreach (var text in new[] { "%status", "%model list", "%session current", "%workspace current" })
        {
            using var response = await client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns", new { text }, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("markdown").GetString()));
        }

        var transcript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", deadline.Token);
        Assert.Empty(transcript.GetProperty("turns").EnumerateArray());
    }

    [Fact(Timeout = 60_000)]
    public async Task StatusCompletionAndSessionLifecycleEndpointsAnswer()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();

        var status = await client.GetFromJsonAsync<JsonElement>("/v1/status", TestContext.Current.CancellationToken);
        Assert.Contains("### Maieutics status", status.GetProperty("markdown").GetString());

        var completion = await client.PostAsJsonAsync(
            "/v1/agent/complete",
            new { text = "%se", cursor = 3 },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        var matches = (await completion.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("matches").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains("%session", matches);

        var stored = await client.GetFromJsonAsync<JsonElement>("/v1/agent/sessions", TestContext.Current.CancellationToken);
        Assert.Equal(JsonValueKind.Array, stored.ValueKind);

        // Persistence is wired in the composition root, so an unknown stored session is a
        // typed not-found error.
        var resume = await client.PostAsync(
            $"/v1/agent/sessions/{Guid.NewGuid():N}/resume",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resume.StatusCode);
        var resumeError = await resume.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("not_found", resumeError.GetProperty("code").GetString());

        var previousSessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        var newSession = await client.PostAsync("/v1/agent/sessions", content: null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, newSession.StatusCode);
        var created = await newSession.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.NotEqual(previousSessionId, created.GetProperty("id").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task TitlePolicyAndManualChangesReachIdleSessionSockets()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await StartHostAsync(budget.Token);
        using var client = harness.CreateClient();
        var id = await harness.GetSessionIdAsync(budget.Token);
        await using var socket = await harness.OpenEventsAsync(id, budget.Token);
        Assert.Equal("hello", (await socket.ReceiveFrameAsync(budget.Token)).GetProperty("type").GetString());
        using var policy = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/title-policy", new { mode = "initial" }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);
        var changed = await socket.ReceiveFrameAsync(budget.Token);
        Assert.Equal("session.updated", changed.GetProperty("type").GetString());
        Assert.Equal("initial", changed.GetProperty("session").GetProperty("titleMode").GetString());
        Assert.False(changed.TryGetProperty("runId", out _));
        Assert.False(changed.TryGetProperty("sequence", out _));
        using var rename = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/rename", new { title = "Pinned" }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        var named = await socket.ReceiveFrameAsync(budget.Token);
        Assert.Equal("Pinned", named.GetProperty("session").GetProperty("title").GetString());
        Assert.True(named.GetProperty("session").GetProperty("titleLocked").GetBoolean());
        Assert.True(named.GetProperty("session").GetProperty("titleRevision").GetInt64() >
            changed.GetProperty("session").GetProperty("titleRevision").GetInt64());
        using var invalid = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/title-policy", new { mode = "every-turn" }, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var malformed = await client.PostAsync($"/v1/agent/sessions/{id}/title-policy",
            new StringContent("{", Encoding.UTF8, "application/json"), budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var mixed = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/title-policy",
            new { mode = "auto", regenerate = true }, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionsCarryDisplayMetadataAndRenameWithoutActivation()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrEmpty(capabilities.GetProperty("workspacesRoot").GetString()));
        Assert.Equal(1, capabilities.GetProperty("workspaces").GetProperty("version").GetInt32());

        // Creating a session binds a managed workspace and supports renaming before any turn.
        using var createdResponse = await client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        var createdSession = await createdResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var sessionId = Assert.IsType<string>(createdSession.GetProperty("id").GetString());
        var rename = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/rename",
            new { title = "Design review" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        var renamed = await rename.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(sessionId, renamed.GetProperty("id").GetString());
        Assert.Equal("Design review", renamed.GetProperty("title").GetString());

        // The active-session endpoint surfaces the stored title once set.
        var activeAfterRename = await client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/session",
            TestContext.Current.CancellationToken);
        Assert.Equal(sessionId, activeAfterRename.GetProperty("id").GetString());
        Assert.Equal("Design review", activeAfterRename.GetProperty("title").GetString());
        var addressed = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{sessionId}", TestContext.Current.CancellationToken);
        Assert.Equal("Design review", addressed.GetProperty("title").GetString());
        Assert.True(addressed.TryGetProperty("titleRevision", out _));

        var stored = await client.GetFromJsonAsync<JsonElement>("/v1/agent/sessions", TestContext.Current.CancellationToken);
        var match = stored.EnumerateArray()
            .Single(session => session.GetProperty("id").GetString() == sessionId);
        Assert.Equal("Design review", match.GetProperty("title").GetString());
        Assert.Equal(0, match.GetProperty("turns").GetInt32());
        Assert.False(string.IsNullOrEmpty(match.GetProperty("workspaceRoot").GetString()));

        // Renaming a never-seen session is not a 404: the row is created (family = itself).
        var fresh = Guid.NewGuid().ToString("N");
        var create = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{fresh}/rename",
            new { title = "Named ahead of time" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Over the cap is a typed invalid request; whitespace-only clears the title.
        var tooLong = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/rename",
            new { title = new string('x', 201) },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var error = await tooLong.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());

        var invalid = await client.PostAsJsonAsync(
            "/v1/agent/sessions/not-a-guid/rename",
            new { title = "x" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var clear = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/rename",
            new { title = "   " },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        var cleared = await clear.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        // Nulls are omitted on write (protocol convention), so a cleared title is absent.
        Assert.False(cleared.TryGetProperty("title", out _));

        // The active session endpoint carries no title once cleared.
        var active = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", TestContext.Current.CancellationToken);
        Assert.Equal(sessionId, active.GetProperty("id").GetString());
        Assert.False(active.TryGetProperty("title", out _));
    }

    [Fact(Timeout = 60_000)]
    public async Task CheckpointForkRestoresFilesOnlyWhenTheBranchCanBeCommitted()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var harness = await FrontendHarness.StartAsync(token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer),
            hanging: false);
        var sourceId = await harness.GetSessionIdAsync(token);
        var id = new AgentSessionId(Guid.ParseExact(sourceId, "N"));
        var settled = await harness.SubmitTurnAsync(sourceId, "change two files", token);
        await harness.WaitForTurnCommittedAsync(sourceId, token, settled);
        var source = harness.SessionManager.Resolve(id).GetTranscriptSnapshot();
        var turn = Assert.Single(source.Turns);

        var root = Assert.IsType<string>(harness.SessionService.WorkspaceRoot);
        var existing = Path.Combine(root, "existing.txt");
        var created = Path.Combine(root, "created.txt");
        var unrelated = Path.Combine(root, "unrelated.txt");
        await File.WriteAllTextAsync(existing, "previous", token);
        await File.WriteAllTextAsync(unrelated, "untouched", token);
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = new AgentToolContext(id, turn.RunId, AgentToolCallId.Create(),
                    static (_, _) => ValueTask.CompletedTask)
            }
        };
        await harness.WorkspaceEdits.ApplyComputedContentAsync("workspace://local/existing.txt", "updated", arguments, token);
        await harness.WorkspaceEdits.ApplyComputedContentAsync("workspace://local/created.txt", "new", arguments, token);

        var checkpoint = Assert.Single(harness.WorkspaceEdits.Checkpoints.ReadSummaries(id, turn.RunId));
        var selection = new { id = checkpoint.Id, expectedRevision = checkpoint.Revision };
        var route = $"/v1/agent/sessions/{sourceId}/fork";

        using (harness.SessionManager.ReserveMutation(id))
        {
            using var busy = await harness.Client.PostAsJsonAsync(route,
                new { runId = turn.RunId.ToString(), checkpoint = selection }, token);
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            var error = await busy.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("agent_busy", error.GetProperty("code").GetString());
        }

        using var rejected = await harness.Client.PostAsJsonAsync(route,
            new { runId = turn.RunId.ToString(), checkpoint = selection, profileId = "unknown-profile" }, token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("updated", await File.ReadAllTextAsync(existing, token));
        Assert.Equal("new", await File.ReadAllTextAsync(created, token));
        Assert.False(Assert.Single(harness.WorkspaceEdits.Checkpoints.ReadSummaries(id, turn.RunId)).Restored);
        Assert.Single(harness.SessionManager.ListStoredSessions());

        var request = new { runId = turn.RunId.ToString(), checkpoint = selection };
        using var accepted = await harness.Client.PostAsJsonAsync(route, request, token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var forkId = (await accepted.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString();
        Assert.True(AgentSessionId.TryParse(forkId, out var fork));
        Assert.Empty(harness.SessionManager.Resolve(fork).GetTranscriptSnapshot().Turns);
        Assert.Single(harness.SessionManager.Resolve(id).GetTranscriptSnapshot().Turns);
        Assert.Equal("previous", await File.ReadAllTextAsync(existing, token));
        Assert.False(File.Exists(created));
        Assert.Equal("untouched", await File.ReadAllTextAsync(unrelated, token));

        using var retry = await harness.Client.PostAsJsonAsync(route, request, token);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal(2, harness.SessionManager.ListStoredSessions().Count);
    }

    [Fact(Timeout = 60_000)]
    public async Task ForkRewindsToACommittedTurnAndActivatesTheNewHead()
    {
        // Two committed turns need two provider requests; the fake server serves exactly
        // the configured count and stops answering after that.
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer, requestCount: 2),
            hanging: false);
        using var client = harness.CreateClient();

        var sourceId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        var firstAcceptedRun = await harness.SubmitTurnAsync(sourceId, "first question", TestContext.Current.CancellationToken);
        // Transcript commit precedes presentation-scope release. A follow-up turn
        // must await settlement, including when the transcript read already sees it.
        await harness.WaitForTurnCommittedAsync(sourceId, TestContext.Current.CancellationToken, firstAcceptedRun);
        await WaitForTranscriptTurnsAsync(harness, sourceId, minimumTurns: 1, TestContext.Current.CancellationToken);
        var secondAcceptedRun = await harness.SubmitTurnAsync(sourceId, "second question", TestContext.Current.CancellationToken);
        await harness.WaitForTurnCommittedAsync(sourceId, TestContext.Current.CancellationToken, secondAcceptedRun);
        var source = await WaitForTranscriptTurnsAsync(harness, sourceId, minimumTurns: 2, TestContext.Current.CancellationToken);
        var firstRunId = source.GetProperty("turns")[0].GetProperty("runId").GetString()!;

        // Fork by run id: the fork keeps the turns before the referenced one and re-runs it.
        // Referencing the first turn keeps zero turns — the branch point is turn 1.
        var byRun = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sourceId}/fork",
            new { runId = firstRunId },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, byRun.StatusCode);
        var fork = await byRun.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var forkId = fork.GetProperty("id").GetString()!;
        Assert.NotEqual(sourceId, forkId);
        // Auto-title from the source preview plus the branch point.
        Assert.Equal("first question · branch @ turn 1", fork.GetProperty("title").GetString());

        // The fork is the active session and its history ends at the fork point.
        var active = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", TestContext.Current.CancellationToken);
        Assert.Equal(forkId, active.GetProperty("id").GetString());
        Assert.Equal(0, active.GetProperty("turns").GetInt32());
        var forkTranscript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{forkId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal(0, forkTranscript.GetProperty("turns").GetArrayLength());

        // The stored list carries the lineage.
        var stored = await client.GetFromJsonAsync<JsonElement>("/v1/agent/sessions", TestContext.Current.CancellationToken);
        var head = stored.EnumerateArray().Single(session => session.GetProperty("id").GetString() == forkId);
        Assert.Equal(sourceId, head.GetProperty("parentSessionId").GetString());
        Assert.Equal(0, head.GetProperty("forkPointSeq").GetInt32());

        // Forking by seq keeps one committed turn and works for a non-active source too.
        var bySeq = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sourceId}/fork",
            new { seq = 1 },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, bySeq.StatusCode);
        var second = await bySeq.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("first question · branch @ turn 2", second.GetProperty("title").GetString());

        // Typed failures: an out-of-range seq, an unknown run, an unknown session.
        var outOfRange = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sourceId}/fork",
            new { seq = 99 },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, outOfRange.StatusCode);
        var rangeError = await outOfRange.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("invalid_request", rangeError.GetProperty("code").GetString());

        var unknownRun = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sourceId}/fork",
            new { runId = Guid.NewGuid().ToString("N") },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownRun.StatusCode);

        var noBody = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sourceId}/fork",
            new { },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);

        var unknownSource = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{Guid.NewGuid():N}/fork",
            new { seq = 0 },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownSource.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task RunCompletedCarriesModelIdentityAndUsage()
    {
        // The Responses flavor's final event carries the provider usage; the
        // chat-completions flavor omits it unless the client asks for it.
        var provider = new GatedModelProvider(ModelApiFlavor.Responses, ProviderGateMode.Scripted, answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false,
            transformConfiguration: body => body.Replace("ChatCompletions", "Responses"));
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, "count my tokens", TestContext.Current.CancellationToken);
        var frames = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var completed = frames.Single(frame => frame.GetProperty("type").GetString() == "run.completed");
        var usage = completed.GetProperty("usage");
        Assert.Equal(1, usage.GetProperty("inputTokens").GetInt32());
        Assert.Equal(1, usage.GetProperty("outputTokens").GetInt32());
        Assert.Equal(2, usage.GetProperty("totalTokens").GetInt32());
        var model = completed.GetProperty("model");
        Assert.Equal("OpenAI", model.GetProperty("provider").GetString());
        Assert.Equal("test-model", model.GetProperty("model").GetString());

        var transcript = await harness.Client.GetFromJsonAsync(
            $"/v1/agent/sessions/{sessionId}/transcript",
            FrontendHistoryJsonContext.Default.FrontendTranscript, TestContext.Current.CancellationToken);
        var turn = Assert.Single(transcript?.Turns ?? []);
        Assert.Equal(1, turn.Usage?.InputTokens);
        Assert.Equal(1, turn.Usage?.OutputTokens);
        Assert.Equal("test-model", turn.Usage?.Model?.Model);

        var info = await harness.Client.GetFromJsonAsync(
            $"/v1/agent/sessions/{sessionId}",
            FrontendSessionJsonContext.Default.FrontendSessionInfo, TestContext.Current.CancellationToken);
        Assert.Equal(2, info?.Usage?.TotalTokens);
        Assert.Equal(1, info?.Usage?.InputTokens);
        Assert.Equal("test-model", Assert.Single(info?.Usage?.Models ?? []).Model);
    }

    [Fact(Timeout = 60_000)]
    public async Task ModelProfilesAreListedWithTheSelection()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();

        var profiles = await client.GetFromJsonAsync<JsonElement>("/v1/model/profiles", TestContext.Current.CancellationToken);
        Assert.True(profiles.GetArrayLength() > 0);
        Assert.Equal(1, profiles.EnumerateArray().Count(profile => profile.GetProperty("selected").GetBoolean()));
        Assert.Equal("OpenAI", profiles[0].GetProperty("provider").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ForkAppliesTheRequestedProfileOverride()
    {
        var openAi = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "openai answer");
        var anthropic = new GatedModelProvider(ModelApiFlavor.Anthropic, ProviderGateMode.Scripted, model: "claude-test", answer: "anthropic answer");
        var dualConfig = DualProviderConfigTemplate
            .Replace("{{openaiEndpoint}}", openAi.Endpoint.ToString())
            .Replace("{{anthropicEndpoint}}", anthropic.Endpoint.ToString());
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, openAi, hanging: false,
            transformConfiguration: _ => dualConfig);
        using var client = harness.CreateClient();

        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, "first turn", TestContext.Current.CancellationToken);
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken);

        var fork = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/fork",
            new { seq = 0, profileId = "claude-profile" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, fork.StatusCode);
        var forkBody = await fork.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var forkId = forkBody.GetProperty("id").GetString()!;
        var originalInfo = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}", TestContext.Current.CancellationToken);
        Assert.Equal("openai-profile", originalInfo.GetProperty("profileId").GetString());
        var forkInfo = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{forkId}", TestContext.Current.CancellationToken);
        Assert.Equal("claude-profile", forkInfo.GetProperty("profileId").GetString());

        // The override is the fork's own: its next turn runs on Anthropic while
        // the process selection stays on the configured default (OpenAI).
        await harness.SubmitTurnAsync(forkId, "second turn", TestContext.Current.CancellationToken);
        await harness.WaitForTurnCommittedAsync(forkId, TestContext.Current.CancellationToken);
        var forkTranscript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{forkId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal("anthropic answer", AssistantAnswer(forkTranscript, 0));

        var profiles = await client.GetFromJsonAsync<JsonElement>("/v1/model/profiles", TestContext.Current.CancellationToken);
        Assert.True(profiles.EnumerateArray()
            .Single(profile => profile.GetProperty("id").GetString() == "openai-profile")
            .GetProperty("selected").GetBoolean());

        var unknown = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/fork",
            new { seq = 0, profileId = "no-such-profile" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var error = await unknown.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());

        // A failed fork applies no model side effect: the process selection is
        // untouched after the rejected request (overrides are per session).
        var after = await client.GetFromJsonAsync<JsonElement>("/v1/model/profiles", TestContext.Current.CancellationToken);
        Assert.True(after.EnumerateArray()
            .Single(profile => profile.GetProperty("id").GetString() == "openai-profile")
            .GetProperty("selected").GetBoolean());

        var token = TestContext.Current.CancellationToken;
        await using var observer = await harness.OpenEventsAsync(forkId, token);
        var hello = await observer.ReceiveFrameAsync(token);
        Assert.Equal("claude-profile", hello.GetProperty("session").GetProperty("overrideProfileId").GetString());
        using var reset = await client.PutAsJsonAsync($"/v1/agent/sessions/{forkId}/profile",
            new { profileId = (string?)null }, token);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var resetProfile = await reset.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(JsonValueKind.Null, resetProfile.GetProperty("overrideProfileId").ValueKind);
        Assert.Equal("openai-profile", resetProfile.GetProperty("effectiveProfileId").GetString());
        await observer.CollectUntilAsync(frame => frame.GetProperty("type").GetString() == "session.profile_changed", token);
        var management = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{forkId}/management", token);
        Assert.True(management.GetProperty("configurationVersion").GetInt64() > 0);
        Assert.Equal("openai-profile", management.GetProperty("profile").GetProperty("effectiveProfileId").GetString());
        Assert.Contains(management.GetProperty("permissions").EnumerateArray(),
            permission => permission.GetProperty("kind").GetString() == "write");
        var changes = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{forkId}/changes", token);
        Assert.Empty(changes.EnumerateArray());
    }

    [Fact(Timeout = 60_000)]
    public async Task AddressedModelCommandsLazilyResumeStoredSessions()
    {
        var openAi = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "openai answer");
        var anthropic = new GatedModelProvider(ModelApiFlavor.Anthropic, ProviderGateMode.Scripted, model: "claude-test", answer: "anthropic answer");
        var dualConfig = DualProviderConfigTemplate
            .Replace("{{openaiEndpoint}}", openAi.Endpoint.ToString())
            .Replace("{{anthropicEndpoint}}", anthropic.Endpoint.ToString());
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, openAi, hanging: false,
            transformConfiguration: _ => dualConfig);
        using var client = harness.CreateClient();

        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, "first turn", TestContext.Current.CancellationToken);
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken);

        // Churn the foreground past the live capacity so the addressed session is
        // evicted from the live set (it stays resumable in storage).
        for (var index = 0; index < 8; index++)
        {
            await client.PostAsync("/v1/agent/sessions", null, TestContext.Current.CancellationToken);
        }

        // An addressed %model use lazily resumes the session and applies the
        // override; the next turn runs on Anthropic.
        var use = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "%model use claude-profile" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, use.StatusCode);

        await harness.SubmitTurnAsync(sessionId, "second turn", TestContext.Current.CancellationToken);
        var transcript = await WaitForTranscriptTurnsAsync(
            harness, sessionId, minimumTurns: 2, TestContext.Current.CancellationToken);
        Assert.Equal("anthropic answer", AssistantAnswer(transcript, 1));
    }

    [Fact(Timeout = 60_000)]
    public async Task AddressedModelUseAcceptsAutomaticSelectorsAfterDiscovery()
    {
        // The default profile names a different model than the provider serves, so a turn
        // committed with the provider's answer proves the session really switched.
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            model: "flash-model", answer: "flash answer");
        var config = """
            {
              "Maieutics": {
                "DefaultProfile": "default-profile",
                "Sources": {
                  "openai": {
                    "Provider": "OpenAI",
                    "ApiKey": "test-key",
                    "ApiFlavor": "ChatCompletions",
                    "Endpoint": "{{endpoint}}"
                  }
                },
                "Profiles": {
                  "default-profile": { "Source": "openai", "Model": "default-model" }
                }
              }
            }
            """.Replace("{{endpoint}}", provider.Endpoint.ToString());
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false,
            transformConfiguration: _ => config);
        using var client = harness.CreateClient();

        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        // Discovery primes the automatic-profile cache from the source's model listing.
        var available = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "%model available" },
            TestContext.Current.CancellationToken);
        var availableMarkdown = available.IsSuccessStatusCode
            ? await available.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
            : $"{available.StatusCode} {await available.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}";

        // The session-addressed use resolves the automatic @source/model selector (it used to
        // reject every selector that was not an already-configured profile id).
        var use = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "%model use @openai/flash-model" },
            TestContext.Current.CancellationToken);
        Assert.True(
            use.IsSuccessStatusCode,
            $"%model use failed: {use.StatusCode} {await use.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}; " +
            $"%model available rendered: {availableMarkdown}");

        // The session-addressed current render names the registered automatic selector (it
        // used to fall back to rendering the configured default as if the override vanished).
        var current = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = "%model current" },
            TestContext.Current.CancellationToken);
        Assert.True(current.IsSuccessStatusCode, await current.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var currentMarkdown = await current.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("@openai/flash-model", currentMarkdown);
        Assert.Contains("automatic session override", currentMarkdown);

        // The session's next turn runs on the discovered model while the process selection
        // stays on the configured default.
        await harness.SubmitTurnAsync(sessionId, "switched turn", TestContext.Current.CancellationToken);
        await harness.WaitForTurnCommittedAsync(sessionId, TestContext.Current.CancellationToken);
        var transcript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal("flash answer", AssistantAnswer(transcript, 0));

        var profiles = await client.GetFromJsonAsync<JsonElement>("/v1/model/profiles", TestContext.Current.CancellationToken);
        Assert.True(profiles.EnumerateArray()
            .Single(profile => profile.GetProperty("id").GetString() == "default-profile")
            .GetProperty("selected").GetBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task ResponsesSummaryStreamsOnceAndReplaysWithoutExposingProtectedState()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var provider = new GatedModelProvider(
            ModelApiFlavor.Responses, ProviderGateMode.Scripted,
            answer: "public answer", reasoning: "Check the relevant evidence.");
        await using var harness = await FrontendHarness.StartAsync(
            deadline.Token, provider, hanging: false,
            transformConfiguration: configuration => configuration.Replace(
                "\"ApiFlavor\": \"ChatCompletions\"",
                "\"ApiFlavor\": \"Responses\", \"RequestReasoningSummary\": true"));
        var sessionId = await harness.GetSessionIdAsync(deadline.Token);
        await using var events = await harness.OpenEventsAsync(sessionId, deadline.Token);
        await events.ReceiveFrameAsync(deadline.Token);
        await harness.SubmitTurnAsync(sessionId, "think", deadline.Token);
        var frames = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            deadline.Token);
        var request = Assert.Single(provider.RequestBodies);
        Assert.Equal("concise", request.GetProperty("reasoning").GetProperty("summary").GetString());
        var summary = Assert.Single(frames, frame => frame.GetProperty("type").GetString() == "reasoning.delta");
        Assert.Equal("Check the relevant evidence.", summary.GetProperty("text").GetString());
        Assert.False(string.IsNullOrEmpty(summary.GetProperty("messageId").GetString()));
        var answer = frames.First(frame => frame.GetProperty("type").GetString() == "text.delta");
        Assert.True(summary.GetProperty("sequence").GetInt64() < answer.GetProperty("sequence").GetInt64());
        Assert.DoesNotContain("opaque-replay-state", string.Concat(frames.Select(frame => frame.GetRawText())));
        Assert.DoesNotContain("private-response-trace", string.Concat(frames.Select(frame => frame.GetRawText())));
        await using var replay = await harness.OpenEventsAsync(
            sessionId, deadline.Token,
            sinceSequence: summary.GetProperty("sequence").GetInt64() - 1);
        await replay.ReceiveFrameAsync(deadline.Token);
        var replayed = await replay.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.completed",
            deadline.Token);
        Assert.Equal(summary.GetRawText(), Assert.Single(replayed,
            frame => frame.GetProperty("type").GetString() == "reasoning.delta").GetRawText());
        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", deadline.Token);
        Assert.DoesNotContain("Check the relevant evidence.", transcript.GetRawText());
        Assert.DoesNotContain("opaque-replay-state", transcript.GetRawText());
        Assert.Contains("public answer", transcript.GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task ReasoningContentStaysOutOfTheFrontendSurface()
    {
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            answer: "public answer",
            reasoning: "secret chain of thought");
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, "think", TestContext.Current.CancellationToken);
        var frames = await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var allText = string.Concat(frames
            .Select(frame => frame.TryGetProperty("text", out var text) ? text.GetString() : null)
            .Where(value => value is not null));
        Assert.DoesNotContain("secret chain of thought", allText);
        var completed = frames.Single(frame => frame.GetProperty("type").GetString() == "message.completed");
        Assert.DoesNotContain("secret chain of thought", completed.GetProperty("agentMessage").GetRawText());

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret chain of thought", transcript.GetRawText());
        Assert.Contains("public answer", transcript.GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task ConfigurationReloadSwitchesTheProviderForTheNextTurn()
    {
        var firstProvider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            model: "model-one",
            answer: "answer from model one");
        var secondProvider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            model: "model-two",
            answer: "answer from model two");
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, firstProvider, hanging: false, model: "model-one");
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        await harness.SubmitTurnAsync(sessionId, "first", TestContext.Current.CancellationToken);
        var firstTranscript = await WaitForTranscriptTurnsAsync(
            harness, sessionId, minimumTurns: 1, TestContext.Current.CancellationToken);
        Assert.Equal("answer from model one", AssistantAnswer(firstTranscript, 0));

        // Rewrite the configuration file: the runtime hot reload picks the new endpoint up
        // and the next turn runs against the second provider. A reload commits the replacement
        // snapshot (and its version) before the reload loop completes its signal, so awaiting
        // the version bump the write must produce guarantees the new configuration is active;
        // the single status read afterwards only confirms the surfaced model.
        var runtimeConfiguration = harness.RuntimeConfiguration;
        var beforeVersion = runtimeConfiguration.Version;
        await File.WriteAllTextAsync(
            harness.ConfigurationFile,
            CreateSmokeConfiguration(secondProvider.Endpoint.ToString(), "model-two"),
            TestContext.Current.CancellationToken);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        await harness.ConfigurationReloader.WaitForVersionAsync(beforeVersion + 1, wait.Token);
        var status = await harness.Client.GetFromJsonAsync<JsonElement>("/v1/status", wait.Token);
        Assert.Contains("model-two", status.GetProperty("markdown").GetString());

        await harness.SubmitTurnAsync(sessionId, "second", TestContext.Current.CancellationToken);
        var reloaded = await WaitForTranscriptTurnsAsync(
            harness, sessionId, minimumTurns: 2, TestContext.Current.CancellationToken);
        Assert.Equal(2, reloaded.GetProperty("turns").GetArrayLength());
        Assert.Equal("answer from model two", AssistantAnswer(reloaded, 1));
        Assert.Equal(["user", "assistant"], reloaded.GetProperty("turns")[1].GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("role").GetString()));
    }

    /// <summary>
    ///     Waits for <paramref name="minimumTurns"/> committed turns, driven by the session's
    ///     event stream instead of polling: the transcript is read once at attach and then
    ///     re-read only after each distinct run's terminal frame — never on a timer. A
    ///     terminal frame publishes strictly after the run's completion task settles, which
    ///     follows the turn commit, so each re-read observes everything committed so far.
    ///     The socket replays the latest run's retained frames, so a run that settled just
    ///     before attach is still observed; a failed run publishes run.failed, commits no
    ///     turn, and merely triggers the next re-read.
    /// </summary>
    private static async Task<JsonElement> WaitForTranscriptTurnsAsync(
        FrontendHarness harness,
        string sessionId,
        int minimumTurns,
        CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(30));

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            wait.Token);
        if (transcript.GetProperty("turns").GetArrayLength() >= minimumTurns)
            return transcript;

        var countedRuns = new HashSet<string>(StringComparer.Ordinal);
        await using var events = await harness.OpenEventsAsync(sessionId, wait.Token);
        while (transcript.GetProperty("turns").GetArrayLength() < minimumTurns)
        {
            var frame = await events.ReceiveFrameAsync(wait.Token);
            if (frame.GetProperty("type").GetString() is not "run.completed" ||
                !frame.TryGetProperty("runId", out var runId) ||
                runId.GetString() is not { } completedRun ||
                !countedRuns.Add(completedRun))
            {
                continue;
            }

            transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                wait.Token);
        }

        return transcript;
    }

    private static string CreateSmokeConfiguration(string endpoint, string model)
    {
        return $$"""
            {
              "Maieutics": {
                "Model": { "Provider": "OpenAI", "Name": "{{model}}" },
                "Providers": {
                  "OpenAI": {
                    "ApiFlavor": "ChatCompletions",
                    "ApiKey": "test-key",
                    "Endpoint": "{{endpoint}}"
                  }
                }
              }
            }
            """;
    }

    [Fact(Timeout = 60_000)]
    public async Task AnthropicToolLoopStreamsAndCommitsTheTranscript()
    {
        var provider = new GatedModelProvider(ModelApiFlavor.Anthropic, ProviderGateMode.Scripted, model: "claude-test", answer: "tool-backed answer", toolFlow: true);
        var anthropicEndpoint = provider.Endpoint.ToString();
        var anthropicConfig = AnthropicConfigTemplate.Replace("{{endpoint}}", anthropicEndpoint);
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: builder =>
            {
                builder.Services.RemoveAll<IReadOnlyList<AIFunction>>();
                builder.Services.AddSingleton<IReadOnlyList<AIFunction>>([FrontendTestFunctions.CreateEchoFunction()]);
                builder.Services.AddSingleton<IAgentRuntimeStateSource>(new ProviderActivitySource(provider));
            }, transformConfiguration: _ => anthropicConfig);
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "use echo", TestContext.Current.CancellationToken);
            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            var types = frames.Select(frame => frame.GetProperty("type").GetString()).ToArray();
            Assert.Contains("tool.started", types);
            Assert.Contains("tool.finished", types);
            Assert.Equal("tool-backed answer", frames.Single(frame => frame.GetProperty("type").GetString() == "text.delta")
                .GetProperty("text").GetString());

            var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                TestContext.Current.CancellationToken);
            Assert.Equal(1, transcript.GetProperty("turns").GetArrayLength());
            AssertNotificationAfterTool(provider, anthropic: true);
            Assert.Contains("status", provider.RequestBodies.Last().GetRawText());
            Assert.Contains("ok", provider.RequestBodies.Last().GetRawText());
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ResponsesApplyPatchToolEditsFilesAndHidesTheGeneralEditTools()
    {
        var operation = """{"type":"create_file","path":"patched.txt","diff":"+patched body\n"}""";
        var provider = new GatedModelProvider(
            ModelApiFlavor.Responses,
            ProviderGateMode.Scripted,
            applyPatchFlow: true,
            applyPatchOperationJson: operation,
            answer: "tool-backed answer");
        var workspace = Path.Combine(Path.GetTempPath(), $"maieutics-applypatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null,
            transformConfiguration: body => DeclareEndpointCapability(
                body.Replace("ChatCompletions", "Responses"),
                provider.Endpoint,
                "ApplyPatch"));
        try
        {
            using var createSession = await harness.Client.PostAsJsonAsync(
                "/v1/agent/sessions",
                new { workspaceRoot = workspace },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, createSession.StatusCode);
            var created = await createSession.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            var sessionId = Assert.IsType<string>(created.GetProperty("id").GetString());

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "apply the patch", TestContext.Current.CancellationToken);
            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            var types = frames.Select(frame => frame.GetProperty("type").GetString()).ToArray();
            Assert.Contains("tool.started", types);
            Assert.Contains("tool.finished", types);
            Assert.Equal("apply_patch", frames.Single(frame => frame.GetProperty("type").GetString() == "tool.started")
                .GetProperty("tool").GetString());
            Assert.Equal("tool-backed answer", frames.Single(frame => frame.GetProperty("type").GetString() == "text.delta")
                .GetProperty("text").GetString());

            // The wire carries the built-in apply_patch tool and neither of the
            // general edit functions it replaces.
            Assert.Equal(2, provider.RequestBodies.Count());
            var firstRequest = provider.RequestBodies.First();
            var toolTypes = firstRequest.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.TryGetProperty("type", out var type) ? type.GetString() : null)
                .ToArray();
            Assert.Contains("apply_patch", toolTypes);
            Assert.DoesNotContain(firstRequest.GetProperty("tools").EnumerateArray(), tool => tool.TryGetProperty("name", out _) &&
                                                                                              (tool.GetProperty("name").GetString() == "write_text" ||
                                                                                               tool.GetProperty("name").GetString() == "edit_text"));

            // The follow-up request replays the call in its original structured
            // shape and carries the structured result envelope as its output.
            var secondRequest = provider.RequestBodies.Last();
            Assert.Contains("apply_patch_call", secondRequest.GetRawText());
            Assert.Contains("apply_patch_call_output", secondRequest.GetRawText());
            Assert.Contains("patched.txt", secondRequest.GetRawText());

            Assert.Equal("patched body\n", await File.ReadAllTextAsync(
                Path.Combine(workspace, "patched.txt"),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            await harness.DisposeAsync();
            try
            {
                await TempArea.DeleteAsync(workspace, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ResponsesWithoutResolvedApplyPatchExposesTheGeneralEditTools()
    {
        var provider = new GatedModelProvider(ModelApiFlavor.Responses, ProviderGateMode.Scripted, answer: Answer);
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null,
            transformConfiguration: body => DeclareEndpointCapability(
                body.Replace("ChatCompletions", "Responses"),
                provider.Endpoint,
                "ImageInput"));
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "write a file", TestContext.Current.CancellationToken);
            await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            // The explicit endpoint grants ImageInput only, so the Responses gateway keeps the
            // general edit functions instead of the built-in apply_patch tool it cannot serve.
            var request = Assert.Single(provider.RequestBodies);
            var tools = request.GetProperty("tools").EnumerateArray().ToArray();
            Assert.DoesNotContain(tools, tool =>
                tool.TryGetProperty("type", out var type) && type.GetString() == "apply_patch");
            var functionNames = tools
                .Where(tool => tool.TryGetProperty("type", out var type) && type.GetString() == "function")
                .Select(tool => tool.GetProperty("name").GetString())
                .ToArray();
            Assert.Contains("write_text", functionNames);
            Assert.Contains("edit_text", functionNames);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task NotebookSwitchesBetweenOpenAiAndAnthropicWithCanonicalHistory()
    {
        // 45 s inside the 60 s outer Fact timeout: the switch exercises two providers and a
        // canonical-history replay, while the outer attribute still fires with time to report.
        var openAi = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "openai answer");
        var anthropic = new GatedModelProvider(ModelApiFlavor.Anthropic, ProviderGateMode.Scripted, model: "claude-test", answer: "anthropic answer");
        var dualConfig = DualProviderConfigTemplate
            .Replace("{{openaiEndpoint}}", openAi.Endpoint.ToString())
            .Replace("{{anthropicEndpoint}}", anthropic.Endpoint.ToString());
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, openAi, hanging: false, configureBuilder: null,
            transformConfiguration: _ => dualConfig);
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await harness.SubmitTurnAsync(sessionId, "first turn", TestContext.Current.CancellationToken);
            var transcript = await WaitForTranscriptTurnsAsync(
                harness, sessionId, minimumTurns: 1, TestContext.Current.CancellationToken);
            Assert.Equal("openai answer", AssistantAnswer(transcript, 0));

            // Switch the model profile via a command cell; the next turn runs on Anthropic.
            var switchResponse = await harness.Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns",
                new { text = "%model use claude-profile" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, switchResponse.StatusCode);
            var switchBody = await switchResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            Assert.Contains("claude-profile", switchBody.GetProperty("markdown").GetString());

            await harness.SubmitTurnAsync(sessionId, "second turn", TestContext.Current.CancellationToken);
            var reloaded = await WaitForTranscriptTurnsAsync(
                harness, sessionId, minimumTurns: 2, TestContext.Current.CancellationToken);
            Assert.Equal("anthropic answer", AssistantAnswer(reloaded, 1));
            // Canonical history: both turns committed in order with user→assistant shape.
            Assert.All(reloaded.GetProperty("turns").EnumerateArray()
                .Select(turn => turn.GetProperty("messages").EnumerateArray()
                    .Select(message => message.GetProperty("role").GetString()).ToArray()), roles => Assert.True(roles.First() == "user" && roles.Last() == "assistant"));
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task McpToolLoopRunsThroughTheFrontendWhenTestServerIsConfigured()
    {
        // Mirrors the retired kernel-driver test's opt-in semantics: the run needs
        // an external stdio MCP test server, provided through the environment.
        var mcpServer = Environment.GetEnvironmentVariable("MAIEUTICS_TEST_MCP_SERVER_EXECUTABLE");
        Assert.SkipUnless(
            !string.IsNullOrWhiteSpace(mcpServer),
            "Requires an external stdio MCP test server; set MAIEUTICS_TEST_MCP_SERVER_EXECUTABLE.");

        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            toolFlow: true,
            toolName: "echo",
            toolArgumentsJson: "{\"value\":\"native mcp value\"}");
        var root = Path.Combine(Path.GetTempPath(), $"maieutics-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configurationFile = Path.Combine(root, "maieutics.json");
        // MCP configuration is a declared plugin data entrypoint now (ADR 0033): the
        // plugins root is redirected into the test sandbox and the root project (itself
        // a plugin) declares the data file.
        var pluginsRoot = Path.Combine(root, "plugins");
        Directory.CreateDirectory(pluginsRoot);
        var previousPluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT");
        Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", pluginsRoot);
        // The approval registry is redirected beside the sandbox and seeded for the
        // root project's mcp data entry (ADR 0037); without it the data file stays
        // pending and no MCP server is ever acquired.
        var previousApprovals = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS");
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "maieutics.json"),
            """{ "entrypoints": { "mcp": "mcp.json" } }""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(pluginsRoot, "mcp.json"),
            new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    ["test"] = new JsonObject
                    {
                        ["command"] = Path.GetFullPath(mcpServer),
                        ["args"] = new JsonArray(),
                        ["env"] = new JsonObject()
                    }
                }
            }.ToJsonString(),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            configurationFile,
            ConfigurationTemplate
                .Replace("{{model}}", "test-model")
                .Replace("{{endpoint}}", provider.Endpoint.ToString()),
            TestContext.Current.CancellationToken);

        var approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
        Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", approvalsPath);

        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null);
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            var mcpList = await harness.Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns",
                new { text = "%mcp list" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, mcpList.StatusCode);
            var markdown = (await mcpList.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                .GetProperty("markdown").GetString()!;
            Assert.Contains("`echo` → `echo`", markdown);
            Assert.Contains("Connected", markdown);

            await harness.SubmitTurnAsync(sessionId, "call the MCP echo tool", TestContext.Current.CancellationToken);
            var transcript = await WaitForTranscriptTurnsAsync(
                harness, sessionId, minimumTurns: 1, TestContext.Current.CancellationToken);
            Assert.Equal("tool-backed answer", AssistantAnswer(transcript, 0));
            Assert.Contains("status", provider.RequestBodies.Last().GetRawText());
            Assert.Contains("ok", provider.RequestBodies.Last().GetRawText());
            Assert.Contains("native mcp value", provider.RequestBodies.Last().GetRawText());
        }
        finally
        {
            await harness.DisposeAsync();
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", previousPluginsRoot);
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", previousApprovals);
            if (File.Exists(approvalsPath)) File.Delete(approvalsPath);
            await DeleteDirectoryWithRetryAsync(root);
        }
    }

    /// <summary>Deletes a temporary directory, retrying with an asynchronous backoff:
    /// the lock holder (watcher, exiting child) has no completion signal, so the
    /// retry waits by delay — asynchronously, never blocking a pool thread. Teardown gets
    /// its own budget, not the test token: after a timeout that token is canceled and
    /// would abort cleanup and leak the tree.</summary>
    private static Task DeleteDirectoryWithRetryAsync(string path) =>
        TempArea.DeleteAsync(path);

    [Fact(Timeout = 60_000)]
    public async Task SessionQueriesAreServedPerSessionWithLazyResolve()
    {
        await using var harness = await StartHostAsync(TestContext.Current.CancellationToken);
        using var client = harness.CreateClient();

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/v1/agent/capabilities", TestContext.Current.CancellationToken);
        Assert.True(capabilities.GetProperty("multiSession").GetBoolean());

        var bootId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        // Unknown sessions fail with not_found.
        var missing = await client.GetAsync(
            $"/v1/agent/sessions/{Guid.NewGuid():N}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // A stored session that is not the foreground is still served: it is
        // lazily resumed. Starting a new session moves the foreground alias.
        await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{bootId}/rename",
            new { title = "boot" },
            TestContext.Current.CancellationToken);
        await client.PostAsync("/v1/agent/sessions", null, TestContext.Current.CancellationToken);
        var foreground = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", TestContext.Current.CancellationToken);
        Assert.NotEqual(bootId, foreground.GetProperty("id").GetString());

        var transcript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{bootId}/transcript",
            TestContext.Current.CancellationToken);
        Assert.Equal(bootId, transcript.GetProperty("sessionId").GetString());
        Assert.Equal(0, transcript.GetProperty("turns").GetArrayLength());
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionsRunConcurrentlyAndCommandsStaySessionScoped()
    {
        // Two in-flight turns on two sessions must both commit (the old
        // single-active semantics busy-rejected the second submission).
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer, requestCount: 2),
            hanging: false);
        using var client = harness.CreateClient();

        var first = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        var second = await (await client.PostAsync("/v1/agent/sessions", null, TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var secondId = second.GetProperty("id").GetString()!;

        var firstTurn = harness.SubmitTurnAsync(first, "turn on first", TestContext.Current.CancellationToken);
        var secondTurn = harness.SubmitTurnAsync(secondId, "turn on second", TestContext.Current.CancellationToken);
        await Task.WhenAll(firstTurn, secondTurn);
        await WaitForTranscriptTurnsAsync(harness, first, minimumTurns: 1, TestContext.Current.CancellationToken);
        await WaitForTranscriptTurnsAsync(harness, secondId, minimumTurns: 1, TestContext.Current.CancellationToken);

        // A command cell answers with its own session: no re-pin happens.
        var command = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{first}/turns",
            new { text = "%session current" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, command.StatusCode);
        var answered = await command.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(first, answered.GetProperty("sessionId").GetString());
        Assert.Contains(first[..12], answered.GetProperty("markdown").GetString());

        // A session-switching command moves the foreground and the answer carries
        // the new session so the notebook re-pins.
        var switched = await client.PostAsJsonAsync(
            $"/v1/agent/sessions/{first}/turns",
            new { text = "%session new" },
            TestContext.Current.CancellationToken);
        var switchedBody = await switched.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.NotEqual(first, switchedBody.GetProperty("sessionId").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ObjectRouteNormalizesUppercaseIdsAndTypesInvalidIds()
    {
        // The object store (and the /v1/objects route) only exists when Agent persistence
        // is enabled; the transform turns it on for this host.
        await using var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: Answer),
            hanging: false,
            transformConfiguration: body => body.Replace(
                "\"Maieutics\": {",
                """
                "Maieutics": {
                    "Agent": { "Persistence": { "Enabled": true } },
                """,
                StringComparison.Ordinal));
        using var client = harness.CreateClient();

        // The route accepts uppercase hex but the content-addressed store is lowercase:
        // the id must be normalized instead of surfacing as an untyped 500.
        var payload = new byte[] { 1, 2, 3 };
        var sha256 = harness.ObjectStore.Ingest(new MemoryStream(payload)).Sha256;
        var served = await client.GetAsync($"/v1/objects/{sha256.ToUpperInvariant()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(payload, await served.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        // A well-formed but unknown id is a typed not_found, and a non-hex id is a typed
        // invalid_request — never an unhandled 500.
        var missing = await client.GetAsync($"/v1/objects/{new string('a', 63)}A", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var missingError = await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("not_found", missingError.GetProperty("code").GetString());

        var invalid = await client.GetAsync($"/v1/objects/{new string('z', 64)}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var invalidError = await invalid.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("invalid_request", invalidError.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ResponsesWebSearchStreamsTheSearchAndItsCitation()
    {
        var provider = new GatedModelProvider(ModelApiFlavor.Responses, ProviderGateMode.Scripted, webSearchFlow: true);
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null,
            transformConfiguration: body => DeclareEndpointCapability(
                body.Replace("ChatCompletions", "Responses"),
                provider.Endpoint,
                "WebSearch"));
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "search zhipu ai", TestContext.Current.CancellationToken);
            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            Assert.Contains("run.completed", frames.Select(frame => frame.GetProperty("type").GetString()));

            // The request declares the provider's web search tool; it is server-executed, so no
            // local function is registered for it.
            Assert.Contains("web_search", provider.RequestBodies.First().GetProperty("tools").EnumerateArray()
                .Where(tool => tool.TryGetProperty("type", out _))
                .Select(tool => tool.GetProperty("type").GetString()));

            // The canonical transcript records the cited answer.
            var transcript = (await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                TestContext.Current.CancellationToken)).GetRawText();
            Assert.Contains("Zhipu AI is a Chinese AI company.", transcript);
            Assert.Contains("https://example.com/zhipu", transcript);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ResponsesBuiltinCallsBeyondTheEndpointLimitFailTheTurn()
    {
        var provider = new GatedModelProvider(ModelApiFlavor.Responses, ProviderGateMode.Scripted, webSearchFlow: true, webSearchCalls: 2);
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null,
            transformConfiguration: body => DeclareEndpointCapabilityWithLimit(
                body.Replace("ChatCompletions", "Responses"),
                provider.Endpoint,
                "WebSearch",
                limit: 1));
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "search zhipu ai", TestContext.Current.CancellationToken);
            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.failed",
                TestContext.Current.CancellationToken);

            // The response surfaced two built-in searches against a per-request ceiling of one;
            // the OpenAI wire has no cap parameter, so the client enforces it and fails the turn.
            Assert.Equal("agent_tool_limit_exceeded", frames.Last().GetProperty("code").GetString());
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AnthropicWebSearchStreamsTheServerToolAndCommitsTheTranscript()
    {
        var provider = new GatedModelProvider(ModelApiFlavor.Anthropic, ProviderGateMode.Scripted, model: "claude-test", answer: "tool-backed answer", webSearchFlow: true);
        var config = AnthropicConfigTemplate.Replace("{{endpoint}}", provider.Endpoint.ToString());
        var harness = await FrontendHarness.StartAsync(
            TestContext.Current.CancellationToken, provider, hanging: false, configureBuilder: null,
            transformConfiguration: _ => DeclareEndpointCapability(config, provider.Endpoint, "WebSearch"));
        try
        {
            var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

            await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
            await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
            await harness.SubmitTurnAsync(sessionId, "search zhipu ai", TestContext.Current.CancellationToken);
            var frames = await events.CollectUntilAsync(
                frame => frame.GetProperty("type").GetString() == "run.status" &&
                         frame.GetProperty("state").GetString() == "idle",
                TestContext.Current.CancellationToken);

            Assert.Contains("run.completed", frames.Select(frame => frame.GetProperty("type").GetString()));

            // The request declares Anthropic's server tool by its versioned type; function tools
            // carry no type field, so the projection skips them.
            Assert.Contains("web_search_20250305", provider.RequestBodies.First().GetProperty("tools").EnumerateArray()
                .Where(tool => tool.TryGetProperty("type", out _))
                .Select(tool => tool.GetProperty("type").GetString()));

            var transcript = (await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                TestContext.Current.CancellationToken)).GetRawText();
            Assert.Contains("Zhipu AI is a Chinese AI company.", transcript);
            Assert.Contains("zhipu ai", transcript);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceOwnershipIsRecordedOnceListedAndInheritedByForks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);

        using (var capabilitiesResponse = await harness.Client.GetAsync("/v1/agent/capabilities", token))
        {
            capabilitiesResponse.EnsureSuccessStatusCode();
            var capabilities = await capabilitiesResponse.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(1, capabilities.GetProperty("workspaceOwnership").GetProperty("version").GetInt32());
        }

        using var legacyResponse = await harness.Client.PostAsync("/v1/agent/sessions", null, token);
        legacyResponse.EnsureSuccessStatusCode();
        var legacy = await legacyResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var legacyId = legacy.GetProperty("id").GetString();
        Assert.False(legacy.TryGetProperty("workspaceId", out _));
        using (var renameLegacy = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{legacyId}/rename",
            new { title = "Legacy unassigned" },
            token))
        {
            renameLegacy.EnsureSuccessStatusCode();
        }

        using var createdResponse = await harness.Client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { workspaceId = "file:///repos/alpha", workspaceLabel = "Alpha" },
            token);
        createdResponse.EnsureSuccessStatusCode();
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var createdId = created.GetProperty("id").GetString();
        Assert.Equal("file:///repos/alpha", created.GetProperty("workspaceId").GetString());
        Assert.Equal("Alpha", created.GetProperty("workspaceLabel").GetString());

        var listed = await harness.Client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/sessions?includeArchived=1",
            token);
        var rows = listed.EnumerateArray().ToArray();
        Assert.Contains(rows, row => row.GetProperty("id").GetString() == createdId &&
            row.GetProperty("workspaceId").GetString() == "file:///repos/alpha" &&
            row.GetProperty("workspaceLabel").GetString() == "Alpha");
        Assert.Contains(rows, row => row.GetProperty("id").GetString() == legacyId &&
            !row.TryGetProperty("workspaceId", out _));

        using var invalidCreate = await harness.Client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { workspaceId = "file:///repos/alpha" },
            token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCreate.StatusCode);

        using var forkResponse = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{createdId}/fork",
            new { seq = 0 },
            token);
        forkResponse.EnsureSuccessStatusCode();
        var fork = await forkResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var forkId = fork.GetProperty("id").GetString();
        using (var forkInfoResponse = await harness.Client.GetAsync(
            $"/v1/agent/sessions/{forkId}",
            token))
        {
            forkInfoResponse.EnsureSuccessStatusCode();
            var forkInfo = await forkInfoResponse.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("file:///repos/alpha", forkInfo.GetProperty("workspaceId").GetString());
            Assert.Equal("Alpha", forkInfo.GetProperty("workspaceLabel").GetString());
        }

        using var assignResponse = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{legacyId}/workspace",
            new { workspaceId = "file:///repos/alpha", workspaceLabel = "Alpha" },
            token);
        assignResponse.EnsureSuccessStatusCode();
        var assigned = await assignResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("file:///repos/alpha", assigned.GetProperty("workspaceId").GetString());
        Assert.Equal("Alpha", assigned.GetProperty("workspaceLabel").GetString());

        using var reassignedResponse = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{legacyId}/workspace",
            new { workspaceId = "file:///repos/beta", workspaceLabel = "Beta" },
            token);
        Assert.Equal(HttpStatusCode.Conflict, reassignedResponse.StatusCode);
        var reassigned = await reassignedResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("workspace_already_assigned", reassigned.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceOwnershipSeparatesWindowsAndReplacementInheritsDeleterWorkspace()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            answer: Answer);
        await using var harness = await FrontendHarness.StartAsync(token, provider, hanging: false);

        using var windowAResponse = await harness.Client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { workspaceId = "file:///team-a/app", workspaceLabel = "app" },
            token);
        windowAResponse.EnsureSuccessStatusCode();
        var windowASession = await windowAResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var windowAId = windowASession.GetProperty("id").GetString();

        using var windowBResponse = await harness.Client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { workspaceId = "file:///team-b/app", workspaceLabel = "app" },
            token);
        windowBResponse.EnsureSuccessStatusCode();
        var windowBSession = await windowBResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var windowBId = windowBSession.GetProperty("id").GetString();
        Assert.NotEqual(windowAId, windowBId);

        var listed = (await harness.Client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/sessions?includeArchived=1",
            token)).EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString() ?? "");
        Assert.Equal("file:///team-a/app", listed[windowAId ?? ""].GetProperty("workspaceId").GetString());
        Assert.Equal("file:///team-b/app", listed[windowBId ?? ""].GetProperty("workspaceId").GetString());
        Assert.Equal("app", listed[windowAId ?? ""].GetProperty("workspaceLabel").GetString());
        Assert.Equal("app", listed[windowBId ?? ""].GetProperty("workspaceLabel").GetString());

        using (var currentB = await harness.Client.GetAsync("/v1/agent/session", token))
        {
            currentB.EnsureSuccessStatusCode();
            var current = await currentB.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(windowBId, current.GetProperty("id").GetString());
            Assert.Equal("file:///team-b/app", current.GetProperty("workspaceId").GetString());
        }

        using (var resumeA = await harness.Client.PostAsync(
                   $"/v1/agent/sessions/{windowAId}/resume",
                   null,
                   token))
        {
            resumeA.EnsureSuccessStatusCode();
            var current = await resumeA.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(windowAId, current.GetProperty("id").GetString());
            Assert.Equal("file:///team-a/app", current.GetProperty("workspaceId").GetString());
        }

        using var deleteRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/v1/agent/sessions/{windowAId}");
        deleteRequest.Content = JsonContent.Create(new
        {
            workspaceId = "file:///team-a/app",
            workspaceLabel = "app"
        });
        using var deleteResponse = await harness.Client.SendAsync(deleteRequest, token);
        deleteResponse.EnsureSuccessStatusCode();
        var deleted = await deleteResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var replacement = deleted.GetProperty("session");
        var replacementId = replacement.GetProperty("id").GetString();
        Assert.NotEqual(windowAId, replacementId);
        Assert.Equal("file:///team-a/app", replacement.GetProperty("workspaceId").GetString());
        Assert.Equal("app", replacement.GetProperty("workspaceLabel").GetString());

        var afterDelete = (await harness.Client.GetFromJsonAsync<JsonElement>(
            "/v1/agent/sessions?includeArchived=1",
            token)).EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString() ?? "");
        Assert.Equal("file:///team-a/app",
            afterDelete[replacementId ?? ""].GetProperty("workspaceId").GetString());
        Assert.Equal("file:///team-b/app",
            afterDelete[windowBId ?? ""].GetProperty("workspaceId").GetString());
    }

    /// <summary>The harness points at a loopback endpoint, and an unknown endpoint is assumed to
    /// host nothing, so a test that needs a hosted capability declares it explicitly here.</summary>
    private static string DeclareEndpointCapability(string body, Uri endpoint, string capability)
    {
        var withoutTrailingSlash = endpoint.ToString().TrimEnd('/');
        // Anchor on the Maieutics section itself: the capability table sits beside Sources,
        // Profiles, and Model, so every template shape can carry it.
        return body.Replace(
            "\"Maieutics\": {",
            "\"Maieutics\": {\n            \"Endpoints\": [ { \"Url\": " +
            $"{JsonSerializer.Serialize(withoutTrailingSlash)}, \"Capabilities\": [ \"{capability}\" ] }} ],");
    }

    private static string DeclareEndpointCapabilityWithLimit(string body, Uri endpoint, string capability, int limit)
    {
        var withoutTrailingSlash = endpoint.ToString().TrimEnd('/');
        return body.Replace(
            "\"Maieutics\": {",
            "\"Maieutics\": {\n            \"Endpoints\": [ { \"Url\": " +
            $"{JsonSerializer.Serialize(withoutTrailingSlash)}, \"Capabilities\": [ \"{capability}\" ], " +
            $"\"Limits\": {{ \"MaxBuiltinToolCalls\": {limit} }} }} ],");
    }

    private static async Task<FrontendHarness> StartHostAsync(CancellationToken cancellationToken)
    {
        return await FrontendHarness.StartAsync(
            cancellationToken,
            new GatedModelProvider(
                ModelApiFlavor.ChatCompletions,
                ProviderGateMode.Scripted,
                answer: Answer),
            hanging: false);
    }

    private static async Task<FrontendHarness> StartHostWithHangingProviderAsync(
        CancellationToken cancellationToken)
    {
        return await FrontendHarness.StartAsync(
            cancellationToken,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Hanging, answer: "late"),
            hanging: true);
    }

    /// <summary>Boots the composition root in process with the frontend API enabled and a
    /// fake model provider. Shared with the comm-plane integration tests.</summary>
    internal sealed class FrontendHarness : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly IAsyncDisposable _provider;
        private readonly string _configurationFile;
        private readonly string _dataRoot;
        private readonly GatedModelProvider? _hangingProvider;

        private FrontendHarness(
            IHost host,
            IAsyncDisposable provider,
            string configurationFile,
            string dataRoot,
            string discoveryPath,
            JsonElement discovery,
            bool hanging)
        {
            _host = host;
            _provider = provider;
            _configurationFile = configurationFile;
            _dataRoot = dataRoot;
            _hangingProvider = hanging ? (GatedModelProvider)provider : null;
            DiscoveryPath = discoveryPath;
            Discovery = discovery;
            Client = CreateClient();
        }

        public string DiscoveryPath { get; }

        internal BrowserFrontend Browser => _host.Services.GetRequiredService<BrowserFrontend>();

        public string ConfigurationFile => _configurationFile;

        public JsonElement Discovery { get; }

        public HttpClient Client { get; }

        public string Url => Discovery.GetProperty("url").GetString()!;

        public string Token => Discovery.GetProperty("token").GetString()!;

        /// <summary>The content-addressed object store backing <c>/v1/objects</c>, so tests
        /// can ingest real objects without driving a full turn.</summary>
        public ObjectStore ObjectStore =>
            _host.Services.GetRequiredService<ObjectStore>();

        public static async Task<FrontendHarness> StartAsync(
            CancellationToken cancellationToken,
            IAsyncDisposable provider,
            bool hanging,
            Action<WebApplicationBuilder>? configureBuilder = null,
            string model = "test-model",
            Func<string, string>? transformConfiguration = null,
            string[]? extraArguments = null,
            string? workspacePermissions = null)
        {
            var configurationFile = Path.Combine(
                Path.GetTempPath(),
                $"maieutics-frontend-config-{Guid.NewGuid():N}.json");
            // The model and provider endpoint live in the configuration file (not the CLI or
            // in-memory configuration) so the hot-reload test can rewrite them.
            var endpoint = (provider as GatedModelProvider)?.Endpoint.ToString() ?? string.Empty;
            var configurationFileBody = ConfigurationTemplate
                .Replace("{{model}}", model)
                .Replace("{{endpoint}}", endpoint);
            if (transformConfiguration is not null)
            {
                // A named Sources/Profiles configuration cannot carry the legacy Model
                // section; the transform rewrites the file for those scenarios.
                configurationFileBody = transformConfiguration(configurationFileBody);
            }

            await File.WriteAllTextAsync(configurationFile, configurationFileBody, cancellationToken);
            if (workspacePermissions is not null)
                await File.WriteAllTextAsync(
                    Path.Combine(Path.GetDirectoryName(configurationFile)!, "permissions.json"),
                    workspacePermissions,
                    cancellationToken);
            var discoveryPath = Path.Combine(
                Path.GetTempPath(),
                $"maieutics-frontend-discovery-{Guid.NewGuid():N}.json");

            // Select the temporary data root before host construction creates any storage.
            var dataRoot = Path.Combine(
                Path.GetTempPath(),
                $"maieutics-frontend-data-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataRoot);
            var host = MaieuticsHost.CreateApplication(
            [
                "--config", configurationFile,
                "--frontend-discovery", discoveryPath,
                "--Maieutics:DataRoot", dataRoot,
                .. extraArguments ?? []
            ], builder =>
            {
                // Existing fixtures script conversation calls only; title behavior has its own coverage.
                builder.Configuration["Maieutics:Agent:AutoTitle"] = "false";
                configureBuilder?.Invoke(builder);
            });
            await host.StartAsync(cancellationToken);

            // The host publishes the discovery file after Kestrel binds; a file that exists
            // but cannot be opened yet (Windows scanner lock on the fresh rename) is retried
            // rather than surfaced as an IOException at the readiness probe.
            var discoveryElement = await FrontendDiscoveryFile.ReadAsync(
                discoveryPath,
                TimeSpan.FromSeconds(20),
                cancellationToken);

            return new FrontendHarness(
                host,
                provider,
                configurationFile,
                dataRoot,
                discoveryPath,
                discoveryElement,
                hanging);
        }

        /// <summary>Registers the test process as the owning peer of a session so a raw
        /// child socket stub can pass the /comm handshake.</summary>
        public void RegisterControlPeer(string sessionId) =>
            _host.Services.GetRequiredService<ReplControlSessionRegistry>()
                .Register(Environment.ProcessId, sessionId);

        /// <summary>The live frontend session service, for direct service-level tests
        /// that need precise control over inputs such as cancellation tokens.</summary>
        public FrontendSessionService SessionService =>
            _host.Services.GetRequiredService<FrontendSessionService>();

        internal WorkspaceEditFunctions WorkspaceEdits => _host.Services.GetRequiredService<WorkspaceEditFunctions>();
        internal SessionWorkspaceRouter Workspaces => _host.Services.GetRequiredService<SessionWorkspaceRouter>();
        internal WorkspaceRegistry WorkspaceRegistry => _host.Services.GetRequiredService<WorkspaceRegistry>();
        internal WorkspaceSkillCatalogRegistry SkillCatalogs => _host.Services.GetRequiredService<WorkspaceSkillCatalogRegistry>();
        internal PermissionOverrideRegistry PermissionOverrides => _host.Services.GetRequiredService<PermissionOverrideRegistry>();
        internal string FamiliesRoot => _host.Services.GetRequiredService<IAgentFamiliesRootPath>().AgentFamiliesRoot;

        internal PluginHostManager PluginHosts => _host.Services.GetRequiredService<PluginHostManager>();

        internal AgentRequestRegistry InputRequests => _host.Services.GetRequiredService<AgentRequestRegistry>();

        internal AgentToolApprovalMemory ApprovalMemory =>
            _host.Services.GetRequiredService<AgentToolApprovalMemory>();

        internal IProcessExecutionApproval ProcessApproval =>
            _host.Services.GetRequiredService<FrontendToolApprovalPresenter>();

        internal FrontendOutputRenderer OutputRenderer =>
            _host.Services.GetRequiredService<FrontendOutputRenderer>();

        /// <summary>The live session manager, so tests can observe eviction-pin state
        /// that the server-side turn queue drives (ADR 0025).</summary>
        public MaieuticsAgentSessionManager SessionManager =>
            _host.Services.GetRequiredService<MaieuticsAgentSessionManager>();

        /// <summary>The live turn queue, so tests can arm its worker seams (the
        /// queue.updated liveness contract, ADR 0025).</summary>
        public FrontendTurnQueue TurnQueue =>
            _host.Services.GetRequiredService<FrontendTurnQueue>();

        /// <summary>The live runtime configuration, so tests can await hot-reload completion
        /// (each completed reload swaps a fresh completion task) instead of polling the
        /// status surface.</summary>
        public MaieuticsRuntimeConfiguration RuntimeConfiguration =>
            _host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();

        public MaieuticsModelCatalog ModelCatalog =>
            _host.Services.GetRequiredService<MaieuticsModelCatalog>();

        public MaieuticsConfigurationReloader ConfigurationReloader =>
            _host.Services.GetRequiredService<MaieuticsConfigurationReloader>();

        /// <summary>The IDE request registry, so endpoint tests can place pending requests
        /// and complete them through the real answer route (ADR 0042).</summary>
        public IdeRequestRegistry IdeRequests =>
            _host.Services.GetRequiredService<IdeRequestRegistry>();

        /// <summary>The live comm router, so tests can await a session plane's live-set
        /// transitions instead of probing with throwaway hello reads.</summary>
        public FrontendCommRouter CommRouter =>
            _host.Services.GetRequiredService<FrontendCommRouter>();

        /// <summary>The live IDE announcement gate, so tests observe the per-socket
        /// capability lifecycle without driving a run.</summary>
        public IIdeFrontendGate IdeGate =>
            _host.Services.GetRequiredService<IIdeFrontendGate>();

        /// <summary>Waits for the session's announcing sockets to lapse (the last one
        /// withdrawing is the completion). Capture the task before closing the socket:
        /// the underlying signal is re-armed by the next announce.</summary>
        public Task IdeLapsedAsync(string sessionId)
        {
            return ((FrontendIdeSockets)IdeGate).Lapsed(sessionId);
        }

        /// <summary>Attaches a test presentation target to the live REPL presentation
        /// router so tests can drive stdin-style input requests against the real
        /// input-answer endpoint.</summary>
        public FrontendDenoReplPresentationRouter.FrontendPresentationScope AttachPresentation(
            string sessionId,
            IFrontendPresentationTarget target)
        {
            return _host.Services.GetRequiredService<FrontendDenoReplPresentationRouter>()
                .Attach(new AgentSessionId(Guid.ParseExact(sessionId, "N")), target);
        }

        /// <summary>The control host address (the Unix socket path on Unix).</summary>
        public string ControlAddress =>
            _host.Services.GetRequiredService<ReplControlHost>().ControlAddress;

        public HttpClient CreateClient(string? token = null)
        {
            var client = new HttpClient { BaseAddress = new Uri(Url) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token ?? Token);
            return client;
        }

        public async Task<string> GetSessionIdAsync(CancellationToken cancellationToken)
        {
            var session = await Client.GetFromJsonAsync<JsonElement>("/v1/agent/session", cancellationToken)
                ;
            return session.GetProperty("id").GetString()!;
        }

        public async Task<string> SubmitTurnAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken)
        {
            using var response = await Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/turns",
                new { text },
                cancellationToken);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)
                ;
            return body.GetProperty("runId").GetString()!;
        }

        public async Task<FrontendEventsConnection> OpenEventsAsync(
            string sessionId,
            CancellationToken cancellationToken,
            long sinceSequence = 0,
            bool announceIde = false,
            string? resumeRunId = null,
            bool announceInputs = false)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
            var ide = announceIde ? "&ide=1" : string.Empty;
            var inputs = announceInputs ? "&inputRequests=1" : string.Empty;
            var resume = resumeRunId is null ? string.Empty : $"&resumeRunId={resumeRunId}";
            await socket.ConnectAsync(
                new Uri(
                    $"{Url.Replace("http://", "ws://")}/v1/agent/sessions/{sessionId}/events?sinceSequence={sinceSequence}{ide}{resume}{inputs}"),
                cancellationToken);
            return new FrontendEventsConnection(socket);
        }

        public void ReleaseProvider() => _hangingProvider?.Release();

        public async Task WaitForTurnCommittedAsync(
            string sessionId,
            CancellationToken cancellationToken,
            string? runId = null)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(20));

            // Completion-driven: the run's settlement is the completion notification for
            // "the turn finished", and the transcript commit precedes it — CommitTurn
            // appends the turn before the run result exists, and the pump settles after
            // the terminal frame. With a runId the harness awaits that run's settlement;
            // without one (or when the run was evicted), the session's latest run's
            // settlement stands in. The transcript REST read then verifies the commit; a
            // settled run that still reads empty can never commit, so the failure names
            // itself instead of retrying into a bare cancellation.
            FrontendRunStream? settledStream = null;
            if (runId is not null && SessionService.TryGetRun(runId, out var stream) && stream is not null)
            {
                await stream.Settled.WaitAsync(wait.Token);
                settledStream = stream;
            }
            else if (Guid.TryParseExact(sessionId, "N", out var parsed) &&
                     SessionService.TryGetLatestRun(
                         new AgentSessionId(parsed),
                         out var latest) &&
                     latest is not null)
            {
                await latest.Settled.WaitAsync(wait.Token);
                settledStream = latest;
            }

            var transcript = await Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                wait.Token);
            if (transcript.GetProperty("turns").GetArrayLength() > 0) return;

            var confirmation = await Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript",
                wait.Token);
            if (confirmation.GetProperty("turns").GetArrayLength() > 0) return;

            var retained = settledStream is not null
                ? string.Join(" | ", settledStream.DescribeFrames())
                : "(evicted)";
            var providerState = _hangingProvider?.DescribeState() ?? "(none)";
            throw new InvalidOperationException(
                $"The turn of session {sessionId} never appeared in the transcript after its run "
                + $"settled; the turn can never appear. transcript={confirmation.GetRawText()} "
                + $"provider={providerState} frames=[{retained}]");
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Close fake provider streams before joining host services. A parked model
            // response must never depend on the host finishing disposal to be released.
            await _provider.DisposeAsync();
            try
            {
                await _host.StopAsync(cleanup.Token);
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
            }

            await ((IAsyncDisposable)_host).DisposeAsync();
            try
            {
                await TempArea.DeleteAsync(_dataRoot, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                // A store connection can hold the directory briefly on Windows; the shared
                // retry rides that out, and a leftover temp directory must not mask the
                // test result.
            }
            try
            {
                File.Delete(_configurationFile);
            }
            catch (IOException)
            {
                // The reload file watcher can hold the config file briefly on
                // Windows; a leftover temp file must not mask the test result.
            }
        }
    }

    internal sealed class FrontendEventsConnection(ClientWebSocket socket) : IAsyncDisposable
    {
        public async ValueTask<JsonElement> ReceiveFrameAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            while (true)
            {
                var segment = new ArraySegment<byte>(buffer);
                var result = await socket.ReceiveAsync(segment, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("The events socket closed unexpectedly.");

                message.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }

            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
            return document.RootElement.Clone();
        }

        public async Task<IReadOnlyList<JsonElement>> CollectUntilAsync(
            Func<JsonElement, bool> until,
            CancellationToken cancellationToken)
        {
            var frames = new List<JsonElement>();
            while (true)
            {
                var frame = await ReceiveFrameAsync(cancellationToken);
                frames.Add(frame);
                if (until(frame)) return frames;
            }
        }

        public async ValueTask DisposeAsync()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "test done",
                        cleanup.Token);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
            {
            }
            finally
            {
                socket.Dispose();
            }
        }
    }

    /// <summary>Records the presentation frames a test publishes through the live
    /// REPL presentation router.</summary>
    private sealed class FakePresentationTarget : IFrontendPresentationTarget
    {
        public List<(string Type, string? DisplayId, JsonElement Data)> Published { get; } = [];

        public void PublishPresentation(
            string type,
            string? displayId,
            JsonElement data,
            CancellationToken cancellationToken)
        {
            Published.Add((type, displayId, data.Clone()));
        }
    }
}
