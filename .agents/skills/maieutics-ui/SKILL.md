---
name: maieutics-ui
description: Use when designing, building, styling, or modifying Maieutics UI components, stylesheets, themes, or frontend surfaces across maieutics-ui, maieutics-web, maieutics-vscode, and maieutics-frontend.
---

# Maieutics UI Architecture

## Layering And Target Composition

Keep one shared foundation and let each target host compose and optimize its own shell:

- `deno/maieutics-frontend/` owns host-neutral wire contracts, structured input validation, history/snapshot codecs, and passive projections. Never import a host package here.
- `deno/maieutics-ui/` owns reusable framework-neutral state cores, shared Vue 3 components, localization catalogs (`locales/*.json`), and the base component stylesheet (`styles.css`). It never imports `vscode`, a router, a connection singleton, or kernel credentials. Hosts compile it directly from source into one Vue runtime; it ships no standalone `dist/`.
- `deno/maieutics-web/` composes shared regions into the local browser shell (`BrowserShell`, routes, responsive drawers/sheets, browser preferences, authorized transport, and the network-denied component worker). Keep credentials out of component bindings and workers, keep IDE capabilities unannounced, and keep snapshots passive.
- `deno/maieutics-vscode/` composes the same shared components into VS Code surfaces (`WebviewView`, `WebviewPanel`, `CustomEditor`), optimizes layout density and workbench interactions (native dialogs, quick picks, `openExternal`, clipboard, VS Code l10n), keeps credentials in the extension host, and fences webview messages by generation and request ID.

Keep the core semantic structure identical across targets while adapting chrome, density, navigation, and native host affordances per platform.

## Shallow DOM And Component Tree

- Prefer `shell -> semantic region -> item -> content`. Add a level only for a real semantic, interaction, virtualization, or isolation boundary.
- A component returns its own landmark/control root (or fragment). Mounting must not insert an extra frame solely to hold bindings. Do not wrap independent regions in redundant `Panel`, `Card`, `Wrapper`, or `Content` shells.
- Place flex/grid layout directly on semantic roots and compose shells with named slots or grid areas. Placement changes belong to the shell stylesheet, not internal component hierarchy.
- Lists contain semantic items directly; forms contain labelled controls and field groups directly. Do not wrap every text block or list row in a decorative card.
- Do not use `display: contents` to erase accessibility, focus, or measurement boundaries.
- Give each concern one owner: one scroll/virtualizer container, one focus-trap/overlay manager, and one geometry observer. Avoid nested scroll views and duplicate state copies.

## External CSS And Global Theme Contract

- Style all components through external stylesheets only. Never embed `<style>` tags in components or host HTML templates, and never hardcode colors, fonts, or static spacing in render functions or templates.
- Inline styles are reserved strictly for runtime-measured geometry (such as virtual scroll extent, offset, and measured item size).
- Keep shared component rules in `@layer maieutics` (`deno/maieutics-ui/styles.css`) and browser-shell rules in `@layer maieutics-web` (`deno/maieutics-web/styles.css`), using stable prefixed hooks (`.mui-*`, `.mweb-*`) so host CSS overrides them without `!important` or DOM-depth selectors.
- Use one inherited `--mui-*` token system across all regions, panels, dialogs, and overlays:
  - Text & status: `--mui-text`, `--mui-muted`, `--mui-error`, `--mui-error-surface`, `--mui-warning`, `--mui-warning-surface`, `--mui-success`.
  - Surfaces & borders: `--mui-surface`, `--mui-surface-subtle`, `--mui-surface-elevated`, `--mui-input-surface`, `--mui-activity-surface`, `--mui-activity-border`, `--mui-code-surface`, `--mui-editor-surface`, `--mui-editor-border`, `--mui-border`, `--mui-border-subtle`.
  - Controls & accents: `--mui-accent`, `--mui-accent-text`, `--mui-accent-soft`, `--mui-hover`, `--mui-focus`.
  - Typography, shape & spacing: `--mui-font-family`, `--mui-font-family-mono`, `--mui-font-size`, `--mui-body-font-size`, `--mui-body-line-height`, `--mui-radius`, `--mui-control-radius`, `--mui-radius-pill`, `--mui-control-height`, `--mui-block-inset`, `--mui-space-1`..`--mui-space-8`, `--mui-shadow`, `--mui-shadow-lg`, `--mui-color-scheme`.
