# Conversation commands, shortcuts and editor focus

## Scope

Make the active conversation the single target for VS Code commands and keyboard
shortcuts. This change owns the command routing and active-editor styling. Keep the
existing interactive pickers until the [picker change](../vscode-composer-pickers.md).

## Command surface

Contribute named commands in `deno/maieutics-vscode/package.json` and register handlers in
`extension.ts`. Preserve public IDs such as `maieutics.selectModel` and
`maieutics.reopenInput`. Every built-in clickable composer action must have a palette
equivalent, with the same availability rules and validation.

| Action                                              | Behavior                                       |
| --------------------------------------------------- | ---------------------------------------------- |
| Focus composer, select model, add context           | Target the active live editor                  |
| Inspect or remove an attachment                     | Choose from that editor's attachments          |
| Preview or edit draft                               | Preserve text, selection and attachments       |
| Send or queue                                       | Submit once using the current running state    |
| Manage queue, reopen pending input, stop generation | Respect session capabilities and pending state |

## Routing and shortcuts

Use `conversationPanels.ts` to route by active panel instance, including split editors.
Duplicate opens of one session reveal its existing view. Refresh context keys on
activation, visibility, capability changes and disposal. Recheck the target after
asynchronous choices. Reject stale requests without redirecting them. A snapshot cannot
send input.

Contribute Ctrl+Enter (Cmd+Enter on macOS) for submission only in the composer.
Expose the other actions for rebinding. Search owns its own shortcuts. Use VS Code
Keyboard Shortcuts and scoped `when` clauses. Remove unconditional submission handling
and hard-coded shortcut hints from the VS Code path in `ConversationComposerForm.vue`.
Preserve browser shortcuts, IME confirmation and suggestion navigation. Keep key
assignments in VS Code's keyboard configuration. Use contributed `maieutics.*`
settings for behavior defaults, respecting user and workspace overrides and configuration
changes.

## Focus and acceptance

Propagate initial and subsequent `panel.active` state to the webview. Dim toolbar,
message and composer buttons together in inactive editors using theme colors. Keep
body content unchanged, preserve danger and disabled distinctions, and restore emphasis
on hover or keyboard focus. Opening a QuickPick must not dim the originating editor
solely because its DOM lost focus.

In a split view, each command acts only on its intended panel. Rebinding or removing
submission takes effect without duplicate sends. IME confirmation never submits.
Closing a panel while a picker is open leaves other drafts untouched. Check inactive
controls in light, dark and high-contrast themes.
