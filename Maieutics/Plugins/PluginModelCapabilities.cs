using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Configuration;
using Microsoft.Extensions.AI;

namespace Maieutics.Plugins;

/// <summary>Bounded, tool-free auxiliary model completion for approved plugins.</summary>
internal sealed class PluginModelCapabilities
{
    private const int MaximumInputCharacters = 32_768;
    private const int MaximumSystemPromptCharacters = 8_192;
    private const int MaximumResponseCharacters = 32_768;
    private const int DefaultMaxOutputTokens = 256;
    private const int HardMaximumOutputTokens = 2_048;

    private readonly Func<PluginModelCompleteSettings> settingsAccessor;
    private readonly Func<string?, CancellationToken, Task<(IChatClient ChatClient, AgentModelIdentity? Identity, IAsyncDisposable Lease)?>> leaseAcquirer;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _inFlight = new(StringComparer.Ordinal);

    public PluginModelCapabilities(
        IMaieuticsRuntimeConfiguration configuration,
        MaieuticsModelCatalog modelCatalog)
        : this(
            configuration.GetPluginModelCompleteSettings,
            (profile, _) =>
            {
                var lease = profile is null
                    ? modelCatalog.AcquireModel()
                    : modelCatalog.AcquireModelProfile(profile);
                return Task.FromResult<(IChatClient, AgentModelIdentity?, IAsyncDisposable)?>(
                    lease is null ? null : (lease.ChatClient, lease.Identity, lease));
            })
    {
    }

    internal PluginModelCapabilities(
        Func<IMaieuticsRuntimeConfiguration?> runtimeAccessor,
        Func<IMaieuticsRunProfileProvider?>? profileProviderAccessor = null)
        : this(
            () => (runtimeAccessor() ?? throw new InvalidOperationException("Configuration unavailable."))
                .GetPluginModelCompleteSettings(),
            async (profile, ct) =>
            {
                var provider = profileProviderAccessor?.Invoke()
                               ?? runtimeAccessor() as IMaieuticsRunProfileProvider
                               ?? throw new InvalidOperationException("Profile provider unavailable.");
                var lease = profile is null
                    ? await provider.AcquireAsync(ct).ConfigureAwait(false)
                    : await provider.AcquireProfileAsync(profile, ct).ConfigureAwait(false);
                return lease is null ? null : (lease.Profile.ChatClient, lease.Profile.ModelIdentity, lease);
            })
    {
    }

    private PluginModelCapabilities(
        Func<PluginModelCompleteSettings> settingsAccessor,
        Func<string?, CancellationToken, Task<(IChatClient ChatClient, AgentModelIdentity? Identity, IAsyncDisposable Lease)?>> leaseAcquirer)
    {
        this.settingsAccessor = settingsAccessor;
        this.leaseAcquirer = leaseAcquirer;
    }

    internal async Task<JsonElement> ExecuteAsync(
        string pluginId,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        PluginModelCompleteRequest? request;
        try
        {
            request = payload.Deserialize(
                PluginModelCapabilityJsonContext.Default.PluginModelCompleteRequest);
        }
        catch (JsonException)
        {
            throw new PluginCapabilityException(
                "model_invalid_arguments", "The model.complete payload is not a valid request.");
        }

        if (request is null)
            throw new PluginCapabilityException(
                "model_invalid_arguments", "The model.complete payload must be an object.");
        var input = request.Input;
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaximumInputCharacters)
            throw new PluginCapabilityException(
                "model_invalid_arguments",
                $"The model.complete input must be non-empty and at most {MaximumInputCharacters} characters.");
        var systemPrompt = string.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt;
        if (systemPrompt is { Length: > MaximumSystemPromptCharacters })
            throw new PluginCapabilityException(
                "model_invalid_arguments",
                $"The model.complete systemPrompt must be at most {MaximumSystemPromptCharacters} characters.");
        if (request.Profile is not null && string.IsNullOrWhiteSpace(request.Profile))
            throw new PluginCapabilityException(
                "model_invalid_arguments", "The model.complete profile must not be blank when supplied.");

        PluginModelCompleteSettings settings;
        try
        {
            settings = settingsAccessor();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PluginCapabilityException(
                "model_unavailable", "The kernel model configuration is not available.");
        }
        var outputTokens = Math.Clamp(
            request.MaxOutputTokens ?? DefaultMaxOutputTokens,
            1,
            Math.Min(HardMaximumOutputTokens, settings.MaxOutputTokens));

