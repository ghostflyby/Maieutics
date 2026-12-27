using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Agent;
using Maieutics.Plugins;
using Maieutics.Providers;
using Maieutics.Providers.Anthropic;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Gemini;
using Maieutics.Providers.OpenAI;
using Maieutics.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Configuration;

internal sealed record RuntimeSourceSummary(
    string Id,
    string Provider,
    Uri? EndpointUri,
    string? Vendor,
    bool SupportsDiscovery,
    bool SupportsProbe);

internal sealed record ProviderConfigSnapshot(
    string? ConfigPath,
    bool Writable,
    bool UsesLegacySchema,
    string StorageBackend,
    bool IsNativeProtected,
    string DefaultProfile,
    string SelectedProfile,
    long ConfigurationVersion,
    string ConfigFingerprint,
    string ReloadOutcome,
    IReadOnlyList<ProviderSourceEntry> Sources,
    IReadOnlyList<ProviderProfileEntry> Profiles);

internal sealed record ProviderSourceEntry(
    string Id,
    string Provider,
    string Origin,
    bool Editable,
    string CredentialSource,
    bool HasApiKey,
    bool SupportsDiscovery,
    bool SupportsProbe,
    string? Endpoint,
    string? Vendor,
    string? ApiFlavor,
    string? Authentication,
    string? Deployment,
    string? ApiVersion,
    bool? RequestReasoningSummary,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    int? ThinkingBudgetTokens,
    string? ThinkingEffort,
    string? ThinkingLevel,
    bool? PromptCaching,
    bool? IncludeThoughts,
    bool? GoogleSearch,
    string? CachedContent,
    IReadOnlyList<string> CachedModels);

internal sealed record ProviderProfileEntry(
    string Id,
    string SourceId,
    string Model,
    string Provider,
    bool IsDefault,
    bool Editable,
    bool Synthetic,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    long? ContextWindow,
    bool EnableWebFetch,
    bool EnableCodeInterpreter,
    string? FileSearchVectorStoreId);

internal sealed record ProviderSourceUpsertRequest(
    string Provider,
    string? ApiKey,
    bool ClearApiKey,
    string? Endpoint,
    string? Vendor,
    string? ApiFlavor,
    string? Authentication,
    string? Deployment,
    string? ApiVersion,
    bool? RequestReasoningSummary,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    int? ThinkingBudgetTokens,
    string? ThinkingEffort,
    string? ThinkingLevel,
    bool? PromptCaching,
    bool? IncludeThoughts,
    bool? GoogleSearch,
    string? CachedContent);

internal sealed record ProviderProfileUpsertRequest(
    string SourceId,
    string Model,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    long? ContextWindow,
    bool EnableWebFetch,
    bool EnableCodeInterpreter,
    string? FileSearchVectorStoreId,
    bool SetAsDefault);

internal sealed record ProviderProfileBatchUpsert(
    string ProfileId,
    ProviderProfileUpsertRequest Request,
    bool CreateOnly = false);

internal sealed record ProviderProfileBatchRequest(
    IReadOnlyList<ProviderProfileBatchUpsert> Upserts,
    IReadOnlyList<string> Deletes,
    string? ExpectedSourceId = null,
    string? ExpectedConfigFingerprint = null);

internal sealed class ProviderConfigurationConflictException(string message) : InvalidOperationException(message);

