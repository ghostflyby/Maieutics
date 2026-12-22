using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Frontend;

/// <summary>Protocol-level constants shared by the frontend host and its tests.</summary>
internal static class FrontendProtocol
{
    /// <summary>Frontend protocol version implemented by this executable.</summary>
    public const int Version = 1;
}

/// <summary>Identifies the executable's capabilities to a frontend.</summary>
internal sealed record FrontendCapabilities(
    [property: JsonPropertyName("protocolVersion")]
    int ProtocolVersion,
    [property: JsonPropertyName("serverVersion")]
    string ServerVersion,
    [property: JsonPropertyName("session")]
    FrontendSessionInfo Session,
    [property: JsonPropertyName("workspaceRoot")]
    string? WorkspaceRoot = null,
    [property: JsonPropertyName("comm")] FrontendCommCapability? Comm = null,
    [property: JsonPropertyName("ui")] FrontendUiCapability? Ui = null,
    [property: JsonPropertyName("multiSession")]
    bool? MultiSession = null,
    [property: JsonPropertyName("rendering")] FrontendRenderingCapability? Rendering = null,
    FrontendConversationCapability? ConversationView = null,
    FrontendInputRequestsCapability? InputRequests = null,
    FrontendOutputMediaCapability? OutputMedia = null,
    FrontendInputMediaCapability? InputMedia = null,
    FrontendStructuredInputCapability? StructuredInput = null,
    FrontendSessionProfileCapability? SessionProfile = null,
    FrontendHistoryCapability? History = null,
    FrontendManagementCapability? Management = null,
    FrontendContextCapability? Context = null,
    FrontendMemoryCapability? Memory = null,
    FrontendTerminalCapability? Terminal = null,
    FrontendProvidersCapability? Providers = null,
    FrontendWorkspaceOwnershipCapability? WorkspaceOwnership = null);

/// <summary>Advertises optional editor workspace ownership on sessions.</summary>
internal sealed record FrontendWorkspaceOwnershipCapability(int Version);

/// <summary>Advertises the provider and profile configuration management endpoints.</summary>
internal sealed record FrontendProvidersCapability(int Version);

/// <summary>Advertises the session-owned terminal view surface: list, streaming screen
/// frames, input, interrupt, and resize.</summary>
internal sealed record FrontendTerminalCapability(int Version, bool Resize = true, bool Close = true, bool Scrollback = true);

/// <summary>One terminal session owned by the addressed Agent session.</summary>
internal sealed record FrontendTerminalInfo(string SessionId, string State, string Kind, int? ExitCode);

/// <summary>The terminal list of one addressed session.</summary>
internal sealed record FrontendTerminalList(FrontendTerminalInfo[] Terminals);

/// <summary>The cursor address and content window of a terminal frame.</summary>
internal sealed record FrontendTerminalCursor(int Row, int Column, bool Visible, string Style, bool Blink,
    string Left, string Right, bool Unambiguous);

/// <summary>One screen row carried by a terminal view frame.</summary>
internal sealed record FrontendTerminalRow(int Row, string Text);

/// <summary>A bounded terminal view frame. <c>type</c> is <c>terminal.snapshot</c> for the
/// first frame of a connection, <c>terminal.frame</c> for later redraws, and
/// <c>terminal.closed</c> for the final screen and exit result. A reconnect receives a new
/// bounded full snapshot.</summary>
internal sealed record FrontendTerminalFrame(string Type, string SessionId, string State, int? ExitCode,
    long Version, int Columns, int Rows, FrontendTerminalCursor Cursor, bool AlternateBuffer,
    FrontendTerminalRow[] Lines, bool Full, bool Truncated, int OmittedCharacters);

/// <summary>The bounded lines that scrolled out of the current terminal screen.</summary>
internal sealed record FrontendTerminalScrollback(string[] Lines);

/// <summary>Viewer input for one terminal session; the text is written verbatim as UTF-8.</summary>
internal sealed record FrontendTerminalInputRequest([property: JsonRequired] string? Text)
{
    /// <summary>The bounded input budget for one viewer write.</summary>
    internal const int MaximumTextCharacters = 16 * 1024;
}

/// <summary>A viewer resize request for one terminal session. The new size is applied to the
/// child's pseudo-terminal and to the emulator, so the next frame redraws at that size.</summary>
internal sealed record FrontendTerminalResizeRequest(
    [property: JsonRequired] int Columns,
    [property: JsonRequired] int Rows)
{
    /// <summary>The bounded width one viewer resize may request, in character cells.</summary>
    internal const int MaximumColumns = 500;

    /// <summary>The bounded height one viewer resize may request, in character cells.</summary>
    internal const int MaximumRows = 500;
}


internal sealed record FrontendManagementCapability(int Version, bool CheckpointFork = true);

internal sealed record FrontendManagementSnapshot(long ConfigurationVersion, string ReloadOutcome, long ReloadAttempt,
    FrontendSessionProfile Profile, string WorkspaceRoot, FrontendProject[] Projects, FrontendMcpStatus[] Mcp,
    FrontendPermissionStatus[] Permissions, string PluginHostState, FrontendPluginStatus[] Plugins,
    FrontendSandboxStatus? Sandbox = null, FrontendPromptOrchestration? Prompts = null,
    FrontendSubagentProfile[]? SubagentProfiles = null);

internal sealed record FrontendSubagentProfile(
    string Name,
    string Source,
    bool IsBuiltIn,
    bool Enabled);
internal sealed record FrontendSandboxStatus(string Mode, bool LauncherAvailable, string? Launcher, string Detail)
{
    public string? ReadMode { get; init; }
    public string[] WritableRoots { get; init; } = [];
    public string[] ProtectedReadPaths { get; init; } = [];
}

/// <summary>The registered prompt contributor catalog and the addressed session's latest
/// composition report.</summary>
internal sealed record FrontendPromptOrchestration(
    FrontendPromptContributor[] Contributors,
    FrontendPromptReport? LatestReport = null);

internal sealed record FrontendPromptContributor(
    string Id,
    string Source,
    string SourceKind,
    string Phase,
    int Priority,
    bool Enabled,
    int? MaxCharacters = null);

internal sealed record FrontendPromptReport(
    DateTimeOffset ComposedAt,
    string RunKind,
    int BaseCharacters,
    int TotalCharacters,
    int MaxInstructionCharacters,
    FrontendPromptEntryReport[] Entries);

internal sealed record FrontendPromptEntryReport(
    string Id,
    string Source,
    string Name,
    string SourceKind,
    string Phase,
    int EffectivePriority,
    string Status,
    string? Reason,
    int Characters,
    bool Truncated);

/// <summary>The effective permission report for one session: the active preset, its provenance,
/// and every effective rule with the layers that contributed each pattern.</summary>
internal sealed record FrontendPermissionReport(string SessionId, string Preset, string ConfiguredPreset,
    bool PresetOverridden, bool HasSessionOverride, FrontendPermissionRule[] Rules);

internal sealed record FrontendPermissionRule(string Kind, bool AllowAll, bool DenyAll,
    FrontendPermissionPattern[] Allow, FrontendPermissionPattern[] Deny);

internal sealed record FrontendPermissionPattern(string Pattern, string[] Sources);

/// <summary>One PUT body: switch the process preset (or reset it) and edit the addressed
/// session's override layer in one atomic operation.</summary>
internal sealed record FrontendPermissionUpdateRequest(string? Preset = null, bool ResetPreset = false,
    FrontendPermissionSessionUpdate? Session = null);

internal sealed record FrontendPermissionSessionUpdate(bool Clear = false,
    FrontendPermissionPatternInput[]? Allow = null, FrontendPermissionPatternInput[]? Deny = null,
    FrontendPermissionPatternInput[]? RemoveAllow = null, FrontendPermissionPatternInput[]? RemoveDeny = null);

