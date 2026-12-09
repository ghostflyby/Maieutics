# Standalone browser application shell

Status: browser implementation with shared live presentation, 2026-12-03. `maieutics --web`
serves `deno/maieutics-web`; ADR 0058 owns authorization and ADR 0059 owns protected component
execution. Navigation, independent regions, session channels, queue, requests, compiled rich output,
live data-only forms, images and offline snapshots are connected. Chinese/English labels, theme,
reduced motion and open/recent grouping use explicit component bindings. Native windows, durable
presentation journals, generic form checkpoints and additional platform/mobile conformance remain
separate work. The [page preview](mockups/browser-ui-shell.html) is a simulated layout reference.

The [conversation UI design](standalone-conversation-ui-design.md) owns the reusable history,
composer, projection and output surfaces. This document owns browser navigation, page hierarchy,
interaction placement, host adaptation and the first independently usable browser release. The
[frontend protocol](web-frontend-protocol.md) remains the source of truth for shipped contracts.

## Product boundary

Open a local browser, choose a conversation, send one turn, observe tools and child activity, answer
requests and return later without VS Code. Reading and composing are the primary experience.
Connection maintenance, execution details and settings stay available without becoming the main
page.

The first release connects to one local executable and its fixed workspace. It has no remote server
login, cloud account, workspace switcher, collaborative editing, global file manager or native IDE
bridge. Another workspace is another explicitly launched executable. These boundaries keep the page
honest about the authority and capabilities of the connected process.

## Application structure

The default desktop layout has two columns: a session sidebar and the conversation workspace. A
contextual inspector opens on demand as a third column. There is one conversation history viewport;
the composer, pending answers and Stop remain outside it.

```text
┌───────────────────┬────────────────────────────────────┬────────────────────┐
│ Maieutics         │ Conversation title                 │ Context            │
│ Workspace name    │ Profile · Running / Waiting / Idle │ Run / Queue / Files│
│                   ├────────────────────────────────────┤                    │
│ + New conversation│                                    │ Selected item's    │
│ Search titles     │ User input                         │ details only       │
│                   │ Assistant output                   │                    │
│ Open this tab     │ Tool and child activity            │ Full tool context  │
│ Recent sessions   │ Images and artifact references     │ Queue items        │
│                   │                                    │ File preview       │
│ Open snapshot     ├────────────────────────────────────┤                    │
│ Settings          │ Pending answer / approval          │                    │
│ Connection status │ Composer · Attach · Send / Enqueue │                    │
└───────────────────┴────────────────────────────────────┴────────────────────┘
```

The inspector is closed initially. Opening it preserves the conversation's reading anchor and draft.
Its controls never become the only place to answer a request or stop a run.

### Navigation and page responsibilities

These are browser routes, not backend API paths. Unknown/deleted session links produce
an addressed error and a route back to the session list; they never silently select another session.

| Page or surface         | Route / placement                     | Responsibilities                                                                                                                                                       |
| ----------------------- | ------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Home / new conversation | `/ui/`                                | Existing connection state, recent sessions, initial draft and new-session admission; no metrics dashboard.                                                             |
| Conversation            | `/ui/sessions/:sid`                   | One pinned session, paged history, composer, requests, run controls and contextual inspector.                                                                          |
| Snapshot reader         | `/ui/snapshots/:viewId`               | User-selected local `.maieuticsnb`, read-only history, source copy and export; no kernel start or executable output. The local view ID is not a filesystem path.       |
| Settings                | `/ui/settings`                        | Browser appearance and language; connection identity; supported session defaults and diagnostic links. Preserve the conversation draft and reading position on return. |
| Connect / authorize     | Full-page state before session access | Explicitly authorize this local process, show connection failure and offer a fresh launch link. No provider key or bearer-token textbox in the ordinary flow.          |
| Run, queue, artifacts   | Inspector within the conversation     | Session-scoped detail; selecting an item does not switch session or start work.                                                                                        |

New conversation creates a session on the server before its first turn. If creation succeeds and
turn submission fails, retain that exact empty session and the draft. Never create another session
as a retry of an uncertain result. The home draft moves into the new view only after session
creation is confirmed.

