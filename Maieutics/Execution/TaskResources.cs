using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;

namespace Maieutics.Execution;

/// <summary>One authority of the task:// resource space, owned by the subsystem that mints
/// and supervises the tasks under it (ADR 0028). The entry contract is read, wait, and cancel
/// (ADR 0030 decision 5): a source that cannot support waiting and cancellation must not
/// register an authority.</summary>
internal interface ITaskResourceSource
{
    /// <summary>Gets the authority this source owns: task URIs of the form
    /// <c>task://{authority}/...</c>.</summary>
    string Authority { get; }

    /// <summary>Lists the source's live task resources for the <c>list_resources</c> catalog.</summary>
    ImmutableArray<ResourceCatalogEntry> ListTasks(CancellationToken cancellationToken);

    /// <summary>Lists settled task reports visible to the addressed session.</summary>
    IReadOnlyList<TaskResourceSnapshot> ListHistory(
        AgentSessionId sessionId, int limit, CancellationToken cancellationToken) => [];

    /// <summary>Reads the named live task or a visible settled report.</summary>
    ValueTask<TaskResourceSnapshot?> ReadTaskAsync(Uri uri, CancellationToken cancellationToken);

    /// <summary>Waits until the task reaches a terminal status and returns its terminal
    /// snapshot. Waiting on an already-terminal task returns immediately.</summary>
    /// <exception cref="ResourceException">
    ///     <c>resource_not_found</c> when the URI names no live task;
    ///     <c>task_wait_timeout</c> when the task stays unsettled past the timeout.
    /// </exception>
    ValueTask<TaskResourceSnapshot> WaitTaskAsync(
        Uri uri,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    /// <summary>Requests cooperative cancellation of the task, waits for its termination, and
    /// returns its terminal snapshot. Cancelling an already-terminal task returns its snapshot
    /// unchanged, so the operation is idempotent.</summary>
    /// <exception cref="ResourceException">
    ///     <c>resource_not_found</c> when the URI names no live task;
    ///     <c>task_cancel_failed</c> when the owning subsystem could not settle the task.
    /// </exception>
    ValueTask<TaskResourceSnapshot> CancelTaskAsync(Uri uri, CancellationToken cancellationToken);
}

/// <summary>The readable state of one task resource. Reading is a fresh snapshot (the plane
/// has no push); lifecycle progression and progress events stay with the owning subsystem
/// (ADR 0028 decision 2).</summary>
/// <param name="Uri">The task URI that was read.</param>
/// <param name="Kind">The owning authority (for example "terminal" or "agent").</param>
/// <param name="Status">One of <c>working</c>, <c>complete</c>, <c>fail</c>, <c>cancel</c> —
/// the MCP tasks extension's lifecycle vocabulary.</param>
/// <param name="Terminal">Terminal one-shot detail; null for other kinds.</param>
/// <param name="Agent">Subagent run detail; null for other kinds.</param>
/// <param name="Historical">Whether this snapshot comes from the session's committed history.</param>
internal sealed record TaskResourceSnapshot(
    string Uri,
    string Kind,
    string Status,
    TerminalTaskDetail? Terminal,
    AgentSubagentDetail? Agent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Historical = false);

/// <summary>Terminal one-shot detail carried in a task snapshot.</summary>
/// <param name="AgentSessionId">The owning Agent session, as written into the task URI.</param>
/// <param name="SessionId">The terminal session id, usable with the terminal_* tools.</param>
/// <param name="State">The terminal session's wire state ("running", "completed", ...).</param>
/// <param name="ExitCode">The child's exit code once the one-shot settled.</param>
internal sealed record TerminalTaskDetail(
    string AgentSessionId,
    string SessionId,
    string State,
    int? ExitCode);

/// <summary>Subagent run detail carried in a task snapshot (ADR 0030 decisions 4 and 9).
/// Bounded by design: a truncated report preview and usage counts — never the child
/// transcript.</summary>
/// <param name="AgentSessionId">The owning Agent session, as written into the task URI.</param>
/// <param name="RunId">The child run identifier.</param>
/// <param name="Report">The final assistant text once the child completed, truncated to the
/// preview budget.</param>
/// <param name="ReportTruncated">Whether the preview cut the report short.</param>
/// <param name="Usage">Provider-reported token usage once the child settled.</param>
internal sealed record AgentSubagentDetail(
    string AgentSessionId,
    string RunId,
    string? Report,
    bool ReportTruncated,
    SubagentTaskUsage? Usage,
    IReadOnlyList<AgentObjectDescriptor>? Images = null);

/// <summary>Provider-reported token usage of one settled subagent run.</summary>
internal sealed record SubagentTaskUsage(int? InputTokens, int? OutputTokens, int? TotalTokens);

/// <summary>Serves the reserved task:// scheme (ADR 0028): the agent-visible namespace of
/// running work it spawned, read as fresh snapshot bodies through the ADR 0026 plane, and
/// waited on and cancelled through the uniform control contract (ADR 0030 decision 5). The
/// owning subsystems keep their richer typed tools alongside; the plane's control surface is
/// deliberately narrow.</summary>
internal sealed class TaskResourceProvider : IResourceCatalogProvider
{
    internal const string Scheme = "task";