internal sealed record FrontendPermissionPatternInput(string Kind, string Pattern);

internal sealed record FrontendApprovalList(FrontendApproval[] Approvals);

internal sealed record FrontendApproval(string Id, string Tool, FrontendApprovalClassification? Classification,
    FrontendApprovalScope? Scope);

internal sealed record FrontendApprovalClassification(bool ReadOnly, bool Destructive);

internal sealed record FrontendApprovalScope(string Kind, string Value);
internal sealed record FrontendProject(string Name, string Path, string State);
internal sealed record FrontendMcpStatus(string Id, string Transport, string State, int AvailableTools, int TotalTools);
internal sealed record FrontendPermissionStatus(string Kind, bool AllowAll, bool DenyAll, int Allows, int Denies);
internal sealed record FrontendPluginStatus(string Id, string Name, string State, int Workers,
    JsonElement? SettingsSchema = null, JsonElement? Settings = null);
internal sealed record FrontendDeclarationItem(string Kind, string Name, string? Value);
internal sealed record FrontendPluginDeclaration(string Id, string Name, string State, string Fingerprint,
    string? ApprovedFingerprint, FrontendDeclarationItem[] Proposed, FrontendDeclarationItem[]? Approved);
internal sealed record FrontendPluginApprovalRequest([property: JsonRequired] string Fingerprint);
internal sealed record FrontendPluginEnabledRequest([property: JsonRequired] bool Enabled);
internal sealed record FrontendFileChange(string Id, string RunId, string Path, string BeforeRevision,
    string AfterRevision, bool CanRevert, bool Reverted);
internal sealed record FrontendFileReview(FrontendFileChange File, string? Diff, bool DiffTruncated,
    string BeforePreview, string AfterPreview, bool PreviewTruncated);
internal sealed record FrontendFileRevertRequest([property: JsonRequired] string ExpectedRevision);

/// <summary>A run checkpoint summary: the affected file set and whether restore is safe.</summary>
internal sealed record FrontendCheckpointSummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("runId")] string RunId,
    [property: JsonPropertyName("createdAt")] string CreatedAt,
    [property: JsonPropertyName("complete")] bool Complete,
    [property: JsonPropertyName("incompleteReason")]
    string? IncompleteReason,
    [property: JsonPropertyName("fileCount")] int FileCount,
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("restored")] bool Restored,
    [property: JsonPropertyName("revision")] string Revision);

/// <summary>One file inside a checkpoint's bounded diff review.</summary>
internal sealed record FrontendCheckpointFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("beforeRevision")]
    string BeforeRevision,
    [property: JsonPropertyName("afterRevision")]
    string AfterRevision,
    [property: JsonPropertyName("canRestore")] bool CanRestore,
    [property: JsonPropertyName("diff")] string? Diff = null,
    [property: JsonPropertyName("diffTruncated")]
    bool DiffTruncated = false,
    [property: JsonPropertyName("beforePreview")]
    string BeforePreview = "",
    [property: JsonPropertyName("afterPreview")]
    string AfterPreview = "",
    [property: JsonPropertyName("previewTruncated")]
    bool PreviewTruncated = false);

/// <summary>A checkpoint's whole diff plus the repositories its files live in.</summary>
internal sealed record FrontendCheckpointReview(
    [property: JsonPropertyName("checkpoint")]
    FrontendCheckpointSummary Checkpoint,
    [property: JsonPropertyName("files")]
    FrontendCheckpointFile[] Files,
    [property: JsonPropertyName("git")] FrontendGitStatus? Git = null);

internal sealed record FrontendCheckpointRestoreRequest([property: JsonRequired] string ExpectedRevision);

/// <summary>The restored checkpoint and the post-restore repository status.</summary>
internal sealed record FrontendCheckpointRestoreResponse(
    [property: JsonPropertyName("checkpoint")]
    FrontendCheckpointSummary Checkpoint,
    [property: JsonPropertyName("git")] FrontendGitStatus? Git = null);

/// <summary>One affected path's porcelain-v2 status.</summary>
internal sealed record FrontendGitPath(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("staged")] bool Staged,
    [property: JsonPropertyName("unstaged")] bool Unstaged,
    [property: JsonPropertyName("untracked")] bool Untracked,
    [property: JsonPropertyName("conflicted")] bool Conflicted);

/// <summary>One repository's cleanliness and affected paths.</summary>
internal sealed record FrontendGitRepository(
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("clean")] bool Clean,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("ahead")] int? Ahead,
    [property: JsonPropertyName("behind")] int? Behind,
    [property: JsonPropertyName("affected")]
    FrontendGitPath[] Affected);

/// <summary>The read-only Git status surface for a session's workspace.</summary>
internal sealed record FrontendGitStatus(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("repositories")]
    FrontendGitRepository[] Repositories);

internal sealed record FrontendHistoryCapability(int Version);

/// <summary>Advertises context-window usage reporting and typed history lifecycle frames.</summary>
internal sealed record FrontendContextCapability(int Version);

/// <summary>Advertises the user- and project-scoped persistent memory inspector.</summary>
internal sealed record FrontendMemoryCapability(int Version);

/// <summary>One persistent memory note exposed to the inspector.</summary>
internal sealed record FrontendMemoryNote(string Id, string Scope, string Text, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The persistent memory snapshot: both scopes in one ordered list.</summary>
internal sealed record FrontendMemoryList(FrontendMemoryNote[] Notes);

/// <summary>Creates a note, or replaces one when <c>id</c> is supplied.</summary>
internal sealed record FrontendMemoryWriteRequest(string Scope, string Text, string? Id = null);

/// <summary>The stored note after a write.</summary>
internal sealed record FrontendMemoryWriteResponse(FrontendMemoryNote Note);

/// <summary>The deletion outcome of one note.</summary>
internal sealed record FrontendMemoryDeleteResponse(bool Deleted);

/// <summary>The estimated context-window usage of one session at the moment it was described.</summary>
internal sealed record FrontendContextUsage(long UsedTokens, long? CapacityTokens, double? Ratio, int RetainedTurns);

/// <summary>A session-level history lifecycle frame, delivered outside any run's sequence.</summary>
internal sealed record FrontendHistoryEvent(long Version, int RemovedTurns, int RetainedTurns, string Trigger,
    FrontendContextUsage? Context = null);

internal sealed record FrontendSessionProfileCapability(int Version);

/// <summary>The explicit context submission contract, shared by turns and queue items.</summary>
internal sealed record FrontendStructuredInputCapability(int Version, int MaxContextItems);

/// <summary>The independently versioned passive conversation projection capability.</summary>
internal sealed record FrontendConversationCapability(int Version);

internal sealed record FrontendInputRequestsCapability(int Version);
internal sealed record FrontendOutputMediaCapability(int Version, string[] Media);

/// <summary>The input media the executable can ingest into a session's object library. A model
/// still has to declare the matching capability before an attachment reaches its provider.</summary>
internal sealed record FrontendInputMediaCapability(int Version, string[] Media);

/// <summary>A bounded, independently addressable conversation output block.</summary>
internal sealed record FrontendViewEntry(string Id, int Ordinal, string InteractionId, string Kind,
    string ContentRevision, string Preview, string State, FrontendBranchTarget? Branch = null,
    FrontendUsage? Usage = null,
    [property: JsonPropertyName("statusKey")] string? StatusKey = null,
    [property: JsonPropertyName("truncated")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Truncated = false,
    FrontendFetchDiagnostics? Fetch = null);

internal sealed record FrontendFetchDiagnostics(
    string ContentType, bool Truncated, bool BodyTruncated, bool ContentTruncated);

internal sealed record FrontendBranchTarget(string RunId, int KeepCount, bool HasAuthoredInput,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Truncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool CanContinue = false,
    FrontendBranchNavigation? Navigation = null);

/// <summary>One selectable session at a fork point: the owner's continuation or a fork.</summary>
internal sealed record FrontendBranchSibling(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("current")] bool Current);

/// <summary>The sibling branches at one committed-turn boundary, with the addressed session's
/// one-based position among them.</summary>
internal sealed record FrontendBranchNavigation(
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("options")]
    FrontendBranchSibling[] Options);
