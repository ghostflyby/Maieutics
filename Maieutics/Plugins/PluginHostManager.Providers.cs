using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Plugins;

internal sealed record PluginProviderRequest(
    string Operation, string Name, string? Input = null, string? SessionId = null, long? MaxBytes = null, string? CallId = null);

internal sealed record PluginContextIdentity(string PluginId, string Provider, string Item, string SessionId, int Epoch);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginProviderRequest))]
[JsonSerializable(typeof(PluginContextIdentity))]
internal sealed partial class PluginContributionRequestJsonContext : JsonSerializerContext;

internal sealed partial class PluginHostManager
{
    internal sealed record Provider(string Name, ContributionCoordinator.Export Owner);

    internal static string? ProviderField(JsonElement item, string key, int limit) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String && field.GetString() is { } value && value.Length <= limit
            ? value : null;

    internal string? ResolveSessionWorkspaceRoot(AgentSessionId? sessionId) =>
        sessionId is { } id ? _sessionWorkspaceRootResolver?.Invoke(id) : null;

    internal IReadOnlyList<string> AllActiveResourceSchemes()
    {
        lock (_gate)
        {
            if (!_contributionsEnabled || _lifetime.IsCancellationRequested) return [];
            var schemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in CollectProvidersLock(
                         ReplExtensionPointName.ResourceProvider,
                         (manager, pluginId) => manager.IsPluginVisibleToWorkspaceLock(pluginId, workspaceRoot: null)))
                schemes.Add(provider.Name);

            var workspaceRoots = _descriptors
                .Where(static descriptor => descriptor.Scope == PluginScope.Workspace)
                .Select(static descriptor => descriptor.WorkspaceRoot)
                .OfType<string>()
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var workspaceRoot in workspaceRoots)
            {
                if (!IsContributionsEnabledLock(workspaceRoot)) continue;
                foreach (var provider in CollectProvidersLock(
                             ReplExtensionPointName.ResourceProvider,
                             (manager, pluginId) => manager.IsPluginVisibleToWorkspaceLock(pluginId, workspaceRoot)))
                    schemes.Add(provider.Name);
            }

            return schemes.Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal IReadOnlyList<Provider> Providers(string point) => ForWorkspace(null).Providers(point);

    private IReadOnlyList<Provider> ProvidersCore(string point, string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot) || _lifetime.IsCancellationRequested) return [];
            return CollectProvidersLock(point, (manager, pluginId) =>
                manager.IsPluginVisibleToWorkspaceLock(pluginId, workspaceRoot));
        }
    }

    private IReadOnlyList<Provider> CollectProvidersLock(
        string point,
        Func<PluginHostManager, string, bool> predicate)
    {
        var resources = point == ReplExtensionPointName.ResourceProvider;
        var candidates = new Dictionary<string, Provider?>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in _contributions.ExportsFor(point))
        {
            var registration = owner.Registration;
            if (!IsPluginActiveLock(registration.PluginId) || !predicate(this, registration.PluginId)) continue;
            foreach (var entry in owner.Descriptor.Extensions.Where(item => item.Kind == point).Take(32))
            {
                if (ProviderField(entry.Data, "provider", 256) != registration.ExportName ||
                    ProviderField(entry.Data, resources ? "scheme" : "name", 64) is not { Length: > 0 } raw)
                    continue;
                var name = raw.ToLowerInvariant();
                if (resources)
                {
                    if (!ResourceRegistry.IsPluginScheme(name)) continue;
                }
                else if (!char.IsAsciiLetter(name[0]) ||
                         name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                         name is "compact" or "model" or "mcp" or "plugin" or "session" or "permissions"
                             or "status" or "workspace" or "skill" or "prompt" or "maieutics") continue;
                if (!candidates.TryAdd(name, new Provider(name, owner))) candidates[name] = null;
            }
        }
        return candidates.Values.OfType<Provider>().OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    internal Provider? FindCommand(string text) => ForWorkspace(null).FindCommand(text);

    private Provider? FindCommandCore(string text, string? workspaceRoot)
    {
        var code = text.TrimStart();
        if (!code.StartsWith('/')) return null;
        var name = code[1..].Split(null, 2)[0];
        return ProvidersCore(ReplExtensionPointName.Command, workspaceRoot).FirstOrDefault(item =>
            item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private readonly Lazy<byte[]> _referenceKey = new(() => RandomNumberGenerator.GetBytes(32));

    internal string ContextReference(Provider provider, string sessionId, string item)
    {
        var owner = provider.Owner;
        var identity = JsonSerializer.SerializeToUtf8Bytes(new PluginContextIdentity(
            owner.Registration.PluginId, provider.Name, item, sessionId, owner.Epoch),
            PluginContributionRequestJsonContext.Default.PluginContextIdentity);
        return Convert.ToHexStringLower(HMACSHA256.HashData(_referenceKey.Value, identity));
    }

    internal async Task<JsonElement?> InvokeProviderAsync(Provider provider, PluginProviderRequest request,
        CancellationToken cancellationToken, string? workspaceRoot = null)
    {
        var effectiveWorkspaceRoot = workspaceRoot
            ?? (AgentSessionId.TryParse(request.SessionId, out var parsedSession)
                ? _sessionWorkspaceRootResolver?.Invoke(parsedSession)
                : null);
        var registration = provider.Owner.Registration;
        bool Current() => provider.Name == request.Name &&
            ProvidersCore(registration.ExtensionPoint, effectiveWorkspaceRoot).Any(item => item.Name == request.Name &&
                ReferenceEquals(item.Owner, provider.Owner));
        cancellationToken.ThrowIfCancellationRequested();
        if (!Current()) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var callId = Guid.NewGuid().ToString("N");
            var payload = JsonSerializer.SerializeToElement(request with { CallId = callId }, PluginContributionRequestJsonContext.Default.PluginProviderRequest);
            var response = await _invocations.InvokeExportAsync(provider.Owner, payload, budget.Token, callId)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return !budget.IsCancellationRequested && response is { IsError: false } result && Current() &&
                result.Value is { ValueKind: JsonValueKind.Object } value ? value : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
