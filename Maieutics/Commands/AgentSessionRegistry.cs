using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Persistence;

namespace Maieutics.Commands;

/// <summary>
///     Owns the live <see cref="AgentSession" /> index and family SQLite transcript store
///     cache below <see cref="MaieuticsAgentSessionManager" />, so task resources can enumerate
///     live subagent runs and read persisted child reports without depending on the session manager.
/// </summary>
internal sealed class AgentSessionRegistry : IDisposable
{
    internal const int FamilyConnectionCapacity = 8;

    private readonly string? _familiesRoot;
    private readonly Func<AgentSessionId, SqliteTranscriptStore>? _storeFactory;
    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, AgentSession> _liveSessions = [];
    private readonly TranscriptConnectionCache _connections = new(FamilyConnectionCapacity);
    private readonly Dictionary<string, SqliteTranscriptStore> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<AgentSessionId, AgentSessionId> _familyOwners = [];
    private readonly Dictionary<AgentSessionId, string> _sessionWorkspaceRoots = [];
    private bool _disposed;

    public AgentSessionRegistry(
        MaieuticsAgentPersistenceOptions persistence,
        IAgentFamiliesRootPath familiesRoot,
        ObjectStore? objectStore = null)
    {
        _familiesRoot = persistence.Enabled ? familiesRoot.AgentFamiliesRoot : null;
        var store = objectStore;
        _storeFactory = persistence.Enabled
            ? familyId => new SqliteTranscriptStore(
                SqliteTranscriptStore.FamilyDatabasePath(familiesRoot.AgentFamiliesRoot, familyId),
                TryGetRecordedWorkspaceRoot,
                store)
            : null;
    }

    internal AgentSessionRegistry(
        string? familiesRoot = null,
        Func<AgentSessionId, SqliteTranscriptStore>? storeFactory = null)
    {
        _familiesRoot = familiesRoot;
        _storeFactory = storeFactory;
    }

    internal bool PersistenceEnabled => _storeFactory is not null;

    internal string? FamiliesRoot => _familiesRoot;

    internal int OpenFamilyConnections => _connections.OpenCount;