    /// <summary>The maximum number of task snapshots one session-scoped listing returns.</summary>
    internal const int MaximumListedTasks = 256;

    private const string MimeType = "application/json";

    private readonly IReadOnlyDictionary<string, ITaskResourceSource> _sourcesByAuthority;
    private readonly IReadOnlyList<ResourceClaim> _claims;

    public TaskResourceProvider(IEnumerable<ITaskResourceSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var materialized = sources.ToArray();
        if (materialized.Length == 0)
            throw new ArgumentException("At least one task resource source is required.", nameof(sources));

        _sourcesByAuthority = materialized.ToDictionary(
            static source => source.Authority,
            static source => source,
            StringComparer.OrdinalIgnoreCase);
        _claims = [.. materialized.Select(source => new ResourceClaim(Scheme, source.Authority))];
    }

    public string Id => "task";

    public ResourceProviderClass Class => ResourceProviderClass.BuiltIn;

    public IReadOnlyList<ResourceClaim> Claims => _claims;

    public async ValueTask<ResourceReadResult> ReadAsync(
        string uri,
        ResourceReadRequest request,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSnapshotAsync(uri, cancellationToken).ConfigureAwait(false) ??
                       throw new ResourceException(
                           "resource_not_found",
                           $"The task resource '{uri}' does not exist.");

        var body = JsonSerializer.SerializeToUtf8Bytes(snapshot, TaskResourceJsonContext.Default.TaskResourceSnapshot);
        if (body.Length > request.MaxBytes)
            throw new ResourceException(
                "resource_too_large",
                $"The task snapshot exceeds the {request.MaxBytes} byte read limit.");

        return new ResourceReadResult(new MemoryStream(body, writable: false), MimeType);
    }

    /// <summary>Reads one task snapshot without materializing its resource body.</summary>
    internal async ValueTask<TaskResourceSnapshot?> ReadSnapshotAsync(
        string uri,
        CancellationToken cancellationToken)
    {
        var parsed = ParseUri(uri);
        var source = ResolveSource(parsed);
        return await source.ReadTaskAsync(parsed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the snapshots of one Agent session's live tasks. Catalog entries owned
    /// by other sessions are skipped, as are tasks that leave the plane between enumeration
    /// and reading. The answer is bounded by <see cref="MaximumListedTasks"/>.</summary>
    internal async ValueTask<ImmutableArray<TaskResourceSnapshot>> ListSnapshotsAsync(
        AgentSessionId sessionId,
        CancellationToken cancellationToken)
    {
        var entries = await ListAsync(cancellationToken).ConfigureAwait(false);
        var snapshots = ImmutableArray.CreateBuilder<TaskResourceSnapshot>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshots.Count >= MaximumListedTasks) break;
            if (!ResourceRegistry.TryParseUri(entry.Uri, out var parsed) ||
                !TryGetOwnedSession(parsed, out var ownerSessionId) ||
                ownerSessionId != sessionId)
                continue;

            var snapshot = await ReadSnapshotAsync(entry.Uri, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null) snapshots.Add(snapshot);
        }

        var seen = snapshots.Select(static snapshot => snapshot.Uri).ToHashSet(StringComparer.Ordinal);
        foreach (var source in _sourcesByAuthority.Values)
        {
            var remaining = MaximumListedTasks - snapshots.Count;
            if (remaining <= 0) break;
            foreach (var snapshot in source.ListHistory(sessionId, remaining, cancellationToken).Take(remaining))
                if (seen.Add(snapshot.Uri))
                    snapshots.Add(snapshot);
        }

        return snapshots.ToImmutable();
    }