internal sealed record FrontendCommittedInput(FrontendBranchTarget Target, FrontendStructuredInput? Input);
internal sealed record FrontendHistoryPage(string Coverage, long Total, long Offset, FrontendTranscriptTurn[] Turns, string? Cursor);
internal sealed record FrontendHistoryHit(string RunId, int MessageIndex, string Role, string Excerpt,
    string Query, int Occurrence, int OccurrenceCount);
internal sealed record FrontendHistorySearchPage(string Coverage, FrontendHistoryHit[] Hits, string? Cursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Incomplete = false);
internal sealed record FrontendHistoryCursor(string SessionId, string? Query, int Limit, long Offset, int MessageIndex,
    long Total, long Version, bool Durable, long Expires, int Occurrence = 0,
    SearchMatchMode MatchMode = SearchMatchMode.Projected);
internal sealed record FrontendHistoryLocation(bool Available, string? Epoch = null, string? EntryId = null,
    int? Ordinal = null, string? Revision = null, string? Query = null, int? Occurrence = null,
    int? OccurrenceCount = null);

/// <summary>An atomic index page; revision belongs to the projection, not an Agent run.</summary>
internal sealed record FrontendViewPage(string SessionId, string Epoch, string Revision, int Total,
    FrontendViewEntry[] Entries);

/// <summary>Bounded text and optional presentation data; an open block answers with its current
/// append-only revision, while a sealed block rejects a stale revision.</summary>
internal sealed record FrontendViewContent(string EntryId, string Revision, string Text, FrontendViewPresentation? Presentation = null);

/// <summary>Host-selected rendering lane; source text remains in the containing content record.</summary>
internal sealed record FrontendViewPresentation(int Version, string Kind, JsonElement? Value = null);

/// <summary>Structured tool activity, shared across revisions without flattening arguments or results.</summary>
internal sealed record FrontendViewTool(string CallId, string Tool, string Status, JsonElement? Arguments = null,
    JsonElement? Result = null, string? Progress = null);

/// <summary>One operation in an ordered projection transaction: a full metadata replacement,
/// a contiguous text append to an open block, or a removal.</summary>
internal sealed record FrontendViewOperation(
    string Type,
    FrontendViewEntry? Entry = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("baseRevision")]
    string? BaseRevision = null,
    [property: JsonPropertyName("revision")]
    string? Revision = null,
    [property: JsonPropertyName("text")] string? Text = null)
{
    /// <summary>A full replacement of one block's index metadata.</summary>
    internal static FrontendViewOperation Upsert(FrontendViewEntry entry) => new("upsert", entry);

    /// <summary>One contiguous delta appended to an open block at an exact base revision.</summary>
    internal static FrontendViewOperation Append(string id, string baseRevision, string revision, string text) =>
        new("append", Id: id, BaseRevision: baseRevision, Revision: revision, Text: text);
}

/// <summary>One contiguous session projection transaction.</summary>
internal sealed record FrontendViewChange(string Epoch, string BaseRevision, string Revision, int Total,
    FrontendViewOperation[] Operations);

/// <summary>The view socket begins with a snapshot and then publishes contiguous changes.</summary>
internal sealed record FrontendViewFrame(string Type, FrontendViewPage? Page = null,
    FrontendViewChange? Change = null, string? ActiveRunId = null);

/// <summary>Versions of optional passive Markdown, data-template, explicit Vue and completed live-assistant rendering.</summary>
internal sealed record FrontendRenderingCapability(int Version, int? TemplateVersion = null, int? VueVersion = null, int? AssistantVersion = null, int? ProgressiveVersion = null);

/// <summary>A stateless display request; it does not submit a turn or change canonical history.</summary>
internal sealed record FrontendRenderMarkdown(int Version, string? DocumentId, string? Source, FrontendTemplateContext? Template = null, FrontendVueRequest? Vue = null, bool? Progressive = null, bool? CompileOnly = null, bool? ExternalStyles = null, string? ReplyId = null, string[]? ReplyOnce = null, string? ActorPluginId = null, string? ActorGrant = null);

/// <summary>Batched Markdown-to-visible-text projection for committed history search.</summary>
internal sealed record FrontendMarkdownProjectionRequest(int Version, string[] Sources);

/// <summary>Per-source visible-text projections in request order.</summary>
internal sealed record FrontendMarkdownProjectionResponse(int Version, FrontendMarkdownProjectionResult[]? Results);

/// <summary>One exact projection or a source-text fallback that makes the search page incomplete.</summary>
internal sealed record FrontendMarkdownProjectionResult(string Kind, string? Text, string? Reason = null);

/// <summary>Explicit selection of a live Vue-in-Markdown or SFC component runtime.</summary>
internal sealed record FrontendVueRequest(int Version, string? Format);

/// <summary>Matching client component generated by the same compiler used for isolated SSR.</summary>
internal sealed record FrontendVueComponent(int Version, string? Code, string? ScopeId, string? SetupKey = null, string? RenderCode = null);

/// <summary>Explicit data-only template inputs, isolated from the passive Markdown API.</summary>
internal sealed record FrontendTemplateContext(int Version, FrontendTemplateBinding[]? Bindings, bool SourceSealed = false);

/// <summary>One published binding; ready undefined is distinct from a missing or pending value.</summary>
internal sealed record FrontendTemplateBinding(string? Name, string? State, JsonElement? Value = null, bool Undefined = false);

/// <summary>State and actual read dependencies of one derived interpolation boundary.</summary>
internal sealed record FrontendTemplateExpression(string State, string[] Dependencies, string? Code = null);

/// <summary>Derived HTML, host-scoped CSS and optional live component metadata for the requested identity.</summary>
internal sealed record FrontendRenderedMarkdown(int Version, string? DocumentId, string? Html, string? Css = null, FrontendTemplateExpression[]? Expressions = null, FrontendVueComponent? Vue = null, string? RenderedSource = null, FrontendRenderDiagnostic[]? Diagnostics = null, string? StyleVersion = null, string[]? ReplyOnce = null);

internal sealed record FrontendRenderStyles(string Css);

/// <summary>A fixed rendering diagnostic with one-based original source coordinates.</summary>
internal sealed record FrontendRenderDiagnostic(string Code, int Line, int Column);

/// <summary>Authenticated readiness notification from the owned renderer child.</summary>
internal sealed record FrontendRendererReady(int Version, int Port, string? Nonce);

/// <summary>Advertises the comm plane (ADR 0024); null means the build serves no comms.</summary>
internal sealed record FrontendCommCapability(
    [property: JsonPropertyName("version")]
    int Version,
    [property: JsonPropertyName("maxMessageBytes")]
    int MaxMessageBytes);

/// <summary>Advertises the declarative Vue form contract; null without a comm plane.</summary>
internal sealed record FrontendUiCapability(
    [property: JsonPropertyName("version")]
    int Version,
    [property: JsonPropertyName("formVersion")]
    int FormVersion);

/// <summary>One checklist step pinned in the conversation header.</summary>
internal sealed record FrontendPlanStep(
    [property: JsonPropertyName("step")] string Step,
    [property: JsonPropertyName("status")] string Status);

/// <summary>The session-scoped plan and the revision that orders its updates.</summary>
internal sealed record FrontendPlanState(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("explanation")] string? Explanation,
    [property: JsonPropertyName("steps")] FrontendPlanStep[] Steps);

