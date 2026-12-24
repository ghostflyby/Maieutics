using System.Collections.Immutable;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Execution;
using Microsoft.Extensions.AI;

namespace Maieutics.Frontend;

/// <summary>The read-group IDE methods (ADR 0042 decision 3, v1): the fixed allowlist the
/// kernel sends and the escape-hatch tool accepts. Write-group methods are catalogued by
/// the ADR but join only with stage C; anything outside this set fails
/// <c>ide_method_unsupported</c> without a round trip.</summary>
internal static class IdeMethodCatalog
{
    /// <summary>The IDE capability version this build sends requests for; it is the
    /// announcement version by definition, so the two constants cannot drift.</summary>
    internal const int Version = FrontendIdeSockets.Version;

    internal static readonly IReadOnlySet<string> ReadMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "maieutics/dirty",
        "maieutics/problems",
        "maieutics/fs/local/read",
        "maieutics/fs/local/list",
        "maieutics/fs/local/search",
        "maieutics/fs/search",
        "textDocument/hover",
        "textDocument/definition",
        "textDocument/typeDefinition",
        "textDocument/declaration",
        "textDocument/implementation",
        "textDocument/references",
        "textDocument/documentHighlight",
        "textDocument/documentSymbol",
        "textDocument/signatureHelp",
        "textDocument/foldingRange",
        "textDocument/inlayHint",
        "textDocument/selectionRange",
        "textDocument/semanticTokens/full",
        "workspace/symbol",
        "callHierarchy/prepare",
        "callHierarchy/incomingCalls",
        "callHierarchy/outgoingCalls",
        "typeHierarchy/prepare",
        "typeHierarchy/supertypes",
        "typeHierarchy/subtypes"
    };
}

/// <summary>
///     The agent-facing IDE tools (ADR 0042 stage A): diagnostics, hover, navigation,
///     symbols, and a read-only escape hatch, all riding the requesting run's event stream
///     as an <c>application/json</c> progress item that carries the
///     <c>ide.request</c> payload — sequenced and replayable with the run's own events —
///     and awaiting the answer through <see cref="IdeRequestRegistry" />. The agent-side
///     URI domain is exclusively <c>workspace://local</c> and the position convention is
///     1-based lines and UTF-16 columns; this class is the kernel-side translation point
///     for both, and every returned URI is re-checked against the workspace before it
///     reaches the model (untranslatable entries pass through unmapped, where no read tool
///     can address them).
/// </summary>
internal sealed class IdeFunctions
{
    private const int MaxTranslationDepth = 32;
    private const string WorkspaceUriPrefix = "workspace://local/";
    private const string FileUriPrefix = "file://";
    private const int MaxAggregateFiles = 20;

    private static readonly JsonSerializerOptions SerializerOptions = IdeFunctionJsonContext.Default.Options;

    private readonly SessionWorkspaceRouter _workspaces;
    private readonly IdeRequestRegistry _requests;
    private readonly IIdeFrontendGate _gate;
    private readonly WorkspaceEditFunctions _workspaceEdits;
    private readonly FrontendIdeSockets _sockets;

    public IdeFunctions(
        SessionWorkspaceRouter workspaces,
        IdeRequestRegistry requests,
        IIdeFrontendGate gate,
        WorkspaceEditFunctions workspaceEdits,
        FrontendIdeSockets sockets)
    {
        _workspaces = workspaces;
        _requests = requests;
        _gate = gate;
        _workspaceEdits = workspaceEdits;
        _sockets = sockets;

        Functions =
        [
            CreateFunction(
                (Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)SaveAllDocumentsAsync,
                "ide_save_all",
                "Saves all dirty file-backed text documents and notebooks in every project of the current IDE workspace, " +
                "including the user's pre-existing unsaved changes. Does not save unrelated or untitled documents. " +
                "Use before builds/tests that consume files on disk; terminal_run/input/paste can enforce this barrier with " +
                "saveWorkspace=true. A conflict or save failure fails the call; earlier successful saves remain on disk. " +
                "Do not start the dependent build/test after a failed save. Returns the saved workspace URIs."),
            CreateFunction(
                (Func<AIFunctionArguments, string?, string?, CancellationToken, ValueTask<JsonElement>>)DiagnosticsAsync,
                "ide_diagnostics",
                "Reads the IDE's Problems list for the workspace or one file. Without 'uri' returns an aggregate " +
                "view (severity totals, top files); with 'uri' returns that file's diagnostics. " +
                "'minSeverity' filters: error, warning, information, or hint. Positions in ranges are 1-based " +
                "lines and columns. An empty result means nothing has been reported by any provider — it is not " +
                "proof the code is clean (language services may not have analyzed it yet); the answer names the " +
                "analysis state so you can tell the two apart. Requires the ide-capable frontend."),
            CreateFunction(
                (Func<string, JsonElement, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)HoverAsync,
                "ide_hover",
                "Returns the language service's hover information (type, documentation) at one position. " +
                "'uri' is a workspace://local file URI; 'select' is the coordinate selector " +
                "{line, column} with 1-based lines and columns (UTF-16 units). " +
                "Read the file region with read_text first so the position is meaningful."),
            CreateFunction(
                (Func<string, string, JsonElement, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)NavigateAsync,
                "ide_navigate",
                "Navigates the language service from one position. 'kind' is one of: definition, type_definition, " +
                "declaration, implementation, references, highlights. 'uri' is a workspace://local file URI and " +
                "'select' the coordinate selector {line, column} (1-based lines and columns, UTF-16 units); " +
                "results are workspace URIs at 1-based positions. Prefer this over guessing where a symbol lives."),
            CreateFunction(
                (Func<string, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)DocumentSymbolsAsync,
                "ide_document_symbols",
                "Returns the language service's symbol outline of one file: hierarchical symbols with their " +
                "1-based ranges, or flat symbol information, exactly as the provider shapes it. " +
                "'uri' is a workspace://local file URI. Prefer this over reading whole files to find structure."),
            CreateFunction(
                (Func<string, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)WorkspaceSymbolsAsync,
                "ide_workspace_symbols",
                "Searches the language service's workspace-wide symbol index by fuzzy 'query' and returns symbol " +
                "information with 1-based workspace URIs and positions. Prefer this over text search when looking " +
                "for a type, function, or member by name."),
            CreateFunction(
                (Func<string, JsonElement, string, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)RenameAsync,
                "ide_rename",
                "Renames the symbol at one position through the language service and returns the resulting workspace " +
                "edit as data — nothing is written; apply it with ide_apply_edit. 'uri' is a workspace://local file URI, " +
                "'select' the coordinate or anchor selector (1-based), 'newName' the symbol's new name. Unsaved buffers " +
                "are supported; keep the returned versions map when applying the computed edit."),
            CreateFunction(
                (Func<string, JsonElement, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)CodeActionsAsync,
                "ide_code_actions",
                "Returns the code actions (quick fixes, refactors) the language service offers at one position, as data — " +
                "nothing is applied. 'uri' is a workspace://local file URI, 'select' the coordinate or anchor selector " +
                "(1-based). Actions carrying an edit can be applied by passing its 'changes' envelope to ide_apply_edit; " +
                "command-only actions are listed but cannot be executed."),
            CreateFunction(
                (Func<AIFunctionArguments, string, int?, bool?, CancellationToken, ValueTask<JsonElement>>)FormatDocumentAsync,
                "ide_format_document",
                "Formats the current editor document through the language service without saving it. " +
                "Computes and applies in one call. 'uri' is a " +
                "workspace://local file URI; optional tabSize (default 4) and insertSpaces (default true) shape the " +
                "formatting options. Unsaved buffers are supported; version conflicts reject the edit. Returns the per-file unified diff."),
            CreateFunction(
                (Func<AIFunctionArguments, string?, string?, CancellationToken, ValueTask<JsonElement>>)FsListAsync,
                "ide_fs_list",
                "Lists the IDE-side virtual file systems — remote workspaces and extension file systems that the " +
                "workspace tools cannot see. The root call (no uri) returns the folders as opaque id + platform URI " +
                "pairs; a folder call returns that folder's entries (pass a returned idefs:// URI back as-is; do " +
                "not construct or guess ids or paths). Use ide_fs_read and ide_fs_search with returned URIs."),
            CreateFunction(
                (Func<AIFunctionArguments, string, int?, int?, CancellationToken, ValueTask<JsonElement>>)FsReadAsync,
                "ide_fs_read",
                "Reads one virtual file as text (remote/extension file systems included) through the ide-capable " +
                "frontend. 'uri' is an idefs:// file URI from ide_fs_list; startLine (1-based) and maxLines window " +
                "the read like read_text. A document open with unsaved changes answers its editor text — the same " +
                "buffer-authoritative rule read_text serves under the bridge; clean or closed files answer the " +
                "saved provider state. An empty result means nothing was reported — not that the file is clean/empty."),
            CreateFunction(
                (Func<AIFunctionArguments, string, string, bool?, bool?, int?, string[]?, string[]?, bool?, CancellationToken, ValueTask<JsonElement>>)FsSearchAsync,
                "ide_fs_search",
                "Searches a virtual file system recursively with a literal query or bounded regular expression " +
                "(remote/extension file systems included), through the ide-capable frontend's provider scan. " +
                "'uri' is an idefs:// file or folder URI from ide_fs_list; matches carry idefs:// URIs with " +
                "1-based lines and columns. Results are bounded like search_text."),
            CreateFunction(
                (Func<JsonElement, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)ApplyEditAsync,
                "ide_apply_edit",
                "Applies one workspace edit to current editor documents without saving. 'edit' carries a 'changes' map " +
                "of workspace://local URIs to range/newText edits with 1-based positions, and optional 'versions' map " +
                "returned by ide_rename/code_actions. Keep that map to reject stale computed edits. The kernel validates " +
                "all targets, permissions, ranges and size bounds before one version-checked editor transaction. " +
                "Unsaved buffers are supported; failed validation or a version conflict rejects the whole edit."),

            CreateFunction(
                (Func<string, JsonElement, AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)RequestAsync,
                "ide_request",
                "Calls an IDE language-service request that the dedicated tools do not cover, from the fixed read " +
                "catalog: textDocument/signatureHelp, textDocument/foldingRange, textDocument/inlayHint, " +
                "textDocument/selectionRange, textDocument/semanticTokens/full, callHierarchy/* (prepare, " +
                "incomingCalls, outgoingCalls), typeHierarchy/* (prepare, supertypes, subtypes), and the " +
                "workspace fs reads maieutics/fs/local/read, maieutics/fs/local/list, and " +
                "maieutics/fs/local/search (kernel-translated " +
                "file:// URIs). 'method' is the catalog name; 'parameters' is the LSP-shaped params object " +
                "with workspace://local URIs. Position and range objects ({line, character}) use this suite's " +
                "1-based convention and are converted; foldingRange's bare startLine/endLine numbers are the " +
                "provider's own 0-based lines — pass those as returned. Write methods and unknown methods are " +
                "rejected without a round trip.")
        ];
    }