The sidebar separates **Open in this tab** from the persisted **Recent sessions** catalog.
Deduplicate by session ID. A new or persistence-disabled session may be absent from the catalog and
is still usable. Search initially filters loaded session titles only; it does not claim full-history
search. Catalog paging/search needs a separate backend contract before an unbounded catalog can be
offered. The first adapter bounds its accepted catalog payload and gives a visible capacity error if
exceeded. Running/waiting badges describe sessions this shell actually observes, not an inferred
global registry. There is no delete/archive/pin action backed by an invented persistence API.

## Independent components and shallow composition

All major regions are independently usable components, not private fragments of one page component.
The complete page composes them; none requires `BrowserShell`, a router, the session sidebar or a
particular sibling to exist. The names below describe the exported component boundaries.
Reuse existing history/composer components and bindings rather than creating
parallel versions for the browser.

| Component                                                 | Explicit input / output                                                    | Independent use                                                              |
| --------------------------------------------------------- | -------------------------------------------------------------------------- | ---------------------------------------------------------------------------- |
| `SessionList`                                             | Bounded session metadata, selected ID and select/create intents.           | A sidebar, session picker or dedicated session page.                         |
| `ConnectionNotice`                                        | Connection state and permitted reconnect/authorize intents.                | Startup page, conversation banner or status area.                            |
| `ConversationHeader`                                      | Title, profile and run summary; rename/profile/detail intents.             | A conversation header without navigation or history.                         |
| `RunControls`                                             | Addressed run state and stop intent.                                       | Header, compact status bar or another host-owned location outside history.   |
| `ConversationHistory`                                     | Existing addressed view, output host and localization binding.             | A live history, snapshot reader or history-only embed.                       |
| `ConversationComposer`                                    | Existing view/draft binding and submission intent.                         | An independent editor without a mounted history.                             |
| `PendingRequestList`                                      | Addressed pending requests and answer/dismiss intents.                     | Composer-adjacent region or a dedicated request surface.                     |
| `RequestForm`                                             | One request's kind, schema, context, validation state and answer intent.   | A single question/approval without the request-list container.               |
| `RunDetails`                                              | Public run/tool/child summaries and permitted detail/cancel intents.       | Inspector tab, standalone detail panel or full-page detail.                  |
| `QueuePanel`                                              | Authoritative addressed queue snapshot and enqueue/remove/clear intents.   | Inspector, drawer or dedicated queue view.                                   |
| `ArtifactList` / `ArtifactPreview`                        | Received object descriptors, selection and bounded presenter capabilities. | An attachment picker/list or a single preview without a conversation layout. |
| `AppearanceSettings`, `SessionSettings`, `ConnectionInfo` | Their own preference/state binding and supported change intents.           | Individual settings sections or a composed settings page.                    |
| `SnapshotReader`                                          | Decoded read-only snapshot view and passive host capabilities.             | Offline document page with no live connection or composer.                   |

`BrowserShell` only arranges supplied regions and their responsive placement. It does not construct
sessions, subscribe to events, query another component's DOM or own a second copy of child state.
The application controller owns routing, adapters and shared lifetimes and passes the smallest
applicable bindings. Feature components live in their own source modules and are exported directly;
consumers do not need to import a page entry point to use them.

Expose Vue components for same-runtime composition and separate imperative `mount/update/unmount`
adapters for non-Vue hosts, following the existing history/composer handles. Do not introduce
another Vue runtime or require callers to pass Vue implementation objects across bundles. Mounts
accept caller-owned state; unmount removes only their own subscriptions, effects, pending
presentation work and DOM. Unmounting queue detail cannot stop a run; unmounting an editor cannot
discard its shared draft. Locally owned sensitive form state is cleared when its request/attachment
ends. Replacing a binding fences old replies without disposing a caller-owned runtime.

No component imports the application router, `vscode`, a connection singleton, another component's
element IDs or a global event bus. Network and mutation authority arrive through explicit host
adapters/callbacks with session/run/request identity. Components may use their own optional local UI
state, such as disclosure selection; required state must not depend on hidden parent injection.
Shared settings, caches and transport state remain with their declared owners rather than being
duplicated in each mount.

Keep both the component tree and DOM shallow:

- Prefer shell → semantic region → item → content. Use additional levels only for an actual
  semantic, interaction, virtualization or isolation boundary, not to reach an arbitrary fixed
  depth.
