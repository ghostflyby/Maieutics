using System.Net;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Maieutics.Providers;
using Maieutics.Providers.ChatGpt;
using Maieutics.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maieutics.Product.Tests;

public sealed class ChatGptSubscriptionTests
{
    [Fact(Timeout = 15_000)]
    public async Task PkceLoginPersistsTokensInSecretStoreAndMetadataSeparately()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var loopback = new FakeLoopbackListenerFactory();
            var jwt = BuildTestJwt("acct-workspace-42", "user@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var oauthHandler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri?.AbsolutePath == "/oauth/token")
                {
                    return Task.FromResult(JsonResponse(
                        $"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-1\",\"expires_in\":3600}}"));
                }

                Assert.Equal("/backend-api/codex/models", req.RequestUri?.AbsolutePath);
                return Task.FromResult(JsonResponse(
                    """
                    {
                      "models": [
                        { "slug": "model-hidden", "priority": 0, "visibility": "hide", "context_window": 100000 },
                        { "slug": "model-second", "priority": 2, "context_window": 128000 },
                        { "slug": "model-first", "priority": 1, "context_window": 256000 },
                        { "slug": "model-unsupported", "priority": 0, "supported_in_api": false }
                      ]
                    }
                    """));
            });

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback);

            var started = await auth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.Equal("pkce", started.Mode);
            Assert.NotNull(started.AuthorizeUrl);

            var query = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query);
            var state = query["state"];
            var callbackObserved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = auth.RegisterAccountsChanged(() =>
            {
                callbackObserved.TrySetResult(auth.GetLoginFlowStatus(started.FlowId)?.Status);
            });

            loopback.Deliver("auth-code-123", state);
            var status = await auth.WaitForLoginFlowAsync(started.FlowId, TestContext.Current.CancellationToken);
            var statusObservedInCallback = await callbackObserved.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.NotNull(status);
            Assert.Equal("completed", status.Status);
            Assert.Equal("completed", statusObservedInCallback);
            Assert.Equal("user@example.com", status.AccountSummary?.Email);
            Assert.Equal("plus", status.AccountSummary?.PlanType);
            Assert.Equal("acct-workspace-42", status.AccountSummary?.AccountId);

            // Secrets live in ISecretStore and must never appear in the metadata file.
            var storedSecret = await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken);
            Assert.NotNull(storedSecret);
            var metadataJson = await File.ReadAllTextAsync(metadataPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("ref-1", metadataJson, StringComparison.Ordinal);
            Assert.DoesNotContain(jwt, metadataJson, StringComparison.Ordinal);
            Assert.Contains("user@example.com", metadataJson, StringComparison.Ordinal);

            // Server-ordered models are cached in non-secret metadata without hidden or unsupported items.
            var cachedModels = auth.GetCachedModels("default");
            Assert.Equal(["model-first", "model-second"], cachedModels.Select(static m => m.Id).ToArray());
            Assert.Equal(256_000, cachedModels[0].ContextWindow);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ConcurrentTokenRefreshRunsSingleFlightAndPersistsRotatedToken()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var expiredJwt = BuildTestJwt("acct-1", "a@example.com", "pro", DateTimeOffset.UtcNow.AddMinutes(-10));
            var freshJwt = BuildTestJwt("acct-1", "a@example.com", "pro", DateTimeOffset.UtcNow.AddHours(2));
            var initialSecret = JsonSerializer.SerializeToUtf8Bytes(
                new ChatGptTokenSecret(expiredJwt, "ref-old", null, DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds()),
                ChatGptJsonContext.Default.ChatGptTokenSecret);
            await secrets.SetAsync(new SecretKey("chatgpt", "default"), initialSecret, TestContext.Current.CancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            metadata.Upsert(new ChatGptAccountRecord("default", true, false, "acct-1", "a@example.com", "pro", now - 600, now, StorageBackend: secrets.BackendWireName));

            var refreshCalls = 0;
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oauthHandler = new StubHttpMessageHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref refreshCalls);
                refreshEntered.TrySetResult();
                await releaseRefresh.Task.WaitAsync(ct);
                return JsonResponse(
                    $"{{\"access_token\":\"{freshJwt}\",\"refresh_token\":\"ref-rotated\",\"expires_in\":7200}}");
            });

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler));

            var tasks = Enumerable.Range(0, 6)
                .Select(_ => auth.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken))
                .ToArray();
            await refreshEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            releaseRefresh.SetResult();

            var resolved = await Task.WhenAll(tasks);
            Assert.Equal(1, Volatile.Read(ref refreshCalls));
            Assert.All(resolved, token => Assert.Equal(freshJwt, token.AccessToken));

            var persistedBytes = await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken);
            Assert.NotNull(persistedBytes);
            var persisted = JsonSerializer.Deserialize(persistedBytes, ChatGptJsonContext.Default.ChatGptTokenSecret);
            Assert.Equal("ref-rotated", persisted?.RefreshToken);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ResponsesClientAggregatesNonStreamingCallsNormalizesBodyAndRetriesOn401()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var firstJwt = BuildTestJwt("ws-99", "dev@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var secondJwt = BuildTestJwt("ws-99", "dev@example.com", "plus", DateTimeOffset.UtcNow.AddHours(2));
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(firstJwt, "ref-1", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            metadata.Upsert(new ChatGptAccountRecord("default", true, false, "ws-99", "dev@example.com", "plus", now + 3600, now, StorageBackend: secrets.BackendWireName));

            var oauthHandler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    $"{{\"access_token\":\"{secondJwt}\",\"refresh_token\":\"ref-2\",\"expires_in\":7200}}")));

            var seenAuthHeaders = new List<string>();
            string? capturedBody = null;
            string? capturedAccountHeader = null;
            string? capturedOriginator = null;
            var backendCalls = 0;

            var backendHandler = new StubHttpMessageHandler(async (request, ct) =>
            {
                var attempt = Interlocked.Increment(ref backendCalls);
                seenAuthHeaders.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
                capturedAccountHeader = request.Headers.TryGetValues("ChatGPT-Account-ID", out var acct)
                    ? acct.FirstOrDefault()
                    : null;
                capturedOriginator = request.Headers.TryGetValues("originator", out var orig)
                    ? orig.FirstOrDefault()
                    : null;
                capturedBody = request.Content is null
                    ? null
                    : await request.Content.ReadAsStringAsync(ct);

                if (attempt == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("{\"error\":{\"code\":\"token_expired\"}}", Encoding.UTF8, "application/json")
                    };
                }

                var sse =
                    "event: response.created\n" +
                    "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"gpt-5.3-codex\",\"output\":[]}}\n\n" +
                    "event: response.output_text.delta\n" +
                    "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"Hello from ChatGPT\"}\n\n" +
                    "event: response.completed\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"gpt-5.3-codex\",\"output\":[{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello from ChatGPT\",\"annotations\":[]}]}]}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            });

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler));

            var factory = new ChatGptChatClientFactory(auth, innerHandlerFactory: () => backendHandler);
            var source = factory.CreateSynthetic("default");
            using var client = source.Create("gpt-5.3-codex", ["ApplyPatch"]);

            // Non-streaming GetResponseAsync (used by compaction) must stream underneath.
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.System, "System rule."), new ChatMessage(ChatRole.User, "Hi")],
                new ChatOptions { MaxOutputTokens = 200 },
                TestContext.Current.CancellationToken);

            Assert.Equal("Hello from ChatGPT", response.Text);
            Assert.Equal(2, backendCalls);
            Assert.Equal($"Bearer {firstJwt}", seenAuthHeaders[0]);
            Assert.Equal($"Bearer {secondJwt}", seenAuthHeaders[1]);
            Assert.Equal("ws-99", capturedAccountHeader);
            Assert.Equal("maieutics", capturedOriginator);

            Assert.NotNull(capturedBody);
            using var doc = JsonDocument.Parse(capturedBody);
            var root = doc.RootElement;
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.Equal("System rule.", root.GetProperty("instructions").GetString());
            Assert.False(root.TryGetProperty("max_output_tokens", out _));
            Assert.Contains("reasoning.encrypted_content", root.GetProperty("include").EnumerateArray().Select(static e => e.GetString()));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ZeroConfigRuntimeActivatesChatGptSourceAndDefaultProfileOnLogin()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var loopback = new FakeLoopbackListenerFactory();
            var jwt = BuildTestJwt("acct-zero", "zero@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var oauthHandler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri?.AbsolutePath == "/oauth/token")
                {
                    return Task.FromResult(JsonResponse(
                        $"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-zero\",\"expires_in\":3600}}"));
                }

                return Task.FromResult(JsonResponse(
                    """
                    {
                      "models": [
                        { "slug": "dynamic-second", "priority": 20, "context_window": 128000 },
                        { "slug": "dynamic-primary", "priority": 5, "context_window": 300000 }
                      ]
                    }
                    """));
            });

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback);

            var workspaceDir = Path.Combine(tempDir, "workspace");
            var configPath = Path.Combine(tempDir, "maieutics.json");
            Directory.CreateDirectory(workspaceDir);
            await File.WriteAllTextAsync(
                configPath,
                "{\"Maieutics\":{\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}}}",
                TestContext.Current.CancellationToken);

            var builder = MaieuticsHost.CreateApplicationBuilder(
            [
                "--config", configPath,
                $"--Maieutics:DataRoot={tempDir}",
                "--Maieutics:Secrets:Backend=file",
                "--Maieutics:Agent:Persistence:Enabled=false"
            ]);
            builder.Services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secrets));
            builder.Services.Replace(ServiceDescriptor.Singleton(auth));

            await using var app = builder.Build();
            var runtime = app.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
            var pluginHosts = app.Services.GetRequiredService<PluginHostManager>();
            await runtime.InitializeAsync(pluginHosts, TestContext.Current.CancellationToken);

            // Initially zero-config has no profiles or sources.
            Assert.Empty(runtime.GetModelSourceIds());
            Assert.Empty(runtime.GetModelProfileSelection().Profiles);

            var started = await auth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(started.AuthorizeUrl);
            var state = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query)["state"];
            var reloadSignal = runtime.ObserveProfileChanges();
            loopback.Deliver("code-zero", state);
            await reloadSignal.WaitAsync(TestContext.Current.CancellationToken);

            Assert.Contains("chatgpt", runtime.GetModelSourceIds());
            var catalog = runtime.GetModelProfileSelection();
            Assert.Equal("chatgpt", catalog.DefaultProfileId);
            Assert.Contains(catalog.Profiles, profile =>
                profile.Id == "chatgpt" &&
                profile.Provider == ChatGptProtocol.ProviderName &&
                profile.Model == "dynamic-primary");
            Assert.Equal(300_000, runtime.GetContextWindow("chatgpt"));

            // Logout removes the synthetic source and profile cleanly.
            var logoutReload = runtime.ObserveProfileChanges();
            Assert.True(await auth.LogoutAsync("default", TestContext.Current.CancellationToken));
            await logoutReload.WaitAsync(TestContext.Current.CancellationToken);

            Assert.Empty(runtime.GetModelSourceIds());
            Assert.Empty(runtime.GetModelProfileSelection().Profiles);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task CapabilityRegistryPricingAndAuthCommandsWorkEndToEnd()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            await using var auth = new ChatGptAuthService(secrets, metadata);

            var registry = CapabilityRegistry.Create(new ConfigurationBuilder().Build());
            var source = new ChatGptChatClientFactory(auth).CreateSynthetic("default");
            var resolution = registry.Resolve(source, "dynamic-model");
            Assert.True(resolution.KnownVendor);
            Assert.Equal("chatgpt-subscription", resolution.VendorId);
            Assert.Contains("ApplyPatch", resolution.Effective);
            Assert.Contains("WebSearch", resolution.Effective);
            Assert.DoesNotContain("FileSearch", resolution.Effective);
            Assert.DoesNotContain("CodeInterpreter", resolution.Effective);

            // Subscription provider does not estimate API USD cost.
            var usage = new AgentTurnUsage(10_000, 2_000, 12_000, 0, 0, 0);
            Assert.Null(ModelPricing.Estimate("gpt-5", usage, ChatGptProtocol.ProviderName));
            Assert.NotNull(ModelPricing.Estimate("gpt-5", usage, "OpenAI"));

            // Command language completion and execution.
            var completion = MaieuticsCommandLanguage.Complete("/au", 3, [], [], []);
            Assert.Contains("%auth", completion.Matches);

            var executor = new MaieuticsCommandExecutor(
                sessionManager: null,
                runtimeConfiguration: null,
                workspace: null,
                statusProvider: null,
                mcpController: null,
                chatGptAuth: auth);
            var statusAnswer = await executor.ExecuteAsync("%auth status", null, TestContext.Current.CancellationToken);
            Assert.Contains("in-memory", statusAnswer.Markdown);
            Assert.Contains("No ChatGPT subscription accounts are signed in", statusAnswer.Markdown);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task DiscoveryUsesLiveOrderAndCachedModelsWithoutHardcodedFallback()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var jwt = BuildTestJwt("acct-dyn", "dyn@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-1", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            metadata.Upsert(new ChatGptAccountRecord(
                "default",
                SignedIn: true,
                NeedsReauth: false,
                "acct-dyn",
                "dyn@example.com",
                "plus",
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                StorageBackend: secrets.BackendWireName));

            var call = 0;
            var backendHandler = new StubHttpMessageHandler((_, _) =>
            {
                var attempt = Interlocked.Increment(ref call);
                if (attempt is 1 or 3)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

                return Task.FromResult(JsonResponse(
                    """
                    {
                      "models": [
                        { "slug": "server-beta", "priority": 2, "context_window": 128000 },
                        { "slug": "server-alpha", "priority": 1, "context_window": 400000 }
                      ]
                    }
                    """));
            });

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var source = (IModelDiscoverySource)new ChatGptChatClientFactory(
                auth,
                innerHandlerFactory: () => backendHandler).CreateSynthetic("default");

            // No hardcoded fallback when discovery fails before any live catalog was cached.
            await Assert.ThrowsAsync<AgentProviderException>(async () =>
                await source.GetAvailableModelsAsync(TestContext.Current.CancellationToken));

            // Live discovery returns server-ordered models and caches them.
            var live = await source.GetAvailableModelsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["server-alpha", "server-beta"], live.Select(static m => m.Id).ToArray());
            Assert.Equal(400_000, live[0].ContextWindow);

            // Subsequent transient outage returns the previously discovered models in order.
            var cached = await source.GetAvailableModelsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["server-alpha", "server-beta"], cached.Select(static m => m.Id).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogoutDuringManualCallbackExchangePreventsCredentialResurrection()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var loopback = new FakeLoopbackListenerFactory();
            var jwt = BuildTestJwt("acct-race", "race@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var exchangeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseExchange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var oauthHandler = new StubHttpMessageHandler(async (req, ct) =>
            {
                if (req.RequestUri?.AbsolutePath == "/oauth/token")
                {
                    exchangeEntered.TrySetResult();
                    await releaseExchange.Task.WaitAsync(ct);
                    return JsonResponse(
                        $"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-race\",\"expires_in\":3600}}");
                }

                return JsonResponse("{\"models\":[]}");
            });

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback);

            var started = await auth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(started.AuthorizeUrl);
            var state = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query)["state"];
            var callbackUrl = $"http://localhost:1455/auth/callback?code=manual-code&state={Uri.EscapeDataString(state)}";

            var manualTask = auth.CompleteManualCallbackAsync(started.FlowId, callbackUrl, TestContext.Current.CancellationToken);
            await exchangeEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Logout while the manual callback token exchange is still in flight.
            var logoutTask = auth.LogoutAsync("default", TestContext.Current.CancellationToken);
            releaseExchange.TrySetResult();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await manualTask);
            await logoutTask;

            Assert.Empty(auth.ListAccounts());
            Assert.Null(await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task MixedCaseAccountLoginAndLowercaseLogoutDeletesStoredSecret()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secretsDir = Path.Combine(tempDir, "secrets");
            var secrets = new RestrictedFileSecretStore(secretsDir);
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var loopback = new FakeLoopbackListenerFactory();
            var jwt = BuildTestJwt("acct-work", "work@example.com", "team", DateTimeOffset.UtcNow.AddHours(1));
            var oauthHandler = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-work\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            await using var auth = new ChatGptAuthService(
                secrets,
                metadata,
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback);

            var started = await auth.StartLoginAsync("Work", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.Equal("work", started.Account);
            Assert.NotNull(started.AuthorizeUrl);
            var state = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query)["state"];
            loopback.Deliver("code-work", state);
            var settled = await auth.WaitForLoginFlowAsync(started.FlowId, TestContext.Current.CancellationToken);
            Assert.Equal("completed", settled?.Status);
            Assert.Single(Directory.GetFiles(secretsDir, "*.secret"));

            Assert.True(await auth.LogoutAsync("work", TestContext.Current.CancellationToken));
            Assert.Empty(auth.ListAccounts());
            Assert.Null(await secrets.TryGetAsync(new SecretKey("chatgpt", "work"), TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetFiles(secretsDir, "*.secret"));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void SeparateMetadataStoreInstancesPreserveEachOthersAccounts()
    {
        var tempDir = CreateTempDir();
        try
        {
            var path = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var storeA = new ChatGptAccountMetadataStore(path);
            var storeB = new ChatGptAccountMetadataStore(path);

            // Both instances read initial empty state before either writes.
            Assert.Empty(storeA.List());
            Assert.Empty(storeB.List());

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            storeA.Upsert(new ChatGptAccountRecord("personal", true, false, "acct-p", "p@example.com", "plus", now + 3600, now));
            storeB.Upsert(new ChatGptAccountRecord("work", true, false, "acct-w", "w@example.com", "team", now + 3600, now));

            Assert.Equal(["personal", "work"], storeA.List().Select(static a => a.Account).ToArray());
            Assert.Equal(["personal", "work"], storeB.List().Select(static a => a.Account).ToArray());

            Assert.True(storeA.Remove("personal"));
            Assert.Equal(["work"], storeB.List().Select(static a => a.Account).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogoutClearsInMemoryTokenCacheEvenWhenMetadataLockTimesOut()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath, lockAcquireTimeout: TimeSpan.FromMilliseconds(50));
            var jwt = BuildTestJwt("acct-lock", "lock@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-lock", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            metadata.Upsert(new ChatGptAccountRecord("default", true, false, "acct-lock", "lock@example.com", "plus", now + 3600, now, StorageBackend: secrets.BackendWireName));

            await using var auth = new ChatGptAuthService(secrets, metadata);
            // Warm the in-memory token cache.
            var warmed = await auth.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            Assert.Equal(jwt, warmed.AccessToken);

            // Hold an exclusive lock on the metadata lock file so metadata removal times out.
            using (new FileStream(metadataPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(async () =>
                    await auth.LogoutAsync("default", TestContext.Current.CancellationToken));
            }

            // Even though metadata removal failed, the secret and in-memory token cache must be gone.
            var failure = await Assert.ThrowsAsync<AgentProviderException>(async () =>
                await auth.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken));
            Assert.Equal(AgentProviderFailureKind.Authentication, failure.Kind);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogoutFailsWithoutDeletingMetadataWhenOriginalSecretBackendDiffers()
    {
        var tempDir = CreateTempDir();
        try
        {
            var primarySecrets = new InMemorySecretStore();
            var fallbackSecrets = new RestrictedFileSecretStore(Path.Combine(tempDir, "secrets"));
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var loopback = new FakeLoopbackListenerFactory();
            var jwt = BuildTestJwt("acct-backend", "backend@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var oauthHandler = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-backend\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            // Sign in under primary backend ("in-memory").
            await using (var primaryAuth = new ChatGptAuthService(
                             primarySecrets,
                             new ChatGptAccountMetadataStore(metadataPath),
                             oauthHttpClient: new HttpClient(oauthHandler),
                             loopbackFactory: loopback))
            {
                var started = await primaryAuth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
                Assert.NotNull(started.AuthorizeUrl);
                var state = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query)["state"];
                loopback.Deliver("code-backend", state);
                var settled = await primaryAuth.WaitForLoginFlowAsync(started.FlowId, TestContext.Current.CancellationToken);
                Assert.Equal("completed", settled?.Status);
            }

            // Attempt login, read, and logout from a process running on a different fallback backend ("restricted-file").
            await using (var fallbackAuth = new ChatGptAuthService(
                             fallbackSecrets,
                             new ChatGptAccountMetadataStore(metadataPath),
                             oauthHttpClient: new HttpClient(oauthHandler),
                             loopbackFactory: new FakeLoopbackListenerFactory()))
            {
                var reloginException = await Assert.ThrowsAsync<ChatGptAuthException>(async () =>
                    await fallbackAuth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken));
                Assert.Equal("secret_backend_mismatch", reloginException.Code);

                var readException = await Assert.ThrowsAsync<AgentProviderException>(async () =>
                    await fallbackAuth.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken));
                Assert.Equal(AgentProviderFailureKind.Authentication, readException.Kind);
                Assert.Equal("secret_backend_mismatch", readException.ProviderCode);

                var logoutException = await Assert.ThrowsAsync<ChatGptAuthException>(async () =>
                    await fallbackAuth.LogoutAsync("default", TestContext.Current.CancellationToken));
                Assert.Equal("secret_backend_mismatch", logoutException.Code);

                // Shared metadata must stay intact and still belong to the original backend.
                var account = fallbackAuth.GetAccount("default");
                Assert.NotNull(account);
                Assert.True(account.SignedIn);
            }

            // Original secret still exists in the primary backend until signed out from that backend,
            // and an orphaned secret without signed-in metadata cannot be recovered.
            Assert.NotNull(await primarySecrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken));
            File.Delete(metadataPath);
            await using (var orphanedPrimaryAuth = new ChatGptAuthService(
                             primarySecrets,
                             new ChatGptAccountMetadataStore(metadataPath)))
            {
                var orphanedRead = await Assert.ThrowsAsync<AgentProviderException>(async () =>
                    await orphanedPrimaryAuth.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken));
                Assert.Equal(AgentProviderFailureKind.Authentication, orphanedRead.Kind);
                Assert.Equal("not_signed_in", orphanedRead.ProviderCode);
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    private static string BuildTestJwt(string accountId, string email, string planType, DateTimeOffset expiresAt)
    {
        var header = ChatGptJwtClaims.Base64UrlEncode("{\"alg\":\"none\",\"typ\":\"JWT\"}"u8);
        var payloadJson =
            $"{{\"email\":\"{email}\",\"exp\":{expiresAt.ToUnixTimeSeconds()}," +
            $"\"https://api.openai.com/auth\":{{\"chatgpt_account_id\":\"{accountId}\",\"chatgpt_plan_type\":\"{planType}\"}}}}";
        var payload = ChatGptJwtClaims.Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        return $"{header}.{payload}.sig";
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"maieutics-chatgpt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeLoopbackListenerFactory : IChatGptLoopbackListenerFactory
    {
        private readonly TaskCompletionSource<ChatGptLoopbackCallbackResult> _callback =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IChatGptLoopbackListener Start(int port, string path) =>
            new FakeListener(new Uri($"http://localhost:{port}{path}"), _callback);

        public void Deliver(string code, string state)
        {
            _callback.TrySetResult(new ChatGptLoopbackCallbackResult(
                code,
                state,
                Error: null,
                ErrorDescription: null,
                RespondAsync: (_, _) => Task.CompletedTask));
        }

        private sealed class FakeListener(
            Uri redirectUri,
            TaskCompletionSource<ChatGptLoopbackCallbackResult> callback) : IChatGptLoopbackListener
        {
            public Uri RedirectUri { get; } = redirectUri;

            public Task<ChatGptLoopbackCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken) =>
                callback.Task.WaitAsync(cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
