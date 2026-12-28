# AGENTS.md

## Architecture

- Maieutics is a **single-process, one-to-many monolithic web application** — one long-lived
  `maieutics` host serves multiple workspaces, multiple concurrent sessions, and multiple Web / VS
  Code frontend connections simultaneously. Never design features as a per-session or per-invocation
  CLI, never store session/workspace state in process globals, and never assume process `cwd` is the
  workspace.

## Layout

- `Maieutics/` — NativeAOT host executable (config, frontend, plugins, permissions, Deno, persistence)
- `Maieutics.Agent/` — provider- and host-neutral Agent runtime
- `Maieutics.Agent.Tests/` — deterministic Agent runtime unit tests
- `Maieutics.Product.Tests/` — executable and product integration tests
- `deno/` — TypeScript/Deno workspace (REPL, plugin SDK/host, renderer, shared UI, Web & VS Code)
- `docs/` — `guides/` (published docs + built-in skills; outer-boundary SSOT), `contracts/` (living
  internal/cross-boundary specs; never archived), `evolution/` (active proposals; sync enduring
  changes to `guides/` or `contracts/` before archiving under `evolution/archive/`)

Read the nearest nested `AGENTS.md` when working in a subdirectory. Load `.agents/skills/*/SKILL.md`
on demand when working on structured concurrency, UI authoring, or plugin/Actor boundaries.

## Hard Rules

- **Comments & docs**: API XML docs (consumer semantics) or brief notes on non-obvious intent only.
  Never write implementation/test/experiment logs, batch/stage bookkeeping, invented IDs (`D2`,
  `P3b`, `fix-3`), or quoted conversation content. Repository language (including commits) is English.
- **C#**: no null-forgiving operator (`!`); use `System.Threading.Lock` (never `object`); use
  source-generated JSON on protocol/NativeAOT paths (no reflection scanning); keep constructors
  side-effect free; never hold locks across `await`; never swallow background exceptions.
- **Static analysis gates (CI-enforced)**:
  - **InspectCode zero warnings/errors**: leave no unused usings/symbols, dead branches, redundant
    qualifiers, or short-lived `HttpClient` allocations.
  - **CodeQL clean**: validate/confine filesystem paths against traversal, sanitize untrusted
    inputs/headers/URLs, bound untrusted reads/payloads, and never log secrets, authorization headers,
    or bearer tokens.
- **Tests**: wait on deterministic completion signals — never fixed delays or polling; share no
  mutable state; never contact real model services or external networks; never suppress warnings to
  hide platform variance.

## Verification

- .NET quick check: `dotnet build Maieutics.slnx -warnaserror` and run targeted tests.
- Deno quick check: `cd deno && deno task build && deno task check && deno task fmt && deno task lint`
  plus targeted `deno task test` / `test:browser` / `test:offline`.
- Before pushing: run formatting (`dotnet format` / `deno fmt`), confirm no semantic drift, amend if
  needed, then push and open a PR. Let CI run full-suite and NativeAOT publish checks.