- A component returns its own useful landmark/control root or a fragment. A mount target can already
  be that root; mounting must not create an extra frame solely for the binding. Do not repeat
  `Session`, `Provider`, `Panel`, `Card` or `Content` shells around each independently mounted
  region.
- Put grids/flex layout on existing semantic roots and use named areas for composition. A different
  placement changes the shell layout, not the component's internal hierarchy. Do not add wrappers
  just to forward props, apply a theme or receive the same resize observation.
- Lists contain their semantic items directly, and forms contain their controls/field groups
  directly. A virtualizer spacer or an accessible labelled field group has a real purpose; a
  decorative card around every text block does not. Do not use `display: contents` to erase required
  accessibility, focus or measurement boundaries.
- Give each concern one owner: one history scroller/virtualizer, one attachment generation and one
  layout/anchor coordinator. Component decomposition is not a reason to add nested scroll views,
  per-binding session components or independent geometry controllers.

## Conversation interaction

### Header and history

The header shows the conversation title, selected model profile, connection freshness and execution
state. Rename is explicit. Profile changes affect the next admitted run and show that timing beside
the selector. The workspace name is informational, not a project-switch dropdown.

Use the existing `ConversationHistory` and `ConversationComposer` as separate mounted roots sharing
one view attachment. Reuse `mountBlock`, the output client, renderer and object plane through host
adapters. Keep user messages and assistant output visually distinct without wrapping every paragraph
in a card. Tool activity uses compact disclosures; failures and pending decisions remain visible.
Child activity is nested under its parent interaction, with report/state and explicit detail access.
Never expose private reasoning; permitted summaries retain their own label.

Live output follows only while the reader is at the live end. Scrolling upward pauses following and
reveals **Return to latest** with the count of newly changed interactions. Prepending history,
opening tool details and late image sizing preserve the anchor. Detail selection may highlight its
originating block but does not force-scroll a reader following an older answer.

### Composer, queue and admission

| Situation                    | Primary action                        | Draft and result behavior                                                                                           |
| ---------------------------- | ------------------------------------- | ------------------------------------------------------------------------------------------------------------------- |
| Idle, connected, valid draft | **Send**                              | One ordinary submission is one turn. Disable repeated admission while the response is unresolved.                   |
| Active run                   | **Add to queue**                      | Explicit server queue action. Show waiting count and retain an independent next draft. No local execution queue.    |
| Waiting for an answer        | Answer the request above the composer | A new queued turn cannot answer or bypass the pending request. Composer remains available for an independent draft. |
| Admission accepted           | Show accepted/running state           | Clear only the captured draft revision; retain edits typed while admission was pending.                             |
| Admission outcome unknown    | **Check state**, **Copy draft**       | Keep the provisional input labelled unconfirmed. No automatic resend or automatic queue retry.                      |
| Disconnected / reauthorizing | **Reconnect** / **Authorize**         | Draft stays editable; sending, answering and enqueueing are unavailable until authoritative state recovers.         |
| Failed or cancelled run      | **Edit and send again**               | An explicit new turn with retained context. No hidden regeneration endpoint or replayed tool action.                |

The primary keyboard shortcut is Ctrl+Enter / Cmd+Enter; Enter inserts a newline. IME confirmation
never submits. Drag/drop or file selection admits binary attachments through the existing object
ingestion path and inserts the existing structured references; no base64 in turn text. Show each
attachment's upload/error state. Do not submit an unresolved attachment. Command and skill/prompt
pickers reuse their existing catalogs; `%` commands stay out of the Agent turn queue.

The queue inspector displays the server snapshot in order. It supports removing a waiting item and
explicitly clearing waiting items. An item that has started must be stopped by its run identity;
there is no drag-to-reorder or editable queue item until a matching server operation exists. Refresh
the queue after `hello` and on authoritative updates. Clearing waiting items never stops the run.

### Pending answers and approvals

Place a persistent request area directly above the composer, visible even when its originating tool
row is collapsed or virtualized away. It contains the prompt, requesting tool/child context, typed
fields, field errors and explicit answer actions. A compact header counter opens this area; multiple
requests use a bounded list, not stacked blocking dialogs. Switching conversation shows a badge on
the still-observed source session and never repins an open form to the destination.