    /// <summary>The IDE tool functions; assembled into a run profile only while the gate
    /// reports a live announcing socket, but reserved by name even when hidden.</summary>
    internal IReadOnlyList<AIFunction> Functions { get; }

    /// <summary>How long one IDE request waits for the frontend's answer before the typed
    /// timeout. Internal-settable so integration tests shrink the wait.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal async Task SaveAllForSessionAsync(AgentSessionId sessionId, CancellationToken cancellationToken)
    {
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(ScriptInvocationContext)] = new ScriptInvocationContext(sessionId.Value.ToString("N"))
            }
        };
        _ = await SaveAllDocumentsAsync(arguments, cancellationToken).ConfigureAwait(false);
    }

    [Description("Saves all dirty documents across every project of the IDE workspace before disk-based builds/tests.")]
    private async ValueTask<JsonElement> SaveAllDocumentsAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected(arguments);
        var announce = ResolveDocumentAnnouncer(arguments);
        var answer = await SendAsync(announce, "maieutics/documents/dirty", BuildObject(), cancellationToken).ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("documents", out var entries) ||
            entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 256)
            throw new AgentToolException("ide_result_invalid", "The editor returned an invalid save target list.");
        var snapshot = CaptureWorkspace(arguments);
        var uris = new HashSet<string>(StringComparer.Ordinal);
        var targets = new List<IdeDocumentSaveTarget>(entries.GetArrayLength());
        foreach (var entry in entries.EnumerateArray())
        {
            IdeDocumentSaveTargetPayload? payload;
            try { payload = entry.Deserialize(IdeFunctionJsonContext.Default.IdeDocumentSaveTargetPayload); }
            catch (JsonException) { throw new AgentToolException("ide_result_invalid", "The editor returned malformed save targets."); }
            if (payload is null || payload.Uri is null || payload.Version < 1 || payload.Kind is not ("text" or "notebook") ||
                !Uri.TryCreate(payload.Uri, UriKind.Absolute, out var physical) || physical.Scheme != "file" ||
                !uris.Add(payload.Uri) || !snapshot.TryMapPhysicalToWorkspaceUri(physical.LocalPath, out var workspaceUri) || workspaceUri is null)
                throw new AgentToolException("ide_edit_rejected", "A save target is invalid or outside the agent workspace.");
            targets.Add(new IdeDocumentSaveTarget(payload.Uri, payload.Version, payload.Kind));
            _workspaceEdits.AuthorizeDocumentSave(workspaceUri, arguments);
        }
        var parameters = JsonSerializer.SerializeToElement(new IdeDocumentSaveParams(targets),
            IdeFunctionJsonContext.Default.IdeDocumentSaveParams);
        var result = await SendAsync(announce, "maieutics/documents/save", parameters, cancellationToken).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.String || !result.TryGetProperty("saved", out var saved) || saved.ValueKind != JsonValueKind.Array)
            throw new AgentToolException("ide_result_invalid", "The editor returned an invalid save result.");
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in saved.EnumerateArray())
        {
            if (uri.ValueKind != JsonValueKind.String || uri.GetString() is not { } text || !uris.Contains(text) || !confirmed.Add(text))
                throw new AgentToolException("ide_result_invalid", "The editor returned an invalid saved-document list.");
        }
        if (status.GetString() == "saved" && !confirmed.SetEquals(uris))
            throw new AgentToolException("ide_result_invalid", "The editor did not confirm every requested document was saved.");
        if (status.GetString() != "saved")
        {
            var conflict = result.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() == "conflict";
            var failedUri = result.TryGetProperty("failedUri", out var failed) && failed.ValueKind == JsonValueKind.String
                ? TranslateString(snapshot, failed.GetString() ?? "unknown document", outgoing: false)
                : "unknown document";
            if (failedUri.Length > 512) failedUri = failedUri[..512];
            throw new AgentToolException(conflict ? "ide_document_conflict" : "ide_save_failed",
                $"Workspace save failed for '{failedUri}' after {saved.GetArrayLength()} successful save(s); unsaved documents remain. " +
                "The dependent command was not started. Re-read the IDE state and retry saving before building/testing.");
        }
        return TranslateIncoming(snapshot, result);
    }

    [Description("Reads the IDE Problems list for the workspace or one document.")]
    private async ValueTask<JsonElement> DiagnosticsAsync(
        AIFunctionArguments arguments,
        [Description("Optional workspace://local file URI to drill into; omit for the workspace aggregate view.")]
        string? uri = null,
        [Description("Optional minimum severity to include: error, warning, information, or hint. Omit for all.")]
        string? minSeverity = null,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        var threshold = ParseSeverity(minSeverity);
        JsonElement parameters;
        string? requestedUri = null;
        if (uri is not null)
        {
            var resolved = ResolveDocumentUri(snapshot, uri);
            requestedUri = resolved.WorkspaceUri;
            parameters = BuildObject(("uri", resolved.FileUri));
        }
        else
        {
            parameters = BuildObject();
        }

        var answer = await SendAsync(announce, "maieutics/problems", parameters, cancellationToken).ConfigureAwait(false);
        return requestedUri is null
            ? BuildWorkspaceDiagnostics(snapshot, answer, threshold)
            : BuildDocumentDiagnostics(snapshot, answer, requestedUri, threshold);
    }

    [Description("Returns the language service's hover information at one position.")]
    private async ValueTask<JsonElement> HoverAsync(
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        [Description("Selector: {\"line\": 42, \"column\": 7} coordinates, {\"anchor\": [lines], \"occurrence?\"} (1-based, must be unique), or {\"patch\": \"…\"} (V4A or git diff; its context lines locate the position).")]
        JsonElement select,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        var resolved = ResolveDocumentUri(snapshot, uri);
        var (line, character) = await ResolvePositionAsync(resolved, select, announce, cancellationToken);
        var parameters = BuildPositionParams(resolved.FileUri, line, character);
        var answer = await SendAsync(announce, "textDocument/hover", parameters, cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Navigates the language service from one position.")]
    private async ValueTask<JsonElement> NavigateAsync(
        [Description("One of: definition, type_definition, declaration, implementation, references, highlights.")]
        string kind,
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        [Description("Selector: {\"line\": 42, \"column\": 7} coordinates, {\"anchor\": [lines], \"occurrence?\"} (1-based, must be unique), or {\"patch\": \"…\"} (V4A or git diff; its context lines locate the position).")]
        JsonElement select,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        var method = kind switch
        {
            "definition" => "textDocument/definition",
            "type_definition" => "textDocument/typeDefinition",
            "declaration" => "textDocument/declaration",
            "implementation" => "textDocument/implementation",
            "references" => "textDocument/references",
            "highlights" => "textDocument/documentHighlight",
            _ => throw new AgentToolException(
                "ide_kind_unknown",
                $"Unknown navigate kind '{kind}'. Use definition, type_definition, declaration, implementation, references, or highlights."),
        };
        var resolved = ResolveDocumentUri(snapshot, uri);
        var (line, character) = await ResolvePositionAsync(resolved, select, announce, cancellationToken);
        var parameters = method == "textDocument/references"
            ? BuildPositionParams(
                resolved.FileUri,
                line,
                character,
                [("context", JsonDocument.Parse("""{"includeDeclaration":true}""").RootElement)])
            : BuildPositionParams(resolved.FileUri, line, character);
        var answer = await SendAsync(announce, method, parameters, cancellationToken).ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Returns the language service's symbol outline of one document.")]
    private async ValueTask<JsonElement> DocumentSymbolsAsync(
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        var resolved = ResolveDocumentUri(snapshot, uri);
        var parameters = BuildObject(("uri", resolved.FileUri));
        var answer = await SendAsync(announce, "textDocument/documentSymbol", parameters, cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Searches the language service's workspace-wide symbol index by query.")]
    private async ValueTask<JsonElement> WorkspaceSymbolsAsync(
        [Description("The symbol query (fuzzy, as the language service interprets it).")]
        string query,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var parameters = BuildObject(("query", query));
        var answer = await SendAsync(announce, "workspace/symbol", parameters, cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Calls one read-catalog IDE request the dedicated tools do not cover.")]
    private async ValueTask<JsonElement> RequestAsync(
        [Description("A method from the read catalog, e.g. textDocument/signatureHelp or callHierarchy/prepare.")]
        string method,
        [Description("The LSP-shaped params object; workspace://local URIs and 1-based positions are converted.")]
        JsonElement parameters,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        if (!IdeMethodCatalog.ReadMethods.Contains(method))
            throw new AgentToolException(
                "ide_method_unsupported",
                $"The method '{method}' is not in the read catalog; write-group methods join in a later stage.");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new AgentToolException("ide_invalid_arguments", "The parameters must be a JSON object.");

        var answer = await SendAsync(announce, method, TranslateOutgoing(snapshot, parameters), cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Renames a symbol; returns the workspace edit as data without writing.")]
    private async ValueTask<JsonElement> RenameAsync(
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        [Description("Selector: coordinates {\"line\": 42, \"column\": 7} or an anchor block (1-based).")]
        JsonElement select,
        [Description("The symbol's new name.")]
        string newName,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveDocumentAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var resolved = ResolveDocumentUri(snapshot, uri, documentBased: true);
        var (line, character) = await ResolvePositionAsync(resolved, select, announce, cancellationToken, documentBased: true).ConfigureAwait(true);
        var parameters = BuildRenameParams(resolved.FileUri, line, character, newName);
        var answer = await SendAsync(announce, "textDocument/rename", parameters, cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Returns the code actions at one position as data without applying anything.")]
    private async ValueTask<JsonElement> CodeActionsAsync(
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        [Description("Selector: coordinates {\"line\": 42, \"column\": 7} or an anchor block (1-based).")]
        JsonElement select,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveDocumentAnnouncer(arguments);
        EnsureConnected(arguments);
        var snapshot = CaptureWorkspace(arguments);
        var resolved = ResolveDocumentUri(snapshot, uri, documentBased: true);
        var (line, character) = await ResolvePositionAsync(resolved, select, announce, cancellationToken, documentBased: true).ConfigureAwait(true);
        var parameters = BuildPositionParams(
            resolved.FileUri,
            line,
            character,
            [("context", EmptyDiagnosticsContext())]);
        var answer = await SendAsync(announce, "textDocument/codeAction", parameters, cancellationToken)
            .ConfigureAwait(false);
        return TranslateIncoming(snapshot, answer);
    }

    [Description("Formats the current editor document without saving it.")]
    private async ValueTask<JsonElement> FormatDocumentAsync(
        AIFunctionArguments arguments,
        [Description("A workspace://local file URI, as returned by other tools.")]
        string uri,
        [Description("Spaces per tab for the formatting options. Defaults to 4.")]
        int? tabSize = null,
        [Description("Indent with spaces rather than tabs. Defaults to true.")]
        bool? insertSpaces = null,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveDocumentAnnouncer(arguments);
        EnsureConnected(arguments);
        var workspaceSnapshot = CaptureWorkspace(arguments);
        var resolved = ResolveDocumentUri(workspaceSnapshot, uri, documentBased: true);
        var snapshot = await ReadDocumentAsync(announce, resolved, cancellationToken).ConfigureAwait(false);
        var parameters = BuildFormatParams(resolved.FileUri, tabSize ?? 4, insertSpaces ?? true);
        var answer = await SendAsync(announce, "textDocument/formatting", parameters, cancellationToken)
            .ConfigureAwait(false);
        var edits = TranslateIncoming(workspaceSnapshot, answer);
        if (edits.ValueKind != JsonValueKind.Array)
            throw new AgentToolException("ide_result_invalid", "The formatting answer is not an edit list.");
        if (edits.GetArrayLength() == 0)
            return JsonSerializer.SerializeToElement(
                new IdeApplyEditsValue("unchanged", []),
                IdeFunctionJsonContext.Default.IdeApplyEditsValue);
        var rawEdits = ImmutableArray.CreateBuilder<IdeRawEdit>();
        foreach (var entry in edits.EnumerateArray())
        {
            var (startLine, startCharacter, endLine, endCharacter, newText) =
                ParseTextEditsEntry(entry, resolved.WorkspaceUri);
            rawEdits.Add(new IdeRawEdit(startLine, startCharacter, endLine, endCharacter, newText));
        }

        return await ApplyTargetsAsync(
            announce,
            [new IdeEditTarget(resolved.WorkspaceUri, rawEdits.ToImmutable(), snapshot.Version)],
            arguments,
            cancellationToken,
            snapshot).ConfigureAwait(true);
    }

    [Description("Applies one workspace edit to current editor documents without saving.")]
    private async ValueTask<JsonElement> ApplyEditAsync(
        [Description("A changes map of workspace://local URIs to range/newText edits, with 1-based positions, " +
                     "plus the optional versions map returned by IDE compute tools. Applies to unsaved editor buffers without saving.")]
        JsonElement edit,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveDocumentAnnouncer(arguments);
        EnsureConnected(arguments);
        var targets = IdeWorkspaceEdit.ParseEnvelope(edit);
        return await ApplyTargetsAsync(announce, targets, arguments, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Validates the complete edit against current editor snapshots,
    /// then applies one version-checked editor transaction. Disk is never a fallback.</summary>
    private async ValueTask<JsonElement> ApplyTargetsAsync(
        Func<AIContent, CancellationToken, ValueTask>? announce,
        ImmutableArray<IdeEditTarget> targets,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken,
        IdeDocumentSnapshot? computedSnapshot = null)
    {
        var workspaceSnapshot = CaptureWorkspace(arguments);
        var documents = new List<IdeDocumentReplacement>();
        var applied = new List<WriteTextResult>();
        long transactionBytes = 0;
        foreach (var target in targets)
        {
            var resolved = ResolveDocumentUri(workspaceSnapshot, target.WorkspaceUri, documentBased: true);
            var snapshot = await ReadDocumentAsync(announce, resolved, cancellationToken).ConfigureAwait(false);
            if (target.Version is { } version && version != snapshot.Version)
                throw new AgentToolException("ide_document_conflict", "The document changed since the edit was computed; recompute the edit.");
            if (computedSnapshot is { } original && original.Content != snapshot.Content)
                throw new AgentToolException("ide_document_conflict", "The document content changed during computation; recompute the edit.");
            var content = IdeWorkspaceEdit.ComputeContent(target, snapshot.Content);
            transactionBytes += Encoding.UTF8.GetByteCount(snapshot.Content) + Encoding.UTF8.GetByteCount(content);
            if (transactionBytes > IdeSelector.MaxScanBytes)
                throw new AgentToolException("ide_edit_rejected", "Document transaction exceeds 8 MiB.");
            applied.Add(_workspaceEdits.PrepareDocumentEdit(target.WorkspaceUri, snapshot.Content, content, arguments));
            documents.Add(new IdeDocumentReplacement(resolved.FileUri, snapshot.Version,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.Content))), content));
        }

        var parameters = JsonSerializer.SerializeToElement(new IdeDocumentApplyParams(documents),
            IdeFunctionJsonContext.Default.IdeDocumentApplyParams);
        var answer = await SendAsync(announce, "maieutics/documents/apply", parameters, cancellationToken).ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.Object ||
            !answer.TryGetProperty("applied", out var accepted) || accepted.ValueKind != JsonValueKind.True)
            throw new AgentToolException("ide_result_invalid", "The editor did not acknowledge the document transaction.");
        return JsonSerializer.SerializeToElement(new IdeApplyEditsValue("applied", applied),
            IdeFunctionJsonContext.Default.IdeApplyEditsValue);
    }

    private async ValueTask<IdeDocumentSnapshot> ReadDocumentAsync(
        Func<AIContent, CancellationToken, ValueTask>? announce,
        ResolvedDocument resolved,
        CancellationToken cancellationToken)
    {
        var parameters = JsonSerializer.SerializeToElement(new IdeDocumentReadParams([resolved.FileUri]),
            IdeFunctionJsonContext.Default.IdeDocumentReadParams);
        var answer = await SendAsync(announce, "maieutics/documents/read", parameters, cancellationToken).ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("documents", out var documents) ||
            documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() != 1)
            throw new AgentToolException("ide_result_invalid", "The editor did not return one document snapshot.");
        IdeDocumentSnapshotPayload? payload;
        try { payload = documents[0].Deserialize(IdeFunctionJsonContext.Default.IdeDocumentSnapshotPayload); }
        catch (JsonException) { throw new AgentToolException("ide_result_invalid", "The editor returned a malformed document snapshot."); }
        if (payload is null || payload.Uri is null || payload.Content is null ||
            payload.Uri != resolved.FileUri || payload.Version < 1 ||
            Encoding.UTF8.GetByteCount(payload.Content) > IdeSelector.MaxScanBytes)
            throw new AgentToolException("ide_result_invalid", "The editor returned an invalid document snapshot.");
        return new IdeDocumentSnapshot(payload.Content, payload.Version);
    }

    private static JsonElement BuildRenameParams(string fileUri, int line, int character, string newName)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("uri", fileUri);
            writer.WriteStartObject("position");
            writer.WriteNumber("line", line);
            writer.WriteNumber("character", character);
            writer.WriteEndObject();
            writer.WriteString("newName", newName);
            writer.WriteEndObject();
        }

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    private static JsonElement BuildFormatParams(string fileUri, int tabSize, bool insertSpaces)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("uri", fileUri);
            writer.WriteStartObject("options");
            writer.WriteNumber("tabSize", tabSize);
            writer.WriteBoolean("insertSpaces", insertSpaces);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    private static JsonElement EmptyDiagnosticsContext()
    {
        using var document = JsonDocument.Parse("""{"diagnostics":[]}""");
        return document.RootElement.Clone();
    }

    /// <summary>Parses one wire text edit (1-based after the incoming
    /// translation) into the raw-edit form the apply core validates; failures
    /// name the target file.</summary>
    private static (int StartLine, int StartCharacter, int EndLine, int EndCharacter, string NewText)
        ParseTextEditsEntry(JsonElement entry, string targetUri)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("range", out var range) ||
            range.ValueKind != JsonValueKind.Object ||
            !TryReadPosition(range, "start", out var startLine, out var startCharacter) ||
            !TryReadPosition(range, "end", out var endLine, out var endCharacter) ||
            !entry.TryGetProperty("newText", out var newText) ||
            newText.ValueKind != JsonValueKind.String)
            throw new AgentToolException(
                "ide_result_invalid",
                $"The formatting edit for '{targetUri}' is not a range+newText pair.");

        return (startLine, startCharacter, endLine, endCharacter, newText.GetString()!);
    }

    private static bool TryReadPosition(JsonElement range, string side, out int line, out int character)
    {
        line = 0;
        character = 0;
        return range.TryGetProperty(side, out var position) &&
               position.ValueKind == JsonValueKind.Object &&
               position.TryGetProperty("line", out var lineElement) &&
               lineElement.ValueKind == JsonValueKind.Number &&
               lineElement.TryGetInt32(out line) &&
               position.TryGetProperty("character", out var characterElement) &&
               characterElement.ValueKind == JsonValueKind.Number &&
               characterElement.TryGetInt32(out character);
    }

    // ---------- stage E: virtual file systems (decision 11) ----------
    private const string IdeFsUriPrefix = "idefs:///";

    /// <summary>Validates one <c>idefs:///&lt;folderId&gt;/&lt;segments…&gt;</c> URI and splits it.
    /// This is the kernel-side half of the containment contract (ADR 0042 decision
    /// 11): the id segment must be the opaque ASCII token shape the frontend
    /// assigns, every following segment must satisfy the workspace segment
    /// syntax (no empty/./.. segments, no separators, no control characters) —
    /// rejection here happens before the bridge is ever engaged. Failures are
    /// typed `ide_invalid_arguments`.</summary>
    internal static (string FolderId, string[] Segments) ParseIdeFsUri(string uri)
    {
        const string prefix = IdeFsUriPrefix;
        if (string.IsNullOrWhiteSpace(uri) ||
            !uri.StartsWith(prefix, StringComparison.Ordinal) ||
            uri.Length <= prefix.Length)
            throw new AgentToolException(
                "ide_invalid_arguments",
                $"The uri must be {prefix}<folderId>/<path> (note the empty authority's third slash).");

        var rest = uri[prefix.Length..];
        var separator = rest.IndexOf('/');
        var folderId = separator < 0 ? rest : rest[..separator];
        if (folderId.Length is < 2 or > 24 ||
            folderId.Any(static character => character is < '0' or > 'z' || character is > '9' and < 'a'))
            throw new AgentToolException(
                "ide_invalid_arguments",
                $"The folder id '{folderId}' is not the frontend's opaque token shape ([a-z0-9]+). Re-list the roots.");

        var segments = separator < 0
            ? Array.Empty<string>()
            : rest[(separator + 1)..].Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Contains('\\') ||
                segment.Any(static character => character < ' '))
                throw new AgentToolException(
                    "ide_invalid_arguments",
                    $"The path segment is not a valid workspace-path segment.");
        }

        return (folderId, segments);
    }

    /// <summary>Lists the IDE-side virtual file system: the root call (no uri)
    /// answers the folders themselves — an intentionally small, bounded set;
    /// a folder call answers one folder's entries as a keyset page (the
    /// `list_directory` shape). No recursion, no traversal outside the named
    /// folder: containment is structural (ADR 0042 decision 11).</summary>
    private async ValueTask<JsonElement> FsListAsync(
        AIFunctionArguments arguments,
        [Description("Optional idefs:// folder URI; omit to list the folders themselves.")]
        string? uri = null,
        [Description("Optional keyset cursor: the last entry name of the previous page.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        string? folderId = null;
        string[] segments = [];
        if (uri is not null)
        {
            (folderId, segments) = ParseIdeFsUri(uri);
            if (segments.Length == 0)
                throw new AgentToolException(
                    "ide_invalid_arguments",
                    "Use the root call (no uri) to list folders; folder enumeration takes a path inside one folder.");
        }

        EnsureConnected(arguments);

        var parameters = JsonSerializer.SerializeToElement(
            new IdeFsListParams(folderId, segments, cursor),
            IdeFunctionJsonContext.Default.IdeFsListParams);
        return await SendAsync(announce, "maieutics/fs/list", parameters, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reads one virtual file as text: the bridge answers the decoded
    /// full text (bounded at 1 MiB by the frontend), the kernel windows it with
    /// the read_text conventions — 1-based startLine, at most 1000 lines per
    /// call, nextStartLine when more lines remain.</summary>
    private async ValueTask<JsonElement> FsReadAsync(
        AIFunctionArguments arguments,
        [Description("An idefs:// file URI, as returned by ide_fs_list.")]
        string uri,
        [Description("First line of the window (1-based). Defaults to 1.")]
        int? startLine = null,
        [Description("Lines to return (default 200, max 1000).")]
        int? maxLines = null,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        var (folderId, segments) = ParseIdeFsUri(uri);
        if (segments.Length == 0)
            throw new AgentToolException("ide_invalid_arguments", "The uri must address a file inside a folder.");

        EnsureConnected(arguments);

        var parameters = JsonSerializer.SerializeToElement(
            new IdeFsReadParams(folderId, segments, startLine, maxLines),
            IdeFunctionJsonContext.Default.IdeFsReadParams);
        var answer = await SendAsync(announce, "maieutics/fs/read", parameters, cancellationToken)
            .ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.Object ||
            !answer.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String)
            throw new AgentToolException("ide_result_invalid", "The read answer carries no text content.");

        var text = content.GetString() ?? string.Empty;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var start = startLine is { } s and >= 1 ? Math.Min(s - 1, lines.Length) : 0;
        var count = Math.Min(maxLines is { } m and > 0 ? m : 200, 1_000);
        var window = lines.Skip(start).Take(count).ToArray();
        var next = start + window.Length;
        return JsonSerializer.SerializeToElement(
            new IdeFsReadValue(
                uri,
                string.Join('\n', window),
                next < lines.Length ? next + 1 : null,
                lines.Length),
            IdeFunctionJsonContext.Default.IdeFsReadValue);
    }

    /// <summary>Searches one virtual file system tree (decision 11's deferred
    /// search, landed on the decision-12 scan contract): the frontend walks the
    /// folder through its FileSystemProviders with the same bounds as the local
    /// search, and the kernel maps the answered relative paths back onto the
    /// idefs:// domain with 1-based positions.</summary>
    private async ValueTask<JsonElement> FsSearchAsync(
        AIFunctionArguments arguments,
        [Description("An idefs:// file or folder URI, as returned by ide_fs_list.")]
        string uri,
        [Description("The non-empty literal or regular-expression query.")]
        string query,
        [Description("Whether query is a regular expression. Defaults to false.")]
        bool? regex = null,
        [Description("Whether matching is case-sensitive. Defaults to true.")]
        bool? caseSensitive = null,
        [Description("The maximum number of matches to return, from 1 through 200.")]
        int? maxResults = null,
        [Description("Globs a file's relative path must match (rg style: **, *, ?; a pattern without a slash matches the file name at any depth). At most 16.")]
        string[]? include = null,
        [Description("Globs a file's relative path must not match. At most 16.")]
        string[]? exclude = null,
        [Description("Whether the frontend's fast search respects VCS ignore files. Defaults to true; only the frontend's fast search implements this.")]
        bool? respectIgnore = null,
        CancellationToken cancellationToken = default)
    {
        var announce = ResolveAnnouncer(arguments);
        var (folderId, segments) = ParseIdeFsUri(uri);
        if (string.IsNullOrEmpty(query))
            throw new AgentToolException("ide_invalid_arguments", "query is required and cannot be empty.");

        var requestedMaximumResults = maxResults ?? 200;
        if (requestedMaximumResults is < 1 or > 200)
            throw new AgentToolException(
                "ide_invalid_arguments",
                "maxResults must be between 1 and 200.");
        if (regex is true && query.Length > 512)
            throw new AgentToolException(
                "ide_invalid_arguments",
                "Regular expression queries cannot exceed 512 characters.");
        foreach (var filters in new[] { include, exclude })
        {
            if (filters is null) continue;
            if (filters.Length > 16)
                throw new AgentToolException(
                    "ide_invalid_arguments",
                    "At most 16 include/exclude globs are accepted per search.");
            foreach (var pattern in filters)
            {
                if (pattern.Length == 0 || pattern.Length > 128 || pattern.Contains('\0'))
                    throw new AgentToolException("ide_invalid_arguments", "Search globs must be 1-128 characters.");
            }
        }

        EnsureConnected(arguments);

        var parameters = JsonSerializer.SerializeToElement(
            new IdeFsSearchParams(folderId, segments, query, regex is true, caseSensitive is not false, requestedMaximumResults, include, exclude, respectIgnore is not false),
            IdeFunctionJsonContext.Default.IdeFsSearchParams);
        var answer = await SendAsync(announce, "maieutics/fs/search", parameters, cancellationToken)
            .ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.Object ||
            !answer.TryGetProperty("matches", out var matches) ||
            matches.ValueKind != JsonValueKind.Array)
            throw new AgentToolException("ide_result_invalid", "The search answer is not the documented shape.");

        var built = new List<JsonElement>();
        foreach (var match in matches.EnumerateArray())
        {
            if (match.ValueKind != JsonValueKind.Object ||
                !match.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                !match.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
                !match.TryGetProperty("column", out var column) || column.ValueKind != JsonValueKind.Number ||
                !match.TryGetProperty("preview", out var preview) || preview.ValueKind != JsonValueKind.String)
                throw new AgentToolException("ide_result_invalid", "A search match is not the documented shape.");

            var relative = (path.GetString() ?? string.Empty).Split('/');
            if (relative.Any(static segment => segment.Length == 0 || segment is "." or ".."))
                continue;

            // The answered path is relative to the searched root, so the match's
            // addressable URI is the folder id, the root's own segments, then it.
            var matchUri = $"idefs:///{folderId}/{string.Join("/", segments.Concat(relative))}";
            built.Add(JsonSerializer.SerializeToElement(
                new IdeFsSearchMatchValue(
                    matchUri,
                    line.GetInt32(),
                    column.GetInt32(),
                    preview.GetString()!),
                IdeFunctionJsonContext.Default.IdeFsSearchMatchValue));
        }

        var truncated = answer.TryGetProperty("truncated", out var truncatedElement) &&
                        truncatedElement.ValueKind == JsonValueKind.True;
        return JsonSerializer.SerializeToElement(
            new IdeFsSearchValue(
                uri,
                [.. built],
                truncated,
                answer.TryGetProperty("scannedBytes", out var scanned) && scanned.ValueKind == JsonValueKind.Number
                    ? scanned.GetInt64()
                    : 0),
            IdeFunctionJsonContext.Default.IdeFsSearchValue);
    }

    /// <summary>Resolves the announcement path for this call: an agent run
    /// context announces through the run stream (sequenced, replayable
    /// progress); a script/plugin invocation has no run to ride, so the
    /// request pushes directly to the announcing sockets — unordered, not
    /// replayed, private to announcers (ADR 0042 decision 10 as amended by
    /// stage D). The answer endpoint is identical on both paths.</summary>
    private Func<AIContent, CancellationToken, ValueTask>? ResolveAnnouncer(AIFunctionArguments arguments)
    {
        if (arguments.Context?.TryGetValue(typeof(AgentToolContext), out var value) == true &&
            value is AgentToolContext context)
        {
            return (content, token) => context.ReportProgressAsync(content, token);
        }

        return null;
    }

    /// <summary>One editing call stays on one live frontend authority. Document
    /// mutations are never broadcast or replayed through the run's progress stream.</summary>
    private Func<AIContent, CancellationToken, ValueTask> ResolveDocumentAnnouncer(AIFunctionArguments arguments)
    {
        var authority = _sockets.TryGetAuthority(WorkspaceToolCalls.TryGetSessionId(arguments))
            ?? throw new AgentToolException("ide_unavailable", "No editor authority is available for this session.");
        return async (content, token) =>
        {
            if (content is not DataContent data)
                throw new AgentToolException("ide_result_invalid", "Expected an IDE request payload.");
            using var payload = JsonDocument.Parse(data.Data);
            var frame = new FrontendEventFrame("ide.request", Data: payload.RootElement.GetProperty("ideRequest").Clone());
            if (!await _sockets.TrySendToAsync(authority.RegistrationId, frame, token).ConfigureAwait(false))
                throw new AgentToolException("ide_unavailable", "The editor authority disconnected; recompute the edit after reconnecting.");
        };
    }

    private async ValueTask<JsonElement> SendAsync(
        Func<AIContent, CancellationToken, ValueTask>? announce,
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        var registration = _requests.Begin();
        try
        {
            var envelope = JsonSerializer.SerializeToElement(
                new IdeRequestEnvelope(
                    new IdeRequestPayload(registration.RequestId, method, parameters)),
                IdeFunctionJsonContext.Default.IdeRequestEnvelope);
            if (announce is null)
            {
                var sent = await _sockets
                    .TrySendToAnnouncingAsync(new FrontendEventFrame("ide.request", Data: envelope.GetProperty("ideRequest").Clone()), cancellationToken)
                    .ConfigureAwait(false);
                if (!sent)
                    throw new AgentToolException(
                        "ide_unavailable",
                        "No announcing frontend accepted the ide request (the announcing socket may have just disconnected). Retry.");
            }
            else
            {
                var payload = JsonSerializer.Serialize(
                    envelope,
                    IdeFunctionJsonContext.Default.JsonElement);
                await announce(
                    new DataContent(Encoding.UTF8.GetBytes(payload), "application/json"),
                    cancellationToken).ConfigureAwait(false);
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(RequestTimeout);
            IdeRequestAnswer answer;
            try
            {
                answer = await registration.Completion.WaitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AgentToolException(
                    "ide_timeout",
                    $"The IDE frontend did not answer '{method}' within {RequestTimeout.TotalSeconds:N0} seconds " +
                    "(the language service may still be loading). Retry once before giving up.");
            }

            if (answer.ErrorCode is { } code)
                throw new AgentToolException(code, answer.ErrorMessage ?? "The IDE request failed.");

            return answer.Value
                   ?? throw new AgentToolException("ide_result_invalid", "The IDE frontend answered without a value.");
        }
        finally
        {
            // Every exit — answer, timeout, cancellation — drops the entry, so a late or
            // replayed answer always renders as a typed 404 at the answer endpoint.
            _requests.Abandon(registration.RequestId);
        }
    }

    /// <summary>Script-tool invocations (REPL, ide.query) carry no agent tool
    /// context; when the control host bound the calling connection's owning session
    /// (ADR 0042 decision 12), the gate checks that session — otherwise it degrades to
    /// the process-level check. Context-bearing agent calls keep the strict
    /// per-session check.</summary>
    private void EnsureConnected(AIFunctionArguments arguments)
    {
        if (arguments.Context?.TryGetValue(typeof(AgentToolContext), out var value) == true &&
            value is AgentToolContext context)
        {
            EnsureConnectedCore(context.SessionId.Value.ToString("N"));
            return;
        }

        if (ScriptInvocationContext.TryGet(arguments) is { SessionId: { } sessionId })
        {
            EnsureConnectedCore(sessionId);
            return;
        }

        if (!_gate.HasIdeFrontend)
            throw new AgentToolException(
                "ide_unavailable",
                "No frontend has announced IDE capability; the IDE tools need the extension host's events socket (ide=1).");
    }

    private void EnsureConnectedCore(string sessionId)
    {
        if (!_gate.IsIdeFrontendConnected(sessionId))
            throw new AgentToolException(
                "ide_unavailable",
                "No frontend connected to this session has announced IDE capability; the IDE tools need the " +
                "extension host's events socket (ide=1). Reconnect the frontend or work from the workspace tools.");
    }

    private WorkspaceSnapshot CaptureWorkspace(AIFunctionArguments arguments)
    {
        var sessionId = WorkspaceToolCalls.TryGetSessionId(arguments) is { } text &&
                        AgentSessionId.TryParse(text, out var parsed)
            ? parsed
            : (AgentSessionId?)null;
        return _workspaces.Resolve(sessionId).Capture();
    }

    private static ResolvedDocument ResolveDocumentUri(
        WorkspaceSnapshot workspace,
        string uri,
        bool documentBased = false)
    {
        try
        {
            if (!documentBased)
            {
                var resolved = workspace.Resolve(uri);
                if (resolved.IsDirectory)
                    throw new WorkspaceException("ide_invalid_arguments", "The uri must address a file, not a directory.");
                return new ResolvedDocument(resolved.FullPath, ToFileUri(resolved.FullPath), resolved.Uri,
                    WorkspaceSnapshot.ToDisplayPath(resolved.Segments));
            }
            var logical = workspace.ResolveLogical(uri, allowRoot: false);
            var fullPath = workspace.ToPhysicalPath(logical.Segments);
            return new ResolvedDocument(fullPath, ToFileUri(fullPath), logical.Uri, logical.DisplayPath);
        }
        catch (WorkspaceException exception)
        {
            throw new AgentToolException(exception.Code, exception.Message);
        }
    }

    /// <summary>Resolves one selector — coordinates (stage A), an anchor block
    /// or a patch (stage B) — to a 0-based position inside the resolved
    /// document. Anchor and patch forms need the file's lines for the
    /// unique-match locator (bounded at the read scan scale).</summary>
    private async ValueTask<(int Line, int Character)> ResolvePositionAsync(
        ResolvedDocument resolved,
        JsonElement select,
        Func<AIContent, CancellationToken, ValueTask>? announce,
        CancellationToken cancellationToken,
        bool documentBased = false)
    {
        JsonElement anchor = default;
        JsonElement patch = default;
        var hasAnchor = select.ValueKind == JsonValueKind.Object && select.TryGetProperty("anchor", out anchor);
        var hasPatch = select.ValueKind == JsonValueKind.Object && select.TryGetProperty("patch", out patch);
        if (hasAnchor && hasPatch)
            throw new AgentToolException("ide_invalid_arguments", "The selector 'anchor' and 'patch' forms are mutually exclusive.");
        if (hasAnchor)
        {
            if (anchor.ValueKind != JsonValueKind.Array)
                throw new AgentToolException("ide_invalid_arguments", "The selector 'anchor' must be an array of context lines.");
            var occurrence = 0;
            if (select.TryGetProperty("occurrence", out var occurrenceElement))
            {
                if (occurrenceElement.ValueKind != JsonValueKind.Number ||
                    !occurrenceElement.TryGetInt32(out var parsed))
                    throw new AgentToolException("ide_invalid_arguments", "The selector 'occurrence' must be a number.");
                occurrence = parsed;
            }

            // 0 means "not given" — the locator then requires a unique match.

            var anchorLines = ImmutableArray.CreateBuilder<string>(anchor.GetArrayLength());
            foreach (var entry in anchor.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                    throw new AgentToolException("ide_invalid_arguments", "Every selector 'anchor' entry must be a string.");
                anchorLines.Add(entry.GetString() ?? string.Empty);
            }

            var anchorFileLines = documentBased
                ? DocumentLines((await ReadDocumentAsync(announce, resolved, cancellationToken).ConfigureAwait(false)).Content)
                : await IdeSelector.ReadLinesAsync(resolved.FullPath, cancellationToken).ConfigureAwait(false);
            var anchorLine = IdeSelector.LocateAnchor(anchorFileLines, anchorLines.ToImmutable(), occurrence);
            return (anchorLine - 1, 0);
        }

        if (hasPatch)
        {
            if (patch.ValueKind != JsonValueKind.String)
                throw new AgentToolException(
                    "ide_invalid_arguments",
                    "The selector 'patch' must be a string holding a V4A or git unified diff.");
            var patchFileLines = documentBased
                ? DocumentLines((await ReadDocumentAsync(announce, resolved, cancellationToken).ConfigureAwait(false)).Content)
                : await IdeSelector.ReadLinesAsync(resolved.FullPath, cancellationToken).ConfigureAwait(false);
            var patchLine = IdeSelector.LocatePatch(patchFileLines, patch.GetString()!, resolved.DisplayPath);
            return (patchLine - 1, 0);
        }

        return ParseCoordinateSelect(select);
    }

    private static (int Line, int Character) ParseCoordinateSelect(JsonElement select)
    {
        if (select.ValueKind != JsonValueKind.Object)
            throw new AgentToolException(
                "ide_selector_unsupported",
                "The selector must be {line, column}, {anchor: [context lines], occurrence?}, or {patch: \"…\"}.");
        if (!select.TryGetProperty("line", out var lineElement) || lineElement.ValueKind != JsonValueKind.Number ||
            !lineElement.TryGetInt32(out var line) || line < 1)
            throw new AgentToolException("ide_invalid_arguments", "The selector needs a 1-based 'line' number.");

        var column = 1;
        if (select.TryGetProperty("column", out var columnElement))
        {
            if (columnElement.ValueKind != JsonValueKind.Number || !columnElement.TryGetInt32(out var parsed) ||
                parsed < 1)
                throw new AgentToolException("ide_invalid_arguments", "The selector 'column' must be a 1-based number.");
            column = parsed;
        }

        if (select.TryGetProperty("endLine", out _) || select.TryGetProperty("endColumn", out _))
            throw new AgentToolException(
                "ide_selector_unsupported",
                "Position tools take a single position; range selectors arrive in a later stage.");

        return (line - 1, column - 1);
    }

    private static string[] DocumentLines(string content) =>
        content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

    private static int? ParseSeverity(string? minSeverity)
    {
        return minSeverity switch
        {
            null => null,
            "error" => 0,
            "warning" => 1,
            "information" => 2,
            "hint" => 3,
            _ => throw new AgentToolException(
                "ide_invalid_arguments",
                "minSeverity must be one of: error, warning, information, hint."),
        };
    }

    private static JsonElement BuildWorkspaceDiagnostics(
        WorkspaceSnapshot snapshot,
        JsonElement answer,
        int? threshold)
    {
        var documents = ReadDocuments(answer, out var analyzedDocuments);
        var totals = new DiagnosticsTotals(0, 0, 0, 0);
        List<(string Uri, int Error, int Warning, int Information, int Hint)> files = [];
        var unmappedFiles = 0;

        foreach (var document in documents)
        {
            if (!TryMapDocumentUri(snapshot, document, out var mapped) || mapped is null)
            {
                unmappedFiles++;
                continue;
            }

            int error = 0, warning = 0, information = 0, hint = 0;
            foreach (var diagnostic in EnumerateDiagnostics(document))
            {
                if (!PassesSeverity(diagnostic, threshold)) continue;
                switch (SeverityOf(diagnostic))
                {
                    case 0: error++; break;
                    case 1: warning++; break;
                    case 2: information++; break;
                    default: hint++; break;
                }
            }

            if (error == 0 && warning == 0 && information == 0 && hint == 0) continue;
            files.Add((mapped, error, warning, information, hint));
            totals = new DiagnosticsTotals(
                totals.Error + error,
                totals.Warning + warning,
                totals.Information + information,
                totals.Hint + hint);
        }

        var ranked = files
            .OrderByDescending(static entry => entry.Error)
            .ThenByDescending(static entry => entry.Warning)
            .ThenByDescending(static entry => entry.Information)
            .ThenByDescending(static entry => entry.Hint)
            .ThenBy(static entry => entry.Uri, StringComparer.Ordinal)
            .Take(MaxAggregateFiles)
            .Select(static entry => new DiagnosticsFileCount(entry.Uri, entry.Error, entry.Warning, entry.Information, entry.Hint))
            .ToArray();

        var note = analyzedDocuments == 0
            ? "No diagnostics are currently reported by any provider — language services may not have analyzed " +
              "anything yet. Treat this as unknown state, not as a clean bill of health."
            : null;
        return JsonSerializer.SerializeToElement(
            new WorkspaceDiagnosticsValue(
                "workspace",
                totals,
                ranked,
                files.Count,
                unmappedFiles,
                analyzedDocuments,
                note),
            IdeFunctionJsonContext.Default.WorkspaceDiagnosticsValue);
    }

    private static JsonElement BuildDocumentDiagnostics(
        WorkspaceSnapshot snapshot,
        JsonElement answer,
        string requestedUri,
        int? threshold)
    {
        var documents = ReadDocuments(answer, out var analyzedDocuments);
        var diagnostics = new List<JsonElement>();
        foreach (var document in documents)
        {
            if (!TryMapDocumentUri(snapshot, document, out _)) continue;
            foreach (var diagnostic in EnumerateDiagnostics(document))
            {
                if (PassesSeverity(diagnostic, threshold)) diagnostics.Add(TranslateIncoming(snapshot, diagnostic));
            }
        }

        return JsonSerializer.SerializeToElement(
            new DocumentDiagnosticsValue("document", requestedUri, [.. diagnostics], analyzedDocuments),
            IdeFunctionJsonContext.Default.DocumentDiagnosticsValue);
    }

    private static JsonElement[] ReadDocuments(JsonElement answer, out int analyzedDocuments)
    {
        if (answer.ValueKind != JsonValueKind.Object ||
            !answer.TryGetProperty("documents", out var documents) ||
            documents.ValueKind != JsonValueKind.Array)
            throw new AgentToolException("ide_result_invalid", "The problems answer is not the documented shape.");

        analyzedDocuments = 0;
        if (answer.TryGetProperty("analyzedDocuments", out var analyzed) &&
            analyzed.ValueKind == JsonValueKind.Number &&
            analyzed.TryGetInt32(out var parsed) && parsed >= 0)
            analyzedDocuments = parsed;

        return [.. documents.EnumerateArray()];
    }

    private static bool TryMapDocumentUri(
        WorkspaceSnapshot snapshot,
        JsonElement document,
        out string? workspaceUri)
    {
        workspaceUri = null;
        if (document.ValueKind != JsonValueKind.Object ||
            !document.TryGetProperty("uri", out var uriElement) ||
            uriElement.ValueKind != JsonValueKind.String)
            return false;

        var physical = uriElement.GetString();
        if (physical is null || !physical.StartsWith(FileUriPrefix, StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(physical, UriKind.Absolute, out var parsed) || parsed.Scheme != "file") return false;
        return snapshot.TryMapPhysicalToWorkspaceUri(parsed.LocalPath, out workspaceUri);
    }

    private static IEnumerable<JsonElement> EnumerateDiagnostics(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object ||
            !document.TryGetProperty("diagnostics", out var diagnostics) ||
            diagnostics.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var diagnostic in diagnostics.EnumerateArray())
            if (diagnostic.ValueKind == JsonValueKind.Object)
                yield return diagnostic;
    }

    private static int SeverityOf(JsonElement diagnostic)
    {
        return diagnostic.TryGetProperty("severity", out var severity) &&
               severity.ValueKind == JsonValueKind.Number &&
               severity.TryGetInt32(out var value)
            ? Math.Clamp(value, 0, 3)
            : 2;
    }

    private static bool PassesSeverity(JsonElement diagnostic, int? threshold)
    {
        return threshold is not { } minimum || SeverityOf(diagnostic) <= minimum;
    }

    /// <summary>The kernel-side translation points (ADR 0042 decisions 4 and 5):
    /// outgoing requests map <c>workspace://local</c> URIs to their physical
    /// <c>file://</c> addresses and rewrite 1-based positions to LSP 0-based; incoming
    /// results map physical URIs back to workspace URIs and rewrite positions to 1-based.
    /// Untranslatable strings pass through unchanged — a file URI outside the workspace
    /// reaches the model only where no read tool can follow it.</summary>
    private static JsonElement TranslateOutgoing(WorkspaceSnapshot snapshot, JsonElement element) =>
        Translate(snapshot, element, outgoing: true);

    private static JsonElement TranslateIncoming(WorkspaceSnapshot snapshot, JsonElement element) =>
        Translate(snapshot, element, outgoing: false);

    private static JsonElement Translate(WorkspaceSnapshot snapshot, JsonElement element, bool outgoing)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteTranslated(snapshot, element, writer, outgoing, depth: 0);

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    private static void WriteTranslated(
        WorkspaceSnapshot snapshot,
        JsonElement element,
        Utf8JsonWriter writer,
        bool outgoing,
        int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(TranslateString(snapshot, element.GetString() ?? string.Empty, outgoing));
                return;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    // Property names carry URIs too (an LSP changes map is keyed
                    // by them), so names pass through the same translation.
                    writer.WritePropertyName(TranslateString(snapshot, property.Name, outgoing));
                    if (IsPositionValue(property.Value)) WriteShiftedPosition(property.Value, writer, outgoing);
                    else if (depth < MaxTranslationDepth) WriteTranslated(snapshot, property.Value, writer, outgoing, depth + 1);
                    else property.Value.WriteTo(writer);
                }

                writer.WriteEndObject();
                return;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    if (depth < MaxTranslationDepth) WriteTranslated(snapshot, item, writer, outgoing, depth + 1);
                    else item.WriteTo(writer);
                }

                writer.WriteEndArray();
                return;
            default:
                element.WriteTo(writer);
                return;
        }
    }

    private static bool IsPositionValue(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty("line", out var line) && line.ValueKind == JsonValueKind.Number &&
               element.TryGetProperty("character", out var character) && character.ValueKind == JsonValueKind.Number;
    }

    private static void WriteShiftedPosition(JsonElement position, Utf8JsonWriter writer, bool outgoing)
    {
        var shift = outgoing ? -1 : 1;
        writer.WriteStartObject();
        foreach (var property in position.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (property.Name is "line" or "character" &&
                property.Value.ValueKind == JsonValueKind.Number &&
                property.Value.TryGetInt32(out var value))
                writer.WriteNumberValue(value + shift);
            else
                property.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static string TranslateString(WorkspaceSnapshot snapshot, string value, bool outgoing)
    {
        if (outgoing)
        {
            if (!value.StartsWith(WorkspaceUriPrefix, StringComparison.Ordinal) &&
                !string.Equals(value, "workspace://local/", StringComparison.Ordinal))
                return value;
            try
            {
                return ToFileUri(snapshot.Resolve(value).FullPath);
            }
            catch (WorkspaceException exception)
            {
                throw new AgentToolException(
                    "ide_uri_unknown",
                    $"The uri '{value}' cannot be addressed by the IDE bridge: {exception.Message}");
            }
        }

        if (!value.StartsWith(FileUriPrefix, StringComparison.Ordinal)) return value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Scheme != "file") return value;
        return snapshot.TryMapPhysicalToWorkspaceUri(parsed.LocalPath, out var mapped) && mapped is not null
            ? mapped
            : value;
    }

    private static string ToFileUri(string fullPath) => new Uri(fullPath).AbsoluteUri;

    private static JsonElement BuildPositionParams(
        string fileUri,
        int line,
        int character,
        IReadOnlyList<(string Name, JsonElement Value)>? extra = null)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("uri", fileUri);
            writer.WriteStartObject("position");
            writer.WriteNumber("line", line);
            writer.WriteNumber("character", character);
            writer.WriteEndObject();
            foreach (var (name, value) in extra ?? [])
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    private static JsonElement BuildObject(params (string Name, string Value)[] properties)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in properties) writer.WriteString(name, value);
            writer.WriteEndObject();
        }

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    private static AIFunction CreateFunction(Delegate method, string name, string description)
    {
        return AIFunctionFactory.Create(
            method,
            BuiltInToolClassifications.Options(name, description, SerializerOptions));
    }

    private sealed record ResolvedDocument(string FullPath, string FileUri, string WorkspaceUri, string DisplayPath);
}

/// <summary>The <c>ide.request</c> payload carried as an application/json progress item on
/// the run's event stream: sequenced and replayable with the run's own events, answered at
/// <c>POST /v1/agent/ide/{requestId}</c> (ADR 0042 decision 1).</summary>
internal sealed record IdeRequestPayload(
    [property: JsonPropertyName("requestId")]
    string RequestId,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] JsonElement? Params);