    /// <summary>Reads one task addressed by its authority and path id inside a session's
    /// namespace. The composed URI embeds <paramref name="sessionId"/>, so the read cannot
    /// reach another session's task.</summary>
    /// <exception cref="ResourceException">
    ///     <c>resource_invalid_uri</c> when the kind or id is not a URI path segment;
    ///     <c>resource_not_found</c> when the composed URI names no live task.
    /// </exception>
    internal async ValueTask<TaskResourceSnapshot> ReadSessionTaskAsync(
        AgentSessionId sessionId,
        string kind,
        string id,
        CancellationToken cancellationToken)
    {
        if (!TryComposeSessionTaskUri(sessionId, kind, id, out var uri))
            throw new ResourceException(
                "resource_invalid_uri",
                "The task kind and id must be non-empty URI path segments.");

        return await ReadSnapshotAsync(uri, cancellationToken).ConfigureAwait(false) ??
               throw new ResourceException(
                   "resource_not_found",
                   $"The task resource '{uri}' does not exist.");
    }

    /// <summary>Reads one live task of the addressed session from its path identifier alone.
    /// Every registered authority is composed with the addressed session, so a task owned by
    /// another session is indistinguishable from a missing one. An identifier carried by two
    /// live tasks of different authorities is rejected instead of guessed.</summary>
    /// <exception cref="ResourceException">
    ///     <c>resource_invalid_uri</c> when the identifier is not a URI path segment;
    ///     <c>resource_not_found</c> when no live task of the addressed session matches;
    ///     <c>task_ambiguous</c> when more than one authority's live task matches.
    /// </exception>
    internal async ValueTask<TaskResourceSnapshot> ReadSessionTaskByIdAsync(
        AgentSessionId sessionId,
        string taskId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveSessionTaskAsync(sessionId, taskId, cancellationToken)
            .ConfigureAwait(false);
        return resolved.Snapshot;
    }

