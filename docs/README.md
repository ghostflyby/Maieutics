# Maieutics Documentation

Usage guides and Plugin SDK API reference for Maieutics.

## Runtime guides

- [Deno REPL](guides/repl.md)
- [Interactive terminals](guides/terminal.md)
- [Rendering replies](guides/rendering.md)
- [Workspace resources](guides/workspace.md)
- [Management commands](guides/commands.md)
- [Plugin authoring](guides/plugin-authoring.md)
- [Plugin API reference](guides/plugin-api.md)

## Repository documentation (not published to the site)

- [Internal contracts](https://github.com/ghostflyby/Maieutics/blob/main/docs/contracts/README.md) — living cross-boundary specifications (frontend protocol, configuration, logging, permissions and sandbox) maintained alongside code.
- [Evolution documents](https://github.com/ghostflyby/Maieutics/blob/main/docs/evolution/README.md) — active design proposals and the [historical archive](https://github.com/ghostflyby/Maieutics/blob/main/docs/evolution/archive/README.md) of completed plans and ADRs.

## Build the documentation

With Node.js 24 and Deno 2.9 installed, run `npm ci --prefix docs` and `npm run build --prefix docs` from the repository root. The build writes the site, SDK API reference, Markdown mirrors, `llms.txt`, and `llms-plugin-sdk.txt` to `docs/.vitepress/dist/`. Run `npm run preview --prefix docs` to preview the production build.
