# Agent interaction design

**Status** — In progress. Version-one structured input, view-owned context drafts, cancellable uploads,
command completion, native Quick Input coordination, and queue recovery are implemented in both hosts.
Both hosts support historical branches, authored input restoration, addressed profile selection,
bounded history search, portable export, structured management, and tracked file review.
This document describes changes
to the browser application and the VS Code conversation editor.
[Web frontend protocol](web-frontend-protocol.md) specifies the current wire contract.

## Interaction references

| Agent | Interaction | Application to Maieutics |
|---|---|---|
| VS Code Copilot | [Add Context and typed mentions](https://code.visualstudio.com/docs/chat/copilot-chat-context) make attachments visible before sending. [Fork Conversation](https://code.visualstudio.com/docs/agents/run/sessions/manage-sessions#fork-a-chat-session) starts at a chosen point in history. | Give the composer one context entry point and give the originating turn a branch action. |
| Codex | [Queue and Steer](https://developers.openai.com/blog/mastering-codex-remote-for-engineering#2-learn-the-difference-between-queue-and-steer) distinguish the next turn from guidance for an active turn. | Label the existing FIFO operation **Queue** and show waiting items. Steering would need an active-run contract. |
| Claude Code and VS Code Copilot | [Claude Code checkpoints](https://code.claude.com/docs/en/checkpointing) distinguish restoring conversation and files. [Copilot review](https://code.visualstudio.com/docs/agents/run/review-code-edits) distinguishes per-file undo from restoring a checkpoint. | Keep conversation branching independent of file recovery. Put review and revert controls behind a tracked change contract. |

## Shared contracts and host composition

- The executable owns session, run, queue, and request state. Both hosts consume the authenticated web API. Add
  typed operations where the server owns the action. Keep `%` commands as a text interface and use the same
  underlying operations for both. Move host-neutral wire types out of the VS Code adapter as they are touched.
- The VS Code extension host owns native Quick Picks, commands, tree views, editor and diff actions, and file
  dialogs. The webview invokes named, typed operations over its addressed bridge. Browser code supplies the same
  action bindings through its own API adapter and browser capabilities. A component receives data, identity,
  and callbacks. Credentials, native handles, arbitrary command execution, and raw transport stay with the host.
- Put Web components used in both hosts in `maieutics-ui`. Keep `maieutics-web` responsible for browser routes,
  sheets, navigation, and composition. The VS Code webview mounts the same source for any shared widget. Each
  mount accepts explicit bindings and owns only its UI lifetime. A native picker and a Web picker may present
  the same operation through different controls.
- Use semantic elements at the point of composition. A history item can contain its action button and content
  directly. A context list uses `ul` and `li`, and parameter entry uses labelled form fields. Put grid and flex
  layout on these existing roots. Load low-specificity component CSS plus a host stylesheet. Expose visual
  values through inherited `--mui-*` tokens and stable classes, including focus, spacing, and control states.
  The VS Code stylesheet maps to `--vscode-*`. Host CSS can override appearance without changing markup or
  remounting components. Output isolation boundaries pass theme tokens through their existing adapters.

## Workflow design

| Workflow | Browser | VS Code | Shared contract |
|---|---|---|---|
| Add context | Composer action opens a searchable picker and a form for prompt arguments. The input shows removable selections. | Composer action opens a native Quick Pick, file dialog, or input sequence. The same removable selection list renders in the webview. | Existing `GET /v1/skills`, `GET /v1/prompts`, and session object ingestion. Both hosts use the same structured submission contract. |
| Complete a command | Composer suggestions replace the current command token. | The same composer suggestions preserve textarea focus. The command palette remains available for native actions. | Existing `POST /v1/agent/complete`, including the UTF-16 replacement range. |
| Act on a historical turn | A small action menu on the original input opens a branch in a new conversation. | The same history action trigger opens a native Quick Pick and then a new conversation editor. | Existing session `fork` and `turns` operations with authoritative committed-turn targets and the lifecycle fixes below. |
| Queue a follow-up | Use the existing **Queue** button and queue inspector. | During a run use the same composer action label. Open a native queue Quick Pick for removal, clearing, and recovery. | Existing session `queue` API, versioned outcomes, and run cancellation. The originating host owns recoverable draft copies. |
| Select the next model | Put the effective next profile beside the composer and reuse it in settings. | Use a native model Quick Pick from the editor action or command palette. | Use the existing profile catalog. Add a typed session profile selection operation that supports set and reset and returns effective metadata. |
| Search and export history | Search in the conversation and jump to a result. Download the selected session as `.maieuticsnb`. | Use Quick Pick for committed-history matches and the native Save dialog for export. Jump to the addressed result in the shared view. | Add bounded, paged reads and target resolution over addressed committed history. Share the snapshot codec and use a context-aware materializer. |
| Inspect configuration and integrations | Open a settings/status section with effective model, reload outcome, projects, MCP, permissions, and plugin status. | Use native lists and the Maieutics output channel for diagnostics. | Project structured values from their owning modules. Keep the current Markdown status for text clients. Design declaration review and approval as typed operations with the existing persisted approval authority. |
| Review file changes | Open an addressed file list and diff from the run. | Open the file through a native diff editor or the existing document integration. | Requires a tracked change set with run and file identities, before/after revisions, bounded previews, and conflict-checked revert. Existing tool diffs can be read today. |

### Additive API and bridge proposals

| Operation | Request and result |
|---|---|
| Submit immediately or queue | `POST .../turns` accepts `{input: {text, context}}` and `POST .../queue` accepts the same `input` in each item. Each accepts exactly one of the new `input` or the legacy marker-bearing `text`. Results keep existing run and queue item identities. |
| Select or reset the session profile | `PUT /v1/agent/sessions/{sid}/profile` requires `profileId`, a string to select or explicit `null` to reset. Return `{overrideProfileId, effectiveProfileId}` after applying the change. Addressed session metadata exposes the same fields for readback. |
| Read or search committed history | `GET /v1/agent/sessions/{sid}/history` pages committed turns. `GET .../search` takes `q`, `cursor`, and `limit` and returns bounded snippets with `{runId, messageIndex}`. Each cursor is bound to a committed snapshot and its read parameters. |
| Locate a search hit | `GET /v1/agent/sessions/{sid}/view/locate` resolves `{runId, messageIndex}` against the current projection and returns `{epoch, entryId, ordinal, revision}` or an explicit unavailable result. |
| Pick or import context | A typed host binding takes the session and view address and returns a Skill name, MCP prompt selection, selected file, or cancellation. A file result carries a display name and opaque host handle. Addressed upload and cancel operations use that handle and the draft item ID. File access and upload stay with the host. |
| Open historical actions | A typed host binding takes the addressed committed-turn target and returns the selected action or cancellation. The parent application owns fork admission and navigation. The history row can be recycled while the action is pending. |

The structured input shape is implemented; the remaining new routes and request shapes are proposed additions.
Advertise support in frontend capabilities and keep
existing text clients compatible. On an older executable, retain its existing text interface and indicate that the
structured picker submission is unavailable. Bind host operations to the invoking view and its generation. Reject
obsolete replies after switching views.

### Native VS Code input

Use one coordinator per extension window for Maieutics Quick Input workflows. Pending Agent approvals and input
requests take priority over navigation, context, model, and queue pickers. Preserve any draft or partially filled
form when its picker is interrupted. A Quick Input can be hidden when another opens, as described by the
[VS Code Quick Input API](https://code.visualstudio.com/api/references/vscode-api#QuickInput). Hiding a picker
returns control to the coordinator and leaves the request pending with an explicit way to reopen it. Submit an
answer only for an explicit user action. Server settlement and expiry retire pending UI by request ID. Keep Stop
and event handling independent of the coordinator.

### Drafts and context

Keep selected objects, Skill names, and prompt arguments in the view-owned draft. A selected Skill is a removable
item labelled by its name. The picker can show descriptions to help discovery. The kernel resolves each name to
the current Skill body when it prepares the turn, including when a queued item starts. A body edit leaves the
draft selection intact. If the name stops resolving, keep the draft recoverable and identify the affected item.
Context picker rejections remain visible in the picker and preserve its arguments for correction and retry.

Give each attachment draft item a stable ID and an upload attempt identity. The host uploads selected bytes to the
existing binary object endpoint and returns the descriptor or a typed failure. The draft shows pending, ready, or
failed state. A pending or failed item blocks admission until it is resolved or removed. Removal cancels the owned
upload. Apply a reply only to the matching attempt of a still-present item in the same view generation. On a view
reconnect in the same host, restore text and selections together. If an upload handle has expired, keep the item
and let the user select the file again.

Capture one revision of message text and selected context for direct submission and queueing. A ready selection
is a Skill name, an MCP prompt identity with its arguments, or an uploaded object descriptor. A valid selection
can be sent on its own. The kernel expands only the structured selections on this path. Marker-shaped text,
including copied examples, remains literal. Keep the existing marker parser for legacy submissions. Reuse its
reference validation, expansion order, and budgets. Clear only the acknowledged revision. Preserve keyboard focus
and the existing IME guard. Discard a completion result when its draft revision or caret changes.

Keep `%` commands on the existing text command path and out of the queue. When the composer recognizes a command
with selected context, keep the draft and ask the user to remove the selections or edit the command before
executing it. An ordinary structured submission always represents one Agent turn.

### Queue admission and recovery

On enqueue acknowledgement, register the returned item ID with the captured draft before clearing the submitted
revision. Reconcile with `GET /queue` and consume `queue.updated` using the existing version fence and `outcomes`.
Treat `starting` as outstanding and use the returned run ID once the item starts, including when it starts or
completes before the HTTP reply. The queue UI shows startup errors such as `skill_unknown` and offers **Restore
draft** for a failed admission. Recovery opens editable input and preserves any newer draft. Resubmission requires
a new explicit send.

Keep bounded recovery copies in the originating browser tab or VS Code extension host across conversation view
closure and reconnect. Release a copy after the run starts, or when recovery is completed, dismissed, or expires.
Another host can show the queue outcome but has no originating draft copy. Host restart ends that recovery scope.
Surface expired outcomes and unsupported old peers through the existing queue recovery contract. When an HTTP
acknowledgement is lost, keep the submission marked **Outcome unknown**, let the user inspect queue and run
history, and explain that matching text alone cannot establish identity. Require an explicit user decision before
another submission.

### Session model selection

Use the same session selection logic for the typed operation and `%model use/reset`. Expose the requested
override and the effective model profile after resolving against the current configuration. If reload invalidates
an override and the kernel falls back to the process default, show the effective profile and the fallback to the
user. A running turn keeps its acquired model. Queued turns acquire their profile when they start.

Notify addressed observers when the override or its effective resolution changes, including changes from commands
and configuration reload. Use a session-profile invalidation on the session event stream followed by addressed
metadata readback. Re-read on reconnect and discard superseded reads. Title metadata updates alone are insufficient
to drive profile refresh.

### Conversation branches

| Action | History retained in the new session | What the user sees next |
|---|---|---|
| **Branch after this turn** | Through the selected committed turn, using `seq` as the server-owned keep count. | A new conversation with an empty composer. |
| **Edit in a new branch** | Up to the selected turn, excluding it, using its `runId`. | A composer prefilled with the original user input where it is available. |
| **Try another model** | Same boundary as **Edit in a new branch**, with the selected `profileId` on the fork. | A prepared composer in the branch with the new profile. The user explicitly sends. |

Add optional action metadata to the conversation projection for original, committed user turns. Give the host the
run identity and authoritative keep count. A sealed presentation row can belong to an active or failed run, and
its virtual ordinal counts output blocks, so neither supplies the fork boundary. Show branch actions only when
the server advertises an eligible stored target. Source views retain their address and drafts. Offline snapshots
offer copy only, and a conversation fork continues in the same workspace.

Fix stored lineage reconstruction before enabling historical branching. The stored keep count addresses the
parent's visible history. Propagate a child's keep count through inherited prefixes and apply only the remainder
to the parent's own stored turns. The immediate live fork and a later load must return the same prefix. With root
`A, B, C` and first branch `A, B, D`, branching again after inherited `A` retains only `A`. Cover both cuts inside
an inherited prefix and cuts inside the parent's own turns.

For **Try another model**, prepare the requested override against one configuration snapshot. Initialize the new
branch with it before publishing the branch or updating the foreground alias. A failed profile setup must leave
no visible branch. If the acknowledgement is lost, keep the source conversation in view, mark the creation
outcome unknown, and refresh the session list for inspection before any further create. Retrying can create a
separate branch. Navigate on a successful reply only while it still belongs to the invoking view and generation.

A committed turn retains the expanded content the model received as part of its transcript. The original authored
message and selected reference names supply the editable draft. Restored presentation rows can include expanded
material, so fetch original submission data from a trusted source when prefilling a branch. Restore each Skill
selection by name and resolve it against the current catalog for the new turn. Treat original submission data as
optional and keep **Branch after this turn** available on historical records that lack it. If original submissions
are persisted, store the authored text and reference descriptors atomically with the committed turn. Specify
their retention and compatibility before enabling prefill across restarts.
If branch creation succeeds and preparation fails, keep the new branch address and recover its draft there.

### History and management

Search and export read a bounded, consistent snapshot of the addressed session's committed history. For a stored
session, this includes its durable lineage. For an in-memory session, use the retained committed turns and label
that coverage. The current `/transcript` can return a retained suffix, so it cannot supply a complete durable
export. On an expired snapshot or cursor, restart the read explicitly so pages from different snapshots do not mix.

Search results use a committed `runId` and message index. Those identities outlive view rebuilds. The shared
history view uses the located entry's epoch, ordinal, and ID to load its page, reveal the entry, and move focus.
Re-resolve if the epoch changes. If the hit has no entry in the retained projection, keep its bounded excerpt
visible and say the message cannot be revealed in that view.

Locating retained history does not require persistence. Validate the run against committed live history or
durable storage before revealing it. Tool-only messages resolve to their existing activity row; internal
correlation preserves the distinction between Agent call IDs and transcript call IDs without adding wire fields.

Export keeps the `.maieuticsnb` version-one format. Share the codec and materialize all representable message
parts. Preserve authored text separately from expanded context when both are available. Use optional passive
metadata for Skill names and object descriptors. Old records can show a stored message as recorded without
assigning its expansion to authored input. Report omitted objects and live-only output in the export summary.
Validate the complete file against the shared offline reader limits before saving. If it exceeds those limits,
offer an explicitly selected smaller range. The host owns the destination. Export leaves no changes in the live
session, and opening the file remains offline and passive.

Start management with read-only effective state and diagnostics such as the active configuration revision and
last reload result. For plugin approval, display the proposed declaration and compare it with the approved
record. Bind the decision to the declaration reviewed by the user. A stale declaration requires refreshing the
review. For file review, first track edits made through participating tools. Check the current disk or editor
revision before reverting a file. Distinct paths for terminal and external effects require their own tracking.

The management snapshot reports the addressed profile, active configuration revision and reload outcome,
managed projects, MCP connections, workspace-tool permission summaries, and discovered plugin state. The
plugin review shows proposed and approved declarations and their fingerprints. Payloads that can carry
credentials are summarized by digest. New approvals also retain this review summary; older approval records
keep their original fingerprint and grant summary.

The file journal is bounded and lives for the kernel process. It tracks text writes, replacements, and patch
creates and updates made by a run. Each record names the session, run, file change, and before/after revision.
Reviews present bounded previews and an explicit per-change revert. Revert checks the workspace identity,
current permissions, and after revision. A covering VS Code editor also checks for unsaved changes. Full
workspace rollback and undoing patch deletes or moves require additional filesystem metadata and ownership.

## Implementation order and verification

1. Add native input coordination, structured draft submission, and queue recovery. Wire native context pickers,
   shared selections, command completion, and VS Code queue controls onto those contracts.
2. Fix nested lineage reconstruction and expose committed branch targets. Ship **Branch after this turn** in both
   hosts, then add prefill and model selection with profile initialization before branch publication.
3. Implement bounded search, explicit export, and read-only management views. Specify plugin declaration review
   and tracked file changes before adding mutations to those views.

For new wire behavior, test addressed operations, older peers, and typed rejections. Cover these sequences in
the browser and VS Code where applicable.

- Submit literal marker examples with and without explicit selections, both directly and through the queue.
  Remove an attachment while its upload is pending. Reconnect with a draft and complete a stale upload attempt.
- Lose an admission acknowledgement, observe a run that completes before its queue acknowledgement, and recover
  an accepted item whose Skill was removed before admission. Keep a newer draft through each sequence.
- Open a control picker while another session awaits approval or input. Verify the request stays pending until
  explicit response or server settlement. Mount shared components under both host themes and inject CSS while a
  field has focus. Verify keyboard access, focus return, and IME submission.
- Compare nested branch prefixes before and after reopening. Test stale fork replies and a concurrent observer
  attempting the branch's first run. Verify profile readback on the other host after a selection or reload.
- Search history outside live retention, resolve a result after a projection rebuild, and report unavailable
  targets. Export a turn with mixed context, a context-only turn, and a range that exceeds the offline size limit.
  Reopen a successful export offline using both hosts.

## Decisions to discuss

1. **Editing a historical submission** — Confirmed: persist the original authored message and context references
   atomically with the committed turn, under the same retention and deletion rules. For edit and model retry,
   open a prefilled branch and ask the user to send. Expanded model context remains separate from authored input.
2. **Configuration editing** — Start with read-only state and targeted native actions. A full settings editor
   needs a separate write contract covering source precedence, concurrent changes, validation, publication,
   and confirmation that the kernel activated the new configuration.
3. **Workspace review** — Start with per-file review and conflict-checked revert for tracked edits. A broader
   checkpoint with workspace-wide rollback would need distinct ownership and user-facing semantics.