- Never invent ad-hoc color variables or hardcode hex colors inside component rules.
- Every host root must map its platform theme onto `--mui-*` once on a shared ancestor (in VS Code, every webview mount root in `webview/theme.css`, including light, dark, and high-contrast variants). Never define a private theme inside a component.
- Never apply unscoped page, `body`, or `button` resets that override shared `.mui-*` primitives. Scope host control rules so shared components remain intact regardless of mount location.
- Theme, density, and typography updates must apply purely via CSS inheritance without remounting controls or losing focus, selection, IME composition, or drafts.

## Reusable And Extensible Component Contracts

- Design each major region as an independently usable component that requires no specific shell, router, or sibling DOM IDs.
- Pass explicit typed data, callbacks/host ports, slots, and an explicit `localize` callback; never hardcode user-facing copy or create private parallel i18n tables inside components.
- Separate imperative `mount/update/unmount` adapters (when exposed for non-Vue hosts) must accept caller-owned state, fence stale replies on rebinding, and clean up only their own listeners/scopes on unmount without disposing caller-owned runtimes or discarding shared drafts.
- Components must adapt to their own container width rather than assuming full viewport size; only the host shell decides global breakpoints.
- Do not open network connections, filesystem access, or clipboard work on module import. Cancel owned async work via `AbortSignal` on scope disposal.

## Localization

- Every user-visible string — headings, labels, buttons, placeholders, status notices, confirmations, tooltips, and ARIA labels — must be localized. Never hardcode prose in templates or scripts.
- Keep `locales/en.json` and `locales/zh-CN.json` strictly synchronized in every owning module (`maieutics-ui`, `maieutics-web`, `maieutics-vscode`, `maieutics-output-client`): identical key sets, non-empty strings, and matching positional placeholders (`{0}`, `{1}`, ...).
- Components receive an explicit `localize(key, ...args)` binding (defaulting to the module's English catalog) and never maintain component-private translation dictionaries.
- Hosts supply platform localization: `maieutics-web` binds the active browser language preference and updates without remounting; `maieutics-vscode` compiles module catalogs into `dist/l10n/bundle.l10n*.json` (ensuring no conflicting translations for the same English source string) and feeds `vscode.l10n`.

## Visual, Accessibility, And Security Standards

- Use a quiet neutral canvas, one accent for the primary action, and restrained dividers between sections. Reading and composing stay primary; management and settings stay secondary and calm.
- Never convey running, waiting, warning, error, or stale states by color alone; always pair with text and/or an icon.
- Preserve visible keyboard focus, semantic landmarks/roles, labelled icon-only buttons, IME-safe submission (`Ctrl/Cmd+Enter` submits where applicable; IME confirmation never submits), and reduced-motion preferences.
- Keep secrets out of component bindings, DOM attributes, browser persistence, and logs. Secrets held by the kernel are never returned for display.
- Bound lists, caches, payloads, and concurrent requests; surface capacity or connection failures explicitly rather than silently dropping data.

## Verification

- Format and lint with `deno fmt` and `deno lint`, and type-check every affected module (`deno task check`, plus `check:conversation` in `maieutics-vscode`).
- Run unit tests in affected Deno modules (`deno task test`), including localization catalog parity checks and VS Code l10n bundle generation.
- Verify shared UI edits against both Web (`deno/maieutics-web`) and VS Code (`deno/maieutics-vscode`) builds and check light/dark themes plus shallow DOM structure (no broken theme tokens, no leaked resets, no redundant wrapper chrome).