    /// <summary>Cancels one live task of the addressed session by its path identifier. The
    /// task is resolved inside the addressed session first, so cancellation cannot cross the
    /// session boundary; the source's own idempotent terminal-snapshot semantics are
    /// preserved for an already-terminal task.</summary>
    /// <exception cref="ResourceException">
    ///     The same resolution failures as <see cref="ReadSessionTaskByIdAsync" />, plus the
    ///     source's <c>task_cancel_failed</c> when it cannot settle the task.
    /// </exception>
    internal async ValueTask<TaskResourceSnapshot> CancelSessionTaskByIdAsync(
        AgentSessionId sessionId,
        string taskId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveSessionTaskAsync(sessionId, taskId, cancellationToken)
            .ConfigureAwait(false);
        return await CancelTaskAsync(resolved.Uri, sessionId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(TaskResourceSnapshot Snapshot, string Uri)> ResolveSessionTaskAsync(
        AgentSessionId sessionId,
        string taskId,
        CancellationToken cancellationToken)
    {
        if (!IsTaskSegment(taskId))
            throw new ResourceException(
                "resource_invalid_uri",
                "The task identifier must be a non-empty URI path segment.");

        TaskResourceSnapshot? match = null;
        string? matchUri = null;
        foreach (var authority in _sourcesByAuthority.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryComposeSessionTaskUri(sessionId, authority, taskId, out var uri)) continue;
            var snapshot = await ReadSnapshotAsync(uri, cancellationToken).ConfigureAwait(false);
            if (snapshot is null) continue;
            if (match is not null)
                throw new ResourceException(
                    "task_ambiguous",
                    $"'{taskId}' names tasks in more than one authority of the addressed session.");
            match = snapshot;
            matchUri = uri;
        }

        if (match is null || matchUri is null)
            throw new ResourceException(
                "resource_not_found",
                $"No task '{taskId}' exists in the addressed Agent session.");

        return (match, matchUri);
    }

    /// <summary>Whether the value is an absolute URI in the reserved task scheme.</summary>
    internal static bool IsTaskUri(string? uri)
    {
        return !string.IsNullOrWhiteSpace(uri) &&
               ResourceRegistry.TryParseUri(uri, out var parsed) &&
               string.Equals(parsed.Scheme, Scheme, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Waits for one task's terminal snapshot. Waiting keeps read-plane visibility:
    /// any session may wait on any task it can name.</summary>
    public async ValueTask<TaskResourceSnapshot> WaitTaskAsync(
        string uri,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout <= TimeSpan.Zero)
            throw new ResourceException(
                "resource_invalid_uri",
                "The task wait timeout must be positive or infinite.");

        var parsed = ParseUri(uri);
        var source = ResolveSource(parsed);
        try
        {
            return await source.WaitTaskAsync(parsed, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new ResourceException(
                "task_wait_timeout",
                $"The task '{uri}' did not reach a terminal state within {timeout}.",
                exception);
        }
    }

    /// <summary>Cancels one task and returns its terminal snapshot. Cancellation is
    /// session-scoped (ADR 0030 decision 5): both current authorities embed the owning Agent
    /// session as the URI's first path segment, and a caller may only cancel tasks of its own
    /// session. A URI that embeds no session id is therefore uncancellable — denials win.</summary>
    public async ValueTask<TaskResourceSnapshot> CancelTaskAsync(
        string uri,
        AgentSessionId callerSessionId,
        CancellationToken cancellationToken)
    {
        var parsed = ParseUri(uri);
        var source = ResolveSource(parsed);
        if (!TryGetOwnedSession(parsed, out var ownerSessionId) || ownerSessionId != callerSessionId)
            throw new ResourceException(
                "task_forbidden",
                $"The task '{uri}' does not belong to the calling session.");

        return await source.CancelTaskAsync(parsed, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(CancellationToken cancellationToken)
    {
        var entries = ImmutableArray.CreateBuilder<ResourceCatalogEntry>();
        foreach (var source in _sourcesByAuthority.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.AddRange(source.ListTasks(cancellationToken));
        }

        return ValueTask.FromResult(entries.ToImmutable());
    }

    private static Uri ParseUri(string uri)
    {
        if (!ResourceRegistry.TryParseUri(uri, out var parsed))
            throw new ResourceException("resource_invalid_uri", "The value must be an absolute task URI.");
        return parsed;
    }

    private ITaskResourceSource ResolveSource(Uri parsed)
    {
        if (!_sourcesByAuthority.TryGetValue(parsed.Host, out var source))
            throw new ResourceException(
                "resource_not_found",
                $"No task source owns the authority '{parsed.Host}'.");
        return source;
    }

    private static bool TryGetOwnedSession(Uri uri, out AgentSessionId ownerSessionId)
    {
        ownerSessionId = default;
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 1 && AgentSessionId.TryParse(segments[0], out ownerSessionId);
    }

    private static bool TryComposeSessionTaskUri(
        AgentSessionId sessionId,
        string kind,
        string id,
        out string uri)
    {
        uri = string.Empty;
        if (!IsTaskSegment(kind) || !IsTaskSegment(id)) return false;

        var candidate = $"{Scheme}://{kind}/{sessionId.Value:N}/{id}";
        if (!ResourceRegistry.TryParseUri(candidate, out var parsed) ||
            !string.Equals(parsed.Host, kind, StringComparison.OrdinalIgnoreCase))
            return false;

        uri = candidate;
        return true;
    }

    private static bool IsTaskSegment(string value)
    {
        if (value.Length == 0 || value.AsSpan().IndexOfAny("/?#\\") >= 0) return false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character)) return false;
        }

        return true;
    }
}

/// <summary>Exposes the registry's timed-out one-shot sessions as task://terminal resources
/// (ADR 0028 decision 3). A one-shot stays readable until it is closed; the session id used
/// by the terminal_* tools remains the richer control handle, while the plane's uniform wait
/// and cancel resolve through the registry's one-shot lifecycle (ADR 0030 decision 5).</summary>
internal sealed class TerminalTaskResourceSource(TerminalRegistry registry) : ITaskResourceSource
{
    internal const string TerminalAuthority = "terminal";

    public string Authority => TerminalAuthority;

    public ImmutableArray<ResourceCatalogEntry> ListTasks(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return
        [
            .. registry.ListOneShotTasks().Select(handle => new ResourceCatalogEntry(
                "task",
                ComposeUri(handle.OwnerSessionId, handle.SessionId),
                $"terminal one-shot {handle.SessionId[..8]}",
                $"A timed-out one-shot terminal command in state '{handle.State}'.",
                "application/json",
                "task",
                null))
        ];
    }

    public ValueTask<TaskResourceSnapshot?> ReadTaskAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parsed = ParseTaskUri(uri);
        if (parsed is not { } target)
            return ValueTask.FromResult<TaskResourceSnapshot?>(null);

        var handle = registry.TryGetOneShotTask(target.ownerSessionId, target.sessionId);
        if (handle is null)
            return ValueTask.FromResult<TaskResourceSnapshot?>(null);

        return ValueTask.FromResult<TaskResourceSnapshot?>(ToSnapshot(handle));
    }

    public async ValueTask<TaskResourceSnapshot> WaitTaskAsync(
        Uri uri,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var target = RequireTaskUri(uri);
        var handle = await registry
            .WaitOneShotAsync(target.ownerSessionId, target.sessionId, timeout, cancellationToken)
            .ConfigureAwait(false);
        return ToSnapshot(handle);
    }

    public async ValueTask<TaskResourceSnapshot> CancelTaskAsync(Uri uri, CancellationToken cancellationToken)
    {
        var target = RequireTaskUri(uri);
        TerminalTaskHandle handle;
        try
        {
            handle = await registry
                .CancelOneShotAsync(target.ownerSessionId, target.sessionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            throw new ResourceException(
                "resource_not_found",
                $"The task '{uri}' does not exist.",
                exception);
        }
        catch (AgentToolException exception)
        {
            throw new ResourceException(
                "task_cancel_failed",
                $"The task '{uri}' could not be cancelled: {exception.Message}",
                exception);
        }

        return ToSnapshot(handle);
    }

    internal static string ComposeUri(AgentSessionId ownerSessionId, string sessionId)
    {
        return $"{TaskResourceProvider.Scheme}://{TerminalAuthority}/{ownerSessionId.Value.ToString("N")}/{sessionId}";
    }

    internal static string MapStatus(TerminalTaskHandle handle)
    {
        return handle.State switch
        {
            "completed" => handle.ExitCode == 0 ? "complete" : "fail",
            "faulted" => "fail",
            "closing" or "closed" => "cancel",
            _ => "working"
        };
    }

    private static (AgentSessionId ownerSessionId, string sessionId)? ParseTaskUri(Uri uri)
    {
        // task://terminal/{agentSessionId}/{terminalSessionId}
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || !AgentSessionId.TryParse(segments[0], out var ownerSessionId))
            return null;

        return (ownerSessionId, segments[1]);
    }

    private static (AgentSessionId ownerSessionId, string sessionId) RequireTaskUri(Uri uri)
    {
        return ParseTaskUri(uri) ??
               throw new ResourceException(
                   "resource_not_found",
                   $"The task resource '{uri}' does not exist.");
    }

    private static TaskResourceSnapshot ToSnapshot(TerminalTaskHandle handle)
    {
        return new TaskResourceSnapshot(
            ComposeUri(handle.OwnerSessionId, handle.SessionId),
            TerminalAuthority,
            MapStatus(handle),
            new TerminalTaskDetail(
                handle.OwnerSessionId.ToString(),
                handle.SessionId,
                handle.State,
                handle.ExitCode));
    }
}

/// <summary>Exposes live subagent runs as task://agent resources (ADR 0030 decision 4): the
/// model addresses a child run it spawned by session and run identifier, with the plane's
/// uniform wait and cancel resolving onto the child run's own lifetime. Snapshots are bounded
/// — lifecycle status, a truncated report preview, and usage — and never carry the child
/// transcript. After the parent joins its children and commits, their retained reports
/// remain visible within the session lineage.</summary>
internal sealed class AgentTaskResourceSource : ITaskResourceSource
{
    internal const string AgentAuthority = "agent";

