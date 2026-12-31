using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.DenoRepl;
using Maieutics.Permissions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics.Execution;

internal sealed class SessionResourceCleanup(
    MaieuticsAgentSessionManager sessions,
    PermissionOverrideRegistry permissions,
    TerminalRegistry terminals,
    DenoReplRegistry repls,
    ILogger<SessionResourceCleanup> logger) : IHostedService
{
    private readonly Lock _gate = new();
    private readonly List<Task> _pending = [];
    private bool _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.SessionReleased += Release;
        return Task.CompletedTask;
    }

    private void Release(AgentSessionId id, bool deleted)
    {
        lock (_gate)
        {
            if (_stopped) return;
            if (deleted) permissions.Clear(id);
            _pending.RemoveAll(static task => task.IsCompleted);
            _pending.Add(DisposeResourcesAsync(id, deleted));
        }
    }

    private async Task DisposeResourcesAsync(AgentSessionId id, bool deleted)
    {
        try { await Task.WhenAll(terminals.ReleaseAsync(id, deleted), repls.ReleaseAsync(id, deleted)).ConfigureAwait(false); }
        catch (Exception error)
        {
            logger.LogWarning("Session resource cleanup failed for {SessionId} ({ErrorType}).", id, error.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.SessionReleased -= Release;
        Task[] pending;
        lock (_gate)
        {
            _stopped = true;
            pending = [.. _pending];
        }

        return pending.Length == 0 ? Task.CompletedTask : Task.WhenAll(pending).WaitAsync(cancellationToken);
    }
}