Render generic schema requests, MCP elicitation, tool approval, process approval and stdin using
their existing distinct contracts. Process approvals display the complete effective command and
working directory or cannot be approved. Show “remember for this session” only when supported;
single-use process approval never offers it. Passwords and sensitive fields stay memory-only and
never enter drafts, history previews or browser persistence.

Only requests addressed to the human appear here. An in-turn child's request to its parent Agent
remains part of Agent interaction; the page does not change its recipient or manufacture a human
approval. Reconcile scoped forms from `input.pending` and `input.resolved`; deduplicate by request
ID, preserve domain-specific answer validation and handle legacy inputs separately. A response from
another view closes the corresponding request after server confirmation. Invalid answers stay
editable; resolved/expired requests become inert. A transport timeout is not proof that answering
failed, so do not retry automatically or invite a second decision as if it were a new request.

### Stop and connection states

**Stop** is always in the nonvirtualized header when a known run is active. It addresses that run
and shows **Stopping…** until protocol termination; it does not merely close the stream. Cancelling
a child is a separately labelled action in its details. Failed rendering has its own retry/fallback
and does not cancel the Agent. Offline state never implies that a remote run stopped.

| Dimension  | States and visible effect                                                                                                                                                      |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Connection | Connecting, connected, reconnecting, authorization required, incompatible, stopped. Use a text banner and retain last-known content with a stale label.                        |
| Run        | Idle, admitting, running, waiting for you, stopping, completed, cancelled, failed, outcome unknown. Drive changes from the addressed protocol, never timers or token activity. |
| Content    | Loading, ready, preview-only, unavailable, render failed. Keep the original text fallback and a local explanation.                                                             |

An empty terminal result is still completion. A quiet stream is still running. Connectivity errors
do not overwrite a completed run result. Reconnection reinstalls the atomic conversation snapshot,
reconciles interaction/queue state and fences old generations before enabling mutations. A missing
run replay is shown honestly; it is not repaired by resubmitting text. Where today's protocol cannot
prove admission or legacy input state, retain an explicit unknown state.

## Inspector and settings

The inspector has contextual **Run**, **Queue** and **Artifacts** tabs. Run detail includes public
model attribution, usage when supplied, typed tool results, bounded progress and child reports.
Artifacts are references actually received in this session, not a filesystem inventory. Preview uses
the authenticated binary object/resource plane with MIME and size limits; unknown/oversized types
offer download or text metadata. Do not imply this is a complete durable artifact catalog. File
edits, diff review and terminal interaction need their own implemented contracts before gaining
controls here. Browser file pickers do not grant the kernel arbitrary local filesystem access.

Settings separates browser preferences (theme, language, reduced motion) from server/session state.
Allow profile selection and the session's supported `humanRequests` and `imageOutput` controls. The
browser human target normally supports images when its authenticated image presenter is ready;
register that setting before turn admission and subscribe with image delivery where supported. The
agent's own image input support is displayed separately. A user-selected text-only output mode
changes the next run, independent of whether human requests are enabled. One view's temporary
disconnect never silently changes session-level output target capabilities. Concurrent browser/VS
Code views share session settings; read back effective values and explain that scope.

Show configured model and permission/plugin status only through existing supported surfaces.
Provider API key editing, permission-layer editing and plugin approval are not promised by a generic
settings form. Secrets already held by the kernel are never returned for display.

## Visual and accessibility system

Use a quiet neutral canvas, one accent for the primary action and a restrained border between major
regions. Running, waiting, error and stale states always include text and an icon, not color alone.
The prototype's example accent is a muted teal. Light and dark themes use the same semantic tokens.
Reuse the shared component tokens; the browser host supplies values instead of inheriting VS Code
CSS.

### One globally configurable style system

Load component styles once. Reuse the existing `--mui-*` contract for color, typography, surfaces,
focus, radii and component insets. Add shared spacing, density and shell geometry tokens to that
same documented system where needed; do not maintain a separate browser palette or a private copy of
the history/composer stylesheet. The defaults below are defaults, not values hardcoded into
components.

The host configures one theme on `:root` or a shared ancestor. All independently mounted regions,
including dialogs and inspector sheets, inherit it. Overlay targets stay inside that themed scope.
An isolated output document receives only its allowlisted presentation-theme data through its own
host adapter; theme propagation never grants it application state or transport authority.

