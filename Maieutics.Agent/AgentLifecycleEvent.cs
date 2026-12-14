using System.Text.Json;

namespace Maieutics.Agent;

internal sealed record AgentLifecycleEvent(
    string Event,
    Guid SessionId,
    Guid RunId,
    string? Status = null,
    Guid? CallId = null,
    string? Tool = null,
    JsonElement? Arguments = null,
    JsonElement? Result = null);

internal delegate Task<bool> AgentLifecycleHook(AgentLifecycleEvent notification, CancellationToken cancellationToken);