/// <summary>The wire envelope around <see cref="IdeRequestPayload" />: the progress item's
/// JSON value is <c>{"ideRequest":{requestId,method,params}}</c>, the shape the extension
/// host's <c>extractIdeRequest</c> reads. The wrapper, not the bare payload, is the
/// published contract.</summary>
internal sealed record IdeRequestEnvelope(
    [property: JsonPropertyName("ideRequest")]
    IdeRequestPayload IdeRequest);

/// <summary>The maieutics/fs/list payload: a null FolderId is the root call
/// (folders themselves); otherwise the folder-relative segments to enumerate
/// with an optional keyset cursor.</summary>
internal sealed record IdeFsListParams(
    [property: JsonPropertyName("folderId")]
    string? FolderId,
    [property: JsonPropertyName("segments")]
    string[] Segments,
    [property: JsonPropertyName("cursor")] string? Cursor);

/// <summary>The maieutics/fs/read payload: folder-relative path plus the
/// read_text-style 1-based window.</summary>
internal sealed record IdeFsReadParams(
    [property: JsonPropertyName("folderId")]
    string FolderId,
    [property: JsonPropertyName("segments")]
    string[] Segments,
    [property: JsonPropertyName("startLine")]
    int? StartLine,
    [property: JsonPropertyName("maxLines")]
    int? MaxLines);