| Configuration group | Contract                                                                                                                                                      |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Colors and state    | Existing `--mui-text`, `--mui-surface`, `--mui-muted`, `--mui-border`, `--mui-accent`, `--mui-error`, related surfaces and accessible focus colors.           |
| Typography          | Existing font-family, monospace-family, font-size, body-size and line-height tokens. Controls inherit the configured typography.                              |
| Shape               | Existing `--mui-radius` / `--mui-control-radius`; a single override reaches buttons, forms, disclosures and panels.                                           |
| Spacing and density | Proposed `--mui-space-*` scale and density/inset tokens. Change spacing and control dimensions globally without per-component prop lists.                     |
| Shell geometry      | Proposed `--mui-shell-sidebar-size`, `--mui-shell-inspector-size` and `--mui-shell-content-measure`. Standalone components do not assume those regions exist. |

For example, this proposed host configuration themes separately mounted history, composer, request
forms and queue detail without remounting them:

```css
.workspace {
  --mui-font-family: system-ui, sans-serif;
  --mui-body-font-size: 16px;
  --mui-body-line-height: 1.65;
  --mui-radius: 10px;
  --mui-control-radius: 8px;
  --mui-block-inset: 24px;
  --mui-shell-sidebar-size: 248px;
  --mui-shell-inspector-size: 340px;
  --mui-shell-content-measure: 760px;
}
```

Retain the shared component stylesheet's low-priority CSS layer. Browser component rules use a
documented low-priority layer and prefixed, stable public hooks; a host stylesheet can override them
without `!important`, generated selectors, DOM-depth selectors or selectors depending on another
region's presence. No component defines a private theme at its own root, adds a page/body/button
reset to its embed host, or uses repeated inline colors/spacing. Inline styles are reserved for
actual measured geometry, such as virtual offsets, not ordinary visual configuration.

Theme, density and typography changes must preserve the existing DOM, focus, selection, IME and
drafts. The existing geometry owner remeasures affected rows. Components adapt to their supplied
container; only shell layout chooses the overall breakpoint/placement. Components mounted in a
narrow detail column must not assume the browser window is equally narrow. Keep shared breakpoint
decisions consistent between CSS and any focus-management code; CSS custom properties alone do not
parameterize media-query conditions.

| Token / rule         | Default                                                                                                                                                     |
| -------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Spacing              | 4, 8, 12, 16, 24, 32 px; compact tool rows and generous prose spacing.                                                                                      |
| Type                 | System UI for controls; readable prose at 15–16 px with approximately 1.65 line height; system monospace for code. Honor browser zoom and font enlargement. |
| Conversation measure | Approximately 760 px for normal prose; code and artifacts can use the available width without changing the main scroll owner.                               |
| Sidebar              | Approximately 248 px, collapsible; conversation retains the remaining usable width.                                                                         |
| Inspector            | Approximately 340 px on wide screens, resizable within bounds; sheet when space is insufficient.                                                            |
| Controls             | Visible keyboard focus; at least 44 px primary touch targets; labelled icon-only controls and disabled explanations.                                        |
| Motion               | Brief state transitions only; no token-by-token live-region announcements or decorative looping animation.                                                  |

At 1280 px and above, the optional inspector can sit beside history. From 768–1279 px, collapse the
sidebar as needed and open details as a dismissible sheet. Below 768 px, use one conversation
column, a session drawer and a full-height details sheet. Respect safe areas and the on-screen
keyboard; textarea growth is bounded, request content can scroll, and Stop remains reachable.
Focused fields and active IME composition survive output updates. Opening a sheet moves focus into
it, traps focus only while modal and restores focus to its trigger on close. An unsent form is never
dismissed by an unrelated stream update. Route changes update the document title and a concise
polite live region.

## Browser host and protocol boundary

```mermaid
flowchart LR
    Kernel[Executable: sessions, runs, tools, objects] --> Adapter[Browser transport and interaction adapters]
    Adapter --> Runtime[Existing ConversationRuntime]
    Runtime --> Components[Existing history and composer]
    Shell[Browser routes and host services] --> Adapter
    Shell --> Components
    Shell --> Output[Shared output and artifact presenters]
```