/// <summary>Describes the active session to a frontend.</summary>
internal sealed record FrontendSessionInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("turns")] long Turns,
    [property: JsonPropertyName("persistenceEnabled")]
    bool PersistenceEnabled,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("titleRevision")] long TitleRevision = 0,
    [property: JsonPropertyName("titleMode")] string TitleMode = "manual",
    [property: JsonPropertyName("titleLocked")] bool TitleLocked = false,
    [property: JsonPropertyName("titleSource")] string TitleSource = "preview",
    [property: JsonPropertyName("profileId")] string? ProfileId = null,
    string? OverrideProfileId = null,
    string? EffectiveProfileId = null,
    FrontendContextUsage? Context = null,
    FrontendUsage? Usage = null,
    [property: JsonPropertyName("archived")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Archived = false,
    [property: JsonPropertyName("pinned")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Pinned = false,
    [property: JsonPropertyName("plan")] FrontendPlanState? Plan = null,
    [property: JsonPropertyName("workspaceId")] string? WorkspaceId = null,
    [property: JsonPropertyName("workspaceLabel")] string? WorkspaceLabel = null);

internal sealed record FrontendSessionProfileRequest([property: JsonRequired] string? ProfileId);
internal sealed record FrontendSessionProfile(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OverrideProfileId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? EffectiveProfileId);

/// <summary>Describes one stored (persisted) session.</summary>
internal sealed record FrontendStoredSession(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("turns")] long Turns,
    [property: JsonPropertyName("createdAt")]
    DateTimeOffset CreatedAt,
    [property: JsonPropertyName("lastActivityAt")]
    DateTimeOffset LastActivityAt,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("preview")]
    string? Preview = null,
    [property: JsonPropertyName("workspaceRoot")]
    string? WorkspaceRoot = null,
    [property: JsonPropertyName("parentSessionId")]
    string? ParentSessionId = null,
    [property: JsonPropertyName("forkPointSeq")]
    int? ForkPointSeq = null,
    [property: JsonPropertyName("archived")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Archived = false,
    [property: JsonPropertyName("pinned")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Pinned = false,
    [property: JsonPropertyName("workspaceId")] string? WorkspaceId = null,
    [property: JsonPropertyName("workspaceLabel")] string? WorkspaceLabel = null);

/// <summary>Editor workspace identity and display label supplied on session creation or
/// explicit unassigned-session assignment.</summary>
internal sealed record FrontendSessionWorkspaceRequest(
    [property: JsonPropertyName("workspaceId")] string? WorkspaceId = null,
    [property: JsonPropertyName("workspaceLabel")] string? WorkspaceLabel = null);

/// <summary>Mounts one external directory as a managed project link.</summary>
internal sealed record FrontendProjectMountRequest(
    [property: JsonRequired] string Path,
    [property: JsonPropertyName("alias")] string? Alias = null);

/// <summary>An archive flag change.</summary>
internal sealed record FrontendSessionArchiveRequest(
    [property: JsonPropertyName("archived")]
    [property: JsonRequired]
    bool Archived);

/// <summary>A pin flag change.</summary>
internal sealed record FrontendSessionPinRequest(
    [property: JsonPropertyName("pinned")]
    [property: JsonRequired]
    bool Pinned);

/// <summary>The answer to deleting a session: the new foreground description when the deleted
/// session was current, otherwise none.</summary>
internal sealed record FrontendSessionDeleteResponse(
    [property: JsonPropertyName("deletedId")] string DeletedId,
    [property: JsonPropertyName("session")] FrontendSessionInfo? Session = null);

/// <summary>User-only policy change or explicit asynchronous regeneration.</summary>
internal sealed record FrontendTitlePolicyRequest(
    [property: JsonPropertyName("mode")] string? Mode = null,
    [property: JsonPropertyName("regenerate")] bool Regenerate = false);

internal sealed record FrontendInteractionRequest([property: JsonRequired] bool? HumanRequests, bool? ImageOutput = null);
internal sealed record FrontendInteractionSettings(bool HumanRequests, bool ImageOutput);

/// <summary>Accepts one task cancellation by URI.</summary>
internal sealed record FrontendTaskCancelRequest(
    [property: JsonPropertyName("uri")] string? Uri);

/// <summary>A session rename body; an empty title clears.</summary>
internal sealed record FrontendRenameRequest([property: JsonPropertyName("title")] string Title);

/// <summary>A rename answer carrying the stored (normalized) title.</summary>
internal sealed record FrontendRenameResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string? Title);

/// <summary>A fork request body: exactly one of <c>runId</c> (a committed turn of the source
/// the fork rewinds to — the fork re-runs from that point) or <c>seq</c> (the number of the
/// source's committed turns the fork keeps, zero-based count), plus an optional
/// <c>profileId</c> that switches the model profile before the fork's first turn. When
/// <c>checkpoint</c> is supplied, the matching committed run is required and the fork is
/// published only after its reviewed file revisions have been restored.</summary>
internal sealed record FrontendForkRequest(
    [property: JsonPropertyName("runId")] string? RunId = null,
    [property: JsonPropertyName("seq")] int? Seq = null,
    [property: JsonPropertyName("profileId")]
    string? ProfileId = null,
    FrontendCheckpointForkRequest? Checkpoint = null);

/// <summary>Names the checkpoint and its reviewed revision for a fork before its run.</summary>
internal sealed record FrontendCheckpointForkRequest(Guid Id, string ExpectedRevision);

/// <summary>A fork answer carrying the new head's identity and stored title.</summary>
internal sealed record FrontendForkResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string? Title);

/// <summary>A turn submission body.</summary>
internal sealed record FrontendTurnRequest(string? Text = null, FrontendStructuredInput? Input = null);

/// <summary>Authored text stays literal; only explicitly selected context is expanded.</summary>
internal sealed record FrontendStructuredInput(string Text, IReadOnlyList<FrontendInputContext>? Context = null);

/// <summary>A selected context reference; no provider values or binary payloads cross this contract.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(FrontendPluginContext), "plugin")]
[JsonDerivedType(typeof(FrontendSkillContext), "skill")]
[JsonDerivedType(typeof(FrontendPromptContext), "prompt")]
[JsonDerivedType(typeof(FrontendObjectContext), "object")]
internal record FrontendInputContext;

internal sealed record FrontendPluginContext(string Provider, string Name, string Reference) : FrontendInputContext;

/// <summary>A skill resolved by name when the turn starts.</summary>
internal sealed record FrontendSkillContext(string Name) : FrontendInputContext;

/// <summary>An MCP prompt identity and its authored arguments.</summary>
internal sealed record FrontendPromptContext(string ServerId, string Name,
    IReadOnlyDictionary<string, string>? Arguments = null) : FrontendInputContext;

/// <summary>An uploaded object's address and presentation metadata; size comes from the store.</summary>
internal sealed record FrontendObjectContext(string Sha256, string MediaType, string Name) : FrontendInputContext;

/// <summary>A turn acceptance body.</summary>
internal sealed record FrontendTurnAccepted([property: JsonPropertyName("runId")] string RunId);

/// <summary>An object upload answer: the content address the marker grammar references and
/// the published byte size. Re-ingesting identical bytes answers the same address.</summary>
internal sealed record FrontendObjectUploaded(
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("byteLength")]
    long ByteLength);

/// <summary>One queued turn item (ADR 0025). Queue frames carry ids only — clients map ids
/// to cells locally; the GET snapshot additionally carries the text and enqueue time.</summary>
internal sealed record FrontendQueueItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("enqueuedAt")]
    DateTimeOffset? EnqueuedAt = null,
    FrontendStructuredInput? Input = null);

/// <summary>The queue item a worker is currently running, with the run id serving it.</summary>
internal sealed record FrontendQueueRunningItem(
    [property: JsonPropertyName("itemId")] string ItemId,
    [property: JsonPropertyName("runId")] string RunId);