/// <summary>One virtual-file read answer: the requested window and the
/// next 1-based line when more lines remain.</summary>
internal sealed record IdeFsReadValue(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("content")]
    string Content,
    [property: JsonPropertyName("nextStartLine")]
    int? NextStartLine,
    [property: JsonPropertyName("totalLines")]
    int TotalLines);

/// <summary>The maieutics/fs/search payload: folder-relative root plus the
/// search_text-shaped literal/regex query under the shared bounded contract.</summary>
internal sealed record IdeFsSearchParams(
    [property: JsonPropertyName("folderId")]
    string FolderId,
    [property: JsonPropertyName("segments")]
    string[] Segments,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("regex")] bool Regex,
    [property: JsonPropertyName("caseSensitive")]
    bool CaseSensitive,
    [property: JsonPropertyName("maximumMatches")]
    int MaximumMatches,
    [property: JsonPropertyName("include")]
    string[]? Include,
    [property: JsonPropertyName("exclude")]
    string[]? Exclude,
    [property: JsonPropertyName("respectIgnore")]
    bool RespectIgnore);

/// <summary>One virtual search match: the idefs:// URI of the matching file with
/// the 1-based line/column and bounded preview.</summary>
internal sealed record IdeFsSearchMatchValue(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("preview")]
    string Preview);

