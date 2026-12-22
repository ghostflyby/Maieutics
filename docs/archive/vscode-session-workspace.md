# Session ownership by editor workspace

## Scope

Make Current workspace select sessions created in this VS Code workspace. Keep the existing
sidebar controls. The [sidebar design](../vscode-session-sidebar.md) consumes this contract.

## Why the current scope collapses

`deno/maieutics-vscode/extension.ts` supplies the fixed Agent home from capabilities to
`sessionsView.ts`. In `Maieutics/Persistence/SqliteTranscriptStore.cs`, the same home is
recorded as `workspace_root`. Comparing these values in `sessionGroups.ts` puts different
editor projects using one home in the same group. Separately, `projectMounts.ts` registers
local folders with the kernel. Successful registration cannot distinguish their sessions.

## Ownership contract

- Introduce optional editor workspace identity and display label on session creation,
  persistence, active session metadata and list responses. Retain the Agent root unchanged.
  Treat ownership as organizational metadata only. It grants no filesystem access.
- Prefer the saved workspace file URI. For a single folder use its canonical URI. For
  untitled multi-root windows use a deterministic sorted set of distinct folder URIs.
  Preserve scheme and authority, respect provider case semantics and omit credentials.
  A saved workspace keeps its identity when its folders change. Untitled sets change
  identity when membership changes. Empty windows have no current scope.
- Record ownership once at creation. Reopening a session in another window never claims
  it. Forks inherit the source association. Offer an explicit action to assign an
  unassociated session to the current workspace.
- Migrate existing records with nullable ownership. Older clients and sessions without
  ownership remain usable under All workspaces → Unassigned. Never infer ownership from
  mounted paths, title, active editor or the Agent root.
- Apply the same predicate to stored rows and any active row inserted before persistence.
  A valid scope with zero matches stays empty. Hide the scope control when no identity
  exists and explain unavailable scope for older kernels.

## Acceptance

Two windows sharing one kernel create sessions in different same-named folders. Each
window sees only its own sessions with the filter enabled, including before the first
turn and after reconnect. All workspaces reveals both. Verify saved multi-root, reordered
untitled roots, distinct remote authorities, fork, legacy assignment and empty results.
A failed project registration changes access diagnostics without changing ownership.