/// <summary>A session's full queue state: at most one running item plus the pending FIFO
/// in run order. Full-state and idempotent — a frame replaces the previous state entirely.</summary>
internal sealed record FrontendQueueSnapshot(
    [property: JsonPropertyName("sessionId")]
    string SessionId,
    [property: JsonPropertyName("running")]
    FrontendQueueRunningItem? Running = null,
    [property: JsonPropertyName("items")] IReadOnlyList<FrontendQueueItem>? Items = null,
    [property: JsonPropertyName("capacity")]
    int Capacity = FrontendTurnQueue.Capacity,
    [property: JsonPropertyName("version")] long? Version = null,
    [property: JsonPropertyName("outcomes")] IReadOnlyList<FrontendQueueOutcome>? Outcomes = null);

/// <summary>Retained admission state for one queue item. Run identity survives queue drain;
/// failures before a run exists stay typed and visible to a reconnecting client.</summary>
internal sealed record FrontendQueueOutcome(
    [property: JsonPropertyName("itemId")] string ItemId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("runId")] string? RunId = null,
    [property: JsonPropertyName("error")] FrontendError? Error = null);

/// <summary>A queue enqueue request body: 1..64 turn texts to run serially after the
/// session's current work. Command cells are rejected.</summary>
internal sealed record FrontendQueueEnqueueRequest(
    [property: JsonPropertyName("items")] IReadOnlyList<FrontendQueueItemRequest>? Items);

/// <summary>One turn text inside a queue enqueue request.</summary>
internal sealed record FrontendQueueItemRequest(string? Text = null, FrontendStructuredInput? Input = null);

/// <summary>A queue enqueue answer: the assigned ids with 1-based positions in run order.</summary>
internal sealed record FrontendQueueEnqueueResponse(
    [property: JsonPropertyName("items")] IReadOnlyList<FrontendQueueEnqueuedItem> Items);

/// <summary>One enqueued queue item: its opaque id and 1-based pending position.</summary>
internal sealed record FrontendQueueEnqueuedItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("position")]
    int Position);

/// <summary>A command execution body.</summary>
internal sealed record FrontendCommandRequest([property: JsonPropertyName("text")] string Text);

/// <summary>A command execution answer. When the command switched the active session,
/// <c>sessionId</c> carries the new active session so the frontend can re-pin.</summary>
internal sealed record FrontendCommandResponse(
    [property: JsonPropertyName("markdown")]
    string Markdown,
    [property: JsonPropertyName("sessionId")]
    string? SessionId = null);

/// <summary>A completion request body; the cursor is a UTF-16 code-unit offset.</summary>
internal sealed record FrontendCompleteRequest(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("cursor")] int Cursor,
    [property: JsonPropertyName("sessionId")] string? SessionId = null);

/// <summary>A completion answer.</summary>
internal sealed record FrontendCompleteResponse(
    [property: JsonPropertyName("matches")]
    string[] Matches,
    [property: JsonPropertyName("tokenStart")]
    int TokenStart,
    [property: JsonPropertyName("tokenEnd")]
    int TokenEnd,
    [property: JsonPropertyName("attachments")] FrontendPluginContext[]? Attachments = null);

/// <summary>Token usage a provider reported for a run, turn, or session. Cache and reasoning
/// counts stay absent when the provider reported none; the cost is a display-only estimate.
/// Per-turn usage carries the producing model; a session total lists the models it spans.</summary>
internal sealed record FrontendUsage(
    [property: JsonPropertyName("inputTokens")]
    long InputTokens,
    [property: JsonPropertyName("outputTokens")]
    long OutputTokens,
    [property: JsonPropertyName("totalTokens")]
    long? TotalTokens = null,
    [property: JsonPropertyName("cachedInputTokens")]
    long? CachedInputTokens = null,
    [property: JsonPropertyName("cacheCreationInputTokens")]
    long? CacheCreationInputTokens = null,
    [property: JsonPropertyName("reasoningTokens")]
    long? ReasoningTokens = null,
    [property: JsonPropertyName("estimatedCostUsd")]
    double? EstimatedCostUsd = null,
    [property: JsonPropertyName("model")]
    FrontendModelIdentity? Model = null,
    [property: JsonPropertyName("models")]
    FrontendModelIdentity[]? Models = null);

/// <summary>One selectable model profile (read-only listing for frontends).</summary>
internal sealed record FrontendModelProfile(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("provider")]
    string Provider,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("selected")]
    bool Selected);

/// <summary>One model returned by a source's explicit discovery refresh.</summary>
internal sealed record FrontendDiscoveredModel(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("ownedBy")] string? OwnedBy,
    [property: JsonPropertyName("createdAt")] DateTime? CreatedAt,
    [property: JsonPropertyName("contextWindow")] long? ContextWindow,
    [property: JsonPropertyName("maxOutputTokens")] long? MaxOutputTokens,
    [property: JsonPropertyName("inputModalities")] string[] InputModalities,
    [property: JsonPropertyName("outputModalities")] string[] OutputModalities,
    [property: JsonPropertyName("generationMethods")] string[] GenerationMethods);

/// <summary>One source's discovery refresh result.</summary>
internal sealed record FrontendModelDiscoveryResponse(
    [property: JsonPropertyName("sourceId")] string SourceId,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("failure")] string? Failure,
    [property: JsonPropertyName("models")] FrontendDiscoveredModel[] Models);

/// <summary>The optional model selector for a probe request.</summary>
internal sealed record FrontendEndpointProbeRequest(
    [property: JsonPropertyName("model")] string? Model);

/// <summary>A persisted endpoint probe result.</summary>
internal sealed record FrontendEndpointProbe(
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("probedAt")] DateTimeOffset ProbedAt,
    [property: JsonPropertyName("responses")] bool Responses,
    [property: JsonPropertyName("chatCompletions")]
    bool ChatCompletions,
    [property: JsonPropertyName("functionCalling")]
    bool FunctionCalling,
    [property: JsonPropertyName("strictSchema")] bool StrictSchema,
    [property: JsonPropertyName("applyPatch")] bool ApplyPatch,
    [property: JsonPropertyName("imageInput")] bool ImageInput,
    [property: JsonPropertyName("reasoning")] bool Reasoning,
    [property: JsonPropertyName("promptCaching")] bool PromptCaching,
    [property: JsonPropertyName("negative")] string[] Negative,
    [property: JsonPropertyName("detail")] string? Detail);

/// <summary>A status answer.</summary>
internal sealed record FrontendStatusResponse(
    [property: JsonPropertyName("markdown")]
    string Markdown);

/// <summary>What an <c>input.request</c> frame is asking for. An explicit discriminator lets
/// the frontend pick the right surface instead of inferring the kind from which optional
/// fields happen to be present. The member names are load-bearing: the default
/// source-generated converter writes the numeric value, which no client can read as
/// "approval", and the converter's own naming policy is not applied to enum members.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FrontendInputKind>))]
internal enum FrontendInputKind
{
    /// <summary>Plain REPL stdin.</summary>
    [JsonStringEnumMemberName("input")]
    Input,

    /// <summary>An MCP server's structured elicitation (ADR 0029).</summary>
    [JsonStringEnumMemberName("elicitation")]
    Elicitation,

    /// <summary>A tool-approval request raised by the Agent approval gate.</summary>
    [JsonStringEnumMemberName("approval")]
    Approval,

    [JsonStringEnumMemberName("request")]
    Request
}

/// <summary>An input request announcement (server to frontend). The optional schema and
/// server id ride along for MCP elicitation requests (ADR 0029); <see cref="Kind" />, with
/// <see cref="Tool" /> and <see cref="Reason" />, marks a tool-approval request. Older clients
/// ignore unknown fields and still answer with an action.</summary>
internal sealed record FrontendInputRequest(
    [property: JsonPropertyName("requestId")]
    string RequestId,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("password")]
    bool Password,
    [property: JsonPropertyName("schema")] JsonElement? Schema = null,
    [property: JsonPropertyName("serverId")]
    string? ServerId = null,
    [property: JsonPropertyName("kind")] FrontendInputKind? Kind = null,
    [property: JsonPropertyName("tool")] string? Tool = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("allowAlways")] bool? AllowAlways = null,
    bool? Scoped = null);

