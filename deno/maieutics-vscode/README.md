# Maieutics for Visual Studio Code

The extension opens Maieutics sessions as conversation tabs in the editor area. Use **Maieutics: New
Session**, **Maieutics: Resume Stored Session**, or the Sessions tree. **Maieutics: Open
Conversation** reveals the current conversation. **Maieutics: Switch Branch** opens another stored
branch from the same lineage. The executable must advertise `conversationView.version: 1`.

Type a message in the composer and press Ctrl/Cmd+Enter to send. Enter inserts a newline. Commands
such as `%status`, `%session`, `%model`, and `%workspace` also run from the composer. The Stop
button appears during a run. REPL prompts, approvals, elicitation, and IDE requests use native VS
Code interactions.

### Saved files and the Sessions folder

Existing `.maieuticsnb` files open in the conversation editor as read-only history. The file format
stays at version 1. The editor reads saved prompts, notes, and output locally, with passive Markdown
and frozen rich output. Opening a saved file does not start the executable. To continue a stored
session, open it from the Sessions tree.

**Maieutics: Mount Sessions as Workspace Folder** exposes stored sessions in Explorer under
`maieutics:/sessions`, `maieutics:/workspace`, or `maieutics:/recent` (20 entries). Opening a
virtual entry displays its live conversation. File reads for search, copying, and diffing still
materialize portable transcript snapshots.

### Session navigation

The Sessions sidebar keeps New Session and Refresh in the view title. Below the session search, the
Scope selector chooses Current workspace, All workspaces, a recorded workspace, or Unassigned; the
Status selector chooses Active, Archived, or All. Search matches session titles and IDs. Pinned
matches appear once at the top, and groups show their visible match counts while keeping collapsed
keys across refreshes and searches. Empty filtered results offer Clear filters without silently
widening the current scope.

The view menu groups sessions by Auto, Time, Workspace, or None and sorts them by Last activity or
Creation time. New windows read the defaults from `maieutics.sessions.defaultScope`,
`maieutics.sessions.defaultStatus`, `maieutics.sessions.defaultGroupBy`, and
`maieutics.sessions.defaultSortBy`; explicit selector and view-menu choices persist in workspace
state.

### Live rendering and connection ownership

Live history loads bounded, server-owned pages and exact content revisions. An atomic WebSocket
snapshot establishes the baseline for following changes. Each mounted rich row uses
`maieutics-output-client` for Markdown fallback, kernel SSR, Mermaid, templates, structured tools,
and live Vue and forms. Recycling a row releases its rendering surface. Long bodies are labelled as
previews. Binary objects retain a textual fallback. The composer remains independently mounted and
shares theme tokens with history.

The webview receives only addressed presentation and input capabilities. The extension host owns
authentication. Its CSP admits the resolved Kestrel upload origin, and the authenticated compiler
supplies live component code. Raw model HTML remains inert. Saved files disable network access and
code evaluation in the webview.

Hiding, reloading, or closing a tab releases its browser rendering and forms. The native session
stream keeps tracking an active run through input and approval dialogs, even after the last tab
closes. Background terminal results appear in a VS Code notification and the Maieutics output
channel. A detached session observer releases its stream after the run and its input work settle.

The Maieutics Connection status bar item reports disconnected, connecting, connected and failed
states and opens details for the mode, Agent home and each editor folder's registration outcome. Its
Reconnect action retries project registration and restores live subscriptions without terminating a
healthy kernel, starting a replacement only when no live connection exists. It also resyncs sessions
after clearing the virtual file system, preserves host-held drafts, and leaves explicit termination
to Restart Server. In attach mode, Reconnect checks the current mode and configuration target,
re-reads the discovery file, and verifies the endpoint responds before reusing its client; changed
or failed targets are replaced without terminating external kernels. Ordinary client acquisition
does not retry failed project registrations; explicit reconnect, workspace changes, and initial
connection setup own that retry path. Ordinary requests still wait for project registrations already
in flight. Changing the configuration of a healthy launched kernel requires an explicit Restart
Server so Reconnect never terminates a working Agent. **Maieutics: Show Conversation Usage** reports
context occupancy and session totals, while the indicator beside the model opens the same details in
the composer. Saved snapshots provide recorded per-turn usage through the command.

