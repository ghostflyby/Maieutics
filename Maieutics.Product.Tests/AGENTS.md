# Maieutics.Product.Tests instructions

- Integration and product tests for the `Maieutics` executable (frontend API, providers, config
  reload, permissions, processes, Deno/REPL, plugins, control plane, commands, persistence,
  `BundledAssets`, and `Category=Smoke` executable smoke tests). Pure `Maieutics.Agent` unit tests
  belong in `Maieutics.Agent.Tests`.
- Use deterministic local fake HTTP/SSE servers for provider tests; never contact real model APIs.
- Any test mutating process-wide state (env vars, polling watcher flag) or binding sockets must join
  the non-parallel `ProductIntegrationCollection`.
- Wait on deterministic completion signals/deadlines; never use fixed delays or polling.
