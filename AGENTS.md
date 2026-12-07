# AGENTS.md

## Layout

- `Maieutics/` — NativeAOT executable
- `Maieutics.Agent/` — provider- and host-neutral Agent runtime
- `Maieutics.Agent.Tests/` — Agent runtime unit tests
- `Maieutics.Product.Tests/` — executable and product integration tests
- `deno/` — TypeScript/Deno modules (REPL client, plugin SDK/host, renderer, web & VS Code frontends)

Read the nearest nested `AGENTS.md` when working inside a subdirectory.

## Rules

- A comment is either API XML doc (consumer semantics) or a note on special /
  intent-obscuring usage; nothing else.
- Comments and docs are not logs: no implementation, testing, or experiment
  records; no batch/stage bookkeeping.
- No invented numbering (D2, P3b, fix-3); no quoting conversation content.
- The repository language is English. Commit messages follow the same rules.
- C#: no null-forgiving operator (`!`); use `System.Threading.Lock` instead of
  `object`; use source-generated JSON on NativeAOT/protocol paths; keep
  constructors side-effect free; never hold locks across awaits or swallow
  background exceptions.
- Never log secrets, authorization headers, or bearer tokens.
- Tests: wait on completion signals, never fixed delays or polling; share no
  mutable state; never suppress warnings to hide platform variance.

## Verification

- Build (`dotnet build Maieutics.slnx -warnaserror`) to quickly verify changes.
- Run the tests relevant to the change for further verification.
- After committing and before pushing, run formatting (`dotnet format` /
  `deno fmt`); if anything changes, confirm there are no semantic changes,
  amend the commit, then push and open a PR.
- Prefer letting CI run full-suite tests and NativeAOT publish checks.
