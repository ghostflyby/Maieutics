using Maieutics.Agent;
using Maieutics.Execution;

namespace Maieutics.Frontend;

/// <summary>Prepares the workspace for disk-based commands by saving dirty IDE documents.</summary>
internal sealed class IdeWorkspaceSavePreparation(IdeFunctions ideFunctions) : IWorkspaceSavePreparation
{
    public Task SaveAllAsync(AgentSessionId sessionId, CancellationToken cancellationToken) =>
        ideFunctions.SaveAllForSessionAsync(sessionId, cancellationToken);
}
