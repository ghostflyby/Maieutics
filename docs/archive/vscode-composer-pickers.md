# Anchored model and context pickers

## Scope and dependency

Use the [conversation commands](archive/vscode-conversation-commands.md) to share model and
context operations across two entry points. The initiating action selects the surface.

| Entry                                                         | Selection surface              |
| ------------------------------------------------------------- | ------------------------------ |
| Composer button, including keyboard activation of that button | Popover anchored to the button |
| Command Palette or a binding invoking the palette command     | Native VS Code QuickPick       |

## Interaction contract

Separate the option providers and selection handlers in
`deno/maieutics-vscode/conversationPanels.ts` from QuickPick presentation. The webview
in `webview/conversation.ts` requests options and submits an opaque selection scoped to
its panel. Validate the selection and current capabilities again in the host.

Reuse shared composer UI where possible. Show current profile, searchable choices,
unavailable reasons and a retry action on discovery failure. For context, preserve
file, skill and MCP prompt choices. Native file dialogs and required argument prompts
can follow a selection. Keep authorization, path resolution and prompt execution in
the host. Cancelling any step leaves the draft unchanged.

Anchor the list within the visible editor, flip above the trigger near the lower edge,
limit its height and scroll the options. Support arrow keys, Enter, Escape, outside
click and focus restoration. Dismiss stale lists when their panel closes or changes
session. Preserve draft selection and attachments across model changes.

## Acceptance

- Both surfaces expose the same eligible choices, current selection and errors.
  A button opens exactly one local list. A palette action opens exactly one QuickPick.
- Keyboard-only selection works in narrow split editors. Escape dismisses the topmost
  surface without stopping a run or clearing a draft.
- A late discovery response cannot apply a choice to another panel. Duplicate clicks
  never attach the same selection twice for one operation.
