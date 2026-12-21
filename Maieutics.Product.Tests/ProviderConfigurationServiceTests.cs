using System.Text;
using System.Text.Json;
using Maieutics.Configuration;
using Maieutics.Plugins;
using Maieutics.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maieutics.Product.Tests;

public sealed class ProviderConfigurationServiceTests
{
    [Fact(Timeout = 15_000)]
    public async Task UpsertSourceStoresApiKeyInSecretStoreNotInConfigFileAndHotReloads()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "maieutics.json");
            var secrets = new InMemorySecretStore();
            await using var app = await BuildTestAppAsync(tempDir, configPath, secrets, TestContext.Current.CancellationToken);
            var service = app.Services.GetRequiredService<ProviderConfigurationService>();
            var apiKeySecrets = app.Services.GetRequiredService<ApiKeySecretStore>();

            var initial = await service.GetSnapshotAsync(TestContext.Current.CancellationToken);
            Assert.True(initial.Writable);
            Assert.False(initial.UsesLegacySchema);
            Assert.Empty(initial.Sources);

            var afterSource = await service.UpsertSourceAsync(
                "openai",
                new ProviderSourceUpsertRequest(
                    Provider: "OpenAI",
                    ApiKey: "sk-secret-value-123",
                    ClearApiKey: false,
                    Endpoint: "https://api.example.test/v1/",
                    Vendor: null,
                    ApiFlavor: "ChatCompletions",
                    Authentication: "ApiKey",
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: 4096,
                    ReasoningEffort: "medium",
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: null,
                    PromptCaching: null,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);

            var source = Assert.Single(afterSource.Sources);
            Assert.Equal("openai", source.Id);
            Assert.Equal("OpenAI", source.Provider);
            Assert.Equal("secret-store", source.CredentialSource);
            Assert.True(source.HasApiKey);
            Assert.Equal("ChatCompletions", source.ApiFlavor);
            Assert.Equal("https://api.example.test/v1/", source.Endpoint);

            // Verify plaintext API key never touches maieutics.json.
            var rawJson = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("sk-secret-value-123", rawJson, StringComparison.Ordinal);
            Assert.Contains("\"ApiKeySecret\": \"openai\"", rawJson, StringComparison.Ordinal);

            // Verify secret is stored in secret store under api-key namespace.
            Assert.Equal("sk-secret-value-123", await apiKeySecrets.TryGetAsync("openai", TestContext.Current.CancellationToken));

            // Updating source without sending a new API key preserves the stored secret.
            var updated = await service.UpsertSourceAsync(
                "openai",
                new ProviderSourceUpsertRequest(
                    Provider: "OpenAI",
                    ApiKey: null,
                    ClearApiKey: false,
                    Endpoint: "https://api2.example.test/v1/",
                    Vendor: "deepseek",
                    ApiFlavor: "ChatCompletions",
                    Authentication: "ApiKey",
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: 8192,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: null,
                    PromptCaching: null,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);

            var updatedSource = Assert.Single(updated.Sources);
            Assert.Equal("https://api2.example.test/v1/", updatedSource.Endpoint);
            Assert.Equal("deepseek", updatedSource.Vendor);
            Assert.True(updatedSource.HasApiKey);
            Assert.Equal("sk-secret-value-123", await apiKeySecrets.TryGetAsync("openai", TestContext.Current.CancellationToken));

            // Add profile, verify auto-default, add second profile, switch default, then cascade-delete source.
            var withFirstProfile = await service.UpsertProfileAsync(
                "fast",
                new ProviderProfileUpsertRequest("openai", "gpt-5-mini", 4096, "low", 128000, false, false, null, false),
                TestContext.Current.CancellationToken);
            Assert.Equal("fast", withFirstProfile.DefaultProfile);
            Assert.Single(withFirstProfile.Profiles);

            var withSecondProfile = await service.UpsertProfileAsync(
                "smart",
                new ProviderProfileUpsertRequest("openai", "gpt-5", null, "high", null, false, false, null, false),
                TestContext.Current.CancellationToken);
            Assert.Equal("fast", withSecondProfile.DefaultProfile);
            Assert.Equal(2, withSecondProfile.Profiles.Count);

            var switched = await service.SetDefaultProfileAsync("smart", TestContext.Current.CancellationToken);
            Assert.Equal("smart", switched.DefaultProfile);

            // Deleting source without deleteProfiles=true must reject while profiles reference it.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.DeleteSourceAsync("openai", deleteProfiles: false, TestContext.Current.CancellationToken));

            // Cascading delete removes profiles, clears default, removes source, and deletes secret.
            var afterDelete = await service.DeleteSourceAsync("openai", deleteProfiles: true, TestContext.Current.CancellationToken);
            Assert.Empty(afterDelete.Sources);
            Assert.Empty(afterDelete.Profiles);
            Assert.Equal(string.Empty, afterDelete.DefaultProfile);
            Assert.Null(await apiKeySecrets.TryGetAsync("openai", TestContext.Current.CancellationToken));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task UpsertAnthropicAndGoogleSourcesWorkWithSecretStore()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "maieutics.json");
            var secrets = new InMemorySecretStore();
            await using var app = await BuildTestAppAsync(tempDir, configPath, secrets, TestContext.Current.CancellationToken);
            var service = app.Services.GetRequiredService<ProviderConfigurationService>();

            await service.UpsertSourceAsync(
                "claude",
                new ProviderSourceUpsertRequest(
                    Provider: "Anthropic",
                    ApiKey: "sk-ant-test-key",
                    ClearApiKey: false,
                    Endpoint: null,
                    Vendor: null,
                    ApiFlavor: null,
                    Authentication: null,
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: 16384,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: "medium",
                    ThinkingLevel: null,
                    PromptCaching: true,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);

            var snapshot = await service.UpsertSourceAsync(
                "gemini",
                new ProviderSourceUpsertRequest(
                    Provider: "Google",
                    ApiKey: "AIza-test-key",
                    ClearApiKey: false,
                    Endpoint: null,
                    Vendor: null,
                    ApiFlavor: null,
                    Authentication: null,
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: 8192,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: "high",
                    PromptCaching: null,
                    IncludeThoughts: true,
                    GoogleSearch: true,
                    CachedContent: null),
                TestContext.Current.CancellationToken);

            Assert.Equal(2, snapshot.Sources.Count);
            Assert.Contains(snapshot.Sources, s => s.Id == "claude" && s.Provider == "Anthropic" && s.HasApiKey);
            Assert.Contains(snapshot.Sources, s => s.Id == "gemini" && s.Provider == "Google" && s.HasApiKey);

            var rawJson = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("sk-ant-test-key", rawJson, StringComparison.Ordinal);
            Assert.DoesNotContain("AIza-test-key", rawJson, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task SharedApiKeySecretSurvivesSourceDeletionEntraSwitchAndForksOnKeyRotation()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
            Directory.CreateDirectory(workspaceDir);

            var secrets = new InMemorySecretStore();
            await secrets.SetAsync(
                new SecretKey(ApiKeySecretStore.SecretNamespace, "shared-openai"),
                Encoding.UTF8.GetBytes("sk-shared-key"),
                TestContext.Current.CancellationToken);

            var initialJson =
                "{" +
                "\"Maieutics\":{" +
                "\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}," +
                "\"Sources\":{" +
                "\"openai-a\":{\"Provider\":\"OpenAI\",\"ApiKeySecret\":\"shared-openai\",\"Endpoint\":\"https://a.example.test/v1/\"}," +
                "\"openai-b\":{\"Provider\":\"OpenAI\",\"ApiKeySecret\":\"shared-openai\",\"Endpoint\":\"https://b.example.test/v1/\"}," +
                "\"openai-c\":{\"Provider\":\"OpenAI\",\"ApiKeySecret\":\"shared-openai\",\"Endpoint\":\"https://c.example.test/v1/\"}" +
                "}" +
                "}" +
                "}";
            await using var app = await BuildTestAppAsync(
                tempDir,
                configPath,
                secrets,
                TestContext.Current.CancellationToken,
                initialJson);
            var service = app.Services.GetRequiredService<ProviderConfigurationService>();
            var apiKeySecrets = app.Services.GetRequiredService<ApiKeySecretStore>();

            // Switching openai-a to EntraId must keep the shared secret for openai-b and openai-c.
            await service.UpsertSourceAsync(
                "openai-a",
                new ProviderSourceUpsertRequest(
                    Provider: "OpenAI",
                    ApiKey: null,
                    ClearApiKey: false,
                    Endpoint: "https://a.example.test/openai/v1/",
                    Vendor: null,
                    ApiFlavor: "Responses",
                    Authentication: "EntraId",
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: null,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: null,
                    PromptCaching: null,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);
            Assert.Equal("sk-shared-key", await apiKeySecrets.TryGetAsync("shared-openai", TestContext.Current.CancellationToken));

            // Rotating openai-b's API key allocates a dedicated secret instead of overwriting shared-openai.
            await service.UpsertSourceAsync(
                "openai-b",
                new ProviderSourceUpsertRequest(
                    Provider: "OpenAI",
                    ApiKey: "sk-b-dedicated",
                    ClearApiKey: false,
                    Endpoint: "https://b.example.test/v1/",
                    Vendor: null,
                    ApiFlavor: "Responses",
                    Authentication: "ApiKey",
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: null,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: null,
                    PromptCaching: null,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);
            Assert.Equal("sk-shared-key", await apiKeySecrets.TryGetAsync("shared-openai", TestContext.Current.CancellationToken));
            Assert.Equal("sk-b-dedicated", await apiKeySecrets.TryGetAsync("openai-b", TestContext.Current.CancellationToken));

            // Deleting openai-b keeps shared-openai intact for openai-c, while deleting openai-b's dedicated secret.
            await service.DeleteSourceAsync("openai-b", deleteProfiles: false, TestContext.Current.CancellationToken);
            Assert.Equal("sk-shared-key", await apiKeySecrets.TryGetAsync("shared-openai", TestContext.Current.CancellationToken));
            Assert.Null(await apiKeySecrets.TryGetAsync("openai-b", TestContext.Current.CancellationToken));

            // Deleting the last remaining referencing source (openai-c) removes shared-openai.
            await service.DeleteSourceAsync("openai-c", deleteProfiles: false, TestContext.Current.CancellationToken);
            Assert.Null(await apiKeySecrets.TryGetAsync("shared-openai", TestContext.Current.CancellationToken));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task RejectedAndCancelledUpdatesRestoreSecretBeforeReloadAndPreserveUnixPermissions()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
            Directory.CreateDirectory(workspaceDir);

            var innerSecrets = new InMemorySecretStore();
            var observingSecrets = new ObservingSecretStore(innerSecrets);
            await innerSecrets.SetAsync(
                new SecretKey(ApiKeySecretStore.SecretNamespace, "openai"),
                Encoding.UTF8.GetBytes("sk-original-key"),
                TestContext.Current.CancellationToken);

            var initialJson =
                "{" +
                "\"Maieutics\":{" +
                "\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}," +
                "\"DefaultProfile\":\"chat\"," +
                "\"Sources\":{" +
                "\"openai\":{\"Provider\":\"OpenAI\",\"ApiKeySecret\":\"openai\",\"ApiFlavor\":\"Responses\",\"Endpoint\":\"https://api.example.test/v1/\"}" +
                "}," +
                "\"Profiles\":{" +
                "\"chat\":{\"Source\":\"openai\",\"Model\":\"gpt-5\",\"EnableCodeInterpreter\":true}" +
                "}" +
                "}" +
                "}";
            await using var app = await BuildTestAppAsync(
                tempDir,
                configPath,
                observingSecrets,
                TestContext.Current.CancellationToken,
                initialJson,
                restrictUnixMode: true);
            var service = app.Services.GetRequiredService<ProviderConfigurationService>();
            var apiKeySecrets = app.Services.GetRequiredService<ApiKeySecretStore>();

            // 1. Rejected update: simulate a bind failure on the newly written secret so reload returns Rejected.
            observingSecrets.ResetLog();
            observingSecrets.FailWhileGetValue("sk-rejected-key");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.UpsertSourceAsync(
                    "openai",
                    new ProviderSourceUpsertRequest(
                        Provider: "OpenAI",
                        ApiKey: "sk-rejected-key",
                        ClearApiKey: false,
                        Endpoint: "https://rejected.example.test/v1/",
                        Vendor: null,
                        ApiFlavor: "ChatCompletions",
                        Authentication: "ApiKey",
                        Deployment: null,
                        ApiVersion: null,
                        RequestReasoningSummary: null,
                        MaxOutputTokens: null,
                        ReasoningEffort: null,
                        ThinkingBudgetTokens: null,
                        ThinkingEffort: null,
                        ThinkingLevel: null,
                        PromptCaching: null,
                        IncludeThoughts: null,
                        GoogleSearch: null,
                        CachedContent: null),
                    TestContext.Current.CancellationToken));

            Assert.Equal("sk-original-key", await apiKeySecrets.TryGetAsync("openai", TestContext.Current.CancellationToken));
            var afterRejectedJson = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
            Assert.Contains("\"ApiFlavor\":\"Responses\"", afterRejectedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("rejected.example.test", afterRejectedJson, StringComparison.Ordinal);

            // Verify secret restoration happened BEFORE the compensating reload read the secret.
            var lastWriteIndex = observingSecrets.FindLastIndex(static e => e == "SET:sk-original-key");
            var lastReadIndex = observingSecrets.FindLastIndex(static e => e.StartsWith("GET:", StringComparison.Ordinal));
            Assert.True(lastWriteIndex >= 0, "Expected secret rollback to restore sk-original-key.");
            Assert.True(lastReadIndex > lastWriteIndex, "Expected compensating reload to read the restored secret after rollback.");
            Assert.Equal("GET:sk-original-key", observingSecrets.EventAt(lastReadIndex));

            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(configPath));

            // 2. Cancelled reload: cancel the caller token while reload is reading the new key.
            using var cancelSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            observingSecrets.CancelOnNextGetValue("sk-cancelled-key", cancelSource);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.UpsertSourceAsync(
                    "openai",
                    new ProviderSourceUpsertRequest(
                        Provider: "OpenAI",
                        ApiKey: "sk-cancelled-key",
                        ClearApiKey: false,
                        Endpoint: "https://cancelled.example.test/v1/",
                        Vendor: null,
                        ApiFlavor: "Responses",
                        Authentication: "ApiKey",
                        Deployment: null,
                        ApiVersion: null,
                        RequestReasoningSummary: null,
                        MaxOutputTokens: null,
                        ReasoningEffort: null,
                        ThinkingBudgetTokens: null,
                        ThinkingEffort: null,
                        ThinkingLevel: null,
                        PromptCaching: null,
                        IncludeThoughts: null,
                        GoogleSearch: null,
                        CachedContent: null),
                    cancelSource.Token));

            Assert.Equal("sk-original-key", await apiKeySecrets.TryGetAsync("openai", TestContext.Current.CancellationToken));
            var afterCancelledJson = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("cancelled.example.test", afterCancelledJson, StringComparison.Ordinal);
            Assert.Contains("https://api.example.test/v1/", afterCancelledJson, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(configPath));

            // 3. Normal update also preserves existing 0600 permissions.
            await service.UpsertSourceAsync(
                "openai",
                new ProviderSourceUpsertRequest(
                    Provider: "OpenAI",
                    ApiKey: null,
                    ClearApiKey: false,
                    Endpoint: "https://updated.example.test/v1/",
                    Vendor: null,
                    ApiFlavor: "Responses",
                    Authentication: "ApiKey",
                    Deployment: null,
                    ApiVersion: null,
                    RequestReasoningSummary: null,
                    MaxOutputTokens: null,
                    ReasoningEffort: null,
                    ThinkingBudgetTokens: null,
                    ThinkingEffort: null,
                    ThinkingLevel: null,
                    PromptCaching: null,
                    IncludeThoughts: null,
                    GoogleSearch: null,
                    CachedContent: null),
                TestContext.Current.CancellationToken);

            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(configPath));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ApiKeySecretStoreReflectsExternalSecretChangesImmediately()
    {
        var backing = new InMemorySecretStore();
        var store = new ApiKeySecretStore(backing);
        var key = new SecretKey(ApiKeySecretStore.SecretNamespace, "external");

        Assert.Null(store.TryGet("external"));
        Assert.Null(await store.TryGetAsync("external", TestContext.Current.CancellationToken));

        await backing.SetAsync(key, Encoding.UTF8.GetBytes("sk-v1"), TestContext.Current.CancellationToken);
        Assert.Equal("sk-v1", store.TryGet("external"));
        Assert.Equal("sk-v1", await store.TryGetAsync("external", TestContext.Current.CancellationToken));

        await backing.SetAsync(key, Encoding.UTF8.GetBytes("sk-v2"), TestContext.Current.CancellationToken);
        Assert.Equal("sk-v2", store.TryGet("external"));
        Assert.Equal("sk-v2", await store.TryGetAsync("external", TestContext.Current.CancellationToken));

        await backing.DeleteAsync(key, TestContext.Current.CancellationToken);
        Assert.Null(store.TryGet("external"));
        Assert.Null(await store.TryGetAsync("external", TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task BatchUpdateProfilesIsAtomicAndRejectsCaseInsensitiveCollisions()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "maieutics.json");
            var workspaceDir = Path.Combine(tempDir, "workspace");
            Directory.CreateDirectory(workspaceDir);

            var secrets = new InMemorySecretStore();
            await secrets.SetAsync(
                new SecretKey(ApiKeySecretStore.SecretNamespace, "openai"),
                Encoding.UTF8.GetBytes("sk-openai"),
                TestContext.Current.CancellationToken);
            await secrets.SetAsync(
                new SecretKey(ApiKeySecretStore.SecretNamespace, "anthropic"),
                Encoding.UTF8.GetBytes("sk-anthropic"),
                TestContext.Current.CancellationToken);

            var initialJson =
                "{" +
                "\"Maieutics\":{" +
                "\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}," +
                "\"DefaultProfile\":\"default\"," +
                "\"Sources\":{" +
                "\"openai\":{\"Provider\":\"OpenAI\",\"ApiKeySecret\":\"openai\",\"Endpoint\":\"https://openai.example.test/v1/\"}," +
                "\"anthropic\":{\"Provider\":\"Anthropic\",\"ApiKeySecret\":\"anthropic\",\"Endpoint\":\"https://anthropic.example.test/v1/\"}" +
                "}," +
                "\"Profiles\":{" +
                "\"default\":{\"Source\":\"openai\",\"Model\":\"gpt-5\"}," +
                "\"claude-old\":{\"Source\":\"anthropic\",\"Model\":\"claude-3-7-sonnet\"}" +
                "}" +
                "}" +
                "}";
            await using var app = await BuildTestAppAsync(
                tempDir,
                configPath,
                secrets,
                TestContext.Current.CancellationToken,
                initialJson);
            var service = app.Services.GetRequiredService<ProviderConfigurationService>();
            var beforeBytes = await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken);

            // 1. CreateOnly colliding case-insensitively with an existing profile on another source must fail atomically.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts:
                        [
                            new ProviderProfileBatchUpsert(
                                "claude-new",
                                new ProviderProfileUpsertRequest("anthropic", "claude-4", null, null, null, false, false, null, false),
                                CreateOnly: true),
                            new ProviderProfileBatchUpsert(
                                "DEFAULT",
                                new ProviderProfileUpsertRequest("anthropic", "claude-4-sonnet", null, null, null, false, false, null, false),
                                CreateOnly: true)
                        ],
                        Deletes: []),
                    TestContext.Current.CancellationToken));
            Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken));

            // 2. Duplicate IDs within the same batch (case-insensitive) must fail atomically.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts:
                        [
                            new ProviderProfileBatchUpsert(
                                "fast",
                                new ProviderProfileUpsertRequest("anthropic", "claude-4-haiku", null, null, null, false, false, null, false),
                                CreateOnly: true),
                            new ProviderProfileBatchUpsert(
                                "FAST",
                                new ProviderProfileUpsertRequest("anthropic", "claude-4-sonnet", null, null, null, false, false, null, false),
                                CreateOnly: true)
                        ],
                        Deletes: []),
                    TestContext.Current.CancellationToken));
            Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken));

            // 3. Partial-commit protection: valid upsert + missing delete target must reject everything.
            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts:
                        [
                            new ProviderProfileBatchUpsert(
                                "claude-new",
                                new ProviderProfileUpsertRequest("anthropic", "claude-4", null, null, null, false, false, null, false),
                                CreateOnly: true)
                        ],
                        Deletes: ["nonexistent-profile"]),
                    TestContext.Current.CancellationToken));
            Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken));

            // 4. Atomic batch with delete + create reusing deleted ID + another create succeeds in one reload.
            var snapshot = await service.BatchUpdateProfilesAsync(
                new ProviderProfileBatchRequest(
                    Upserts:
                    [
                        new ProviderProfileBatchUpsert(
                            "claude-old",
                            new ProviderProfileUpsertRequest("anthropic", "claude-4-sonnet", null, null, null, false, false, null, false),
                            CreateOnly: true),
                        new ProviderProfileBatchUpsert(
                            "claude-fast",
                            new ProviderProfileUpsertRequest("anthropic", "claude-4-haiku", null, null, null, false, false, null, true),
                            CreateOnly: true)
                    ],
                    Deletes: ["claude-old"]),
                TestContext.Current.CancellationToken);

            Assert.Equal("claude-fast", snapshot.DefaultProfile);
            Assert.Contains(snapshot.Profiles, static p => p.Id == "default" && p.SourceId == "openai" && p.Model == "gpt-5");
            Assert.Contains(snapshot.Profiles, static p => p.Id == "claude-old" && p.SourceId == "anthropic" && p.Model == "claude-4-sonnet");
            Assert.Contains(snapshot.Profiles, static p => p.Id == "claude-fast" && p.SourceId == "anthropic" && p.Model == "claude-4-haiku");

            // 5. Stale snapshot / cross-instance source-ownership protection:
            // Instance A captures snapshot while "default" belongs to "openai".
            var snapshotA = await service.GetSnapshotAsync(TestContext.Current.CancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(snapshotA.ConfigFingerprint));

            // Instance B reassigns "default" to "anthropic".
            var afterB = await service.UpsertProfileAsync(
                "default",
                new ProviderProfileUpsertRequest("anthropic", "claude-4-opus", null, null, null, false, false, null, false),
                TestContext.Current.CancellationToken);
            Assert.NotEqual(snapshotA.ConfigFingerprint, afterB.ConfigFingerprint);

            // Instance A's stale delete (with old fingerprint) must be rejected with conflict.
            await Assert.ThrowsAsync<ProviderConfigurationConflictException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts: [],
                        Deletes: ["default"],
                        ExpectedSourceId: "openai",
                        ExpectedConfigFingerprint: snapshotA.ConfigFingerprint),
                    TestContext.Current.CancellationToken));

            // Even with a fresh fingerprint, ExpectedSourceId rejects deleting or editing a profile moved to another source.
            await Assert.ThrowsAsync<ProviderConfigurationConflictException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts: [],
                        Deletes: ["default"],
                        ExpectedSourceId: "openai",
                        ExpectedConfigFingerprint: afterB.ConfigFingerprint),
                    TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ProviderConfigurationConflictException>(() =>
                service.BatchUpdateProfilesAsync(
                    new ProviderProfileBatchRequest(
                        Upserts:
                        [
                            new ProviderProfileBatchUpsert(
                                "default",
                                new ProviderProfileUpsertRequest("openai", "gpt-5-mini", null, null, null, false, false, null, false),
                                CreateOnly: false)
                        ],
                        Deletes: [],
                        ExpectedSourceId: "openai",
                        ExpectedConfigFingerprint: afterB.ConfigFingerprint),
                    TestContext.Current.CancellationToken));

            var preserved = await service.GetSnapshotAsync(TestContext.Current.CancellationToken);
            Assert.Contains(preserved.Profiles, static p => p.Id == "default" && p.SourceId == "anthropic" && p.Model == "claude-4-opus");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task<Microsoft.AspNetCore.Builder.WebApplication> BuildTestAppAsync(
        string tempDir,
        string configPath,
        ISecretStore secrets,
        CancellationToken cancellationToken,
        string? initialJson = null,
        bool restrictUnixMode = false)
    {
        var workspaceDir = Path.Combine(tempDir, "workspace");
        Directory.CreateDirectory(workspaceDir);
        await File.WriteAllTextAsync(
            configPath,
            initialJson ?? "{\"Maieutics\":{\"Workspace\":{\"Root\":" + JsonSerializer.Serialize(workspaceDir) + "}}}",
            cancellationToken);
        if (restrictUnixMode && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var builder = MaieuticsHost.CreateApplicationBuilder(
        [
            "--config", configPath,
            $"--Maieutics:DataRoot={tempDir}",
            "--Maieutics:Secrets:Backend=file",
            "--Maieutics:Agent:Persistence:Enabled=false"
        ]);
        builder.Services.Replace(ServiceDescriptor.Singleton(secrets));
        var app = builder.Build();
        var runtime = app.Services.GetRequiredService<MaieuticsRuntimeConfiguration>();
        var pluginHosts = app.Services.GetRequiredService<PluginHostManager>();
        await runtime.InitializeAsync(pluginHosts, cancellationToken);
        return app;
    }

    private sealed class ObservingSecretStore(ISecretStore inner) : ISecretStore
    {
        private readonly Lock _gate = new();
        private readonly List<string> _events = [];
        private string? _failTargetValue;
        private string? _cancelTargetValue;
        private CancellationTokenSource? _cancelSource;

        public SecretStoreBackendKind Backend => inner.Backend;

        public string BackendWireName => inner.BackendWireName;

        public bool IsNativeProtected => inner.IsNativeProtected;

        public void ResetLog()
        {
            lock (_gate)
            {
                _events.Clear();
            }
        }

        public void FailWhileGetValue(string? value)
        {
            lock (_gate)
            {
                _failTargetValue = value;
            }
        }

        public void CancelOnNextGetValue(string value, CancellationTokenSource cts)
        {
            lock (_gate)
            {
                _cancelTargetValue = value;
                _cancelSource = cts;
            }
        }

        public int FindLastIndex(Predicate<string> predicate)
        {
            lock (_gate)
            {
                return _events.FindLastIndex(predicate);
            }
        }

        public string EventAt(int index)
        {
            lock (_gate)
            {
                return _events[index];
            }
        }

        public async ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
        {
            var result = await inner.TryGetAsync(key, cancellationToken).ConfigureAwait(false);
            var text = result is { Length: > 0 } ? Encoding.UTF8.GetString(result) : "<null>";
            CancellationTokenSource? toCancel = null;
            var shouldFail = false;
            lock (_gate)
            {
                _events.Add($"GET:{text}");
                if (_failTargetValue is not null && string.Equals(text, _failTargetValue, StringComparison.Ordinal))
                {
                    shouldFail = true;
                }

                if (_cancelTargetValue is not null && string.Equals(text, _cancelTargetValue, StringComparison.Ordinal))
                {
                    toCancel = _cancelSource;
                    _cancelTargetValue = null;
                    _cancelSource = null;
                }
            }

            if (shouldFail)
                throw new InvalidOperationException("Simulated secret store failure during reload.");

            if (toCancel is not null)
                await toCancel.CancelAsync().ConfigureAwait(false);

            return result;
        }

        public async ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
        {
            var text = Encoding.UTF8.GetString(value.Span);
            await inner.SetAsync(key, value, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _events.Add($"SET:{text}");
            }
        }

        public ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(key, cancellationToken);
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"maieutics-provider-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
