using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Maieutics.Frontend;

/// <summary>
/// Executable-owned passive text projection. The socket snapshot and its subscription share
/// one lock; HTTP pages never move a client's stream watermark. Discarding this cache starts
/// a new epoch, rebuilt from the authoritative transcript.
/// </summary>
internal sealed class FrontendConversationView(
    string sessionId,
    Func<string, string, bool>? isComponentApproved = null,
    Func<long>? approvalEpoch = null)
{
    private long? _approvedEpoch;
    private const int MaximumEntries = 100_000;
    private const int MaximumTextCharacters = 64_000;
    private const int MaximumRetainedCharacters = 4_000_000;
    private const int MaximumChildRunSummaryCharacters = 240;
    private readonly Lock _gate = new();
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private readonly List<Row> _rows = [];
    private readonly Dictionary<string, Row> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChildRunSummary> _childRuns = new(StringComparer.Ordinal);
    private readonly List<Channel<FrontendViewFrame>> _subscribers = [];
    private long _revision;
    private int _retainedCharacters;
    private int _reservations;
    private readonly List<Row> _activeRows = [];
    private string? _activeRunId;
    private bool _overflowed;

    internal bool CanEvict
    {
        get { lock (_gate) return _reservations == 0 && _activeRunId is null && _subscribers.Count == 0; }
    }

    internal int RetainedCharacters
    {
        get { lock (_gate) return _retainedCharacters; }
    }

    /// <summary>Diagnostic count of child runs whose rows are still open; zero after the
    /// owning run settles, so a nonzero count means a leaked summary entry.</summary>
    internal int PendingChildRunCount
    {
        get
        {
            lock (_gate)
            {
                return _childRuns.Count;
            }
        }
    }

    internal void Reserve() { lock (_gate) _reservations++; }
    internal void Release() { lock (_gate) _reservations--; }

    internal void Seed(FrontendTranscript transcript, IReadOnlyDictionary<string, FrontendBranchTarget>? targets = null)
    {
        Dictionary<(int Turn, string CallId), bool>? approvals = null;
        if (isComponentApproved is not null)
        {
            approvals = [];
            for (var turnIndex = 0; turnIndex < transcript.Turns.Count; turnIndex++)
                foreach (var item in transcript.Turns[turnIndex].ToolPresentations)
                    if (FrontendToolPresentation.Read(item.Presentation) is { Component: { } component } preview &&
                        !approvals.ContainsKey((turnIndex, item.TranscriptCallId)))
                        approvals[(turnIndex, item.TranscriptCallId)] =
                            isComponentApproved(preview.PluginId ?? string.Empty, component.Presenter);
        }
        lock (_gate)
        {
            for (var turnIndex = 0; turnIndex < transcript.Turns.Count; turnIndex++)
            {
                var turn = transcript.Turns[turnIndex];
                var presentations = new Dictionary<string, FrontendViewToolPresentation>(StringComparer.Ordinal);
                foreach (var item in turn.ToolPresentations)
                    if (FrontendToolPresentation.Read(item.Presentation) is { } presentation)
                        presentations[item.TranscriptCallId] = presentation;
                for (var index = 0; index < turn.Messages.Count; index++)
                {
                    var message = turn.Messages[index];
                    var authored = index == 0 ? turn.AuthoredInput : null;
                    var text = authored?.Text ?? FrontendTranscriptMapper.MessageText(message);
                    // A message carrying only tool activity has no transcript message row: its
                    // tool rows below are the addressable projection, so rendering it here
                    // would duplicate the activity under a second identity.
                    var toolOnly = text.Length == 0 &&
                        message.Parts.Any(part => part.Kind is "tool_call" or "tool_result");
                    var statusKey = (string?)null;
                    if (toolOnly)
                    {
                        var rendered = Render(message);
                        text = rendered.Text;
                        statusKey = rendered.StatusKey;
                    }
                    if (!toolOnly && (text.Length > 0 || message.Parts.All(part => part.Kind is not ("tool_call" or "tool_result"))))
                    {
                        var kind = message.Role switch
                        {
                            "user" => "input",
                            "runtime" => "display",
                            "continuation" => "continuation",
                            _ => "message"
                        };
                        FrontendViewPresentation? presentation = null;
                        if (message.Role == "continuation")
                        {
                            var attempt = Math.Max(1, message.ContinuationAttempt ?? 1);
                            var maximum = Math.Max(attempt, message.ContinuationMax ?? attempt);
                            var feedback = text;
                            var reason = message.ContinuationReason;
                            if (message.ContinuationAttempt is not null || message.ContinuationMax is not null ||
                                reason is not null)
                                text = FormatContinuationText(attempt, maximum, feedback, reason);
                            presentation = ContinuationPresentation(attempt, maximum, feedback, reason);
                        }
                        else if (message.Role == "assistant")
                        {
                            presentation = new FrontendViewPresentation(1, turn.Truncated ? "markdown" : "assistant");
                        }
                        else if (message.Role is not ("user" or "runtime"))
                        {
                            presentation = new FrontendViewPresentation(1, "markdown");
                        }

                        PutLocked($"{turn.RunId}:stored:{index}", turn.RunId,
                            kind, text, "sealed", [], presentation,
                            index == 0 ? targets?.GetValueOrDefault(turn.RunId) : null,
                            index == turn.Messages.Count - 1 ? turn.Usage : null,
                            statusKey: statusKey);
                    }
                    foreach (var part in message.Parts)
                    {
                        var id = $"{turn.RunId}:tool:{part.CallId}";
                        if (part.Kind == "tool_call")
                            PutToolLocked(id, turn.RunId, new FrontendViewTool(part.CallId ?? "", part.Name ?? "tool", "ok", part.Value), []);
                        else if (part.Kind == "tool_result")
                        {
                            var current = ReadTool(id);
                            var approval = part.CallId is not null && approvals is not null &&
                                approvals.TryGetValue((turnIndex, part.CallId), out var decision)
                                ? decision
                                : (bool?)null;
                            PutToolLocked(id, turn.RunId, current with
                            {
                                Status = ToolStatus(part.Value),
                                Result = part.Value,
                                Note = part.Note,
                                Presentation = part.CallId is not null &&
                                    presentations.TryGetValue(part.CallId, out var presentation)
                                        ? presentation
                                        : current.Presentation
                            }, [], approval);
                        }
                    }
                }
            }
            _publishedRevision = _revision;
        }
    }

    /// <summary>Rewrites every row's branch target through <paramref name="update" /> and
    /// publishes the replacements, so a fork created while a view is open becomes the inline
    /// switcher's next sibling without discarding the projection.</summary>
    internal void RefreshBranchNavigation(Func<FrontendBranchTarget, FrontendBranchTarget> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_gate)
        {
            var operations = new List<FrontendViewOperation>();
            foreach (var row in _rows)
            {
                if (row.Entry.Branch is not { } branch) continue;
                var next = update(branch);
                if (ReferenceEquals(next, branch) || next == branch) continue;
                row.Entry = row.Entry with { Branch = next };
                operations.Add(FrontendViewOperation.Upsert(row.Entry));
            }

            if (operations.Count > 0) PublishLocked(operations);
        }
    }

    internal void Start(string runId, string text)
    {
        lock (_gate)
        {
            _activeRunId = runId;
            var operations = new List<FrontendViewOperation>();
            PutLocked($"{runId}:input", runId, "input", text, "sealed", operations);
            PublishLocked(operations);
        }
    }

    internal void Publish(FrontendEventFrame frame) => Publish(frame, null);

    internal void Publish(FrontendEventFrame frame, FrontendBranchTarget? target)
    {
        var frameApproval = ApproveComponent(frame.Presentation);
        lock (_gate)
        {
            // A frame whose runId differs from the active run belongs to a child run spawned
            // by it (ADR 0030): its activity is summarized into one bounded child-run row
            // instead of becoming parent message or tool rows.
            if (_activeRunId is { } parentRunId &&
                frame.RunId is { } childRunId && childRunId != parentRunId)
            {
                PublishChildRunLocked(childRunId, frame);
                return;
            }

            var run = frame.RunId ?? _activeRunId;
            if (run is null) return;
            var operations = new List<FrontendViewOperation>();
            var messageId = $"{run}:message:{frame.MessageId}";
            var toolId = $"{run}:tool:{frame.CallId}";
            switch (frame.Type)
            {
                case "text.delta":
                case "reasoning.delta":
                    if (frame.MessageId is null || string.IsNullOrEmpty(frame.Text)) break;
                    if (frame.Type == "reasoning.delta") messageId += ":summary";
                    var kind = frame.Type == "reasoning.delta" ? "reasoning-summary" : "message";
                    var delta = frame.Text;
                    var previous = _byId.GetValueOrDefault(messageId);
                    if (previous?.Truncated == true) break;
                    if (previous is not null && previous.Entry.Kind == kind &&
                        previous.Entry.State == "open" && AppendLocked(previous, delta, operations)) break;
                    PutLocked(messageId, run, kind, (previous?.TextBuilder.ToString() ?? "") + delta, "open",
                        operations, new FrontendViewPresentation(1, "markdown"));
                    break;
                case "message.completed" when frame.AgentMessage is { } message:
                    // Tool calls/results have their own structured activity rows; avoid duplicating
                    // them as an empty assistant message on completion.
                    var text = string.Join("\n", message.Parts.Where(part => part.Kind == "text").Select(part => part.Text));
                    if (text.Length > 0 || _byId.ContainsKey(messageId))
                    {
                        PutLocked(messageId, run, "message", text, "sealed", operations, new FrontendViewPresentation(1, "markdown"));
                        if (_byId.TryGetValue(messageId, out var completed)) completed.TranscriptIndex = frame.TranscriptIndex;
                    }
                    break;
                case "tool.started":
                    PutToolLocked(toolId, run, new FrontendViewTool(frame.CallId ?? "", frame.Tool ?? "tool", "running", frame.Arguments)
                    {
                        Presentation = FrontendToolPresentation.Normalize(frame.Presentation)
                    }, operations, frameApproval);
                    if (_byId.TryGetValue(toolId, out var started)) started.TranscriptCallId = frame.TranscriptCallId;
                    break;
                case "tool.finished":
                    var finished = ReadTool(toolId);
                    var finishedPresentation = frame.Presentation is not null
                        ? FrontendToolPresentation.Normalize(frame.Presentation)
                        : finished.Presentation;
                    PutToolLocked(toolId, run, finished with
                    {
                        Status = ToolStatus(frame.Result),
                        Result = frame.Result,
                        Note = frame.Note,
                        Presentation = finishedPresentation
                    }, operations, frame.Presentation is null ? null : frameApproval);
                    if (_byId.TryGetValue(toolId, out var finishedRow) &&
                        frame.TranscriptCallId is { } finishedCallId)
                        finishedRow.TranscriptCallId = finishedCallId;
                    break;
                case "tool.presentation":
                    var presentingRow = _byId.GetValueOrDefault(toolId);
                    if (presentingRow?.Truncated == true) break;
                    var existing = ReadTool(toolId);
                    if (existing.Status == "missing") break;
                    PutToolLocked(toolId, run, existing with
                    {
                        Presentation = FrontendToolPresentation.Normalize(frame.Presentation) ?? existing.Presentation
                    }, operations, frame.Presentation is null ? null : frameApproval);
                    if (_byId.TryGetValue(toolId, out var presentedRow) &&
                        frame.TranscriptCallId is { } presentedCallId)
                        presentedRow.TranscriptCallId = presentedCallId;
                    break;
                case "tool.progress" when frame.Content is { } content:
                    var tool = _byId.GetValueOrDefault(toolId);
                    if (tool?.Truncated == true) break;
                    var progress = ReadTool(toolId);
                    PutToolLocked(toolId, run, progress with { Progress = content.Text ?? content.Value?.ToString() }, operations);
                    break;
                case "runtime.notification":
                    var noticeId = $"{run}:runtime:{frame.Sequence}";
                    PutLocked(noticeId, run, "display", frame.Text ?? string.Empty, "sealed", operations);
                    if (_byId.TryGetValue(noticeId, out var notice)) notice.TranscriptIndex = frame.TranscriptIndex;
                    break;
                case "turn.continuation":
                    var attempt = frame.ContinuationAttempt ?? 1;
                    var maximum = Math.Max(attempt, frame.MaxContinuations ?? attempt);
                    var continuationText = FormatContinuationText(
                        attempt, maximum, frame.Feedback, frame.Reason);
                    PutLocked(
                        $"{run}:continuation:{attempt.ToString(CultureInfo.InvariantCulture)}",
                        run, "continuation", continuationText, "sealed", operations,
                        ContinuationPresentation(attempt, maximum, frame.Feedback, frame.Reason));
                    break;
                case "run.failed":
                    PutLocked($"{run}:failure", run, "diagnostic", $"{frame.Code}: {frame.Message}", "sealed", operations);
                    goto case "run.completed";
                case "run.completed":
                    var terminalUsage = frame.Usage;
                    var usageTarget = terminalUsage is null ? null : _activeRows.LastOrDefault(row =>
                        row.Entry.InteractionId == run && row.Entry.Kind == "message" && !row.Truncated);
                    var usagePublished = false;
                    if (target is not null && _byId.TryGetValue($"{run}:input", out var input) && input.Entry.Kind == "input")
                    {
                        input.Entry = input.Entry with { Branch = target };
                        operations.Add(FrontendViewOperation.Upsert(input.Entry));
                    }
                    foreach (var row in _activeRows.Where(row => row.Entry.InteractionId == run &&
                        (row.Entry.State == "open" ||
                         frame is { Type: "run.completed", Truncated: not true } && row.Entry.Kind == "message" && !row.Truncated)))
                    {
                        // Failed, interrupted and truncated replies stay passive.
                        if (row.Entry.Kind == "message" && !row.Truncated && frame is { Type: "run.completed", Truncated: not true })
                        {
                            var attach = ReferenceEquals(row, usageTarget);
                            usagePublished |= attach;
                            PutLocked(row.Entry.Id, run, "message", row.TextBuilder.ToString(), "sealed", operations,
                                new FrontendViewPresentation(1, "assistant"), usage: attach ? terminalUsage : null);
                            continue;
                        }
                        if (row.Entry.Kind == "tool")
                        {
                            PutToolLocked(row.Entry.Id, run, ReadTool(row.Entry.Id) with { Status = "error" }, operations);
                            continue;
                        }
                        row.Entry = row.Entry with { State = "sealed" };
                        operations.Add(FrontendViewOperation.Upsert(row.Entry));
                    }
                    if (usageTarget is not null && !usagePublished)
                    {
                        usageTarget.Entry = usageTarget.Entry with { Usage = terminalUsage };
                        operations.Add(FrontendViewOperation.Upsert(usageTarget.Entry));
                    }
                    var owned = run == _activeRunId;
                    if (owned) { _activeRunId = null; _activeRows.Clear(); }
                    // The run that owned the display just stopped: a detached child still
                    // running will not deliver its terminal frame to this view, so its row must
                    // not stay open forever. Seal it as interrupted, never as completed.
                    if (owned) SealChildRunsLocked(operations);
                    break;
                case "repl.display":
                case "repl.updateDisplay":
                case "repl.error":
                    var displayText = frame.Data is { ValueKind: JsonValueKind.Object } data &&
                        data.TryGetProperty("text/plain", out var plain) && plain.ValueKind == JsonValueKind.String
                        ? plain.GetString() ?? "" : "";
                    PutLocked($"{run}:display:{frame.DisplayId ?? _rows.Count.ToString(CultureInfo.InvariantCulture)}",
                        run, frame.Type == "repl.error" ? "diagnostic" : "display", displayText, "sealed", operations,
                        frame.Data is { } bundle ? new FrontendViewPresentation(1, "mime", bundle.Clone()) : null,
                        statusKey: displayText.Length == 0 ? "richContent" : null);
                    break;
                case "repl.clear":
                    var displayPrefix = $"{run}:display:";
                    foreach (var display in _activeRows.Where(row => row.Entry.Kind == "display" &&
                                 row.Entry.Id.StartsWith(displayPrefix, StringComparison.Ordinal)))
                        PutLocked(display.Entry.Id, run, "unavailable", "", "sealed", operations,
                            statusKey: "outputCleared");
                    break;
            }
            if (operations.Count > 0 || frame.Type is "run.completed" or "run.failed") PublishLocked(operations);
        }
    }

    /// <summary>Projects one child run's activity into a single bounded child-run row. Child
    /// transcripts never enter the parent conversation: only lifecycle transitions and
    /// counters advance the summary, so a child's token stream cannot grow, reorder, or seal
    /// the parent's rows.</summary>
    private void PublishChildRunLocked(string childRunId, FrontendEventFrame frame)
    {
        var summary = _childRuns.TryGetValue(childRunId, out var existing) ? existing : new ChildRunSummary();
        var terminal = false;
        switch (frame.Type)
        {
            case "run.started":
                break;
            case "message.completed":
                summary.Messages++;
                break;
            case "tool.started":
                summary.ToolCalls++;
                break;
            case "run.completed":
                summary.Outcome = "completed";
                if (frame.Truncated is true) summary.Outcome = "truncated";
                terminal = true;
                break;
            case "run.failed":
                summary.Outcome = frame.Code == "cancelled" ? "cancelled" : "failed";
                summary.Detail = frame.Message;
                terminal = true;
                break;
            default:
                return;
        }

        var operations = new List<FrontendViewOperation>();
        var text = DescribeChildRun(summary);
        if (frame is { Type: "run.completed", Text: { Length: > 0 } report })
            text = string.Concat(text, "\n\n", report);
        PutLocked($"{childRunId}:child-run", childRunId, "child-run", text,
            terminal ? "sealed" : "open", operations, usage: frame.Usage);
        if (terminal) _childRuns.Remove(childRunId);
        else _childRuns[childRunId] = summary;
        if (operations.Count > 0) PublishLocked(operations);
    }

    /// <summary>Seals every child-run row still open when the run that owned the display
    /// publishes its terminal frame. A detached child may outlive that run and its terminal
    /// frame never reaches this view, so the row closes as interrupted instead of completed;
    /// the per-child summary state is released so the table cannot grow across runs.</summary>
    private void SealChildRunsLocked(List<FrontendViewOperation> operations)
    {
        if (_childRuns.Count == 0) return;
        foreach (var (childRunId, summary) in _childRuns)
        {
            summary.Outcome = "interrupted";
            PutLocked($"{childRunId}:child-run", childRunId, "child-run", DescribeChildRun(summary),
                "sealed", operations);
        }

        _childRuns.Clear();
    }

    private static string DescribeChildRun(ChildRunSummary summary)
    {
        var text = new StringBuilder(summary.Outcome switch
        {
            null => "Subagent run in progress",
            "completed" => "Subagent run completed",
            "truncated" => "Subagent run completed with truncated output",
            "cancelled" => "Subagent run cancelled",
            "interrupted" => "Subagent run interrupted",
            _ => "Subagent run failed"
        });
        List<string> counts = [];
        if (summary.Messages > 0)
            counts.Add($"{summary.Messages.ToString(CultureInfo.InvariantCulture)} messages");
        if (summary.ToolCalls > 0)
            counts.Add($"{summary.ToolCalls.ToString(CultureInfo.InvariantCulture)} tool calls");
        if (counts.Count > 0) text.Append(": ").Append(string.Join(", ", counts));
        text.Append('.');
        if (!string.IsNullOrEmpty(summary.Detail)) text.Append(' ').Append(summary.Detail);
        return text.Length <= MaximumChildRunSummaryCharacters
            ? text.ToString()
            : string.Concat(text.ToString(0, MaximumChildRunSummaryCharacters - 1), "…");
    }

    internal FrontendViewPage Page(int? offset, int limit, string? epoch)
    {
        lock (_gate)
        {
            ValidateEpoch(epoch);
            if (limit is < 1 or > 80 || offset < 0)
                throw new FrontendFailureException("invalid_request", "Page limit must be 1–80 and offset must be nonnegative.");
        }
        RefreshApprovedComponents();
        lock (_gate)
        {
            ValidateEpoch(epoch);
            return PageLocked(offset ?? Math.Max(0, _rows.Count - limit), limit);
        }
    }

    internal FrontendViewContent Content(string id, string revision, string epoch)
    {
        lock (_gate)
        {
            ValidateEpoch(epoch);
            if (!_byId.TryGetValue(id, out var row)) throw new FrontendFailureException("not_found", "No view block matches this id.");
            // An open block is append-only, so an older revision is the current text's prefix and the
            // current body lets a reader catch up; a future revision is never this block's content.
            if (row.Entry.ContentRevision != revision &&
                (row.Entry.State != "open" ||
                 !long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var requested) ||
                 requested > long.Parse(row.Entry.ContentRevision, NumberStyles.None, CultureInfo.InvariantCulture)))
                throw new FrontendFailureException("content_revision_gap", "The live block has advanced; read its latest index entry.");
        }
        RefreshApprovedComponents();
        lock (_gate)
        {
            ValidateEpoch(epoch);
            if (!_byId.TryGetValue(id, out var row)) throw new FrontendFailureException("not_found", "No view block matches this id.");
            return new FrontendViewContent(id, row.Entry.ContentRevision, row.TextBuilder.ToString(), row.Presentation);
        }
    }

    internal FrontendHistoryLocation Locate(string runId, int messageIndex, FrontendMessage? message = null)
    {
        lock (_gate)
        {
            var row = _byId.GetValueOrDefault($"{runId}:stored:{messageIndex}") ??
                (messageIndex == 0 ? _byId.GetValueOrDefault($"{runId}:input") :
                    _rows.FirstOrDefault(item => item.Entry.InteractionId == runId && item.TranscriptIndex == messageIndex));
            if (row is null && message is not null)
                foreach (var part in message.Parts)
                {
                    if (part.Kind is not ("tool_call" or "tool_result") || part.CallId is not { } callId) continue;
                    row = _byId.GetValueOrDefault($"{runId}:tool:{callId}") ??
                        _rows.FirstOrDefault(item => item.Entry.InteractionId == runId && item.TranscriptCallId == callId);
                    if (row is not null) break;
                }
            if (row is null || row.Entry.Kind is "unavailable") return new(false);
            return new(true, _epoch, row.Entry.Id, row.Entry.Ordinal, row.Entry.ContentRevision);
        }
    }

    internal (FrontendViewFrame Snapshot, Channel<FrontendViewFrame> Channel) Subscribe()
    {
        RefreshApprovedComponents();
        lock (_gate)
        {
            if (_subscribers.Count >= 8) throw new FrontendFailureException("view_capacity", "This session already has eight conversation views.");
            var channel = Channel.CreateBounded<FrontendViewFrame>(new BoundedChannelOptions(256)
            {
                SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false
            });
            _subscribers.Add(channel);
            return (new FrontendViewFrame("view.snapshot", Page: PageLocked(Math.Max(0, _rows.Count - 80), 80), ActiveRunId: _activeRunId), channel);
        }
    }

    internal void Unsubscribe(Channel<FrontendViewFrame> channel)
    {
        lock (_gate) { _subscribers.Remove(channel); channel.Writer.TryComplete(); }
    }

    private void ValidateEpoch(string? epoch)
    {
        if (epoch is not null && epoch != _epoch) throw new FrontendFailureException("epoch_changed", "The view cache was rebuilt; reconnect the view.");
    }

    private FrontendViewPage PageLocked(int offset, int limit)
    {
        return new(sessionId, _epoch, Revision(_revision),
            _rows.Count, _rows.Skip(offset).Take(limit).Select(row => row.Entry).ToArray());
    }

    private void RefreshApprovedComponents()
    {
        if (isComponentApproved is null) return;
        var epoch = approvalEpoch?.Invoke();
        List<(string PluginId, string Presenter)> candidates;
        lock (_gate)
        {
            if (epoch is not null && _approvedEpoch == epoch) return;
            candidates = _rows
                .Where(row => row.Entry is { Kind: "tool", Presentation.Component: { } })
                .Select(row => (
                    PluginId: row.Entry.Presentation?.PluginId ?? string.Empty,
                    Presenter: row.Entry.Presentation?.Component?.Presenter ?? string.Empty))
                .Distinct()
                .ToList();
            if (candidates.Count == 0)
            {
                if (epoch is not null) _approvedEpoch = epoch;
                return;
            }
        }
        var decisions = new Dictionary<(string PluginId, string Presenter), bool>(candidates.Count);
        foreach (var candidate in candidates)
            decisions[candidate] = isComponentApproved(candidate.PluginId, candidate.Presenter);
        if (epoch is not null && approvalEpoch?.Invoke() != epoch) return;
        lock (_gate)
        {
            if (epoch is not null && _approvedEpoch == epoch) return;
            var operations = new List<FrontendViewOperation>();
            foreach (var row in _rows)
            {
                if (row.Entry.Kind != "tool" ||
                    row.Entry.Presentation is not { Component: { } component } presentation)
                    continue;
                if (!decisions.TryGetValue(
                        (presentation.PluginId ?? string.Empty, component.Presenter), out var approved) ||
                    approved)
                    continue;
                var updated = presentation with { Component = null };
                row.Entry = row.Entry with
                {
                    Presentation = updated,
                    ContentRevision = Revision(++_revision)
                };
                if (row.Tool is { } tool)
                {
                    row.Tool = tool with { Presentation = updated };
                    row.Presentation = new FrontendViewPresentation(1, "tool",
                        JsonSerializer.SerializeToElement(row.Tool, FrontendViewJsonContext.Default.FrontendViewTool));
                }
                operations.Add(FrontendViewOperation.Upsert(row.Entry));
            }
            if (operations.Count > 0) PublishLocked(operations);
            if (epoch is not null) _approvedEpoch = epoch;
        }
    }

    private bool AppendLocked(Row row, string delta, List<FrontendViewOperation> operations)
    {
        var appendedLength = row.TextBuilder.Length + delta.Length;
        var available = MaximumRetainedCharacters - _retainedCharacters + row.Size;
        var limit = Math.Min(MaximumTextCharacters, available);
        var presentationSize = row.Size - row.TextBuilder.Length;
        // Crossing either bound takes the replacement path so truncation and retention stay identical.
        if (appendedLength > limit || appendedLength + presentationSize > available) return false;
        var baseRevision = row.Entry.ContentRevision;
        var contentRevision = Revision(++_revision);
        row.TextBuilder.Append(delta);
        row.Size = appendedLength + presentationSize;
        _retainedCharacters += delta.Length;
        row.Entry = row.Entry with
        {
            ContentRevision = contentRevision,
            Preview = appendedLength - delta.Length >= 240 ? row.Entry.Preview : row.TextBuilder.ToString(0, Math.Min(appendedLength, 240))
        };
        operations.Add(FrontendViewOperation.Append(row.Entry.Id, baseRevision, contentRevision, delta));
        return true;
    }

    private void PutLocked(string id, string run, string kind, string text, string state, List<FrontendViewOperation> operations, FrontendViewPresentation? presentation = null, FrontendBranchTarget? branch = null, FrontendUsage? usage = null, string? statusKey = null, FrontendFetchDiagnostics? fetch = null, FrontendViewToolPresentation? toolPresentation = null)
    {
        var row = _byId.GetValueOrDefault(id);
        if (row is null && _rows.Count >= MaximumEntries - 1)
        {
            if (_overflowed) return;
            _overflowed = true;
            id = "view:capacity"; run = "view"; kind = "unavailable";
            text = ""; state = "sealed"; presentation = null; statusKey = "historyCapacity";
        }
        var available = MaximumRetainedCharacters - _retainedCharacters + (row?.Size ?? 0);
        var presentationSize = presentation?.Value?.GetRawText().Length ?? 0;
        var presentationTruncated = presentationSize > MaximumTextCharacters || presentationSize + text.Length > available;
        if (presentationTruncated) { presentation = null; presentationSize = 0; }
        var limit = Math.Max(0, Math.Min(MaximumTextCharacters, available));
        var truncated = presentationTruncated || text.Length > limit;
        if (limit == 0)
        { text = ""; kind = "unavailable"; truncated = true; presentation = null; presentationSize = 0; statusKey = "contentCapacity"; }
        else if (text.Length > limit) { text = text[..limit]; presentation = null; presentationSize = 0; }
        // Once the shared budget is exhausted, only a fixed-size unavailable marker is admitted.
        if (_retainedCharacters + text.Length + presentationSize - (row?.Size ?? 0) > MaximumRetainedCharacters)
        { text = ""; kind = "unavailable"; truncated = true; presentation = null; presentationSize = 0; statusKey = "contentCapacity"; }
        var contentRevision = Revision(++_revision);
        var entry = new FrontendViewEntry(id, row?.Entry.Ordinal ?? _rows.Count, run, kind,
            contentRevision, text[..Math.Min(text.Length, 240)], state,
            kind == "input" ? branch : null, usage ?? row?.Entry.Usage, statusKey, truncated,
            kind == "tool" ? fetch : null,
            kind == "tool" ? toolPresentation : null);
        _retainedCharacters += text.Length + presentationSize - (row?.Size ?? 0);
        if (row is null) { row = new Row(entry, text, truncated, presentation, text.Length + presentationSize); _rows.Add(row); _byId.Add(id, row); if (_activeRunId is not null) _activeRows.Add(row); }
        else { row.Entry = entry; row.TextBuilder = new StringBuilder(text); row.Truncated = truncated; row.Presentation = presentation; row.Size = text.Length + presentationSize; }
        operations.Add(FrontendViewOperation.Upsert(entry));
    }

    private static string FormatContinuationText(int attempt, int maximum, string? feedback, string? reason)
    {
        var text = $"{attempt.ToString(CultureInfo.InvariantCulture)}/{maximum.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(feedback)) text = $"{text}: {feedback}";
        else if (!string.IsNullOrWhiteSpace(reason)) text = $"{text}: {reason}";
        else return text;
        if (!string.IsNullOrWhiteSpace(feedback) && !string.IsNullOrWhiteSpace(reason))
            text = $"{text} ({reason})";
        return text;
    }

    private static FrontendViewPresentation ContinuationPresentation(
        int attempt,
        int maximum,
        string? feedback,
        string? reason) =>
        new(1, "continuation",
            JsonSerializer.SerializeToElement(
                new FrontendContinuationPresentation(
                    attempt, maximum,
                    string.IsNullOrWhiteSpace(feedback) ? null : feedback,
                    string.IsNullOrWhiteSpace(reason) ? null : reason),
                FrontendViewJsonContext.Default.FrontendContinuationPresentation));

    private static string ToolStatus(JsonElement? result) =>
        result is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("status", out var status) &&
        status.ValueKind == JsonValueKind.String && status.GetString() == "error" ? "error" : "ok";

    private FrontendViewTool ReadTool(string id) =>
        _byId.GetValueOrDefault(id)?.Tool
        ?? new FrontendViewTool(id, "tool", "running");

    private bool? ApproveComponent(FrontendViewToolPresentation? presentation) =>
        isComponentApproved is null || presentation?.Component is not { } component
            ? null
            : isComponentApproved(presentation.PluginId ?? string.Empty, component.Presenter);

    private void PutToolLocked(
        string id,
        string run,
        FrontendViewTool tool,
        List<FrontendViewOperation> operations,
        bool? componentApproved = null)
    {
        if (componentApproved == false &&
            tool.Presentation is { Component: { } } presentation)
            tool = tool with { Presentation = presentation with { Component = null } };
        // A truncated row has discarded its structured identity; only seal its retained preview.
        if (_byId.TryGetValue(id, out var row) && row.Truncated)
        {
            if (tool.Status != "running" && row.Entry.State == "open")
            {
                row.Entry = row.Entry with { State = "sealed" };
                operations.Add(FrontendViewOperation.Upsert(row.Entry));
            }
            return;
        }
        List<string> lines = [];
        if (tool.Presentation is { Summary: { Length: > 0 } summary }) lines.Add(summary);
        lines.Add(tool.Tool);
        if (tool.Presentation?.Badge is { Label.Length: > 0 } badge) lines.Add(badge.Label);
        if (!string.IsNullOrWhiteSpace(tool.Note)) lines.Add(tool.Note);
        lines.Add(tool.Arguments?.ToString() ?? "");
        lines.Add(tool.Progress ?? "");
        lines.Add(tool.Result?.ToString() ?? "");
        var text = string.Join("\n", lines);
        PutLocked(id, run, "tool", text,
            tool.Status == "running" ? "open" : "sealed", operations,
            new FrontendViewPresentation(1, "tool", JsonSerializer.SerializeToElement(tool, FrontendViewJsonContext.Default.FrontendViewTool)),
            fetch: ReadFetchDiagnostics(tool),
            toolPresentation: tool.Presentation);
        if (_byId.TryGetValue(id, out var stored)) stored.Tool = stored.Truncated ? null : tool;
    }

    private static FrontendFetchDiagnostics? ReadFetchDiagnostics(FrontendViewTool tool)
    {
        if (tool.Tool != "web_fetch" || tool.Status != "ok" ||
            tool.Result is not { ValueKind: JsonValueKind.Object } result ||
            !result.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("contentType", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not { Length: > 0 and <= 128 } contentType)
            return null;

        return new FrontendFetchDiagnostics(contentType, ReadTrue(value, "truncated"),
            ReadTrue(value, "bodyTruncated"), ReadTrue(value, "contentTruncated"));
    }

    private static bool ReadTrue(JsonElement value, string name) =>
        value.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    private long _publishedRevision;

    private void PublishLocked(List<FrontendViewOperation> operations)
    {
        // Empty transactions still deliver busy/idle state under a distinct watermark.
        if (_revision == _publishedRevision) _revision++;
        if (_subscribers.Count == 0)
        {
            _publishedRevision = _revision;
            return;
        }
        var change = new FrontendViewChange(_epoch, Revision(_publishedRevision), Revision(_revision), _rows.Count, operations.ToArray());
        _publishedRevision = _revision;
        var frame = new FrontendViewFrame("view.change", Change: change, ActiveRunId: _activeRunId);
        for (var index = _subscribers.Count - 1; index >= 0; index--)
        {
            var channel = _subscribers[index];
            if (!channel.Writer.TryWrite(frame))
            {
                channel.Writer.TryComplete(new FrontendFailureException("view_backpressure", "Reconnect to obtain an atomic view snapshot."));
                _subscribers.RemoveAt(index);
            }
        }
    }

    private static string Revision(long revision) => revision.ToString(CultureInfo.InvariantCulture);

    /// <summary>Renders a message without text parts into a bounded projection value plus the
    /// typed status key a host localizes; the projection never embeds display language.</summary>
    private static (string Text, string? StatusKey) Render(FrontendMessage message)
    {
        var text = new StringBuilder();
        string? statusKey = null;
        foreach (var part in message.Parts)
        {
            var (value, key) = part.Kind switch
            {
                "text" => (part.Text, null),
                "tool_call" => ($"{part.Name} ({part.CallId})\n{part.Value}", "toolCall"),
                "tool_result" => (part.Value?.ToString(), "toolResult"),
                _ => (part.Value?.ToString(), "richContent")
            };
            statusKey ??= key;
            if (text.Length > 0) text.AppendLine();
            if (value is not null)
                text.Append(value.AsSpan(0, Math.Min(value.Length, MaximumTextCharacters)));
            if (text.Length > MaximumTextCharacters) break;
        }
        return (text.ToString(), statusKey);
    }

    private sealed class Row(FrontendViewEntry entry, string text, bool truncated, FrontendViewPresentation? presentation, int size)
    {
        internal FrontendViewEntry Entry = entry;
        internal StringBuilder TextBuilder = new(text);
        internal bool Truncated = truncated;
        internal FrontendViewPresentation? Presentation = presentation;
        internal FrontendViewTool? Tool;
        internal int Size = size;
        internal int? TranscriptIndex;
        internal string? TranscriptCallId;
    }

    private sealed class ChildRunSummary
    {
        internal int Messages;
        internal int ToolCalls;
        internal string? Outcome;
        internal string? Detail;
    }
}