    internal void RegisterLive(AgentSessionId id, AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            _liveSessions[id] = session;
        }
    }

    internal void UnregisterLive(AgentSessionId id)
    {
        lock (_gate)
        {
            _liveSessions.Remove(id);
        }
    }

    internal AgentSession? TryGetLiveSession(AgentSessionId id)
    {
        lock (_gate)
        {
            return _liveSessions.GetValueOrDefault(id);
        }
    }

    internal AgentSessionId[] ListLiveSessionIds()
    {
        lock (_gate)
        {
            return [.. _liveSessions.Keys];
        }
    }

    internal void RecordFamilyOwner(AgentSessionId sessionId, AgentSessionId familyId)
    {
        lock (_gate)
        {
            _familyOwners[sessionId] = familyId;
        }
    }

    internal void RemoveFamilyOwner(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            _familyOwners.Remove(sessionId);
        }
    }

    internal void RecordWorkspaceRootInMemory(AgentSessionId sessionId, string workspaceRoot)
    {
        lock (_gate)
        {
            _sessionWorkspaceRoots[sessionId] = workspaceRoot;
        }
    }

    internal void RecordWorkspaceRoot(AgentSessionId sessionId, string workspaceRoot)
    {
        RecordWorkspaceRootInMemory(sessionId, workspaceRoot);

        if (_storeFactory is not null && TryResolveKnownFamily(sessionId) is { } family)
            RequiredStore(family).TryUpdateWorkspaceRoot(sessionId, workspaceRoot);
    }

    internal void CompareAndSetKnownWorkspaceRoot(
        AgentSessionId sessionId,
        string expectedWorkspaceRoot,
        string newWorkspaceRoot)
    {
        if (_storeFactory is not null && TryResolveKnownFamily(sessionId) is { } family &&
            RequiredStore(family).TryUpdateWorkspaceRoot(
                sessionId, newWorkspaceRoot, expectedWorkspaceRoot: expectedWorkspaceRoot))
        {
            lock (_gate)
            {
                _sessionWorkspaceRoots[sessionId] = newWorkspaceRoot;
            }
        }
    }

    private AgentSessionId? TryResolveKnownFamily(AgentSessionId sessionId)
    {
        if (_familiesRoot is null) return null;
        if (File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, sessionId))) return sessionId;

        lock (_gate)
        {
            if (_familyOwners.TryGetValue(sessionId, out var owner) &&
                File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, owner)))
                return owner;
        }

        return null;
    }

    internal void ForgetWorkspaceRoot(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            _sessionWorkspaceRoots.Remove(sessionId);
        }
    }

    internal string? TryGetRecordedWorkspaceRoot(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            return _sessionWorkspaceRoots.GetValueOrDefault(sessionId);
        }
    }

    internal bool HasRecordedWorkspaceRoot(
        string workspaceRoot,
        AgentSessionId? excludeSessionId = null,
        Func<string, string?>? canonicalize = null)
    {
        lock (_gate)
        {
            foreach (var (sessionId, boundRoot) in _sessionWorkspaceRoots)
            {
                if (excludeSessionId is { } excluded && sessionId == excluded) continue;
                if (WorkspacePaths.Equals(boundRoot, workspaceRoot)) return true;
                if (canonicalize?.Invoke(boundRoot) is { Length: > 0 } canonical &&
                    WorkspacePaths.Equals(canonical, workspaceRoot))
                    return true;
            }
        }

        return false;
    }

    internal bool HasPersistedSessionReferencingWorkspace(
        string workspaceRoot,
        AgentSessionId? excludeSessionId = null,
        Func<string, string?>? canonicalize = null)
    {
        if (_storeFactory is null || _familiesRoot is null || !Directory.Exists(_familiesRoot))
            return false;

        foreach (var directory in Directory.EnumerateDirectories(_familiesRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var familyId)) continue;
            var family = new AgentSessionId(familyId);
            if (!File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, family))) continue;
            if (RequiredStore(family).HasSessionReferencingWorkspace(workspaceRoot, excludeSessionId, canonicalize))
                return true;
        }

        return false;
    }

    internal SqliteTranscriptStore? OpenStore(AgentSessionId familyId)
    {
        if (_storeFactory is null) return null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stores.TryGetValue(familyId.Value.ToString("N"), out var existing)) return existing;

            var store = _storeFactory(familyId);
            try
            {
                store.UseCache(_connections);
            }
            catch
            {
                store.Dispose();
                throw;
            }

            _stores[familyId.Value.ToString("N")] = store;
            return store;
        }
    }

    internal SqliteTranscriptStore RequiredStore(AgentSessionId familyId)
    {
        return OpenStore(familyId) ??
               throw new InvalidOperationException("The transcript store factory is not configured.");
    }

    internal AgentSessionId? ResolveFamily(AgentSessionId sessionId)
    {
        if (_familiesRoot is null) return null;
        if (File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, sessionId))) return sessionId;

        lock (_gate)
        {
            if (_familyOwners.TryGetValue(sessionId, out var owner) &&
                File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, owner)))
                return owner;
            if (_liveSessions.ContainsKey(sessionId)) return null;
        }

        if (Directory.Exists(_familiesRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(_familiesRoot))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var familyId)) continue;
                var family = new AgentSessionId(familyId);
                if (File.Exists(SqliteTranscriptStore.FamilyDatabasePath(_familiesRoot, family)) &&
                    RequiredStore(family).ContainsSession(sessionId))
                {
                    lock (_gate) _familyOwners[sessionId] = family;
                    return family;
                }
            }
        }

        return null;
    }

    internal AgentSessionDescriptor? FindSessionDescriptor(AgentSessionId sessionId)
    {
        if (_storeFactory is null || ResolveFamily(sessionId) is not { } family) return null;
        return RequiredStore(family).FindSession(sessionId);
    }

    internal IReadOnlyList<AgentChildRunReport> ReadChildReports(
        AgentSessionId id,
        AgentRunId? childRunId,
        int maximumCount)
    {
        if (_storeFactory is not null && ResolveFamily(id) is { } family)
        {
            var store = RequiredStore(family);
            return store.IsSessionDeleted(id) ? [] : store.ReadChildReports(id, childRunId, maximumCount);
        }

        var session = TryGetLiveSession(id);
        return session?.GetRecentChildReports()
            .Where(report => childRunId is not { } run || report.RunId == run.Value)
            .Take(maximumCount)
            .ToArray() ?? [];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var store in _stores.Values)
            {
                store.Dispose();
            }

            _disposed = true;
            _stores.Clear();
            _connections.Dispose();
        }
    }
}