/// <summary>An input answer body (frontend to server). The optional action carries the
/// terminal choice: elicitation uses accept/decline/cancel, tool approval additionally accepts
/// <c>always</c> to remember the tool for the session, and REPL stdin answers omit it.</summary>
internal sealed record FrontendInputAnswer(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("action")] string? Action = null);

/// <summary>An IDE request answer body (frontend to server, ADR 0042 decision 1):
/// exactly one of the request's <c>value</c> or its typed <c>error</c>.</summary>
internal sealed record FrontendIdeAnswer(
    [property: JsonPropertyName("value")] JsonElement? Value = null,
    [property: JsonPropertyName("error")] FrontendIdeError? Error = null);

/// <summary>The typed error side of an IDE request answer.</summary>
internal sealed record FrontendIdeError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")]
    string Message);

/// <summary>A typed protocol error body.</summary>
internal sealed record FrontendError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")]
    string Message,
    [property: JsonPropertyName("diagnostics")] FrontendRenderDiagnostic[]? Diagnostics = null);

internal sealed record FrontendRenderFailure(
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("diagnostics")] FrontendRenderDiagnostic[]? Diagnostics = null,
    [property: JsonPropertyName("replyOnce")] string[]? ReplyOnce = null);

/// <summary>One provider-neutral transcript content part.</summary>
internal sealed record FrontendMessagePart(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("callId")] string? CallId = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("value")] JsonElement? Value = null);

/// <summary>One provider-neutral transcript message.</summary>
internal sealed record FrontendMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("parts")] IReadOnlyList<FrontendMessagePart> Parts);

/// <summary>The model identity that produced a transcript turn.</summary>
internal sealed record FrontendModelIdentity(
    [property: JsonPropertyName("profileId")]
    string ProfileId,
    [property: JsonPropertyName("provider")]
    string Provider,
    [property: JsonPropertyName("model")] string Model);

/// <summary>The canonical turns replaced and retained by this compaction.</summary>
internal sealed record FrontendSummaryCoverage(string[] ReplacedRunIds, string[] RetainedRunIds);

/// <summary>One committed transcript turn.</summary>
internal sealed record FrontendTranscriptTurn(
    [property: JsonPropertyName("runId")] string RunId,
    [property: JsonPropertyName("truncated")]
    bool Truncated,
    [property: JsonPropertyName("model")] FrontendModelIdentity? Model,
    [property: JsonPropertyName("messages")]
    IReadOnlyList<FrontendMessage> Messages,
    FrontendStructuredInput? AuthoredInput = null,
    bool Summary = false,
    FrontendUsage? Usage = null,
    FrontendSummaryCoverage? SummaryCoverage = null);

/// <summary>The authoritative committed history of one session.</summary>
internal sealed record FrontendTranscript(
    [property: JsonPropertyName("sessionId")]
    string SessionId,
    [property: JsonPropertyName("version")]
    long Version,
    [property: JsonPropertyName("turns")] IReadOnlyList<FrontendTranscriptTurn> Turns);

/// <summary>One tool progress content value (text or embedded JSON).</summary>
internal sealed record FrontendProgressContent(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("value")] JsonElement? Value = null);

/// <summary>
///     One WebSocket event frame. Frames are a flat versioned record: exactly the fields named
///     by <c>Type</c> are populated and nulls are omitted on write, which keeps a single
///     source-generated type on the NativeAOT path (see docs/web-frontend-protocol.md).
/// </summary>
internal sealed record FrontendEventFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("runId")] string? RunId = null,
    [property: JsonPropertyName("sequence")]
    long? Sequence = null,
    [property: JsonPropertyName("messageId")]
    string? MessageId = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("callId")] string? CallId = null,
    [property: JsonPropertyName("tool")] string? Tool = null,
    [property: JsonPropertyName("arguments")]
    JsonElement? Arguments = null,
    [property: JsonPropertyName("content")]
    FrontendProgressContent? Content = null,
    [property: JsonPropertyName("result")] JsonElement? Result = null,
    [property: JsonPropertyName("displayId")]
    string? DisplayId = null,
    [property: JsonPropertyName("commId")] string? CommId = null,
    [property: JsonPropertyName("data")] JsonElement? Data = null,
    [property: JsonPropertyName("agentMessage")]
    FrontendMessage? AgentMessage = null,
    [property: JsonPropertyName("truncated")]
    bool? Truncated = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("message")]
    string? Message = null,
    [property: JsonPropertyName("requestId")]
    string? RequestId = null,
    [property: JsonPropertyName("prompt")] string? Prompt = null,
    [property: JsonPropertyName("password")]
    bool? Password = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("session")]
    FrontendSessionInfo? Session = null,
    [property: JsonPropertyName("replayed")]
    bool? Replayed = null,
    [property: JsonPropertyName("model")] FrontendModelIdentity? Model = null,
    [property: JsonPropertyName("usage")] FrontendUsage? Usage = null,
    [property: JsonPropertyName("queue")] FrontendQueueSnapshot? Queue = null,
    [property: JsonPropertyName("schema")] JsonElement? Schema = null,
    [property: JsonPropertyName("serverId")]
    string? ServerId = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("approved")]
    bool? Approved = null,
    [property: JsonPropertyName("alwaysAllow")]
    bool? AlwaysAllow = null,
    [property: JsonPropertyName("kind")] FrontendInputKind? Kind = null,
    [property: JsonPropertyName("allowAlways")] bool? AllowAlways = null,
    [property: JsonPropertyName("runActive")] bool? RunActive = null,
    FrontendInputRequest[]? Requests = null,
    bool? Scoped = null,
    FrontendImageAttachment[]? Images = null,
    FrontendHistoryEvent? History = null)
{
    internal bool SupportsImageDelivery { get; init; }
    internal int? TranscriptIndex { get; init; }
    internal string? TranscriptCallId { get; init; }
}

internal sealed record FrontendImageAttachment(string Sha256, long Size, string MediaType, string Href, string? Uri);

/// <summary>One active skill of the catalog, as served by <c>GET /v1/skills</c> for
/// frontend completion and pickers (ADR 0039): name doubles as the <c>skill://</c> host
/// and the skill-reference marker's name field.</summary>
internal sealed record FrontendSkillInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")]
    string Description,
    [property: JsonPropertyName("source")] string Source);

/// <summary>The <c>GET /v1/skills</c> answer: active skills plus the diagnostics count of
/// the latest merged catalog (details stay kernel-side logs/status).</summary>
internal sealed record FrontendSkillList(
    [property: JsonPropertyName("skills")] FrontendSkillInfo[] Skills,
    [property: JsonPropertyName("diagnostics")]
    int Diagnostics);

/// <summary>One MCP prompt of one live server, as served by <c>GET /v1/prompts</c>
/// (ADR 0041): the reference grammar's referencability marking covers both identity
/// segments; <c>referencable: false</c> prompts list but cannot be selected.</summary>
internal sealed record FrontendPromptInfo(
    [property: JsonPropertyName("serverId")]
    string ServerId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("description")]
    string? Description,
    [property: JsonPropertyName("arguments")]
    FrontendPromptArgument[] Arguments,
    [property: JsonPropertyName("referencable")]
    bool Referencable);

/// <summary>One declared prompt argument (name, description, required).</summary>
internal sealed record FrontendPromptArgument(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")]
    string? Description,
    [property: JsonPropertyName("required")]
    bool Required,
    [property: JsonPropertyName("default")]
    string? Default = null);