The browser shell is a product module alongside `deno/maieutics-ui`, in
`deno/maieutics-web`. It owns routes, authorized connection lifetime, browser capabilities, request
presentation and inspector state. Keep the shared component package host-neutral. Extract reusable
protocol/reducer code from the VS Code adapter where useful; do not import `vscode` or depend on the
extension to forward requests. No new .NET assembly, provider adapter or Agent abstraction is
needed.

The browser host consumes the shipped session APIs, conversation projection socket, general session
events, queue endpoints, object streams and input answers. The projection cursor is distinct from
run sequence; scoped inputs and metadata are distinct from run replay. Rendering/content loads must
not block Stop or input replies. Advertise only implemented browser capabilities: IDE language
services, debugger, native windows and arbitrary document editing are absent and receive existing
typed unsupported outcomes instead of hanging requests.

Live content uses the shared authenticated Markdown/template/assistant compiler and MIME selector.
Authored logic never executes in the credential-bearing application document: the browser supplies
an owned, network-denied module Worker and bounded DOM-command adapter (ADR 0059). Product-owned
controls and data-only forms render inline. Unsupported component capabilities or execution failure
retain readable SSR and local retry. Offline snapshots remain passive. A generic iframe is not used
as an execution/termination guarantee.

### Browser component transport v1

Each worker has one host owner and two deliberate directions: correlated host-to-worker operations
(`mount`, `update`, `event`, `ping`) with `ready`/`pong` replies, and worker-to-host DOM command batches.
Every envelope carries `version:1`; operations/replies have an integer `id`. Unknown envelope fields
are tolerated; unsupported versions/operations or malformed replies retire this execution attachment.
Messages are never relayed onto the frontend wire. Only verified compiled code, setup identity and
bounded primitive event fields enter the worker; no credential, live session transport or raw socket
does. The private worker object and generation establish attachment identity.

Bounds: eight workers per observed session, 400,000 code characters, 64 pending operations,
1.5-second operation deadline and one-second heartbeat. A batch has at most 1,024 commands/512,000
serialized characters, with at most 128 replies per operation budget. Node allocation (including
static subtrees) is capped at 4,096, retained text at 1,000,000 characters and listeners at 1,024.
DOM attributes/URLs/styles are allowlisted and output remains paint-contained. Host termination does
not await the worker. No OS memory quota is claimed for arbitrary script allocations.

## Startup, authorization and lifetime

The implemented entry is `maieutics --web`: run the executable with its normal workspace/configuration,
bind a loopback listener and serve version-matched bundled `/ui/` assets from that same process.
The CLI prints a one-use link for explicit browser opening, without starting another process.
Asset serving adds no second supervisor,
runtime package download or external CDN. Readiness is the actual listener and bootstrap state, not
a delay. Any future automatic browser launch must use the existing process permission policy.

Browser authorization is a new host requirement. Choose a short-lived, single-use startup grant in a
URL fragment rather than putting the process bearer in a page URL. The trusted shell removes the
fragment immediately and redeems the grant against the exact launched loopback origin. Redemption
must atomically consume a process-bound grant, enforce expiry/attempt bounds and reject unapproved
Origin/Host values; it is not a general token-discovery endpoint. Authorized API calls retain the
existing per-process bearer semantics; no cookie-based replacement for `/v1` is assumed. Bearers
remain in the host transport's memory, outside component props, rendered data and persisted state.
Existing WebSocket query-token handling must redact credential-bearing URLs. Do not log, include in
navigation/referrers, or save the startup grant or API bearer.

The bootstrap route, unprivileged static assets, exact-origin admission and browser WebSocket
policy are specified in ADR 0058 and the frontend protocol, with compatibility and integration
coverage. This does not relax the current bearer gate. A reload or new
tab has no stored bearer: it needs a new launch link or explicit selection of the current process's
private discovery file. Browser mode publishes that file automatically and prints its path, allowing
recovery without stopping an accepted run. Transient network reconnects
within the live page reuse its in-memory authorization. Improving reload authorization later needs
an explicit credential lifecycle, not implicit localStorage or cookies. Clear this tradeoff on the
authorization page. Expired links offer fresh authorization rather than guessing a kernel token.