    private readonly Func<AgentSessionId, AgentSession?> _resolveSession;
    private readonly Func<IReadOnlyList<AgentSessionId>> _listLiveSessions;
    private readonly Func<AgentSessionId, AgentRunId?, int, IReadOnlyList<AgentChildRunReport>> _readHistory;

    public AgentTaskResourceSource(
        Func<AgentSessionId, AgentSession?> resolveSession,
        Func<IReadOnlyList<AgentSessionId>> listLiveSessions,
        Func<AgentSessionId, AgentRunId?, int, IReadOnlyList<AgentChildRunReport>>? readHistory = null)
    {
        _resolveSession = resolveSession ?? throw new ArgumentNullException(nameof(resolveSession));
        _listLiveSessions = listLiveSessions ?? throw new ArgumentNullException(nameof(listLiveSessions));
        _readHistory = readHistory ?? ((id, child, limit) => _resolveSession(id)?.GetRecentChildReports()
            .Where(report => child is not { } run || report.RunId == run.Value).Take(limit).ToArray() ?? []);
    }

    public AgentTaskResourceSource(RuntimeSessionAccess sessions)
        : this(
            sessionId =>
            {
                if (sessions.Current is not { } manager) return null;
                try
                {
                    return manager.RuntimeSession(sessionId);
                }
                catch (AgentSessionNotFoundException)
                {
                    return null;
                }
            },
            () => sessions.Current?.ListLiveSessionIds() ?? [],
            (sessionId, childRunId, maximumCount) =>
                sessions.Current?.ReadChildReports(sessionId, childRunId, maximumCount) ?? [])
    {
        ArgumentNullException.ThrowIfNull(sessions);
    }