/// <summary>One declarative prompt template exposed by an active plugin.</summary>
internal sealed record FrontendPromptTemplateInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")]
    string Description,
    [property: JsonPropertyName("arguments")]
    FrontendPromptArgument[] Arguments);

/// <summary>The <c>GET /v1/prompts</c> answer: prompts of every live server generation.</summary>
internal sealed record FrontendPromptList(
    [property: JsonPropertyName("prompts")]
    FrontendPromptInfo[] Prompts,
    [property: JsonPropertyName("templates")]
    FrontendPromptTemplateInfo[]? Templates = null);

/// <summary>Source-generated JSON binding for the frontend wire (NativeAOT path).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendCapabilities))]
[JsonSerializable(typeof(FrontendViewPage))]
[JsonSerializable(typeof(FrontendViewContent))]
[JsonSerializable(typeof(FrontendViewFrame))]
[JsonSerializable(typeof(FrontendRenderMarkdown))]
[JsonSerializable(typeof(FrontendMarkdownProjectionRequest))]
[JsonSerializable(typeof(FrontendMarkdownProjectionResponse))]
[JsonSerializable(typeof(FrontendMarkdownProjectionResult))]
[JsonSerializable(typeof(FrontendViewTool))]
[JsonSerializable(typeof(FrontendRenderedMarkdown))]
[JsonSerializable(typeof(FrontendRenderStyles))]
[JsonSerializable(typeof(FrontendRendererReady))]
[JsonSerializable(typeof(FrontendSkillList))]
[JsonSerializable(typeof(FrontendPromptList))]
[JsonSerializable(typeof(FrontendPromptTemplateInfo[]))]
[JsonSerializable(typeof(FrontendSessionInfo))]
[JsonSerializable(typeof(FrontendPlanState))]
[JsonSerializable(typeof(FrontendPlanStep))]
[JsonSerializable(typeof(FrontendContextUsage))]
[JsonSerializable(typeof(FrontendHistoryEvent))]
[JsonSerializable(typeof(FrontendMemoryList))]
[JsonSerializable(typeof(FrontendMemoryWriteRequest))]
[JsonSerializable(typeof(FrontendMemoryWriteResponse))]
[JsonSerializable(typeof(FrontendMemoryDeleteResponse))]
[JsonSerializable(typeof(FrontendSessionProfileRequest))]
[JsonSerializable(typeof(FrontendSessionProfile))]
[JsonSerializable(typeof(FrontendCommittedInput))]
[JsonSerializable(typeof(FrontendBranchNavigation))]
[JsonSerializable(typeof(FrontendBranchSibling[]))]
[JsonSerializable(typeof(FrontendHistoryPage))]
[JsonSerializable(typeof(FrontendHistorySearchPage))]
[JsonSerializable(typeof(FrontendHistoryCursor))]
[JsonSerializable(typeof(FrontendHistoryLocation))]
[JsonSerializable(typeof(FrontendManagementSnapshot))]
[JsonSerializable(typeof(FrontendPromptOrchestration))]
[JsonSerializable(typeof(FrontendPromptContributor))]
[JsonSerializable(typeof(FrontendPromptReport))]
[JsonSerializable(typeof(FrontendPromptEntryReport))]
[JsonSerializable(typeof(FrontendSubagentProfile))]
[JsonSerializable(typeof(FrontendProjectMountRequest))]
[JsonSerializable(typeof(FrontendPermissionReport))]
[JsonSerializable(typeof(FrontendPermissionUpdateRequest))]
[JsonSerializable(typeof(FrontendApprovalList))]
[JsonSerializable(typeof(FrontendSandboxStatus))]
[JsonSerializable(typeof(FrontendPluginDeclaration))]
[JsonSerializable(typeof(FrontendPluginApprovalRequest))]
[JsonSerializable(typeof(FrontendPluginEnabledRequest))]
[JsonSerializable(typeof(FrontendPluginStatus[]))]
[JsonSerializable(typeof(FrontendFileChange[]))]
[JsonSerializable(typeof(FrontendFileReview))]
[JsonSerializable(typeof(FrontendFileRevertRequest))]
[JsonSerializable(typeof(FrontendCheckpointSummary[]))]
[JsonSerializable(typeof(FrontendCheckpointReview))]
[JsonSerializable(typeof(FrontendCheckpointRestoreRequest))]
[JsonSerializable(typeof(FrontendCheckpointRestoreResponse))]
[JsonSerializable(typeof(FrontendGitStatus))]
[JsonSerializable(typeof(FrontendTranscriptTurn))]
[JsonSerializable(typeof(FrontendStoredSession))]
[JsonSerializable(typeof(FrontendStoredSession[]))]
[JsonSerializable(typeof(FrontendSessionWorkspaceRequest))]
[JsonSerializable(typeof(FrontendSessionArchiveRequest))]
[JsonSerializable(typeof(FrontendSessionPinRequest))]
[JsonSerializable(typeof(FrontendSessionDeleteResponse))]
[JsonSerializable(typeof(FrontendSessionInfo[]))]
[JsonSerializable(typeof(FrontendTurnRequest))]
[JsonSerializable(typeof(FrontendTurnAccepted))]
[JsonSerializable(typeof(FrontendObjectUploaded))]
[JsonSerializable(typeof(FrontendQueueSnapshot))]
[JsonSerializable(typeof(FrontendQueueEnqueueRequest))]
[JsonSerializable(typeof(FrontendQueueEnqueueResponse))]
[JsonSerializable(typeof(FrontendTaskCancelRequest))]
[JsonSerializable(typeof(FrontendTerminalInfo[]))]
[JsonSerializable(typeof(FrontendTerminalList))]
[JsonSerializable(typeof(FrontendTerminalFrame))]
[JsonSerializable(typeof(FrontendTerminalScrollback))]
[JsonSerializable(typeof(FrontendTerminalInputRequest))]
[JsonSerializable(typeof(FrontendTerminalResizeRequest))]
[JsonSerializable(typeof(FrontendRenameRequest))]
[JsonSerializable(typeof(FrontendTitlePolicyRequest))]
[JsonSerializable(typeof(FrontendInteractionRequest))]
[JsonSerializable(typeof(FrontendInteractionSettings))]
[JsonSerializable(typeof(FrontendRenameResponse))]
[JsonSerializable(typeof(FrontendForkRequest))]
[JsonSerializable(typeof(FrontendForkResponse))]
[JsonSerializable(typeof(FrontendCommandRequest))]
[JsonSerializable(typeof(FrontendCommandResponse))]
[JsonSerializable(typeof(FrontendCompleteRequest))]
[JsonSerializable(typeof(FrontendCompleteResponse))]
[JsonSerializable(typeof(FrontendInputRequest))]
[JsonSerializable(typeof(FrontendInputKind))]
[JsonSerializable(typeof(FrontendUsage))]
[JsonSerializable(typeof(FrontendModelProfile))]
[JsonSerializable(typeof(FrontendModelProfile[]))]
[JsonSerializable(typeof(FrontendDiscoveredModel))]
[JsonSerializable(typeof(FrontendDiscoveredModel[]))]
[JsonSerializable(typeof(FrontendModelDiscoveryResponse))]
[JsonSerializable(typeof(FrontendModelDiscoveryResponse[]))]
[JsonSerializable(typeof(FrontendEndpointProbeRequest))]
[JsonSerializable(typeof(FrontendEndpointProbe))]
[JsonSerializable(typeof(FrontendEndpointProbe[]))]
[JsonSerializable(typeof(FrontendChatGptAccount))]
[JsonSerializable(typeof(FrontendChatGptAccountsResponse))]
[JsonSerializable(typeof(FrontendChatGptLoginRequest))]
[JsonSerializable(typeof(FrontendChatGptLoginStartResponse))]
[JsonSerializable(typeof(FrontendChatGptLoginFlowStatus))]
[JsonSerializable(typeof(FrontendChatGptManualCallbackRequest))]
[JsonSerializable(typeof(FrontendProvidersCapability))]
[JsonSerializable(typeof(FrontendProviderSource))]
[JsonSerializable(typeof(FrontendProviderProfile))]
[JsonSerializable(typeof(FrontendProviderConfigResponse))]
[JsonSerializable(typeof(FrontendProviderSourceUpsertRequest))]
[JsonSerializable(typeof(FrontendProviderProfileUpsertRequest))]
[JsonSerializable(typeof(FrontendProviderProfileBatchUpsert))]
[JsonSerializable(typeof(FrontendProviderProfileBatchRequest))]
[JsonSerializable(typeof(FrontendDefaultProfileRequest))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(FrontendStatusResponse))]
[JsonSerializable(typeof(FrontendInputAnswer))]
[JsonSerializable(typeof(FrontendIdeAnswer))]
[JsonSerializable(typeof(FrontendIdeError))]
[JsonSerializable(typeof(FrontendError))]
[JsonSerializable(typeof(FrontendRenderFailure))]
[JsonSerializable(typeof(FrontendCommHello))]
[JsonSerializable(typeof(FrontendCommDescriptor[]))]
[JsonSerializable(typeof(FrontendCommCapability))]
[JsonSerializable(typeof(FrontendUiCapability))]
[JsonSerializable(typeof(FrontendUiFormChoice))]
[JsonSerializable(typeof(FrontendUiFormField))]
[JsonSerializable(typeof(FrontendUiFormState))]
[JsonSerializable(typeof(FrontendUiFormAnnouncement))]
[JsonSerializable(typeof(FrontendUiUplinkPayload))]
[JsonSerializable(typeof(FrontendPluginInfo))]
[JsonSerializable(typeof(FrontendPluginViewRequest))]
[JsonSerializable(typeof(FrontendPluginViewResponse))]
[JsonSerializable(typeof(FrontendPluginFragmentRenderRequest))]
[JsonSerializable(typeof(FrontendPluginsResponse))]
[JsonSerializable(typeof(FrontendPluginFormPublished))]
[JsonSerializable(typeof(FrontendTranscript))]
[JsonSerializable(typeof(FrontendEventFrame))]
[JsonSerializable(typeof(FrontendDiscoveryFile))]
[JsonSerializable(typeof(FrontendStoredSession[]))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, JsonElement>))]
internal sealed partial class FrontendJsonContext : JsonSerializerContext;

