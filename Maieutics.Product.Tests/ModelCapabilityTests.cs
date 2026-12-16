using System.Runtime.CompilerServices;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maieutics.Product.Tests;

public sealed class ModelCapabilityTests
{
    [Fact(Timeout = 60_000)]
    public async Task StreamingCompletionRecordsGatesAndTruncatesTheBoundedResponse()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real plugin host attaches over a Unix-socket control channel.");
        var token = TestContext.Current.CancellationToken;
        var client = new RecordingModelClient();
        client.Stream = _ => Text(new string('x', 33_000));
        await using var fixture = await ModelFixture.CreateAsync(client, token);
        var capabilities = new PluginModelCapabilities(() => fixture.Runtime);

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
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentCallsRespectThePerPluginLimitAndRecover()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real plugin host attaches over a Unix-socket control channel.");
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
        await using var fixture = await ModelFixture.CreateAsync(client, token);
        var capabilities = new PluginModelCapabilities(() => fixture.Runtime);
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
    }

    [Fact(Timeout = 60_000)]
    public async Task CallerCancellationPropagatesAndReleasesTheInFlightSlot()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real plugin host attaches over a Unix-socket control channel.");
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
        await using var fixture = await ModelFixture.CreateAsync(client, token);
        var capabilities = new PluginModelCapabilities(() => fixture.Runtime);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = capabilities.ExecuteAsync("plugin-1", request, cancellation.Token);
        await entered.Task.WaitAsync(token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        client.Stream = _ => Text("ok");
        Assert.Equal("ok", (await capabilities.ExecuteAsync("plugin-1", request, token))
            .GetProperty("text").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ProviderTimeoutUsesTheTypedErrorAndReleasesTheInFlightSlot()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real plugin host attaches over a Unix-socket control channel.");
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
        await using var fixture = await ModelFixture.CreateAsync(client, token, timeoutSeconds: 1);
        var capabilities = new PluginModelCapabilities(() => fixture.Runtime);
        var request = JsonSerializer.SerializeToElement(new { input = "hello" });

        var timeout = await Assert.ThrowsAsync<PluginCapabilityException>(() =>
            capabilities.ExecuteAsync("plugin-1", request, token));
        Assert.Equal("model_timeout", timeout.Code);
        client.Stream = _ => Text("ok");
        Assert.Equal("ok", (await capabilities.ExecuteAsync("plugin-1", request, token))
            .GetProperty("text").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task BuiltInSessionTitleUsesModelCompleteThroughARealHost()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real plugin host attaches over a Unix-socket control channel.");
        var token = TestContext.Current.CancellationToken;
        var client = new RecordingModelClient { Stream = _ => Text("Generated title") };
        await using var fixture = await ModelFixture.CreateAsync(client, token);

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

    private static async IAsyncEnumerable<ChatResponseUpdate> Text(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed class RecordingModelClient : IChatClient
    {
        private readonly Lock _gate = new();
        private readonly List<ChatOptions?> _options = [];
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];

        internal Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> Stream { get; set; } =
            static _ => Text("ok");

        internal IReadOnlyList<ChatOptions?> Options
        {
            get { lock (_gate) return [.. _options]; }
        }

        internal IReadOnlyList<IReadOnlyList<ChatMessage>> Requests
        {
            get { lock (_gate) return [.. _requests]; }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(new NotSupportedException());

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

    private sealed class ModelFixture(
        IAsyncDisposable host,
        IAsyncDisposable controlApplication,
        TempArea area,
        MaieuticsRuntimeConfiguration runtime,
        PluginHostManager pluginHosts) : IAsyncDisposable
    {
        internal MaieuticsRuntimeConfiguration Runtime { get; } = runtime;
        internal PluginHostManager PluginHosts { get; } = pluginHosts;

        internal static async Task<ModelFixture> CreateAsync(
            IChatClient client,
            CancellationToken cancellationToken,
            int timeoutSeconds = 20)
        {
            var area = TempArea.Create("model-capability");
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
                    } }
                  }
                }
                """,
                cancellationToken);
            var builder = TestMaieuticsHost.CreateApplicationBuilder(["--config", configurationFile]);
            builder.Services.RemoveAll<IConfiguredChatClientFactory>();
            builder.Services.AddSingleton<IConfiguredChatClientFactory>(new FixedModelClientFactory(client));
            var host = builder.Build();
            IAsyncDisposable? controlApplication = null;
            try
            {
                var controlHost = host.Services.GetRequiredService<ReplControlHost>();
                var application = await ReplControlTestHost.StartAsync(
                    controlHost.SocketPath, controlHost, cancellationToken);
                controlApplication = application;
                var runtime = host.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
                var pluginHosts = host.Services.GetRequiredService<PluginHostManager>();
                await pluginHosts.StartAsync(cancellationToken);
                await pluginHosts.WaitUntilReadyAsync(cancellationToken);
                await runtime.InitializeAsync(pluginHosts, cancellationToken);
                return new ModelFixture(host, application, area, runtime, pluginHosts);
            }
            catch
            {
                if (controlApplication is not null)
                    await controlApplication.DisposeAsync();
                await host.DisposeAsync();
                await area.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await controlApplication.DisposeAsync();
            await host.DisposeAsync();
            await area.DisposeAsync();
        }
    }
}