Restoring an unavailable tab shows its interruption notice until the connection is retried. A reload
obtains a fresh snapshot and document generation. Drafts survive hiding, view reload and connection
retry in host memory. Reloading the extension clears drafts. Restored tabs reopen at the newest
history page. A confirmed submission clears the revision that was sent. An uncertain submission
requires checking history before sending again.

Accepted IDE actions belong to the shared connection. Releasing the session stream detaches its wait
while the accepted action continues under its 30-second budget. Connection shutdown cancels and
joins those actions. Connection-owned receipts prevent repeated physical actions.

Live forms use a generation-bound Actor connection to the addressed session. A one-use capability
authorizes an attachment upload to Kestrel over HTTP. Remote extension hosts resolve the address via
`vscode.env.asExternalUri`. Closing or hiding the view releases its connection. Saved forms display
frozen state.

### Display language

Live conversations and saved files follow the VS Code display language. `build:conversation`
combines the host, conversation component, and output client catalogs into the extension's
`dist/l10n/` bundles. English supplies untranslated strings. The build validates each catalog's keys
and placeholders.

CI repeats the display-language cases in an isolated Simplified Chinese editor profile. To set a
local test language, pass `MAIEUTICS_VSCODE_TEST_LOCALE` and set
`MAIEUTICS_VSCODE_TEST_LANGUAGE_PACK` to a Marketplace extension ID or a local VSIX path. Use
`MAIEUTICS_VSCODE_TEST_FILTER='VS Code display language'` with `deno task test:vscode`.

