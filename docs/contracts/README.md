# Maieutics Internal Contracts

Living specifications for Maieutics's internal and cross-boundary contracts. These documents always
reflect the current `main` branch and are never archived — update them in the same change whenever a
contract changes.

Public user, plugin-author, and runtime-Agent contracts live in [Runtime guides](../guides/) (the
single source of truth for published docs and built-in skills). Build and packaging configuration
lives in [Build configuration](../../build/README.md).

## Contracts

- [Web frontend protocol (v1)](web-frontend-protocol.md) — discovery file, bearer authentication,
  `/v1/` REST routes, conversation view, and WebSocket event streams
- [Runtime configuration](configuration.md) — `maieutics.json` discovery, precedence, hot reload,
  and provider catalog rules
- [Storage layout & filesystem access](storage-layout.md) — machine-local roots, per-platform
  defaults, CLI/environment overrides, narrow path interfaces, and single-service storage ownership
- [Logging](logging.md) — log levels, categories, field escaping, child-process bridging, and the
  opt-in file sink
- [Permissions & sandbox model](permissions-and-sandbox.md) — authorization layers, presets, tool
  approval classification, session allowances, OS process sandboxes, and management routes