/// <summary>One virtual search answer: the requested root, the bounded matches,
/// the truncation marker, and the scanned-bytes count the frontend reports.</summary>
internal sealed record IdeFsSearchValue(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("matches")]
    ImmutableArray<JsonElement> Matches,
    [property: JsonPropertyName("truncated")]
    bool Truncated,
    [property: JsonPropertyName("scannedBytes")]
    long ScannedBytes);

/// <summary>Workspace-wide diagnostics aggregate (ADR 0042 decision 8): severity totals,
/// the top files, and the analysis-state marker that keeps "nothing reported" from being
/// read as "no problems".</summary>
internal sealed record WorkspaceDiagnosticsValue(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("totals")] DiagnosticsTotals Totals,
    [property: JsonPropertyName("files")] IReadOnlyList<DiagnosticsFileCount> Files,
    [property: JsonPropertyName("totalFiles")]
    int TotalFiles,
    [property: JsonPropertyName("unmappedFiles")]
    int UnmappedFiles,
    [property: JsonPropertyName("analyzedDocuments")]
    int AnalyzedDocuments,
    [property: JsonPropertyName("note")] string? Note = null);

/// <summary>One document's diagnostics drill-down.</summary>
internal sealed record DocumentDiagnosticsValue(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("diagnostics")]
    IReadOnlyList<JsonElement> Diagnostics,
    [property: JsonPropertyName("analyzedDocuments")]
    int AnalyzedDocuments);

