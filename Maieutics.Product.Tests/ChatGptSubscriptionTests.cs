using System.Net;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Frontend;
using Maieutics.Providers;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.OpenAI;
using Maieutics.Providers.Probing;
using Maieutics.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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
            var authService = auth;
            using var sub = auth.RegisterAccountsChanged(() =>
            {
                callbackObserved.TrySetResult(authService.GetLoginFlowStatus(started.FlowId)?.Status);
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

            var refreshCalls = new int[1];
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oauthHandler = new StubHttpMessageHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref refreshCalls[0]);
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
            Assert.Equal(1, Volatile.Read(ref refreshCalls[0]));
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
            Assert.Equal(ChatGptProtocol.DefaultOriginator, capturedOriginator);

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
            var reloader = app.Services.GetRequiredService<MaieuticsConfigurationReloader>();
            var models = app.Services.GetRequiredService<MaieuticsModelCatalog>();
            await reloader.InitializeAsync(TestContext.Current.CancellationToken);
            await reloader.WaitForReloadCompletionAsync(0, TestContext.Current.CancellationToken);

            // Initially zero-config has no profiles or sources.
            Assert.Empty(models.GetModelSourceIds());
            Assert.Empty(models.GetModelProfileSelection().Profiles);

            var started = await auth.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(started.AuthorizeUrl);
            var state = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(started.AuthorizeUrl).Query)["state"];
            var reloadSignal = models.ObserveProfileChanges();
            loopback.Deliver("code-zero", state);
            await reloadSignal.WaitAsync(TestContext.Current.CancellationToken);

            Assert.Contains("chatgpt", models.GetModelSourceIds());
            var catalog = models.GetModelProfileSelection();
            Assert.Equal("chatgpt", catalog.DefaultProfileId);
            Assert.Contains(catalog.Profiles, profile =>
                profile is { Id: "chatgpt", Provider: ChatGptProtocol.ProviderName, Model: "dynamic-primary" });
            Assert.Equal(300_000, models.GetContextWindow("chatgpt"));

            // Logout removes the synthetic source and profile cleanly.
            var logoutReload = models.ObserveProfileChanges();
            Assert.True(await auth.LogoutAsync("default", TestContext.Current.CancellationToken));
            await logoutReload.WaitAsync(TestContext.Current.CancellationToken);

            Assert.Empty(models.GetModelSourceIds());
            Assert.Empty(models.GetModelProfileSelection().Profiles);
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
            Assert.DoesNotContain("ApplyPatch", resolution.Effective);
            Assert.Contains("WebSearch", resolution.Effective);
            Assert.Contains("Shell", resolution.Effective);
            Assert.DoesNotContain("FileSearch", resolution.Effective);
            Assert.DoesNotContain("CodeInterpreter", resolution.Effective);

            // Subscription provider does not estimate API USD cost.
            var usage = new AgentTurnUsage(10_000, 2_000, 12_000, 0, 0, 0);
            Assert.Null(ModelPricing.Estimate("gpt-5", usage, ChatGptProtocol.ProviderName));
            Assert.NotNull(ModelPricing.Estimate("gpt-5", usage, "OpenAI"));

            // Command language completion and execution.
            var completion = MaieuticsCommandLanguage.Complete("/au", 3, [], [], []);
            Assert.Contains("%auth", completion.Matches);

            var executor = MaieuticsCommandExecutor.CreateForTesting(chatGptAuth: auth);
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

            // Hold an exclusive lock on the metadata lock file so logout times out acquiring the lock.
            using (new FileStream(metadataPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(async () =>
                    await auth.LogoutAsync("default", TestContext.Current.CancellationToken));
            }

            // Shared secret must remain untouched when logout could not acquire the cross-process lock
            // (so a concurrent login holding the lock cannot have its new credentials deleted).
            Assert.NotNull(await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken));

            // This process's in-memory token cache must still have been evicted on logout failure:
            // removing the secret afterwards must immediately fail instead of returning a cached token.
            await secrets.DeleteAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken);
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

    [Fact(Timeout = 15_000)]
    public async Task ReloginFromAnotherInstanceInvalidatesCachedTokenOnSameBackend()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecond = BuildTestJwt("acct-second", "second@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));

            var loopbackA = new FakeLoopbackListenerFactory();
            var handlerA = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            var loopbackB = new FakeLoopbackListenerFactory();
            var handlerB = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtSecond}\",\"refresh_token\":\"ref-second\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(handlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(handlerB),
                loopbackFactory: loopbackB);

            // Instance A signs in and warms its in-memory token cache.
            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            var settledA = await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken);
            Assert.Equal("completed", settledA?.Status);

            var cachedFromA = await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            Assert.Equal(jwtFirst, cachedFromA.AccessToken);

            // Instance B logs out and signs in again under the same account and backend.
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));
            var startedB = await authB.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB.AuthorizeUrl);
            var stateB = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB.AuthorizeUrl).Query)["state"];
            loopbackB.Deliver("code-second", stateB);
            var settledB = await authB.WaitForLoginFlowAsync(startedB.FlowId, TestContext.Current.CancellationToken);
            Assert.Equal("completed", settledB?.Status);

            // Instance A must observe the new credential revision and return Instance B's token.
            var refreshedFromA = await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            Assert.Equal(jwtSecond, refreshedFromA.AccessToken);
            Assert.Equal("acct-second", refreshedFromA.AccountId);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ModelDiscoverySendsCodexCompatibleClientVersionAndHeaders()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadata = new ChatGptAccountMetadataStore(Path.Combine(tempDir, "chatgpt-accounts.json"));
            var jwt = BuildTestJwt("acct-disc", "disc@example.com", "team", DateTimeOffset.UtcNow.AddHours(1));
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-disc", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            metadata.Upsert(new ChatGptAccountRecord("default", true, false, "acct-disc", "disc@example.com", "team", now + 3600, now, StorageBackend: secrets.BackendWireName));

            Uri? capturedUri = null;
            string? capturedOriginator = null;
            string? capturedUserAgent = null;
            string? capturedAccept = null;
            var handler = new StubHttpMessageHandler((request, _) =>
            {
                capturedUri = request.RequestUri;
                capturedOriginator = request.Headers.TryGetValues("originator", out var o) ? o.FirstOrDefault() : null;
                capturedUserAgent = request.Headers.TryGetValues("User-Agent", out var ua) ? string.Join(' ', ua) : null;
                capturedAccept = request.Headers.Accept.ToString();
                return Task.FromResult(JsonResponse(
                    """
                    {
                      "models": [
                        {"slug": "gpt-6.2-sol", "priority": 2, "visibility": "list", "supported_in_api": true, "context_window": 500000},
                        {"slug": "gpt-6.3-astra", "priority": 1, "visibility": "list", "supported_in_api": true, "context_window": 272000},
                        {"slug": "gpt-reserve", "priority": 0, "visibility": "hide", "supported_in_api": true, "context_window": 272000}
                      ]
                    }
                    """));
            });

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var factory = new ChatGptChatClientFactory(auth, innerHandlerFactory: () => handler);
            var source = (IModelDiscoverySource)factory.CreateSynthetic("default");

            var models = await source.GetAvailableModelsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["gpt-6.3-astra", "gpt-6.2-sol"], models.Select(static m => m.Id).ToArray());
            Assert.NotNull(capturedUri);
            Assert.Contains($"client_version={ChatGptProtocol.DefaultClientVersion}", capturedUri.Query, StringComparison.Ordinal);
            Assert.Equal(ChatGptProtocol.DefaultOriginator, capturedOriginator);
            Assert.Contains(ChatGptProtocol.DefaultOriginator, capturedUserAgent, StringComparison.Ordinal);
            Assert.Contains("application/json", capturedAccept, StringComparison.Ordinal);

            // When a catalog only returns hidden API-supported entries, fall back to them instead of 0 models.
            var hiddenOnly = ChatGptModelsParser.ParseDescriptors(
                """{"models":[{"slug":"gpt-hidden","priority":1,"visibility":"hide","supported_in_api":true}]}""");
            Assert.Equal(["gpt-hidden"], hiddenOnly.Select(static m => m.Id).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task InFlightRefreshDiscardsStaleResultWhenAnotherInstanceRelogsIn()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtStaleRefresh = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(2));
            var jwtSecond = BuildTestJwt("acct-second", "second@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));

            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var loopbackA = new FakeLoopbackListenerFactory();
            var handlerA = new StubHttpMessageHandler(async (req, ct) =>
            {
                if (req.RequestUri?.AbsolutePath != "/oauth/token")
                    return JsonResponse("{\"models\":[]}");

                var form = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                if (form.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    refreshEntered.TrySetResult();
                    await releaseRefresh.Task.WaitAsync(ct);
                    return JsonResponse($"{{\"access_token\":\"{jwtStaleRefresh}\",\"refresh_token\":\"ref-stale\",\"expires_in\":7200}}");
                }

                return JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}");
            });

            var loopbackB = new FakeLoopbackListenerFactory();
            var handlerB = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtSecond}\",\"refresh_token\":\"ref-second\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(handlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(handlerB),
                loopbackFactory: loopbackB);

            // Instance A signs in and obtains generation 1.
            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            Assert.Equal("completed", (await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken))?.Status);
            var initial = await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            Assert.Equal(jwtFirst, initial.AccessToken);

            // Instance A begins a refresh using old credentials and pauses in flight.
            var refreshTask = authA.AcquireAccessTokenAsync("default", failedGeneration: initial.Generation, TestContext.Current.CancellationToken);
            await refreshEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Instance B logs out and re-logs in under the same account slot.
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));
            var startedB = await authB.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB.AuthorizeUrl);
            var stateB = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB.AuthorizeUrl).Query)["state"];
            loopbackB.Deliver("code-second", stateB);
            Assert.Equal("completed", (await authB.WaitForLoginFlowAsync(startedB.FlowId, TestContext.Current.CancellationToken))?.Status);

            // Release Instance A's stale refresh; it must discard jwtStaleRefresh and preserve Instance B's login.
            releaseRefresh.TrySetResult();
            var resolved = await refreshTask;
            Assert.Equal(jwtSecond, resolved.AccessToken);
            Assert.Equal("acct-second", resolved.AccountId);

            var storedBytes = await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken);
            Assert.NotNull(storedBytes);
            var stored = JsonSerializer.Deserialize(storedBytes, ChatGptJsonContext.Default.ChatGptTokenSecret);
            Assert.Equal(jwtSecond, stored?.AccessToken);
            Assert.Equal("ref-second", stored?.RefreshToken);
            Assert.Equal("second@example.com", authB.GetAccount("default")?.Email);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task InFlightRefreshDoesNotResurrectAccountWhenAnotherInstanceLogsOut()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtStaleRefresh = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(2));

            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var loopbackA = new FakeLoopbackListenerFactory();
            var handlerA = new StubHttpMessageHandler(async (req, ct) =>
            {
                if (req.RequestUri?.AbsolutePath != "/oauth/token")
                    return JsonResponse("{\"models\":[]}");

                var form = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                if (form.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    refreshEntered.TrySetResult();
                    await releaseRefresh.Task.WaitAsync(ct);
                    return JsonResponse($"{{\"access_token\":\"{jwtStaleRefresh}\",\"refresh_token\":\"ref-stale\",\"expires_in\":7200}}");
                }

                return JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}");
            });

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(handlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath));

            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            Assert.Equal("completed", (await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken))?.Status);
            var initial = await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);

            // Start refresh on Instance A, then log out on Instance B while refresh is in flight.
            var refreshTask = authA.AcquireAccessTokenAsync("default", failedGeneration: initial.Generation, TestContext.Current.CancellationToken);
            await refreshEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));

            releaseRefresh.TrySetResult();
            var failure = await Assert.ThrowsAsync<AgentProviderException>(async () => await refreshTask);
            Assert.Equal(AgentProviderFailureKind.Authentication, failure.Kind);
            Assert.Equal("not_signed_in", failure.ProviderCode);

            // Neither account metadata nor secret may be recreated by the stale refresh.
            Assert.Empty(authB.ListAccounts());
            Assert.Null(await secrets.TryGetAsync(new SecretKey("chatgpt", "default"), TestContext.Current.CancellationToken));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StaleModelDiscoveryDoesNotOverwriteNewCredentialRevisionAfterRelogin()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecond = BuildTestJwt("acct-second", "second@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));

            var discoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var loopbackA = new FakeLoopbackListenerFactory();
            var oauthHandlerA = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            var loopbackB = new FakeLoopbackListenerFactory();
            var oauthHandlerB = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtSecond}\",\"refresh_token\":\"ref-second\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[{\"slug\":\"gpt-new-session\",\"priority\":1,\"visibility\":\"list\",\"supported_in_api\":true}]}")));

            var discoveryHandlerA = new StubHttpMessageHandler(async (_, ct) =>
            {
                discoveryEntered.TrySetResult();
                await releaseDiscovery.Task.WaitAsync(ct);
                return JsonResponse(
                    """{"models":[{"slug":"gpt-stale-session","priority":1,"visibility":"list","supported_in_api":true}]}""");
            });

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerB),
                loopbackFactory: loopbackB);

            // Instance A logs in and caches jwtFirst.
            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            Assert.Equal("completed", (await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken))?.Status);
            Assert.Equal(jwtFirst, (await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken)).AccessToken);

            // Instance A starts model discovery under the first session and pauses before recording results.
            var factoryA = new ChatGptChatClientFactory(authA, innerHandlerFactory: () => discoveryHandlerA);
            var sourceA = (IModelDiscoverySource)factoryA.CreateSynthetic("default");
            var discoverTask = sourceA.GetAvailableModelsAsync(TestContext.Current.CancellationToken).AsTask();
            await discoveryEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Instance B logs out and re-logs in under the same account slot with a new credential revision.
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));
            var startedB = await authB.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB.AuthorizeUrl);
            var stateB = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB.AuthorizeUrl).Query)["state"];
            loopbackB.Deliver("code-second", stateB);
            Assert.Equal("completed", (await authB.WaitForLoginFlowAsync(startedB.FlowId, TestContext.Current.CancellationToken))?.Status);
            var newRevision = new ChatGptAccountMetadataStore(metadataPath).TryGet("default")?.CredentialRevision;
            Assert.False(string.IsNullOrWhiteSpace(newRevision));

            // Release Instance A's stale discovery response; it must not overwrite Instance B's revision or models.
            releaseDiscovery.TrySetResult();
            _ = await discoverTask;

            var afterRecord = new ChatGptAccountMetadataStore(metadataPath).TryGet("default");
            Assert.NotNull(afterRecord);
            Assert.Equal(newRevision, afterRecord.CredentialRevision);
            Assert.Equal("second@example.com", afterRecord.Email);
            Assert.NotNull(afterRecord.Models);
            Assert.Equal(["gpt-new-session"], afterRecord.Models.Select(static m => m.Id).ToArray());

            // Instance A's stale cached token must still be invalidated and replaced by jwtSecond.
            var resolvedFromA = await authA.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            Assert.Equal(jwtSecond, resolvedFromA.AccessToken);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ConcurrentMetadataTransactionAndUpsertNeverDeadlock()
    {
        var tempDir = CreateTempDir();
        try
        {
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var upsertContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new ChatGptAccountMetadataStore(
                metadataPath,
                lockAcquireTimeout: TimeSpan.FromSeconds(5),
                onCrossProcessLockContended: () => upsertContended.TrySetResult());
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var txEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var txTask = store.ExecuteWithCrossProcessLockAsync(async tx =>
            {
                txEntered.TrySetResult();
                await releaseTx.Task.WaitAsync(TestContext.Current.CancellationToken);
                tx.Upsert(new ChatGptAccountRecord("alpha", true, false, "a", "a@example.com", "plus", now + 3600, now));
                return true;
            }, TestContext.Current.CancellationToken);

            await txEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var upsertTask = Task.Run(
                () => store.Upsert(new ChatGptAccountRecord("beta", true, false, "b", "b@example.com", "team", now + 3600, now)),
                TestContext.Current.CancellationToken);

            // Deterministically wait until Upsert is actively contended on the cross-process file lock
            // while txTask holds it; only then allow txTask to acquire _gate.
            await upsertContended.Task.WaitAsync(TestContext.Current.CancellationToken);
            releaseTx.TrySetResult();
            await Task.WhenAll(txTask, upsertTask);

            Assert.Equal(["alpha", "beta"], store.List().Select(static item => item.Account).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ModelProfileListingIncludesPersistedChatGptModelsWithoutDuplicatingSyntheticDefault()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var jwt = BuildTestJwt("acct-multi", "multi@example.com", "team", DateTimeOffset.UtcNow.AddHours(1));
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-multi", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            metadata.Upsert(new ChatGptAccountRecord(
                "default",
                SignedIn: true,
                NeedsReauth: false,
                AccountId: "acct-multi",
                Email: "multi@example.com",
                PlanType: "team",
                ExpiresAtUnixSeconds: now + 3600,
                UpdatedAtUnixSeconds: now,
                Models:
                [
                    new ChatGptDiscoveredModel("gpt-6.3-astra", ContextWindow: 272000),
                    new ChatGptDiscoveredModel("gpt-6.2-sol", ContextWindow: 500000),
                    new ChatGptDiscoveredModel("gpt-6-luna", ContextWindow: 272000)
                ],
                StorageBackend: secrets.BackendWireName,
                CredentialRevision: "rev-multi"));

            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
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
            await using var app = builder.Build();
            var reloader = app.Services.GetRequiredService<MaieuticsConfigurationReloader>();
            var models = app.Services.GetRequiredService<MaieuticsModelCatalog>();
            await reloader.InitializeAsync(TestContext.Current.CancellationToken);
            await reloader.WaitForReloadCompletionAsync(0, TestContext.Current.CancellationToken);

            var sessionService = app.Services.GetRequiredService<FrontendSessionService>();
            var listed = sessionService.ListModelProfiles();

            // Synthetic default "chatgpt" covers gpt-6.3-astra once, while all other persisted models appear as @chatgpt/<id>.
            Assert.Contains(listed, static p => p is { Id: "chatgpt", Model: "gpt-6.3-astra" });
            Assert.DoesNotContain(listed, static p => p.Id == "@chatgpt/gpt-6.3-astra");
            Assert.Contains(listed, static p => p is { Id: "@chatgpt/gpt-6.2-sol", Model: "gpt-6.2-sol" });
            Assert.Contains(listed, static p => p is { Id: "@chatgpt/gpt-6-luna", Model: "gpt-6-luna" });

            // Selecting an automatic ChatGPT model via per-session profile override succeeds immediately.
            var resolved = models.PrepareProfileOverride("@chatgpt/gpt-6.2-sol");
            Assert.Equal("@chatgpt/gpt-6.2-sol", resolved);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void NormalizationPreservesNestedInputAndNonObjectBodies()
    {
        var payload = """{"input":[{"store":true,"text":"π","tools":[{"type":"apply_patch"}]}],"tool_choice":null}"""u8.ToArray();
        using var original = JsonDocument.Parse(payload);
        using var normalized = JsonDocument.Parse(ChatGptAuthTransportHandler.NormalizeResponsesPayload(payload));
        Assert.True(JsonElement.DeepEquals(original.RootElement.GetProperty("input"), normalized.RootElement.GetProperty("input")));
        Assert.Equal(JsonValueKind.Null, normalized.RootElement.GetProperty("tool_choice").ValueKind);
        var invalid = "{"u8.ToArray();
        Assert.True(ChatGptAuthTransportHandler.NormalizeResponsesPayload(invalid).Span.SequenceEqual(invalid));
    }

    [Fact]
    public void NormalizeResponsesPayloadStripsUnsupportedFieldsAndNormalizesCodexToolsAndReasoning()
    {
        var raw =
            """
            {
              "model": "gpt-6.3-astra",
              "store": true,
              "stream": false,
              "temperature": 0.7,
              "top_p": 0.9,
              "max_output_tokens": 2048,
              "user": "u-1",
              "metadata": {"k": "v"},
              "truncation": "auto",
              "service_tier": "default",
              "prompt_cache_retention": "24h",
              "reasoning": {"effort": "low", "summary": "concise"},
              "tools": [
                {
                  "type": "web_search_preview",
                  "search_context_size": "medium",
                  "user_location": {"type": "approximate", "country": "US"}
                },
                {"type": "apply_patch"},
                {"type": "function", "name": "read_file", "parameters": {"type": "object"}}
              ],
              "tool_choice": {"type": "apply_patch"},
              "input": [{"role": "user", "content": [{"type": "input_text", "text": "hi"}]}]
            }
            """;
        var normalized = ChatGptAuthTransportHandler.NormalizeResponsesPayload(Encoding.UTF8.GetBytes(raw));
        using var doc = JsonDocument.Parse(normalized);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(ChatGptProtocol.DefaultFallbackInstructions, root.GetProperty("instructions").GetString());
        Assert.False(root.TryGetProperty("temperature", out _));
        Assert.False(root.TryGetProperty("top_p", out _));
        Assert.False(root.TryGetProperty("max_output_tokens", out _));
        Assert.False(root.TryGetProperty("user", out _));
        Assert.False(root.TryGetProperty("metadata", out _));
        Assert.False(root.TryGetProperty("truncation", out _));
        Assert.False(root.TryGetProperty("service_tier", out _));
        Assert.False(root.TryGetProperty("prompt_cache_retention", out _));

        Assert.Equal("auto", root.GetProperty("reasoning").GetProperty("summary").GetString());
        var tools = root.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(2, tools.Length);
        Assert.Equal("web_search", tools[0].GetProperty("type").GetString());
        Assert.Equal("medium", tools[0].GetProperty("search_context_size").GetString());
        Assert.Equal("US", tools[0].GetProperty("user_location").GetProperty("country").GetString());
        Assert.Equal("function", tools[1].GetProperty("type").GetString());
        Assert.Equal("read_file", tools[1].GetProperty("name").GetString());
        // Stripping a forced apply_patch tool_choice narrows to "none" rather than widening to other tools.
        Assert.Equal("none", root.GetProperty("tool_choice").GetString());

        // Verify allowed_tools renames web_search_preview and removes apply_patch while keeping other allowed tools.
        var allowedRaw =
            """
            {
              "model": "gpt-6.3-astra",
              "tools": [
                {"type": "web_search_preview_2025_03_11"},
                {"type": "apply_patch"},
                {"type": "function", "name": "read_file"}
              ],
              "tool_choice": {
                "type": "allowed_tools",
                "mode": "auto",
                "tools": [
                  {"type": "web_search_preview_2025_03_11"},
                  {"type": "apply_patch"},
                  {"type": "function", "name": "read_file"}
                ]
              }
            }
            """;
        var allowedNormalized = ChatGptAuthTransportHandler.NormalizeResponsesPayload(Encoding.UTF8.GetBytes(allowedRaw));
        using var allowedDoc = JsonDocument.Parse(allowedNormalized);
        var remainingAllowed = allowedDoc.RootElement
            .GetProperty("tool_choice")
            .GetProperty("tools")
            .EnumerateArray()
            .ToArray();
        Assert.Equal(2, remainingAllowed.Length);
        Assert.Equal("web_search", remainingAllowed[0].GetProperty("type").GetString());
        Assert.Equal("function", remainingAllowed[1].GetProperty("type").GetString());

        // Verify direct web_search_preview tool_choice object is renamed in sync with tools.
        var webSearchChoiceRaw =
            """
            {
              "model": "gpt-6.3-astra",
              "tools": [{"type": "web_search_preview"}],
              "tool_choice": {"type": "web_search_preview"}
            }
            """;
        using var webSearchChoiceDoc = JsonDocument.Parse(
            ChatGptAuthTransportHandler.NormalizeResponsesPayload(Encoding.UTF8.GetBytes(webSearchChoiceRaw)));
        Assert.Equal("web_search", webSearchChoiceDoc.RootElement.GetProperty("tool_choice").GetProperty("type").GetString());

        // Verify emptying allowed_tools sets tool_choice to "none" instead of deleting the restriction.
        var emptiedAllowedRaw =
            """
            {
              "model": "gpt-6.3-astra",
              "tools": [{"type": "apply_patch"}, {"type": "function", "name": "read_file"}],
              "tool_choice": {
                "type": "allowed_tools",
                "mode": "auto",
                "tools": [{"type": "apply_patch"}]
              }
            }
            """;
        using var emptiedAllowedDoc = JsonDocument.Parse(
            ChatGptAuthTransportHandler.NormalizeResponsesPayload(Encoding.UTF8.GetBytes(emptiedAllowedRaw)));
        Assert.Equal("none", emptiedAllowedDoc.RootElement.GetProperty("tool_choice").GetString());

        // Verify removing the sole tool converts tool_choice:"required" to "none".
        var requiredSoleToolRaw =
            """
            {
              "model": "gpt-6.3-astra",
              "tools": [{"type": "apply_patch"}],
              "tool_choice": "required"
            }
            """;
        using var requiredSoleToolDoc = JsonDocument.Parse(
            ChatGptAuthTransportHandler.NormalizeResponsesPayload(Encoding.UTF8.GetBytes(requiredSoleToolRaw)));
        Assert.Empty(requiredSoleToolDoc.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("none", requiredSoleToolDoc.RootElement.GetProperty("tool_choice").GetString());
    }

    [Fact(Timeout = 15_000)]
    public async Task ChatGptProbeDisablesApplyPatchAndClientKeepsStandardEditToolsVisible()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var jwt = BuildTestJwt("acct-edit", "edit@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-edit", null, now + 3600),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            metadata.Upsert(new ChatGptAccountRecord(
                "default", true, false, "acct-edit", "edit@example.com", "plus", now + 3600, now,
                StorageBackend: secrets.BackendWireName, CredentialRevision: "rev-edit"));

            var capturedBodies = new List<string>();
            var backend = new StubHttpMessageHandler(async (req, ct) =>
            {
                if (req.Content is not null)
                    capturedBodies.Add(await req.Content.ReadAsStringAsync(ct));

                var sse =
                    "event: response.created\n" +
                    "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"gpt-6.3-astra\",\"output\":[]}}\n\n" +
                    "event: response.completed\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"gpt-6.3-astra\",\"output\":[{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\",\"annotations\":[]}]}]}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            });

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var factory = new ChatGptChatClientFactory(auth, innerHandlerFactory: () => backend);
            var source = factory.CreateSynthetic("default");

            // Probe must report ApplyPatch=false even when upstream accepts every probe request.
            var probeReport = await ((IEndpointProbeSource)source).ProbeAsync(
                "gpt-6.3-astra",
                TestContext.Current.CancellationToken);
            Assert.True(probeReport.Capabilities.Responses);
            Assert.False(probeReport.Capabilities.ApplyPatch);

            // Even if resolvedCapabilities contains ApplyPatch, ChatGPT client must keep write_text and edit_text visible.
            capturedBodies.Clear();
            using var client = source.Create("gpt-6.3-astra", ["ApplyPatch"]);
            var tools = new AITool[]
            {
                AIFunctionFactory.Create((string patch) => patch, ApplyPatchFunctions.ToolName, "Apply patch"),
                AIFunctionFactory.Create((string path, string content) => path + content, "write_text", "Write text"),
                AIFunctionFactory.Create((string path, string oldText, string newText) => path + oldText + newText, "edit_text", "Edit text")
            };
            _ = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Edit a file")],
                new ChatOptions { Tools = tools },
                TestContext.Current.CancellationToken);

            var sentPayload = Assert.Single(capturedBodies);
            using var doc = JsonDocument.Parse(sentPayload);
            var sentToolNames = doc.RootElement
                .GetProperty("tools")
                .EnumerateArray()
                .Select(static tool => tool.TryGetProperty("name", out var name) ? name.GetString() : tool.GetProperty("type").GetString())
                .ToArray();
            Assert.Contains("write_text", sentToolNames);
            Assert.Contains("edit_text", sentToolNames);
            Assert.DoesNotContain(ApplyPatchFunctions.ToolName, sentToolNames);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogResponsesErrorPreservesPartiallyReadBodyWhenPreReadFails()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var jwt = BuildTestJwt("acct-partial", "partial@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-partial", null, now + 3600),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            metadata.Upsert(new ChatGptAccountRecord(
                "default", true, false, "acct-partial", "partial@example.com", "plus", now + 3600, now,
                StorageBackend: secrets.BackendWireName, CredentialRevision: "rev-partial"));

            const string part1 = "{\"error\":{\"type\":\"invalid_request_error\",";
            const string part2 = "\"code\":\"unsupported_parameter\"}}";
            var inner = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StreamContent(new FailOnceBetweenChunksStream(
                        Encoding.UTF8.GetBytes(part1),
                        Encoding.UTF8.GetBytes(part2)))
                }));

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var logger = new CapturingLogger();
            using var handler = new ChatGptAuthTransportHandler(
                auth,
                "default",
                workspaceId: null,
                ChatGptProtocol.DefaultOriginator,
                innerHandler: inner,
                logger: logger);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://chatgpt.com/backend-api/codex/responses");
            req.Content = new StringContent("{\"model\":\"gpt-6.3-astra\"}", Encoding.UTF8, "application/json");
            using var resp = await invoker.SendAsync(req, TestContext.Current.CancellationToken);
            var fullBody = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            // Downstream caller must still receive part1 + part2 intact after LogResponsesErrorAsync hit an IO error mid-read.
            Assert.Equal(part1 + part2, fullBody);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogResponsesErrorDisposesResponseWhenCanceledDuringPreRead()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var jwt = BuildTestJwt("acct-cancel", "cancel@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-cancel", null, now + 3600),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            metadata.Upsert(new ChatGptAccountRecord(
                "default", true, false, "acct-cancel", "cancel@example.com", "plus", now + 3600, now,
                StorageBackend: secrets.BackendWireName, CredentialRevision: "rev-cancel"));

            var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var contentDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingStream = new CancelableTrackingStream(
                Encoding.UTF8.GetBytes("{\"error\":"),
                readEntered,
                streamDisposed);
            var trackingContent = new TrackingStreamContent(blockingStream, contentDisposed);

            var inner = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = trackingContent
                }));

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var logger = new CapturingLogger();
            using var handler = new ChatGptAuthTransportHandler(
                auth,
                "default",
                workspaceId: null,
                ChatGptProtocol.DefaultOriginator,
                innerHandler: inner,
                logger: logger);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://chatgpt.com/backend-api/codex/responses");
            req.Content = new StringContent("{\"model\":\"gpt-6.3-astra\"}", Encoding.UTF8, "application/json");
            var sendTask = invoker.SendAsync(req, cts.Token);

            await readEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);
            await streamDisposed.Task.WaitAsync(TestContext.Current.CancellationToken);
            await contentDisposed.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ReloginWithDifferentAccountDoesNotInheritPreviousAccountModelsWhenDiscoveryFails()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-pro", "pro@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecond = BuildTestJwt("acct-plus", "plus@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecondRefreshed = BuildTestJwt("acct-plus", "plus@example.com", "plus", DateTimeOffset.UtcNow.AddHours(2));

            var loginAttempt = 0;
            var oauthHandler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri?.AbsolutePath == "/oauth/token")
                {
                    var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                    if (body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                    {
                        return Task.FromResult(JsonResponse(
                            $"{{\"access_token\":\"{jwtSecondRefreshed}\",\"refresh_token\":\"ref-2b\",\"expires_in\":3600}}"));
                    }

                    var attempt = Interlocked.Increment(ref loginAttempt);
                    var jwt = attempt == 1 ? jwtFirst : jwtSecond;
                    return Task.FromResult(JsonResponse(
                        $"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-{attempt}\",\"expires_in\":3600}}"));
                }

                // First account discovers gpt-pro-only; second account's initial discovery fails with HTTP 500.
                if (Volatile.Read(ref loginAttempt) == 1)
                {
                    return Task.FromResult(JsonResponse(
                        """{"models":[{"slug":"gpt-pro-only","priority":1,"visibility":"list","supported_in_api":true}]}"""));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            });

            var loopback1 = new FakeLoopbackListenerFactory();
            await using var auth1 = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback1);

            var start1 = await auth1.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(start1.AuthorizeUrl);
            var state1 = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(start1.AuthorizeUrl).Query)["state"];
            loopback1.Deliver("code-1", state1);
            Assert.Equal("completed", (await auth1.WaitForLoginFlowAsync(start1.FlowId, TestContext.Current.CancellationToken))?.Status);
            Assert.Equal(["gpt-pro-only"], auth1.GetCachedModels("default").Select(static m => m.Id).ToArray());

            // Directly re-login into the same slot with a different ChatGPT account whose initial discovery fails.
            var loopback2 = new FakeLoopbackListenerFactory();
            await using var auth2 = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandler),
                loopbackFactory: loopback2);

            var start2 = await auth2.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(start2.AuthorizeUrl);
            var state2 = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(start2.AuthorizeUrl).Query)["state"];
            loopback2.Deliver("code-2", state2);
            Assert.Equal("completed", (await auth2.WaitForLoginFlowAsync(start2.FlowId, TestContext.Current.CancellationToken))?.Status);

            var secondSummary = auth2.GetAccount("default");
            Assert.NotNull(secondSummary);
            Assert.Equal("acct-plus", secondSummary.AccountId);
            Assert.Equal("plus@example.com", secondSummary.Email);
            Assert.Equal("plus", secondSummary.PlanType);
            // Must NOT inherit the previous account's models!
            Assert.Empty(auth2.GetCachedModels("default"));

            // Recording models for acct-plus and then refreshing tokens on the SAME account preserves its models.
            var rev = auth2.GetCredentialRevision("default");
            Assert.True(await auth2.RecordDiscoveredModelsAsync(
                "default",
                [new ChatGptDiscoveredModel("gpt-plus-model")],
                rev,
                expectedUpdatedAtUnixSeconds: null,
                TestContext.Current.CancellationToken));
            var initialToken = await auth2.AcquireAccessTokenAsync("default", null, TestContext.Current.CancellationToken);
            var refreshedToken = await auth2.AcquireAccessTokenAsync("default", initialToken.Generation, TestContext.Current.CancellationToken);
            Assert.Equal(jwtSecondRefreshed, refreshedToken.AccessToken);
            Assert.Equal(["gpt-plus-model"], auth2.GetCachedModels("default").Select(static m => m.Id).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task LogResponsesErrorLogsOnlyStructuredCodeAndNeverRawErrorBody()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var metadata = new ChatGptAccountMetadataStore(metadataPath);
            var jwt = BuildTestJwt("acct-log", "log@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await secrets.SetAsync(
                new SecretKey("chatgpt", "default"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptTokenSecret(jwt, "ref-log", null, now + 3600),
                    ChatGptJsonContext.Default.ChatGptTokenSecret),
                TestContext.Current.CancellationToken);
            metadata.Upsert(new ChatGptAccountRecord(
                "default", true, false, "acct-log", "log@example.com", "plus", now + 3600, now,
                StorageBackend: secrets.BackendWireName, CredentialRevision: "rev-log"));

            await using var auth = new ChatGptAuthService(secrets, metadata);
            var logger = new CapturingLogger();
            var step = 0;
            var oversizedPayload = new string('X', ProviderErrors.MaximumErrorBodyBytes + 512) + "SECRET_TAIL_MARKER";
            var inner = new StubHttpMessageHandler((_, _) =>
            {
                var current = Interlocked.Increment(ref step);
                if (current == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"error":{"type":"invalid_request_error","code":"unsupported_parameter","message":"secret-user-input-42"}}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                if (current == 2)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"detail":"reasoning is not supported for secret-param-99"}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                // Unknown Content-Length stream larger than MaximumErrorBodyBytes.
                var stream = new MemoryStream(Encoding.UTF8.GetBytes(oversizedPayload));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StreamContent(stream)
                });
            });

            using var handler = new ChatGptAuthTransportHandler(
                auth,
                "default",
                workspaceId: null,
                ChatGptProtocol.DefaultOriginator,
                innerHandler: inner,
                logger: logger);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            using (var req1 = new HttpRequestMessage(HttpMethod.Post, "https://chatgpt.com/backend-api/codex/responses"))
            {
                req1.Content = new StringContent("{\"model\":\"gpt-6.3-astra\"}", Encoding.UTF8, "application/json");
                using var resp1 = await invoker.SendAsync(req1, TestContext.Current.CancellationToken);
                var body1 = await resp1.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                Assert.Contains("secret-user-input-42", body1);
            }

            using (var req2 = new HttpRequestMessage(HttpMethod.Post, "https://chatgpt.com/backend-api/codex/responses"))
            {
                req2.Content = new StringContent("{\"model\":\"gpt-6.3-astra\"}", Encoding.UTF8, "application/json");
                using var resp2 = await invoker.SendAsync(req2, TestContext.Current.CancellationToken);
                var body2 = await resp2.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                Assert.Contains("secret-param-99", body2);
            }

            using (var req3 = new HttpRequestMessage(HttpMethod.Post, "https://chatgpt.com/backend-api/codex/responses"))
            {
                req3.Content = new StringContent("{\"model\":\"gpt-6.3-astra\"}", Encoding.UTF8, "application/json");
                using var resp3 = await invoker.SendAsync(req3, TestContext.Current.CancellationToken);
                var body3 = await resp3.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                Assert.Equal(oversizedPayload, body3);
            }

            Assert.Equal(3, logger.Messages.Count);
            Assert.Contains("HTTP 400", logger.Messages[0]);
            Assert.Contains("type=invalid_request_error", logger.Messages[0]);
            Assert.Contains("code=unsupported_parameter", logger.Messages[0]);
            Assert.DoesNotContain("secret-user-input-42", logger.Messages[0]);

            Assert.Contains("HTTP 400", logger.Messages[1]);
            Assert.Contains("code=unsupported_reasoning", logger.Messages[1]);
            Assert.DoesNotContain("secret-param-99", logger.Messages[1]);

            Assert.Contains("HTTP 500", logger.Messages[2]);
            Assert.Contains("type=none", logger.Messages[2]);
            Assert.Contains("code=none", logger.Messages[2]);
            Assert.DoesNotContain("SECRET_TAIL_MARKER", logger.Messages[2]);
            Assert.DoesNotContain("XXXX", logger.Messages[2]);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task StaleModelDiscoveryDoesNotPolluteRuntimeDiscoveryCacheAfterRelogin()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecond = BuildTestJwt("acct-second", "second@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));
            var jwtThird = BuildTestJwt("acct-third", "third@example.com", "team", DateTimeOffset.UtcNow.AddHours(1));

            var discoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var loopbackA = new FakeLoopbackListenerFactory();
            var oauthHandlerA = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            var loopbackB = new FakeLoopbackListenerFactory();
            var loginBCount = 0;
            var oauthHandlerB = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri?.AbsolutePath == "/oauth/token")
                {
                    var current = Interlocked.Increment(ref loginBCount);
                    var jwt = current == 1 ? jwtSecond : jwtThird;
                    return Task.FromResult(JsonResponse($"{{\"access_token\":\"{jwt}\",\"refresh_token\":\"ref-{current}\",\"expires_in\":3600}}"));
                }

                return Task.FromResult(JsonResponse(
                    loginBCount == 1
                        ? "{\"models\":[{\"slug\":\"gpt-second-session\",\"priority\":1,\"visibility\":\"list\",\"supported_in_api\":true}]}"
                        : "{\"models\":[{\"slug\":\"gpt-third-session\",\"priority\":1,\"visibility\":\"list\",\"supported_in_api\":true}]}"));
            });

            var discoveryHandlerA = new StubHttpMessageHandler(async (req, ct) =>
            {
                var token = req.Headers.Authorization?.Parameter;
                if (token == jwtFirst)
                {
                    discoveryEntered.TrySetResult();
                    await releaseDiscovery.Task.WaitAsync(ct);
                    return JsonResponse(
                        """{"models":[{"slug":"gpt-stale-session","priority":1,"visibility":"list","supported_in_api":true}]}""");
                }

                if (token == jwtSecond)
                {
                    return JsonResponse(
                        """{"models":[{"slug":"gpt-second-session","priority":1,"visibility":"list","supported_in_api":true}]}""");
                }

                return JsonResponse(
                    """{"models":[{"slug":"gpt-third-session","priority":1,"visibility":"list","supported_in_api":true}]}""");
            });

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerB),
                loopbackFactory: loopbackB);

            // Instance A signs in first.
            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            Assert.Equal("completed", (await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken))?.Status);

            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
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
            builder.Services.Replace(ServiceDescriptor.Singleton(authA));
            for (var i = builder.Services.Count - 1; i >= 0; i--)
            {
                if (builder.Services[i].ServiceType == typeof(IConfiguredChatClientFactory) &&
                    builder.Services[i].ImplementationType == typeof(ChatGptChatClientFactory))
                {
                    builder.Services.RemoveAt(i);
                }
            }
            builder.Services.AddSingleton<IConfiguredChatClientFactory>(
                new ChatGptChatClientFactory(authA, innerHandlerFactory: () => discoveryHandlerA));

            await using var app = builder.Build();
            var reloader = app.Services.GetRequiredService<MaieuticsConfigurationReloader>();
            var models = app.Services.GetRequiredService<MaieuticsModelCatalog>();
            await reloader.InitializeAsync(TestContext.Current.CancellationToken);
            await reloader.WaitForReloadCompletionAsync(0, TestContext.Current.CancellationToken);

            // Start discovery on Instance A while Revision 1 is active; pause in-flight.
            var discoverTask = models.GetDiscoveredModelsAsync("chatgpt", refresh: true, TestContext.Current.CancellationToken).AsTask();
            await discoveryEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Instance B logs out and re-logs in under Revision 2.
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));
            var startedB1 = await authB.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB1.AuthorizeUrl);
            var stateB1 = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB1.AuthorizeUrl).Query)["state"];
            loopbackB.Deliver("code-second", stateB1);
            Assert.Equal("completed", (await authB.WaitForLoginFlowAsync(startedB1.FlowId, TestContext.Current.CancellationToken))?.Status);

            // Release Instance A's stale discovery response.
            releaseDiscovery.TrySetResult();
            var firstGroups = await discoverTask;
            Assert.Single(firstGroups);
            Assert.DoesNotContain(firstGroups[0].Models, static m => m.Id == "gpt-stale-session");
            Assert.Contains(firstGroups[0].Models, static m => m.Id == "gpt-second-session");

            // Runtime _discoveryCache must NOT contain the stale session's models; refresh:false returns Revision 2's models.
            var secondGroups = await models.GetDiscoveredModelsAsync("chatgpt", refresh: false, TestContext.Current.CancellationToken);
            Assert.Single(secondGroups);
            Assert.Equal(["gpt-second-session"], secondGroups[0].Models.Select(static m => m.Id).ToArray());

            // Now Revision 2 IS cached in _discoveryCache. Instance B re-logs in under Revision 3:
            // Instance A's cached entry must invalidate immediately without waiting for TTL.
            var loopbackB2 = new FakeLoopbackListenerFactory();
            await using var authB2 = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerB),
                loopbackFactory: loopbackB2);
            Assert.True(await authB2.LogoutAsync("default", TestContext.Current.CancellationToken));
            var startedB2 = await authB2.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB2.AuthorizeUrl);
            var stateB2 = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB2.AuthorizeUrl).Query)["state"];
            loopbackB2.Deliver("code-third", stateB2);
            Assert.Equal("completed", (await authB2.WaitForLoginFlowAsync(startedB2.FlowId, TestContext.Current.CancellationToken))?.Status);

            var thirdGroups = await models.GetDiscoveredModelsAsync("chatgpt", refresh: false, TestContext.Current.CancellationToken);
            Assert.Single(thirdGroups);
            Assert.Equal(["gpt-third-session"], thirdGroups[0].Models.Select(static m => m.Id).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ModelDiscoveryRecoversSyntheticChatGptSourceAfterCrossProcessRelogin()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secrets = new InMemorySecretStore();
            var metadataPath = Path.Combine(tempDir, "credentials", "chatgpt-accounts.json");
            var jwtFirst = BuildTestJwt("acct-first", "first@example.com", "plus", DateTimeOffset.UtcNow.AddHours(1));
            var jwtSecond = BuildTestJwt("acct-second", "second@example.com", "pro", DateTimeOffset.UtcNow.AddHours(1));

            var loopbackA = new FakeLoopbackListenerFactory();
            var oauthHandlerA = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtFirst}\",\"refresh_token\":\"ref-first\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[]}")));

            var loopbackB = new FakeLoopbackListenerFactory();
            var oauthHandlerB = new StubHttpMessageHandler((req, _) =>
                Task.FromResult(req.RequestUri?.AbsolutePath == "/oauth/token"
                    ? JsonResponse($"{{\"access_token\":\"{jwtSecond}\",\"refresh_token\":\"ref-second\",\"expires_in\":3600}}")
                    : JsonResponse("{\"models\":[{\"slug\":\"gpt-recovered-session\",\"priority\":1,\"visibility\":\"list\",\"supported_in_api\":true}]}")));

            var discoveryHandler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    """{"models":[{"slug":"gpt-recovered-session","priority":1,"visibility":"list","supported_in_api":true}]}""")));

            await using var authA = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerA),
                loopbackFactory: loopbackA);
            await using var authB = new ChatGptAuthService(
                secrets,
                new ChatGptAccountMetadataStore(metadataPath),
                oauthHttpClient: new HttpClient(oauthHandlerB),
                loopbackFactory: loopbackB);

            var startedA = await authA.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedA.AuthorizeUrl);
            var stateA = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedA.AuthorizeUrl).Query)["state"];
            loopbackA.Deliver("code-first", stateA);
            Assert.Equal("completed", (await authA.WaitForLoginFlowAsync(startedA.FlowId, TestContext.Current.CancellationToken))?.Status);

            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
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
            builder.Services.Replace(ServiceDescriptor.Singleton(authA));
            for (var i = builder.Services.Count - 1; i >= 0; i--)
            {
                if (builder.Services[i].ServiceType == typeof(IConfiguredChatClientFactory) &&
                    builder.Services[i].ImplementationType == typeof(ChatGptChatClientFactory))
                {
                    builder.Services.RemoveAt(i);
                }
            }
            builder.Services.AddSingleton<IConfiguredChatClientFactory>(
                new ChatGptChatClientFactory(authA, innerHandlerFactory: () => discoveryHandler));

            await using var app = builder.Build();
            var reloader = app.Services.GetRequiredService<MaieuticsConfigurationReloader>();
            var models = app.Services.GetRequiredService<MaieuticsModelCatalog>();
            await reloader.InitializeAsync(TestContext.Current.CancellationToken);
            await reloader.WaitForReloadCompletionAsync(0, TestContext.Current.CancellationToken);

            // Simulate a reload observing the brief signed-out window during another instance's re-login.
            Assert.True(await authB.LogoutAsync("default", TestContext.Current.CancellationToken));
            await reloader.ReloadNowAsync(TestContext.Current.CancellationToken);

            var startedB = await authB.StartLoginAsync("default", ChatGptLoginMode.Pkce, TestContext.Current.CancellationToken);
            Assert.NotNull(startedB.AuthorizeUrl);
            var stateB = HttpChatGptLoopbackListenerFactory.ParseQuery(new Uri(startedB.AuthorizeUrl).Query)["state"];
            loopbackB.Deliver("code-second", stateB);
            Assert.Equal("completed", (await authB.WaitForLoginFlowAsync(startedB.FlowId, TestContext.Current.CancellationToken))?.Status);

            var groups = await models.GetDiscoveredModelsAsync("chatgpt", refresh: false, TestContext.Current.CancellationToken);
            Assert.Single(groups);
            Assert.Equal(["gpt-recovered-session"], groups[0].Models.Select(static m => m.Id).ToArray());
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ResolvingOAuthServiceDoesNotAcquireTheSharedResourceHttpClient()
    {
        var tempDir = CreateTempDir();
        try
        {
            var workspaceDir = Path.Combine(tempDir, "workspace");
            var configPath = Path.Combine(tempDir, "maieutics.json");
            Directory.CreateDirectory(workspaceDir);
            await File.WriteAllTextAsync(
                configPath,
                "{\"Maieutics\":{\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}}}",
                TestContext.Current.CancellationToken);

            var sharedClientCreations = 0;
            var builder = TestMaieuticsHost.CreateApplicationBuilder(
            [
                "--config", configPath,
                "--Maieutics:Secrets:Backend=file",
                "--Maieutics:Agent:Persistence:Enabled=false"
            ]);
            builder.Services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new InMemorySecretStore()));
            builder.Services.Replace(ServiceDescriptor.Singleton<HttpClient>(_ =>
            {
                Interlocked.Increment(ref sharedClientCreations);
                return new HttpClient();
            }));

            await using var app = builder.Build();

            var auth = app.Services.GetRequiredService<ChatGptAuthService>();
            Assert.NotNull(auth);
            Assert.Equal(0, sharedClientCreations);

            _ = app.Services.GetRequiredService<HttpClient>();
            Assert.Equal(1, sharedClientCreations);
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

    private sealed class CancelableTrackingStream(
        byte[] firstChunk,
        TaskCompletionSource secondReadEntered,
        TaskCompletionSource disposed) : Stream
    {
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                firstChunk.CopyTo(buffer.Span);
                return firstChunk.Length;
            }

            secondReadEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingStreamContent(Stream stream, TaskCompletionSource disposed) : StreamContent(stream)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private sealed class FailOnceBetweenChunksStream(byte[] firstChunk, byte[] secondChunk) : Stream
    {
        private int _stage;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var stage = _stage++;
            if (stage == 0)
            {
                firstChunk.CopyTo(buffer);
                return firstChunk.Length;
            }

            if (stage == 1)
                throw new IOException("Simulated transient read failure during diagnostic pre-read.");

            if (stage == 2)
            {
                secondChunk.CopyTo(buffer);
                return secondChunk.Length;
            }

            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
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
