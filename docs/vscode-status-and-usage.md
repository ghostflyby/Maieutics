# Connection status and conversation usage

## Scope

Remove the connected label, reload or reconnect action and both token counters from
`deno/maieutics-vscode/webview/ConversationApp.vue`. Keep run progress, interruption,
snapshot identity, plan, errors and session actions visible where relevant.
Separate connection state shared by a window from usage owned by each conversation.

## Connection details

Use one named VS Code status bar item per window. Coordinate it with the existing
activity and plugin items in `extension.ts`. Reflect disconnected, connecting,
connected and failed states without starting a kernel simply to display status.

Clicking opens a native details picker with Reconnect, Show Output and Open Settings.
Show the connection mode, Agent home, editor folders and their last registration
outcome. In `projectMounts.ts`, distinguish registered, pending, failed and unsupported
folders. A non-file URI skipped by registration must never appear registered.
Sanitize diagnostics and exclude credentials, discovery secrets and bearer tokens.

Reconnect through the existing connection owner, retry project registration and
restore live subscriptions once. Coalesce concurrent retries, preserve drafts and
report failure. Keep view reload and explicit server restart separate. Reconnecting
an attached external kernel must never terminate it.

## Usage details

Place a small context occupancy indicator beside the model in each composer. Open a
local details popover on activation and expose Show Conversation Usage in the palette.
Provide the same details through the command for snapshots with recorded usage.

- Show current context tokens and capacity. Omit the percentage when capacity is unknown.
- Separately show cumulative session input and output, cache reads and writes, reasoning
  tokens and estimated cost when reported. Preserve the provider's accounting boundaries.
  Never add cache or reasoning subtotals again to totals that include them.
- Reuse `deno/maieutics-frontend/usage.ts` and the underlying numeric fields. Distinguish
  unavailable data from zero. Identify the session and label estimates explicitly.

## Acceptance

Two panels show independent usage and share one connection item. Switching panels
changes the command target. A project registration failure remains visible during a
healthy connection. A failed reconnect allows retry without losing a draft or adding
duplicate subscriptions. No connection or token chrome returns to the editor header.
