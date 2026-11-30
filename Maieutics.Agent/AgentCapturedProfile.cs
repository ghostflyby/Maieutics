namespace Maieutics.Agent;

/// <summary>Lets child runs hold the exact provider and tool generation of their parent.</summary>
internal sealed class AgentCapturedProfile(IAgentRunProfileLease lease)
{
    private readonly Lock _gate = new();
    private int _holders = 1;

    internal IAgentRunProfileLease Retain(AgentRunProfile profile)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_holders == 0, this);
            _holders = checked(_holders + 1);
            return new ChildLease(this, profile);
        }
    }

    internal ValueTask ReleaseAsync()
    {
        bool final;
        lock (_gate)
            final = --_holders == 0;
        return final ? lease.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class ChildLease(AgentCapturedProfile owner, AgentRunProfile profile) : IAgentRunProfileLease
    {
        private int _disposed;

        public AgentRunProfile Profile { get; } = profile;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0 ? owner.ReleaseAsync() : ValueTask.CompletedTask;
    }
}