Requires VS Code 1.101 or later, which provides the Node 22 runtime used by the Actor host.
[VS Code 1.101 runtime update](https://code.visualstudio.com/updates/v1_101#_electron-35-update)

## Connection

By default the extension launches the `maieutics` executable for the first workspace folder
(`maieutics.executablePath`) and reads the discovery file it publishes. To attach to an externally
launched instance instead, set `maieutics.discoveryFile` to the discovery file the instance was
started with (`maieutics --frontend-discovery <path>`).

## Development

Vite builds the conversation webview and compiles
[`maieutics-output-client`](../maieutics-output-client/README.md) and the history/composer
components with one Vue runtime. Deno tasks stage message catalogs and licenses under ignored
`dist/` and invoke the webview and extension host builds. Browser JavaScript and the three
stylesheets live in `dist/webview/`; native builds remove their four legacy paths at the `dist/`
root before writing the new assets. Only `dist/webview/` is allowed as a webview resource root.
Extension-host code, test bundles, licenses, localization and VSIX packages stay outside that root.
`build`, `package` and editor tests use those tasks; `build:media` is an optional targeted entry.
MSBuild invokes the same tasks when building the frontend graph from .NET. CI checks behavior and
the browser dependency graph. The real-editor suite covers saved files, addressed paging,
submission, SSR, live forms, and native IDE interactions.

The extension build requires Deno. Dependencies live in `deno.json` (`package.json` is only the
extension manifest), and `@vscode/vsce` runs directly under `deno run npm:@vscode/vsce` (the old
chalk incompatibility, deno#26637, is fixed on current Deno).

```sh
deno task check   # type-check the workspace sources and tests
deno task test    # unit tests (pure modules + protocol client against a mock server)
deno task test:browser # Chromium layout at narrow and wide editor viewport widths
deno task build   # bundle dist/extension.js (CJS, vscode external)
deno task package # deno run npm:@vscode/vsce package --no-dependencies → dist/*.vsix
```

The member `deno.json` checks the extension and its browser entry against ES2024, including
`Promise.withResolvers`. Tests use the Deno CLI for fixtures, while the extension host bundle runs
on VS Code's Node runtime and the conversation bundle runs in the webview.

Debug: open this folder in VS Code and use "Run Extension" (F5) after `deno task build` —
`launch.json` points the extension host at `dist/`.

`deno task test:vscode` uses Microsoft's `@vscode/test-electron` to run the real editor with
isolated settings and a scratch workspace. VS Code exits when its test host returns or reports a
failure. On headless Linux, supply a display with `xvfb-run -a deno task test:vscode`.
`MAIEUTICS_VSCODE_TIMEOUT_MS` bounds the suite inside the test host. Set
`MAIEUTICS_VSCODE_DIAGNOSTICS_DIR` to preserve editor logs and the verdict before scratch cleanup.
`MAIEUTICS_VSCODE_TEST_FILTER` selects scenarios by a case-sensitive name substring. Omit it for the
complete suite.

## Permissions

The composer model and context buttons open anchored, searchable lists inside the visible editor;
the command palette uses native Quick Picks with the same discovered choices, current selection,
unavailable reasons and errors. Discovery, opaque single-use selections and validation stay in the
extension host, and file dialogs or required prompt arguments follow a selection without changing
the draft on cancel. A selected file is held as an opaque handle in the extension host, bounded to
the current view generation; the webview never receives its URI or bytes. Upload reads only that
explicitly selected VS Code filesystem resource (at most 24 MiB) and posts native binary bytes to
the existing authenticated object endpoint. Removing the item cancels its upload. This adds no Deno
grants. One window-owned Quick Input coordinator gives Agent requests priority and preserves
interrupted input values. Hiding a pending request sends no answer; use **Maieutics: Reopen Pending
Input** or **Pending input** in the conversation to reopen it. A status message explains that the
request is still pending after hiding. Each structured form field has an explicit **Cancel request**
title button. Use that button to cancel the request; Esc only hides the dialog and preserves its
values.

Streamed attachments use the existing loopback network access. If the kernel rejects the attachment
early, the Webview receives the failure directly.

Busy ordinary submissions use **Queue**; commands stay on the command path. The queue picker removes
or clears waiting items and restores failed admission drafts. Originating recovery copies survive
conversation closure within the extension window, with a 128-item, 30-minute bound. A newer draft is
saved before restoration and can be reopened from the same picker. An uncertain admission blocks new
submission until the user inspects queue/history and explicitly releases the protection in the
picker.

The extension does not turn an editor folder into the Agent home. Launched kernels select their
fixed home from explicit kernel configuration or `<DataRoot>/workspaces`; attached kernels keep
their own home. Multi-root IDE workspaces register all local project folders individually. On
connection and when local editor folders are added, the extension registers each `file:` project
through the kernel's existing `%workspace open` command, yielding
`workspace://local/projects/<name>/...`. The kernel registry owns naming, collisions, identity
validation and physical links. Registration is serialized and joined on connection disposal, without
adding Agent turns or changing permission grants. One failed project does not prevent later projects
from registering. Failures are aggregated as warnings in the Maieutics output channel; they do not
prevent commands or conversation turns from using the kernel. Identical warnings are deduplicated.
Failed projects are retried on later client access or folder changes; successfully registered
projects are not repeated. Connection shutdown still cancels pending registration.

The session tree's current-workspace filter uses the editor workspace identity recorded when a
session is created: the saved workspace-file URI, a single folder URI, or the sorted distinct set of
an untitled multi-root window's folder URIs. Credentials are omitted and path casing follows the
local file provider's platform semantics; other providers preserve path case. Known credential
query/fragment fields are excluded before identity calculation so token rotation keeps the same
workspace; remaining URI parameters and untitled multi-root folder sets are reduced to fixed-length
SHA-256 identities before persistence or display. Overlong single-folder and saved workspace
identities also fall back to the same bounded digest. The kernel's fixed Agent home remains separate
metadata and never defines session ownership. Sessions without an association, including sessions
created by older clients, appear under **All workspaces → Unassigned**. **Maieutics: Assign Session
to Current Workspace** explicitly associates an unassigned session without claiming sessions that
already belong to another workspace; forks inherit their source's association, and deleting the
foreground session creates a replacement with the deleting client's current workspace association.
Kernels without the `workspaceOwnership` capability keep the scope and its native title action
unavailable instead of guessing from mounted paths. Remote and virtual folders stay on the IDE
filesystem plane; they are not passed off as local disk projects. Closing an editor folder or
disconnecting leaves persisted links intact; use `%workspace close <name>` to retire one explicitly.
Opening a project in VS Code does not create `projects/`, `scratch/` or `.maieutics/` inside that
project. `%workspace current` shows the actual home and registered project links. Task-title
metadata uses the same authenticated frontend connection; it adds no Deno permission grants.

The tests use a loopback mock server, temporary bundles, and discovery files. The packaged extension
connects to the executable over HTTP and WebSocket, and starts it via Node's child process API.

Conversation assets are packaged locally. Kernel-authenticated HTTP/WebSocket activity remains in
the extension host. Each live conversation page shares a generation-bound Actor connection with the
extension host over `postMessage`; typed session, management, rendering and form calls plus event
frames and ReactiveRef state updates share that connection. Attachment uploads use the kernel’s
Kestrel listener. The extension host requests a session-bound grant for each upload and revokes the
view’s grants when it closes. The Webview sends the grant in a dedicated header on a raw binary
POST. URLs contain no credentials. Grants expire after 30 seconds and uploads are limited to 24 MiB
or the kernel ingest limit, whichever is smaller. Copy uses the host clipboard only after the user's
copy action. Vite uses build-tool permissions to read browser sources and dependencies, load its
compiler, and write webview assets. The localization step reads the three source catalog
directories, writes `dist/l10n/`, and removes the four retired generated paths under `dist/`.
Build-time license staging reads the repository license, Actor LICENSE/NOTICE and authored
`licenses/` files, and writes only `dist/licenses/`.

The IDE file-system bridge receives standalone requests on the session socket even when no Agent
turn is active, and serves them through the editor's workspace APIs under the kernel's existing
permission gates. Replies use the authenticated loopback IDE endpoint; this requires no additional
Deno grants. The Maieutics output channel logs request ids, methods, and outcomes, without file
paths, request arguments, or file contents.

IDE edits (`ide_apply_edit`, `ide_format_document`) use current `TextDocument` buffers, including
unsaved changes. The kernel validates targets, permissions, ranges and size bounds, then the
extension applies one `WorkspaceEdit` with document-version and content checks. Conflicts reject the
entire transaction. Edits participate in native undo/redo and do not save automatically. Keep the
`versions` map returned by rename/code actions when applying their edit. Snapshot, computation and
application stay on one elected frontend; edits are never replayed or broadcast to other windows. A
frontend that lacks document editing rejects the request; no filesystem fallback is used. Ordinary
file tools retain their existing filesystem semantics. This adds no Deno permission grants.

`ide_save_all` saves every dirty file-backed text document and notebook in all local workspace
projects, including pre-existing user edits. Unrelated files and untitled documents remain
untouched. The kernel checks the whole target list's permissions before saving, then the extension
uses native document save APIs. Version conflicts, failed saves and newly dirty documents fail the
barrier; earlier successful saves remain on disk. Up to 256 dirty documents are supported without
truncation. Use `saveWorkspace: true` on `terminal_run`, `terminal_input` or `terminal_paste` for
builds/tests: the save barrier runs before any process starts or input is sent, and failure prevents
execution. The flag defaults to false; commands are not inspected to infer intent. These additive
IDE methods use the existing authenticated connection and require no additional Deno grants.

## Task titles

The kernel defaults to `auto`: generate an initial title once after a successful turn, then let the
Agent call `set_task_title` when the task scope changes. Initial naming runs in the background and
never holds up execution. `initial` generates once without later model changes; `manual` uses a
preview until you name the session. Failures do not trigger a naming request on every later turn. In
`auto` and `initial`, the initial naming request sends a bounded request/answer excerpt to the
configured model provider. Select `manual` to disable these dedicated naming requests.

Titles appear in the Sessions tree, session pickers, and live conversation tabs. Run **Maieutics:
Task Title Settings** to rename, select a mode, clear/unlock, or regenerate. Manual names stay
locked even if the mode changes. Clearing resets eligibility while retaining the selected mode;
regeneration requires an unlocked `auto` or `initial` title.

Session metadata arrives independently of answer output and run completion; older revisions cannot
overwrite newer titles. Configure the startup default with `Maieutics:Agent:Title:Mode`; legacy
`AutoTitle=false` selects `manual` when no new mode is set. These controls use the existing
authenticated connection and require no additional Deno permissions.

## Vue forms (SDK 0.3 migration)

Form output and assistant islands use the shared Vue runtime in the conversation bundle. The former
custom family registry, bundled source engine, widget renderer and widget JSX/TSX producer API are
removed. Discovery UI version 2 advertises the version-one form data contract. Older clients retain
text fallback. Saved forms and migrated historical forms are readonly snapshots and cannot attach to
a live model; other retired views/widgets retain JSON/text.

The renderer adapter uses its owning VS Code context for messaging. Components, local drafts,
reactive updates and cleanup belong to `maieutics-output-client`, which also works without VS Code.
No new extension permissions or automatic browser network access are introduced.
