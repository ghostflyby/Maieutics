---
name: maieutics-ui
description: Use when designing, building, styling, or modifying Maieutics UI components, stylesheets, themes, localization catalogs, or frontend surfaces across maieutics-ui, maieutics-web, maieutics-vscode, maieutics-output-client, and maieutics-frontend.
---

# Maieutics UI Authoring Rules

## Target Boundaries

- `maieutics-ui` must never import `vscode`, a router, a connection singleton, or kernel credentials.
  Components accept explicit typed props/callbacks, slots, and `localize(key, ...args)` and adapt to
  container width (only host shells decide viewport breakpoints).
- `maieutics-web` keeps credentials out of component bindings and workers, never announces IDE
  capabilities, and keeps snapshots passive.
- `maieutics-vscode` keeps credentials in the extension host and fences webview messages by
  generation and request ID.
- Never open network connections, filesystem access, or clipboard operations on module import; cancel
  owned async work via `AbortSignal` on unmount/disposal.

## Shallow DOM

- Keep hierarchy minimal (`shell -> semantic region -> item -> content`). Add wrappers only for a
  real semantic, interaction, virtualization, or isolation boundary — never decorative `Panel`,
  `Card`, or `Wrapper` shells.
- Place flex/grid layout on semantic roots; never use `display: contents` to erase accessibility,
  focus, or measurement boundaries.
- Give each concern one owner: one scroll/virtualizer container, one focus-trap/overlay manager, one
  geometry observer. Avoid nested scroll views and duplicate state copies.

## External CSS & Theme Tokens

- Style strictly via external stylesheets; never embed `<style>` tags in components or host HTML, and
  never hardcode colors, fonts, or static spacing in templates or render functions.
- Inline styles are reserved exclusively for runtime-measured geometry (virtual scroll extent,
  offset, measured item size).
- Keep shared component rules in `@layer maieutics` (`deno/maieutics-ui/styles.css`, `.mui-*`) and
  browser-shell rules in `@layer maieutics-web` (`deno/maieutics-web/styles.css`, `.mweb-*`) so host
  CSS overrides cleanly without `!important` or deep selectors. Never apply unscoped page/`body`/
  `button` resets that override `.mui-*` primitives.
- Use only the `--mui-*` token system defined in `deno/maieutics-ui/styles.css`; never hardcode hex
  colors or invent unmapped color variables inside components.
- Each host maps its platform theme onto `--mui-*` once on a shared ancestor (`webview/theme.css` for
  VS Code light/dark/high-contrast). Theme, density, language, and typography changes must apply via
  CSS/reactive state without remounting controls or losing focus, selection, IME composition, or
  drafts.

## Localization

- Every user-visible string (labels, headings, placeholders, notices, tooltips, ARIA labels) must be
  localized; never hardcode prose or component-private translation tables.
- Keep `locales/en.json` and `locales/zh-CN.json` strictly synchronized in every owning module
  (`maieutics-ui`, `maieutics-web`, `maieutics-vscode`, `maieutics-output-client`): identical keys,
  non-empty values, and matching `{0}`/`{1}` placeholders. Keep VS Code English source strings free
  of conflicting translations across `dist/l10n/bundle.l10n*.json`.

## Accessibility, Visual Restraint & Security

- Quiet neutral canvas, single primary accent, restrained dividers. Never convey status by color
  alone — always pair with text and/or icon.
- Preserve visible keyboard focus, semantic landmarks/roles, labelled icon-only buttons, IME-safe
  submission (IME confirmation never submits), and `prefers-reduced-motion`.
- Never expose kernel secrets in bindings, DOM attributes, browser storage, or logs. Bound lists,
  caches, payloads, and concurrent requests; surface capacity/connection failures explicitly.

## Verification

- Run `deno task fmt`, `deno task lint`, `deno task check` (plus `check:webview` in
  `maieutics-vscode`), and affected `deno task test` / `test:browser`.
- Build both `maieutics-web` and `maieutics-vscode` (`deno task build`) when modifying shared UI.
