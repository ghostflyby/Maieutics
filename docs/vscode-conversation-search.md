# Find and highlight conversation text

## Scope and dependency

Use [active-panel command routing](archive/vscode-conversation-commands.md) for Find, Next Match,
Previous Match and Close Find. Search committed conversation history, including messages
outside the mounted viewport. Keep sidebar session filtering independent.

## Interaction

Open an editor-local find widget with Ctrl+F or Cmd+F. Bind F3 and Shift+F3 to navigation
and Escape to closing the widget. Contribute rebindable VS Code shortcuts scoped to a
searchable conversation. Respect focus in the composer, native editors and other popovers.
Show the current occurrence and count, wrap at both ends and restore prior focus on close.
Distinguish no matches, incomplete results and a failed request. Never present a capped
page of hits as the full count.

## Location and rendering

Reuse `deno/maieutics-vscode/conversationPanels.ts` history search and the reveal path in
`deno/maieutics-ui/vue/ConversationHistorySurface.vue`. Extend the message-level location
contract in `deno/maieutics-frontend/frontendConversation.ts` with enough query and
occurrence information to identify repeated hits. Bind results to the transcript epoch,
entry and revision. Discard late responses after query or session changes.

Load the owning page, reveal the message, then locate the occurrence in visible text
nodes after rendering. Markdown source offsets can differ from rendered positions.
Map text across inline formatting, code and table cells within accessible render roots.
Use DOM ranges and the CSS Highlight API where supported. Keep active and secondary
highlights distinct, including inside shadow roots. Avoid rewriting message HTML.

Rebuild ranges when the target remounts or hydrates. Drop obsolete ranges on unmount,
query change or close. If a source hit has no visible equivalent, reveal its message
with an explicit indication that precise highlighting is unavailable.

## Acceptance

Repeated matches in one message advance individually. Navigation reaches an older
page, scrolls the actual match into view and retains the active highlight after
virtualization. Verify mixed Chinese and Latin text, inline emphasis, code, tables,
no matches, rapid query edits and keyboard rebinding. Closing search removes highlights
without changing the transcript, draft or message selection.
