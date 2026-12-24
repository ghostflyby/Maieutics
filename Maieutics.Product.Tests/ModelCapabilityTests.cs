using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Maieutics.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class ModelCapabilityTests
{
    [Fact(Timeout = 60_000)]
    public async Task StreamingCompletionRecordsGatesAndTruncatesTheBoundedResponse()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new RecordingModelClient();
        client.Stream = _ => Text(new string('x', 33_000));
        await using var fixture = await RuntimeFixture.CreateAsync(client, token);
        var runtime = fixture.Runtime;
        var profiles = LeaseTrackingRunProfileProvider.Create(fixture.RunProfiles, out var tracker);
        var capabilities = new PluginModelCapabilities(() => runtime, () => profiles);
        using var transcriptClient = new ScriptedChatClient(
            (_, _) => Text("stored answer"));
        var session = new AgentSession(transcriptClient);
        await using (var run = await session.StartTurnAsync(
                         AgentTurn.FromText("stored question"), token))
        {
            await foreach (var _ in run.Events.WithCancellation(token)) { }
            await run.Completion.WaitAsync(token);
        }
        var before = session.GetTranscriptSnapshot();

        var result = await capabilities.ExecuteAsync("plugin-1",
            JsonSerializer.SerializeToElement(new
            {
                input = "hello",
                systemPrompt = "be brief",
                maxOutputTokens = 5_000
            }),
            token);

        Assert.Equal("model-1", result.GetProperty("modelId").GetString());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var text = result.GetProperty("text").GetString() ?? string.Empty;
        Assert.Equal(32_768, text.Length);
        Assert.EndsWith("…", text);
        var options = Assert.Single(client.Options);
        Assert.Same(ChatToolMode.None, options?.ToolMode);
        Assert.Equal(64, options?.MaxOutputTokens);
        Assert.Equal("be brief", options?.Instructions);
        Assert.Equal("hello", Assert.Single(Assert.Single(client.Requests)).Text);
        Assert.True(Assert.Single(tracker.Leases).Disposed);
        var after = session.GetTranscriptSnapshot();
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Turns.Length, after.Turns.Length);
        Assert.Equal(before.Turns[0].RunId, after.Turns[0].RunId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentCallsRespectThePerPluginLimitAndRecover()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async IAsyncEnumerable<ChatResponseUpdate> Stream(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        var client = new RecordingModelClient { Stream = Stream };
        await using var fixture = await RuntimeFixture.CreateAsync(client, token);
        var runtime = fixture.Runtime;
        var profiles = LeaseTrackingRunProfileProvider.Create(fixture.RunProfiles, out var tracker);
        var capabilities = new PluginModelCapabilities(() => runtime, () => profiles);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });

        var first = capabilities.ExecuteAsync("plugin-1", request, token);
        await entered.Task.WaitAsync(token);
        var limited = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1", request, token));
        Assert.Equal("model_rate_limited", limited.Code);
        release.TrySetResult();
        Assert.Equal("ok", (await first).GetProperty("text").GetString());
        Assert.Equal("ok", (await capabilities.ExecuteAsync("plugin-1", request, token))
            .GetProperty("text").GetString());
        var leases = tracker.Leases;
        Assert.Equal(2, leases.Count);
        Assert.All(leases, static lease => Assert.True(lease.Disposed));
    }

    [Fact(Timeout = 60_000)]
    public async Task CallerCancellationPropagatesAndReleasesTheInFlightSlot()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ChatResponseUpdate> Blocked(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        var client = new RecordingModelClient
        {
            Stream = Blocked
        };
        await using var fixture = await RuntimeFixture.CreateAsync(client, token);
        var runtime = fixture.Runtime;
        var profiles = LeaseTrackingRunProfileProvider.Create(fixture.RunProfiles, out var tracker);
        var capabilities = new PluginModelCapabilities(() => runtime, () => profiles);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = capabilities.ExecuteAsync("plugin-1", request, cancellation.Token);
        await entered.Task.WaitAsync(token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(Assert.Single(tracker.Leases).Disposed);
        client.Stream = _ => Text("ok");
        Assert.Equal("ok", (await capabilities.ExecuteAsync("plugin-1", request, token))
            .GetProperty("text").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ProviderTimeoutUsesTheTypedErrorAndReleasesTheInFlightSlot()
    {
        var token = TestContext.Current.CancellationToken;
        async IAsyncEnumerable<ChatResponseUpdate> Blocked(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        var client = new RecordingModelClient
        {
            Stream = Blocked
        };
        await using var fixture = await RuntimeFixture.CreateAsync(client, token, timeoutSeconds: 1);
        var runtime = fixture.Runtime;
        var profiles = LeaseTrackingRunProfileProvider.Create(fixture.RunProfiles, out var tracker);
        var capabilities = new PluginModelCapabilities(() => runtime, () => profiles);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });

        var timeout = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1", request, token));
        Assert.Equal("model_timeout", timeout.Code);
        Assert.True(Assert.Single(tracker.Leases).Disposed);
        client.Stream = _ => Text("ok");
        Assert.Equal("ok", (await capabilities.ExecuteAsync("plugin-1", request, token))
            .GetProperty("text").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ProviderFailureDisposesTheLease()
    {
        var token = TestContext.Current.CancellationToken;
        async IAsyncEnumerable<ChatResponseUpdate> Failure()
        {
            await Task.Yield();
            var fail = true;
            if (fail) throw new InvalidOperationException("provider failed");
            yield break;
        }

        var client = new RecordingModelClient { Stream = _ => Failure() };
        await using var fixture = await RuntimeFixture.CreateAsync(client, token);
        var runtime = fixture.Runtime;
        var profiles = LeaseTrackingRunProfileProvider.Create(fixture.RunProfiles, out var tracker);
        var capabilities = new PluginModelCapabilities(() => runtime, () => profiles);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });

        var failure = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1", request, token));
        Assert.Equal("model_unavailable", failure.Code);
        Assert.True(Assert.Single(tracker.Leases).Disposed);
    }

    [Fact(Timeout = 120_000)]
    public async Task BuiltInSessionTitleUsesModelCompleteThroughARealHost()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new RecordingModelClient { Stream = _ => Text("Generated title") };
        await using var fixture = await RealHostFixture.CreateAsync(client, token);

        var result = await fixture.PluginHosts.GetSessionTitleAsync(
            new SessionTitleContext("initial request", "final answer", null, "primary"),
            "builtin:session-title",
            null,
            token);

        Assert.True(result.Executed);
        Assert.Equal("Generated title", result.Title);
        var request = Assert.Single(client.Options);
        Assert.Same(ChatToolMode.None, request?.ToolMode);
        Assert.Contains("final answer", Assert.Single(Assert.Single(client.Requests)).Text);
    }

    [Fact(Timeout = 120_000)]
    public async Task BuiltInSessionTitleTimeoutDeclinesThroughARealHost()
    {
        var token = TestContext.Current.CancellationToken;
        async IAsyncEnumerable<ChatResponseUpdate> Blocked(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        var client = new RecordingModelClient { Stream = Blocked };
        await using var fixture = await RealHostFixture.CreateAsync(client, token, timeoutSeconds: 1);

        var result = await fixture.PluginHosts.GetSessionTitleAsync(
            new SessionTitleContext("initial request", "final answer", null, "primary"),
            "builtin:session-title",
            null,
            token);

        Assert.True(result.Executed);
        Assert.Null(result.Title);
        Assert.False(result.TimedOut);
        Assert.Single(client.Requests);
    }

    [Fact(Timeout = 120_000)]
    public async Task DisabledBuiltInCompactionFallsBackToDefaultInstructions()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new RecordingModelClient
        {
            Stream = _ => Text("turn answer"),
            Response = static (_, _, _) => Task.FromResult(
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary")))
        };
        await using var fixture = await RealHostFixture.CreateAsync(
            client, token, disableBuiltInCompanions: true);
        Assert.Empty(await fixture.PluginHosts.GetCompactionPromptsAsync(
            new CompactionPromptContext(null, "auto", 2, 1, 1, 512), null, token));
        fixture.PluginHosts.SetContributionsEnabled(false);
        Assert.Empty(await fixture.PluginHosts.GetCompactionPromptsAsync(
            new CompactionPromptContext(null, "auto", 2, 1, 1, 512), null, token));
        var orchestrator = new CompactionPromptOrchestrator(
            new PluginCompactionPromptSource(fixture.PluginHosts), fixture.Runtime);
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                CompactionRetainTurns = 1,
                ComposeCompactionInstructions = async (request, cancellationToken) =>
                    await orchestrator.ComposeAsync(
                        new CompactionPromptContext(
                            null,
                            request.Trigger,
                            request.TurnCount,
                            request.CutoffTurns,
                            request.RetainedTurns,
                            request.MaxSummaryCharacters),
                        null,
                        cancellationToken)
            });
        for (var index = 0; index < 2; index++)
        {
            await using var run = await session.StartTurnAsync(
                AgentTurn.FromText($"turn {index}"), token);
            await foreach (var _ in run.Events.WithCancellation(token)) { }
            await run.Completion.WaitAsync(token);
        }

        var result = await session.CompactHistoryAsync("auto", token);

        Assert.Equal(1, result.SummarizedTurns);
        var options = Assert.Single(client.ResponseOptions);
        Assert.Contains(
            "You compress an ongoing coding-assistant conversation", options?.Instructions ?? "");
    }

    [Fact(Timeout = 120_000)]
    public async Task DisabledBuiltInSessionTitleFallsBackToCSharpThroughRealHost()
    {
        var token = TestContext.Current.CancellationToken;
        var replies = 0;
        var client = new RecordingModelClient
        {
            Stream = _ => Text(Interlocked.Increment(ref replies) == 1
                ? "answer"
                : "C# fallback title")
        };
        await using var fixture = await RealHostFixture.CreateAsync(
            client, token, disableBuiltInCompanions: true);
        var disabled = await fixture.PluginHosts.GetSessionTitleAsync(
            new SessionTitleContext("initial request", "final answer", null),
            "builtin:session-title",
            null,
            token);
        Assert.False(disabled.Executed);
        fixture.PluginHosts.SetContributionsEnabled(false);
        var unavailable = await fixture.PluginHosts.GetSessionTitleAsync(
            new SessionTitleContext("initial request", "final answer", null),
            "builtin:session-title",
            null,
            token);
        Assert.False(unavailable.Executed);

        await using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(client), null, null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            runtimeConfiguration: fixture.Runtime,
            titleMode: "auto",
            systemPrompts: new PluginSystemPromptSource(fixture.PluginHosts),
            sessionTitles: new PluginSessionTitleSource(fixture.PluginHosts));
        await using (var run = await manager.Resolve(manager.Id).StartTurnAsync(
                         AgentTurn.FromText("initial request"), token))
        {
            await foreach (var _ in run.Events.WithCancellation(token)) { }
            await run.Completion.WaitAsync(token);
        }
        await manager.Titles.WaitForIdleAsync(token);

        Assert.Equal("C# fallback title", manager.GetTitleState(manager.Id).Title);
        Assert.Equal(2, client.Requests.Count);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Text(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed class RecordingModelClient : IChatClient
    {
        private readonly Lock _gate = new();
        private readonly List<ChatOptions?> _options = [];
        private readonly List<ChatOptions?> _responseOptions = [];
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];

        internal Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> Stream { get; set; } =
            static _ => Text("ok");

        internal Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>?
            Response
        { get; set; }

        internal IReadOnlyList<ChatOptions?> Options
        {
            get { lock (_gate) return [.. _options]; }
        }

        internal IReadOnlyList<IReadOnlyList<ChatMessage>> Requests
        {
            get { lock (_gate) return [.. _requests]; }
        }

        internal IReadOnlyList<ChatOptions?> ResponseOptions
        {
            get { lock (_gate) return [.. _responseOptions]; }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            lock (_gate) _responseOptions.Add(options);
            return Response is { } response
                ? response(messages.ToArray(), options, cancellationToken)
                : Task.FromException<ChatResponse>(new NotSupportedException());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _options.Add(options);
                _requests.Add(messages.Select(static message => message.Clone()).ToArray());
            }

            return Stream(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FixedModelClientFactory(IChatClient client) : IConfiguredChatClientFactory
    {
        public string ProviderName => "Fake";

        public IConfiguredChatClientSource BindSource(
            string sourceId,
            IConfigurationSection configuration) => new Source(client);

        private sealed class Source(IChatClient client) : IConfiguredChatClientSource
        {
            public string ProviderName => "Fake";
            public object ClientGenerationKey { get; } = new();
            public AgentModelCapabilities Capabilities =>
                AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;
            public Uri? EndpointUri => null;
            public string? Vendor => null;
            public IReadOnlyList<string> FormatCapabilities => [];
            public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities) => client;
        }
    }

    private class LeaseTrackingRunProfileProvider : DispatchProxy
    {
        private readonly Lock _gate = new();
        private readonly List<TrackingLease> _leases = [];
        private IMaieuticsRunProfileProvider? _inner;

        internal IReadOnlyList<TrackingLease> Leases
        {
            get { lock (_gate) return [.. _leases]; }
        }

        internal static IMaieuticsRunProfileProvider Create(
            IMaieuticsRunProfileProvider inner,
            out LeaseTrackingRunProfileProvider tracker)
        {
            var proxy = DispatchProxy.Create<IMaieuticsRunProfileProvider, LeaseTrackingRunProfileProvider>();
            tracker = Assert.IsAssignableFrom<LeaseTrackingRunProfileProvider>(proxy);
            tracker._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _inner is not { } inner)
                throw new InvalidOperationException("The lease-tracking profile provider is not initialized.");
            if (targetMethod.Name == nameof(IAgentRunProfileProvider.AcquireAsync))
            {
                var callToken = args is [CancellationToken token] ? token : default;
                return TrackAsync(inner.AcquireAsync(callToken));
            }

            if (targetMethod.Name == nameof(IMaieuticsRunProfileProvider.AcquireProfileAsync) &&
                args is [string profileId, CancellationToken profileToken])
            {
                return TrackProfileAsync(inner.AcquireProfileAsync(profileId, profileToken));
            }

            return targetMethod.Invoke(inner, args);
        }

        private async Task<IAgentRunProfileLease> TrackAsync(Task<IAgentRunProfileLease> pending)
        {
            var lease = new TrackingLease(await pending.ConfigureAwait(false));
            lock (_gate) _leases.Add(lease);
            return lease;
        }

        private async Task<IAgentRunProfileLease?> TrackProfileAsync(
            Task<IAgentRunProfileLease?> pending)
        {
            if (await pending.ConfigureAwait(false) is not { } inner) return null;
            var lease = new TrackingLease(inner);
            lock (_gate) _leases.Add(lease);
            return lease;
        }
    }

    private sealed class TrackingLease(IAgentRunProfileLease inner) : IAgentRunProfileLease
    {
        private int _disposed;

        internal bool Disposed => Volatile.Read(ref _disposed) != 0;

        public AgentRunProfile Profile => inner.Profile;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<string> WriteConfigurationAsync(
        TempArea area,
        int timeoutSeconds,
        bool disableBuiltInCompanions,
        CancellationToken cancellationToken)
    {
        var companionConfiguration = disableBuiltInCompanions
            ? """
              ,
              "Compaction": { "Contributors": { "builtin:compaction": { "Enabled": false } } },
              "Prompts": { "Contributors": { "builtin:session-title": { "Enabled": false } } }
              """
            : string.Empty;
        var configurationFile = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(
            configurationFile,
            $$"""
            {
              "Maieutics": {
                "DefaultProfile": "primary",
                "Sources": { "fake": { "Provider": "Fake", "Revision": "1" } },
                "Profiles": { "primary": { "Source": "fake", "Model": "model-1" } },
                "Plugins": { "ModelComplete": {
                  "MaxConcurrentPerPlugin": 1,
                  "MaxOutputTokens": 64,
                  "TimeoutSeconds": {{timeoutSeconds}}
                } }{{companionConfiguration}}
              }
            }
            """,
            cancellationToken);
        return configurationFile;
    }

    private sealed class RuntimeFixture(
        IAsyncDisposable host,
        TempArea area,
        MaieuticsRuntimeConfiguration runtime,
        IMaieuticsRunProfileProvider runProfiles) : IAsyncDisposable
    {
        internal MaieuticsRuntimeConfiguration Runtime { get; } = runtime;
        internal IMaieuticsRunProfileProvider RunProfiles { get; } = runProfiles;

        internal static async Task<RuntimeFixture> CreateAsync(
            IChatClient client,
            CancellationToken cancellationToken,
            int timeoutSeconds = 20)
        {
            var area = TempArea.Create("model-capability");
            try
            {
                var configurationFile = await WriteConfigurationAsync(
                    area, timeoutSeconds, false, cancellationToken);
                var builder = TestMaieuticsHost.CreateApplicationBuilder(
                    ["--config", configurationFile]);
                builder.Services.RemoveAll<IConfiguredChatClientFactory>();
                builder.Services.AddSingleton<IConfiguredChatClientFactory>(
                    new FixedModelClientFactory(client));
                var host = builder.Build();
                try
                {
                    var runtime = host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
                    var reloader = host.Services.GetRequiredService<MaieuticsConfigurationReloader>();
                    var runProfiles = host.Services.GetRequiredService<IMaieuticsRunProfileProvider>();
                    var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
                    pluginHosts.SetContributionsEnabled(false);
                    await reloader.InitializeAsync(cancellationToken);
                    return new RuntimeFixture(host, area, runtime, runProfiles);
                }
                catch
                {
                    await host.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                await area.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await area.DisposeAsync();
        }
    }

    private sealed class RealHostFixture(
        IAsyncDisposable host,
        TempArea area,
        MaieuticsRuntimeConfiguration runtime,
        PluginHostManager pluginHosts) : IAsyncDisposable
    {
        internal MaieuticsRuntimeConfiguration Runtime { get; } = runtime;
        internal PluginHostManager PluginHosts { get; } = pluginHosts;

        internal static async Task<RealHostFixture> CreateAsync(
            IChatClient client,
            CancellationToken cancellationToken,
            int timeoutSeconds = 20,
            bool disableBuiltInCompanions = false)
        {
            var area = TempArea.Create("model-capability-host");
            try
            {
                var configurationFile = await WriteConfigurationAsync(
                    area, timeoutSeconds, disableBuiltInCompanions, cancellationToken);
                var workspaceRoot = Path.Combine(area.Path, "workspace");
                Directory.CreateDirectory(workspaceRoot);
                var host = MaieuticsHost.CreateApplication(
                    [
                        "--config", configurationFile,
                        "--Maieutics:DataRoot", Path.Combine(area.Path, "data"),
                        "--workspace", workspaceRoot
                    ],
                    builder =>
                    {
                        builder.Services.RemoveAll<IConfiguredChatClientFactory>();
                        builder.Services.AddSingleton<IConfiguredChatClientFactory>(
                            new FixedModelClientFactory(client));
                    });
                try
                {
                    await host.StartAsync(cancellationToken);
                    var runtime = host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
                    var reloader = host.Services.GetRequiredService<MaieuticsConfigurationReloader>();
                    var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
                    await pluginHosts.WaitUntilReadyAsync(cancellationToken);
                    await reloader.InitializeAsync(cancellationToken);
                    return new RealHostFixture(host, area, runtime, pluginHosts);
                }
                catch
                {
                    await host.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                await area.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await area.DisposeAsync();
        }
    }
}
