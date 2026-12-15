# Maieutics Documentation

Usage guides and Plugin SDK API reference for Maieutics.

## Runtime guides

- [Deno REPL](guides/repl.md)
- [Rendering replies](guides/rendering.md)
- [Workspace resources](guides/workspace.md)
- [Management commands](guides/commands.md)
- [Plugin authoring](guides/plugin-authoring.md)

## Internal design documents (repository only)

Evolving architecture plans and historical design records stay in the repository and are not published to the documentation site:

- [Plugin Companion Capabilities & Agent Extension Surfaces](https://github.com/ghostflyby/Maieutics/blob/main/docs/plugin-capabilities-and-agent-extensions.md) — companion capability APIs (`model.complete`, `session.read`, `memory.read`/`memory.write`) and extensible Agent surfaces (`SubagentProfile`, `CompactionPrompt`, `SessionTitle`, monotonic `AgentToolPreInvoke`, and plugin tool approval scopes).
- [Prompt Orchestration & Built-in Prompt Extensions](https://github.com/ghostflyby/Maieutics/blob/main/docs/prompt-orchestration.md) — declarative segmented prompt orchestration pipeline, kernel workspace discovery capability APIs, and migration of standalone prompt injections (`AGENTS.md`, output target) to built-in Deno plugins.
- [Actor Runtime & Host Refactoring](https://github.com/ghostflyby/Maieutics/blob/main/docs/actor-and-host-refactoring.md) — active refactoring plan for trusted JS bidirectional Actor boundaries (Deno host/workers and VS Code Extension Host ↔ Webview), plugin SDK, and `PluginHostManager`.
- [Future JS Actor Boundaries](https://github.com/ghostflyby/Maieutics/blob/main/docs/future-js-actor-boundaries.md) — reserved architecture notes and untrusted-peer prerequisites for deferred JS Actor boundaries (component worker, sandboxed plugin page `iframe`, and Kestrel-relayed plugin worker ↔ frontend channels).
- [Historical Archive](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/README.md) — completed GUI Agent design documents, migration plans, and Architecture Decision Records (ADRs 0001–0059).

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
