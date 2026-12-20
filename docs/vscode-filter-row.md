# Equal-height session filters

## Scope

Fix the VS Code sidebar filter row independently of session data or navigation changes.
In `deno/maieutics-vscode/webview/SessionsApp.vue`, both filters already use the same
`UiButton` variant. The longer label can wrap while the shorter label stays on one line.
The row in `webview/theme.css` centers the two button boxes vertically, leaving unequal
backgrounds, hit targets and focus outlines.

## Layout contract

Each visual row takes its height from its tallest control. Stretch every button on that
row to the full height and center its icon and label inside the button. Widths may differ.
Keep the minimum control height and allow the content to determine additional height.

Use cross-axis stretch on `.vscode-sidebar-filters` with automatic button block sizes.
Keep the shared button's internal alignment. Let labels shrink and wrap while icons retain
their size. If the controls must occupy separate rows, size each row independently.
Keep this rule local to the sidebar. Avoid fixed heights, ellipses and script measurement.

## Acceptance

- At a width where only “Current workspace” wraps, both buttons have the same top and
  bottom edges. Clicking the extra area of “Archived” toggles it.
- With the longer label on either side, larger text, or both labels wrapped, no text,
  icon or focus ring is clipped. Pressed and unpressed states preserve geometry.
- Widening the sidebar restores compact single-line controls. A lone visible control
  has no reserved space for a hidden sibling.
- Preserve labels, toggle semantics, persistence and keyboard navigation in this change.
