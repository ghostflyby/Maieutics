using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Persistence;
using Microsoft.Data.Sqlite;

namespace Maieutics.Execution;

/// <summary>One file captured by a run checkpoint. The before image lives in the content-addressed
/// object store; the diff and previews are bounded display metadata.</summary>
internal sealed record WorkspaceCheckpointFile
{
    internal required string Uri { get; init; }
    internal required string Path { get; init; }
    internal required string PhysicalPath { get; init; }
    internal required bool Bridged { get; init; }
    internal required string BeforeRevision { get; init; }
    internal required string AfterRevision { get; init; }
    internal string? BeforeSha256 { get; init; }
    internal string? Diff { get; init; }
    internal bool DiffTruncated { get; init; }
    internal required string BeforePreview { get; init; }
    internal required string AfterPreview { get; init; }
    internal bool PreviewTruncated { get; init; }
    internal bool CanRestore { get; init; }
}

/// <summary>A run checkpoint's summary: the affected file set, its persisted size, and whether a
/// whole-checkpoint restore is safe.</summary>
internal sealed record WorkspaceCheckpointSummary(
    Guid Id,
    AgentSessionId SessionId,
    AgentRunId RunId,
    DateTimeOffset CreatedAt,
    bool Complete,
    string? IncompleteReason,
    int FileCount,
    long TotalBytes,
    bool Restored,
    string Revision);

/// <summary>A checkpoint with its per-file diffs for inspection and restore.</summary>
internal sealed record WorkspaceCheckpointReview(
    WorkspaceCheckpointSummary Summary,
    IReadOnlyList<WorkspaceCheckpointFile> Files);

/// <summary>One file mutation captured before the run's first write to that file.</summary>
internal sealed record WorkspaceCheckpointCapture(
    string Uri,
    string Path,
    string PhysicalPath,
    long WorkspaceVersion,
    bool Bridged,
    byte[]? Before,
    byte[]? After,
    bool Reversible,
    WorkspaceMutationSnapshot? Mutation = null);

