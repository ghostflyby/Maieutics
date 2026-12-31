using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Maieutics.Persistence;

/// <summary>One stored turn's provider-reported usage and the model identity that produced it.</summary>
internal sealed record StoredTurnUsage(AgentModelIdentity? Model, AgentTurnUsage Usage);

/// <summary>
///     Persists the canonical Agent transcript in one SQLite database: immutable turn rows plus
///     a per-session head, one transaction per committed turn (ADR 0009 metadata store). The
///     store owns a single connection and serializes all access behind one lock; the session
///     commit path is the only writer and reads are rare, so WAL's concurrency is not needed yet.
///     Durability follows the plugin-store precedent (ADR 0022): WAL with
///     <c>synchronous=NORMAL</c>, so an application crash preserves every committed turn while a
///     power loss may drop the most recent commits. Schema changes are versioned through
///     <c>PRAGMA user_version</c>; a database written by a newer build is refused.
/// </summary>
internal sealed class SqliteTranscriptStore : IAgentTranscriptStore, IDetachedReportStore, IDisposable
{
    private const int CurrentSchemaVersion = 16;
    private const string ChildReportSchema = """
        CREATE TABLE IF NOT EXISTS turn_child_reports (
            session_id TEXT NOT NULL,
            turn_seq INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            child_run_id TEXT NOT NULL,
            report TEXT NOT NULL,
            PRIMARY KEY (session_id, turn_seq, ordinal),
            FOREIGN KEY (session_id, turn_seq) REFERENCES turns(session_id, seq) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS detached_child_reports (
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            child_run_id TEXT NOT NULL,
            committed_count INTEGER NOT NULL,
            report TEXT NOT NULL,
            PRIMARY KEY (session_id, child_run_id));
        CREATE INDEX IF NOT EXISTS child_reports_by_run ON turn_child_reports(session_id, child_run_id);
        CREATE TABLE IF NOT EXISTS turn_tool_presentations (
            session_id TEXT NOT NULL,
            turn_seq INTEGER NOT NULL,
            transcript_call_id TEXT NOT NULL,
            snapshot TEXT NOT NULL,
            PRIMARY KEY (session_id, turn_seq, transcript_call_id),
            FOREIGN KEY (session_id, turn_seq) REFERENCES turns(session_id, seq) ON DELETE CASCADE);
        """;

    /// <summary>Bounded display metadata: the preview (first user text) and the title cap at
    /// this many characters.</summary>
    internal const int MaxDisplayTextLength = 200;

    /// <summary>Fork-chain walks stop here so a corrupted (cyclic) parent link fails with a
    /// typed error instead of looping forever. Real chains are a few links deep.</summary>
    private const int MaxForkChainDepth = 64;

    /// <summary>One database file per fork family; the family directory is keyed by the family
    /// root session id so derived scanners and backups can glob <c>families/*/history.db</c>.</summary>
    internal static string FamilyDatabasePath(string familiesRoot, AgentSessionId familyId)
    {
        return Path.Combine(familiesRoot, familyId.Value.ToString("N"), "history.db");
    }

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private TranscriptConnectionCache? _cache;
    private readonly Dictionary<(AgentSessionId Session, AgentRunId Run), int> _boundaries = [];
    internal Action? BoundaryQueryStarted { get; init; }
    private readonly Func<AgentSessionId, string?>? _workspaceRootResolver;
    private readonly ObjectStore _objectStore;
    private bool _disposed;
    private bool _initialized;

    public SqliteTranscriptStore(
        string databasePath,
        Func<string?>? workspaceRootAccessor = null,
        ObjectStore? objectStore = null)
        : this(databasePath, workspaceRootAccessor is null ? null : _ => workspaceRootAccessor(), objectStore)
    {
    }

