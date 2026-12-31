using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Plugins;
using Maieutics.Providers;
using Maieutics.Providers.Plugins;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class PluginModelProviderTests
{
    [Fact(Timeout = 10_000)]
    public void ProviderTransportRetirementWaitsForTheLastProfile()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var source = new ProviderHttp.SourceClient();
        var first = source.Acquire(static () => new HttpClient(ProviderHttp.Shared, disposeHandler: false));
        var second = source.Acquire(static () => throw new InvalidOperationException());
        try
        {
            Assert.Same(first.Client, second.Client);
            source.Dispose();
            first.Dispose();
            first.Dispose();
            second.Client.CancelPendingRequests();
            second.Dispose();
            Assert.Throws<ObjectDisposedException>(() => second.Client.CancelPendingRequests());
        }
        finally
        {
            second.Dispose();
            first.Dispose();
            source.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task RevokingNetworkAccessStopsAnExistingWorkerBeforeAnotherPull()
    {
        var token = TestContext.Current.CancellationToken;
        using var revocation = new CancellationTokenSource();
        var revoked = revocation.Token;
        var calls = new List<string>();
        using var client = new PluginChatProviderChatClient("model", () => !revoked.IsCancellationRequested, (request, _) =>
        {
            calls.Add(request.Phase);
            return Task.FromResult(request.Phase == "open"
                ? new PluginChatStreamResponse(StreamId: "stream")
                : new PluginChatStreamResponse(Chunk: new PluginChatChunk("text", Text: "answer")));
        });
        await using var stream = client.GetStreamingResponseAsync("hello", cancellationToken: token)
            .GetAsyncEnumerator(token);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal("answer", stream.Current.Text);
        revocation.Cancel();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stream.MoveNextAsync().AsTask());
        Assert.Equal(["open", "next"], calls);
    }

    [Fact(Timeout = 10_000)]
    public async Task DynamicCredentialsRefreshBeforeExpiryAndRejectExpiredResults()
    {
        var time = new FakeTimeProvider();
        using var cache = new PluginCredentialCache(time);
        var token = TestContext.Current.CancellationToken;
        var calls = 0;
        Task<PluginModelProviderAuthResult> Resolve(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls++;
            return Task.FromResult(new PluginModelProviderAuthResult("fixture",
                ExpiresAt: time.GetUtcNow().AddMinutes(calls < 3 ? 5 : -1).ToUnixTimeSeconds()));
        }

        var first = await cache.GetAsync(Resolve, token);
        Assert.Same(first, await cache.GetAsync(Resolve, token));
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.NotSame(first, await cache.GetAsync(Resolve, token));
        time.Advance(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(Resolve, token));
        Assert.Equal(3, calls);
    }

    [Fact(Timeout = 10_000)]
    public void ReadsDeclarativeProviderManifest()
    {
        _ = TestContext.Current.CancellationToken;
        using var document = JsonDocument.Parse("""
            {
              "id": "acme",
              "protocol": "openai-chat",
              "endpoint": "https://gateway.example/v1/",
              "auth": { "type": "bearer", "env": "ACME_TOKEN" },
              "capabilities": ["ImageInput", "DocumentInput"],
              "discovery": { "path": "v1/models", "items": "data", "id": "id" }
            }
            """);

        Assert.True(PluginModelProviderDeclaration.TryRead(
            "acme-plugin", document.RootElement, out var provider, out var error), error);
        Assert.NotNull(provider);
        Assert.Equal("acme-plugin", provider.PluginId);
        Assert.Equal("acme", provider.Id);
        Assert.Equal(PluginModelProviderProtocol.OpenAiChat, provider.Protocol);
        Assert.Equal(new Uri("https://gateway.example/v1/"), provider.Endpoint);
        Assert.Equal(PluginModelProviderAuthKind.Bearer, provider.Auth.Kind);
        Assert.Equal("ACME_TOKEN", provider.Auth.Env);
        Assert.Equal(["DocumentInput", "ImageInput"], provider.Capabilities);
        Assert.Equal("v1/models", provider.Discovery?.Path);
        Assert.Equal("plugin_acme-plugin_acme", provider.SyntheticSourceId);
        Assert.Equal("Plugin:acme-plugin/acme", provider.ProviderName);
    }

    [Theory(Timeout = 10_000)]
    [InlineData("""{"id":"x"}""")]
    [InlineData("""{"id":"x","protocol":"unknown"}""")]
    [InlineData("""{"id":"x","protocol":"openai-chat","auth":{"type":"bearer"}}""")]
    [InlineData("""{"id":"x","protocol":"openai-chat","auth":{"type":"header"}}""")]
    [InlineData("""{"id":"x","protocol":"worker","auth":{"type":"bearer","env":"TOKEN"}}""")]
    [InlineData("""{"id":"x","protocol":"gemini","capabilities":["bad name!"]}""")]
    public void RejectsMalformedProviderManifest(string json)
    {
        _ = TestContext.Current.CancellationToken;
        using var document = JsonDocument.Parse(json);

        Assert.False(PluginModelProviderDeclaration.TryRead(
            "plugin", document.RootElement, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact(Timeout = 10_000)]
    public void CatalogKeepsValidEntriesAndReportsInvalidOnes()
    {
        _ = TestContext.Current.CancellationToken;
        var valid = JsonDocument.Parse("""
            {"id":"one","protocol":"anthropic-messages","auth":{"type":"api-key","env":"TOKEN"}}
            """).RootElement.Clone();
        var invalid = JsonDocument.Parse("""{"id":"two","protocol":"nope"}""").RootElement.Clone();
        var descriptor = Descriptor(
            "plugin",
            new PluginExtensionEntry("ModelProvider", valid),
            new PluginExtensionEntry("ModelProvider", invalid));

        var catalog = PluginModelProviderDeclaration.Read([descriptor]);

        Assert.Single(catalog.Providers);
        Assert.Single(catalog.Diagnostics);
        Assert.Equal("one", catalog.Providers[0].Id);
    }

    [Fact(Timeout = 10_000)]
    public void DeclaredCapabilitiesJoinAnUnknownVendorResolution()
    {
        _ = TestContext.Current.CancellationToken;
        var registry = CapabilityRegistry.Create(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var source = new DeclaredSource();

        var resolution = registry.Resolve(source, "model");

        Assert.True(resolution.KnownVendor);
        Assert.Contains("WebSearch", resolution.Potential);
        Assert.Contains("WebSearch", resolution.Effective);
        Assert.Contains("ImageInput", resolution.Effective);
        Assert.Contains("Shell", resolution.Effective);

        var functions = registry.Resolve(new DeclaredSource { SupportsHostedTools = false }, "model");
        Assert.DoesNotContain("WebSearch", functions.Potential);
        Assert.DoesNotContain("WebFetch", functions.Effective);
        Assert.Contains("ImageInput", functions.Effective);
        Assert.Contains("Shell", functions.Effective);
    }

    [Fact(Timeout = 60_000)]
    public async Task HostExposesApprovedDeclarativeProvidersToTheCatalog()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The fake deno executable is a shell script.");

        var root = Path.Combine(Path.GetTempPath(), $"mc-plugin-provider-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "deno.json"),
            """{"name":"@maieutics/provider-plugin","version":"0.1.0"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "maieutics.json"),
            """
            {
              "extensions": {
                "ModelProvider": [
                  {
                    "id": "acme",
                    "protocol": "openai-chat",
                    "endpoint": "https://gateway.example/v1/",
                    "capabilities": ["ImageInput"]
                  }
                ]
              }
            }
            """,
            TestContext.Current.CancellationToken);
        var manager = new PluginHostManager(
            root,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            TestApplicationPaths.CreateControlSocketPath(),
            new DenoReplOptions { Executable = FakeDenoExecutable.Path },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            new FakeTimeProvider(),
            pluginApprovalsPath: PluginApprovalSeeds.SeedLocalPlugins(root));

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            await manager.StartAsync(deadline.Token);
            await manager.WaitUntilReadyAsync(deadline.Token);

            var catalog = manager.SnapshotModelProviders();
            var provider = Assert.Single(catalog.Providers);
            Assert.Equal("acme", provider.Id);
            var source = PluginModelProviderFactory.CreateSynthetic(provider, manager, null, null);
            Assert.Equal("Plugin:" + provider.PluginId + "/acme", source.ProviderName);
            Assert.Contains("ImageInput", source.FormatCapabilities);
            Assert.Contains("Shell", source.FormatCapabilities);
            Assert.Equal(new Uri("https://gateway.example/v1/"), source.EndpointUri);
        }
        finally
        {
            await manager.DisposeAsync();
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 10_000)]
    public void SyntheticSourceIdsDisambiguateSanitizedProviderIdentities()
    {
        _ = TestContext.Current.CancellationToken;
        using var dotted = JsonDocument.Parse(
            """{"id":"a.b","protocol":"openai-chat"}""");
        using var underscored = JsonDocument.Parse(
            """{"id":"a_b","protocol":"openai-chat"}""");

        Assert.True(PluginModelProviderDeclaration.TryRead(
            "plugin", dotted.RootElement, out var first, out var firstError), firstError);
        Assert.True(PluginModelProviderDeclaration.TryRead(
            "plugin", underscored.RootElement, out var second, out var secondError), secondError);

        Assert.NotEqual(first.SyntheticSourceId, second.SyntheticSourceId);
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", first.SyntheticSourceId);
    }

    [Fact(Timeout = 10_000)]
    public void CustomDiscoveryMappingSelectsNestedMetadata()
    {
        _ = TestContext.Current.CancellationToken;
        using var document = JsonDocument.Parse("""
            {
              "payload": {
                "items": [
                  {
                    "id": "gateway-model",
                    "limits": { "context": 128000, "output": 8192 },
                    "modalities": { "in": ["text", "image"] }
                  }
                ]
              }
            }
            """);
        var discovery = new PluginModelProviderDiscovery(
            "models",
            "payload.items",
            "id",
            "limits.context",
            "limits.output",
            "modalities.in",
            null,
            null,
            "gateway-");

        Assert.True(JsonPath.TrySelect(document.RootElement, discovery.ItemsPath, out var items));
        var item = Assert.Single(items.EnumerateArray());
        Assert.True(JsonPath.TrySelect(item, discovery.IdPath, out var id));
        Assert.Equal("gateway-model", id.GetString());
        Assert.True(JsonPath.TrySelect(item,
            discovery.ContextWindowPath ?? throw new InvalidOperationException(), out var context));
        Assert.Equal(128000, context.GetInt64());
        Assert.True(JsonPath.TrySelect(item,
            discovery.InputModalitiesPath ?? throw new InvalidOperationException(), out var modalities));
        Assert.Equal(2, modalities.GetArrayLength());
    }

    [Fact(Timeout = 10_000)]
    public void ProjectsCanonicalRequestContent()
    {
        _ = TestContext.Current.CancellationToken;
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "be brief"),
            new ChatMessage(ChatRole.User,
            [
                new TextContent("look"),
                new DataContent(new byte[] { 1, 2 }, "image/png")
            ]),
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", "echo", new Dictionary<string, object?>
                {
                    ["text"] = "hi"
                })
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", JsonDocument.Parse("{}").RootElement)])
        };

        var request = PluginChatRequestProjection.Create("model", messages, null);

        Assert.Equal("model", request.Model);
        Assert.Equal(4, request.Messages.Count);
        Assert.Equal("system", request.Messages[0].Role);
        Assert.Equal("image", request.Messages[1].Contents[1].Type);
        Assert.Equal("image/png", request.Messages[1].Contents[1].MediaType);
        Assert.Equal("function_call", request.Messages[2].Contents[0].Type);
        Assert.Equal("call-1", request.Messages[2].Contents[0].CallId);
        Assert.Equal("function_result", request.Messages[3].Contents[0].Type);
    }

    [Fact(Timeout = 10_000)]
    public void MapsCanonicalChunksToChatUpdates()
    {
        _ = TestContext.Current.CancellationToken;
        var text = Assert.IsType<ChatResponseUpdate>(PluginChatProviderChatClient.CreateUpdate(
            new PluginChatChunk("text", Text: "hello")));
        Assert.Equal("hello", Assert.IsType<TextContent>(Assert.Single(text.Contents)).Text);

        var reasoning = Assert.IsType<ChatResponseUpdate>(PluginChatProviderChatClient.CreateUpdate(
            new PluginChatChunk("reasoning", Text: "plan", Signature: "sig")));
        var reasoningContent = Assert.IsType<TextReasoningContent>(Assert.Single(reasoning.Contents));
        Assert.Equal("plan", reasoningContent.Text);
        Assert.Equal("sig", reasoningContent.ProtectedData);

        using var arguments = JsonDocument.Parse("""{"text":"hi"}""");
        var call = Assert.IsType<ChatResponseUpdate>(PluginChatProviderChatClient.CreateUpdate(
            new PluginChatChunk(
                "tool_call",
                CallId: "call-1",
                Name: "echo",
                Arguments: arguments.RootElement.Clone())));
        var callContent = Assert.IsType<FunctionCallContent>(Assert.Single(call.Contents));
        Assert.Equal("call-1", callContent.CallId);
        Assert.Equal("echo", callContent.Name);
        Assert.Equal("hi", Assert.IsType<JsonElement>(
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
                callContent.Arguments)["text"]).GetString());

        var usage = Assert.IsType<ChatResponseUpdate>(PluginChatProviderChatClient.CreateUpdate(
            new PluginChatChunk(
                "usage",
                Usage: new PluginChatUsage(
                    InputTokens: 3,
                    OutputTokens: 4,
                    TotalTokens: 7,
                    CachedInputTokens: 2,
                    ReasoningTokens: 1))));
        var details = Assert.IsType<UsageContent>(Assert.Single(usage.Contents)).Details;
        Assert.Equal(3L, details.InputTokenCount);
        Assert.Equal(4L, details.OutputTokenCount);
        Assert.Equal(7L, details.TotalTokenCount);
        Assert.Equal(2L, details.CachedInputTokenCount);
        Assert.Equal(1L, details.ReasoningTokenCount);
        Assert.Equal(1L, AgentTurnUsage.FromDetails(details)?.ReasoningTokens);

        var finish = Assert.IsType<ChatResponseUpdate>(PluginChatProviderChatClient.CreateUpdate(
            new PluginChatChunk("finish", FinishReason: "tool_calls")));
        Assert.Equal(ChatFinishReason.ToolCalls, finish.FinishReason);
    }

    private static PluginDescriptor Descriptor(string id, params PluginExtensionEntry[] extensions)
    {
        var grants = new PluginPermissionGrants(
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None,
            PluginPermissionGrant.None);
        return new PluginDescriptor(
            id,
            id,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-provider-{id}"),
            [],
            grants,
            "auto",
            [],
            [],
            [],
            extensions,
            [],
            [],
            [],
            [],
            InspectionsContentReadAll: false);
    }

    private sealed class DeclaredSource : IConfiguredChatClientSource, IDeclaredCapabilitySource
    {
        public string ProviderName => "Plugin:test/provider";

        public object ClientGenerationKey { get; } = new();

        public AgentModelCapabilities Capabilities =>
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;

        public Uri EndpointUri => new("https://unknown-gateway.example/v1/");

        public string? Vendor => null;

        public IReadOnlyList<string> FormatCapabilities => ["Shell", "ImageInput"];

        public bool SupportsHostedTools { get; init; } = true;
        public IReadOnlyList<string> DeclaredCapabilities => ["WebSearch", "WebFetch", "ImageInput"];

        public IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities)
        {
            throw new NotSupportedException();
        }
    }
}
