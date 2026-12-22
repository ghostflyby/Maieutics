# Session navigation and grouping

## Scope and dependencies

Build on [workspace ownership](archive/vscode-session-workspace.md) and preserve the
[filter row layout](archive/vscode-filter-row.md). Limit this change to browsing sessions.
Conversation text search has a [separate design](vscode-conversation-search.md).

## Interaction

Keep New session and Refresh in the view title. Place a session filter field above a
single row of two matching selectors. Show the current choices on their triggers.

| Control  | Choices                                                           | Default for a new window                        |
| -------- | ----------------------------------------------------------------- | ----------------------------------------------- |
| Scope    | Current workspace, All workspaces, specific workspace, Unassigned | Current when available, otherwise All           |
| Status   | Active, Archived, All                                             | Active                                          |
| Group by | Time, Workspace, None                                             | Time within one workspace, Workspace across all |
| Sort by  | Last activity, Creation time when available                       | Last activity descending                        |

Put grouping and sorting in the view menu. Use VS Code settings for defaults and
workspace state for explicit view choices. Preserve existing explicit scope preferences.
Map the old include-archived flag to All when true and Active when false. Retain existing
command IDs and remove duplicate title buttons for filters already visible in the row.

## Selection and ordering

In `deno/maieutics-vscode/sessionsView.ts`, request archived rows when necessary and apply
scope and status to every candidate, including an active panel missing from the list.
Active means unarchived, regardless of whether a turn is running. Archived shows only
archived sessions. In `webview/SessionsApp.vue`, narrow matches by session title or ID.
Keep a matching workspace name from implicitly selecting all its children.

Show matching pinned sessions once at the top. In `sessionGroups.ts`, keep visible
descendants adjacent to their parent within a group. Promote a child when its parent is
filtered out. Use local calendar boundaries for Today, Yesterday, Previous 7 days and
Older, with no overlap. Preserve collapsed groups by stable key and show match counts.

## Acceptance

- Scope, status and search intersect. A pinned or open archived session cannot bypass
  Active. Switching to Archived never leaves an unarchived row visible.
- Empty results offer Clear filters without silently widening the scope. Distinguish a
  loading error from an empty list.
- Keyboard and pointer selections agree after reopening the window. Both selector
  buttons grow together when one label wraps, including a long workspace name.