/// <summary>
///     Manages API provider sources and model profiles backed by the active <c>maieutics.json</c>
///     and the platform <see cref="ApiKeySecretStore" />. Non-secret structure is written atomically
///     to <c>maieutics.json</c>; API keys are stored in the secret store and referenced by
///     <c>ApiKeySecret</c>.
/// </summary>
internal sealed class ProviderConfigurationService(
    MaieuticsConfigurationFile configurationFile,
    IConfiguration configuration,
    MaieuticsRuntimeConfiguration runtimeConfiguration,
    MaieuticsModelCatalog modelCatalog,
    MaieuticsConfigurationReloader reloader,
    ApiKeySecretStore apiKeySecrets,
    ILogger<ProviderConfigurationService> logger) : IDisposable
{
    private static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonDocumentOptions LenientJsonDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonWriterOptions IndentedJsonWriterOptions = new()
    {
        Indented = true
    };

    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public void Dispose()
    {
        _writeGate.Dispose();
    }

    internal async Task<ProviderConfigSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var fileRoot = TryReadConfigDocument(configurationFile.Path, out var fileExists, out var configFingerprint);
        var maieuticsNode = fileRoot is null ? null : TryGetObject(fileRoot, MaieuticsOptions.SectionName);
        var usesLegacySchema = HasLegacySchema(maieuticsNode) || HasLegacySchemaInConfiguration();
        var writable = !string.IsNullOrWhiteSpace(configurationFile.Path) && !usesLegacySchema;

        var configSources = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (TryGetObject(maieuticsNode, "Sources") is { } sourcesObj)
        {
            foreach (var (key, value) in sourcesObj)
            {
                if (value is JsonObject entry)
                    configSources[key] = entry;
            }
        }

        var configProfiles = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (TryGetObject(maieuticsNode, "Profiles") is { } profilesObj)
        {
            foreach (var (key, value) in profilesObj)
            {
                if (value is JsonObject entry)
                    configProfiles[key] = entry;
            }
        }

        var runtimeSources = modelCatalog.GetRuntimeSourceSummaries();
        var runtimeSourceMap = runtimeSources.ToDictionary(
            static item => item.Id,
            StringComparer.OrdinalIgnoreCase);
        var cachedBySource = modelCatalog.GetCachedAutomaticModelProfiles()
            .GroupBy(static profile => profile.SourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<string>)group.Select(static p => p.Model).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);

        var sourceEntries = new List<ProviderSourceEntry>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sourceId, entry) in configSources.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            seenSources.Add(sourceId);
            runtimeSourceMap.TryGetValue(sourceId, out var runtimeSummary);
            var provider = GetString(entry, "Provider") ?? runtimeSummary?.Provider ?? "OpenAI";
            var isStandardApi = IsManagedApiProvider(provider);
            var (credentialSource, hasApiKey) = await DescribeCredentialsAsync(sourceId, provider, entry, cancellationToken)
                .ConfigureAwait(false);
            cachedBySource.TryGetValue(sourceId, out var cachedModels);

            sourceEntries.Add(new ProviderSourceEntry(
                sourceId,
                provider,
                Origin: "config",
                Editable: writable && isStandardApi,
                CredentialSource: credentialSource,
                HasApiKey: hasApiKey,
                SupportsDiscovery: runtimeSummary?.SupportsDiscovery ?? isStandardApi,
                SupportsProbe: runtimeSummary?.SupportsProbe ?? isStandardApi,
                Endpoint: GetString(entry, "Endpoint") ?? runtimeSummary?.EndpointUri?.AbsoluteUri,
                Vendor: GetString(entry, "Vendor") ?? runtimeSummary?.Vendor,
                ApiFlavor: GetString(entry, "ApiFlavor"),
                Authentication: GetString(entry, "Authentication"),
                Deployment: GetString(entry, "Deployment"),
                ApiVersion: GetString(entry, "ApiVersion"),
                RequestReasoningSummary: GetBool(entry, "RequestReasoningSummary"),
                MaxOutputTokens: GetInt(entry, "MaxOutputTokens"),
                ReasoningEffort: GetString(entry, "ReasoningEffort"),
                ThinkingBudgetTokens: GetInt(entry, "ThinkingBudgetTokens"),
                ThinkingEffort: GetString(entry, "ThinkingEffort"),
                ThinkingLevel: GetString(entry, "ThinkingLevel"),
                PromptCaching: GetBool(entry, "PromptCaching"),
                IncludeThoughts: GetBool(entry, "IncludeThoughts"),
                GoogleSearch: GetBool(entry, "GoogleSearch"),
                CachedContent: GetString(entry, "CachedContent"),
                CachedModels: cachedModels ?? []));
        }

        foreach (var runtimeSummary in runtimeSources)
        {
            if (!seenSources.Add(runtimeSummary.Id)) continue;
            var origin = string.Equals(runtimeSummary.Provider, ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase)
                ? "chatgpt"
                : IsManagedApiProvider(runtimeSummary.Provider)
                    ? "environment"
                    : "plugin";
            var credentialSource = origin switch
            {
                "chatgpt" => "oauth",
                "environment" => "environment",
                _ => "plugin"
            };
            cachedBySource.TryGetValue(runtimeSummary.Id, out var cachedModels);

            sourceEntries.Add(new ProviderSourceEntry(
                runtimeSummary.Id,
                runtimeSummary.Provider,
                Origin: origin,
                Editable: false,
                CredentialSource: credentialSource,
                HasApiKey: origin == "environment",
                SupportsDiscovery: runtimeSummary.SupportsDiscovery,
                SupportsProbe: runtimeSummary.SupportsProbe,
                Endpoint: runtimeSummary.EndpointUri?.AbsoluteUri,
                Vendor: runtimeSummary.Vendor,
                ApiFlavor: null,
                Authentication: null,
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
                CachedContent: null,
                CachedModels: cachedModels ?? []));
        }

        var selection = modelCatalog.GetModelProfileSelection();
        var lastReload = runtimeConfiguration.LastReload;
        var profileEntries = new List<ProviderProfileEntry>();
        var seenProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var runtimeProfile in selection.Profiles)
        {
            seenProfiles.Add(runtimeProfile.Id);
            var inFile = configProfiles.TryGetValue(runtimeProfile.Id, out var entry);
            profileEntries.Add(new ProviderProfileEntry(
                runtimeProfile.Id,
                runtimeProfile.SourceId,
                runtimeProfile.Model,
                runtimeProfile.Provider,
                IsDefault: string.Equals(runtimeProfile.Id, selection.DefaultProfileId, StringComparison.OrdinalIgnoreCase),
                Editable: writable && inFile,
                Synthetic: !inFile,
                MaxOutputTokens: inFile ? GetInt(entry, "MaxOutputTokens") : null,
                ReasoningEffort: inFile ? GetString(entry, "ReasoningEffort") : null,
                ContextWindow: inFile ? GetLong(entry, "ContextWindow") : modelCatalog.GetContextWindow(runtimeProfile.Id),
                EnableWebFetch: inFile && (GetBool(entry, "EnableWebFetch") ?? false),
                EnableCodeInterpreter: inFile && (GetBool(entry, "EnableCodeInterpreter") ?? false),
                FileSearchVectorStoreId: inFile ? GetString(entry, "FileSearchVectorStoreId") : null));
        }

        foreach (var (profileId, entry) in configProfiles.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!seenProfiles.Add(profileId)) continue;
            var sourceId = GetString(entry, "Source") ?? string.Empty;
            var model = GetString(entry, "Model") ?? string.Empty;
            var provider = runtimeSourceMap.TryGetValue(sourceId, out var summary)
                ? summary.Provider
                : configSources.TryGetValue(sourceId, out var sourceEntry)
                    ? GetString(sourceEntry, "Provider") ?? string.Empty
                    : string.Empty;
            profileEntries.Add(new ProviderProfileEntry(
                profileId,
                sourceId,
                model,
                provider,
                IsDefault: string.Equals(profileId, selection.DefaultProfileId, StringComparison.OrdinalIgnoreCase),
                Editable: writable,
                Synthetic: false,
                MaxOutputTokens: GetInt(entry, "MaxOutputTokens"),
                ReasoningEffort: GetString(entry, "ReasoningEffort"),
                ContextWindow: GetLong(entry, "ContextWindow"),
                EnableWebFetch: GetBool(entry, "EnableWebFetch") ?? false,
                EnableCodeInterpreter: GetBool(entry, "EnableCodeInterpreter") ?? false,
                FileSearchVectorStoreId: GetString(entry, "FileSearchVectorStoreId")));
        }

        _ = fileExists;
        return new ProviderConfigSnapshot(
            configurationFile.Path,
            writable,
            usesLegacySchema,
            apiKeySecrets.StorageBackendWireName,
            apiKeySecrets.IsNativeProtected,
            selection.DefaultProfileId,
            selection.SelectedProfileId,
            runtimeConfiguration.Version,
            configFingerprint,
            lastReload.Outcome.ToString(),
            sourceEntries,
            profileEntries);
    }

    internal async Task<ProviderConfigSnapshot> UpsertSourceAsync(
        string rawSourceId,
        ProviderSourceUpsertRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sourceId = ValidateIdentifier(rawSourceId, "source");
        var provider = NormalizeManagedProvider(request.Provider);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = GetOrCreateObject(root, MaieuticsOptions.SectionName);
                EnsureNotLegacySchema(maieutics);

                var sources = GetOrCreateObject(maieutics, "Sources");
                var existingKey = FindPropertyName(sources, sourceId);
                var existingObj = existingKey is not null ? sources[existingKey] as JsonObject : null;
                var existingSecretName = GetString(existingObj, "ApiKeySecret");
                var existingPlaintextKey = GetString(existingObj, "ApiKey");

                var secretName = ResolveWritableSecretName(sources, sourceId, existingKey, existingSecretName);
                string? previousSecretValue = null;
                var secretMutated = false;

                var isEntraId = string.Equals(provider, "OpenAI", StringComparison.Ordinal) &&
                                string.Equals(request.Authentication?.Trim(), "EntraId", StringComparison.OrdinalIgnoreCase);

                string? resolvedValidationKey = null;
                string? targetApiKeySecret = null;
                string? preservedPlaintextKey = null;

                if (isEntraId)
                {
                    // Entra ID authenticates through the host token provider and needs no API key.
                    targetApiKeySecret = null;
                    preservedPlaintextKey = null;
                }
                else if (!string.IsNullOrWhiteSpace(request.ApiKey))
                {
                    resolvedValidationKey = request.ApiKey.Trim();
                    targetApiKeySecret = secretName;
                }
                else if (request.ClearApiKey)
                {
                    var envKey = TryGetEnvironmentApiKey(sourceId, existingObj);
                    if (string.IsNullOrWhiteSpace(envKey))
                        throw new ArgumentException("Cannot clear the API key because no environment key is configured for this source.");
                    resolvedValidationKey = envKey;
                }
                else if (!string.IsNullOrWhiteSpace(existingSecretName))
                {
                    var existingSecret = await apiKeySecrets.TryGetAsync(existingSecretName, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(existingSecret))
                    {
                        resolvedValidationKey = existingSecret;
                        targetApiKeySecret = ApiKeySecretStore.NormalizeSecretName(existingSecretName);
                    }
                    else
                    {
                        var envKey = TryGetEnvironmentApiKey(sourceId, existingObj);
                        if (string.IsNullOrWhiteSpace(envKey))
                            throw new ArgumentException("An API key is required for this provider source.");
                        resolvedValidationKey = envKey;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(existingPlaintextKey))
                {
                    resolvedValidationKey = existingPlaintextKey;
                    preservedPlaintextKey = existingPlaintextKey;
                }
                else
                {
                    var envKey = TryGetEnvironmentApiKey(sourceId, existingObj);
                    if (string.IsNullOrWhiteSpace(envKey))
                        throw new ArgumentException("An API key is required for this provider source.");
                    resolvedValidationKey = envKey;
                }

                // Validate provider options before persisting anything.
                var sourceJson = BuildAndValidateSourceJson(
                    provider,
                    request,
                    resolvedValidationKey,
                    targetApiKeySecret,
                    preservedPlaintextKey);

                if (targetApiKeySecret is not null && !string.IsNullOrWhiteSpace(request.ApiKey))
                {
                    previousSecretValue = await apiKeySecrets.TryGetAsync(targetApiKeySecret, cancellationToken).ConfigureAwait(false);
                    await apiKeySecrets.SetAsync(targetApiKeySecret, request.ApiKey.Trim(), cancellationToken).ConfigureAwait(false);
                    secretMutated = true;
                }

                if (existingKey is not null && !string.Equals(existingKey, sourceId, StringComparison.Ordinal))
                    sources.Remove(existingKey);
                sources[sourceId] = sourceJson;

                Func<Task>? restoreSecretBeforeReload = secretMutated && targetApiKeySecret is not null
                    ? () => RestoreSecretQuietlyAsync(targetApiKeySecret, previousSecretValue)
                    : null;

                await WriteAndReloadAsync(
                        configPath,
                        root,
                        originalBytes,
                        fileExisted,
                        originalUnixMode,
                        cancellationToken,
                        restoreSecretBeforeReload)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(existingSecretName) &&
                    !IsSecretReferencedByOtherSource(sources, existingSecretName))
                {
                    await DeleteSecretQuietlyAsync(existingSecretName).ConfigureAwait(false);
                }

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal async Task<ProviderConfigSnapshot> DeleteSourceAsync(
        string rawSourceId,
        bool deleteProfiles,
        CancellationToken cancellationToken)
    {
        var sourceId = ValidateIdentifier(rawSourceId, "source");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = TryGetObject(root, MaieuticsOptions.SectionName);
                if (maieutics is null)
                    throw new KeyNotFoundException($"Configured model source '{sourceId}' was not found.");
                EnsureNotLegacySchema(maieutics);
                var sources = TryGetObject(maieutics, "Sources");
                var existingKey = FindPropertyName(sources, sourceId);
                if (sources is null || existingKey is null)
                    throw new KeyNotFoundException($"Configured model source '{sourceId}' was not found.");

                var existingObj = sources[existingKey] as JsonObject;
                var existingSecretName = GetString(existingObj, "ApiKeySecret");

                var profiles = TryGetObject(maieutics, "Profiles");
                var dependentProfiles = new List<string>();
                if (profiles is not null)
                {
                    foreach (var (profileKey, value) in profiles)
                    {
                        if (value is JsonObject profileObj &&
                            string.Equals(GetString(profileObj, "Source"), sourceId, StringComparison.OrdinalIgnoreCase))
                        {
                            dependentProfiles.Add(profileKey);
                        }
                    }
                }

                if (dependentProfiles.Count > 0 && !deleteProfiles)
                {
                    throw new InvalidOperationException(
                        $"Source '{sourceId}' is referenced by profile(s): {string.Join(", ", dependentProfiles)}. " +
                        "Remove those profiles first or confirm cascading removal.");
                }

                sources.Remove(existingKey);
                if (profiles is not null)
                {
                    foreach (var profileKey in dependentProfiles)
                        profiles.Remove(profileKey);
                }

                ReconcileDefaultProfileAndEmptySections(maieutics);

                await WriteAndReloadAsync(configPath, root, originalBytes, fileExisted, originalUnixMode, cancellationToken)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(existingSecretName) &&
                    !IsSecretReferencedByOtherSource(sources, existingSecretName))
                {
                    await DeleteSecretQuietlyAsync(existingSecretName).ConfigureAwait(false);
                }

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal async Task<JsonElement> UpdatePluginSettingsAsync(
        string pluginId,
        JsonElement submitted,
        PluginSettingsSchema schema,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (submitted.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Plugin settings must be a JSON object.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = GetOrCreateObject(root, MaieuticsOptions.SectionName);
                var plugins = GetOrCreateObject(maieutics, "Plugins");
                var settings = GetOrCreateObject(plugins, "Settings");
                var existingKey = FindPropertyName(settings, pluginId);
                var existing = existingKey is not null && settings[existingKey] is JsonObject existingObject
                    ? existingObject
                    : new JsonObject();
                var merged = MergeSubmittedSettings(existing, submitted, schema.Root);
                var candidate = PluginSettingsSchema.ToElement(merged);
                var ignoredOverrideDiagnostics = new List<string>();
                var effective = runtimeConfiguration.ResolvePluginSettingsCandidate(
                    pluginId, candidate, schema, ignoredOverrideDiagnostics);
                var diagnostics = new List<string>();
                var baselineDiagnostics = new List<string>();
                var validated = schema.Resolve(candidate, null, baselineDiagnostics);
                foreach (var diagnostic in baselineDiagnostics)
                    if (!IsExternallySuppliedRequired(diagnostic, effective))
                        diagnostics.Add(diagnostic);
                if (diagnostics.Count > 0)
                    throw new ArgumentException(string.Join(" ", diagnostics.Distinct(StringComparer.Ordinal)));
                if (!PluginSettingsMatchIgnoringWriteOnly(validated, effective, schema.Root) ||
                    !SubmittedWriteOnlyValuesMatch(submitted, effective, schema.Root))
                    throw new ArgumentException(
                        $"Plugin settings for '{pluginId}' are overridden by legacy Prompts:Contributors.<pluginId>.Options or environment/CLI configuration.");
                if (existingKey is not null && !string.Equals(existingKey, pluginId, StringComparison.Ordinal))
                    settings.Remove(existingKey);
                settings[pluginId] = JsonNode.Parse(validated.GetRawText());
                await WriteAndReloadAsync(
                        configPath,
                        root,
                        originalBytes,
                        fileExisted,
                        originalUnixMode,
                        cancellationToken)
                    .ConfigureAwait(false);
                return schema.Mask(effective);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static JsonObject MergeSubmittedSettings(
        JsonObject existing,
        JsonElement submitted,
        PluginSettingsSchemaNode node,
        bool preserveOmitted = false)
    {
        var result = new JsonObject();
        if (node.Type != "object" || node.Properties is null)
        {
            if (submitted.ValueKind == JsonValueKind.Object)
                foreach (var property in submitted.EnumerateObject())
                    result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            return result;
        }

        foreach (var (name, childSchema) in node.Properties)
        {
            var hasSubmitted = TryGetPropertyValue(submitted, name, out var submittedValue);
            var hasExisting = TryGetPropertyNode(existing, name, out var existingValue);
            var childPreserve = preserveOmitted || ContainsWriteOnly(childSchema);
            if (hasSubmitted)
            {
                if (childSchema.Type == "object" && childSchema.Properties is not null &&
                    submittedValue.ValueKind == JsonValueKind.Object)
                {
                    var existingObject = hasExisting && existingValue is JsonObject oldObject
                        ? oldObject
                        : new JsonObject();
                    result[name] = MergeSubmittedSettings(
                        existingObject, submittedValue, childSchema,
                        preserveOmitted || childSchema.WriteOnly);
                    continue;
                }

                if (childSchema.Type == "array" && submittedValue.ValueKind == JsonValueKind.Array)
                {
                    var existingArray = hasExisting && existingValue is JsonArray oldArray
                        ? oldArray
                        : new JsonArray();
                    result[name] = MergeSubmittedArray(
                        existingArray, submittedValue, childSchema, preserveOmitted);
                    continue;
                }

                result[name] = JsonNode.Parse(submittedValue.GetRawText());
                continue;
            }

            if (childPreserve && hasExisting && existingValue is not null)
                result[name] = existingValue.DeepClone();
        }

        foreach (var property in submitted.EnumerateObject())
        {
            if (node.Properties.ContainsKey(property.Name)) continue;
            result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }

        if (node.AdditionalProperties && preserveOmitted)
        {
            foreach (var (key, value) in existing)
            {
                if (node.Properties.ContainsKey(key) || result.ContainsKey(key)) continue;
                result[key] = value?.DeepClone();
            }
        }

        return result;
    }

    private static JsonArray MergeSubmittedArray(
        JsonArray existing,
        JsonElement submitted,
        PluginSettingsSchemaNode node,
        bool preserveOmitted)
    {
        var result = new JsonArray();
        var itemSchema = node.Items;
        if (itemSchema is null || !ContainsWriteOnly(itemSchema))
        {
            foreach (var item in submitted.EnumerateArray())
                result.Add(JsonNode.Parse(item.GetRawText()));
            return result;
        }

        var submittedItems = submitted.EnumerateArray().ToArray();
        var used = new HashSet<int>();
        for (var index = 0; index < submittedItems.Length; index++)
        {
            var item = submittedItems[index];
            if (itemSchema.Type == "object" && itemSchema.Properties is not null &&
                item.ValueKind == JsonValueKind.Object)
            {
                var mergedItem = MergeSubmittedSettings(new JsonObject(), item, itemSchema);
                ApplySchemaDefaults(mergedItem, itemSchema);
                var itemElement = PluginSettingsSchema.ToElement(mergedItem);
                JsonObject? existingObject = null;
                for (var candidateIndex = 0; candidateIndex < existing.Count; candidateIndex++)
                {
                    if (used.Contains(candidateIndex) ||
                        existing[candidateIndex] is not JsonObject candidate) continue;
                    var candidateCopy = (JsonObject)candidate.DeepClone();
                    ApplySchemaDefaults(candidateCopy, itemSchema);
                    var candidateElement = PluginSettingsSchema.ToElement(candidateCopy);
                    if (!PluginSettingsMatchIgnoringWriteOnly(candidateElement, itemElement, itemSchema))
                        continue;
                    existingObject = candidate;
                    used.Add(candidateIndex);
                    break;
                }

                result.Add((JsonNode)MergeSubmittedSettings(
                    existingObject ?? new JsonObject(),
                    item,
                    itemSchema,
                    preserveOmitted || itemSchema.WriteOnly));
            }
            else if (itemSchema.Type == "array" && item.ValueKind == JsonValueKind.Array)
            {
                var mergedItemArray = MergeSubmittedArray(
                    new JsonArray(), item, itemSchema, preserveOmitted: false);
                ApplySchemaDefaults(mergedItemArray, itemSchema);
                var itemElement = PluginSettingsSchema.ToElement(mergedItemArray);
                JsonArray? existingArray = null;
                for (var candidateIndex = 0; candidateIndex < existing.Count; candidateIndex++)
                {
                    if (used.Contains(candidateIndex) ||
                        existing[candidateIndex] is not JsonArray candidate) continue;
                    var candidateCopy = (JsonArray)candidate.DeepClone();
                    ApplySchemaDefaults(candidateCopy, itemSchema);
                    if (!PluginSettingsMatchIgnoringWriteOnly(
                            PluginSettingsSchema.ToElement(candidateCopy), itemElement, itemSchema))
                        continue;
                    existingArray = candidate;
                    used.Add(candidateIndex);
                    break;
                }

                result.Add((JsonNode)MergeSubmittedArray(
                    existingArray ?? new JsonArray(), item, itemSchema, preserveOmitted));
            }
            else
            {
                result.Add(JsonNode.Parse(item.GetRawText()));
            }
        }

        return result;
    }

    private static bool ContainsWriteOnly(PluginSettingsSchemaNode node) =>
        node.WriteOnly ||
        (node.Type == "array" && node.Items is { } items && ContainsWriteOnly(items)) ||
        (node.Type == "object" && node.Properties is { } properties &&
         properties.Values.Any(ContainsWriteOnly));

    private static void ApplySchemaDefaults(JsonNode node, PluginSettingsSchemaNode schema)
    {
        if (schema.Type == "object" && node is JsonObject obj && schema.Properties is { } properties)
        {
            foreach (var (name, child) in properties)
            {
                if (obj.TryGetPropertyValue(name, out var existing) && existing is not null)
                    ApplySchemaDefaults(existing, child);
                else if (child.Default is { } fallback)
                    obj[name] = JsonNode.Parse(fallback.GetRawText());
            }
        }
        else if (schema.Type == "array" && node is JsonArray array && schema.Items is { } items)
        {
            foreach (var item in array)
                if (item is not null) ApplySchemaDefaults(item, items);
        }
    }

    private static bool IsEffectivelyWriteOnly(PluginSettingsSchemaNode node) =>
        node.WriteOnly ||
        (node.Type == "array" && node.Items is { } items && IsEffectivelyWriteOnly(items));

    private static bool TryGetPropertyValue(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
        }

        value = default;
        return false;
    }

    private static bool TryGetPropertyNode(JsonObject element, string name, out JsonNode? value)
    {
        if (element.TryGetPropertyValue(name, out value)) return true;
        foreach (var property in element)
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }

        value = null;
        return false;
    }

    private static bool PluginSettingsMatchIgnoringWriteOnly(
        JsonElement left,
        JsonElement right,
        PluginSettingsSchemaNode node)
    {
        if (IsEffectivelyWriteOnly(node)) return true;
        if (node.Type == "array")
        {
            if (left.ValueKind != JsonValueKind.Array || right.ValueKind != JsonValueKind.Array)
                return JsonElementEquals(left, right);
            if (left.GetArrayLength() != right.GetArrayLength()) return false;
            for (var index = 0; index < left.GetArrayLength(); index++)
            {
                if (node.Items is { } items)
                {
                    if (!PluginSettingsMatchIgnoringWriteOnly(left[index], right[index], items))
                        return false;
                }
                else if (!JsonElementEquals(left[index], right[index]))
                {
                    return false;
                }
            }

            return true;
        }

        if (node.Type == "object" && node.Properties is not null)
        {
            foreach (var (name, childSchema) in node.Properties)
            {
                if (IsEffectivelyWriteOnly(childSchema)) continue;
                var hasLeft = TryGetPropertyValue(left, name, out var leftValue);
                var hasRight = TryGetPropertyValue(right, name, out var rightValue);
                if (childSchema.Type == "object" && childSchema.Properties is not null)
                {
                    using var emptyDocument = JsonDocument.Parse("{}");
                    var empty = emptyDocument.RootElement;
                    if (!PluginSettingsMatchIgnoringWriteOnly(
                            hasLeft ? leftValue : empty,
                            hasRight ? rightValue : empty,
                            childSchema))
                        return false;
                    continue;
                }

                if (hasLeft != hasRight) return false;
                if (hasLeft && !PluginSettingsMatchIgnoringWriteOnly(leftValue, rightValue, childSchema))
                    return false;
            }

            if (node.AdditionalProperties && left.ValueKind == JsonValueKind.Object &&
                right.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in left.EnumerateObject())
                {
                    if (node.Properties.ContainsKey(property.Name)) continue;
                    if (!TryGetPropertyValue(right, property.Name, out var rightValue) ||
                        !JsonElementEquals(property.Value, rightValue)) return false;
                }

                foreach (var property in right.EnumerateObject())
                {
                    if (node.Properties.ContainsKey(property.Name)) continue;
                    if (!TryGetPropertyValue(left, property.Name, out _)) return false;
                }
            }

            return true;
        }

        return JsonElementEquals(left, right);
    }

    private static bool IsExternallySuppliedRequired(string diagnostic, JsonElement effective)
    {
        const string suffix = " is missing and has no default.";
        if (diagnostic.StartsWith("settings.", StringComparison.Ordinal) &&
            diagnostic.EndsWith(suffix, StringComparison.Ordinal))
        {
            var name = diagnostic["settings.".Length..^suffix.Length];
            if (name.Length == 0 || name.Contains('.') || name.Contains(':') || name.Contains(' '))
                return false;
            return TryGetPropertyValue(effective, name, out _);
        }

        const string nestedMarker = ": required property '";
        const string nestedSuffix = "; using schema default.";
        if (!diagnostic.StartsWith("settings.", StringComparison.Ordinal) ||
            !diagnostic.EndsWith(nestedSuffix, StringComparison.Ordinal)) return false;
        var marker = diagnostic.IndexOf(nestedMarker, StringComparison.Ordinal);
        if (marker <= "settings.".Length) return false;
        var leafStart = marker + nestedMarker.Length;
        var leafEnd = diagnostic.IndexOf('\'', leafStart);
        if (leafEnd <= leafStart) return false;
        var path = diagnostic["settings.".Length..marker]
            .Split(": ", StringSplitOptions.RemoveEmptyEntries);
        if (path.Length == 0) return false;
        return EffectiveHasRequired(effective, path, 0, diagnostic[leafStart..leafEnd]);
    }

    private static bool EffectiveHasRequired(
        JsonElement current,
        string[] path,
        int depth,
        string leaf)
    {
        if (current.ValueKind == JsonValueKind.Array)
            return current.EnumerateArray().Any(item => EffectiveHasRequired(item, path, depth, leaf));
        if (current.ValueKind != JsonValueKind.Object) return false;
        if (depth < path.Length)
            return TryGetPropertyValue(current, path[depth], out var next) &&
                   EffectiveHasRequired(next, path, depth + 1, leaf);
        return TryGetPropertyValue(current, leaf, out _);
    }

    private static bool SubmittedWriteOnlyValuesMatch(
        JsonElement submitted,
        JsonElement effective,
        PluginSettingsSchemaNode node,
        bool inheritedWriteOnly = false)
    {
        if (submitted.ValueKind != JsonValueKind.Object || node.Type != "object" ||
            node.Properties is null) return true;
        var secretScope = inheritedWriteOnly || node.WriteOnly;
        foreach (var property in submitted.EnumerateObject())
        {
            if (!TryGetSchemaProperty(node.Properties, property.Name, out var name, out var child) ||
                child is null) continue;
            if (!TryGetPropertyValue(effective, name, out var effectiveValue))
            {
                if (secretScope || ContainsWriteOnly(child)) return false;
                continue;
            }

            if (child.Type == "object" && child.Properties is not null)
            {
                if (!SubmittedWriteOnlyValuesMatch(property.Value, effectiveValue, child, secretScope))
                    return false;
                continue;
            }

            if (child.Type == "array" && child.Items is { } items &&
                (secretScope || ContainsWriteOnly(items)) &&
                property.Value.ValueKind == JsonValueKind.Array)
            {
                if (!SubmittedWriteOnlyArrayMatches(property.Value, effectiveValue, items, secretScope))
                    return false;
                continue;
            }

            if ((secretScope || IsEffectivelyWriteOnly(child)) &&
                !JsonElementEquals(property.Value, effectiveValue)) return false;
        }

        return true;
    }

    private static bool SubmittedWriteOnlyArrayMatches(
        JsonElement submitted,
        JsonElement effective,
        PluginSettingsSchemaNode itemSchema,
        bool inheritedWriteOnly = false)
    {
        if (effective.ValueKind != JsonValueKind.Array ||
            submitted.GetArrayLength() != effective.GetArrayLength()) return false;
        for (var index = 0; index < submitted.GetArrayLength(); index++)
        {
            var item = submitted[index];
            var effectiveItem = effective[index];
            if (itemSchema.Type == "object" && itemSchema.Properties is not null)
            {
                if (!SubmittedWriteOnlyValuesMatch(item, effectiveItem, itemSchema, inheritedWriteOnly))
                    return false;
            }
            else if (itemSchema.Type == "array" && itemSchema.Items is { } nested &&
                     item.ValueKind == JsonValueKind.Array)
            {
                if (!SubmittedWriteOnlyArrayMatches(item, effectiveItem, nested, inheritedWriteOnly))
                    return false;
            }
            else if ((inheritedWriteOnly || IsEffectivelyWriteOnly(itemSchema)) &&
                     !JsonElementEquals(item, effectiveItem))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetSchemaProperty(
        IReadOnlyDictionary<string, PluginSettingsSchemaNode> properties,
        string name,
        out string canonical,
        out PluginSettingsSchemaNode? node)
    {
        if (properties.TryGetValue(name, out var exact))
        {
            canonical = name;
            node = exact;
            return true;
        }

        foreach (var (key, value) in properties)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            canonical = key;
            node = value;
            return true;
        }

        canonical = string.Empty;
        node = null;
        return false;
    }

    private static bool JsonElementEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var leftProperties = left.EnumerateObject().ToArray();
                var rightProperties = right.EnumerateObject().ToArray();
                if (leftProperties.Length != rightProperties.Length) return false;
                foreach (var property in leftProperties)
                {
                    var found = false;
                    foreach (var candidate in rightProperties)
                    {
                        if (!string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)) continue;
                        if (!JsonElementEquals(property.Value, candidate.Value)) return false;
                        found = true;
                        break;
                    }

                    if (!found) return false;
                }

                return true;
            }
            case JsonValueKind.Array:
            {
                if (left.GetArrayLength() != right.GetArrayLength()) return false;
                for (var index = 0; index < left.GetArrayLength(); index++)
                    if (!JsonElementEquals(left[index], right[index])) return false;
                return true;
            }
            case JsonValueKind.Number:
                if (left.GetRawText() == right.GetRawText()) return true;
                return left.TryGetDecimal(out var leftDecimal) &&
                       right.TryGetDecimal(out var rightDecimal) &&
                       leftDecimal == rightDecimal;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return true;
            default:
                return left.GetRawText() == right.GetRawText();
        }
    }

    internal async Task<ProviderConfigSnapshot> UpsertProfileAsync(
        string rawProfileId,
        ProviderProfileUpsertRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profileId = ValidateIdentifier(rawProfileId, "profile");
        var sourceId = ValidateIdentifier(request.SourceId, "source");
        if (string.IsNullOrWhiteSpace(request.Model))
            throw new ArgumentException("Model ID is required.", nameof(request));
        var model = request.Model.Trim();

        if (request.ContextWindow is <= 0)
            throw new ArgumentException("ContextWindow must be a positive integer token count.", nameof(request));

        var settings = new ChatClientProfileSettings(
            request.MaxOutputTokens,
            string.IsNullOrWhiteSpace(request.ReasoningEffort) ? null : request.ReasoningEffort.Trim(),
            request.EnableWebFetch,
            request.EnableCodeInterpreter,
            string.IsNullOrWhiteSpace(request.FileSearchVectorStoreId) ? null : request.FileSearchVectorStoreId.Trim());
        settings.Validate();

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = GetOrCreateObject(root, MaieuticsOptions.SectionName);
                EnsureNotLegacySchema(maieutics);

                var knownSources = new HashSet<string>(modelCatalog.GetModelSourceIds(), StringComparer.OrdinalIgnoreCase);
                if (TryGetObject(maieutics, "Sources") is { } sourcesObj)
                {
                    foreach (var (key, _) in sourcesObj) knownSources.Add(key);
                }

                if (!knownSources.Contains(sourceId))
                    throw new ArgumentException($"Unknown model source '{sourceId}'.");

                var profiles = GetOrCreateObject(maieutics, "Profiles");
                var existingKey = FindPropertyName(profiles, profileId);
                if (existingKey is not null && !string.Equals(existingKey, profileId, StringComparison.Ordinal))
                    profiles.Remove(existingKey);

                profiles[profileId] = BuildProfileJson(sourceId, model, settings, request.ContextWindow);

                var currentDefault = GetString(maieutics, "DefaultProfile");
                if (request.SetAsDefault || string.IsNullOrWhiteSpace(currentDefault))
                    SetProperty(maieutics, "DefaultProfile", profileId);

                await WriteAndReloadAsync(configPath, root, originalBytes, fileExisted, originalUnixMode, cancellationToken)
                    .ConfigureAwait(false);

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal async Task<ProviderConfigSnapshot> BatchUpdateProfilesAsync(
        ProviderProfileBatchRequest batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var rawUpserts = batch.Upserts;
        var rawDeletes = batch.Deletes;
        if (rawUpserts.Count == 0 && rawDeletes.Count == 0)
            return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

        var expectedSourceId = string.IsNullOrWhiteSpace(batch.ExpectedSourceId)
            ? null
            : ValidateIdentifier(batch.ExpectedSourceId, "source");
        var expectedConfigFingerprint = string.IsNullOrWhiteSpace(batch.ExpectedConfigFingerprint)
            ? null
            : batch.ExpectedConfigFingerprint.Trim();

        var validatedDeletes = new List<string>(rawDeletes.Count);
        var deleteSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawDeleteId in rawDeletes)
        {
            var deleteId = ValidateIdentifier(rawDeleteId, "profile");
            if (!deleteSet.Add(deleteId))
                throw new ArgumentException($"Duplicate profile ID '{deleteId}' in delete list.", nameof(batch));
            validatedDeletes.Add(deleteId);
        }

        var validatedUpserts = new List<(string ProfileId, string SourceId, string Model, ChatClientProfileSettings Settings, long? ContextWindow, bool SetAsDefault, bool CreateOnly)>(rawUpserts.Count);
        var upsertSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? explicitDefaultProfileId = null;
        foreach (var item in rawUpserts)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(item.Request);
            var profileId = ValidateIdentifier(item.ProfileId, "profile");
            if (!upsertSet.Add(profileId))
                throw new ArgumentException($"Duplicate profile ID '{profileId}' in batch request.", nameof(batch));
            if (!item.CreateOnly && deleteSet.Contains(profileId))
                throw new ArgumentException($"Profile '{profileId}' cannot be updated and deleted in the same batch.", nameof(batch));

            var sourceId = ValidateIdentifier(item.Request.SourceId, "source");
            if (expectedSourceId is not null &&
                !string.Equals(sourceId, expectedSourceId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Profile '{profileId}' targets source '{sourceId}', which does not match expected source '{expectedSourceId}'.",
                    nameof(batch));
            }

            if (string.IsNullOrWhiteSpace(item.Request.Model))
                throw new ArgumentException($"Model ID is required for profile '{profileId}'.", nameof(batch));
            var model = item.Request.Model.Trim();

            if (item.Request.ContextWindow is <= 0)
                throw new ArgumentException("ContextWindow must be a positive integer token count.", nameof(batch));

            var settings = new ChatClientProfileSettings(
                item.Request.MaxOutputTokens,
                string.IsNullOrWhiteSpace(item.Request.ReasoningEffort) ? null : item.Request.ReasoningEffort.Trim(),
                item.Request.EnableWebFetch,
                item.Request.EnableCodeInterpreter,
                string.IsNullOrWhiteSpace(item.Request.FileSearchVectorStoreId)
                    ? null
                    : item.Request.FileSearchVectorStoreId.Trim());
            settings.Validate();

            if (item.Request.SetAsDefault)
            {
                if (explicitDefaultProfileId is not null)
                    throw new ArgumentException("Only one profile can be marked as default in a batch request.", nameof(batch));
                explicitDefaultProfileId = profileId;
            }

            validatedUpserts.Add((profileId, sourceId, model, settings, item.Request.ContextWindow, item.Request.SetAsDefault, item.CreateOnly));
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                if (expectedConfigFingerprint is not null)
                {
                    var currentFingerprint = ComputeConfigFingerprint(originalBytes, fileExisted);
                    if (!string.Equals(currentFingerprint, expectedConfigFingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ProviderConfigurationConflictException(
                            "Provider configuration changed since this view was loaded. Refresh and try again.");
                    }
                }

                var maieutics = GetOrCreateObject(root, MaieuticsOptions.SectionName);
                EnsureNotLegacySchema(maieutics);

                var knownSources = new HashSet<string>(modelCatalog.GetModelSourceIds(), StringComparer.OrdinalIgnoreCase);
                if (TryGetObject(maieutics, "Sources") is { } sourcesObj)
                {
                    foreach (var (key, _) in sourcesObj) knownSources.Add(key);
                }

                foreach (var upsert in validatedUpserts)
                {
                    if (!knownSources.Contains(upsert.SourceId))
                        throw new ArgumentException($"Unknown model source '{upsert.SourceId}'.");
                }

                var profiles = GetOrCreateObject(maieutics, "Profiles");
                var readOnlyRuntimeProfileIds = new HashSet<string>(
                    modelCatalog.GetModelProfileSelection().Profiles.Select(static p => p.Id),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var (existingProfileKey, _) in profiles)
                    readOnlyRuntimeProfileIds.Remove(existingProfileKey);

                var deleteKeys = new List<string>(validatedDeletes.Count);
                foreach (var deleteId in validatedDeletes)
                {
                    var existingKey = FindPropertyName(profiles, deleteId);
                    if (existingKey is null)
                        throw new KeyNotFoundException($"Configured model profile '{deleteId}' was not found.");
                    if (expectedSourceId is not null)
                    {
                        var actualSource = GetString(profiles[existingKey] as JsonObject, "Source");
                        if (!string.Equals(actualSource, expectedSourceId, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ProviderConfigurationConflictException(
                                $"Model profile '{deleteId}' belongs to source '{actualSource ?? "unknown"}' instead of '{expectedSourceId}'. Refresh and try again.");
                        }
                    }

                    deleteKeys.Add(existingKey);
                }

                if (expectedSourceId is not null)
                {
                    foreach (var upsert in validatedUpserts)
                    {
                        if (upsert.CreateOnly) continue;
                        var existingKey = FindPropertyName(profiles, upsert.ProfileId);
                        if (existingKey is null)
                        {
                            throw new ProviderConfigurationConflictException(
                                $"Model profile '{upsert.ProfileId}' no longer exists. Refresh and try again.");
                        }

                        var actualSource = GetString(profiles[existingKey] as JsonObject, "Source");
                        if (!string.Equals(actualSource, expectedSourceId, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ProviderConfigurationConflictException(
                                $"Model profile '{upsert.ProfileId}' belongs to source '{actualSource ?? "unknown"}' instead of '{expectedSourceId}'. Refresh and try again.");
                        }
                    }
                }

                foreach (var existingKey in deleteKeys)
                    profiles.Remove(existingKey);

                foreach (var upsert in validatedUpserts)
                {
                    var existingKey = FindPropertyName(profiles, upsert.ProfileId);
                    if (upsert.CreateOnly &&
                        (existingKey is not null || readOnlyRuntimeProfileIds.Contains(upsert.ProfileId)))
                    {
                        throw new ArgumentException($"Model profile '{upsert.ProfileId}' already exists.");
                    }

                    if (existingKey is not null && !string.Equals(existingKey, upsert.ProfileId, StringComparison.Ordinal))
                        profiles.Remove(existingKey);

                    profiles[upsert.ProfileId] = BuildProfileJson(
                        upsert.SourceId,
                        upsert.Model,
                        upsert.Settings,
                        upsert.ContextWindow);
                }

                if (explicitDefaultProfileId is not null)
                {
                    SetProperty(maieutics, "DefaultProfile", explicitDefaultProfileId);
                }
                else
                {
                    ReconcileDefaultProfileAndEmptySections(maieutics);
                }

                await WriteAndReloadAsync(configPath, root, originalBytes, fileExisted, originalUnixMode, cancellationToken)
                    .ConfigureAwait(false);

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static JsonObject BuildProfileJson(
        string sourceId,
        string model,
        ChatClientProfileSettings settings,
        long? contextWindow)
    {
        var profileJson = new JsonObject
        {
            ["Source"] = sourceId,
            ["Model"] = model
        };
        if (settings.MaxOutputTokens is { } maxTokens) profileJson["MaxOutputTokens"] = maxTokens;
        if (settings.ReasoningEffort is not null) profileJson["ReasoningEffort"] = settings.ReasoningEffort;
        if (contextWindow is { } cw) profileJson["ContextWindow"] = cw;
        if (settings.EnableWebFetch) profileJson["EnableWebFetch"] = true;
        if (settings.EnableCodeInterpreter) profileJson["EnableCodeInterpreter"] = true;
        if (settings.FileSearchVectorStoreId is not null)
            profileJson["FileSearchVectorStoreId"] = settings.FileSearchVectorStoreId;
        return profileJson;
    }

    internal async Task<ProviderConfigSnapshot> DeleteProfileAsync(
        string rawProfileId,
        CancellationToken cancellationToken)
    {
        var profileId = ValidateIdentifier(rawProfileId, "profile");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = TryGetObject(root, MaieuticsOptions.SectionName);
                if (maieutics is null)
                    throw new KeyNotFoundException($"Configured model profile '{profileId}' was not found.");
                EnsureNotLegacySchema(maieutics);

                var profiles = TryGetObject(maieutics, "Profiles");
                var existingKey = FindPropertyName(profiles, profileId);
                if (profiles is null || existingKey is null)
                    throw new KeyNotFoundException($"Configured model profile '{profileId}' was not found.");

                profiles.Remove(existingKey);
                ReconcileDefaultProfileAndEmptySections(maieutics);

                await WriteAndReloadAsync(configPath, root, originalBytes, fileExisted, originalUnixMode, cancellationToken)
                    .ConfigureAwait(false);

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal async Task<ProviderConfigSnapshot> SetDefaultProfileAsync(
        string rawProfileId,
        CancellationToken cancellationToken)
    {
        var profileId = ValidateIdentifier(rawProfileId, "profile");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteWithFileLockAsync(async () =>
            {
                var (configPath, originalBytes, fileExisted, originalUnixMode, root) = ReadWritableDocument();
                var maieutics = GetOrCreateObject(root, MaieuticsOptions.SectionName);
                EnsureNotLegacySchema(maieutics);

                var selection = modelCatalog.GetModelProfileSelection();
                var profiles = TryGetObject(maieutics, "Profiles");
                var existsInFile = FindPropertyName(profiles, profileId) is not null;
                var existsInRuntime = selection.Profiles.Any(p =>
                    string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

                if (!existsInFile && !existsInRuntime)
                    throw new KeyNotFoundException($"Model profile '{profileId}' does not exist.");

                SetProperty(maieutics, "DefaultProfile", profileId);

                await WriteAndReloadAsync(configPath, root, originalBytes, fileExisted, originalUnixMode, cancellationToken)
                    .ConfigureAwait(false);

                return await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static JsonObject BuildAndValidateSourceJson(
        string provider,
        ProviderSourceUpsertRequest request,
        string? resolvedValidationKey,
        string? apiKeySecretName,
        string? preservedPlaintextKey)
    {
        var endpoint = ParseOptionalUri(request.Endpoint, "Endpoint");
        var vendor = NormalizeOptionalString(request.Vendor);

        var obj = new JsonObject
        {
            ["Provider"] = provider
        };

        if (apiKeySecretName is not null)
            obj["ApiKeySecret"] = apiKeySecretName;
        else if (preservedPlaintextKey is not null)
            obj["ApiKey"] = preservedPlaintextKey;

        if (endpoint is not null) obj["Endpoint"] = endpoint.AbsoluteUri;
        if (vendor is not null) obj["Vendor"] = vendor;

        switch (provider)
        {
            case "OpenAI":
            {
                var flavor = OpenAiApiFlavor.Responses;
                if (!string.IsNullOrWhiteSpace(request.ApiFlavor) &&
                    !Enum.TryParse(request.ApiFlavor.Trim(), ignoreCase: true, out flavor))
                {
                    throw new ArgumentException("OpenAI ApiFlavor must be 'Responses' or 'ChatCompletions'.");
                }

                var authentication = OpenAiAuthentication.ApiKey;
                if (!string.IsNullOrWhiteSpace(request.Authentication) &&
                    !Enum.TryParse(request.Authentication.Trim(), ignoreCase: true, out authentication))
                {
                    throw new ArgumentException("OpenAI Authentication must be 'ApiKey' or 'EntraId'.");
                }

                var options = new OpenAiSourceOptions
                {
                    Provider = "OpenAI",
                    ApiFlavor = flavor,
                    RequestReasoningSummary = request.RequestReasoningSummary ?? false,
                    ApiKey = resolvedValidationKey ?? string.Empty,
                    ApiKeySecret = apiKeySecretName,
                    Endpoint = endpoint,
                    Vendor = vendor,
                    MaxOutputTokens = request.MaxOutputTokens,
                    ReasoningEffort = NormalizeOptionalString(request.ReasoningEffort),
                    Authentication = authentication,
                    Deployment = NormalizeOptionalString(request.Deployment),
                    ApiVersion = NormalizeOptionalString(request.ApiVersion)
                };
                options.Validate();

                if (options.ApiFlavor != OpenAiApiFlavor.Responses)
                    obj["ApiFlavor"] = options.ApiFlavor.ToString();
                if (options.RequestReasoningSummary)
                    obj["RequestReasoningSummary"] = true;
                if (options.MaxOutputTokens is { } maxTokens)
                    obj["MaxOutputTokens"] = maxTokens;
                if (options.ReasoningEffort is not null)
                    obj["ReasoningEffort"] = options.ReasoningEffort;
                if (options.Authentication != OpenAiAuthentication.ApiKey)
                    obj["Authentication"] = options.Authentication.ToString();
                if (options.Deployment is not null)
                    obj["Deployment"] = options.Deployment;
                if (options.ApiVersion is not null)
                    obj["ApiVersion"] = options.ApiVersion;
                break;
            }
            case "Anthropic":
            {
                var options = new AnthropicSourceOptions
                {
                    Provider = "Anthropic",
                    ApiKey = resolvedValidationKey ?? string.Empty,
                    ApiKeySecret = apiKeySecretName,
                    Endpoint = endpoint,
                    Vendor = vendor,
                    MaxOutputTokens = request.MaxOutputTokens,
                    ThinkingBudgetTokens = request.ThinkingBudgetTokens,
                    ThinkingEffort = NormalizeOptionalString(request.ThinkingEffort),
                    PromptCaching = request.PromptCaching ?? true
                };
                options.Validate();

                if (options.MaxOutputTokens is { } maxTokens)
                    obj["MaxOutputTokens"] = maxTokens;
                if (options.ThinkingBudgetTokens is { } budget)
                    obj["ThinkingBudgetTokens"] = budget;
                if (options.ThinkingEffort is not null)
                    obj["ThinkingEffort"] = options.ThinkingEffort;
                if (!options.PromptCaching)
                    obj["PromptCaching"] = false;
                break;
            }
            case "Google":
            {
                var options = new GeminiSourceOptions
                {
                    Provider = "Google",
                    ApiKey = resolvedValidationKey ?? string.Empty,
                    ApiKeySecret = apiKeySecretName,
                    Endpoint = endpoint,
                    Vendor = vendor,
                    MaxOutputTokens = request.MaxOutputTokens,
                    ThinkingBudgetTokens = request.ThinkingBudgetTokens,
                    ThinkingLevel = NormalizeOptionalString(request.ThinkingLevel),
                    IncludeThoughts = request.IncludeThoughts ?? true,
                    GoogleSearch = request.GoogleSearch ?? true,
                    CachedContent = NormalizeOptionalString(request.CachedContent)
                };
                options.Validate();

                if (options.MaxOutputTokens is { } maxTokens)
                    obj["MaxOutputTokens"] = maxTokens;
                if (options.ThinkingBudgetTokens is { } budget)
                    obj["ThinkingBudgetTokens"] = budget;
                if (options.ThinkingLevel is not null)
                    obj["ThinkingLevel"] = options.ThinkingLevel;
                if (!options.IncludeThoughts)
                    obj["IncludeThoughts"] = false;
                if (!options.GoogleSearch)
                    obj["GoogleSearch"] = false;
                if (options.CachedContent is not null)
                    obj["CachedContent"] = options.CachedContent;
                break;
            }
            default:
                throw new ArgumentException($"Unsupported managed API provider '{provider}'.");
        }

        return obj;
    }

    private const UnixFileMode DefaultConfigUnixMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private async Task WriteAndReloadAsync(
        string configPath,
        JsonObject root,
        byte[]? originalBytes,
        bool fileExisted,
        UnixFileMode? originalUnixMode,
        CancellationToken cancellationToken,
        Func<Task>? restoreSecretBeforeReload = null)
    {
        var fileWritten = false;
        var rolledBack = false;
        try
        {
            WriteJsonAtomically(configPath, root, originalUnixMode);
            fileWritten = true;
            var reload = await reloader.ReloadNowAsync(cancellationToken).ConfigureAwait(false);
            if (reload.Outcome == MaieuticsConfigurationReloadOutcome.Rejected)
            {
                rolledBack = true;
                await RollbackUpdateAsync(
                        configPath,
                        originalBytes,
                        fileExisted,
                        originalUnixMode,
                        restoreSecretBeforeReload,
                        restoreFileAndReload: true)
                    .ConfigureAwait(false);

                throw new InvalidOperationException(
                    "The updated configuration was rejected by the runtime validator; previous configuration was restored.");
            }
        }
        catch when (!rolledBack)
        {
            await RollbackUpdateAsync(
                    configPath,
                    originalBytes,
                    fileExisted,
                    originalUnixMode,
                    restoreSecretBeforeReload,
                    restoreFileAndReload: fileWritten)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task RollbackUpdateAsync(
        string configPath,
        byte[]? originalBytes,
        bool fileExisted,
        UnixFileMode? originalUnixMode,
        Func<Task>? restoreSecretBeforeReload,
        bool restoreFileAndReload)
    {
        // Restore secret credentials before reloading so the runtime never binds the rolled-back
        // configuration against the newly written secret.
        if (restoreSecretBeforeReload is not null)
            await restoreSecretBeforeReload().ConfigureAwait(false);

        if (!restoreFileAndReload)
            return;

        await RestoreFileQuietlyAsync(configPath, originalBytes, fileExisted, originalUnixMode)
            .ConfigureAwait(false);
        try
        {
            await reloader.ReloadNowAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to re-sync runtime configuration after rolling back maieutics.json.");
        }
    }

    private (string ConfigPath, byte[]? OriginalBytes, bool FileExisted, UnixFileMode? OriginalUnixMode, JsonObject Root)
        ReadWritableDocument()
    {
        var path = configurationFile.Path;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("No writable maieutics.json configuration path is configured.");

        byte[]? originalBytes = null;
        UnixFileMode? originalUnixMode = null;
        var fileExisted = File.Exists(path);
        JsonObject root;
        if (fileExisted)
        {
            if (!OperatingSystem.IsWindows())
                originalUnixMode = File.GetUnixFileMode(path);
            originalBytes = ReadAllBytesShared(path);
            var text = Encoding.UTF8.GetString(originalBytes);
            var parsed = string.IsNullOrWhiteSpace(text)
                ? new JsonObject()
                : JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, LenientJsonDocumentOptions);
            root = parsed as JsonObject
                   ?? throw new InvalidOperationException("The active maieutics.json root must be a JSON object.");
        }
        else
        {
            root = new JsonObject();
        }

        return (path, originalBytes, fileExisted, originalUnixMode, root);
    }

    private static string ResolveWritableSecretName(
        JsonObject sources,
        string sourceId,
        string? existingKey,
        string? existingSecretName)
    {
        if (!string.IsNullOrWhiteSpace(existingSecretName))
        {
            var normalizedExisting = ApiKeySecretStore.NormalizeSecretName(existingSecretName);
            if (!IsSecretReferencedByOtherSource(sources, normalizedExisting, existingKey))
                return normalizedExisting;
        }

        var normalizedSource = ApiKeySecretStore.NormalizeSecretName(sourceId);
        if (!IsSecretReferencedByOtherSource(sources, normalizedSource, existingKey))
            return normalizedSource;

        var prefix = normalizedSource.Length > 48 ? normalizedSource[..48] : normalizedSource;
        while (true)
        {
            var candidate = $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 1 + 8, 64)];
            if (!IsSecretReferencedByOtherSource(sources, candidate, existingKey))
                return candidate;
        }
    }

    private static bool IsSecretReferencedByOtherSource(
        JsonObject? sources,
        string secretName,
        string? excludedSourceKey = null)
    {
        if (sources is null || string.IsNullOrWhiteSpace(secretName))
            return false;

        string target;
        try
        {
            target = ApiKeySecretStore.NormalizeSecretName(secretName);
        }
        catch (ArgumentException)
        {
            target = secretName.Trim();
        }

        foreach (var (key, value) in sources)
        {
            if (excludedSourceKey is not null &&
                string.Equals(key, excludedSourceKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value is not JsonObject sourceObj)
                continue;

            var referenced = GetString(sourceObj, "ApiKeySecret");
            if (string.IsNullOrWhiteSpace(referenced))
                continue;

            try
            {
                if (string.Equals(ApiKeySecretStore.NormalizeSecretName(referenced), target, StringComparison.Ordinal))
                    return true;
            }
            catch (ArgumentException)
            {
                if (string.Equals(referenced.Trim(), target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private async Task<T> ExecuteWithFileLockAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var path = configurationFile.Path;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("No writable maieutics.json configuration path is configured.");

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var lockPath = path + ".lock";
        await using var lockStream = await AcquireCrossProcessLockAsync(lockPath, cancellationToken).ConfigureAwait(false);
        return await action().ConfigureAwait(false);
    }

    private static async Task<FileStream> AcquireCrossProcessLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + (long)CrossProcessLockTimeout.TotalMilliseconds;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void WriteJsonAtomically(string path, JsonObject root, UnixFileMode? targetUnixMode)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, IndentedJsonWriterOptions))
        {
            root.WriteTo(writer);
        }

        buffer.WriteByte((byte)'\n');
        WriteBytesAtomically(path, buffer.ToArray(), targetUnixMode);
    }

    private static void WriteBytesAtomically(string path, byte[] payload, UnixFileMode? targetUnixMode)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(
            directory ?? ".",
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var effectiveMode = targetUnixMode ?? DefaultConfigUnixMode;
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = effectiveMode
                };
                using (var stream = new FileStream(tempPath, options))
                {
                    stream.Write(payload);
                }

                // Re-apply explicit mode so process umask does not strip preserved bits when
                // updating an existing file, while 0600 files remain strictly owner-only.
                File.SetUnixFileMode(tempPath, effectiveMode);
            }
            else
            {
                File.WriteAllBytes(tempPath, payload);
            }

            MoveWithWindowsRetry(tempPath, path);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        const int maxAttempts = 10;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = MaieuticsRuntimeConfiguration.OpenConfigurationRead(path);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (Exception exception) when (
                OperatingSystem.IsWindows() &&
                attempt + 1 < maxAttempts &&
                exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    private static void MoveWithWindowsRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 10;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception exception) when (
                OperatingSystem.IsWindows() &&
                attempt + 1 < maxAttempts &&
                exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    private static void DeleteWithWindowsRetry(string path)
    {
        const int maxAttempts = 10;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (Exception exception) when (
                OperatingSystem.IsWindows() &&
                attempt + 1 < maxAttempts &&
                exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    private async Task RestoreFileQuietlyAsync(
        string path,
        byte[]? originalBytes,
        bool fileExisted,
        UnixFileMode? originalUnixMode)
    {
        try
        {
            if (fileExisted && originalBytes is not null)
            {
                await Task.Run(() => WriteBytesAtomically(path, originalBytes, originalUnixMode), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else if (!fileExisted && File.Exists(path))
            {
                await Task.Run(() => DeleteWithWindowsRetry(path), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to restore maieutics.json after a rejected update.");
        }
    }

    private async Task RestoreSecretQuietlyAsync(string secretName, string? previousValue)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(previousValue))
                await apiKeySecrets.DeleteAsync(secretName, CancellationToken.None).ConfigureAwait(false);
            else
                await apiKeySecrets.SetAsync(secretName, previousValue, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to restore API key secret '{SecretName}' after rollback.", secretName);
        }
    }

    private async Task DeleteSecretQuietlyAsync(string secretName)
    {
        try
        {
            await apiKeySecrets.DeleteAsync(secretName, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to remove API key secret '{SecretName}'.", secretName);
        }
    }

    private void ReconcileDefaultProfileAndEmptySections(JsonObject maieutics)
    {
        var sourcesKey = FindPropertyName(maieutics, "Sources");
        var sources = sourcesKey is not null ? maieutics[sourcesKey] as JsonObject : null;
        if (sources is { Count: 0 } && sourcesKey is not null)
        {
            maieutics.Remove(sourcesKey);
        }

        var profilesKey = FindPropertyName(maieutics, "Profiles");
        var profiles = profilesKey is not null ? maieutics[profilesKey] as JsonObject : null;
        var defaultKey = FindPropertyName(maieutics, "DefaultProfile");
        var currentDefault = defaultKey is not null ? GetString(maieutics, "DefaultProfile") : null;

        if (profiles is null || profiles.Count == 0)
        {
            if (profilesKey is not null) maieutics.Remove(profilesKey);
            if (defaultKey is not null) maieutics.Remove(defaultKey);
            return;
        }

        if (string.IsNullOrWhiteSpace(currentDefault) || FindPropertyName(profiles, currentDefault) is null)
        {
            var firstRemaining = profiles.Select(static pair => pair.Key).FirstOrDefault();
            if (firstRemaining is not null)
                SetProperty(maieutics, "DefaultProfile", firstRemaining);
            else if (defaultKey is not null)
                maieutics.Remove(defaultKey);
        }
    }

    private async Task<(string CredentialSource, bool HasApiKey)> DescribeCredentialsAsync(
        string sourceId,
        string provider,
        JsonObject entry,
        CancellationToken cancellationToken)
    {
        if (string.Equals(provider, ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase))
            return ("oauth", false);

        if (string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(GetString(entry, "Authentication"), "EntraId", StringComparison.OrdinalIgnoreCase))
            return ("entra-id", false);

        var secretName = GetString(entry, "ApiKeySecret");
        var plaintext = GetString(entry, "ApiKey");
        if (!string.IsNullOrWhiteSpace(TryGetEnvironmentApiKey(sourceId, entry)))
            return ("environment", true);

        if (!string.IsNullOrWhiteSpace(secretName))
        {
            var exists = await apiKeySecrets.HasSecretAsync(secretName, cancellationToken).ConfigureAwait(false);
            return ("secret-store", exists);
        }

        if (!string.IsNullOrWhiteSpace(plaintext))
            return ("config-plaintext", true);

        return ("none", false);
    }

    private string? TryGetEnvironmentApiKey(string sourceId, JsonObject? existingFileEntry)
    {
        var configured = configuration[$"{MaieuticsOptions.SectionName}:Sources:{sourceId}:ApiKey"];
        if (string.IsNullOrWhiteSpace(configured)) return null;

        var fileKey = GetString(existingFileEntry, "ApiKey");
        if (!string.IsNullOrWhiteSpace(fileKey) && string.Equals(fileKey, configured, StringComparison.Ordinal))
            return null;

        return configured;
    }

    private static string ComputeConfigFingerprint(byte[]? rawBytes, bool exists) =>
        !exists || rawBytes is null
            ? "missing"
            : Convert.ToHexStringLower(SHA256.HashData(rawBytes));

    private JsonObject? TryReadConfigDocument(string? path, out bool exists, out string fingerprint)
    {
        exists = false;
        fingerprint = "missing";
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        exists = true;
        try
        {
            var rawBytes = ReadAllBytesShared(path);
            fingerprint = ComputeConfigFingerprint(rawBytes, exists: true);
            if (rawBytes.Length == 0) return new JsonObject();
            var text = Encoding.UTF8.GetString(rawBytes);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, LenientJsonDocumentOptions)
                as JsonObject;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to read active maieutics.json for provider configuration snapshot.");
            return null;
        }
    }

    private bool HasLegacySchemaInConfiguration()
    {
        var root = configuration.GetSection(MaieuticsOptions.SectionName);
        return root.GetSection("Model").GetChildren().Any() ||
               root.GetSection("Providers").GetChildren().Any();
    }

    private static bool HasLegacySchema(JsonObject? maieutics)
    {
        if (maieutics is null) return false;
        return (TryGetObject(maieutics, "Model")?.Count ?? 0) > 0 ||
               (TryGetObject(maieutics, "Providers")?.Count ?? 0) > 0;
    }

    private void EnsureNotLegacySchema(JsonObject? maieutics)
    {
        if (HasLegacySchema(maieutics) || HasLegacySchemaInConfiguration())
            throw new InvalidOperationException(
                "The active configuration uses legacy Model/Providers schema. Migrate to named Sources/Profiles before editing via API management.");
    }

    private static string ValidateIdentifier(string? value, string kind)
    {
        try
        {
            return new AgentModelProfileId(value ?? string.Empty).Value;
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"The model {kind} identifier is invalid.", kind, exception);
        }
    }

    private static bool IsManagedApiProvider(string? provider) =>
        string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, "Anthropic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, "Google", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeManagedProvider(string? provider)
    {
        if (string.Equals(provider?.Trim(), "OpenAI", StringComparison.OrdinalIgnoreCase)) return "OpenAI";
        if (string.Equals(provider?.Trim(), "Anthropic", StringComparison.OrdinalIgnoreCase)) return "Anthropic";
        if (string.Equals(provider?.Trim(), "Google", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(provider?.Trim(), "Gemini", StringComparison.OrdinalIgnoreCase)) return "Google";
        throw new ArgumentException("Provider must be 'OpenAI', 'Anthropic', or 'Google'.", nameof(provider));
    }

    private static Uri? ParseOptionalUri(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"{paramName} must be an absolute HTTP or HTTPS URI.", paramName);
        }

        return uri;
    }

    private static string? NormalizeOptionalString(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static string? FindPropertyName(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        }

        return null;
    }

    private static JsonObject? TryGetObject(JsonObject? parent, string name)
    {
        if (parent is null) return null;
        var key = FindPropertyName(parent, name);
        return key is not null ? parent[key] as JsonObject : null;
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string canonicalName)
    {
        var key = FindPropertyName(parent, canonicalName);
        if (key is not null && parent[key] is JsonObject existing) return existing;
        if (key is not null) parent.Remove(key);
        var created = new JsonObject();
        parent[canonicalName] = created;
        return created;
    }

    private static void SetProperty(JsonObject parent, string canonicalName, string value)
    {
        var key = FindPropertyName(parent, canonicalName);
        if (key is not null && !string.Equals(key, canonicalName, StringComparison.Ordinal))
            parent.Remove(key);
        parent[canonicalName] = value;
    }

    private static string? GetString(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        var key = FindPropertyName(obj, name);
        if (key is null || obj[key] is not JsonValue value) return null;
        return value.TryGetValue<string>(out var text) ? text : value.ToString();
    }

    private static bool? GetBool(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        var key = FindPropertyName(obj, name);
        if (key is null || obj[key] is not JsonValue value) return null;
        if (value.TryGetValue<bool>(out var flag)) return flag;
        return value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) ? parsed : null;
    }

    private static int? GetInt(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        var key = FindPropertyName(obj, name);
        if (key is null || obj[key] is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        return value.TryGetValue<string>(out var text) &&
               int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static long? GetLong(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        var key = FindPropertyName(obj, name);
        if (key is null || obj[key] is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var number)) return number;
        return value.TryGetValue<string>(out var text) &&
               long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