/// <summary>One plugin's entry on the plugins surface (ADR 0038 stage 4).</summary>
internal sealed record FrontendPluginInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("approvalState")]
    string ApprovalState,
    [property: JsonPropertyName("form")] FrontendUiFormState? Form = null,
    [property: JsonPropertyName("formError")]
    string? FormError = null,
    [property: JsonPropertyName("pageUrl")]
    string? PageUrl = null,
    string? Scope = null,
    IReadOnlyList<string>? Slots = null,
    bool HasSubmitTool = false);

internal sealed record FrontendPluginViewRequest(string Action, string? ViewId = null, JsonElement? Values = null);
internal sealed record FrontendPluginViewResponse(string ViewId, string State, JsonElement? Result = null);

internal sealed record FrontendPluginFragmentRenderRequest(string? ReplyId = null);

/// <summary>The plugins surface snapshot (ADR 0038 stage 4).</summary>
internal sealed record FrontendPluginsResponse(
    [property: JsonPropertyName("plugins")]
    IReadOnlyList<FrontendPluginInfo> Plugins);

/// <summary>Accepts one published plugin form (ADR 0038 stage 4).</summary>
internal sealed record FrontendPluginFormPublished(
    [property: JsonPropertyName("pluginId")]
    string PluginId,
    [property: JsonPropertyName("commId")] string CommId);

internal sealed record FrontendChatGptAccount(
    string Account,
    bool SignedIn,
    bool NeedsReauth,
    string? AccountId,
    string? Email,
    string? PlanType,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset UpdatedAt);

internal sealed record FrontendChatGptAccountsResponse(
    string StorageBackend,
    bool IsNativeProtected,
    FrontendChatGptAccount[] Accounts);

internal sealed record FrontendChatGptLoginRequest(
    string? Account = null,
    string? Mode = null);

internal sealed record FrontendChatGptLoginStartResponse(
    string FlowId,
    string Account,
    string Mode,
    string? AuthorizeUrl,
    string? VerificationUrl,
    string? UserCode,
    DateTimeOffset ExpiresAt);

internal sealed record FrontendChatGptLoginFlowStatus(
    string FlowId,
    string Account,
    string Mode,
    string Status,
    string? ErrorCode,
    string? ErrorDetail,
    FrontendChatGptAccount? AccountSummary,
    DateTimeOffset ExpiresAt);

internal sealed record FrontendChatGptManualCallbackRequest(string CallbackUrl);

internal sealed record FrontendProviderSource(
    string Id,
    string Provider,
    string Origin,
    bool Editable,
    string CredentialSource,
    bool HasApiKey,
    bool SupportsDiscovery,
    bool SupportsProbe,
    string? Endpoint,
    string? Vendor,
    string? ApiFlavor,
    string? Authentication,
    string? Deployment,
    string? ApiVersion,
    bool? RequestReasoningSummary,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    int? ThinkingBudgetTokens,
    string? ThinkingEffort,
    string? ThinkingLevel,
    bool? PromptCaching,
    bool? IncludeThoughts,
    bool? GoogleSearch,
    string? CachedContent,
    string[] CachedModels);

internal sealed record FrontendProviderProfile(
    string Id,
    string SourceId,
    string Model,
    string Provider,
    bool IsDefault,
    bool Editable,
    bool Synthetic,
    int? MaxOutputTokens,
    string? ReasoningEffort,
    long? ContextWindow,
    bool EnableWebFetch,
    bool EnableCodeInterpreter,
    string? FileSearchVectorStoreId);

internal sealed record FrontendProviderConfigResponse(
    string? ConfigPath,
    bool Writable,
    bool UsesLegacySchema,
    string StorageBackend,
    bool IsNativeProtected,
    string DefaultProfile,
    string SelectedProfile,
    long ConfigurationVersion,
    string ConfigFingerprint,
    string ReloadOutcome,
    FrontendProviderSource[] Sources,
    FrontendProviderProfile[] Profiles);

internal sealed record FrontendProviderSourceUpsertRequest(
    string Provider,
    string? ApiKey = null,
    bool ClearApiKey = false,
    string? Endpoint = null,
    string? Vendor = null,
    string? ApiFlavor = null,
    string? Authentication = null,
    string? Deployment = null,
    string? ApiVersion = null,
    bool? RequestReasoningSummary = null,
    int? MaxOutputTokens = null,
    string? ReasoningEffort = null,
    int? ThinkingBudgetTokens = null,
    string? ThinkingEffort = null,
    string? ThinkingLevel = null,
    bool? PromptCaching = null,
    bool? IncludeThoughts = null,
    bool? GoogleSearch = null,
    string? CachedContent = null);

internal sealed record FrontendProviderProfileUpsertRequest(
    string SourceId,
    string Model,
    int? MaxOutputTokens = null,
    string? ReasoningEffort = null,
    long? ContextWindow = null,
    bool EnableWebFetch = false,
    bool EnableCodeInterpreter = false,
    string? FileSearchVectorStoreId = null,
    bool SetAsDefault = false);

internal sealed record FrontendProviderProfileBatchUpsert(
    string ProfileId,
    FrontendProviderProfileUpsertRequest Request,
    bool CreateOnly = false);

internal sealed record FrontendProviderProfileBatchRequest(
    FrontendProviderProfileBatchUpsert[]? Upserts = null,
    string[]? Deletes = null,
    string? ExpectedSourceId = null,
    string? ExpectedConfigFingerprint = null);

internal sealed record FrontendDefaultProfileRequest(string ProfileId);