    internal SqliteTranscriptStore(
        string databasePath,
        Func<AgentSessionId, string?>? workspaceRootResolver,
        ObjectStore? objectStore = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _workspaceRootResolver = workspaceRootResolver;
        var fullPath = Path.GetFullPath(databasePath);
        _objectStore = objectStore ?? new ObjectStore(
            Path.Combine(Path.GetDirectoryName(fullPath) ?? ".", "objects"));
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false
        }.ToString());
    }

    internal void UseCache(TranscriptConnectionCache cache)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cache is not null) throw new InvalidOperationException("The store already has a connection cache.");
            if (_initialized) throw new InvalidOperationException("Cannot change ownership after first use.");
            _cache = cache;
        }
    }

    private void OpenConnection()
    {
        if (!_initialized)
        {
            SqliteProviderInit.EnsureInitialized();
            if (Path.GetDirectoryName(_connection.DataSource) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
        }
        _connection.Open();
        using var pragmas = _connection.CreateCommand();
        pragmas.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA foreign_keys=ON;
            """;
        pragmas.ExecuteNonQuery();
    }

    private TranscriptConnectionCache.Reservation? Reserve()
    {
        TranscriptConnectionCache? cache;
        lock (_gate) cache = _cache;
        if (cache is null) return null;
        var pending = cache.ReserveAsync();
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }

    private TranscriptConnectionCache.Lease Enter()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var lease = _cache?.Enter(_connection) ?? default;
        try
        {
            // Reopening an evicted handle must not settle an in-flight title transaction.
            if (_connection.State != System.Data.ConnectionState.Open) OpenConnection();
            if (!_initialized)
            {
                Migrate();
                _cache?.MarkOpened(_connection.DataSource);
                _initialized = true;
            }
            return lease;
        }
        catch
        {
            try { _connection.Close(); }
            finally { lease.Dispose(); }
            throw;
        }
    }

    private void RememberBoundary(AgentSessionId session, AgentRunId run, int keep)
    {
        if (_boundaries.Count >= 2048) _boundaries.Clear();
        _boundaries.TryAdd((session, run), keep);
    }

    public void AppendTurn(AgentSessionId sessionId, AgentTranscriptTurn turn, IReadOnlyList<string> objectReferences)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(objectReferences);
        var encoded = AgentTranscriptEncoding.Encode(turn.Messages);
        using var reservation = Reserve();
        AppendEncodedTurn(sessionId, turn, objectReferences, encoded);
    }

    public async ValueTask AppendEncodedTurnAsync(AgentSessionId sessionId, AgentTranscriptTurn turn,
        IReadOnlyList<string> objectReferences, ReadOnlyMemory<byte> canonical)
    {
        TranscriptConnectionCache? cache;
        lock (_gate) cache = _cache;
        using var reservation = cache is null ? (TranscriptConnectionCache.Reservation?)null
            : await cache.ReserveAsync().ConfigureAwait(false);
        AppendEncodedTurn(sessionId, turn, objectReferences, canonical);
    }

    private void AppendEncodedTurn(AgentSessionId sessionId, AgentTranscriptTurn turn,
        IReadOnlyList<string> objectReferences, ReadOnlyMemory<byte> canonical)
    {
        var messages = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(canonical, out var segment) &&
                    segment.Array is { } array && array.Length == canonical.Length ? array : canonical.ToArray();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var authoredInput = turn.AuthoredInput is { } input
            ? JsonSerializer.SerializeToUtf8Bytes(input, AuthoredInputJsonContext.Default.AgentAuthoredInput)
            : null;
        var familyId = sessionId.Value.ToString("N");
        var presentations = new List<(string CallId, string Snapshot, string? ObjectSha)>();
        foreach (var item in turn.ToolPresentations)
        {
            var raw = item.Presentation.GetRawText();
            if (Encoding.UTF8.GetByteCount(raw) > 131_072) continue;
            if (Encoding.UTF8.GetByteCount(raw) <= 16_384)
            {
                presentations.Add((item.TranscriptCallId, raw, null));
            }
            else
            {
                var ingested = _objectStore.Ingest(new MemoryStream(Encoding.UTF8.GetBytes(raw), writable: false));
                presentations.Add((item.TranscriptCallId, $"object://{ingested.Sha256}", ingested.Sha256));
            }
        }
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var session = _connection.CreateCommand();
            session.Transaction = transaction;
            // Rows that already exist (fork heads, sessions named before their first commit)
            // keep every stored column and only gain the still-missing preview from their
            // first committing turn; rows with a preview keep it (write-once).
            session.CommandText = """
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, preview, workspace_root)
                VALUES($id, $now, $now, 0, $preview, $workspace)
                ON CONFLICT(id) DO UPDATE SET
                    preview = COALESCE(sessions.preview, excluded.preview),
                    workspace_root = COALESCE(NULLIF(sessions.workspace_root, ''), excluded.workspace_root);
                """;
            session.Parameters.AddWithValue("$id", familyId);
            session.Parameters.AddWithValue("$now", now);
            session.Parameters.AddWithValue("$preview", (object?)ComputePreview(turn) ?? DBNull.Value);
            session.Parameters.AddWithValue("$workspace", (object?)_workspaceRootResolver?.Invoke(sessionId) ?? DBNull.Value);
            session.ExecuteNonQuery();

            using var append = _connection.CreateCommand();
            append.Transaction = transaction;
            append.CommandText = """
                INSERT INTO turns(session_id, seq, run_id, truncated, profile_id, model_provider,
                                  model_name, messages, byte_count, created_at, authored_input, summary, usage,
                                  summary_retained_turns, summary_coverage)
                VALUES(
                    $id,
                    (SELECT COALESCE(MAX(seq), -1) + 1 FROM turns WHERE session_id = $id),
                    $runId,
                    $truncated,
                    $profileId,
                    $modelProvider,
                    $modelName,
                    $messages,
                    $byteCount,
                    $now,
                    $authoredInput,
                    $summary,
                    $usage,
                    $summaryRetainedTurns,
                    $summaryCoverage) RETURNING seq;
                UPDATE sessions
                SET last_activity_at = $now, turn_count = turn_count + 1
                WHERE id = $id;
                """;
            append.Parameters.AddWithValue("$id", familyId);
            append.Parameters.AddWithValue("$runId", turn.RunId.Value.ToString("N"));
            append.Parameters.AddWithValue("$truncated", turn.Truncated ? 1L : 0L);
            append.Parameters.AddWithValue("$profileId", turn.ModelIdentity?.ProfileId.Value as object ?? DBNull.Value);
            append.Parameters.AddWithValue("$modelProvider", (object?)turn.ModelIdentity?.Provider ?? DBNull.Value);
            append.Parameters.AddWithValue("$modelName", (object?)turn.ModelIdentity?.Model ?? DBNull.Value);
            append.Parameters.AddWithValue("$messages", messages);
            append.Parameters.AddWithValue("$byteCount", messages.LongLength);
            append.Parameters.AddWithValue("$now", now);
            append.Parameters.AddWithValue("$authoredInput", (object?)authoredInput ?? DBNull.Value);
            append.Parameters.AddWithValue("$summary", turn.IsSummary ? 1L : 0L);
            append.Parameters.AddWithValue("$usage", (object?)EncodeUsage(turn.Usage) ?? DBNull.Value);
            append.Parameters.AddWithValue("$summaryRetainedTurns", turn.SummaryRetainedTurns);
            append.Parameters.AddWithValue("$summaryCoverage", turn.SummaryCoverage is { } coverage
                ? JsonSerializer.Serialize(coverage, SummaryCoverageJsonContext.Default.AgentSummaryCoverage)
                : DBNull.Value);
            if (append.ExecuteScalar() is not long turnSeq)
                throw new InvalidOperationException("The transcript insert did not return a sequence number.");

            if (objectReferences.Count > 0 || !turn.ChildReports.IsDefaultOrEmpty || presentations.Count > 0)
            {
                var referencedObjects = objectReferences
                    .Concat(presentations.Select(static item => item.ObjectSha).OfType<string>())
                    .Distinct(StringComparer.Ordinal);
                using var reference = _connection.CreateCommand();
                reference.Transaction = transaction;
                reference.CommandText = """
                    INSERT OR IGNORE INTO blob_refs(session_id, seq, sha256)
                    VALUES($id, $seq, $sha256);
                    """;
                reference.Parameters.AddWithValue("$id", familyId);
                reference.Parameters.AddWithValue("$seq", turnSeq);
                reference.Parameters.Add("$sha256", SqliteType.Text);
                foreach (var sha256 in referencedObjects)
                {
                    reference.Parameters["$sha256"].Value = sha256;
                    reference.ExecuteNonQuery();
                }

                using var save = _connection.CreateCommand();
                save.Transaction = transaction;
                save.CommandText = """
                    INSERT INTO turn_child_reports(session_id, turn_seq, ordinal, child_run_id, report)
                    VALUES($id, $seq, $ordinal, $run, $report);
                    """;
                save.Parameters.AddWithValue("$id", familyId);
                save.Parameters.AddWithValue("$seq", turnSeq);
                save.Parameters.Add("$ordinal", SqliteType.Integer);
                save.Parameters.Add("$run", SqliteType.Text);
                save.Parameters.Add("$report", SqliteType.Text);
                for (var index = 0; index < turn.ChildReports.Length; index++)
                {
                    var report = turn.ChildReports[index];
                    save.Parameters["$ordinal"].Value = index;
                    save.Parameters["$run"].Value = report.RunId.ToString("N");
                    save.Parameters["$report"].Value = JsonSerializer.Serialize(report, ChildRunHistoryJsonContext.Default.AgentChildRunReport);
                    save.ExecuteNonQuery();
                }

                using var insert = _connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO turn_tool_presentations(session_id, turn_seq, transcript_call_id, snapshot)
                    VALUES($id, $seq, $callId, $snapshot);
                    """;
                insert.Parameters.AddWithValue("$id", familyId);
                insert.Parameters.AddWithValue("$seq", turnSeq);
                insert.Parameters.Add("$callId", SqliteType.Text);
                insert.Parameters.Add("$snapshot", SqliteType.Text);
                foreach (var presentation in presentations)
                {
                    insert.Parameters["$callId"].Value = presentation.CallId;
                    insert.Parameters["$snapshot"].Value = presentation.Snapshot;
                    insert.ExecuteNonQuery();
                }
            }

            transaction.Commit();
        }
    }

    /// <summary>Sets or clears one session's title. An absent row is created (zero turns) so an
    /// explicitly named session is listed before its first committed turn; preview stays absent
    /// until a turn commits and the workspace follows the same creation accessor as
    /// <see cref="AppendTurn" />.</summary>
    public void SetTitle(AgentSessionId sessionId, string? title)
    {
        var id = sessionId.Value.ToString("N");
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, title, preview, workspace_root, title_manual, title_source, title_initial, title_revision, title_control)
                VALUES($id, $now, $now, 0, $title, NULL, $workspace, $manual,
                    CASE WHEN $manual = 1 THEN 'manual' ELSE 'preview' END,
                    CASE WHEN $manual = 1 THEN 'settled' ELSE 'eligible' END, 1, 1)
                ON CONFLICT(id) DO UPDATE SET title = $title, title_manual = $manual,
                    title_revision = title_revision + 1, title_control = title_control + 1,
                    title_initial = CASE WHEN $manual = 0 THEN 'eligible' ELSE 'settled' END,
                    title_source = CASE WHEN $manual = 0 THEN 'preview' ELSE 'manual' END;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
            command.Parameters.AddWithValue("$manual", title is null ? 0 : 1);
            command.Parameters.AddWithValue("$workspace", (object?)_workspaceRootResolver?.Invoke(sessionId) ?? DBNull.Value);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>Reads the title's ownership and revision for optimistic metadata updates.</summary>
    internal SessionTitleState GetTitleState(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = "SELECT title, title_manual, title_revision, title_mode, title_control, title_initial, title_source FROM sessions WHERE id = $id;";
            query.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            using var reader = query.ExecuteReader();
            return reader.Read()
                ? new SessionTitleState(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1) != 0, reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6))
                : new SessionTitleState(null, false, 0);
        }
    }

    /// <summary>Atomically replaces title metadata using its visible revision as a CAS token.</summary>
    internal bool TrySetTitleState(AgentSessionId sessionId, SessionTitleState expected, SessionTitleState next)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            if (expected.Revision == 0)
            {
                using var ensure = _connection.CreateCommand();
                ensure.Transaction = transaction;
                // A missing row has the same revision-zero state as GetTitleState.
                // This is initialization, not a user rename; never advance control ownership.
                ensure.CommandText = """
                    INSERT INTO sessions(id, created_at, last_activity_at, turn_count, workspace_root)
                    VALUES($id, $now, $now, 0, $workspace) ON CONFLICT(id) DO NOTHING;
                    """;
                ensure.Parameters.AddWithValue("$id", sessionId.ToString());
                ensure.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                ensure.Parameters.AddWithValue("$workspace", (object?)_workspaceRootResolver?.Invoke(sessionId) ?? DBNull.Value);
                ensure.ExecuteNonQuery();
            }
            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE sessions SET title = $title, title_manual = $manual, title_revision = $next,
                    title_mode = $mode, title_control = $control, title_initial = $initial, title_source = $source
                WHERE id = $id AND title_revision = $revision;
                """;
            update.Parameters.AddWithValue("$id", sessionId.ToString());
            update.Parameters.AddWithValue("$title", (object?)next.Title ?? DBNull.Value);
            update.Parameters.AddWithValue("$manual", next.Manual ? 1 : 0);
            update.Parameters.AddWithValue("$next", next.Revision);
            update.Parameters.AddWithValue("$mode", (object?)next.Mode ?? DBNull.Value);
            update.Parameters.AddWithValue("$control", next.ControlRevision);
            update.Parameters.AddWithValue("$initial", next.Initial);
            update.Parameters.AddWithValue("$source", next.Source);
            update.Parameters.AddWithValue("$revision", expected.Revision);
            var changed = update.ExecuteNonQuery() == 1;
            transaction.Commit();
            return changed;
        }
    }

    /// <summary>Creates a fork head: a zero-turn session row whose history is
    /// <c>parent_session_id</c>'s turns with <c>seq &lt; fork_point_seq</c>, followed by its own.
    /// Constant cost per ADR 0009 — turns are never copied; the row lives in the family
    /// database this store owns (the root ancestor's).</summary>
    public void CreateForkSession(
        AgentSessionId forkId,
        AgentSessionId parentSessionId,
        int forkPointSeq,
        string? title, bool manualTitle = false, string? titleMode = null)
    {
        if (forkPointSeq < 0)
            throw new ArgumentOutOfRangeException(nameof(forkPointSeq), forkPointSeq,
                "The fork point cannot be negative.");

        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            // parent_session_id carries no foreign key (an ALTER TABLE cannot add
            // one), so the parent's presence is enforced explicitly at creation
            // time; a parent that vanishes later still fails the chain walk.
            if (ReadSessionRow(parentSessionId.Value.ToString("N")) is null)
            {
                throw new InvalidOperationException(
                    $"The fork parent '{parentSessionId.Value.ToString("N")}' has no row in this family database.");
            }

            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO sessions(
                    id, created_at, last_activity_at, turn_count, title, preview, workspace_root,
                    parent_session_id, fork_point_seq, title_manual, title_mode, title_source, title_initial,
                    workspace_id, workspace_label)
                SELECT $id, $now, $now, 0, $title, NULL, COALESCE(workspace_root, $workspace), $parent, $forkPoint, $manual, $mode,
                    CASE WHEN $manual = 1 THEN 'manual' ELSE 'derived' END,
                    CASE WHEN $manual = 1 THEN 'settled' ELSE 'eligible' END,
                    workspace_id, workspace_label
                FROM sessions WHERE id = $parent;
                """;
            command.Parameters.AddWithValue("$id", forkId.Value.ToString("N"));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
            command.Parameters.AddWithValue("$manual", manualTitle && title is not null ? 1 : 0);
            command.Parameters.AddWithValue("$workspace", (object?)_workspaceRootResolver?.Invoke(forkId) ?? DBNull.Value);
            command.Parameters.AddWithValue("$parent", parentSessionId.Value.ToString("N"));
            command.Parameters.AddWithValue("$forkPoint", forkPointSeq);
            command.Parameters.AddWithValue("$mode", (object?)titleMode ?? DBNull.Value);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>Associates an unassociated session row with an editor workspace, creating a
    /// zero-turn row when the live session has not persisted yet. An existing association is
    /// never replaced.</summary>
    internal bool AssignWorkspace(
        AgentSessionId sessionId,
        string workspaceId,
        string workspaceLabel,
        string? workspaceRoot = null)
    {
        var id = sessionId.Value.ToString("N");
        var effectiveRoot = workspaceRoot ?? _workspaceRootResolver?.Invoke(sessionId);
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var ensure = _connection.CreateCommand();
            ensure.Transaction = transaction;
            ensure.CommandText = """
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, workspace_root)
                VALUES($id, $now, $now, 0, $workspace)
                ON CONFLICT(id) DO NOTHING;
                """;
            ensure.Parameters.AddWithValue("$id", id);
            ensure.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            ensure.Parameters.AddWithValue("$workspace", (object?)effectiveRoot ?? DBNull.Value);
            ensure.ExecuteNonQuery();

            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE sessions
                SET workspace_id = $workspaceId,
                    workspace_label = $workspaceLabel,
                    workspace_root = COALESCE($workspaceRoot, workspace_root)
                WHERE id = $id AND deleted_at IS NULL
                    AND (workspace_id IS NULL OR workspace_id = '');
                """;
            update.Parameters.AddWithValue("$id", id);
            update.Parameters.AddWithValue("$workspaceId", workspaceId);
            update.Parameters.AddWithValue("$workspaceLabel", workspaceLabel);
            update.Parameters.AddWithValue("$workspaceRoot", (object?)workspaceRoot ?? DBNull.Value);
            var changed = update.ExecuteNonQuery() == 1;
            transaction.Commit();
            return changed;
        }
    }

    /// <summary>Persists the workspace root path for a session row, creating a zero-turn row when
    /// the session has not committed turns yet, without overwriting an existing binding.</summary>
    internal void EnsureWorkspaceRoot(AgentSessionId sessionId, string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var id = sessionId.Value.ToString("N");
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, workspace_root)
                VALUES($id, $now, $now, 0, $workspaceRoot)
                ON CONFLICT(id) DO UPDATE SET
                    workspace_root = COALESCE(NULLIF(sessions.workspace_root, ''), excluded.workspace_root);
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$workspaceRoot", workspaceRoot);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>Updates <c>workspace_root</c> on an existing session row. When
    /// <paramref name="expectedWorkspaceRoot" /> is supplied, performs a conditional compare-and-set;
    /// when <paramref name="overwrite" /> is true, replaces any existing root; otherwise only fills
    /// rows whose <c>workspace_root</c> is currently unset.</summary>
    internal bool TryUpdateWorkspaceRoot(
        AgentSessionId sessionId,
        string workspaceRoot,
        string? expectedWorkspaceRoot = null,
        bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var id = sessionId.Value.ToString("N");
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            if (!string.IsNullOrWhiteSpace(expectedWorkspaceRoot))
            {
                command.CommandText = """
                    UPDATE sessions
                    SET workspace_root = $workspaceRoot
                    WHERE id = $id AND deleted_at IS NULL AND workspace_root = $expectedRoot;
                    """;
                command.Parameters.AddWithValue("$expectedRoot", expectedWorkspaceRoot);
            }
            else if (overwrite)
            {
                command.CommandText = """
                    UPDATE sessions
                    SET workspace_root = $workspaceRoot
                    WHERE id = $id AND deleted_at IS NULL;
                    """;
            }
            else
            {
                command.CommandText = """
                    UPDATE sessions
                    SET workspace_root = $workspaceRoot
                    WHERE id = $id AND deleted_at IS NULL
                        AND (workspace_root IS NULL OR workspace_root = '');
                    """;
            }

            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$workspaceRoot", workspaceRoot);
            var changed = command.ExecuteNonQuery() == 1;
            transaction.Commit();
            return changed;
        }
    }

    /// <summary>Loads the committed transcript of one session, walking the fork parent chain:
    /// each ancestor contributes turns with <c>seq &lt; fork_point_seq</c> of the child that
    /// forked from it, then the session's own turns. A stored session with zero turns
    /// (renamed ahead of its first commit, or a fresh fork head) yields an empty transcript
    /// rather than "absent" — resuming it stays meaningful because the chain supplies the
    /// prefix.</summary>
    public AgentTranscript? LoadTranscript(AgentSessionId sessionId)
    {
        var id = sessionId.Value.ToString("N");
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(id) is not { } segments) return null;
            var builder = ImmutableArray.CreateBuilder<AgentTranscriptTurn>();
            foreach (var segment in segments)
                AppendTurns(segment.Id, 0, segment.Count, builder);
            for (var index = Math.Max(0, builder.Count - 2048); index < builder.Count; index++)
                RememberBoundary(sessionId, builder[index].RunId, index + 1);
            return new AgentTranscript(sessionId, builder.Count, builder.ToImmutable());
        }
    }

    public AgentTranscript? LoadResumableTranscript(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(sessionId.ToString()) is not { } segments) return null;
            var builder = ImmutableArray.CreateBuilder<AgentTranscriptTurn>();
            var version = segments.Sum(static segment => segment.Count);
            var start = 0;
            var first = 0L;
            for (var i = segments.Count - 1; i >= 0; i--)
            {
                using var query = _connection.CreateCommand();
                query.CommandText = """
                    SELECT seq, summary_coverage FROM turns
                    WHERE session_id = $id AND seq < $end AND summary = 1 ORDER BY seq DESC LIMIT 1;
                    """;
                query.Parameters.AddWithValue("$id", segments[i].Id);
                query.Parameters.AddWithValue("$end", segments[i].Count);
                using var reader = query.ExecuteReader();
                if (!reader.Read()) continue;
                // Legacy summaries rely on relative positions in the original prefix.
                if (ReadSummaryCoverage(reader, 1) is not { } coverage) break;
                start = i;
                first = reader.GetInt64(0);
                reader.Close();
                var retained = coverage.RetainedRunIds.ToHashSet();
                for (var j = 0; j <= i && retained.Count > 0; j++)
                {
                    var (id, count) = segments[j];
                    using var lookup = _connection.CreateCommand();
                    lookup.CommandText = "SELECT seq, run_id FROM turns WHERE session_id = $id AND seq < $end ORDER BY seq;";
                    lookup.Parameters.AddWithValue("$id", id);
                    lookup.Parameters.AddWithValue("$end", j == i ? first : count);
                    var matches = new List<long>();
                    using (var rows = lookup.ExecuteReader())
                        while (rows.Read())
                            if (retained.Remove(Guid.ParseExact(rows.GetString(1), "N"))) matches.Add(rows.GetInt64(0));
                    foreach (var seq in matches) AppendTurns(id, seq, seq + 1, builder);
                }
                break;
            }
            for (var i = start; i < segments.Count; i++)
                AppendTurns(segments[i].Id, i == start ? first : 0, segments[i].Count, builder);
            return new AgentTranscript(sessionId, version, builder.ToImmutable());
        }
    }

    public void SaveDetachedReport(AgentSessionId sessionId, AgentChildRunReport report)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO sessions(id, created_at, last_activity_at, turn_count, workspace_root)
                VALUES($id, $now, $now, 0, $workspace) ON CONFLICT(id) DO NOTHING;
                INSERT INTO detached_child_reports(session_id, child_run_id, committed_count, report)
                SELECT id, $run, turn_count, $report FROM sessions WHERE id = $id AND deleted_at IS NULL
                ON CONFLICT(session_id, child_run_id) DO NOTHING;
                DELETE FROM detached_child_reports WHERE rowid IN (
                    SELECT rowid FROM detached_child_reports WHERE session_id = $id
                    ORDER BY rowid DESC LIMIT -1 OFFSET $limit);
                """;
            command.Parameters.AddWithValue("$id", sessionId.ToString());
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$workspace", (object?)_workspaceRootResolver?.Invoke(sessionId) ?? DBNull.Value);
            command.Parameters.AddWithValue("$run", report.RunId.ToString("N"));
            command.Parameters.AddWithValue("$report",
                JsonSerializer.Serialize(report, ChildRunHistoryJsonContext.Default.AgentChildRunReport));
            command.Parameters.AddWithValue("$limit", AgentChildRunReport.MaximumSessionReports);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    internal IReadOnlyList<AgentChildRunReport> ReadChildReports(
        AgentSessionId sessionId, AgentRunId? childRunId, int maximumCount)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(sessionId.ToString()) is not { } segments) return [];
            var results = new List<AgentChildRunReport>();
            foreach (var segment in segments.AsEnumerable().Reverse())
            {
                if (results.Count >= maximumCount) break;
                using var command = _connection.CreateCommand();
                var childFilter = childRunId.HasValue ? "AND child_run_id = $run" : "";
                command.CommandText = $"""
                    SELECT report FROM (
                        SELECT report, turn_seq * 2 + 1 AS position, ordinal
                        FROM turn_child_reports
                        WHERE session_id = $id AND turn_seq < $end {childFilter}
                        UNION ALL
                        SELECT report, committed_count * 2 AS position, rowid AS ordinal
                        FROM detached_child_reports
                        WHERE session_id = $id AND session_id = $owner {childFilter}
                    ) ORDER BY position DESC, ordinal DESC LIMIT $limit;
                    """;
                command.Parameters.AddWithValue("$owner", sessionId.ToString());
                command.Parameters.AddWithValue("$id", segment.Id);
                command.Parameters.AddWithValue("$end", segment.Count);
                command.Parameters.AddWithValue("$limit", maximumCount - results.Count);
                if (childRunId is { } run) command.Parameters.AddWithValue("$run", run.ToString());
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    if (JsonSerializer.Deserialize(reader.GetString(0),
                            ChildRunHistoryJsonContext.Default.AgentChildRunReport) is { } report)
                        results.Add(report);
            }

            return results;
        }
    }

    internal (long Count, ImmutableArray<AgentTranscriptTurn> Turns)? ReadHistory(
        AgentSessionId sessionId, long offset, int count, long? capturedCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(sessionId.ToString()) is not { } segments) return null;
            var total = segments.Sum(static segment => segment.Count);
            var upper = Math.Min(total, capturedCount ?? total);
            var remaining = Math.Max(0L, upper - offset);
            var end = offset + Math.Min(remaining, count);
            var builder = ImmutableArray.CreateBuilder<AgentTranscriptTurn>();
            var segmentStart = 0L;
            foreach (var segment in segments)
            {
                var segmentEnd = segmentStart + segment.Count;
                var from = Math.Max(offset, segmentStart);
                var to = Math.Min(end, segmentEnd);
                if (from < to) AppendTurns(segment.Id, from - segmentStart, to - segmentStart, builder);
                segmentStart = segmentEnd;
            }
            for (var index = 0; index < builder.Count && offset + index < int.MaxValue; index++)
                RememberBoundary(sessionId, builder[index].RunId, (int)offset + index + 1);
            return (total, builder.ToImmutable());
        }
    }

    internal (int KeepCount, AgentAuthoredInput? Input)? FindCommittedTurn(AgentSessionId sessionId, AgentRunId runId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(sessionId.ToString()) is not { } segments) return null;
            var offset = 0L;
            foreach (var segment in segments)
            {
                if (segment.Count == 0) continue;
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    SELECT seq, authored_input FROM turns
                    WHERE session_id = $id AND run_id = $run AND seq < $end;
                    """;
                command.Parameters.AddWithValue("$id", segment.Id);
                command.Parameters.AddWithValue("$run", runId.ToString());
                command.Parameters.AddWithValue("$end", segment.Count);
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    var keep = checked((int)(offset + reader.GetInt64(0) + 1));
                    RememberBoundary(sessionId, runId, keep);
                    return (keep, ReadAuthoredInput(reader, 1));
                }
                offset += segment.Count;
            }
            return null;
        }
    }

    internal Dictionary<AgentRunId, int> FindCommittedTurnBoundaries(
        AgentSessionId sessionId, IReadOnlyCollection<AgentRunId> runIds)
    {
        Dictionary<AgentRunId, int> boundaries = [];
        if (runIds.Count == 0) return boundaries;
        using var reservation = Reserve();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var remaining = new HashSet<AgentRunId>();
            foreach (var run in runIds)
            {
                if (_boundaries.TryGetValue((sessionId, run), out var keep)) boundaries[run] = keep;
                else remaining.Add(run);
            }
            if (remaining.Count == 0) return boundaries;
            using var lease = Enter();
            if (ReadLineage(sessionId.ToString()) is not { } segments) return boundaries;
            var offset = 0L;
            foreach (var segment in segments)
            {
                if (segment.Count == 0) continue;
                foreach (var batch in remaining.Chunk(256).ToArray())
                {
                    using var command = _connection.CreateCommand();
                    command.Parameters.AddWithValue("$id", segment.Id);
                    command.Parameters.AddWithValue("$end", segment.Count);
                    BoundaryQueryStarted?.Invoke();
                    var names = new string[batch.Length];
                    for (var index = 0; index < batch.Length; index++)
                    {
                        var name = $"$run{index}";
                        names[index] = name;
                        command.Parameters.AddWithValue(name, batch[index].ToString());
                    }
                    command.CommandText = $"""
                        SELECT run_id, seq FROM turns
                        WHERE session_id = $id AND seq < $end AND run_id IN ({string.Join(", ", names)})
                        ORDER BY seq;
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var runId = new AgentRunId(Guid.ParseExact(reader.GetString(0), "N"));
                        if (!remaining.Remove(runId)) continue;
                        var keep = checked((int)(offset + reader.GetInt64(1) + 1));
                        RememberBoundary(sessionId, runId, keep);
                        boundaries.Add(runId, keep);
                    }
                }
                if (remaining.Count == 0) break;
                offset += segment.Count;
            }
            return boundaries;
        }
    }

    private List<(string Id, long Count)>? ReadLineage(string id)
    {
        var chain = new List<(string Id, long? ForkPoint, long OwnCount)>();
        var cursor = id;
        while (true)
        {
            var row = ReadSessionRow(cursor);
            if (row is null)
            {
                if (chain.Count == 0) return null;
                throw new InvalidOperationException($"The fork parent '{cursor}' has no session row.");
            }
            chain.Add((cursor, row.Value.ForkPoint, row.Value.OwnCount));
            if (row.Value.Parent is not { } parent) break;
            if (chain.Count >= MaxForkChainDepth)
                throw new InvalidOperationException($"The fork chain of '{id}' exceeds {MaxForkChainDepth} links.");
            cursor = parent;
        }

        // Each boundary counts visible history, including the parent's inherited prefix.
        long? visible = null;
        var segments = new List<(string Id, long Count)>(chain.Count);
        foreach (var (owner, forkPoint, ownCount) in chain)
        {
            var prefix = forkPoint ?? 0;
            var kept = Math.Min(ownCount, Math.Max(0, (visible ?? (prefix + ownCount)) - prefix));
            segments.Add((owner, kept));
            visible = Math.Min(prefix, visible ?? prefix);
        }
        segments.Reverse();
        return segments;
    }

    internal AgentSessionId[] ReadFamilyMembers()
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = "SELECT id FROM sessions WHERE parent_session_id IS NOT NULL AND deleted_at IS NULL;";
            using var reader = query.ExecuteReader();
            List<AgentSessionId> members = [];
            while (reader.Read()) members.Add(new AgentSessionId(Guid.ParseExact(reader.GetString(0), "N")));
            return [.. members];
        }
    }

    /// <summary>Checks stored membership without decoding any transcript messages.</summary>
    internal bool ContainsSession(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            return ReadSessionRow(sessionId.Value.ToString("N")) is not null;
        }
    }

    /// <summary>Reads one session row's lineage link, or <see langword="null" /> when the row
    /// is absent.</summary>
    private (string? Parent, long? ForkPoint, long OwnCount)? ReadSessionRow(string id)
    {
        using var query = _connection.CreateCommand();
        query.CommandText = "SELECT parent_session_id, fork_point_seq, turn_count FROM sessions WHERE id = $id;";
        query.Parameters.AddWithValue("$id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;

        return (
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>Appends one session's stored turns, optionally bounded to
    /// <c>seq &lt; limit</c>, in commit order.</summary>
    private void AppendTurns(string id, long start, long end, ImmutableArray<AgentTranscriptTurn>.Builder builder)
    {
        using var turns = _connection.CreateCommand();
        turns.CommandText = """
            SELECT seq, run_id, truncated, profile_id, model_provider, model_name, messages, authored_input,
                   summary, usage, summary_retained_turns, summary_coverage
            FROM turns
            WHERE session_id = $id AND seq >= $start AND seq < $end
            ORDER BY seq;
            """;
        turns.Parameters.AddWithValue("$id", id);
        turns.Parameters.AddWithValue("$start", start);
        turns.Parameters.AddWithValue("$end", end);
        List<(long Seq, AgentTranscriptTurn Turn)> loaded = [];
        using (var reader = turns.ExecuteReader())
        {
            while (reader.Read())
            {
                var seq = reader.GetInt64(0);
                var runId = new AgentRunId(Guid.ParseExact(reader.GetString(1), "N"));
                var truncated = reader.GetInt64(2) != 0;
                var messages = AgentTranscriptEncoding.Decode((byte[])reader.GetValue(6));
                AgentModelIdentity? identity = reader.IsDBNull(3)
                    ? null
                    : new AgentModelIdentity(
                        new AgentModelProfileId(reader.GetString(3)),
                        reader.GetString(4),
                        reader.GetString(5));
                var authoredInput = ReadAuthoredInput(reader, 7);
                var summary = reader.GetInt64(8) != 0;
                var usage = DecodeUsage(reader.GetValue(9));
                loaded.Add((seq, new AgentTranscriptTurn(runId, messages, identity, truncated, summary, usage)
                {
                    AuthoredInput = authoredInput,
                    SummaryRetainedTurns = reader.GetInt32(10),
                    SummaryCoverage = ReadSummaryCoverage(reader, 11)
                }));
            }
        }
        var presentationsByTurn = ReadToolPresentationsBatch(id, start, end);
        foreach (var (seq, turn) in loaded)
        {
            builder.Add(presentationsByTurn.TryGetValue(seq, out var presentations)
                ? turn with { ToolPresentations = presentations }
                : turn);
        }
    }

    private Dictionary<long, ImmutableArray<AgentToolPresentation>> ReadToolPresentationsBatch(
        string sessionId, long start, long end)
    {
        var results = new Dictionary<long, List<AgentToolPresentation>>();
        using var query = _connection.CreateCommand();
        query.CommandText = """
            SELECT turn_seq, transcript_call_id, snapshot FROM turn_tool_presentations
            WHERE session_id = $id AND turn_seq >= $start AND turn_seq < $end
            ORDER BY turn_seq, transcript_call_id;
            """;
        query.Parameters.AddWithValue("$id", sessionId);
        query.Parameters.AddWithValue("$start", start);
        query.Parameters.AddWithValue("$end", end);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var turnSeq = reader.GetInt64(0);
            var callId = reader.GetString(1);
            var snapshot = reader.GetString(2);
            try
            {
                string raw;
                if (snapshot.StartsWith("object://", StringComparison.Ordinal))
                {
                    var sha = snapshot["object://".Length..];
                    using var stream = _objectStore.Open(sha);
                    var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131_073);
                    try
                    {
                        var total = stream.ReadAtLeast(buffer.AsSpan(0, 131_073), 131_073, false);
                        if (total > 131_072) continue;
                        raw = Encoding.UTF8.GetString(buffer, 0, total);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                else raw = snapshot;
                using var document = JsonDocument.Parse(raw);
                if (!results.TryGetValue(turnSeq, out var list))
                {
                    list = [];
                    results[turnSeq] = list;
                }
                list.Add(new AgentToolPresentation(callId, document.RootElement.Clone()));
            }
            catch (Exception exception) when (
                exception is JsonException or FileNotFoundException or IOException or InvalidOperationException)
            {
                // Presentation metadata is optional; a missing blob or malformed row never
                // hides the committed transcript turn.
            }
        }
        return results.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToImmutableArray());
    }

    private static AgentSummaryCoverage? ReadSummaryCoverage(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;

        try
        {
            var coverage = JsonSerializer.Deserialize(
                reader.GetString(ordinal), SummaryCoverageJsonContext.Default.AgentSummaryCoverage);
            return coverage is { ReplacedRunIds.IsDefaultOrEmpty: false, RetainedRunIds.IsDefault: false } ? coverage : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? EncodeUsage(AgentTurnUsage? usage) =>
        usage is null ? null : JsonSerializer.Serialize(usage, TurnUsageJsonContext.Default.AgentTurnUsage);

    private static AgentTurnUsage? DecodeUsage(object? stored)
    {
        if (stored is not string json) return null;
        try
        {
            return JsonSerializer.Deserialize(json, TurnUsageJsonContext.Default.AgentTurnUsage);
        }
        catch (JsonException)
        {
            // Usage is optional metadata; a malformed row must not hide the committed turn.
            return null;
        }
    }

    /// <summary>Reads the persisted usage of every turn visible in one session's fork lineage,
    /// with the model identity that produced each turn. Turns without reported usage are
    /// absent from the result.</summary>
    internal IReadOnlyList<StoredTurnUsage> ReadSessionTurnUsages(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            if (ReadLineage(sessionId.Value.ToString("N")) is not { } segments) return [];
            var rows = new List<StoredTurnUsage>();
            foreach (var segment in segments)
            {
                if (segment.Count == 0) continue;
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    SELECT usage, profile_id, model_provider, model_name FROM turns
                    WHERE session_id = $id AND seq < $end
                    ORDER BY seq;
                    """;
                command.Parameters.AddWithValue("$id", segment.Id);
                command.Parameters.AddWithValue("$end", segment.Count);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (DecodeUsage(reader.GetValue(0)) is not { } usage) continue;
                    var model = reader.IsDBNull(1)
                        ? null
                        : new AgentModelIdentity(
                            new AgentModelProfileId(reader.GetString(1)),
                            reader.GetString(2),
                            reader.GetString(3));
                    rows.Add(new StoredTurnUsage(model, usage));
                }
            }

            return rows;
        }
    }

    private static AgentAuthoredInput? ReadAuthoredInput(SqliteDataReader reader, int ordinal)
    {
        if (reader.GetValue(ordinal) is not byte[] bytes) return null;
        try
        {
            var input = JsonSerializer.Deserialize(bytes, AuthoredInputJsonContext.Default.AgentAuthoredInput);
            if (input is null || input.Context.IsDefault) return null;
            return input;
        }
        catch (JsonException)
        {
            // Authored metadata is optional. The canonical messages still carry the committed turn.
            return null;
        }
    }

    public AgentSessionDescriptor? FindSession(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = """
                SELECT id, created_at, last_activity_at, turn_count, title, preview, workspace_root,
                       parent_session_id, fork_point_seq, archived, pinned, workspace_id, workspace_label
                FROM sessions
                WHERE id = $id AND deleted_at IS NULL;
                """;
            query.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            using var reader = query.ExecuteReader();
            return reader.Read() ? ReadSessionDescriptor(reader) : null;
        }
    }

    internal bool HasSessionReferencingWorkspace(
        string workspaceRoot,
        AgentSessionId? excludeSessionId = null,
        Func<string, string?>? canonicalize = null)
    {
        var excluded = excludeSessionId?.Value.ToString("N");
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = """
                SELECT id, workspace_root
                FROM sessions
                WHERE deleted_at IS NULL AND workspace_root IS NOT NULL AND workspace_root != '';
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (excluded is not null && string.Equals(id, excluded, StringComparison.Ordinal))
                    continue;
                var storedRoot = reader.GetString(1);
                if (Execution.WorkspacePaths.Equals(storedRoot, workspaceRoot))
                    return true;
                if (canonicalize?.Invoke(storedRoot) is { Length: > 0 } canonical &&
                    Execution.WorkspacePaths.Equals(canonical, workspaceRoot))
                    return true;
            }

            return false;
        }
    }

    public IReadOnlyList<AgentSessionDescriptor> ListSessions()
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = """
                SELECT id, created_at, last_activity_at, turn_count, title, preview, workspace_root,
                       parent_session_id, fork_point_seq, archived, pinned, workspace_id, workspace_label
                FROM sessions
                WHERE deleted_at IS NULL
                ORDER BY pinned DESC, last_activity_at DESC;
                """;
            using var reader = query.ExecuteReader();
            var sessions = new List<AgentSessionDescriptor>();
            while (reader.Read())
            {
                sessions.Add(ReadSessionDescriptor(reader));
            }

            return sessions;
        }
    }

    private static AgentSessionDescriptor ReadSessionDescriptor(SqliteDataReader reader) =>
        new(
            new AgentSessionId(Guid.ParseExact(reader.GetString(0), "N")),
            DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7)
                ? null
                : new AgentSessionId(Guid.ParseExact(reader.GetString(7), "N")),
            reader.IsDBNull(8) ? null : reader.GetInt32(8),
            reader.GetInt64(9) != 0,
            reader.GetInt64(10) != 0,
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));

    /// <inheritdoc />
    public bool SetSessionRetention(AgentSessionId sessionId, bool? archived = null, bool? pinned = null)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions
                SET archived = COALESCE($archived, archived), pinned = COALESCE($pinned, pinned)
                WHERE id = $id AND deleted_at IS NULL;
                """;
            command.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            command.Parameters.AddWithValue("$archived",
                archived is { } a ? (a ? 1L : 0L) : DBNull.Value);
            command.Parameters.AddWithValue("$pinned",
                pinned is { } p ? (p ? 1L : 0L) : DBNull.Value);
            return command.ExecuteNonQuery() == 1;
        }
    }

    /// <inheritdoc />
    public bool DeleteSession(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions SET deleted_at = $now
                WHERE id = $id AND deleted_at IS NULL;
                """;
            command.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            return command.ExecuteNonQuery() == 1;
        }
    }

    /// <inheritdoc />
    public bool HasChildSessions(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT 1 FROM sessions
                WHERE parent_session_id = $id AND deleted_at IS NULL
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            return command.ExecuteScalar() is not null;
        }
    }

    /// <inheritdoc />
    public bool IsSessionDeleted(AgentSessionId sessionId)
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT deleted_at IS NOT NULL FROM sessions WHERE id = $id;";
            command.Parameters.AddWithValue("$id", sessionId.Value.ToString("N"));
            return command.ExecuteScalar() is 1L;
        }
    }

    /// <summary>Collects the distinct object addresses this family's turns reference; the union
    /// across family databases is the live set for object garbage collection.</summary>
    internal IReadOnlyCollection<string> GetReferencedObjectIds()
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = "SELECT DISTINCT sha256 FROM blob_refs;";
            using var reader = query.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));

            return ids;
        }
    }

    /// <summary>Collects this family's (session, object address) pairs in commit order; the
    /// derived inspection view is rebuilt from these pairs.</summary>
    internal IReadOnlyList<(AgentSessionId Session, string Sha256)> GetSessionObjectReferences()
    {
        using var reservation = Reserve();
        lock (_gate)
        {
            using var lease = Enter();
            using var query = _connection.CreateCommand();
            query.CommandText = "SELECT session_id, sha256 FROM blob_refs ORDER BY session_id, seq;";
            using var reader = query.ExecuteReader();
            var references = new List<(AgentSessionId, string)>();
            while (reader.Read())
            {
                references.Add((
                    new AgentSessionId(Guid.ParseExact(reader.GetString(0), "N")),
                    reader.GetString(1)));
            }

            return references;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true)) return;
        lock (_gate)
        {
            _cache?.Remove(_connection);
            _connection.Dispose();
        }
    }

    private void Migrate()
    {
        lock (_gate)
        {
            using var version = _connection.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            var current = Convert.ToInt32(version.ExecuteScalar());

            if (current > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"The Agent transcript store was written by a newer build (schema version {current} > {CurrentSchemaVersion}).");
            }

            if (current == CurrentSchemaVersion)
            {
                if (_cache?.HasOpened(_connection.DataSource) == true) return;
                using var recover = _connection.CreateCommand();
                recover.CommandText = "SELECT EXISTS(SELECT 1 FROM sessions WHERE title_initial = 'pending');";
                if (recover.ExecuteScalar() is not 1L) return;
                recover.CommandText = """
                    UPDATE sessions SET title_initial = 'settled', title_revision = title_revision + 1,
                        title_control = title_control + 1 WHERE title_initial = 'pending';
                    """;
                recover.ExecuteNonQuery();
                return;
            }

            using var transaction = _connection.BeginTransaction();
            using var migrate = _connection.CreateCommand();
            migrate.Transaction = transaction;
            // The table script is idempotent (IF NOT EXISTS), so a fresh database and any
            // older version converge here. The ALTER steps are not idempotent, so each is
            // gated on the version that introduced its columns and runs at most once per
            // database, inside this one transaction.
            var script = """
                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY,
                    created_at TEXT NOT NULL,
                    last_activity_at TEXT NOT NULL,
                    turn_count INTEGER NOT NULL);

                CREATE TABLE IF NOT EXISTS turns (
                    session_id TEXT NOT NULL REFERENCES sessions(id),
                    seq INTEGER NOT NULL,
                    run_id TEXT NOT NULL,
                    truncated INTEGER NOT NULL,
                    profile_id TEXT,
                    model_provider TEXT,
                    model_name TEXT,
                    messages BLOB NOT NULL,
                    byte_count INTEGER NOT NULL,
                    created_at TEXT NOT NULL,
                    PRIMARY KEY (session_id, seq));

                CREATE TABLE IF NOT EXISTS blob_refs (
                    session_id TEXT NOT NULL REFERENCES sessions(id),
                    seq INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    PRIMARY KEY (session_id, seq, sha256));
                """;
            if (current < 3)
            {
                script += """
                    ALTER TABLE sessions ADD COLUMN title TEXT;
                    ALTER TABLE sessions ADD COLUMN preview TEXT;
                    ALTER TABLE sessions ADD COLUMN workspace_root TEXT;
                    """;
            }

            if (current < 4)
            {
                script += """
                    ALTER TABLE sessions ADD COLUMN parent_session_id TEXT;
                    ALTER TABLE sessions ADD COLUMN fork_point_seq INTEGER;
                    """;
            }

            if (current < 5)
            {
                script += """
                    ALTER TABLE sessions ADD COLUMN title_manual INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE sessions ADD COLUMN title_revision INTEGER NOT NULL DEFAULT 0;
                    UPDATE sessions SET title_manual = 1 WHERE title IS NOT NULL;
                    """;
            }

            if (current < 6) script += """
                ALTER TABLE sessions ADD COLUMN title_mode TEXT;
                ALTER TABLE sessions ADD COLUMN title_control INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE sessions ADD COLUMN title_initial TEXT NOT NULL DEFAULT 'eligible';
                ALTER TABLE sessions ADD COLUMN title_source TEXT NOT NULL DEFAULT 'preview';
                UPDATE sessions SET title_initial = 'settled',
                    title_source = CASE WHEN title_manual = 1 THEN 'manual' ELSE 'initial' END
                    WHERE title IS NOT NULL;
                """;

            if (current < 7)
            {
                script += """
                    ALTER TABLE turns ADD COLUMN authored_input BLOB;
                    CREATE INDEX turns_by_run ON turns(session_id, run_id);
                    """;
            }

            if (current < 8)
            {
                script += """
                    ALTER TABLE turns ADD COLUMN summary INTEGER NOT NULL DEFAULT 0;
                    """;
            }

            if (current < 9)
            {
                script += """
                    ALTER TABLE turns ADD COLUMN usage TEXT;
                    """;
            }

            if (current < 10)
            {
                script += """
                    ALTER TABLE sessions ADD COLUMN archived INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE sessions ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE sessions ADD COLUMN deleted_at TEXT;
                    """;
            }

            if (current < 11)
            {
                script += """
                    ALTER TABLE turns ADD COLUMN summary_retained_turns INTEGER NOT NULL DEFAULT 0;
                    """;
            }

            if (current < 12)
            {
                script += """
                    ALTER TABLE turns ADD COLUMN summary_coverage TEXT;
                    """;
            }

            var sessionColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var columns = _connection.CreateCommand())
            {
                columns.Transaction = transaction;
                columns.CommandText = "PRAGMA table_info(sessions);";
                using var reader = columns.ExecuteReader();
                while (reader.Read()) sessionColumns.Add(reader.GetString(1));
            }
            if (!sessionColumns.Contains("workspace_id"))
                script += "ALTER TABLE sessions ADD COLUMN workspace_id TEXT;\n";
            if (!sessionColumns.Contains("workspace_label"))
                script += "ALTER TABLE sessions ADD COLUMN workspace_label TEXT;\n";
            script += "CREATE INDEX IF NOT EXISTS sessions_by_workspace ON sessions(workspace_id);\n";

            script += """
                CREATE INDEX IF NOT EXISTS sessions_by_parent ON sessions(parent_session_id);
                CREATE INDEX IF NOT EXISTS sessions_by_activity ON sessions(deleted_at, pinned DESC, last_activity_at DESC);
                """;
            script += ChildReportSchema;
            script += $"PRAGMA user_version={CurrentSchemaVersion};";
            migrate.CommandText = script;
            migrate.ExecuteNonQuery();
            using var recoverPending = _connection.CreateCommand();
            recoverPending.Transaction = transaction;
            recoverPending.CommandText = """
                UPDATE sessions SET title_initial = 'settled', title_revision = title_revision + 1,
                    title_control = title_control + 1 WHERE title_initial = 'pending';
                """;
            recoverPending.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>Derives the session preview from the turn that creates the row: the first user
    /// message's text, newlines collapsed for one-line display and truncated. Write-once —
    /// later turns never change it.</summary>
    private static string? ComputePreview(AgentTranscriptTurn turn)
    {
        if (turn.IsSummary) return null;
        var text = turn.Messages.FirstOrDefault(message => message.Role == ChatRole.User)?.Text;
        if (string.IsNullOrWhiteSpace(text)) return null;

        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var preview = string.Join(' ', lines).Trim();
        if (preview.Length == 0) return null;
        return preview.Length <= MaxDisplayTextLength
            ? preview
            : preview[..(MaxDisplayTextLength - 1)] + "…";
    }
}
