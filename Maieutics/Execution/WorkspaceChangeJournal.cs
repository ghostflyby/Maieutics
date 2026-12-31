using System.Text;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

internal sealed record WorkspaceChange(
    Guid Id, AgentSessionId SessionId, AgentRunId RunId, string Uri, string Path,
    string PhysicalPath, long WorkspaceVersion, bool Bridged, byte[]? Before,
    string BeforeRevision, string AfterRevision, WorkspaceEditDiff? Diff,
    string BeforePreview, string AfterPreview, bool PreviewTruncated, bool CanRevert, bool Reverted = false)
{
    internal int RetainedBytes => (Before?.Length ?? 0) + sizeof(char) *
        ((Diff?.Unified.Length ?? 0) + BeforePreview.Length + AfterPreview.Length + Uri.Length + PhysicalPath.Length);
}

internal sealed class WorkspaceChangeJournal(WorkspaceCheckpointStore? checkpoints = null)
{
    private const int MaximumEntries = 256;
    private const int MaximumBytes = 16 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly LinkedList<WorkspaceChange> _entries = [];
    private int _bytes;

    internal WorkspaceCheckpointStore Checkpoints { get; } = checkpoints ?? new WorkspaceCheckpointStore(null, null);

    internal static string Revision(byte[]? bytes) => WorkspaceCheckpointStore.Revision(bytes);

    internal void Record(AIFunctionArguments arguments, WorkspaceSnapshot workspace, string uri,
        string path, IReadOnlyList<string> segments, byte[]? before, byte[]? after,
        WorkspaceEditDiff? diff, bool bridged = false, bool reversible = true)
    {
        if (arguments.Context?.TryGetValue(typeof(AgentToolContext), out var value) != true ||
            value is not AgentToolContext context) return;
        var mutation = WorkspaceMutationSnapshot.Create(before, after, diff);
        var physicalPath = workspace.ToPhysicalPath(segments);
        var change = new WorkspaceChange(Guid.NewGuid(), context.SessionId, context.RunId, uri, path,
            physicalPath, workspace.Version, bridged, reversible ? before : null,
            reversible ? mutation.BeforeRevision : "unavailable", mutation.AfterRevision, diff,
            mutation.BeforePreview, mutation.AfterPreview,
            mutation.BeforeTruncated || mutation.AfterTruncated, reversible);
        Checkpoints.Capture(context.SessionId, context.RunId,
            new WorkspaceCheckpointCapture(uri, path, physicalPath, workspace.Version, bridged,
                before, after, reversible, mutation));
        lock (_gate)
        {
            _entries.AddLast(change);
            _bytes += change.RetainedBytes;
            while ((_bytes > MaximumBytes || _entries.Count > MaximumEntries) &&
                   _entries is { Count: > 1, First: { } oldest })
            {
                _bytes -= oldest.Value.RetainedBytes;
                _entries.RemoveFirst();
            }
        }
    }

    internal WorkspaceChange[] Read(AgentSessionId sessionId, AgentRunId? runId)
    {
        lock (_gate)
            return _entries.Reverse().Where(change => change.SessionId == sessionId &&
                (runId is null || change.RunId == runId)).ToArray();
    }

    internal WorkspaceChange? Find(AgentSessionId sessionId, Guid id)
    {
        lock (_gate) return _entries.FirstOrDefault(change => change.SessionId == sessionId && change.Id == id);
    }

    internal void MarkReverted(WorkspaceChange change)
    {
        lock (_gate)
        {
            var node = _entries.Find(change);
            if (node is null) return;
            node.Value = change with { Before = null, Reverted = true };
            _bytes -= change.Before?.Length ?? 0;
        }
    }

    /// <summary>Marks every retained single-file change of one run as restored, so the review
    /// surface agrees with a whole-checkpoint rollback.</summary>
    internal void MarkRunReverted(AgentSessionId sessionId, AgentRunId runId)
    {
        lock (_gate)
        {
            for (var node = _entries.First; node is not null; node = node.Next)
            {
                if (node.Value.SessionId != sessionId || node.Value.RunId != runId ||
                    node.Value.Reverted || !node.Value.CanRevert) continue;
                _bytes -= node.Value.Before?.Length ?? 0;
                node.Value = node.Value with { Before = null, Reverted = true };
            }
        }
    }
}

internal sealed record WorkspaceMutationSnapshot(
    string BeforeRevision, string AfterRevision, string BeforePreview, string AfterPreview,
    bool BeforeTruncated, bool AfterTruncated, WorkspaceEditDiff? InitialDiff)
{
    private const int PreviewCharacters = 8192;

    internal static WorkspaceMutationSnapshot Create(byte[]? before, byte[]? after, WorkspaceEditDiff? diff)
    {
        var beforeText = Preview(before, out var beforeTruncated);
        var afterText = Preview(after, out var afterTruncated);
        // Edited text can omit a leading BOM that is present in the captured bytes.
        if (diff is not null && (diff.Truncated ||
            Encoding.UTF8.GetByteCount(diff.Unified) > WorkspaceCheckpointStore.MaximumDiffBytes ||
            diff.Unified.AsSpan().Count('\n') >= WorkspaceCheckpointStore.MaximumDiffLines ||
            before.AsSpan().StartsWith(Encoding.UTF8.Preamble) || after.AsSpan().StartsWith(Encoding.UTF8.Preamble)))
            diff = null;
        return new WorkspaceMutationSnapshot(
            WorkspaceCheckpointStore.Revision(before), WorkspaceCheckpointStore.Revision(after),
            beforeText, afterText, beforeTruncated, afterTruncated, diff);
    }

    private static string Preview(byte[]? bytes, out bool truncated)
    {
        if (bytes is null)
        {
            truncated = false;
            return "";
        }
        truncated = bytes.Length > PreviewCharacters;
        var span = bytes.AsSpan(0, Math.Min(bytes.Length, PreviewCharacters));
        // Trim any incomplete trailing UTF-8 sequence when slicing by byte budget.
        if (truncated && span.Length > 0)
        {
            var start = span.Length - 1;
            while (start > Math.Max(0, span.Length - 4) && (span[start] & 0b1100_0000) == 0b1000_0000) start--;
            var expected = (span[start] & 0b1110_0000) == 0b1100_0000 ? 2
                : (span[start] & 0b1111_0000) == 0b1110_0000 ? 3
                : (span[start] & 0b1111_1000) == 0b1111_0000 ? 4
                : 1;
            if (span.Length - start < expected) span = span[..start];
        }
        return Encoding.UTF8.GetString(span);
    }
}