    public string Authority => AgentAuthority;

    public ImmutableArray<ResourceCatalogEntry> ListTasks(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = ImmutableArray.CreateBuilder<ResourceCatalogEntry>();
        foreach (var sessionId in _listLiveSessions())
        {
            var session = _resolveSession(sessionId);
            if (session is null)
                continue;

            foreach (var record in session.SubagentHost.EnumerateChildrenDeep())
                entries.Add(new ResourceCatalogEntry(
                    "task",
                    ComposeUri(sessionId, record.RunId),
                    $"subagent run {record.RunId.Value.ToString("N")[..8]}",
                    record.Completion.IsCompleted
                        ? "A settled subagent run of this process."
                        : "A running subagent run of this process.",
                    "application/json",
                    "task",
                    null));
        }

        return entries.ToImmutable();
    }

    public ValueTask<TaskResourceSnapshot?> ReadTaskAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ParseTaskUri(uri) is not { } target)
            return ValueTask.FromResult<TaskResourceSnapshot?>(null);
        var record = FindRecord(target);
        return ValueTask.FromResult(record is null
            ? FindReport(target)
            : ToSnapshot(target.sessionId, record));
    }

    public async ValueTask<TaskResourceSnapshot> WaitTaskAsync(
        Uri uri,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var target = RequireTaskUri(uri);
        if (FindRecord(target) is not { } record)
            return FindReport(target) ?? throw MissingTask(target);
        await record.Completion.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        return ToSnapshot(target.sessionId, record);
    }

    public async ValueTask<TaskResourceSnapshot> CancelTaskAsync(Uri uri, CancellationToken cancellationToken)
    {
        var target = RequireTaskUri(uri);
        if (FindRecord(target) is not { } record)
            return FindReport(target) ?? throw MissingTask(target);
        if (!record.Completion.IsCompleted)
            await record.Run.CancelAsync(cancellationToken).ConfigureAwait(false);
        await record.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        return ToSnapshot(target.sessionId, record);
    }

    public IReadOnlyList<TaskResourceSnapshot> ListHistory(
        AgentSessionId sessionId, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _readHistory(sessionId, null, limit).Select(report => ToSnapshot(sessionId, report)).ToArray();
    }

    internal static string ComposeUri(AgentSessionId sessionId, AgentRunId runId)
    {
        return $"{TaskResourceProvider.Scheme}://{AgentAuthority}/{sessionId}/{runId.Value.ToString("N")}";
    }

