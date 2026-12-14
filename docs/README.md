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

- [Actor Runtime & Host Refactoring](https://github.com/ghostflyby/Maieutics/blob/main/docs/actor-and-host-refactoring.md) — active refactoring plan for the server-side actor boundary, VS Code form bridge, plugin SDK, and `PluginHostManager`.
- [Historical Archive](https://github.com/ghostflyby/Maieutics/blob/main/docs/archive/README.md) — completed GUI Agent design documents, migration plans, and Architecture Decision Records (ADRs 0001–0059).

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
