using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Counts distinct hosted calls across the provider iterations of a turn.</summary>
internal sealed class AgentBuiltinToolBudget(int? maximum)
{
    private readonly HashSet<(int Iteration, string Id)> _calls = [];

    internal void Observe(IEnumerable<AIContent> contents, int iteration = 0)
    {
        if (maximum is not { } limit) return;
        foreach (var content in contents)
            if (content is ToolCallContent call && call is not FunctionCallContent &&
                _calls.Add((iteration, call.CallId)) && _calls.Count > limit)
                throw new AgentToolLimitExceededException("MaxBuiltinToolCalls", limit);
    }
}