    private AgentSubagentHost.ChildRecord? FindRecord((AgentSessionId sessionId, AgentRunId runId) target)
    {
        var session = _resolveSession(target.sessionId);
        return session?.SubagentHost.FindChildDeep(target.runId);
    }

    private TaskResourceSnapshot? FindReport((AgentSessionId sessionId, AgentRunId runId) target) =>
        _readHistory(target.sessionId, target.runId, 1).FirstOrDefault() is { } report
            ? ToSnapshot(target.sessionId, report)
            : null;

    private static ResourceException MissingTask((AgentSessionId sessionId, AgentRunId runId) target) =>
        new("resource_not_found", $"No subagent run matches '{target.runId}' on session '{target.sessionId}'.");

    internal static (AgentSessionId sessionId, AgentRunId runId)? ParseTaskUri(Uri uri)
    {
        // task://agent/{agentSessionId}/{subagentRunId}
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 ||
            !AgentSessionId.TryParse(segments[0], out var sessionId) ||
            !Guid.TryParseExact(segments[1], "N", out var runIdValue) ||
            runIdValue == Guid.Empty)
            return null;

        return (sessionId, new AgentRunId(runIdValue));
    }

    private static (AgentSessionId sessionId, AgentRunId runId) RequireTaskUri(Uri uri)
    {
        return ParseTaskUri(uri) ??
               throw new ResourceException(
                   "resource_not_found",
                   $"The task resource '{uri}' does not exist.");
    }

    private static TaskResourceSnapshot ToSnapshot(AgentSessionId sessionId, AgentSubagentHost.ChildRecord record)
    {
        // The mapping task never faults, so a completed record has a terminal value.
        return ToSnapshot(sessionId, record.RunId,
            record.Completion.IsCompleted ? record.Completion.Result : null);
    }

    internal static TaskResourceSnapshot ToSnapshot(
        AgentSessionId sessionId, AgentRunId runId, AgentSubagentResult? result)
    {
        var status = result is null
            ? "working"
            : result.Status switch
            {
                AgentSubagentStatus.Completed => "complete",
                AgentSubagentStatus.Failed => "fail",
                _ => "cancel"
            };
        var usage = result?.Usage is null
            ? null
            : new SubagentTaskUsage(
                (int?)result.Usage.InputTokenCount,
                (int?)result.Usage.OutputTokenCount,
                (int?)result.Usage.TotalTokenCount);
        var report = result?.Report;
        var truncated = false;
        if (report is { Length: > AgentChildRunReport.MaximumReportCharacters } overlong)
        {
            report = overlong[..AgentChildRunReport.MaximumReportCharacters];
            truncated = true;
        }

        return new TaskResourceSnapshot(
            ComposeUri(sessionId, runId),
            AgentAuthority,
            status,
            Terminal: null,
            new AgentSubagentDetail(
                sessionId.ToString(),
                runId.Value.ToString("N"),
                report,
                truncated,
                usage,
                result?.Images is { Count: > 0 } images ? images : null));
    }

    private static TaskResourceSnapshot ToSnapshot(AgentSessionId sessionId, AgentChildRunReport report)
    {
        var runId = new AgentRunId(report.RunId);
        var status = report.Status switch
        {
            AgentSubagentStatus.Completed => "complete",
            AgentSubagentStatus.Failed => "fail",
            _ => "cancel"
        };
        return new TaskResourceSnapshot(ComposeUri(sessionId, runId), AgentAuthority, status, Terminal: null,
            new AgentSubagentDetail(sessionId.ToString(), runId.ToString(), report.Report, report.ReportTruncated,
                report.Usage is { } usage
                    ? new SubagentTaskUsage((int?)usage.InputTokens, (int?)usage.OutputTokens, (int?)usage.TotalTokens)
                    : null),
            Historical: true);
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TaskResourceSnapshot))]
[JsonSerializable(typeof(TaskResourceSnapshot[]))]
[JsonSerializable(typeof(AgentSubagentDetail))]
[JsonSerializable(typeof(SubagentTaskUsage))]
internal sealed partial class TaskResourceJsonContext : JsonSerializerContext;