        lock (_gate)
        {
            var active = _inFlight.GetValueOrDefault(pluginId);
            if (active >= settings.MaxConcurrentPerPlugin)
                throw new PluginCapabilityException(
                    "model_rate_limited",
                    "This plugin already has the maximum number of model completions in flight.");
            _inFlight[pluginId] = active + 1;
        }

        IAsyncDisposable? lease = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(settings.Timeout);
            IChatClient chatClient;
            AgentModelIdentity? identity;
            try
            {
                var acquired = await leaseAcquirer(request.Profile, budget.Token).ConfigureAwait(false);
                if (acquired is null)
                    throw new PluginCapabilityException(
                        "model_profile_unknown",
                        $"The configured model profile '{request.Profile}' is not available.");
                (chatClient, identity, lease) = acquired.Value;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                       budget.IsCancellationRequested)
            {
                throw new PluginCapabilityException(
                    "model_timeout", "The model completion did not settle within its budget.");
            }
            catch (PluginCapabilityException)
            {
                throw;
            }
            catch (ArgumentException) when (request.Profile is not null)
            {
                throw new PluginCapabilityException(
                    "model_profile_unknown",
                    $"The configured model profile '{request.Profile}' is not available.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new PluginCapabilityException(
                    "model_unavailable", "The model profile could not be acquired.");
            }

            try
            {
                var collected = new StringBuilder(MaximumResponseCharacters);
                var truncated = false;
                await foreach (var update in chatClient.GetStreamingResponseAsync(
                    [new ChatMessage(ChatRole.User, input)],
                    new ChatOptions
                    {
                        Instructions = systemPrompt,
                        MaxOutputTokens = outputTokens,
                        ToolMode = ChatToolMode.None
                    },
                    budget.Token).ConfigureAwait(false))
                {
                    foreach (var content in update.Contents.OfType<TextContent>())
                    {
                        var value = content.Text;
                        if (value.Length == 0) continue;
                        var remaining = MaximumResponseCharacters - collected.Length;
                        if (remaining <= 0)
                        {
                            truncated = true;
                            break;
                        }

                        var take = Math.Min(remaining, value.Length);
                        collected.Append(value, 0, take);
                        if (take < value.Length)
                        {
                            truncated = true;
                            break;
                        }
                    }

                    if (truncated) break;
                }

                var text = collected.ToString();
                if (truncated)
                {
                    var length = MaximumResponseCharacters - 1;
                    if (char.IsHighSurrogate(text[length - 1])) length--;
                    text = text[..length] + "…";
                }

                var modelId = identity?.Model
                              ?? identity?.ProfileId.Value
                              ?? request.Profile
                              ?? string.Empty;
                return JsonSerializer.SerializeToElement(
                    new PluginModelCompleteResult(text, modelId, truncated),
                    PluginModelCapabilityJsonContext.Default.PluginModelCompleteResult);
            }
            catch (AgentProviderException exception) when (exception.Kind == AgentProviderFailureKind.RateLimited)
            {
                throw new PluginCapabilityException(
                    "model_rate_limited", "The model provider rate-limited the completion.");
            }
            catch (AgentProviderException exception) when (exception.Kind == AgentProviderFailureKind.Timeout)
            {
                throw new PluginCapabilityException(
                    "model_timeout", "The model completion did not settle within its budget.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                       budget.IsCancellationRequested)
            {
                throw new PluginCapabilityException(
                    "model_timeout", "The model completion did not settle within its budget.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new PluginCapabilityException(
                    "model_unavailable", "The model completion failed.");
            }
        }
        finally
        {
            try
            {
                if (lease is not null)
                    await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    var active = _inFlight.GetValueOrDefault(pluginId, 1) - 1;
                    if (active <= 0) _inFlight.Remove(pluginId);
                    else _inFlight[pluginId] = active;
                }
            }
        }
    }

}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = Control.ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(PluginModelCompleteRequest))]
[JsonSerializable(typeof(PluginModelCompleteResult))]
internal sealed partial class PluginModelCapabilityJsonContext : JsonSerializerContext;

internal sealed record PluginModelCompleteRequest(
    string? Profile = null,
    string? SystemPrompt = null,
    string? Input = null,
    int? MaxOutputTokens = null);

internal sealed record PluginModelCompleteResult(string Text, string ModelId, bool Truncated);
