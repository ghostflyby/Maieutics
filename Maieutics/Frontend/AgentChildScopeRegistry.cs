using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>Bounded map from a spawned child session to the session whose stream presents
/// its approval requests, shared by the spawn tools and the frontend presenter.</summary>
internal sealed class AgentChildScopeRegistry : IAgentChildScopeRegistry
{
    private const int MaximumParentScopes = 256;
    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, AgentSessionId> _parents = [];
    private readonly Queue<AgentSessionId> _parentOrder = new();

    public void RegisterChildScope(AgentSessionId childSessionId, AgentSessionId parentSessionId)
    {
        lock (_gate)
        {
            if (!_parents.TryAdd(childSessionId, parentSessionId)) return;
            _parentOrder.Enqueue(childSessionId);
            while (_parentOrder.Count > MaximumParentScopes) _parents.Remove(_parentOrder.Dequeue());
        }
    }

    public void ReleaseChildScope(AgentSessionId childSessionId)
    {
        lock (_gate)
        {
            _parents.Remove(childSessionId);
        }
    }

    internal AgentSessionId PresentationSession(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            var resolved = sessionId;
            for (var hops = 0; hops < MaximumParentScopes && _parents.TryGetValue(resolved, out var parent); hops++)
                resolved = parent;
            return resolved;
        }
    }
}
