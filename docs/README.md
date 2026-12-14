# Maieutics Documentation

This directory holds the active architecture plans and development targets for turning Maieutics into a daily-usable, extensible GUI Agent across the local browser frontend (`maieutics --web`) and the VS Code extension.

## Runtime guides

- [Deno REPL](guides/repl.md)
- [Rendering replies](guides/rendering.md)
- [Workspace resources](guides/workspace.md)
- [Management commands](guides/commands.md)
- [Plugin authoring](guides/plugin-authoring.md)

## Active Architecture & Roadmap Documents

- [GUI Agent Core Roadmap](gui-agent-roadmap.md) — baseline functional blockers and end-to-end GUI Agent capability goals (compaction, memory, checkpoints, usage, subagents, terminal UI, web fetch, UX parity).
- [Context Compaction and Memory](context-compaction-and-memory.md) — context tracking, durable summaries, workspace instructions, and memory.
- [Frontend Task and Terminal Surfaces](frontend-task-and-terminal-surfaces.md) — task-plane and terminal-view routes, frame semantics, ownership, and host surfaces.
- [Permissions & Sandbox Model](permissions-and-sandbox.md) — tiered workspace permission presets, default-on persistence, unified tool approval classification, cross-platform sandbox ergonomics, and GUI permission controls.
- [Plugin Architecture & Frontend Isolation](plugin-architecture-and-frontend-isolation.md) — HTTP/WS frontend communication boundary, Kestrel-proxied plugin UI isolation, shared worker component sandboxing, and core extension points including Model Providers.
- [Actor Runtime & Host Refactoring](actor-and-host-refactoring.md) — server-side-only actor boundary, retiring the VS Code Form Actor pipeline, preserving `actor-runtime` for future extraction, splitting `PluginHostManager`, and unifying duplicate IPC primitives.
- [Model Providers, Built-In Tools & Probing](providers-tools-and-probing.md) — provider capability matrix, OpenAI/Anthropic fixes, Gemini/Azure support, three-tier endpoint capability probing and graceful fallback, and Model Provider plugin integration.
- [Performance, Dependencies & Documentation Platform](performance-dependencies-and-docs.md) — runtime/startup/SQLite/rendering performance plan, NativeAOT NuGet dependency policy, and the unified VitePress (`vitepress@2.0.0-alpha.21`) + frontmatter-driven built-in Skill + `llms.txt` documentation architecture.

## Historical Archive

All prior design documents, migration plans, and Architecture Decision Records (ADRs 0001–0059) are preserved verbatim under [archive/](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/README.md).

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
