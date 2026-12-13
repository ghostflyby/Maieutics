using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    internal AgentLifecycleHook? CaptureAgentHooks()
    {
        lock (_gate)
        {
            if (!_contributionsEnabled || _contributions is null) return null;
            var hooks = _contributions.ActiveExports
                .Where(entry => entry.Registration.ExtensionPoint is ReplExtensionPointName.AgentToolPreInvoke
                    or ReplExtensionPointName.AgentToolPostInvoke or ReplExtensionPointName.SessionLifecycle)
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (notification, cancellationToken) =>
            {
                var point = notification.Event switch
                {
                    "tool.before" => ReplExtensionPointName.AgentToolPreInvoke,
                    "tool.after" => ReplExtensionPointName.AgentToolPostInvoke,
                    _ => ReplExtensionPointName.SessionLifecycle
                };
                var veto = point == ReplExtensionPointName.AgentToolPreInvoke;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                foreach (var hook in hooks)
                {
                    var registration = hook.Registration;
                    if (registration.ExtensionPoint != point) continue;
                    var id = registration.PluginId;
                    bool Current()
                    {
                        lock (_gate)
                            return _contributionsEnabled && !_lifetime.IsCancellationRequested &&
                                !IsApprovalBlockedLock(id) && _contributions.IsCurrent(hook);
                    }

                    if (!Current())
                    {
                        if (veto) return false;
                        continue;
                    }

                    var payload = hook.Descriptor.InspectionsContentReadAll
                        ? notification : notification with { Arguments = null, Result = null };
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var request = JsonSerializer.SerializeToElement(payload, AgentHookJsonContext.Default.AgentLifecycleEvent);
                        var outcome = await InvokeExtensionPointAsync(id, registration.ExportName, point, request, budget.Token)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (outcome.IsError)
                            _logger.LogWarning("Agent hook {Point} failed for plugin {PluginId}.", point, id);
                        if (veto && (outcome.IsError || !Current() ||
                            outcome.Value is not { ValueKind: JsonValueKind.Object } reply ||
                            !reply.TryGetProperty("allow", out var allow) || allow.ValueKind != JsonValueKind.True))
                            return false;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        _logger.LogWarning("Agent hook {Point} unavailable for plugin {PluginId}.", point, id);
                        if (veto || timeout.IsCancellationRequested) return false;
                    }
                }

                if (!veto) return true;
                // A prior handler may have been revoked while another export was awaiting its reply.
                lock (_gate)
                    return _contributionsEnabled && !_lifetime.IsCancellationRequested &&
                        hooks.Where(item => item.Registration.ExtensionPoint == point)
                            .All(item => !IsApprovalBlockedLock(item.Registration.PluginId) && _contributions.IsCurrent(item));
            };
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentLifecycleEvent))]
internal sealed partial class AgentHookJsonContext : JsonSerializerContext;
