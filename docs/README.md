# Maieutics Documentation

Usage guides and Plugin SDK API reference for Maieutics.

## Runtime guides

- [Deno REPL](guides/repl.md)
- [Rendering replies](guides/rendering.md)
- [Workspace resources](guides/workspace.md)
- [Management commands](guides/commands.md)
- [Plugin authoring](guides/plugin-authoring.md)
- [Plugin API reference](guides/plugin-api.md)

## Internal design documents (repository only)

Evolving architecture plans and historical design records stay in the repository and are not published to the documentation site. Remaining next-wave plugin extensibility plans (building on the completed [Agent Hooks, User Submission Plane, and Loop Governance](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/agent-hooks-and-loop-governance.md)):

1. [External Agent Plugin and Declarative Asset Compatibility](https://github.com/ghostflyby/Maieutics/blob/main/docs/external-agent-plugin-compatibility.md) — compile-to-native-descriptor adapters for Claude Code and `.agents/` Markdown+frontmatter assets, unified local+hosted tool narrowing (`ToolAliasCatalog`), strict `Sandboxed == true` `ExternalHookCommand`, and plugin distribution / lockfile / workspace recommendations.
2. [Inline Tool Presenters and Assistant Artifact Rendering](https://github.com/ghostflyby/Maieutics/blob/main/docs/inline-tool-and-artifact-rendering.md) — two-tier inline `ToolPresenter` (declarative zero-JS blocks + sandboxed interactive `component-worker.js` Vue components via dedicated `FrontendPluginActionDispatcher`), atomic snapshot persistence with `TranscriptCallId` correlation, and cached/content-gated `ArtifactPresenter` across Web and VS Code.

Other active architecture notes:

- [Agent Hooks & Loop Governance Follow-Ups](https://github.com/ghostflyby/Maieutics/blob/main/docs/agent-hooks-and-loop-governance-follow-ups.md) — deferred Web/VS Code composer & `settingsSchema` form UI, dedicated continuation wire frames, legacy prompt-option override parity, and expanded runtime/real-host test coverage following the archived hooks and loop governance work.

- [Actor Runtime & Host Deferred Follow-Ups](https://github.com/ghostflyby/Maieutics/blob/main/docs/actor-and-host-follow-ups.md) — optional refinements deferred from the completed Actor and plugin host refactoring (`ReactiveRef<T>` Webview live state, Kestrel binary attachment proxy, storage pool affinity, and final `PluginHostManager` read-path cleanup).
- [Deferred JS Actor Boundaries](https://github.com/ghostflyby/Maieutics/blob/main/docs/deferred-js-actor-boundaries.md) — confirmed deferred untrusted and Kestrel-relayed JS Actor adoption boundaries (component worker, sandboxed plugin page `iframe`, and Kestrel-relayed plugin worker ↔ frontend channels).
- [Historical Archive](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/README.md) — completed GUI Agent design documents, migration plans, and Architecture Decision Records (ADRs 0001–0059).

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
