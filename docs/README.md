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

Evolving architecture plans and historical design records stay in the repository and are not published to the documentation site. Ordered next-wave plugin extensibility plans (recommended execution sequence: content-access authorization & typed settings snapshots → `settingsSchema`/lifecycle/`PromptTemplate`/`UserPromptSubmit` → `TurnStop` state machine & pre-spillover tool result transforms → Markdown/foreign read-only adapters & local+hosted tool narrowing → strict-sandbox external hooks & distribution → declarative presenters/snapshot persistence/Artifact SSR → kernel interactive action dispatcher & component presenters):

1. [Agent Hooks, User Submission Plane, and Loop Governance](https://github.com/ghostflyby/Maieutics/blob/main/docs/agent-hooks-and-loop-governance.md) — unified content-access permission matrix, `PromptTemplate`, idempotent `UserPromptSubmit`, in-run `TurnStop` verification state machine, expanded `SessionLifecycle` events, pre-spillover `AgentToolPostInvoke` output sanitization, and typed `settingsSchema` / `options` plumbing.
2. [External Agent Plugin and Declarative Asset Compatibility](https://github.com/ghostflyby/Maieutics/blob/main/docs/external-agent-plugin-compatibility.md) — compile-to-native-descriptor adapters for Claude Code and `.agents/` Markdown+frontmatter assets, unified local+hosted tool narrowing (`ToolAliasCatalog`), strict `Sandboxed == true` `ExternalHookCommand`, and plugin distribution / lockfile / workspace recommendations.
3. [Inline Tool Presenters and Assistant Artifact Rendering](https://github.com/ghostflyby/Maieutics/blob/main/docs/inline-tool-and-artifact-rendering.md) — two-tier inline `ToolPresenter` (declarative zero-JS blocks + sandboxed interactive `component-worker.js` Vue components via dedicated `FrontendPluginActionDispatcher`), atomic snapshot persistence with `TranscriptCallId` correlation, and cached/content-gated `ArtifactPresenter` across Web and VS Code.

Other active architecture notes:

- [Actor Runtime & Host Deferred Follow-Ups](https://github.com/ghostflyby/Maieutics/blob/main/docs/actor-and-host-follow-ups.md) — optional refinements deferred from the completed Actor and plugin host refactoring (`ReactiveRef<T>` Webview live state, Kestrel binary attachment proxy, storage pool affinity, and final `PluginHostManager` read-path cleanup).
- [Future JS Actor Boundaries](https://github.com/ghostflyby/Maieutics/blob/main/docs/future-js-actor-boundaries.md) — reserved architecture notes and untrusted-peer prerequisites for deferred JS Actor boundaries (component worker, sandboxed plugin page `iframe`, and Kestrel-relayed plugin worker ↔ frontend channels).
- [Historical Archive](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/README.md) — completed GUI Agent design documents, migration plans, and Architecture Decision Records (ADRs 0001–0059).

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