The CLI/process owns the executable. The browser page owns its connections and rendering work, not
the process. Closing a tab, changing route or losing the network does not cancel an accepted run or
terminate the kernel. Process shutdown remains explicit through its existing owner/control path; no
invented shutdown endpoint appears in the page. The browser shell is an attach client even when the
CLI launched it. This specializes the conversation design's generic host lifetime for a browser.

Each tab has its own bounded views/drafts. Initially persist only nonsensitive browser preferences;
keep conversation/form drafts in memory and warn through the browser's supported unsaved-change
mechanism when leaving would discard them. No cross-tab credential sharing, leader election or
background service worker is required. Independent views share authoritative session state through
the server. Stop and all mutations require a current session/run/request identity.

Every live adapter owns an AbortController, observed pumps, bounded queues/caches and idempotent
cleanup. Keep observers for locally opened active/waiting sessions when navigating away; cap the
retained session set and show an explicit capacity result before admitting another observer. Do not
evict an active request observer to make room silently. Closing the tab still loses its interaction
subscriber; server-side request deadlines and no-recipient behavior remain in force. The UI never
promises that unattended requests survive or that every background session is monitored.

## Delivery and acceptance

This is a browser-shell slice, not a claim that the conversation design's richer stages 2–5 are
complete. Its passive first release does not require a durable presentation journal, arbitrary live
Vue execution, a global pending-request registry or a native window toolkit.

| Slice                           | Deliverable                                                                                          | Acceptance evidence                                                                                                                                                                         |
| ------------------------------- | ---------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A: shell and authorization      | Version-matched static assets, reviewed bootstrap, routes, connection states and responsive layout.  | Real loopback browser without VS Code; rejected forged/expired/reused grants and wrong origin; missing assets/renderer do not start a run.                                                  |
| B: real conversation            | Addressed session adapter, existing projection components, draft admission, cancel and server queue. | One send → one run; retained new/volatile sessions; snapshot/socket race, revision gap, uncertain POST, stop during slow content, navigation during a run.                                  |
| C: requests and passive output  | Human schema/approval/stdin presentation, tool/child detail, image references and passive output.    | Pending recovery and resolved races; invalid answers; second-view settlement; full process command display; parent-directed child requests stay out of human UI; unknown output falls back. |
| D: independently usable release | Snapshot reader, supported settings, keyboard/mobile behavior and offline packaging.                 | Real kernel/browser smoke with no extension installed, Chinese/English, IME/focus/zoom, long history, object bounds, session repinning and repeated cleanup.                                |

Release acceptance includes all of A–D; an unconnected fixture page is a design preview. Add
concrete protocol/serialization fixtures only when corresponding contracts are implemented. Run
shared UI and VS Code regressions for extracted/reused code, browser tests with deterministic fake
model services, and repository .NET/NativeAOT acceptance when backend paths change. No external
model is needed.

Every delivery slice also accepts its independent component and style contract:

- Mount each major component by itself in a minimal unrelated host using a local binding; no router,
  sibling component, VS Code connection or page-specific selector is required. Cover empty, loading,
  unavailable and actionable states applicable to that component.
- Compose the same components into the full page, then relocate history, composer, request list,
  queue and artifact preview to separate containers without rewriting their implementation.
- Mount two independent instances. Updating/rebinding/unmounting one must not change the other's
  draft, request binding, selection or owned listeners, nor end caller-owned work.
- Change one ancestor's palette, fonts, density and radii across separately mounted regions and
  their overlays. Verify inherited changes, retained focus/IME/drafts and geometry updates.
  Unrelated host controls outside that scope keep their own styles. Test standalone narrow
  containers as well as full-page mobile layout.
- Inspect representative rendered DOM: mount adapters add no redundant binding wrapper, lists/forms
  retain direct semantic children, and new nesting has a named purpose. Count wrapper/scroll-owner
  changes against the previous fixture rather than treating a source-level component split as proof
  of shallow output.

The preview linked above demonstrates sidebar navigation, details tabs, theme/narrow layouts,
running/waiting/disconnected states and local request/queue affordances. It intentionally does not
implement authorization, a transport, real schemas or execution and must never be packaged as the
live browser host. Its single-file presentation is not the production component architecture;
implementing the independent components above is a release requirement, not a capability inferred
from this visual preview.