/// <summary>Severity counts for one file in the aggregate view.</summary>
internal sealed record DiagnosticsFileCount(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("error")] int Error,
    [property: JsonPropertyName("warning")]
    int Warning,
    [property: JsonPropertyName("information")]
    int Information,
    [property: JsonPropertyName("hint")] int Hint);

/// <summary>Workspace severity totals.</summary>
internal sealed record DiagnosticsTotals(
    [property: JsonPropertyName("error")] int Error,
    [property: JsonPropertyName("warning")]
    int Warning,
    [property: JsonPropertyName("information")]
    int Information,
    [property: JsonPropertyName("hint")] int Hint);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IdeRequestPayload))]
[JsonSerializable(typeof(IdeRequestEnvelope))]
[JsonSerializable(typeof(WorkspaceDiagnosticsValue))]
[JsonSerializable(typeof(DocumentDiagnosticsValue))]
[JsonSerializable(typeof(DiagnosticsTotals))]
[JsonSerializable(typeof(DiagnosticsFileCount))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(IdeFsListParams))]
[JsonSerializable(typeof(IdeFsReadParams))]
[JsonSerializable(typeof(IdeFsReadValue))]
[JsonSerializable(typeof(IdeFsSearchParams))]
[JsonSerializable(typeof(IdeFsSearchValue))]
[JsonSerializable(typeof(IdeFsSearchMatchValue))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(JsonElement[]))]
[JsonSerializable(typeof(DebugStartParams))]
[JsonSerializable(typeof(DebugStateParams))]
[JsonSerializable(typeof(DebugThreadParams))]
[JsonSerializable(typeof(DebugVariablesParams))]
[JsonSerializable(typeof(DebugEvaluateParams))]
[JsonSerializable(typeof(DebugBreakpointsParams))]
[JsonSerializable(typeof(DebugControlParams))]
[JsonSerializable(typeof(IdeDocumentSnapshotPayload))]
[JsonSerializable(typeof(IdeDocumentReadParams))]
[JsonSerializable(typeof(IdeDocumentApplyParams))]
[JsonSerializable(typeof(IdeDocumentSaveTargetPayload))]
[JsonSerializable(typeof(IdeDocumentSaveParams))]
[JsonSerializable(typeof(IdeApplyEditsValue))]
[JsonSerializable(typeof(WorkspaceEditDiff))]
[JsonSerializable(typeof(WriteTextResult))]
internal sealed partial class IdeFunctionJsonContext : JsonSerializerContext;