/// <summary>
///     Persists one checkpoint per mutating run: the earliest before image of every affected
///     workspace file, content-addressed in <see cref="ObjectStore" /> and indexed in a bounded
///     SQLite database. The affected set is a run's workspace mutations, not the whole tree;
///     a checkpoint is restorable only while every file still carries the recorded after
///     revision. Bounds: 128 files and 16 MiB of before images per checkpoint, 512 checkpoints,
///     and an 8 KiB diff per file. An overflow makes the checkpoint permanently incomplete so a
///     partial restore can never masquerade as the whole turn.
/// </summary>
internal sealed class WorkspaceCheckpointStore(
    string? databasePath,
    ObjectStore? objectStore) : IDisposable
{
    internal const int MaximumFiles = 128;
    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal const int MaximumCheckpoints = 512;
    internal const int MaximumDiffBytes = 8 * 1024;
    internal const int MaximumDiffLines = 400;
    private const int CurrentSchemaVersion = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Builder> _active = [];
    private readonly Dictionary<(Guid Session, Guid Run), Guid> _runIndex = [];
    private readonly HashSet<Guid> _pinned = [];
    private SqliteConnection? _connection;
    private bool _disposed;

    public WorkspaceCheckpointStore(
        MaieuticsAgentPersistenceOptions persistence,
        IAgentCheckpointsPath checkpointsPath,
        AgentObjectStoreSlot objectStore)
        : this(persistence.Enabled ? checkpointsPath.AgentCheckpointsPath : null, objectStore.Store)
    {
    }

    internal static string Revision(byte[]? bytes) =>
        bytes is null ? "missing" : Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Records the earliest before image and latest after revision of one affected
    /// file. Capture never throws into the edit path: a storage failure marks the checkpoint
    /// incomplete, so the edit remains successful and restore stays safely unavailable.</summary>
    internal void Capture(AgentSessionId sessionId, AgentRunId runId, WorkspaceCheckpointCapture capture)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var key = (sessionId.Value, runId.Value);
            var created = !_runIndex.TryGetValue(key, out var id);
            if (created ||
                !_active.TryGetValue(id, out var builder))
            {
                id = Guid.NewGuid();
                builder = new Builder(id, sessionId, runId, DateTimeOffset.UtcNow);
                _active[id] = builder;
                _runIndex[key] = id;
                TrimLocked();
            }

            try
            {
                builder.ByUri.TryGetValue(capture.Uri, out var existing);
                byte[]? original = existing?.Before;
                if (existing is { Persisted: true, BeforeSha256: { } sha } && objectStore is not null)
                {
                    using var stream = objectStore.Open(sha);
                    original = new byte[checked((int)existing.BeforeBytes)];
                    stream.ReadExactly(original);
                }
                builder.Capture(capture, original);
                builder.ByUri.TryGetValue(capture.Uri, out var modified);
                PersistBeforeImageLocked(builder, modified);
                PersistLocked(builder, modified, created);
                if (databasePath is null) TrimLocked(builder.Id);
            }
            catch (Exception exception) when (exception is SqliteException or IOException or
                                                  UnauthorizedAccessException or InvalidOperationException or
                                                  ArgumentException or NotSupportedException)
            {
                // A checkpoint is auxiliary to the already-successful edit: keep the captured
                // metadata in memory, make it safely non-restorable, and never fail the tool.
                builder.Durable = false;
                builder.MarkIncomplete("checkpoint_capture_failed");
            }
        }
    }

    internal void CompleteRun(AgentSessionId sessionId, AgentRunId runId)
    {
        if (databasePath is null) return;
        lock (_gate)
        {
            var key = (sessionId.Value, runId.Value);
            if (!_runIndex.TryGetValue(key, out var id) ||
                !_active.TryGetValue(id, out var builder) || !builder.Durable) return;
            _runIndex.Remove(key);
            _active.Remove(id);
        }
    }

    /// <summary>Lists checkpoint summaries for one session, or for one run across fork lineage
    /// when <paramref name="runId" /> is provided.</summary>
    internal IReadOnlyList<WorkspaceCheckpointSummary> ReadSummaries(AgentSessionId sessionId, AgentRunId? runId)
    {
        lock (_gate)
        {
            if (_disposed) return [];
            TrimPersistedLocked();
            if (runId is { } run)
            {
                var matches = _active.Values
                    .Where(item => item.RunId == run)
                    .Select(item => item.ToSummary())
                    .ToList();
                if (databasePath is not null)
                {
                    foreach (var persisted in ReadPersistedSummariesLocked(sessionId: null, run))
                        if (matches.All(item => item.Id != persisted.Id)) matches.Add(persisted);
                }
                return matches.OrderByDescending(item => item.CreatedAt).ToArray();
            }

            if (databasePath is not null)
                return ReadPersistedSummariesLocked(sessionId, runId: null);

            return _active.Values
                .Where(item => item.SessionId == sessionId)
                .OrderByDescending(item => item.CreatedAt)
                .Select(item => item.ToSummary())
                .ToArray();
        }
    }

    /// <summary>Reads one checkpoint with its bounded per-file diffs.</summary>
    internal WorkspaceCheckpointReview? Read(Guid checkpointId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_active.TryGetValue(checkpointId, out var builder)) return builder.ToReview();
            if (databasePath is null) return null;
            TrimPersistedLocked([checkpointId]);
            return ReadPersistedReviewLocked(checkpointId);
        }
    }

    /// <summary>Reads the stored before image of one file, or null when the file did not exist
    /// before the run.</summary>
    internal byte[]? ReadBeforeBytes(Guid checkpointId, WorkspaceCheckpointFile file)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_active.TryGetValue(checkpointId, out var builder) &&
                builder.ByUri.TryGetValue(file.Uri, out var captured) &&
                captured.Before is { } before)
                return before;
            if (file.BeforeSha256 is null || objectStore is null) return null;
            try
            {
                using var stream = objectStore.Open(file.BeforeSha256);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    internal bool MarkRestored(Guid checkpointId)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_active.TryGetValue(checkpointId, out var builder))
            {
                builder.Restored = true;
                PersistStateLocked(builder);
                return true;
            }

            if (databasePath is null) return false;
            using var command = RequiredConnectionLocked().CreateCommand();
            command.CommandText = "UPDATE checkpoints SET restored = 1 WHERE id = $id;";
            command.Parameters.AddWithValue("$id", checkpointId.ToString("N"));
            return command.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>The before-image object addresses live while their checkpoint remains retained.</summary>
    internal IReadOnlyCollection<string> GetReferencedObjectIds()
    {
        lock (_gate)
        {
            if (_disposed) return [];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var builder in _active.Values)
                foreach (var file in builder.Files)
                    if (file.BeforeSha256 is { } sha) ids.Add(sha);
            if (databasePath is null) return ids;
            using var command = RequiredConnectionLocked().CreateCommand();
            command.CommandText = "SELECT DISTINCT before_sha256 FROM checkpoint_files WHERE before_sha256 IS NOT NULL;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
            _active.Clear();
            _runIndex.Clear();
            _pinned.Clear();
        }
    }

    /// <summary>Pins one checkpoint against retention eviction while a restore operation is
    /// using it. Disposing the returned scope removes the pin.</summary>
    internal IDisposable Pin(Guid checkpointId)
    {
        lock (_gate) _pinned.Add(checkpointId);
        return new PinScope(this, checkpointId);
    }

    /// <summary>Gets the number of checkpoints currently persisted, for diagnostics and tests.</summary>
    internal int PersistedCheckpointCount
    {
        get
        {
            lock (_gate)
            {
                if (databasePath is null) return _active.Count;
                using var command = RequiredConnectionLocked().CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM checkpoints;";
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>Enforces the persisted maximum after an insert or load. The oldest rows are
    /// removed first, with their file rows; the in-memory active builders and any explicitly
    /// pinned checkpoint are never candidates.</summary>
    private void TrimPersistedLocked(IReadOnlyCollection<Guid>? pinned = null)
    {
        if (databasePath is null) return;
        try
        {
            var keep = new HashSet<Guid>(_active.Keys);
            keep.UnionWith(_pinned);
            if (pinned is not null) keep.UnionWith(pinned);
            var connection = RequiredConnectionLocked();
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM checkpoints;";
            var excess = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture) - MaximumCheckpoints;
            if (excess <= 0) return;
            var ids = new List<Guid>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id FROM checkpoints ORDER BY created_at ASC, id ASC LIMIT $limit;";
                command.Parameters.AddWithValue("$limit", excess + keep.Count);
                using var reader = command.ExecuteReader();
                while (reader.Read()) ids.Add(Guid.ParseExact(reader.GetString(0), "N"));
            }

            foreach (var id in ids)
            {
                if (excess <= 0) break;
                if (keep.Contains(id)) continue;
                DeletePersistedLocked(id);
                excess--;
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException or
                                              InvalidOperationException or ArgumentException)
        {
            // Retention is best-effort maintenance; a locked or unavailable store must not
            // break the read or the capture that is already committed.
        }
    }

    private void TrimLocked(Guid? preserve = null)
    {
        while (_active.Count > MaximumCheckpoints ||
               databasePath is null && _active.Values.Sum(static item => item.TotalBytes) > 64L * 1024 * 1024)
        {
            var oldest = _active.Values
                .Where(item => !_pinned.Contains(item.Id) && item.Id != preserve)
                .OrderBy(item => item.CreatedAt)
                .FirstOrDefault();
            if (oldest is null) break;
            _active.Remove(oldest.Id);
            _runIndex.Remove((oldest.SessionId.Value, oldest.RunId.Value));
            if (databasePath is null) continue;
            try { DeletePersistedLocked(oldest.Id); }
            catch (Exception exception) when (exception is SqliteException or IOException) { }
        }
    }

    private void PersistBeforeImageLocked(Builder builder, MutableFile? file)
    {
        if (databasePath is null) return;
        if (objectStore is null)
        {
            builder.MarkIncomplete("object_store_unavailable");
            return;
        }

        if (file is { Before: { } before, Persisted: false })
        {
            try
            {
                using var stream = new MemoryStream(before, writable: false);
                objectStore.Ingest(stream);
                file.Persisted = true;
                file.Before = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                builder.MarkIncomplete("object_store_unavailable");
            }
        }
    }

    private void PersistLocked(Builder builder, MutableFile? file, bool created)
    {
        if (databasePath is null) return;
        try
        {
            var connection = RequiredConnectionLocked();
            using var transaction = connection.BeginTransaction();
            using (var checkpoint = connection.CreateCommand())
            {
                checkpoint.Transaction = transaction;
                checkpoint.CommandText = """
                    INSERT INTO checkpoints(id, session_id, run_id, created_at, complete, incomplete_reason,
                                            file_count, total_bytes, restored, revision)
                    VALUES($id, $session, $run, $created, $complete, $reason, $files, $bytes, $restored, $revision)
                    ON CONFLICT(id) DO UPDATE SET complete = excluded.complete,
                        incomplete_reason = excluded.incomplete_reason,
                        file_count = excluded.file_count, total_bytes = excluded.total_bytes,
                        restored = excluded.restored, revision = excluded.revision;
                    """;
                checkpoint.Parameters.AddWithValue("$id", builder.Id.ToString("N"));
                checkpoint.Parameters.AddWithValue("$session", builder.SessionId.Value.ToString("N"));
                checkpoint.Parameters.AddWithValue("$run", builder.RunId.Value.ToString("N"));
                checkpoint.Parameters.AddWithValue("$created", builder.CreatedAt.ToString("O"));
                checkpoint.Parameters.AddWithValue("$complete", builder.Complete ? 1L : 0L);
                checkpoint.Parameters.AddWithValue("$reason",
                    (object?)builder.IncompleteReason ?? DBNull.Value);
                checkpoint.Parameters.AddWithValue("$files", builder.Files.Count);
                checkpoint.Parameters.AddWithValue("$bytes", builder.TotalBytes);
                checkpoint.Parameters.AddWithValue("$restored", builder.Restored ? 1L : 0L);
                checkpoint.Parameters.AddWithValue("$revision", builder.ToSummary().Revision);
                checkpoint.ExecuteNonQuery();
            }

            if (file is not null)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO checkpoint_files(checkpoint_id, ordinal, uri, path, physical_path,
                        workspace_version, bridged, before_sha256, before_size, before_revision,
                        after_revision, diff, diff_truncated, before_preview, after_preview,
                        preview_truncated, can_restore)
                    VALUES($checkpoint, $ordinal, $uri, $path, $physical, $version, $bridged, $sha,
                        $size, $before, $after, $diff, $diffTruncated, $beforePreview, $afterPreview,
                        $previewTruncated, $canRestore)
                    ON CONFLICT(checkpoint_id, uri) DO UPDATE SET
                        after_revision = excluded.after_revision, diff = excluded.diff,
                        diff_truncated = excluded.diff_truncated, after_preview = excluded.after_preview,
                        preview_truncated = excluded.preview_truncated, can_restore = excluded.can_restore;
                    """;
                insert.Parameters.AddWithValue("$checkpoint", builder.Id.ToString("N"));
                insert.Parameters.AddWithValue("$ordinal", file.Ordinal);
                insert.Parameters.AddWithValue("$uri", file.Uri);
                insert.Parameters.AddWithValue("$path", file.Path);
                insert.Parameters.AddWithValue("$physical", file.PhysicalPath);
                insert.Parameters.AddWithValue("$version", file.WorkspaceVersion);
                insert.Parameters.AddWithValue("$bridged", file.Bridged ? 1L : 0L);
                insert.Parameters.AddWithValue("$sha", (object?)file.BeforeSha256 ?? DBNull.Value);
                insert.Parameters.AddWithValue("$size", file.BeforeBytes);
                insert.Parameters.AddWithValue("$before", file.BeforeRevision);
                insert.Parameters.AddWithValue("$after", file.AfterRevision);
                insert.Parameters.AddWithValue("$diff", (object?)file.Diff ?? DBNull.Value);
                insert.Parameters.AddWithValue("$diffTruncated", file.DiffTruncated ? 1L : 0L);
                insert.Parameters.AddWithValue("$beforePreview", file.BeforePreview);
                insert.Parameters.AddWithValue("$afterPreview", file.AfterPreview);
                insert.Parameters.AddWithValue("$previewTruncated", file.PreviewTruncated ? 1L : 0L);
                insert.Parameters.AddWithValue("$canRestore", file.CanRestore ? 1L : 0L);
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidOperationException)
        {
            // Keep the in-memory checkpoint usable and make the persisted one safely incomplete.
            builder.Durable = false;
            builder.MarkIncomplete("checkpoint_store_unavailable");
            return;
        }

        if (created) TrimPersistedLocked([builder.Id]);
    }

    private void PersistStateLocked(Builder builder)
    {
        if (databasePath is null) return;
        try
        {
            using var command = RequiredConnectionLocked().CreateCommand();
            command.CommandText = "UPDATE checkpoints SET restored = $restored WHERE id = $id;";
            command.Parameters.AddWithValue("$id", builder.Id.ToString("N"));
            command.Parameters.AddWithValue("$restored", builder.Restored ? 1L : 0L);
            command.ExecuteNonQuery();
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidOperationException) { }
    }

    private void DeletePersistedLocked(Guid id)
    {
        using var transaction = RequiredConnectionLocked().BeginTransaction();
        using (var files = RequiredConnectionLocked().CreateCommand())
        {
            files.Transaction = transaction;
            files.CommandText = "DELETE FROM checkpoint_files WHERE checkpoint_id = $id;";
            files.Parameters.AddWithValue("$id", id.ToString("N"));
            files.ExecuteNonQuery();
        }
        using (var checkpoint = RequiredConnectionLocked().CreateCommand())
        {
            checkpoint.Transaction = transaction;
            checkpoint.CommandText = "DELETE FROM checkpoints WHERE id = $id;";
            checkpoint.Parameters.AddWithValue("$id", id.ToString("N"));
            checkpoint.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private IReadOnlyList<WorkspaceCheckpointSummary> ReadPersistedSummariesLocked(
        AgentSessionId? sessionId, AgentRunId? runId)
    {
        var connection = RequiredConnectionLocked();
        using var command = connection.CreateCommand();
        command.CommandText = sessionId is null
            ? """
                SELECT id, session_id, run_id, created_at, complete, incomplete_reason, file_count,
                       total_bytes, restored, revision
                FROM checkpoints WHERE run_id = $run ORDER BY created_at DESC;
                """
            : """
                SELECT id, session_id, run_id, created_at, complete, incomplete_reason, file_count,
                       total_bytes, restored, revision
                FROM checkpoints WHERE session_id = $session ORDER BY created_at DESC;
                """;
        command.Parameters.AddWithValue("$session", (object?)sessionId?.Value.ToString("N") ?? DBNull.Value);
        command.Parameters.AddWithValue("$run", (object?)runId?.Value.ToString("N") ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var summaries = new List<WorkspaceCheckpointSummary>();
        while (reader.Read()) summaries.Add(ReadSummary(reader));
        return summaries;
    }

    private WorkspaceCheckpointReview? ReadPersistedReviewLocked(Guid checkpointId)
    {
        var connection = RequiredConnectionLocked();
        WorkspaceCheckpointSummary? summary;
        using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = """
                SELECT id, session_id, run_id, created_at, complete, incomplete_reason, file_count,
                       total_bytes, restored, revision
                FROM checkpoints WHERE id = $id;
                """;
            checkpoint.Parameters.AddWithValue("$id", checkpointId.ToString("N"));
            using var reader = checkpoint.ExecuteReader();
            if (!reader.Read()) return null;
            summary = ReadSummary(reader);
        }

        var files = new List<WorkspaceCheckpointFile>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT uri, path, physical_path, bridged, before_sha256, before_revision,
                       after_revision, diff, diff_truncated, before_preview, after_preview,
                       preview_truncated, can_restore
                FROM checkpoint_files WHERE checkpoint_id = $id ORDER BY ordinal;
                """;
            command.Parameters.AddWithValue("$id", checkpointId.ToString("N"));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                files.Add(new WorkspaceCheckpointFile
                {
                    Uri = reader.GetString(0),
                    Path = reader.GetString(1),
                    PhysicalPath = reader.GetString(2),
                    Bridged = reader.GetInt64(3) != 0,
                    BeforeRevision = reader.GetString(5),
                    AfterRevision = reader.GetString(6),
                    BeforeSha256 = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Diff = reader.IsDBNull(7) ? null : reader.GetString(7),
                    DiffTruncated = reader.GetInt64(8) != 0,
                    BeforePreview = reader.GetString(9),
                    AfterPreview = reader.GetString(10),
                    PreviewTruncated = reader.GetInt64(11) != 0,
                    CanRestore = reader.GetInt64(12) != 0
                });
            }
        }

        return new WorkspaceCheckpointReview(summary, files);
    }

    private static WorkspaceCheckpointSummary ReadSummary(SqliteDataReader reader) => new(
        Guid.ParseExact(reader.GetString(0), "N"),
        new AgentSessionId(Guid.ParseExact(reader.GetString(1), "N")),
        new AgentRunId(Guid.ParseExact(reader.GetString(2), "N")),
        DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
        reader.GetInt64(4) != 0,
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt32(6),
        reader.GetInt64(7),
        reader.GetInt64(8) != 0,
        reader.GetString(9));

    private SqliteConnection RequiredConnectionLocked() =>
        ConnectionLocked() ?? throw new InvalidOperationException(
            "The workspace checkpoint store is available only when persistence is enabled.");

    private SqliteConnection? ConnectionLocked()
    {
        if (databasePath is null) return null;
        if (_connection is not null) return _connection;
        SqliteProviderInit.EnsureInitialized();
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        try
        {
            connection.Open();
            using var pragmas = connection.CreateCommand();
            pragmas.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                """;
            pragmas.ExecuteNonQuery();
            using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                var current = Convert.ToInt32(version.ExecuteScalar());
                if (current > CurrentSchemaVersion)
                    throw new InvalidOperationException(
                        $"The workspace checkpoint store was written by a newer build (schema version {current} > {CurrentSchemaVersion}).");
            }

            using (var schema = connection.CreateCommand())
            {
                schema.CommandText = """
                    CREATE TABLE IF NOT EXISTS checkpoints (
                        id TEXT PRIMARY KEY,
                        session_id TEXT NOT NULL,
                        run_id TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        complete INTEGER NOT NULL,
                        incomplete_reason TEXT,
                        file_count INTEGER NOT NULL,
                        total_bytes INTEGER NOT NULL,
                        restored INTEGER NOT NULL DEFAULT 0,
                        revision TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS checkpoints_by_session ON checkpoints(session_id, created_at);
                    CREATE INDEX IF NOT EXISTS checkpoints_by_run ON checkpoints(run_id);
                    CREATE TABLE IF NOT EXISTS checkpoint_files (
                        checkpoint_id TEXT NOT NULL REFERENCES checkpoints(id) ON DELETE CASCADE,
                        ordinal INTEGER NOT NULL,
                        uri TEXT NOT NULL,
                        path TEXT NOT NULL,
                        physical_path TEXT NOT NULL,
                        workspace_version INTEGER NOT NULL,
                        bridged INTEGER NOT NULL,
                        before_sha256 TEXT,
                        before_size INTEGER NOT NULL,
                        before_revision TEXT NOT NULL,
                        after_revision TEXT NOT NULL,
                        diff TEXT,
                        diff_truncated INTEGER NOT NULL,
                        before_preview TEXT NOT NULL,
                        after_preview TEXT NOT NULL,
                        preview_truncated INTEGER NOT NULL,
                        can_restore INTEGER NOT NULL,
                        PRIMARY KEY (checkpoint_id, uri));
                    PRAGMA user_version=1;
                    """;
                schema.ExecuteNonQuery();
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        _connection = connection;
        return _connection;
    }

    private static bool TryDecodeUtf8(byte[]? bytes, out string text)
    {
        if (bytes is null)
        {
            text = "";
            return true;
        }
        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    private sealed class PinScope(WorkspaceCheckpointStore owner, Guid checkpointId) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._pinned.Remove(checkpointId);
        }
    }

    private sealed class Builder(Guid id, AgentSessionId sessionId, AgentRunId runId, DateTimeOffset createdAt)
    {
        internal Guid Id { get; } = id;
        internal AgentSessionId SessionId { get; } = sessionId;
        internal AgentRunId RunId { get; } = runId;
        internal DateTimeOffset CreatedAt { get; } = createdAt;
        internal List<MutableFile> Files { get; } = [];
        internal Dictionary<string, MutableFile> ByUri { get; } = new(StringComparer.Ordinal);
        internal long TotalBytes { get; private set; }
        internal bool Complete { get; private set; } = true;
        internal string? IncompleteReason { get; private set; }
        internal bool Restored { get; set; }
        internal bool Durable { get; set; } = true;

        internal void MarkIncomplete(string reason)
        {
            if (!Complete) return;
            Complete = false;
            IncompleteReason ??= reason;
        }

        internal void Capture(WorkspaceCheckpointCapture capture, byte[]? original)
        {
            var mutation = capture.Mutation ?? WorkspaceMutationSnapshot.Create(capture.Before, capture.After, null);
            if (ByUri.TryGetValue(capture.Uri, out var existing))
            {
                existing.AfterRevision = mutation.AfterRevision;
                existing.AfterPreview = mutation.AfterPreview;
                existing.AfterTruncated = mutation.AfterTruncated;
                existing.Diff = DiffFor(existing, original, capture.After, out var truncated);
                existing.DiffTruncated = truncated;
                if (!capture.Reversible) MarkIncomplete("before_image_unavailable");
                return;
            }

            if (Files.Count >= MaximumFiles)
            {
                MarkIncomplete("too_many_files");
                return;
            }

            var before = capture.Reversible ? capture.Before : null;
            if (!capture.Reversible) MarkIncomplete("before_image_unavailable");
            if (capture.Before is { Length: > 0 } measured && TotalBytes + measured.Length > MaximumBytes)
            {
                MarkIncomplete("checkpoint_too_large");
                return;
            }

            var sha = before is null ? null : mutation.BeforeRevision;
            var valid = !capture.Bridged || before is null || TryDecodeUtf8(before, out _);
            if (!valid) MarkIncomplete("bridged_before_not_utf8");

            var file = new MutableFile
            {
                Uri = capture.Uri,
                Path = capture.Path,
                PhysicalPath = capture.PhysicalPath,
                WorkspaceVersion = capture.WorkspaceVersion,
                Bridged = capture.Bridged,
                Ordinal = Files.Count,
                Before = before,
                BeforeSha256 = sha,
                BeforeBytes = before?.LongLength ?? 0,
                BeforeRevision = sha ?? "missing",
                AfterRevision = mutation.AfterRevision,
                BeforePreview = before is null ? "" : mutation.BeforePreview,
                BeforeTruncated = before is not null && mutation.BeforeTruncated,
                AfterTruncated = mutation.AfterTruncated,
                AfterPreview = mutation.AfterPreview,
                CanRestore = capture.Reversible && valid
            };
            TotalBytes += file.BeforeBytes;
            Files.Add(file);
            ByUri.Add(file.Uri, file);
            if (capture.Reversible && valid && mutation.InitialDiff is { } diff)
            {
                file.Diff = diff.Unified;
                return;
            }
            file.Diff = DiffFor(file, before, capture.After, out var diffTruncated);
            file.DiffTruncated = diffTruncated;
        }

        private static string? DiffFor(MutableFile file, byte[]? before, byte[]? after, out bool truncated)
        {
            truncated = false;
            if (!TryDecodeUtf8(before, out var beforeText) || !TryDecodeUtf8(after, out var afterText))
                return null;
            var diff = UnifiedDiff.Create(beforeText, afterText, file.Path, MaximumDiffBytes, MaximumDiffLines);
            if (diff is null) return null;
            truncated = diff.Truncated;
            return diff.Unified;
        }

        internal WorkspaceCheckpointSummary ToSummary() => new(
            Id, SessionId, RunId, CreatedAt, Complete, IncompleteReason, Files.Count, TotalBytes, Restored,
            RevisionHash());

        internal WorkspaceCheckpointReview ToReview() => new(
            ToSummary(),
            Files.Select(file => new WorkspaceCheckpointFile
            {
                Uri = file.Uri,
                Path = file.Path,
                PhysicalPath = file.PhysicalPath,
                Bridged = file.Bridged,
                BeforeRevision = file.BeforeRevision,
                AfterRevision = file.AfterRevision,
                BeforeSha256 = file.BeforeSha256,
                Diff = file.Diff,
                DiffTruncated = file.DiffTruncated,
                BeforePreview = file.BeforePreview,
                AfterPreview = file.AfterPreview,
                PreviewTruncated = file.PreviewTruncated,
                CanRestore = file.CanRestore
            }).ToArray());

        private string RevisionHash()
        {
            var text = string.Join('\n', Files.Select(file => $"{file.Uri}:{file.AfterRevision}"));
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
    }

    private sealed class MutableFile
    {
        internal required string Uri { get; init; }
        internal required string Path { get; init; }
        internal required string PhysicalPath { get; init; }
        internal required long WorkspaceVersion { get; init; }
        internal required bool Bridged { get; init; }
        internal required int Ordinal { get; init; }
        internal byte[]? Before { get; set; }
        internal bool Persisted { get; set; }
        internal string? BeforeSha256 { get; init; }
        internal required long BeforeBytes { get; init; }
        internal required string BeforeRevision { get; init; }
        internal required string AfterRevision { get; set; }
        internal string? Diff { get; set; }
        internal bool DiffTruncated { get; set; }
        internal required string BeforePreview { get; init; }
        internal required string AfterPreview { get; set; }
        internal required bool BeforeTruncated { get; init; }
        internal required bool AfterTruncated { get; set; }
        internal bool PreviewTruncated => BeforeTruncated || AfterTruncated;
        internal required bool CanRestore { get; init; }
    }
}
