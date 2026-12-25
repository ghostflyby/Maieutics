using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Permissions;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>The structured workspace edit tools: create or overwrite a text
/// file, and replace exact text inside one. Both return the change as a bounded
/// unified diff so the edit stays structured tool output until a renderer
/// displays it, and both reuse the workspace read tools' safety envelope:
/// workspace://local URIs only, regular files only, no reparse points, no .git,
/// bounded sizes.</summary>
internal sealed class WorkspaceEditFunctions
{
    private const int DefaultMaximumWriteBytes = 2 * 1_024 * 1_024;
    private const int DefaultMaximumEditedFileBytes = 2 * 1_024 * 1_024;
    private const int DefaultMaximumDiffBytes = 16 * 1_024;
    private const int DefaultMaximumDiffLines = 400;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private static readonly JsonSerializerOptions SerializerOptions =
        new(WorkspaceEditJsonSerializerContext.Default.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

    private readonly SessionWorkspaceRouter _workspaces;
    private readonly PermissionPolicyAcquirer? _acquirer;
    private readonly int _maximumWriteBytes;
    private readonly int _maximumEditedFileBytes;
    private readonly int _maximumDiffBytes;
    private readonly int _maximumDiffLines;
    private readonly IWorkspaceIoBridge? _bridge;
    private readonly InstructionSurfaceRegistry _instructionSurfaces;
    private readonly SemaphoreSlim[] _diskEdits = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal WorkspaceChangeJournal Changes { get; }

    internal WorkspaceCheckpointStore Checkpoints => Changes.Checkpoints;

    public WorkspaceEditFunctions(
        SessionWorkspaceRouter workspaces,
        PermissionPolicyAcquirer acquirer,
        IWorkspaceIoBridge bridge,
        WorkspaceCheckpointStore checkpoints,
        InstructionSurfaceRegistry instructionSurfaces)
        : this(
            workspaces,
            acquirer,
            DefaultMaximumWriteBytes,
            DefaultMaximumEditedFileBytes,
            DefaultMaximumDiffBytes,
            DefaultMaximumDiffLines,
            bridge,
            checkpoints,
            instructionSurfaces)
    {
    }

    internal WorkspaceEditFunctions(
        Workspace workspace,
        PermissionPolicyAcquirer? acquirer = null,
        int maximumWriteBytes = DefaultMaximumWriteBytes,
        int maximumEditedFileBytes = DefaultMaximumEditedFileBytes,
        int maximumDiffBytes = DefaultMaximumDiffBytes,
        int maximumDiffLines = DefaultMaximumDiffLines,
        IWorkspaceIoBridge? bridge = null,
        WorkspaceCheckpointStore? checkpoints = null,
        InstructionSurfaceRegistry? instructionSurfaces = null)
        : this(
            SessionWorkspaceRouter.Fixed(workspace),
            acquirer,
            maximumWriteBytes,
            maximumEditedFileBytes,
            maximumDiffBytes,
            maximumDiffLines,
            bridge,
            checkpoints,
            instructionSurfaces ?? InstructionSurfaceRegistry.Core)
    {
    }

    private WorkspaceEditFunctions(
        SessionWorkspaceRouter workspaces,
        PermissionPolicyAcquirer? acquirer,
        int maximumWriteBytes,
        int maximumEditedFileBytes,
        int maximumDiffBytes,
        int maximumDiffLines,
        IWorkspaceIoBridge? bridge,
        WorkspaceCheckpointStore? checkpoints,
        InstructionSurfaceRegistry instructionSurfaces)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumWriteBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEditedFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDiffBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDiffLines);
        Changes = new WorkspaceChangeJournal(checkpoints);
        _workspaces = workspaces;
        _acquirer = acquirer;
        _bridge = bridge;
        _instructionSurfaces = instructionSurfaces;
        _maximumWriteBytes = maximumWriteBytes;
        _maximumEditedFileBytes = maximumEditedFileBytes;
        _maximumDiffBytes = maximumDiffBytes;
        _maximumDiffLines = maximumDiffLines;
        Functions = BuildFunctions();
    }

    private IReadOnlyList<AIFunction> BuildFunctions() =>
        [
            CreateFunction(
                (Func<string, AIFunctionArguments, string, CancellationToken, ValueTask<WriteTextResult>>)WriteTextAsync,
                "write_text",
                "Creates or overwrites one workspace UTF-8 text file and returns a bounded unified diff " +
                "of the change. Missing parent directories are created. Refuses symbolic links, " +
                "directories, and .git paths. When an IDE frontend is attached, the write is executed " +
                "through it after a dirty-document check: unsaved changes must be saved or reverted first."),
            CreateFunction(
                (Func<string, AIFunctionArguments, string, string, bool?, CancellationToken, ValueTask<EditTextResult>>)EditTextAsync,
                "edit_text",
                "Replaces exact text inside one workspace UTF-8 text file and returns a bounded unified " +
                "diff of the change. The target text must appear exactly once unless replaceAll is true. " +
                "Refuses binary files, symbolic links, and .git paths. Reads and writes follow the IDE's " +
                "text state when an IDE frontend is attached; unsaved changes are rejected (save or revert first)."),
            CreateFunction(
                (Func<string, AIFunctionArguments, CancellationToken, ValueTask<ApplyPatchResult>>)ApplyPatchAsync,
                "apply_patch",
                "Applies an OpenAI apply_patch V4A patch document to one or more workspace files: " +
                "'*** Add File:', '*** Update File:' (with @@ change sections), and '*** Delete File:'. " +
                "Operations run in order and the patch stops at the first failure. Paths are " +
                "workspace-relative and must not escape the workspace root.",
                ClassifyApplyPatchCall)
        ];

    internal IReadOnlyList<AIFunction> Functions { get; }

    private AIFunction CreateFunction(
        Delegate method,
        string name,
        string description,
        AgentToolClassificationResolver? resolver = null)
    {
        var options = BuiltInToolClassifications.Options(name, description, SerializerOptions, resolver,
            sessionScope: (arguments, sessionId) => TargetScope(name, arguments, sessionId));
        return AIFunctionFactory.Create(method, options);
    }

    private AgentToolApprovalScope? TargetScope(string tool, JsonElement arguments, AgentSessionId? sessionId)
    {
        string? uri;
        if (tool == "apply_patch")
        {
            var patch = arguments.GetProperty("patch").GetString();
            if (string.IsNullOrWhiteSpace(patch)) return null;
            var files = ApplyPatchParser.Parse(patch).Files;
            if (files.Length != 1 || files[0].MoveToPath is not null) return null;
            uri = ToWorkspaceUri(files[0].Path);
        }
        else uri = arguments.GetProperty("uri").GetString();

        var snapshot = _workspaces.Resolve(sessionId).Capture();
        var target = snapshot.ResolveLogical(uri, allowRoot: false);
        var physical = snapshot.ToPhysicalPath(target.Segments);
        return new AgentToolApprovalScope("file", JsonSerializer.Serialize(
            new[] { snapshot.RootPath, physical }, WorkspaceEditJsonSerializerContext.Default.StringArray));
    }

    private static AgentSessionId? ParseSession(AIFunctionArguments arguments) =>
        WorkspaceToolCalls.TryGetSessionId(arguments) is { } text &&
        AgentSessionId.TryParse(text, out var parsed)
            ? parsed
            : null;

    /// <summary>Per-invocation risk for <c>apply_patch</c>: only a parsed document carrying a
    /// file deletion is destructive; an ordinary add/update stays the tool's mutating
    /// classification. An absent, unreadable, or unparsable patch is treated as destructive so
    /// a malformed document can never slip past the approval gate; the tool's own containment
    /// checks still refuse outside-workspace targets.</summary>
    internal static AgentToolClassification? ClassifyApplyPatchCall(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("patch", out var patch) ||
            patch.ValueKind != JsonValueKind.String ||
            patch.GetString() is not { Length: > 0 } text)
            return BuiltInToolClassifications.Destructive;

        try
        {
            var document = ApplyPatchParser.Parse(text);
            return document.Files.Any(
                static file => string.Equals(file.Kind, "delete_file", StringComparison.Ordinal))
                ? BuiltInToolClassifications.Destructive
                : null;
        }
        catch (WorkspaceException)
        {
            return BuiltInToolClassifications.Destructive;
        }
    }

    /// <summary>Gates model-initiated writes to instruction surfaces (ADR 0032 decision 1) in
    /// the kernel-internal <c>instructions</c> domain: an explicit allow in the calling session's
    /// policy — a physical workspace path — admits, absence denies. A host without the permission
    /// acquirer keeps the legacy containment-only behavior. The calling session comes from either
    /// context — the model's run context or the control host's script binding (ADR 0042 decision
    /// 12) — and a caller carrying neither is denied fail-closed.</summary>
    private void GateInstructionSurface(string? relativePath, AIFunctionArguments arguments)
    {
        // An empty relative path (the bare workspace://local/ prefix) is no instruction
        // surface; the URI resolution produces its own typed failure later.
        if (string.IsNullOrWhiteSpace(relativePath)) return;

        var sessionId = ParseSession(arguments);
        var workspace = _workspaces.Resolve(sessionId);
        if (!_instructionSurfaces.IsInstructionSurface(relativePath, workspace.RootPath)) return;

        WorkspacePermissionSurface.EnforceInstructions(_acquirer, workspace, relativePath, sessionId,
            _instructionSurfaces);
    }

    /// <summary>Enforces the session's write policy on one workspace write target — the
    /// model-tool surface baseline (the workspace root and every mounted project root) minus
    /// configuration denials — so a write denial bites the same whichever channel lands the
    /// change. The instruction-surface gate runs first and stays stricter: instruction files are
    /// that gate's own domain.</summary>
    private void EnforceWritePolicy(string uri, AIFunctionArguments arguments)
    {
        if (_acquirer is null) return;

        var sessionId = ParseSession(arguments);
        var workspace = _workspaces.Resolve(sessionId);
        var snapshot = workspace.Capture();
        var logical = snapshot.ResolveLogical(uri, allowRoot: false);
        WorkspacePermissionSurface.Enforce(
            _acquirer,
            workspace,
            PermissionKind.Write,
            snapshot.ToPhysicalPath(logical.Segments),
            logical.DisplayPath,
            sessionId);
    }

    [Description("Creates or overwrites one workspace UTF-8 text file.")]
    private async ValueTask<WriteTextResult> WriteTextAsync(
        [Description("The workspace://local URI of the file. Missing parent directories are created.")]
        string uri,
        AIFunctionArguments arguments,
        [Description("The complete file content, written verbatim as UTF-8 without a byte order mark.")]
        string content,
        CancellationToken cancellationToken)
    {
        return await ApplyComputedContentAsync(uri, content, arguments, cancellationToken);
    }

    /// <summary>The per-file write bound, exposed so the IDE bridge's apply step
    /// can pre-validate computed content before entering the gated write
    /// (ADR 0042 decision 6 — the whole edit is validated before mutating).</summary>
    internal int MaximumWriteBytes => _maximumWriteBytes;

    /// <summary>Authorizes persisting an editor-owned buffer without replacing its content.</summary>
    internal void AuthorizeDocumentSave(string uri, AIFunctionArguments arguments)
    {
        try
        {
            var snapshot = _workspaces.Resolve(ParseSession(arguments)).Capture();
            var logical = snapshot.ResolveLogical(uri, allowRoot: false);
            _ = snapshot.ToPhysicalPath(logical.Segments);
            GateInstructionSurface(WorkspaceRelativePath(uri), arguments);
            EnforceWritePolicy(uri, arguments);
        }
        catch (WorkspaceException exception) { throw new AgentToolException(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new AgentToolException("ide_save_failed", "Filesystem access failed while authorizing a document save.");
        }
    }

    /// <summary>Authorizes and previews a document edit without writing it. IDE
    /// buffers use the same instruction and write policies as filesystem tools.</summary>
    internal WriteTextResult PrepareDocumentEdit(
        string uri, string before, string content, AIFunctionArguments arguments)
    {
        GateInstructionSurface(WorkspaceRelativePath(uri), arguments);
        EnforceWritePolicy(uri, arguments);
        var beforeBytes = Encoding.UTF8.GetByteCount(before);
        var afterBytes = Encoding.UTF8.GetByteCount(content);
        if (afterBytes > _maximumWriteBytes)
            throw new AgentToolException("ide_edit_rejected", $"Document exceeds the {_maximumWriteBytes} byte write bound.");
        return new WriteTextResult(uri, before == content ? "unchanged" : "updated", beforeBytes, afterBytes,
            before == content ? null : UnifiedDiff.Create(before, content,
                WorkspaceRelativePath(uri) ?? uri, _maximumDiffBytes, _maximumDiffLines));
    }

    /// <summary>Applies one computed final content through the same gated write
    /// path <c>write_text</c> uses — the instruction-surface gate (ADR 0032),
    /// the per-file size bound, containment via
    /// <see cref="WorkspaceSnapshot.ResolveWriteTarget" />, the atomic write,
    /// and the unified diff. The IDE bridge's apply step computes content and
    /// calls this seam; the gates and the write stay in this class.</summary>
    internal async ValueTask<WriteTextResult> ApplyComputedContentAsync(
        string uri,
        string content,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        GateInstructionSurface(WorkspaceRelativePath(uri), arguments);
        EnforceWritePolicy(uri, arguments);
        try
        {
            if (string.IsNullOrEmpty(uri))
                throw new WorkspaceException("workspace_invalid_arguments", "uri is required.");

            var bytes = EncodeUtf8(content);
            if (bytes.Length > _maximumWriteBytes)
                throw new WorkspaceException(
                    "workspace_file_too_large",
                    $"write_text writes at most {_maximumWriteBytes} UTF-8 bytes per file.");

            var snapshot = _workspaces.Resolve(ParseSession(arguments)).Capture();
            var bridgedChannel = WorkspaceToolCalls.AcquireBridge(_bridge, arguments);
            if (bridgedChannel is { } channel)
            {
                try
                {
                    return await ApplyBridgedContentAsync(
                        snapshot,
                        channel,
                        uri,
                        content,
                        bytes,
                        arguments,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (WorkspaceBridgeCoverageException)
                {
                    // The coverage ruling: outside the frontend's folders the local
                    // channel serves the write — nothing has mutated yet.
                }
            }

            return await WriteLocalContentAsync(snapshot, uri, content, arguments, bytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            throw ToAgentToolException(exception);
        }
    }

    private async ValueTask<WriteTextResult> WriteLocalContentAsync(WorkspaceSnapshot snapshot, string uri,
        string content, AIFunctionArguments arguments, byte[] bytes, CancellationToken cancellationToken)
    {
        var gate = DiskGate(snapshot.ToPhysicalPath(snapshot.ResolveLogical(uri, allowRoot: false).Segments));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = snapshot.ResolveWriteTarget(uri);
            byte[]? beforeRaw = null;
            string? beforeText = null;
            long? beforeSize = null;
            if (target.Exists)
            {
                beforeSize = new FileInfo(target.FullPath).Length;
                if (beforeSize <= _maximumEditedFileBytes)
                {
                    var bounded = await snapshot.ReadAsync(target.FullPath, target.Segments, _maximumEditedFileBytes, cancellationToken)
                        .ConfigureAwait(false);
                    if (!bounded.ExceededLimit)
                    {
                        beforeRaw = bounded.Bytes;
                        beforeText = TryDecodeText(bounded.Bytes, out _);
                    }
                }
            }

            if (beforeRaw is not null && beforeRaw.AsSpan().SequenceEqual(bytes))
                return new WriteTextResult(target.Uri, "unchanged", beforeSize, bytes.Length, null);

            if (!target.Exists) WorkspaceSnapshot.EnsureParentDirectories(target);
            await WriteFileAsync(snapshot, target, bytes, create: !target.Exists, cancellationToken)
                .ConfigureAwait(false);

            // A previous file whose content could not be decoded (binary or
            // oversize) has no honest before side, so the diff is omitted
            // instead of pretending the file was empty.
            var diff = target.Exists && beforeText is null
                ? null
                : UnifiedDiff.Create(beforeText, content, target.DisplayPath, _maximumDiffBytes, _maximumDiffLines);
            Changes.Record(arguments, snapshot, target.Uri, target.DisplayPath, target.Segments,
                beforeText is null ? null : beforeRaw, bytes, diff, reversible: !target.Exists || beforeText is not null);
            return new WriteTextResult(
                target.Uri,
                target.Exists ? "updated" : "created",
                beforeSize,
                bytes.Length,
                diff);
        }
        finally { gate.Release(); }
    }

    /// <summary>The bridged write core (ADR 0042 decision 12): the before side is read
    /// through the channel — the IDE's authoritative text state — the dirty gate runs
    /// kernel-side, and the write carries the SHA-256 of the answered text as its
    /// precondition, so a state the frontend changed under us fails
    /// <c>workspace_write_conflict</c> instead of overwriting silently. A before side
    /// that cannot be decoded or read honestly (binary, oversize) omits the diff and the
    /// hash, exactly like the local path's unreadable-before handling.</summary>
    private async ValueTask<WriteTextResult> ApplyBridgedContentAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceBridgeChannel channel,
        string uri,
        string content,
        byte[] bytes,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var logical = snapshot.ResolveLogical(uri, allowRoot: false);
        string? answeredText = null;
        long? beforeSize = null;
        var exists = true;
        try
        {
            answeredText = await channel.ReadTextAsync(logical.Segments, _maximumEditedFileBytes, cancellationToken)
                .ConfigureAwait(false);
            beforeSize = Encoding.UTF8.GetByteCount(answeredText);
        }
        catch (WorkspaceException exception) when (exception.Code == "workspace_path_not_found")
        {
            exists = false;
        }
        catch (WorkspaceException exception) when (
            exception.Code is "workspace_file_too_large" or "workspace_invalid_utf8")
        {
            answeredText = null;
        }

        var beforeBytes = answeredText is null ? null : EncodeUtf8(answeredText);
        if (beforeBytes is not null && beforeBytes.AsSpan().SequenceEqual(bytes))
            return new WriteTextResult(logical.Uri, "unchanged", beforeSize, bytes.Length, null);

        if (exists)
            await channel.EnsureCleanAsync(logical.Segments, cancellationToken).ConfigureAwait(false);

        await channel
            .WriteAsync(
                logical.Segments,
                content,
                answeredText is null ? null : WorkspaceBridgeChannel.ContentHash(answeredText),
                createExclusive: !exists,
                cancellationToken)
            .ConfigureAwait(false);

        var diff = exists && answeredText is null
            ? null
            : UnifiedDiff.Create(answeredText, content, logical.DisplayPath, _maximumDiffBytes, _maximumDiffLines);
        Changes.Record(arguments, snapshot, logical.Uri, logical.DisplayPath, logical.Segments,
            beforeBytes, bytes, diff, bridged: true, reversible: !exists || answeredText is not null);
        return new WriteTextResult(
            logical.Uri,
            exists ? "updated" : "created",
            beforeSize,
            bytes.Length,
            diff);
    }

    /// <summary>The bridged edit_text flow, extracted so the uncovered fallback can
    /// re-enter the local path unchanged. Throws <see cref="WorkspaceBridgeCoverageException" />
    /// from the first channel call — before anything mutated.</summary>
    private async ValueTask<EditTextResult> EditBridgedAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceBridgeChannel channel,
        string uri,
        string oldText,
        string newText,
        bool? replaceAll,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var logical = snapshot.ResolveLogical(uri, allowRoot: false);
        string answered;
        try
        {
            answered = await channel
                .ReadTextAsync(logical.Segments, _maximumEditedFileBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WorkspaceException exception) when (exception.Code == "workspace_invalid_utf8")
        {
            throw new WorkspaceException(
                "workspace_binary_file",
                "The file is not UTF-8 text, so edit_text cannot edit it.");
        }

        var bridgeBeforeBytes = EncodeUtf8(answered);
        var bridgeBefore = TryDecodeText(bridgeBeforeBytes, out var bridgeHadBom) ??
                           throw new WorkspaceException(
                               "workspace_binary_file",
                               "The file is not UTF-8 text, so edit_text cannot edit it.");

        var (bridgeSearch, bridgeReplacement) = MatchLineEndings(bridgeBefore, oldText, newText);
        var bridgeOccurrences = CountOccurrences(bridgeBefore, bridgeSearch);
        if (bridgeOccurrences == 0)
            throw new WorkspaceException(
                "workspace_edit_target_not_found",
                "oldText does not appear in the file. Read the file again and copy the exact text, " +
                "including indentation.");

        if (bridgeOccurrences > 1 && replaceAll is not true)
            throw new WorkspaceException(
                "workspace_edit_target_not_unique",
                $"oldText appears {bridgeOccurrences} times; pass replaceAll to replace every occurrence.");

        var bridgeAfter = bridgeBefore.Replace(bridgeSearch, bridgeReplacement);
        var bridgeWritten = bridgeHadBom ? bridgeAfter.Insert(0, "\uFEFF") : bridgeAfter;
        await channel.EnsureCleanAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
        await channel
            .WriteAsync(
                logical.Segments,
                bridgeWritten,
                WorkspaceBridgeChannel.ContentHash(answered),
                createExclusive: false,
                cancellationToken)
            .ConfigureAwait(false);

        var bridgeDiff = UnifiedDiff.Create(
            bridgeBefore,
            bridgeAfter,
            logical.DisplayPath,
            _maximumDiffBytes,
            _maximumDiffLines);
        var writtenBytes = EncodeUtf8(bridgeWritten);
        Changes.Record(arguments, snapshot, logical.Uri, logical.DisplayPath, logical.Segments,
            bridgeBeforeBytes, writtenBytes, bridgeDiff, bridged: true);
        return new EditTextResult(
            logical.Uri,
            bridgeOccurrences,
            bridgeBeforeBytes.Length,
            writtenBytes.Length,
            bridgeDiff ?? throw new InvalidOperationException("An exact text replacement must produce a diff."));
    }

    [Description("Replaces exact text inside one workspace UTF-8 text file.")]
    private async ValueTask<EditTextResult> EditTextAsync(
        [Description("The workspace://local URI of the file to edit.")]
        string uri,
        AIFunctionArguments arguments,
        [Description("The exact current text to replace, including indentation. Must appear exactly " +
                     "once unless replaceAll is true.")]
        string oldText,
        [Description("The replacement text.")] string newText,
        [Description("Replace every occurrence. Defaults to false.")]
        bool? replaceAll = null,
        CancellationToken cancellationToken = default)
    {
        GateInstructionSurface(WorkspaceRelativePath(uri), arguments);
        EnforceWritePolicy(uri, arguments);
        try
        {
            if (string.IsNullOrEmpty(uri))
                throw new WorkspaceException("workspace_invalid_arguments", "uri is required.");

            if (oldText.Length == 0)
                throw new WorkspaceException(
                    "workspace_invalid_arguments",
                    "oldText is required and cannot be empty.");

            if (string.Equals(oldText, newText, StringComparison.Ordinal))
                throw new WorkspaceException(
                    "workspace_invalid_arguments",
                    "newText must differ from oldText.");

            var snapshot = _workspaces.Resolve(ParseSession(arguments)).Capture();
            var editBridged = WorkspaceToolCalls.AcquireBridge(_bridge, arguments);
            if (editBridged is { } channel)
            {
                try
                {
                    return await EditBridgedAsync(snapshot, channel, uri, oldText, newText, replaceAll, arguments, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WorkspaceBridgeCoverageException)
                {
                    // Uncovered: the local channel serves the edit; nothing mutated.
                }
            }
            return await EditLocalAsync(snapshot, uri, oldText, newText, replaceAll, arguments, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            throw ToAgentToolException(exception);
        }
    }

    private async ValueTask<EditTextResult> EditLocalAsync(WorkspaceSnapshot snapshot, string uri, string oldText,
        string newText, bool? replaceAll, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var gate = DiskGate(snapshot.ToPhysicalPath(snapshot.ResolveLogical(uri, allowRoot: false).Segments));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = snapshot.Resolve(uri, false);
            if (!file.IsRegularFile)
                throw new WorkspaceException(
                    "workspace_not_regular_file",
                    "Workspace edit tools can edit only regular files.");

            if (new FileInfo(file.FullPath).Length > _maximumEditedFileBytes)
                throw new WorkspaceException(
                    "workspace_file_too_large",
                    $"edit_text edits files of at most {_maximumEditedFileBytes} bytes.");

            var bounded = await snapshot.ReadAsync(
                file.FullPath,
                file.Segments,
                _maximumEditedFileBytes,
                cancellationToken).ConfigureAwait(false);
            if (bounded.ExceededLimit)
                throw new WorkspaceException(
                    "workspace_file_too_large",
                    $"edit_text edits files of at most {_maximumEditedFileBytes} bytes.");

            var before = TryDecodeText(bounded.Bytes, out var hadByteOrderMark) ??
                         throw new WorkspaceException(
                             "workspace_binary_file",
                             "The file is not UTF-8 text, so edit_text cannot edit it.");

            var (search, replacement) = MatchLineEndings(before, oldText, newText);
            var occurrences = CountOccurrences(before, search);
            if (occurrences == 0)
                throw new WorkspaceException(
                    "workspace_edit_target_not_found",
                    "oldText does not appear in the file. Read the file again and copy the exact text, " +
                    "including indentation.");

            if (occurrences > 1 && replaceAll is not true)
                throw new WorkspaceException(
                    "workspace_edit_target_not_unique",
                    $"oldText appears {occurrences} times; pass replaceAll to replace every occurrence.");

            var after = before.Replace(search, replacement);
            var bytes = EncodeUtf8(hadByteOrderMark ? after.Insert(0, "\uFEFF") : after);
            await WriteFileAsync(snapshot, file.AsWriteTarget(), bytes, create: false, cancellationToken)
                .ConfigureAwait(false);

            var diff = UnifiedDiff.Create(
                before,
                after,
                WorkspaceSnapshot.ToDisplayPath(file.Segments),
                _maximumDiffBytes,
                _maximumDiffLines);
            Changes.Record(arguments, snapshot, file.Uri, WorkspaceSnapshot.ToDisplayPath(file.Segments),
                file.Segments, bounded.Bytes, bytes, diff);
            return new EditTextResult(file.Uri, occurrences, bounded.Bytes.Length, bytes.Length,
                diff ?? throw new InvalidOperationException("An exact text replacement must produce a diff."));
        }
        finally { gate.Release(); }
    }

    private SemaphoreSlim DiskGate(string physicalPath) =>
        _diskEdits[(StringComparer.OrdinalIgnoreCase.GetHashCode(physicalPath) & int.MaxValue) % _diskEdits.Length];

    internal async Task<WorkspaceChange> RevertAsync(AgentSessionId sessionId, Guid id, string expectedRevision,
        CancellationToken cancellationToken)
    {
        var initial = Changes.Find(sessionId, id) ??
            throw new WorkspaceException("workspace_change_not_found", "This file change is no longer retained.");
        if (!initial.CanRevert || initial.Reverted || initial.AfterRevision != expectedRevision)
            throw ReviewConflict();

        var gate = DiskGate(initial.PhysicalPath);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var change = Changes.Find(sessionId, id) ??
                throw new WorkspaceException("workspace_change_not_found", "This file change is no longer retained.");
            if (!change.CanRevert || change.Reverted || change.AfterRevision != expectedRevision)
                throw ReviewConflict();
            var workspace = _workspaces.Resolve(sessionId);
            var snapshot = workspace.Capture();
            var path = snapshot.ResolveLogical(change.Uri, allowRoot: false);
            if (snapshot.Version != change.WorkspaceVersion || snapshot.ToPhysicalPath(path.Segments) != change.PhysicalPath)
                throw ReviewConflict();
            _ = snapshot.ResolveWriteTarget(change.Uri);
            WorkspacePermissionSurface.EnforceInstructions(_acquirer, workspace, WorkspaceRelativePath(change.Uri) ?? "",
                sessionId, _instructionSurfaces);
            WorkspacePermissionSurface.Enforce(_acquirer, workspace, PermissionKind.Write,
                change.PhysicalPath, change.Path, sessionId);
            WorkspacePermissionSurface.Enforce(_acquirer, workspace, PermissionKind.Read,
                change.PhysicalPath, change.Path, sessionId);

            if (_bridge?.Acquire(sessionId.Value.ToString("N")) is { } channel)
            {
                try
                {
                    await channel.RestoreAsync(path.Segments, change.Before is { } before ? StrictUtf8.GetString(before) : null,
                        change.AfterRevision, cancellationToken).ConfigureAwait(false);
                    Changes.MarkReverted(change);
                    return change with { Reverted = true };
                }
                catch (WorkspaceBridgeCoverageException) { }
            }
            if (change.Bridged)
                throw new WorkspaceException("workspace_review_unavailable", "Reconnect the covering editor to restore this edit.");

            var target = snapshot.ResolveWriteTarget(change.Uri);
            byte[]? current = null;
            if (target.Exists)
            {
                var read = await snapshot.ReadAsync(target.FullPath, target.Segments,
                    Math.Max(_maximumEditedFileBytes, _maximumWriteBytes), cancellationToken).ConfigureAwait(false);
                if (read.ExceededLimit) throw ReviewConflict();
                current = read.Bytes;
            }
            if (WorkspaceChangeJournal.Revision(current) != change.AfterRevision) throw ReviewConflict();
            cancellationToken.ThrowIfCancellationRequested();
            if (change.Before is { } original)
            {
                if (!target.Exists) WorkspaceSnapshot.EnsureParentDirectories(target);
                await WriteFileAsync(snapshot, target, original, create: !target.Exists, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                snapshot.DeleteFile(target);
            }
            Changes.MarkReverted(change);
            return change with { Reverted = true };
        }
        finally { gate.Release(); }
    }

    private static WorkspaceException ReviewConflict() =>
        new("workspace_write_conflict", "The file or tracked revision changed. Refresh the review before restoring it.");

    /// <summary>Restores every file a run checkpoint captured, after validating the recorded
    /// after revision of all of them. A conflict in any file restores nothing; a write failure
    /// rolls already-restored files back to their pre-restore bytes.</summary>
    internal async Task<WorkspaceCheckpointReview> RestoreCheckpointAsync(
        AgentSessionId sessionId,
        Guid checkpointId,
        string expectedRevision,
        CancellationToken cancellationToken,
        Action? commit = null)
    {
        using var pin = Checkpoints.Pin(checkpointId);
        var review = Checkpoints.Read(checkpointId) ??
            throw new WorkspaceException("workspace_checkpoint_not_found",
                "This workspace checkpoint is no longer retained.");
        if (!string.Equals(review.Summary.Revision, expectedRevision, StringComparison.Ordinal))
            throw CheckpointConflict();
        if (!review.Summary.Complete || review.Summary.Restored || review.Files.Count == 0 ||
            review.Files.Any(static file => !file.CanRestore))
            throw CheckpointIncomplete();

        var workspace = _workspaces.Resolve(sessionId);
        var snapshot = workspace.Capture();
        var bridge = review.Files.Any(static file => file.Bridged)
            ? _bridge?.Acquire(sessionId.Value.ToString("N"))
            : null;
        if (review.Files.Any(static file => file.Bridged) && bridge is null)
            throw new WorkspaceException("workspace_review_unavailable",
                "Reconnect the covering editor to restore this checkpoint.");

        var maximumRead = Math.Max(_maximumEditedFileBytes, _maximumWriteBytes);
        var plans = new List<CheckpointPlan>(review.Files.Count);
        foreach (var file in review.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var logical = snapshot.ResolveLogical(file.Uri, allowRoot: false);
            var physical = snapshot.ToPhysicalPath(logical.Segments);
            if (!string.Equals(physical, file.PhysicalPath, StringComparison.Ordinal))
                throw CheckpointConflict();
            var relative = WorkspaceRelativePath(file.Uri) ?? "";
            WorkspacePermissionSurface.EnforceInstructions(_acquirer, workspace, relative, sessionId,
                _instructionSurfaces);
            WorkspacePermissionSurface.Enforce(_acquirer, workspace, PermissionKind.Write,
                physical, file.Path, sessionId);
            WorkspacePermissionSurface.Enforce(_acquirer, workspace, PermissionKind.Read,
                physical, file.Path, sessionId);

            var before = file.BeforeRevision == "missing" ? null : Checkpoints.ReadBeforeBytes(checkpointId, file);
            if (file.BeforeRevision != "missing" && before is null) throw CheckpointIncomplete();
            if (file.Bridged)
            {
                if (bridge is not { } channel)
                    throw new WorkspaceException("workspace_review_unavailable",
                        "Reconnect the covering editor to restore this checkpoint.");
                string? current;
                try
                {
                    current = await channel
                        .ReadTextAsync(logical.Segments, maximumRead, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WorkspaceException exception) when (exception.Code == "workspace_path_not_found")
                {
                    current = null;
                }

                var currentRevision = current is null ? "missing" : WorkspaceCheckpointStore.Revision(EncodeUtf8(current));
                if (!string.Equals(currentRevision, file.AfterRevision, StringComparison.Ordinal))
                    throw CheckpointConflict();
                string? beforeText = null;
                if (before is not null)
                {
                    try { beforeText = StrictUtf8.GetString(before); }
                    catch (DecoderFallbackException) { throw CheckpointIncomplete(); }
                }
                plans.Add(new CheckpointPlan(file, logical, null, before, null, beforeText, current, channel));
                continue;
            }

            var target = snapshot.ResolveWriteTarget(file.Uri);
            var currentBytes = await ReadCheckpointRevisionAsync(snapshot, target, file.AfterRevision,
                maximumRead, cancellationToken).ConfigureAwait(false);
            plans.Add(new CheckpointPlan(file, logical, target, before, currentBytes, null, null, null));
        }

        var gates = plans
            .Select(static plan => plan.Target)
            .OfType<WorkspaceWriteTarget>()
            .Select(target => DiskGate(target.FullPath))
            .Distinct()
            .OrderBy(gate => Array.IndexOf(_diskEdits, gate))
            .ToArray();
        var acquired = 0;
        try
        {
            foreach (var gate in gates)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired++;
            }

            for (var index = 0; index < plans.Count; index++)
            {
                var plan = plans[index];
                if (plan.Target is null) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var target = snapshot.ResolveWriteTarget(plan.File.Uri);
                if (!string.Equals(target.FullPath, plan.File.PhysicalPath, StringComparison.Ordinal))
                    throw CheckpointConflict();
                var current = await ReadCheckpointRevisionAsync(snapshot, target, plan.File.AfterRevision,
                    maximumRead, cancellationToken).ConfigureAwait(false);
                plans[index] = plan with { Target = target, CurrentBytes = current };
            }

            var written = new List<(CheckpointPlan Plan, bool Complete)>(plans.Count);
            try
            {
                foreach (var plan in plans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (plan.Bridge is { } channel)
                    {
                        await channel.RestoreAsync(plan.Logical.Segments, plan.BeforeText, plan.File.AfterRevision,
                            cancellationToken).ConfigureAwait(false);
                        written.Add((plan, true));
                    }
                    else if (plan.Before is { } before)
                    {
                        if (plan.Target is not { } target) throw CheckpointConflict();
                        if (!target.Exists) WorkspaceSnapshot.EnsureParentDirectories(target);
                        var writeIndex = written.Count;
                        await WriteFileAsync(snapshot, target, before, create: !target.Exists, cancellationToken,
                            () => written.Add((plan, false))).ConfigureAwait(false);
                        written[writeIndex] = (plan, true);
                    }
                    else if (plan.Target is { Exists: true } target)
                    {
                        snapshot.DeleteFile(target);
                        written.Add((plan, true));
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                commit?.Invoke();
            }
            catch (Exception failure)
            {
                try
                {
                    await RollBackCheckpointAsync(workspace, written, maximumRead).ConfigureAwait(false);
                }
                catch (Exception rollback)
                {
                    throw new WorkspaceException("workspace_checkpoint_restore_failed",
                        "Checkpoint restoration and rollback both failed.", new AggregateException(failure, rollback));
                }
                if (failure is WorkspaceException { Code: "workspace_write_conflict" }) throw CheckpointConflict();
                throw;
            }

            Changes.MarkRunReverted(review.Summary.SessionId, review.Summary.RunId);
            try { Checkpoints.MarkRestored(checkpointId); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  Microsoft.Data.Sqlite.SqliteException)
            {
                // The files are restored; a metadata write failure leaves the checkpoint
                // restorable only through the revision guard, which now fails closed.
            }
            return Checkpoints.Read(checkpointId) ?? review;
        }
        finally
        {
            for (var index = acquired - 1; index >= 0; index--)
                gates[index].Release();
        }
    }

    private static async Task<byte[]?> ReadCheckpointRevisionAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceWriteTarget target,
        string expectedRevision,
        int maximumRead,
        CancellationToken cancellationToken)
    {
        if (!target.Exists)
            return expectedRevision == "missing" ? null : throw CheckpointConflict();
        if (expectedRevision == "missing") throw CheckpointConflict();

        var read = await snapshot.ReadAsync(target.FullPath, target.Segments, maximumRead, cancellationToken)
            .ConfigureAwait(false);
        if (read.ExceededLimit ||
            !string.Equals(WorkspaceCheckpointStore.Revision(read.Bytes), expectedRevision, StringComparison.Ordinal))
            throw CheckpointConflict();
        return read.Bytes;
    }

    private static async Task RollBackCheckpointAsync(
        Workspace workspace,
        List<(CheckpointPlan Plan, bool Complete)> written,
        int maximumRead)
    {
        List<Exception> failures = [];
        for (var index = written.Count - 1; index >= 0; index--)
        {
            var (plan, complete) = written[index];
            try
            {
                if (plan.Bridge is { } channel)
                {
                    await channel.RestoreAsync(plan.Logical.Segments, plan.CurrentText,
                        plan.File.BeforeRevision, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                var current = workspace.Capture();
                var target = current.ResolveWriteTarget(plan.File.Uri);
                if (!string.Equals(target.FullPath, plan.File.PhysicalPath, StringComparison.Ordinal))
                    throw CheckpointConflict();
                if (complete)
                    await ReadCheckpointRevisionAsync(current, target, plan.File.BeforeRevision,
                        maximumRead, CancellationToken.None).ConfigureAwait(false);
                if (plan.CurrentBytes is { } bytes)
                {
                    if (!target.Exists) WorkspaceSnapshot.EnsureParentDirectories(target);
                    await WriteFileAsync(current, target, bytes, create: !target.Exists,
                        CancellationToken.None).ConfigureAwait(false);
                }
                else if (target.Exists)
                {
                    current.DeleteFile(target);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  WorkspaceException)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private static WorkspaceException CheckpointConflict() =>
        new("workspace_checkpoint_conflict",
            "A file changed after this checkpoint was captured. Refresh the checkpoint before restoring it.");

    private static WorkspaceException CheckpointIncomplete() =>
        new("workspace_checkpoint_incomplete",
            "This checkpoint is incomplete, already restored, or no longer has every before image.");

    private sealed record CheckpointPlan(
        WorkspaceCheckpointFile File,
        WorkspaceLogicalPath Logical,
        WorkspaceWriteTarget? Target,
        byte[]? Before,
        byte[]? CurrentBytes,
        string? BeforeText,
        string? CurrentText,
        WorkspaceBridgeChannel? Bridge);

    [Description("Applies an OpenAI apply_patch V4A patch document to workspace files.")]
    private async ValueTask<ApplyPatchResult> ApplyPatchAsync(
        [Description("The complete patch text, including the '*** Begin Patch' and '*** End Patch' sentinels.")]
        string patch,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        GatePatchSurface(patch, arguments);
        try
        {
            if (string.IsNullOrWhiteSpace(patch))
                throw new WorkspaceException("workspace_invalid_arguments", "patch is required.");

            var document = ApplyPatchParser.Parse(patch);
            var snapshot = _workspaces.Resolve(ParseSession(arguments)).Capture();
            var channel = WorkspaceToolCalls.AcquireBridge(_bridge, arguments);
            var files = ImmutableArray.CreateBuilder<ApplyPatchFileResult>(document.Files.Length);
            foreach (var change in document.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(await ApplyOnePatchFileAsync(snapshot, channel, change, arguments, cancellationToken).ConfigureAwait(false));
            }

            return new ApplyPatchResult(files.ToImmutable());
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            throw ToAgentToolException(exception);
        }
    }

    /// <summary>Applies one parsed file operation. Failures propagate as typed
    /// tool errors after earlier operations in the patch have been applied;
    /// like the reference harnesses, applied files are not rolled back.</summary>
    private async ValueTask<ApplyPatchFileResult> ApplyFileChangeAsync(
        WorkspaceSnapshot snapshot,
        ApplyPatchFileChange change,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        switch (change.Kind)
        {
            case "create_file":
            {
                var target = snapshot.ResolveWriteTarget(ToWorkspaceUri(change.Path));
                if (target.Exists)
                    throw new WorkspaceException(
                        "workspace_path_exists",
                        $"The patch creates '{change.Path}', but that file already exists.");

                WorkspaceSnapshot.EnsureParentDirectories(target);
                var bytes = EncodeUtf8(change.Diff ?? "");
                await WriteFileAsync(snapshot, target, bytes, create: true, cancellationToken)
                    .ConfigureAwait(false);
                var diff = UnifiedDiff.Create(null, change.Diff ?? "", target.DisplayPath, _maximumDiffBytes, _maximumDiffLines);
                Changes.Record(arguments, snapshot, target.Uri, target.DisplayPath, target.Segments, null, bytes, diff);
                return new ApplyPatchFileResult(
                    target.DisplayPath,
                    "created",
                    null,
                    diff);
            }
            case "update_file":
            {
                if (change.Changes.Length == 0)
                    throw new WorkspaceException(
                        "workspace_patch_invalid",
                        $"The update for '{change.Path}' contains no change sections.");

                var file = snapshot.Resolve(ToWorkspaceUri(change.Path), allowRoot: false);
                if (!file.IsRegularFile)
                    throw new WorkspaceException(
                        "workspace_not_regular_file",
                        "Workspace edit tools can edit only regular files.");

                if (new FileInfo(file.FullPath).Length > _maximumEditedFileBytes)
                    throw new WorkspaceException(
                        "workspace_file_too_large",
                        $"edit tools edit files of at most {_maximumEditedFileBytes} bytes.");

                var bounded = await snapshot.ReadAsync(file.FullPath, file.Segments, _maximumEditedFileBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (bounded.ExceededLimit)
                    throw new WorkspaceException(
                        "workspace_file_too_large",
                        $"edit tools edit files of at most {_maximumEditedFileBytes} bytes.");

                var before = TryDecodeText(bounded.Bytes, out var hadByteOrderMark) ??
                             throw new WorkspaceException(
                                 "workspace_binary_file",
                                 $"The file '{change.Path}' is not UTF-8 text, so the patch cannot update it.");

                var after = ApplyChangeSections(before, change.Path, change.Changes);
                if (string.Equals(before, after, StringComparison.Ordinal))
                    return new ApplyPatchFileResult(WorkspaceSnapshot.ToDisplayPath(file.Segments), "unchanged", null, null);

                var bytes = EncodeUtf8(hadByteOrderMark ? after.Insert(0, "\uFEFF") : after);
                if (change.MoveToPath is { } moveTo)
                {
                    var moved = snapshot.ResolveWriteTarget(ToWorkspaceUri(moveTo));
                    if (moved.Exists)
                        throw new WorkspaceException(
                            "workspace_path_exists",
                            $"The patch moves '{change.Path}' to '{moveTo}', but that file already exists.");

                    WorkspaceSnapshot.EnsureParentDirectories(moved);
                    await WriteFileAsync(snapshot, moved, bytes, create: true, cancellationToken)
                        .ConfigureAwait(false);
                    snapshot.DeleteFile(file.AsWriteTarget());
                    return new ApplyPatchFileResult(
                        moved.DisplayPath,
                        "created",
                        WorkspaceSnapshot.ToDisplayPath(file.Segments),
                        UnifiedDiff.Create(before, after, moved.DisplayPath, _maximumDiffBytes, _maximumDiffLines));
                }

                await WriteFileAsync(snapshot, file.AsWriteTarget(), bytes, create: false, cancellationToken)
                    .ConfigureAwait(false);
                var path = WorkspaceSnapshot.ToDisplayPath(file.Segments);
                var diff = UnifiedDiff.Create(before, after, path, _maximumDiffBytes, _maximumDiffLines);
                Changes.Record(arguments, snapshot, file.Uri, path, file.Segments, bounded.Bytes, bytes, diff);
                return new ApplyPatchFileResult(
                    path,
                    "updated",
                    null,
                    diff);
            }
            case "delete_file":
            {
                var file = snapshot.Resolve(ToWorkspaceUri(change.Path), allowRoot: false);
                if (!file.IsRegularFile)
                    throw new WorkspaceException(
                        "workspace_not_regular_file",
                        "Workspace edit tools can delete only regular files.");

                var beforeText = await TryReadBeforeAsync(snapshot, file, cancellationToken).ConfigureAwait(false);
                snapshot.DeleteFile(file.AsWriteTarget());
                return new ApplyPatchFileResult(
                    WorkspaceSnapshot.ToDisplayPath(file.Segments),
                    "deleted",
                    null,
                    UnifiedDiff.Create(beforeText, "", WorkspaceSnapshot.ToDisplayPath(file.Segments), _maximumDiffBytes, _maximumDiffLines));
            }
            default:
                throw new WorkspaceException(
                    "workspace_patch_invalid",
                    $"Unsupported patch operation '{change.Kind}'.");
        }
    }

    /// <summary>Routes one patch file through the bridge when acquired; a file the
    /// authority does not cover (the coverage ruling) is served by the local path for
    /// that file only — patch files are independent, and mixed bridged/local files in
    /// one patch keep the same per-file semantics either way.</summary>
    private async ValueTask<ApplyPatchFileResult> ApplyOnePatchFileAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceBridgeChannel? channel,
        ApplyPatchFileChange change,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        if (channel is { } bridged)
        {
            try
            {
                return await ApplyBridgedFileChangeAsync(snapshot, bridged, change, arguments, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WorkspaceBridgeCoverageException)
            {
            }
        }

        var logical = snapshot.ResolveLogical(ToWorkspaceUri(change.Path), allowRoot: false);
        var sourceGate = DiskGate(snapshot.ToPhysicalPath(logical.Segments));
        var destinationGate = sourceGate;
        if (change.MoveToPath is { } destination)
        {
            var destinationPath = snapshot.ResolveLogical(ToWorkspaceUri(destination), allowRoot: false);
            destinationGate = DiskGate(snapshot.ToPhysicalPath(destinationPath.Segments));
        }
        if (Array.IndexOf(_diskEdits, sourceGate) > Array.IndexOf(_diskEdits, destinationGate))
            (sourceGate, destinationGate) = (destinationGate, sourceGate);
        await sourceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (destinationGate == sourceGate)
                return await ApplyFileChangeAsync(snapshot, change, arguments, cancellationToken).ConfigureAwait(false);
            await destinationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await ApplyFileChangeAsync(snapshot, change, arguments, cancellationToken).ConfigureAwait(false); }
            finally { destinationGate.Release(); }
        }
        finally { sourceGate.Release(); }
    }

    /// <summary>Applies one parsed file operation through the IDE bridge (ADR 0042
    /// decision 12): reads answer the channel's authoritative text state, updates and
    /// deletes run the dirty gate and carry the before-text hash, and creates are
    /// exclusive so an existing target fails <c>workspace_path_exists</c> exactly like
    /// the local exclusive create. Same per-file semantics as the local sibling:
    /// failures propagate after earlier operations applied, without rollback.</summary>
    private async ValueTask<ApplyPatchFileResult> ApplyBridgedFileChangeAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceBridgeChannel channel,
        ApplyPatchFileChange change,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        switch (change.Kind)
        {
            case "create_file":
            {
                var logical = snapshot.ResolveLogical(ToWorkspaceUri(change.Path), allowRoot: false);
                await channel
                    .WriteAsync(logical.Segments, change.Diff ?? "", null, createExclusive: true, cancellationToken)
                    .ConfigureAwait(false);
                var diff = UnifiedDiff.Create(null, change.Diff ?? "", logical.DisplayPath, _maximumDiffBytes, _maximumDiffLines);
                Changes.Record(arguments, snapshot, logical.Uri, logical.DisplayPath, logical.Segments,
                    null, EncodeUtf8(change.Diff ?? ""), diff, bridged: true);
                return new ApplyPatchFileResult(
                    logical.DisplayPath,
                    "created",
                    null,
                    diff);
            }
            case "update_file":
            {
                if (change.Changes.Length == 0)
                    throw new WorkspaceException(
                        "workspace_patch_invalid",
                        $"The update for '{change.Path}' contains no change sections.");

                var logical = snapshot.ResolveLogical(ToWorkspaceUri(change.Path), allowRoot: false);
                string answered;
                try
                {
                    answered = await channel
                        .ReadTextAsync(logical.Segments, _maximumEditedFileBytes, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WorkspaceException exception) when (exception.Code == "workspace_invalid_utf8")
                {
                    throw new WorkspaceException(
                        "workspace_binary_file",
                        $"The file '{change.Path}' is not UTF-8 text, so the patch cannot update it.");
                }

                var before = TryDecodeText(EncodeUtf8(answered), out var hadByteOrderMark) ??
                             throw new WorkspaceException(
                                 "workspace_binary_file",
                                 $"The file '{change.Path}' is not UTF-8 text, so the patch cannot update it.");

                var after = ApplyChangeSections(before, change.Path, change.Changes);
                if (string.Equals(before, after, StringComparison.Ordinal))
                    return new ApplyPatchFileResult(logical.DisplayPath, "unchanged", null, null);

                var written = hadByteOrderMark ? after.Insert(0, "\uFEFF") : after;
                if (change.MoveToPath is { } moveTo)
                {
                    var moved = snapshot.ResolveLogical(ToWorkspaceUri(moveTo), allowRoot: false);
                    await channel
                        .WriteAsync(moved.Segments, written, null, createExclusive: true, cancellationToken)
                        .ConfigureAwait(false);
                    await channel.EnsureCleanAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
                    await channel.DeleteAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
                    return new ApplyPatchFileResult(
                        moved.DisplayPath,
                        "created",
                        logical.DisplayPath,
                        UnifiedDiff.Create(before, after, moved.DisplayPath, _maximumDiffBytes, _maximumDiffLines));
                }

                await channel.EnsureCleanAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
                await channel
                    .WriteAsync(
                        logical.Segments,
                        written,
                        WorkspaceBridgeChannel.ContentHash(answered),
                        createExclusive: false,
                        cancellationToken)
                    .ConfigureAwait(false);
                var diff = UnifiedDiff.Create(before, after, logical.DisplayPath, _maximumDiffBytes, _maximumDiffLines);
                Changes.Record(arguments, snapshot, logical.Uri, logical.DisplayPath, logical.Segments,
                    EncodeUtf8(answered), EncodeUtf8(written), diff, bridged: true);
                return new ApplyPatchFileResult(
                    logical.DisplayPath,
                    "updated",
                    null,
                    diff);
            }
            case "delete_file":
            {
                var logical = snapshot.ResolveLogical(ToWorkspaceUri(change.Path), allowRoot: false);
                string? beforeText;
                try
                {
                    beforeText = await channel
                        .ReadTextAsync(logical.Segments, _maximumEditedFileBytes, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WorkspaceException exception) when (
                    exception.Code is "workspace_path_not_found" or "workspace_file_too_large" or
                        "workspace_invalid_utf8")
                {
                    beforeText = null;
                }

                await channel.EnsureCleanAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
                await channel.DeleteAsync(logical.Segments, cancellationToken).ConfigureAwait(false);
                return new ApplyPatchFileResult(
                    logical.DisplayPath,
                    "deleted",
                    null,
                    UnifiedDiff.Create(beforeText, "", logical.DisplayPath, _maximumDiffBytes, _maximumDiffLines));
            }
            default:
                throw new WorkspaceException(
                    "workspace_patch_invalid",
                    $"Unsupported patch operation '{change.Kind}'.");
        }
    }

    /// <summary>Locates and applies each change section against the current
    /// file lines. With an anchor, the pattern must start on the line after
    /// the anchor (or insert there when the section has no removed lines);
    /// without one, the pattern's first occurrence at or after the previous
    /// section's end is used. The seek cursor stays within the current line
    /// list after each replacement. Line comparison ignores carriage returns.</summary>
    private static string ApplyChangeSections(
        string before,
        string displayPath,
        ImmutableArray<ApplyPatchChangeSection> sections)
    {
        var crlf = before.Contains('\r');
        var lines = SplitContentLines(before);
        var seek = 0;
        foreach (var section in sections)
        {
            int position;
            if (section.Anchor is { } anchor)
            {
                var anchorIndex = FindLine(lines, seek, anchor);
                if (anchorIndex < 0)
                    throw ContextNotFound(displayPath, anchor);

                position = anchorIndex + 1;
                if (section.OldLines.Length > 0 && !MatchAt(lines, position, section.OldLines))
                    throw ContextNotFound(displayPath, anchor);
            }
            else
            {
                position = FindPattern(lines, seek, section.OldLines);
                if (position < 0)
                    throw ContextNotFound(displayPath, section.OldLines.IsEmpty ? "@@" : section.OldLines[0]);
            }

            // Pure-insertion sections have no removed lines; anything else
            // replaces the matched pattern run.
            if (section.OldLines.Length > 0)
                lines.RemoveRange(position, section.OldLines.Length);

            lines.InsertRange(position, section.NewLines);
            seek = position + section.NewLines.Length;
        }

        var body = string.Join(crlf ? "\r\n" : "\n", lines);
        var trailing = EndsWithNewline(before) ? crlf ? "\r\n" : "\n" : "";
        return body + trailing;

        static bool EndsWithNewline(string text)
        {
            return text.Length > 0 && (text.EndsWith('\n') || text.EndsWith('\r'));
        }
    }

    private static List<string> SplitContentLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            if (newline < 0)
            {
                lines.Add(text[start..].TrimEnd('\r'));
                return lines;
            }

            lines.Add(text[start..newline].TrimEnd('\r'));
            start = newline + 1;
        }

        return lines;
    }

    private static int FindLine(List<string> lines, int start, string value)
    {
        for (var index = start; index < lines.Count; index++)
            if (string.Equals(lines[index], value, StringComparison.Ordinal))
                return index;

        return -1;
    }

    private static bool MatchAt(List<string> lines, int position, ImmutableArray<string> pattern)
    {
        if (position + pattern.Length > lines.Count) return false;

        for (var index = 0; index < pattern.Length; index++)
            if (!string.Equals(lines[position + index], pattern[index], StringComparison.Ordinal))
                return false;

        return true;
    }

    private static int FindPattern(List<string> lines, int start, ImmutableArray<string> pattern)
    {
        if (pattern.Length == 0) return start;

        for (var index = start; index + pattern.Length <= lines.Count; index++)
            if (MatchAt(lines, index, pattern))
                return index;

        return -1;
    }

    private static WorkspaceException ContextNotFound(string path, string hint)
    {
        return new WorkspaceException(
            "workspace_patch_context_not_found",
            $"Invalid context in '{path}': the section beginning '@@ {hint.Trim()}' does not match the file. " +
            "Read the file again and include more surrounding context lines.");
    }

    /// <summary>Converts a patch-relative POSIX path into a workspace URI.
    /// Absolute paths and escapes fail later with the workspace's typed
    /// URI errors.</summary>
    private void GatePatchSurface(string patch, AIFunctionArguments arguments)
    {
        var document = ApplyPatchParser.Parse(patch);
        foreach (var change in document.Files)
        {
            var uri = ToWorkspaceUri(change.Path);
            GateInstructionSurface(WorkspaceRelativePath(uri), arguments);
            EnforceWritePolicy(uri, arguments);
        }
    }

    /// <summary>Extracts the workspace-relative path (forward slashes, no leading
    /// separator) from a workspace://local URI, or null when the URI names no local path.</summary>
    private static string? WorkspaceRelativePath(string uri)
    {
        const string localPrefix = "workspace://local/";
        return uri.StartsWith(localPrefix, StringComparison.Ordinal)
            ? uri[localPrefix.Length..]
            : null;
    }

    private static string ToWorkspaceUri(string relativePath)
    {
        var trimmed = relativePath.Trim().TrimStart('/');
        if (trimmed.Length == 0)
            throw new WorkspaceException(
                "workspace_patch_invalid",
                "Patch paths must name a file inside the workspace.");

        var builder = new StringBuilder("workspace://local");
        foreach (var segment in trimmed.Split('/'))
        {
            builder.Append('/').Append(Uri.EscapeDataString(segment));
        }

        return builder.ToString();
    }

    /// <summary>Encodes content strictly, surfacing unpaired surrogates as the
    /// typed invalid-UTF-8 failure.</summary>
    private static byte[] EncodeUtf8(string content)
    {
        try
        {
            return StrictUtf8.GetBytes(content);
        }
        catch (EncoderFallbackException exception)
        {
            throw new WorkspaceException(
                "workspace_invalid_utf8",
                "The content is not valid UTF-8 text.",
                exception);
        }
    }

    /// <summary>Reads an existing file as text for diff purposes, or null when
    /// it is binary or grew past the edit bound between the length check and
    /// the read (the caller then omits the diff).</summary>
    private async Task<string?> TryReadBeforeAsync(
        WorkspaceSnapshot snapshot,
        WorkspacePath path,
        CancellationToken cancellationToken)
    {
        if (new FileInfo(path.FullPath).Length > _maximumEditedFileBytes) return null;

        var bounded = await snapshot.ReadAsync(
                path.FullPath,
                path.Segments,
                _maximumEditedFileBytes,
                cancellationToken)
            .ConfigureAwait(false);
        if (bounded.ExceededLimit) return null;

        return TryDecodeText(bounded.Bytes, out _);
    }

    /// <summary>Decodes file bytes as editable text, or null when the file is
    /// binary (decoder failure or control characters beyond line structure).
    /// Byte order marks are stripped and reported so writes can preserve them
    /// while diffs stay on the visible text.</summary>
    private static string? TryDecodeText(byte[] bytes, out bool hadByteOrderMark)
    {
        hadByteOrderMark = false;
        string content;
        try
        {
            content = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (content.Length > 0 && content[0] == '\uFEFF')
        {
            hadByteOrderMark = true;
            content = content[1..];
        }

        if (content.Any(static character =>
                char.IsControl(character) && character is not '\t' and not '\n' and not '\r'))
            return null;

        return content;
    }

    /// <summary>read_text normalizes CRLF away, so models quote LF-only text
    /// even when the file uses CRLF. When the literal target is absent and the
    /// file contains carriage returns, retry the match with the file's line
    /// endings applied to both sides.</summary>
    private static (string Search, string Replacement) MatchLineEndings(string content, string oldText, string newText)
    {
        if (oldText.IndexOf('\n') < 0 || !content.Contains('\r')) return (oldText, newText);

        var crlfSearch = oldText.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (content.IndexOf(crlfSearch, StringComparison.Ordinal) < 0) return (oldText, newText);

        var crlfReplacement = newText.Replace("\r\n", "\n").Replace("\n", "\r\n");
        return (crlfSearch, crlfReplacement);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var offset = 0;
        while (offset <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, offset, StringComparison.Ordinal);
            if (index < 0) break;

            count++;
            offset = index + value.Length;
        }

        return count;
    }

    private static async Task WriteFileAsync(
        WorkspaceSnapshot snapshot,
        WorkspaceWriteTarget target,
        byte[] bytes,
        bool create,
        CancellationToken cancellationToken,
        Action? opened = null)
    {
        var stream = snapshot.OpenWrite(target, create);
        await using (stream.ConfigureAwait(false))
        {
            opened?.Invoke();
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsRecoverable(Exception exception)
    {
        return exception is WorkspaceException or UnauthorizedAccessException or IOException;
    }

    private static AgentToolException ToAgentToolException(Exception exception)
    {
        return exception switch
        {
            WorkspaceException workspaceException =>
                new AgentToolException(workspaceException.Code, workspaceException.Message),
            FileNotFoundException or DirectoryNotFoundException => new AgentToolException(
                "workspace_path_not_found",
                "The workspace URI does not identify an existing path."),
            UnauthorizedAccessException => new AgentToolException(
                "workspace_access_denied",
                "The operating system denied access to the requested workspace path."),
            IOException => new AgentToolException(
                "workspace_io_error",
                "The workspace operation could not be completed because of an I/O error."),
            _ => throw new ArgumentOutOfRangeException(nameof(exception), exception, null)
        };
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(WriteTextResult))]
[JsonSerializable(typeof(EditTextResult))]
[JsonSerializable(typeof(ApplyPatchResult))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class WorkspaceEditJsonSerializerContext : JsonSerializerContext;

internal sealed record WriteTextResult(
    string Uri,
    string Operation,
    long? BeforeBytes,
    long AfterBytes,
    WorkspaceEditDiff? Diff);

internal sealed record EditTextResult(
    string Uri,
    int Replacements,
    long BeforeBytes,
    long AfterBytes,
    WorkspaceEditDiff Diff);

/// <summary>The ordered per-file outcomes of one apply_patch call.</summary>
internal sealed record ApplyPatchResult(
    ImmutableArray<ApplyPatchFileResult> Files);

/// <summary>One file's outcome: the workspace-relative display path, the
/// applied operation, and the bounded diff it produced.</summary>
internal sealed record ApplyPatchFileResult(
    string Path,
    string Operation,
    string? MovedFrom,
    WorkspaceEditDiff? Diff);