/// <summary>The ide_apply_edit / ide_format_document answer: document diffs for
/// one editor transaction. Legacy partial-write fields remain for wire compatibility.</summary>
internal sealed record IdeApplyEditsValue(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("applied")]
    IReadOnlyList<WriteTextResult> Applied,
    [property: JsonPropertyName("failedUri")]
    string? FailedUri = null,
    [property: JsonPropertyName("failedError")]
    string? FailedError = null,
    [property: JsonPropertyName("pending")]
    IReadOnlyList<string>? Pending = null);

/// <summary>One current editor buffer snapshot; the request already identified the document.</summary>
internal sealed record IdeDocumentSnapshot(string Content, int Version);
/// <summary>An editor snapshot as received: untrusted JSON can null any field, so the wire
/// shape is validated before it becomes <see cref="IdeDocumentSnapshot" />.</summary>
internal sealed record IdeDocumentSnapshotPayload(string? Uri, string? Content, int Version);
/// <summary>Bounded document snapshot request.</summary>
internal sealed record IdeDocumentReadParams(IReadOnlyList<string> Uris);
/// <summary>One document replacement with optimistic concurrency preconditions.</summary>
internal sealed record IdeDocumentReplacement(string Uri, int Version, string ExpectedHash, string Content);
/// <summary>A single text-only editor transaction, never a filesystem write.</summary>
internal sealed record IdeDocumentApplyParams(IReadOnlyList<IdeDocumentReplacement> Documents);

/// <summary>Versioned editor-owned save target; no document contents cross this boundary.</summary>
internal sealed record IdeDocumentSaveTarget(string Uri, int Version, string Kind);
/// <summary>A save target as received: untrusted JSON can null any field, so the wire shape is
/// validated before it becomes <see cref="IdeDocumentSaveTarget" />.</summary>
internal sealed record IdeDocumentSaveTargetPayload(string? Uri, int Version, string? Kind);
/// <summary>A workspace-wide save barrier after all targets passed kernel write policy.</summary>
internal sealed record IdeDocumentSaveParams(IReadOnlyList<IdeDocumentSaveTarget> Documents);
